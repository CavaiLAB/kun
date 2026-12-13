using Kun.Core.MultiTenancy;
using Kun.EntityFrameworkCore;
using Kun.Errors;
using Kun.EventBus;
using Kun.Runtime;
using Kun.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Kun.Identity.Server;

internal sealed class IdentityAccountContext
{
    internal IdentityAccountContext(IPluginContext plugin, IdentityServerOptions options)
    {
        Plugin = plugin;
        Options = options;
        AccountOptions.Validate();
        Hasher = new Argon2idPasswordHasher(AccountOptions.Hashing);
        Tenant = plugin.Services.GetRequiredService<ITenantContext>();
        Clock = plugin.Services.GetService<TimeProvider>() ?? TimeProvider.System;
        SessionIndex = plugin.Services.GetRequiredService<ISessionIndex>();
        SessionSignal = plugin.Services.GetRequiredService<SessionSignal>();
        ConnectionRevocationSignal = plugin.Services.GetRequiredService<ConnectionRevocationSignal>();
        SystemSettings = new SystemSettingsService(this);
        ClusterObservability = new ClusterObservabilityService(this);
    }

    internal ConnectionAccessCache ConnectionTokens { get; } = new();
    internal SystemSettingsService SystemSettings { get; }
    internal ClusterObservabilityService ClusterObservability { get; }
    internal IPluginContext Plugin { get; }
    internal IdentityServerOptions Options { get; }
    internal IdentityAccountOptions AccountOptions => Options.Accounts;
    internal Argon2idPasswordHasher Hasher { get; }
    internal ITenantContext Tenant { get; }
    internal ILogger Logger => Plugin.Logger;
    internal ISessionIndex SessionIndex { get; }
    internal SessionSignal SessionSignal { get; }
    internal ConnectionRevocationSignal ConnectionRevocationSignal { get; }

    /// <summary>测试注入点：强制产生 Person 主键冲突以验证重试，不影响生产。</summary>
    internal Func<Guid> PersonIds { get; set; } = Guid.CreateVersion7;

    /// <summary>测试注入点：推进时间以验证锁定到期、票据过期与会话寿命；生产取宿主的 TimeProvider。</summary>
    internal TimeProvider Clock { get; set; }

    internal DateTimeOffset Now => Clock.GetUtcNow();

    internal ValueTask<IDataSession<IdentityDbContext>> OpenAsync(CancellationToken ct) => Plugin.Data().OpenAsync<IdentityDbContext>(ct);

    internal ITenantDirectory Directory => Plugin.Tenancy();

    internal async ValueTask<Guid> BoundEnterpriseAsync(CancellationToken ct)
    {
        using var neutral = TenantScope(null);
        await using var session = await OpenAsync(ct).ConfigureAwait(false);
        var id = await session.Context.Set<EnterpriseBindingRow>().AsNoTracking().Where(x => x.Step == 3)
            .Select(x => x.EnterpriseId).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (id == Guid.Empty || Options.DefaultEnterpriseId is { } expected && id != expected) throw Error(PlatformErrors.Unavailable);
        return id;
    }

    internal async ValueTask<bool> AllowsWorkspaceAsync(Guid id, CancellationToken ct) =>
        !Options.SingleEnterprise || id == await BoundEnterpriseAsync(ct).ConfigureAwait(false);

    internal async ValueTask<TenantDescriptor?> WorkspaceAsync(Guid id, CancellationToken ct, bool preferSpaceName = false)
    {
        if (!await AllowsWorkspaceAsync(id, ct).ConfigureAwait(false)) return null;
        var tenant = await Directory.GetByIdAsync(id, ct).ConfigureAwait(false);
        if (Options.SingleEnterprise && tenant is null) return null;
        if (tenant is not null && !preferSpaceName) return tenant;
        using var neutral = TenantScope(null);
        await using var session = await OpenAsync(ct).ConfigureAwait(false);
        var key = id.ToString("D");
        var space = await session.Context.Set<OrgSpaceRow>().AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == key, ct).ConfigureAwait(false);
        if (space is null) return tenant;
        if (tenant is not null) return tenant with { Code = space.Code, Name = space.Name };
        return space.DirectoryBacked ? null : new TenantDescriptor(id, space.Code, space.Name, TenantIsolation.Row,
            space.Status == "active" ? TenantStatus.Active : TenantStatus.Suspended);
    }

    // 集成事件的来源：调用方（如租户运营接口）已打开的作用域优先，否则以本组件的服务主体发布。
    internal static IDisposable OpenOrigin(Guid? personId = null) => EventEnvelopeScope.Begin(new EventOrigin("kun.identity",
        EventEnvelopeScope.Current?.Actor ?? (personId is { } id ? EventActor.User(id.ToString("D")) : EventActor.Service("kun.identity"))));

    internal IDisposable TenantScope(Guid? tenantId) => Tenant.BeginScope(tenantId);

    // 当前已验证的租户上下文；Membership 级操作不接受请求自带的租户。
    internal Guid RequireTenant() => Tenant.TenantId is { } id && id != Guid.Empty
        ? id : throw new ErrorException(new Error(PlatformErrors.AuthzDenied));

    internal static ErrorException Error(ErrorCode code, IReadOnlyDictionary<string, string>? args = null) => new(new Error(code, args));

    internal static bool IsUniqueViolation(DbUpdateException error) => error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    internal static string SidHash(Guid sessionId) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(sessionId.ToByteArray()))[..16];
}
