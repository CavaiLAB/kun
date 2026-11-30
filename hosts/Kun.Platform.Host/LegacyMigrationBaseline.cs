using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Kun.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Kun.Platform.Host;

// 接管旧版离线 DDL 建立且还没有 EF 历史的 schema。只承认可由指定历史迁移精确还原的结构。
// 在同一事务里生成各历史形状、比对、登记及交接属主；未知结构或失败时数据库保持原状。
internal static class LegacyMigrationBaseline
{
    internal static async Task AdoptAsync(KunStrictDbContext context, string lastLegacyMigration, string admin, string migrationConnection, IEnumerable<string> policyUpgrades, CancellationToken ct)
    {
        var schema = context.Model.GetDefaultSchema()!;
        await using var db = new NpgsqlConnection(admin);
        await db.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        // 与 IDataMigrator 的 schema 锁使用相同的键，重试与并行部署串行检查迁移历史。
        var key = BinaryPrimitives.ReadInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes("qian.data.migrate:" + schema)));
        await using var advisory = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", db, transaction);
        advisory.Parameters.AddWithValue("key", key);
        await advisory.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        var history = context.GetService<IHistoryRepository>();
        var historyName = Quote(schema) + "." + Quote(HistoryRepository.DefaultTableName);
        if (await Scalar($"SELECT to_regnamespace('{schema}') IS NULL") is true ||
            (await Scalar($"SELECT to_regclass('{historyName}') IS NOT NULL") is true && await Scalar($"SELECT EXISTS (SELECT FROM {historyName})") is true)) return;

        var actual = await Objects(CompareObjects, schema).ConfigureAwait(false);
        if (actual.Count == 0) return;
        var scratch = "kun_baseline_" + Guid.NewGuid().ToString("N");
        var migrator = context.GetService<IMigrator>();
        var applied = new List<string>();
        string? previous = null;
        await transaction.SaveAsync("reference_model", ct).ConfigureAwait(false);
        var candidates = context.Database.GetMigrations().ToList();
        var last = candidates.IndexOf(lastLegacyMigration);
        if (last < 0) throw new InvalidOperationException("找不到旧库接管的最后一个迁移：" + lastLegacyMigration);
        foreach (var id in candidates.Take(last + 1))
        {
            var script = migrator.GenerateScript(previous, id, MigrationsSqlGenerationOptions.NoTransactions);
            await Execute(script.Replace(schema, scratch, StringComparison.Ordinal)).ConfigureAwait(false);
            applied.Add(id);
            if (actual.SetEquals(await Objects(CompareObjects, scratch).ConfigureAwait(false)))
            {
                await VerifyPolicies().ConfigureAwait(false);
                break;
            }
            if (id == lastLegacyMigration) throw new InvalidOperationException("既有 schema " + schema + " 与已知的离线表结构不符，不能登记迁移历史。");
            previous = id;
        }
        await transaction.RollbackAsync("reference_model", ct).ConfigureAwait(false);

        await using var owner = new NpgsqlConnection(migrationConnection);
        await owner.OpenAsync(ct).ConfigureAwait(false);
        await using var lookup = new NpgsqlCommand("SELECT current_user", owner);
        var role = Quote((string)(await lookup.ExecuteScalarAsync(ct).ConfigureAwait(false))!);
        await Execute(history.GetCreateIfNotExistsScript()).ConfigureAwait(false);
        foreach (var id in applied)
            await Execute(history.GetInsertScript(new HistoryRow(id, ProductInfo.GetVersion()))).ConfigureAwait(false);
        await Execute($"ALTER SCHEMA {Quote(schema)} OWNER TO {role}").ConfigureAwait(false);
        // 后续迁移可能会新增表。基线属主只移交已核对的实体表和刚登记的历史表。
        var tables = await Objects("SELECT tablename FROM pg_catalog.pg_tables WHERE schemaname = @schema", schema).ConfigureAwait(false);
        foreach (var table in tables.Order(StringComparer.Ordinal))
            await Execute($"ALTER TABLE {Quote(schema)}.{Quote(table)} OWNER TO {role}").ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);

        async Task<object?> Scalar(string sql)
        {
            await using var command = new NpgsqlCommand(sql, db, transaction);
            return await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }

        async Task Execute(string sql)
        {
            await using var command = new NpgsqlCommand(sql, db, transaction);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        async Task VerifyPolicies()
        {
            var existing = await Objects(ComparePolicies, schema).ConfigureAwait(false);
            if (existing.SetEquals(await Objects(ComparePolicies, scratch).ConfigureAwait(false))) return;
            // 历史平台角色及原生审计曾在基础策略上叠加授权。用同一批正式脚本在保存点内推导允许的谓词。
            foreach (var upgrade in policyUpgrades)
            {
                await Execute(upgrade.Replace(schema, scratch, StringComparison.Ordinal)).ConfigureAwait(false);
                if (existing.SetEquals(await Objects(ComparePolicies, scratch).ConfigureAwait(false))) return;
            }
            throw new InvalidOperationException("既有 schema " + schema + " 的 RLS 策略与部署角色不符，不能登记迁移历史。");
        }

        async Task<HashSet<string>> Objects(string sql, string name)
        {
            await using var command = new NpgsqlCommand(sql, db, transaction);
            command.Parameters.AddWithValue("schema", name);
            command.Parameters.AddWithValue("history", HistoryRepository.DefaultTableName);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var objects = new HashSet<string>(StringComparer.Ordinal);
            while (await reader.ReadAsync(ct).ConfigureAwait(false)) objects.Add(reader.GetString(0));
            return objects;
        }
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    // 比较物理列、缺省值、键、约束及索引，不依赖 OID、列序号或索引页等物理布局。
    private const string ComparePolicies = """
        SELECT jsonb_build_array(c.relname, p.polname, p.polcmd, p.polpermissive, p.polroles,
            replace(pg_get_expr(p.polqual,c.oid), @schema || '.', ''), replace(pg_get_expr(p.polwithcheck,c.oid), @schema || '.', ''))::text
        FROM pg_policy p JOIN pg_class c ON c.oid=p.polrelid JOIN pg_namespace n ON n.oid=c.relnamespace
        WHERE n.nspname=@schema AND c.relname <> @history
        """;

    private const string CompareObjects = """
        WITH tables AS (
          SELECT c.* FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
          WHERE n.nspname = @schema AND c.relkind IN ('r','p') AND c.relname <> @history
        )
        SELECT jsonb_build_array('table', relname, relkind, relrowsecurity, relforcerowsecurity)::text FROM tables
        UNION ALL
        SELECT jsonb_build_array('column', t.relname, a.attname, format_type(a.atttypid,a.atttypmod), a.attnotnull,
            replace(pg_get_expr(d.adbin,d.adrelid), @schema || '.', ''), a.attidentity, a.attgenerated)::text
          FROM tables t JOIN pg_attribute a ON a.attrelid=t.oid LEFT JOIN pg_attrdef d ON d.adrelid=t.oid AND d.adnum=a.attnum
          WHERE a.attnum>0 AND NOT a.attisdropped
        UNION ALL
        SELECT jsonb_build_array('constraint', t.relname, c.conname, replace(pg_get_constraintdef(c.oid), @schema || '.', ''))::text
          FROM tables t JOIN pg_constraint c ON c.conrelid=t.oid
        UNION ALL
        SELECT jsonb_build_array('index', t.relname, replace(pg_get_indexdef(i.indexrelid), @schema || '.', ''))::text
          FROM tables t JOIN pg_index i ON i.indrelid=t.oid
        """;
}
