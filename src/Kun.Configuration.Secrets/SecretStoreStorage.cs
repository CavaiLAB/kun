using System.Data.Common;

namespace Kun.Configuration.Secrets;

/// <summary>
/// 加密表的离线迁移与固定 RLS 声明。在线的密钥库不执行 DDL；宿主把 <see cref="Schema"/>、<see cref="Table"/>、
/// <see cref="GuardPolicy"/> 与 <see cref="ExpectedGuard"/> 声明进两条 NativeData 绑定（租户、平台），由 NativeData 逐字核对。
/// </summary>
public static class SecretStoreStorage
{
    /// <summary>独立 schema。</summary>
    public const string Schema = "plugin_kun_config_secrets";
    /// <summary>每个密钥版本一行的表。</summary>
    public const string Table = "secret_versions";
    /// <summary>固定的 restrictive 策略名。</summary>
    public const string GuardPolicy = "secrets_guard";

    /// <summary>
    /// PostgreSQL 16 规范化后的守卫表达式：租户登录只见当前租户 GUC 的行，平台登录只见 tenant_id 为空的行、且不能带租户 GUC。
    /// 期望值来自这里的固定源码，不能从当前数据库读出来回填。
    /// </summary>
    public static string ExpectedGuard(string tenantRole, string platformRole)
    {
        CheckRoles(tenantRole, platformRole);
        return "(((CURRENT_USER = '" + tenantRole + "'::name) AND (tenant_id = NULLIF(current_setting('app.current_tenant_id'::text, true), ''::text))) OR " +
            "((CURRENT_USER = '" + platformRole + "'::name) AND (tenant_id IS NULL) AND (NULLIF(current_setting('app.current_tenant_id'::text, true), ''::text) IS NULL)))";
    }

