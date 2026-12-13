using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Kun.Tenancy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Kun.Identity.Server;

/// <summary>
/// 登录方式（S1-IDP-053 / S1-IDP-055）：平台级设置的读写、各方式的可用状态、按登录入口给登录页的结果、邮箱域名策略、微信小程序后台凭据，以及企业单点登录的企业名称搜索。
/// </summary>
internal sealed class LoginMethodService : IDisposable
{
    /// <summary>端类型为它的客户端（公开客户端缺省就是它）用「客户端」那一列，其余用「管理端（网页）」那一列。</summary>
    internal const string DesktopDeviceType = "desktop";
    /// <summary>不可用的原因：微信扫码没在后台或部署配置里打开，或缺小程序凭据。</summary>
    internal const string WechatNotConfigured = "wechat_not_configured";
    /// <summary>不可用的原因：集成中心里这个场景没绑模板（或宿主没装投递）。</summary>
    internal const string DeliveryNotBound = "delivery_not_bound";
    /// <summary>不可用的原因：共享缓存（Redis）连不上。</summary>
    internal const string CacheUnavailable = "cache_unavailable";
    /// <summary>不可用的原因：没有可用的企业身份源（连接器）。</summary>
    internal const string NoConnector = "no_connector";
    /// <summary>不可用的原因：对应的登录渠道插件尚未挂载。</summary>
    internal const string PluginNotInstalled = "plugin_not_installed";
    /// <summary>默认企业域名的状态：没填、可用、查不到或不能登录、没有可用的身份源。</summary>
    internal const string DomainNone = "none", DomainReady = "ready", DomainUnavailable = "unavailable", DomainNoConnector = "no_connector";
    internal const int SearchResults = 10, KeywordMin = 2, KeywordMax = 64, SearchPerMinute = 30;
    private const string WechatSecretPurpose = "Kun.Identity.Wechat.AppSecret.v1";

    // 各企业自带的身份源挂在租户 scope 里，运行时没有跨 scope 列注册的口子：逐页扫租户目录，记下能登录、自带连接器的企业，
    // 结果缓存一分钟，最多看一万个租户。企业 SSO 的可用状态与企业名称搜索共用这一份。
    private const int ScanPage = 500, ScanMaxTenants = 10_000;
    private static readonly TimeSpan ScanLifetime = TimeSpan.FromMinutes(1);
    private const string CounterScript = "local n = redis.call('INCR',KEYS[1]); if n == 1 then redis.call('EXPIRE',KEYS[1],60) end; return n";

    private readonly IdentityAccountContext _context;
    private readonly SignInPipelineService _signIn;
    private readonly ScopedConnectorRegistry _registry;
    private readonly SemaphoreSlim _scan = new(1, 1);
    private readonly PartitionedRateLimiter<string> _searchLimiter;
    private readonly string _limitPrefix;
    private ScanResult? _scanned;

    internal LoginMethodService(IdentityAccountContext context, SignInPipelineService signIn, ScopedConnectorRegistry registry)
    {
        _context = context;
        _signIn = signIn;
        _registry = registry;
        _limitPrefix = "kun:identity:limit:" + Digest(context.Options.Issuer.AbsoluteUri) + ":sso-search:";
        _searchLimiter = PartitionedRateLimiter.Create<string, string>(key => RateLimitPartition.GetFixedWindowLimiter(key, _ =>
            new FixedWindowRateLimiterOptions { PermitLimit = SearchPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true }));
    }

