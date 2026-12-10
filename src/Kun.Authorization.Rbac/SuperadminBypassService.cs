using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Kun.Audit;
using Kun.Authorization.Rbac.Abstractions;
using Kun.Core.MultiTenancy;
using Kun.EntityFrameworkCore;
using Kun.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Kun.Authorization.Rbac;

// ADR-006 D6.3「平台超管旁路在策略中显式声明并审计」：只有平台主体经此端口显式请求、持有效 platform.superadmin、且审计写成功才放行。
// 拒绝不写审计，原因只给稳定码；审计不可用或写入失败一律拒绝。producer 是 Authz 组件自己的 global 上下文，平台链写入以它为生产方。
// 未配置专用平台登录（platform 为 null）时端口仍在，但一律拒绝：清单的 provides 是静态的，缺配置不等于放行。
internal sealed class SuperadminBypassService(IDataService data, ITenantContext tenant, IPermissionRegistry registry,
    PostgresPlatformRoleStore? platform, IPluginContext producer) : ISuperadminBypass
{
    internal const string CapabilityId = "qian.authz/superadmin.bypass";
    private static readonly Action<ILogger, Exception?> s_auditFailed = LoggerMessage.Define(
        LogLevel.Warning, new EventId(1, "SuperadminBypassAuditFailed"), "平台超管旁路的审计写入失败，已拒绝本次访问。");
    private static readonly IReadOnlyList<string> Policies = Array.AsReadOnly(["role:" + PlatformRoles.Superadmin, "bypass:" + PlatformRoles.SuperadminBypass]);

    public ValueTask<PermissionDecision> AuthorizeAsync(SuperadminAccess access, CancellationToken cancellationToken = default) =>
        AuthorizeCoreAsync(access, includePlatformGrants: false, cancellationToken);

    internal async ValueTask<PermissionDecision> AuthorizeCoreAsync(SuperadminAccess access, bool includePlatformGrants, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (platform is null) return Deny("platform_role_not_configured");
        var subject = access.Subject;
        if (subject is null || subject.TenantId is not null || subject.Kind != "user" || !Identifier(subject.Id, 200)) return Deny("invalid_subject");
        if (!PermissionCode.IsValid(access.Permission)) return Deny("invalid_permission");
        if (access.Channel is not ("ui" or "api" or "mcp" or "a2a" or "job" or "event" or "hook")) return Deny("invalid_channel");
        if (access.Resource is not null && !Identifier(access.Resource, 512)) return Deny("invalid_resource");
        // 审计链的租户键是规范 UUID；目标租户与当前租户上下文必须一致，平台资源要求无租户上下文。
        if (access.TenantId is not null && (!Guid.TryParseExact(access.TenantId, "D", out var parsed) || parsed == Guid.Empty || parsed.ToString("D") != access.TenantId))
            return Deny("invalid_tenant");
        var current = tenant.TenantId?.ToString("D");
        if (access.TenantId != current) return Deny("tenant_context_mismatch");
        if (!await RegisteredAsync(access, cancellationToken).ConfigureAwait(false)) return Deny("permission_not_registered");
        string? grantingRole = null;
        if (!await platform.IsSuperadminAsync(subject.Id, cancellationToken).ConfigureAwait(false))
        {
            if (!includePlatformGrants || access.TenantId is not null) return Deny("not_superadmin");
            var roles = await platform.AssignedRolesAsync(subject.Id, cancellationToken).ConfigureAwait(false);
            grantingRole = roles.FirstOrDefault(role => role.PlatformPermissions.Contains(access.Permission, StringComparer.Ordinal))?.Code;
            if (grantingRole is null) return Deny("permission_not_granted");
        }
        if ((tenant.TenantId?.ToString("D")) != current) return Deny("tenant_context_changed");
        if (producer.TryInject<IAuditService>(AuditDefinition.Key) is not { } audit) return Deny("audit_unavailable");
        try
        {
            var record = Record(access, grantingRole);
            if (access.TenantId is null) await audit.AppendPlatformAsync(producer, record, cancellationToken).ConfigureAwait(false);
            else await audit.AppendAsync(record, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            s_auditFailed(producer.Logger, error);
            return Deny("audit_failed");
        }
        return grantingRole is null
            ? new PermissionDecision(true, "superadmin_bypass", Policies)
            : new PermissionDecision(true, "platform_role", ["role:" + grantingRole]);
    }

    // 平台超管只读判定（S1-YUE-018）：与旁路对平台资源同一套条件——平台用户主体、无租户上下文、权限点已登记、持有效角色、审计可用——但不写审计、不放行任何操作。
    // 角色只查一次；登记按一条查询取出候选权限点在已持久化目录里的全部版本，再逐个核对活动登记（与 RegisteredAsync 的平台资源分支同口径）。
    internal async ValueTask<IReadOnlyList<string>> AllowedPlatformAsync(AuthorizationSubject subject, IReadOnlyCollection<string> permissions, CancellationToken ct, bool includePlatformGrants = false)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        if (platform is null || subject is null || subject.TenantId is not null || subject.Kind != "user" || !Identifier(subject.Id, 200)) return [];
        if (tenant.TenantId is not null) return [];
        var candidates = permissions.Where(PermissionCode.IsValid).Distinct(StringComparer.Ordinal).ToArray();
        if (candidates.Length == 0) return [];
        if (!await platform.IsSuperadminAsync(subject.Id, ct).ConfigureAwait(false))
        {
            if (!includePlatformGrants) return [];
            var roles = await platform.AssignedRolesAsync(subject.Id, ct).ConfigureAwait(false);
            candidates = candidates.Intersect(roles.SelectMany(role => role.PlatformPermissions), StringComparer.Ordinal).ToArray();
            if (candidates.Length == 0) return [];
        }
        // 审计不可用时旁路一律拒绝，页面里的任何操作都做不成，同样不交出。
        if (producer.TryInject<IAuditService>(AuditDefinition.Key) is null) return [];
        await using var session = await data.OpenAsync<AuthzDbContext>(ct).ConfigureAwait(false);
        var rows = await session.Context.Permissions.AsNoTracking().Where(row => candidates.Contains(row.Code))
            .Select(row => new { row.PluginId, row.Version, row.Code }).ToArrayAsync(ct).ConfigureAwait(false);
        var registered = rows.Where(row => row.PluginId == row.Code.Split(':')[0] && registry.Find(row.Code, row.Version) is not null)
            .Select(row => row.Code).ToHashSet(StringComparer.Ordinal);
        return Array.AsReadOnly(candidates.Where(registered.Contains).Order(StringComparer.Ordinal).ToArray());
    }

    // 租户资源：该组件策略须已装进目标租户，且权限点在当前活动登记中；平台资源：权限点须在已持久化目录的某个版本中且该版本仍处于活动登记。
    private async Task<bool> RegisteredAsync(SuperadminAccess access, CancellationToken ct)
    {
        var plugin = access.Permission.Split(':')[0];
        await using var session = await data.OpenAsync<AuthzDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        if (access.TenantId is not null)
        {
            var install = await db.PolicyInstalls.AsNoTracking().SingleOrDefaultAsync(row => row.PluginId == plugin, ct).ConfigureAwait(false);
            return install is not null && registry.Find(access.Permission, install.Version) is not null;
        }
        var versions = await db.Permissions.AsNoTracking().Where(row => row.PluginId == plugin && row.Code == access.Permission)
            .Select(row => row.Version).ToArrayAsync(ct).ConfigureAwait(false);
        return versions.Any(version => registry.Find(access.Permission, version) is not null);
    }

    private static AuditRecord Record(SuperadminAccess access, string? grantingRole)
    {
        var input = JsonSerializer.SerializeToUtf8Bytes(new[] { access.Permission, access.TenantId ?? "", access.Resource ?? "", access.Channel }, AuthzJson.Default.StringArray);
        var trace = Activity.Current?.TraceId is { } id && id != default ? id.ToHexString() : ActivityTraceId.CreateRandom().ToHexString();
        var fields = new Dictionary<string, string>
        {
            ["role"] = grantingRole ?? PlatformRoles.Superadmin,
            ["permission"] = access.Permission
        };
        if (grantingRole is null) fields["bypass"] = PlatformRoles.SuperadminBypass;
        var payload = JsonSerializer.SerializeToElement(fields, AuthzJson.Default.DictionaryStringString);
        var capability = grantingRole is null ? CapabilityId : "qian.authz/platform-role.access";
        return new AuditRecord(Guid.CreateVersion7(), access.TenantId, "user", access.Subject.Id, null, capability, "1.0.0",
            Convert.ToHexStringLower(SHA256.HashData(input)), access.Channel, access.Resource, "allowed", trace, DateTimeOffset.UtcNow, payload);
    }

    private static bool Identifier(string? value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl);
    private static PermissionDecision Deny(string reason) => new(false, reason, []);
}

// 只读判定端口的独立外观（S1-YUE-018）：持有者只能问「旁路此刻会不会放行」，拿不到旁路本身，也就不能借它放行或写审计。
internal sealed class SuperadminCheck(SuperadminBypassService bypass) : ISuperadminCheck
{
    public ValueTask<IReadOnlyList<string>> AllowedAsync(AuthorizationSubject subject, IReadOnlyCollection<string> permissions, CancellationToken cancellationToken = default) =>
        bypass.AllowedPlatformAsync(subject, permissions, cancellationToken);
}