    /// <summary>
    /// 用独立的迁移连接建 schema、表、索引与策略，并给两个受限登录授权；不建角色、不读不设口令，可以重复执行。
    /// 两个登录只有 SELECT、INSERT、DELETE 与 key_id、wrapped_key 两列的 UPDATE（重新包裹用），没有建表、TRUNCATE 与 TRIGGER；
    /// 重跑时先收回两个登录原有的权限再授，旧版本授过的列权限不会留下。
    /// </summary>
    public static async Task MigrateAsync(DbConnection connection, string tenantRole, string platformRole, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var guard = ExpectedGuard(tenantRole, platformRole);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await RequireUnrestrictedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $$"""
            SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('kun.config.secrets:migration', 0));
            CREATE SCHEMA IF NOT EXISTS plugin_kun_config_secrets;
            REVOKE ALL ON SCHEMA plugin_kun_config_secrets FROM PUBLIC;
            CREATE TABLE IF NOT EXISTS plugin_kun_config_secrets.mount_configuration
              (singleton boolean PRIMARY KEY CHECK (singleton), digest bytea NOT NULL);
            INSERT INTO plugin_kun_config_secrets.mount_configuration VALUES (true, pg_catalog.sha256(''::bytea)) ON CONFLICT DO NOTHING;
            CREATE TABLE IF NOT EXISTS plugin_kun_config_secrets.mounted_references (digest bytea PRIMARY KEY);
            REVOKE ALL ON plugin_kun_config_secrets.mount_configuration, plugin_kun_config_secrets.mounted_references
              FROM PUBLIC, "{{tenantRole}}", "{{platformRole}}";
            GRANT SELECT ON plugin_kun_config_secrets.mount_configuration TO "{{tenantRole}}", "{{platformRole}}";
            CREATE TABLE IF NOT EXISTS plugin_kun_config_secrets.master_key_checks (
              key_id text PRIMARY KEY, wrapped_check bytea NOT NULL);
            REVOKE ALL ON plugin_kun_config_secrets.master_key_checks FROM PUBLIC, "{{tenantRole}}", "{{platformRole}}";
            GRANT SELECT ON plugin_kun_config_secrets.master_key_checks TO "{{tenantRole}}", "{{platformRole}}";
            CREATE TABLE IF NOT EXISTS plugin_kun_config_secrets.secret_versions (
              id uuid PRIMARY KEY,
              tenant_id text CHECK (tenant_id ~ '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'),
              scope text NOT NULL CHECK (scope IN ('platform', 'tenant', 'dev')),
              path text NOT NULL CHECK (length(path) BETWEEN 1 AND 512),
              version bigint NOT NULL CHECK (version > 0),
              state text NOT NULL CHECK (state IN ('current', 'previous')),
              algorithm text NOT NULL CHECK (length(algorithm) BETWEEN 1 AND 64),
              key_id text NOT NULL CHECK (length(key_id) BETWEEN 1 AND 64),
              wrapped_key bytea NOT NULL,
              nonce bytea NOT NULL,
              ciphertext bytea NOT NULL,
              created_at timestamptz NOT NULL DEFAULT now(),
              CHECK ((scope = 'tenant') = (tenant_id IS NOT NULL)));
            CREATE UNIQUE INDEX IF NOT EXISTS ux_secret_versions_version
              ON plugin_kun_config_secrets.secret_versions (tenant_id, scope, path, version) NULLS NOT DISTINCT;
            CREATE UNIQUE INDEX IF NOT EXISTS ux_secret_versions_current
              ON plugin_kun_config_secrets.secret_versions (tenant_id, scope, path) NULLS NOT DISTINCT WHERE state = 'current';
            CREATE INDEX IF NOT EXISTS ix_secret_versions_key_id ON plugin_kun_config_secrets.secret_versions (key_id);
            ALTER TABLE plugin_kun_config_secrets.secret_versions ENABLE ROW LEVEL SECURITY;
            ALTER TABLE plugin_kun_config_secrets.secret_versions FORCE ROW LEVEL SECURITY;
            DROP POLICY IF EXISTS secrets_guard ON plugin_kun_config_secrets.secret_versions;
            CREATE POLICY secrets_guard ON plugin_kun_config_secrets.secret_versions AS RESTRICTIVE FOR ALL TO PUBLIC
              USING ({{guard}}) WITH CHECK ({{guard}});
            DROP POLICY IF EXISTS secrets_access ON plugin_kun_config_secrets.secret_versions;
            CREATE POLICY secrets_access ON plugin_kun_config_secrets.secret_versions FOR ALL TO "{{tenantRole}}", "{{platformRole}}"
              USING (true) WITH CHECK (true);
            REVOKE ALL ON plugin_kun_config_secrets.secret_versions FROM PUBLIC;
            REVOKE ALL ON plugin_kun_config_secrets.secret_versions FROM "{{tenantRole}}", "{{platformRole}}";
            REVOKE ALL (id, tenant_id, scope, path, version, state, algorithm, key_id, wrapped_key, nonce, ciphertext, created_at)
              ON plugin_kun_config_secrets.secret_versions FROM PUBLIC, "{{tenantRole}}", "{{platformRole}}";
            {{SecretVersionHistory.Migration(guard, tenantRole, platformRole)}}
            CREATE TABLE IF NOT EXISTS plugin_kun_config_secrets.operation_receipts (
              tenant_id text, scope text NOT NULL CHECK (scope IN ('tenant','platform')),
              path text NOT NULL CHECK (length(path) BETWEEN 1 AND 512), operation_id uuid NOT NULL,
              operation text NOT NULL CHECK (operation IN ('write','rotate','delete')),
              expected_version bigint NOT NULL CHECK (expected_version >= 0),
              actual_version bigint NOT NULL CHECK (actual_version > 0),
              committed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
              CHECK ((scope = 'tenant') = (tenant_id IS NOT NULL)),
              CHECK (actual_version = expected_version + CASE WHEN operation = 'delete' THEN 0 ELSE 1 END),
              UNIQUE NULLS NOT DISTINCT (tenant_id, scope, path, operation_id));
            ALTER TABLE plugin_kun_config_secrets.operation_receipts ENABLE ROW LEVEL SECURITY;
            ALTER TABLE plugin_kun_config_secrets.operation_receipts FORCE ROW LEVEL SECURITY;
            DROP POLICY IF EXISTS secrets_guard ON plugin_kun_config_secrets.operation_receipts;
            CREATE POLICY secrets_guard ON plugin_kun_config_secrets.operation_receipts AS RESTRICTIVE FOR ALL TO PUBLIC
              USING ({{guard}}) WITH CHECK ({{guard}});
            DROP POLICY IF EXISTS secrets_access ON plugin_kun_config_secrets.operation_receipts;
            CREATE POLICY secrets_access ON plugin_kun_config_secrets.operation_receipts FOR ALL TO "{{tenantRole}}", "{{platformRole}}"
              USING (true) WITH CHECK (true);
            REVOKE ALL ON plugin_kun_config_secrets.operation_receipts FROM PUBLIC, "{{tenantRole}}", "{{platformRole}}";
            GRANT SELECT, INSERT ON plugin_kun_config_secrets.operation_receipts TO "{{tenantRole}}", "{{platformRole}}";
            GRANT USAGE ON SCHEMA plugin_kun_config_secrets TO "{{tenantRole}}", "{{platformRole}}";
            GRANT SELECT, INSERT, DELETE ON plugin_kun_config_secrets.secret_versions TO "{{tenantRole}}", "{{platformRole}}";
            GRANT UPDATE (key_id, wrapped_key) ON plugin_kun_config_secrets.secret_versions TO "{{tenantRole}}", "{{platformRole}}";
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 换主密钥时的核对口，给离线的迁移连接用：按主密钥编号统计整张表的行数，跨租户。表开了 FORCE RLS、守卫只认两个登录，
    /// 所以先确认当前连接能绕过行级安全（超级用户或 BYPASSRLS），不能就抛 <see cref="InvalidOperationException"/>，不会返回 0；
    /// 查询时还关掉 row_security，万一绕不过去由 PostgreSQL 报错，不会悄悄少算。撤下旧编号以前用它确认旧编号的行数为 0。
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, long>> CountRowsByKeyIdAsync(DbConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await RequireUnrestrictedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT key_id, count(*) FROM plugin_kun_config_secrets.secret_versions GROUP BY key_id ORDER BY key_id";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) counts.Add(reader.GetString(0), reader.GetInt64(1));
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return counts;
    }

    /// <summary>用离线迁移连接原子登记本部署的整份挂载引用；与现有密文冲突时全部回滚。</summary>
    public static Task ConfigureMountedReferencesAsync(DbConnection connection, IEnumerable<string> references, CancellationToken cancellationToken = default) =>
        SecretMountRegistry.ConfigureAsync(connection, references, cancellationToken);

    /// <summary>从旧库切换时，先确认所有现存行的编号均由部署方提供，再逐一登记或验证。可安全重跑，须在恢复流量以前完成。</summary>
    public static async Task RegisterMasterKeysAsync(DbConnection connection, IReadOnlyCollection<ISecretMasterKey> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var byId = keys.ToDictionary(key => key.CurrentKeyId, StringComparer.Ordinal);
        var counts = await CountRowsByKeyIdAsync(connection, cancellationToken).ConfigureAwait(false);
        if (byId.Count == 0 || counts.Keys.Any(id => !byId.ContainsKey(id)))
            throw new InvalidOperationException("须提供目前仍有密文的全部主密钥编号。");
        foreach (var key in byId.Values)
            await RegisterMasterKeyAsync(connection, key, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>由离线迁移连接登记或复核当前主密钥编号。每个编号只登记一次，后续启动使用原有检查值。</summary>
    public static Task RegisterMasterKeyAsync(DbConnection connection, ISecretMasterKey masterKey, CancellationToken cancellationToken = default) =>
        SecretMasterKeyRegistration.RegisterAsync(connection, masterKey, cancellationToken);

    internal static async Task RequireUnrestrictedAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
    {
        await using (var bypass = connection.CreateCommand())
        {
            bypass.Transaction = transaction;
            bypass.CommandText = "SELECT r.rolsuper OR r.rolbypassrls FROM pg_catalog.pg_roles r WHERE r.rolname = current_user";
            if (await bypass.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
                throw new InvalidOperationException("核对主密钥编号要用能绕过行级安全的迁移连接（超级用户或 BYPASSRLS）；当前连接受行级安全限制，数不全整张表。");
        }
        await using (var off = connection.CreateCommand())
        {
            off.Transaction = transaction;
            off.CommandText = "SET LOCAL row_security = off";
            await off.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static void CheckRoles(string tenantRole, string platformRole)
    {
        if (!Role(tenantRole) || !Role(platformRole) || tenantRole == platformRole)
            throw new ArgumentException("密钥库的两个登录角色名无效或相同。", nameof(tenantRole));
    }
    private static bool Role(string? role) => role is { Length: > 0 and <= 63 } && role[0] is >= 'a' and <= 'z' &&
        role.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '_');
}
