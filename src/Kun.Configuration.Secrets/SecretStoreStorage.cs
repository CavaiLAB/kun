using System.Data.Common;

namespace Kun.Configuration.Secrets;

/// <summary>
/// 加密表的离线迁移与固定 RLS 声明。在线的密钥库不执行 DDL；宿主把 <see cref="Schema"/>、<see cref="Table"/>、
/// <see cref="GuardPolicy"/> 与 <see cref="ExpectedGuard"/> 声明进两条 NativeData 绑定（租户、平台），由 NativeData 逐字核对。
/// </summary>
public static class SecretStoreStorage
{
    /// <summary>独立 schema。</summary>
    public const string Schema = "plugin_qian_config_secrets";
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
    /// 两个登录只有 SELECT、INSERT、DELETE 与 state、key_id、wrapped_key 三列的 UPDATE，没有建表、TRUNCATE 与 TRIGGER。
    /// </summary>
    public static async Task MigrateAsync(DbConnection connection, string tenantRole, string platformRole, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var guard = ExpectedGuard(tenantRole, platformRole);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $$"""
            SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('qian.config.secrets:migration', 0));
            CREATE SCHEMA IF NOT EXISTS plugin_qian_config_secrets;
            REVOKE ALL ON SCHEMA plugin_qian_config_secrets FROM PUBLIC;
            CREATE TABLE IF NOT EXISTS plugin_qian_config_secrets.secret_versions (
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
              ON plugin_qian_config_secrets.secret_versions (tenant_id, scope, path, version) NULLS NOT DISTINCT;
            CREATE UNIQUE INDEX IF NOT EXISTS ux_secret_versions_current
              ON plugin_qian_config_secrets.secret_versions (tenant_id, scope, path) NULLS NOT DISTINCT WHERE state = 'current';
            CREATE INDEX IF NOT EXISTS ix_secret_versions_key_id ON plugin_qian_config_secrets.secret_versions (key_id);
            ALTER TABLE plugin_qian_config_secrets.secret_versions ENABLE ROW LEVEL SECURITY;
            ALTER TABLE plugin_qian_config_secrets.secret_versions FORCE ROW LEVEL SECURITY;
            DROP POLICY IF EXISTS secrets_guard ON plugin_qian_config_secrets.secret_versions;
            CREATE POLICY secrets_guard ON plugin_qian_config_secrets.secret_versions AS RESTRICTIVE FOR ALL TO PUBLIC
              USING ({{guard}}) WITH CHECK ({{guard}});
            DROP POLICY IF EXISTS secrets_access ON plugin_qian_config_secrets.secret_versions;
            CREATE POLICY secrets_access ON plugin_qian_config_secrets.secret_versions FOR ALL TO "{{tenantRole}}", "{{platformRole}}"
              USING (true) WITH CHECK (true);
            REVOKE ALL ON plugin_qian_config_secrets.secret_versions FROM PUBLIC;
            GRANT USAGE ON SCHEMA plugin_qian_config_secrets TO "{{tenantRole}}", "{{platformRole}}";
            GRANT SELECT, INSERT, DELETE ON plugin_qian_config_secrets.secret_versions TO "{{tenantRole}}", "{{platformRole}}";
            GRANT UPDATE (state, key_id, wrapped_key) ON plugin_qian_config_secrets.secret_versions TO "{{tenantRole}}", "{{platformRole}}";
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void CheckRoles(string tenantRole, string platformRole)
    {
        if (!Role(tenantRole) || !Role(platformRole) || tenantRole == platformRole)
            throw new ArgumentException("密钥库的两个登录角色名无效或相同。", nameof(tenantRole));
    }
    private static bool Role(string? role) => role is { Length: > 0 and <= 63 } && role[0] is >= 'a' and <= 'z' &&
        role.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '_');
}