    private sealed record ScanResult(DateTimeOffset At, IReadOnlyList<TenantDescriptor> Tenants);
    internal sealed record MethodState(bool Available, string? Reason);
    internal sealed record SsoState(MethodState State, string DefaultDomainStatus);
    /// <summary>登录页拿到的结果：入口、可用且打开的方式（顺序照设置，第一个是首选）、企业 SSO 设置、协议链接与邮箱后缀策略。</summary>
    internal sealed record Resolution(
        string Surface,
        IReadOnlyList<string> Methods,
        SsoSetting? Sso,
        TermsSetting? Terms,
        EmailLoginSetting? EmailPolicy = null);
    /// <summary>管理接口读到的一行：设置加可用状态与原因。</summary>
    internal sealed record MethodView(string Id, bool Web, bool Desktop, bool Available, string? Reason);
    internal sealed record SsoView(string? DefaultDomain, string? DomainSuffix, bool SearchEnabled, string DefaultDomainStatus, IReadOnlyList<string> EmailDomains);
    internal sealed record EmailPolicyView(bool EnterpriseOnly, IReadOnlyList<string> AllowedDomains);
    internal sealed record WechatView(bool Enabled, string? AppId, bool HasAppSecret, string EnvironmentVersion, bool QuickLoginEnabled, bool FromDeployment);
    internal sealed record RegistrationView(bool Enabled, bool Available, string? Reason);
    internal sealed record SettingsView(
        long Revision,
        IReadOnlyList<MethodView> Methods,
        SsoView Sso,
        TermsSetting Terms,
        EmailPolicyView Email,
        WechatView Wechat,
        RegistrationView Registration);

    private IDataProtector? WechatProtector =>
        _context.Plugin.Services.GetService<IDataProtectionProvider>()?.CreateProtector(WechatSecretPurpose);

    private WechatChannelOptions? DeploymentWechat =>
        _context.Plugin.Services.GetService<WechatChannelOptions>();

    private bool RequireExplicitChannelPlugins =>
        _context.Plugin.Services.GetService<IConfiguration>()?.GetValue<bool>("Identity:RequireChannelPlugins") == true;

    internal IReadOnlyList<string>? InstalledChannels()
    {
        var list = _context.Plugin.IdentityAuthChannels().List();
        if (list.Count == 0 && !RequireExplicitChannelPlugins) return null;
        return [.. list.Select(item => item.Id)];
    }

    internal bool IsChannelInstalled(string id)
    {
        var list = _context.Plugin.IdentityAuthChannels().List();
        if (list.Count == 0 && !RequireExplicitChannelPlugins) return true;
        return list.Any(item => string.Equals(item.Id, id, StringComparison.Ordinal));
    }

    internal bool IsRegistrationPluginInstalled()
    {
        var list = _context.Plugin.IdentityAuthChannels().List();
        if (list.Count == 0 && !RequireExplicitChannelPlugins) return true;
        return list.Any(item => string.Equals(item.Id, LoginMethodIds.Email, StringComparison.Ordinal) && item.SupportsRegistration);
    }

    // ---- 设置的读写 ----

    internal async Task<(long Revision, LoginMethodDocument Document)> ReadAsync(CancellationToken ct)
    {
        using var platform = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var row = await session.Context.LoginMethodConfig.AsNoTracking().SingleAsync(x => x.Id == 1, ct).ConfigureAwait(false);
        return (row.Revision, row.Revision == 0 ? LoginMethodDocument.Default : LoginMethodDocument.Parse(row.Document));
    }

