using System.Text.Json;
using Kun.Audit;
using Kun.Audit.Postgres;
using Kun.Authorization.Rbac;
using Kun.Data;
using Kun.EntityFrameworkCore;
using Kun.ModelGateway;
using Kun.Registry;
using Kun.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Kun.Platform.Host;

/// <summary>
/// 迁移 Job 先接管受支持的历史离线 schema，由受限迁移属主执行包内迁移，然后由管理员授权。
/// 审计函数属主与网关原生审计仍使用各自的角色脚本。部署侧负责创建这些角色。
/// </summary>
internal static class PlatformMigrations
{
    // 两张审计表的租户守卫都带原生审计的迁移标记（策略注释以 kun-audit-native-v1: 开头）。
    private const string NativeGuardInstalled = """
        SELECT count(*) = 2 FROM pg_catalog.pg_policy p JOIN pg_catalog.pg_class c ON c.oid = p.polrelid JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = 'plugin_kun_audit' AND c.relname IN ('audit_entries', 'audit_chain_state') AND p.polname = 'kun_tenant_guard'
          AND pg_catalog.obj_description(p.oid, 'pg_policy') LIKE @value
        """;

    internal static async Task RunAsync(WebApplication app, CancellationToken ct = default)
    {
        var services = app.Services;
        var settings = services.GetRequiredService<PlatformHostSettings>();
        var configuration = services.GetRequiredService<IConfiguration>();
        var runtime = services.GetRequiredService<PlatformRuntime>();
        var admin = settings.HasConnection("MigrationAdmin") ? settings.Connection("MigrationAdmin") : null;
        var appRole = admin is null ? null : configuration["Migrations:AppRole"] is { Length: > 0 } role ? Role(role)
            : throw new InvalidOperationException("配置了 ConnectionFiles:MigrationAdmin 时必须给出 Migrations:AppRole（应用登录的角色名）。");
        var catalog = services.GetRequiredService<IDataContextCatalog>().ContextTypes;
        await LegacyNamingMigration.MigrateAsync(admin ?? settings.Connection("Migrations"), configuration["Identity:DataProtectionKeysDirectory"], ct).ConfigureAwait(false);
        var roles = admin is null ? null : ReadRoles(runtime, configuration, appRole!);
        if (admin is not null)
            await AdoptLegacyAsync(services, catalog, admin, settings.Connection("Migrations"), roles!, ct).ConfigureAwait(false);
        await services.GetRequiredService<IDataMigrator>().MigrateAsync(ct).ConfigureAwait(false);
        await PlatformVault.MigrateAsync(configuration, app.Environment, ct).ConfigureAwait(false);
        await PlatformConnectionVault.MigrateAsync(configuration, app.Environment, ct).ConfigureAwait(false);
        if (admin is null) return;
        await GrantAsync(services, catalog, admin, appRole!, ct).ConfigureAwait(false);
        await ConfigureRolesAsync(roles!, admin, ct).ConfigureAwait(false);
    }

    private static async Task AdoptLegacyAsync(IServiceProvider services, IReadOnlyCollection<Type> catalog, string admin, string migrationConnection, RoleScripts roles, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        foreach (var type in catalog)
        {
            var context = (KunStrictDbContext)scope.ServiceProvider.GetRequiredService(type);
            // 平台专用登录的投影上下文共享业务表，迁移历史只由业务上下文登记。
            if (context is PlatformAuthzDbContext or PlatformAuditDbContext) continue;
            var lastLegacyMigration = context switch
            {
                TenancyDbContext => "20261130151154_InitialTenancy",
                AuthzDbContext => "20261130151156_InitialAuthz",
                AuditDbContext => "20261130151157_InitialAudit",
                RegistryDbContext => "20261130151130_InitialRegistry",
                ModelCatalogDbContext => "20261130143538_UpstreamCandidateModels",
                _ => null
            };
            if (lastLegacyMigration is not null)
            {
                IEnumerable<string?> policyVariants = context switch
                {
                    AuthzDbContext => [roles.Authz],
                    AuditDbContext => [roles.AuditPlatform, roles.Gateway is null ? null : NativeAuditStorage.CreateMigrationSql(roles.Gateway)],
                    _ => []
                };
                await LegacyMigrationBaseline.AdoptAsync(context, lastLegacyMigration, admin, migrationConnection, policyVariants.OfType<string>(), ct).ConfigureAwait(false);
            }
        }
    }

    private sealed record RoleScripts(string? AuditWriter, string? AuditPlatform, string? Authz, NativeAuditRoles? Gateway);

