using Kun.Configuration.Secrets;
using Npgsql;

namespace Kun.Platform.Host;

// 专库先由迁移账号从空库认领。平台通用密钥库使用同名密文表，不足以作为身份库的标志。
internal static class ConnectionVaultDatabase
{
    internal static async Task VerifyAsync(NpgsqlConnection db, string tenantRole, string platformRole, bool initialize, CancellationToken ct)
    {
        _ = SecretStoreStorage.ExpectedGuard(tenantRole, platformRole);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var query = new NpgsqlCommand { Connection = db, Transaction = tx };
        if (initialize)
        {
            query.CommandText = "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('qian.config.secrets:migration', 0))";
            await query.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        query.CommandText = """
            SELECT NOT EXISTS (SELECT FROM pg_catalog.pg_namespace
              WHERE nspname NOT IN ('public', 'information_schema', 'kun_identity_vault', 'plugin_qian_config_secrets')
                AND nspname NOT LIKE 'pg!_%' ESCAPE '!')
              AND NOT EXISTS (SELECT FROM pg_catalog.pg_depend d JOIN pg_catalog.pg_namespace n ON n.oid = d.refobjid
                WHERE d.refclassid = 'pg_catalog.pg_namespace'::regclass AND n.nspname = 'public'
                  AND d.classid <> 'pg_catalog.pg_default_acl'::regclass)
            """;
        if (await query.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true) throw InvalidDatabase();
        query.CommandText = "SELECT pg_catalog.to_regnamespace('kun_identity_vault') IS NOT NULL";
        if (await query.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true)
        {
            if (!initialize) throw InvalidDatabase();
            query.CommandText = "SELECT pg_catalog.to_regnamespace('plugin_qian_config_secrets') IS NULL";
            if (await query.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true) throw InvalidDatabase();
            // 两个角色已经过 ExpectedGuard 的 PostgreSQL 标识符校验。
            query.CommandText = $$"""
                CREATE SCHEMA kun_identity_vault;
                REVOKE ALL ON SCHEMA kun_identity_vault FROM PUBLIC, "{{tenantRole}}", "{{platformRole}}";
                CREATE TABLE kun_identity_vault.purpose (
                  kind text PRIMARY KEY CHECK (kind = 'kun.identity.connections.v1'), db_name name NOT NULL,
                  tenant_login name NOT NULL, platform_login name NOT NULL);
                INSERT INTO kun_identity_vault.purpose VALUES ('kun.identity.connections.v1', current_database(), '{{tenantRole}}', '{{platformRole}}');
                REVOKE ALL ON kun_identity_vault.purpose FROM PUBLIC, "{{tenantRole}}", "{{platformRole}}";
                GRANT USAGE ON SCHEMA kun_identity_vault TO "{{tenantRole}}", "{{platformRole}}";
                GRANT SELECT ON kun_identity_vault.purpose TO "{{tenantRole}}", "{{platformRole}}";
                """;
            await query.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        query.CommandText = """
            SELECT EXISTS (SELECT FROM kun_identity_vault.purpose WHERE kind = 'kun.identity.connections.v1'
              AND db_name = current_database() AND tenant_login = @tenant AND platform_login = @platform)
              AND NOT EXISTS (SELECT FROM unnest(ARRAY[@tenant, @platform]) roles(login)
                WHERE has_schema_privilege(login, 'kun_identity_vault', 'CREATE')
                   OR has_table_privilege(login, 'kun_identity_vault.purpose', 'INSERT, UPDATE, DELETE, TRUNCATE, TRIGGER'))
            """;
        query.Parameters.AddWithValue("tenant", tenantRole);
        query.Parameters.AddWithValue("platform", platformRole);
        if (await query.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true) throw InvalidDatabase();
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private static InvalidOperationException InvalidDatabase() => new("目标不是已登记的身份连接器凭据专库。");
}