    /// <summary>按读取时的修订号整份替换；修订号对不上（别人先改了）抛 CONFLICT，pointer 为 <c>#/revision</c>。</summary>
    internal async Task EditAsync(LoginMethodsInput input, CancellationToken ct)
    {
        var (currentRevision, currentDoc) = await ReadAsync(ct).ConfigureAwait(false);
        var protector = WechatProtector;
        var document = LoginMethodDocument.Normalize(
            input,
            currentDoc.Wechat,
            protector is null ? null : protector.Protect,
            DeploymentWechat,
            currentDoc.RegistrationEnabled);
        if (currentRevision != input.Revision)
            throw new ErrorException(new Error(PlatformErrors.Conflict) { Pointer = "#/revision" });
        var serialized = LoginMethodDocument.Serialize(document);
        using var platform = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var changed = await session.Context.LoginMethodConfig.Where(x => x.Id == 1 && x.Revision == input.Revision)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.Document, serialized).SetProperty(x => x.Revision, input.Revision + 1), ct).ConfigureAwait(false);
        if (changed != 1) throw new ErrorException(new Error(PlatformErrors.Conflict) { Pointer = "#/revision" });
    }

    internal async Task<SettingsView> ViewAsync(CancellationToken ct)
    {
        var (revision, document) = await ReadAsync(ct).ConfigureAwait(false);
        var sso = await SsoStateAsync(document.Sso, ct).ConfigureAwait(false);
        var methods = new List<MethodView>();
        foreach (var method in document.Methods)
        {
            var state = method.Id == LoginMethodIds.Sso ? sso.State : await StateAsync(method.Id, document, ct).ConfigureAwait(false);
            methods.Add(new(method.Id, method.Web, method.Desktop, state.Available, state.Reason));
        }
        var regInstalled = IsRegistrationPluginInstalled();
        bool regAvailable;
        string? regReason;
        if (!regInstalled)
        {
            regAvailable = false;
            regReason = PluginNotInstalled;
        }
        else
        {
            var regCodeState = await _signIn.CodeAvailabilityAsync("email", "register", ct).ConfigureAwait(false);
            regAvailable = regCodeState == SignInPipelineService.CodeAvailability.Available;
            regReason = regCodeState switch
            {
                SignInPipelineService.CodeAvailability.Available => null,
                SignInPipelineService.CodeAvailability.CacheUnavailable => CacheUnavailable,
                _ => DeliveryNotBound
            };
        }
        return new(
            revision,
            methods,
            new SsoView(document.Sso.DefaultDomain, document.Sso.DomainSuffix, document.Sso.SearchEnabled, sso.DefaultDomainStatus, document.Sso.EmailDomains ?? []),
            document.Terms,
            new EmailPolicyView(document.Email.EnterpriseOnly, document.Email.AllowedDomains ?? []),
            BuildWechatView(document.Wechat),
            new RegistrationView(document.RegistrationEnabled ?? _signIn.SelfRegistrationEnabled, regAvailable, regReason));
    }

    private WechatView BuildWechatView(WechatStoredSetting stored)
    {
        var deployment = DeploymentWechat;
        var dbConfigured = stored is { Enabled: true, AppId.Length: > 0, ProtectedAppSecret.Length: > 0 };
        if (dbConfigured)
            return new(true, stored.AppId, true, stored.EnvironmentVersion, stored.QuickLoginEnabled, false);
        if (deployment?.IsConfigured == true)
            return new(true, stored.AppId ?? deployment.AppId, true, deployment.EnvironmentVersion, stored.QuickLoginEnabled, true);
        return new(stored.Enabled, stored.AppId, !string.IsNullOrEmpty(stored.ProtectedAppSecret), stored.EnvironmentVersion, stored.QuickLoginEnabled, false);
    }

    /// <summary>解析此刻生效的微信小程序运行配置（后台数据库配置优先，未配时回退部署配置），同时要求 Redis 可用。</summary>
    internal async Task<ActiveWechatConfig?> ActiveWechatAsync(CancellationToken ct)
    {
        if (!RedisAvailable()) return null;
        var (_, document) = await ReadAsync(ct).ConfigureAwait(false);
        return ResolveWechatConfig(document.Wechat);
    }

    private ActiveWechatConfig? ResolveWechatConfig(WechatStoredSetting stored)
    {
        if (stored is { Enabled: true, AppId.Length: > 0, ProtectedAppSecret.Length: > 0 })
        {
            var protector = WechatProtector;
            var protectedSecret = stored.ProtectedAppSecret!;
            return new ActiveWechatConfig(
                stored.AppId!,
                _ =>
                {
                    try
                    {
                        var secret = protector is null ? protectedSecret : protector.Unprotect(protectedSecret);
                        return secret.Length is > 0 and <= 512
                            ? Task.FromResult(secret)
                            : throw new ErrorException(new Error(PlatformErrors.Unavailable));
                    }
                    catch (CryptographicException)
                    {
                        throw new ErrorException(new Error(PlatformErrors.Unavailable));
                    }
                },
                stored.EnvironmentVersion,
                stored.QuickLoginEnabled);
        }
        if (DeploymentWechat is { IsConfigured: true } deployment)
        {
            return new ActiveWechatConfig(
                deployment.AppId!,
                deployment.SecretAsync,
                deployment.EnvironmentVersion,
                stored.QuickLoginEnabled);
        }
        return null;
    }

    private bool RedisAvailable()
    {
        try { return _context.Plugin.Services.GetService<IConnectionMultiplexer>()?.IsConnected == true; }
        catch (RedisException) { return false; }
    }

    // ---- 登录页 ----

    /// <summary>按客户端登记的端类型分入口；不认识、没给或不能发起授权的客户端都按管理端（网页）。</summary>
    internal string SurfaceOf(string? clientId) =>
        _signIn.FindClient(clientId)?.DeviceType == DesktopDeviceType ? LoginSurfaces.Desktop : LoginSurfaces.Web;

    /// <summary>
    /// 这个入口下可用且打开的方式，顺序照设置；一个都没有时回落成账号密码，免得谁都登录不了。企业 SSO 在里面时带上它的设置：
    /// 默认企业域名只在它对应的企业能用企业 SSO 时给出，免得登录页预填一个点了也登录不了的域名。
    /// </summary>
    internal async Task<Resolution> ResolveAsync(string surface, CancellationToken ct)
    {
        var (_, document) = await ReadAsync(ct).ConfigureAwait(false);
        var methods = new List<string>();
        SsoState? sso = null;
        foreach (var method in document.Methods.Where(method => method.EnabledOn(surface)))
        {
            MethodState state;
            if (method.Id == LoginMethodIds.Sso) state = (sso = await SsoStateAsync(document.Sso, ct).ConfigureAwait(false)).State;
            else state = await StateAsync(method.Id, document, ct).ConfigureAwait(false);
            if (state.Available) methods.Add(method.Id);
        }
        if (methods.Count == 0 && IsChannelInstalled(LoginMethodIds.Password)) methods.Add(LoginMethodIds.Password);
        var ssoView = sso is { State.Available: true } && methods.Contains(LoginMethodIds.Sso)
            ? document.Sso with { DefaultDomain = sso.DefaultDomainStatus == DomainReady ? document.Sso.DefaultDomain : null } : null;
        var terms = document.Terms is { ServiceUrl: null, PrivacyUrl: null } ? null : document.Terms;
        var emailPolicy = document.Email is { EnterpriseOnly: true, AllowedDomains.Count: > 0 } ? document.Email : null;
        return new(surface, methods, ssoView, terms, emailPolicy);
    }

    // ---- 可用状态 ----

    private async Task<MethodState> StateAsync(string id, LoginMethodDocument document, CancellationToken ct)
    {
        if (!IsChannelInstalled(id))
            return new(false, PluginNotInstalled);
        switch (id)
        {
            case LoginMethodIds.Password:
                return new(true, null);
            case LoginMethodIds.Wechat:
                if (ResolveWechatConfig(document.Wechat) is null) return new(false, WechatNotConfigured);
                return RedisAvailable() ? new(true, null) : new(false, CacheUnavailable);
            case LoginMethodIds.Sms or LoginMethodIds.Email:
                return await _signIn.CodeAvailabilityAsync(id, "login", ct).ConfigureAwait(false) switch
                {
                    SignInPipelineService.CodeAvailability.Available => new(true, null),
                    SignInPipelineService.CodeAvailability.CacheUnavailable => new(false, CacheUnavailable),
                    _ => new(false, DeliveryNotBound)
                };
            default:
                return new(false, null);
        }
    }

    // 企业 SSO 可用：有对全平台开放的连接器（各企业都看得见），或默认企业域名对应的企业能用，或有能登录、自带连接器的企业。
    internal async Task<SsoState> SsoStateAsync(SsoSetting sso, CancellationToken ct)
    {
        var status = DomainNone;
        if (!IsChannelInstalled(LoginMethodIds.Sso))
            return new(new(false, PluginNotInstalled), status);
        if (sso.DefaultDomain is { } code)
        {
            var tenant = await _context.Directory.GetAsync(code, ct).ConfigureAwait(false);
            status = tenant is null || !CanSignIn(tenant) || !await _context.AllowsWorkspaceAsync(tenant.Id, ct).ConfigureAwait(false) ? DomainUnavailable : HasConnectors(tenant.Id) ? DomainReady : DomainNoConnector;
        }
        var available = HasConnectors(null) || status == DomainReady || (await TenantsWithOwnConnectorsAsync(ct).ConfigureAwait(false)).Count > 0;
        return new(new(available, available ? null : NoConnector), status);
    }

    private bool HasConnectors(Guid? tenantId) => _registry.ConnectorsIn(tenantId).List().Count > 0;

    // 与登录流水线同一口径：正常与试用的租户才能登录。
    private static bool CanSignIn(TenantDescriptor tenant) => tenant.Status is TenantStatus.Active or TenantStatus.Trial;

    // 能登录、自己 scope 里注册了连接器的企业（平台级的不算）；一分钟内的结果直接用，同一时间只有一个请求去扫。
    private async Task<IReadOnlyList<TenantDescriptor>> TenantsWithOwnConnectorsAsync(CancellationToken ct)
    {
        if (_context.Options.SingleEnterprise)
        {
            var id = await _context.BoundEnterpriseAsync(ct).ConfigureAwait(false);
            var bound = await _context.Directory.GetByIdAsync(id, ct).ConfigureAwait(false);
            return bound is not null && CanSignIn(bound) && _registry.HasOwnConnectors(id) ? [bound] : [];
        }
        if (Volatile.Read(ref _scanned) is { } cached && _context.Now - cached.At < ScanLifetime) return cached.Tenants;
        await _scan.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _scanned) is { } fresh && _context.Now - fresh.At < ScanLifetime) return fresh.Tenants;
            var found = new List<TenantDescriptor>();
            for (var offset = 0; offset < ScanMaxTenants; offset += ScanPage)
            {
                var page = await _context.Directory.ListAsync(null, offset, ScanPage, ct).ConfigureAwait(false);
                found.AddRange(page.Where(tenant => CanSignIn(tenant) && _registry.HasOwnConnectors(tenant.Id)));
                if (page.Count < ScanPage) break;
            }
            Volatile.Write(ref _scanned, new ScanResult(_context.Now, found));
            return found;
        }
        finally { _scan.Release(); }
    }

    // ---- 企业名称搜索 ----

    /// <summary>设置里打开了搜索、企业 SSO 在网页或客户端开着时才响应；关着时接口一律 404。</summary>
    internal static bool SearchOpen(LoginMethodDocument document) =>
        document.Sso.SearchEnabled && document.Methods.Any(method => method.Id == LoginMethodIds.Sso && (method.Web || method.Desktop));

    /// <summary>
    /// 名称里含关键词（不区分大小写）、能登录、自己配了连接器的企业，按名称排序，最多 10 个。平台级的连接器不算。
    /// </summary>
    internal async Task<IReadOnlyList<TenantDescriptor>> SearchAsync(string keyword, CancellationToken ct) =>
        [.. (await TenantsWithOwnConnectorsAsync(ct).ConfigureAwait(false))
            .Where(tenant => tenant.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) && _registry.HasOwnConnectors(tenant.Id))
            .OrderBy(tenant => tenant.Name, StringComparer.Ordinal).ThenBy(tenant => tenant.Code, StringComparer.Ordinal).Take(SearchResults)];

    /// <summary>按来源地址限流（每分钟 30 次）：有 Redis 时各副本共用计数；Redis 连不上时退回本副本的计数。</summary>
    internal async Task<bool> AllowSearchAsync(string address, CancellationToken ct)
    {
        var key = Digest(address);
        if (_context.Plugin.Services.GetService<IConnectionMultiplexer>() is { } redis)
        {
            try
            {
                if (redis.IsConnected)
                {
                    var count = await redis.GetDatabase().ScriptEvaluateAsync(CounterScript, [_limitPrefix + key], []).WaitAsync(ct).ConfigureAwait(false);
                    return (long)count <= SearchPerMinute;
                }
            }
            catch (RedisException) { }
            catch (TimeoutException) { }
        }
        using var lease = _searchLimiter.AttemptAcquire(key);
        return lease.IsAcquired;
    }

    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public void Dispose()
    {
        _searchLimiter.Dispose();
        _scan.Dispose();
    }
}