    private static RoleScripts ReadRoles(PlatformRuntime runtime, IConfiguration configuration, string appRole)
    {
        // 两个平台登录与审计同事务函数（R103 / S1-AUD-009）：角色名取自合成后的 profile（环境 overlay），审计函数属主取自 Migrations:AuditWriterRole。
        var authz = runtime.Profile.Entries.SingleOrDefault(entry => entry.Id == "authz");
        var audit = runtime.Profile.Entries.SingleOrDefault(entry => entry.Id == "audit");
        var authzRole = authz is null ? null : Text(authz.Config, "platformRole");
        var auditRole = audit is null ? null : Text(audit.Config, "chain", "platformRole");
        var writer = audit is null ? null : configuration["Migrations:AuditWriterRole"] is { Length: > 0 } value ? Role(value)
            : throw new InvalidOperationException("迁移审计同事务函数要求 Migrations:AuditWriterRole（审计函数属主，独立的 NOLOGIN 角色）。");
        var gateway = configuration.GetSection("Migrations:GatewayAudit");
        return new RoleScripts(writer is null ? null : AuditTransactionAccess.CreateMigrationSql(writer, appRole),
            auditRole is null ? null : AuditPlatformAccess.CreateMigrationSql(auditRole, writer!, appRole),
            authzRole is null ? null : AuthzPlatformAccess.CreateMigrationSql(authzRole),
            gateway.Exists() ? new NativeAuditRoles(Role(Required(gateway, "TenantRole")), Role(Required(gateway, "FunctionOwner")), Role(Required(gateway, "PlatformRole"))) : null);
    }

    private static async Task ConfigureRolesAsync(RoleScripts scripts, string admin, CancellationToken ct)
    {
        // 带原生标记的守卫包含网关分支。保留它，再由原生脚本核对既有角色和策略。
        var auditPlatform = scripts.AuditPlatform is not null && !await ExistsAsync(admin, NativeGuardInstalled, "kun-audit-native-v1:%", ct).ConfigureAwait(false)
            ? scripts.AuditPlatform : null;
        var grants = string.Concat(scripts.AuditWriter, auditPlatform, scripts.Authz);
        if (grants.Length != 0) await ExecuteAsync(admin, "BEGIN;" + grants + "COMMIT;", ct).ConfigureAwait(false);
        if (scripts.Gateway is { } roles)
        {
            await using var connection = new NpgsqlConnection(admin);
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await NativeAuditStorage.MigrateAsync(connection, roles, ct).ConfigureAwait(false);
        }
    }

    // 全部业务 schema（含随包迁移的）授给应用登录：表的增删改查与序列；迁移历史表只读（在线副本启动时核对没有待执行的迁移）。
    private static async Task GrantAsync(IServiceProvider services, IReadOnlyCollection<Type> catalog, string admin, string appRole, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        await GrantAsync(admin, catalog.Select(type => Schema((KunStrictDbContext)scope.ServiceProvider.GetRequiredService(type))).Distinct(StringComparer.Ordinal), appRole, ct)
            .ConfigureAwait(false);
    }

    private static async Task GrantAsync(string admin, IEnumerable<string> schemas, string appRole, CancellationToken ct)
    {
        foreach (var schema in schemas)
        {
            var name = Quote(schema);
            var history = await ExistsAsync(admin, "SELECT to_regclass(@value) IS NOT NULL", name + ".\"__EFMigrationsHistory\"", ct).ConfigureAwait(false);
            await ExecuteAsync(admin, $"""
                GRANT USAGE ON SCHEMA {name} TO {Quote(appRole)};
                GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA {name} TO {Quote(appRole)};
                GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA {name} TO {Quote(appRole)};
                {(history ? $"REVOKE INSERT, UPDATE, DELETE ON {name}.\"__EFMigrationsHistory\" FROM {Quote(appRole)};" : "")}
                """, ct).ConfigureAwait(false);
        }
    }

    private static string Schema(KunStrictDbContext context) => context.Model.GetDefaultSchema() ?? throw new InvalidOperationException("上下文缺少插件 schema：" + context.GetType().Name);

    private static string? Text(JsonElement config, params string[] path)
    {
        foreach (var name in path)
            if (config.ValueKind != JsonValueKind.Object || !config.TryGetProperty(name, out config)) return null;
        return config.ValueKind == JsonValueKind.String ? config.GetString() : null;
    }

    private static string Required(IConfigurationSection section, string name) =>
        section[name] is { Length: > 0 } value ? value : throw new InvalidOperationException("缺少迁移配置 " + section.Path + ":" + name + "。");

    // 角色名进 DDL：只收小写字母开头的小写字母、数字与下划线（与 Authz / Audit 的角色名校验同一口径）。
    private static string Role(string value) =>
        value is { Length: > 0 and <= 63 } && value[0] is >= 'a' and <= 'z' && value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_') ? value
            : throw new InvalidOperationException("角色名不合法：" + value);

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static async Task<bool> ExistsAsync(string connectionString, string sql, string value, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("value", value);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    private static async Task ExecuteAsync(string connectionString, string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
