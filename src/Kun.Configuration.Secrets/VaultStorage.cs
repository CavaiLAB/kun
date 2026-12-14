using System.Data.Common;

namespace Kun.Configuration.Secrets;

/// <summary>保险箱独立目录的离线迁移。目录登录不得读取信封、成员连接器数据库或主密钥。</summary>
public static class VaultStorage
{
    /// <summary>仅含目录元数据的专用 schema。</summary>
    public const string Schema = "plugin_kun_vault";
    /// <summary>所有表共用的强制行级守卫名。</summary>
    public const string GuardPolicy = "vault_guard";
    /// <summary>NativeData 在两个受限登录上均须核验的表。</summary>
    public static IReadOnlyList<string> Tables { get; } = Array.AsReadOnly<string>(["entries", "keys", "operations", "versions", "bindings", "uses"]);

    /// <summary>受限角色与租户 GUC 同时匹配；角色名按密钥库相同规则验证。</summary>
    public static string ExpectedGuard(string tenantRole, string platformRole) => SecretStoreStorage.ExpectedGuard(tenantRole, platformRole);

    /// <summary>使用离线迁移连接创建目录与最小权限。两个在线角色必须专用。</summary>
    public static async Task MigrateAsync(DbConnection connection, string tenantRole, string platformRole, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var guard = ExpectedGuard(tenantRole, platformRole);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SecretStoreStorage.RequireUnrestrictedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $$"""
            SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('kun.vault:migration', 0));
            DO $check$
            BEGIN
              IF to_regnamespace('kun_identity_vault') IS NOT NULL OR EXISTS (
                SELECT FROM pg_catalog.pg_namespace n WHERE n.nspname = 'plugin_kun_config_secrets'
                AND (has_schema_privilege('{{tenantRole}}',n.oid,'USAGE') OR has_schema_privilege('{{platformRole}}',n.oid,'USAGE'))
              ) THEN RAISE EXCEPTION 'vault roles overlap'; END IF;
            END $check$;
            CREATE SCHEMA IF NOT EXISTS plugin_kun_vault;
            REVOKE ALL ON SCHEMA plugin_kun_vault FROM PUBLIC, "{{tenantRole}}", "{{platformRole}}";
            GRANT USAGE ON SCHEMA plugin_kun_vault TO "{{tenantRole}}", "{{platformRole}}";
            CREATE TABLE IF NOT EXISTS plugin_kun_vault.entries (
              tenant_id text, entry_id text NOT NULL, purpose text NOT NULL, display_name text NOT NULL,
              state text NOT NULL CHECK (state IN ('Pending','Active','Deleting','Deleted')), operation_id uuid NOT NULL,
              UNIQUE NULLS NOT DISTINCT (tenant_id, entry_id));
            ALTER TABLE plugin_kun_vault.entries ADD COLUMN IF NOT EXISTS proof_id text;
            ALTER TABLE plugin_kun_vault.entries ADD COLUMN IF NOT EXISTS proof bytea;
            CREATE TABLE IF NOT EXISTS plugin_kun_vault.keys (
              tenant_id text, entry_id text NOT NULL, name text NOT NULL, mask text NOT NULL DEFAULT '******',
              published bigint NOT NULL DEFAULT 0 CHECK (published >= 0),
              previous bigint NOT NULL DEFAULT 0, previous_until timestamptz,
              UNIQUE NULLS NOT DISTINCT (tenant_id, entry_id, name));
            CREATE TABLE IF NOT EXISTS plugin_kun_vault.operations (
              tenant_id text, entry_id text NOT NULL, operation_id uuid NOT NULL, deleting boolean NOT NULL,
              key_name text NOT NULL, expected bigint NOT NULL CHECK (expected >= 0), actor text NOT NULL,
              reason text NOT NULL, created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
              UNIQUE NULLS NOT DISTINCT (tenant_id, entry_id, operation_id, key_name));
            CREATE TABLE IF NOT EXISTS plugin_kun_vault.versions (
              tenant_id text, entry_id text NOT NULL, operation_id uuid NOT NULL, key_name text NOT NULL,
              version bigint NOT NULL CHECK (version > 0), published_at timestamptz NOT NULL DEFAULT clock_timestamp(),
              UNIQUE NULLS NOT DISTINCT (tenant_id, entry_id, operation_id, key_name));
            CREATE TABLE IF NOT EXISTS plugin_kun_vault.bindings (
              tenant_id text, entry_id text NOT NULL, key_name text NOT NULL, consumer text NOT NULL, slot text NOT NULL,
              UNIQUE NULLS NOT DISTINCT (tenant_id, entry_id, key_name, consumer, slot));
            CREATE TABLE IF NOT EXISTS plugin_kun_vault.uses (
              tenant_id text, entry_id text NOT NULL, key_name text NOT NULL, consumer text NOT NULL, version bigint NOT NULL,
              used_at timestamptz NOT NULL DEFAULT clock_timestamp());
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        foreach (var name in Tables)
        {
            command.CommandText = $$"""
                ALTER TABLE plugin_kun_vault.{{name}} ENABLE ROW LEVEL SECURITY;
                ALTER TABLE plugin_kun_vault.{{name}} FORCE ROW LEVEL SECURITY;
                DROP POLICY IF EXISTS vault_guard ON plugin_kun_vault.{{name}};
                CREATE POLICY vault_guard ON plugin_kun_vault.{{name}} AS RESTRICTIVE FOR ALL TO PUBLIC
                  USING ({{guard}}) WITH CHECK ({{guard}});
                DROP POLICY IF EXISTS vault_access ON plugin_kun_vault.{{name}};
                CREATE POLICY vault_access ON plugin_kun_vault.{{name}} FOR ALL TO "{{tenantRole}}", "{{platformRole}}"
                  USING (true) WITH CHECK (true);
                REVOKE ALL ON plugin_kun_vault.{{name}} FROM PUBLIC, "{{tenantRole}}", "{{platformRole}}";
                GRANT SELECT, INSERT ON plugin_kun_vault.{{name}} TO "{{tenantRole}}", "{{platformRole}}";
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        command.CommandText = $$"""
            GRANT UPDATE(state, operation_id, proof_id, proof) ON plugin_kun_vault.entries TO "{{tenantRole}}", "{{platformRole}}";
            GRANT UPDATE(published, previous, previous_until) ON plugin_kun_vault.keys TO "{{tenantRole}}", "{{platformRole}}";
            GRANT DELETE ON plugin_kun_vault.bindings TO "{{tenantRole}}", "{{platformRole}}";
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
