using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Kun.Identity.Server;

/// <summary>
/// 带密钥的客户端不靠浏览器结束账号会话：<c>POST /connect/session/end</c>。这是 Kun 私有的端点，不是 OIDC 标准的一部分——标准的结束会话端点
/// （<c>/connect/logout</c>）是浏览器流程，没有客户端认证这一步，照旧保留。网关（依赖方）在人点「退出登录」时服务端对服务端地调它，
/// 浏览器不离开页面，任何令牌都不进地址。
/// <list type="bullet">
/// <item>请求是表单：<c>sub</c>（账号）与 <c>sid</c>（账号会话），都取自客户端登录时验过签的 id_token。不带令牌，所以访问令牌与身份令牌过期以后照样能用。</item>
/// <item>客户端用登记的密钥认证（<c>Authorization: Basic</c> 或表单里的 <c>client_id</c> + <c>client_secret</c>，只能用一种），并且要有结束会话端点的权限。
/// 公开客户端没有密钥，不能用。</item>
/// <item>只能结束签给这个客户端的会话：它在这个会话上持有过授权才行。只签给别的客户端的会话与不存在的会话得到同一个答复，不透露会话存不存在。</item>
/// <item>幂等：会话已经结束时照样成功。吊销与浏览器里的登出走同一处（<see cref="IdentityProtocolSessions.EndAsync"/>）。</item>
/// </list>
/// 错误一律是 ErrorDetail。
/// </summary>
internal static partial class IdentityClientSessionEnd
{
    internal const string Path = "/connect/session/end";
    internal const string SwitchPath = "/connect/session/switch";
    internal const string BridgePath = "/connect/session/bridge";
    internal const string SsoLandingPath = "/connect/sso-bridge";

    /// <summary>发现文档里公布这个端点地址的元数据名（Kun 私有）；依赖方据它知道身份服务有这条路，不用另配地址。</summary>
    internal const string Metadata = "kun_session_end_endpoint";

    /// <summary>表单字段与客户端标识的长度上限；客户端密钥另有上限。与契约里登记的一致。</summary>
    internal const int MaxValueLength = 255, MaxSecretLength = 1024, MaxTargetLength = 2048;

    private const string BridgeProtectorPurpose = "kun.identity.sso-bridge.v1";
    private static readonly JsonSerializerOptions BridgeJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly ConcurrentDictionary<string, long> ActiveBridgeTickets = new(StringComparer.Ordinal);

    private sealed record SsoBridgeTicket(string Nonce, Guid PersonId, Guid SessionId, string Target, long ExpiresAtUnix);

    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(Path, (Delegate)End);
        endpoints.MapPost(SwitchPath, (Delegate)Switch);
        endpoints.MapPost(BridgePath, (Delegate)Bridge);
        endpoints.MapGet(SsoLandingPath, (Delegate)SsoLanding);
    }

    private static async Task<IResult> End(HttpContext http)
    {
        var ct = http.RequestAborted;
        if (!http.Request.HasFormContentType) return Error(PlatformErrors.UnsupportedMediaType);
        IFormCollection form;
        try { form = await http.Request.ReadFormAsync(ct).ConfigureAwait(false); }
        catch (InvalidDataException) { return Error(PlatformErrors.InputInvalid); }

        // 客户端认证只认一种方式（RFC 6749 §2.3）：请求头与表单并用的请求不合规。
        var header = http.Request.Headers.Authorization;
        if (header.Count > 0 && (form.ContainsKey("client_id") || form.ContainsKey("client_secret"))) return Error(PlatformErrors.InputInvalid);
        var options = http.RequestServices.GetRequiredService<IdentityServerOptions>();
        var applications = http.RequestServices.GetRequiredService<IOpenIddictApplicationManager>();
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Kun.Identity.Server.ClientLogout");
        (string? Id, string? Secret) credentials = header.Count > 0 ? Basic(header.Count == 1 ? header[0] : null) : (Value(form, "client_id"), Value(form, "client_secret", MaxSecretLength));
        // 只认宿主登记的、带密钥的客户端；客户端不存在、是公开客户端、密钥不对，答复都一样。
        var catalog = http.RequestServices.GetService<IdentityClientCatalog>();
        var known = credentials.Id is { } id && (catalog?.Find(id) is not null || options.Clients.Any(client => client.Application.ClientId == id));
        var application = known
            ? await applications.FindByClientIdAsync(credentials.Id!, ct).ConfigureAwait(false) : null;
        if (application is null || credentials.Secret is not { } secret ||
            !await applications.HasClientTypeAsync(application, ClientTypes.Confidential, ct).ConfigureAwait(false) ||
            !await applications.ValidateClientSecretAsync(application, secret, ct).ConfigureAwait(false))
        {
            Rejected(logger, "credentials");
            http.Response.Headers.WWWAuthenticate = "Basic";
            return Error(PlatformErrors.Unauthenticated);
        }
        if (!await applications.HasPermissionAsync(application, Permissions.Endpoints.EndSession, ct).ConfigureAwait(false))
        {
            Rejected(logger, "permission");
            return Error(PlatformErrors.AuthzDenied);
        }
        if (Value(form, "sub") is not { } subject || Value(form, "sid") is not { } sid) return Error(PlatformErrors.InputInvalid);

        // 这个客户端在这个会话上持有过授权才算数。先看还有效的（通常就在这里）；会话已经结束时授权已吊销，再看全部状态，重复调用因此照样成功。
        var authorizations = http.RequestServices.GetRequiredService<IOpenIddictAuthorizationManager>();
        var applicationId = await applications.GetIdAsync(application, ct).ConfigureAwait(false);
        if (!await HoldsAsync(authorizations, subject, applicationId!, Statuses.Valid, sid, ct).ConfigureAwait(false) &&
            !await HoldsAsync(authorizations, subject, applicationId!, null, sid, ct).ConfigureAwait(false))
        {
            Rejected(logger, "not_held");
            return Error(PlatformErrors.NotFound);
        }
        await IdentityProtocolSessions.EndAsync(http.RequestServices, options, subject, sid, ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    // 带密钥的同源网关在不销毁当前会话的前提下为当前已认证账号签发一次性身份切换选择票据（POST /connect/session/switch）。
    private static async Task<IResult> Switch(HttpContext http)
    {
        var ct = http.RequestAborted;
        http.Response.Headers.CacheControl = "private, no-store";
        if (!http.Request.HasFormContentType) return Error(PlatformErrors.UnsupportedMediaType);
        IFormCollection form;
        try { form = await http.Request.ReadFormAsync(ct).ConfigureAwait(false); }
        catch (InvalidDataException) { return Error(PlatformErrors.InputInvalid); }

        var header = http.Request.Headers.Authorization;
        if (header.Count > 0 && (form.ContainsKey("client_id") || form.ContainsKey("client_secret"))) return Error(PlatformErrors.InputInvalid);
        var options = http.RequestServices.GetRequiredService<IdentityServerOptions>();
        var applications = http.RequestServices.GetRequiredService<IOpenIddictApplicationManager>();
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Kun.Identity.Server.ClientSwitch");
        (string? Id, string? Secret) credentials = header.Count > 0 ? Basic(header.Count == 1 ? header[0] : null) : (Value(form, "client_id"), Value(form, "client_secret", MaxSecretLength));
        var catalog = http.RequestServices.GetService<IdentityClientCatalog>();
        var known = credentials.Id is { } id && (catalog?.Find(id) is not null || options.Clients.Any(client => client.Application.ClientId == id));
        var application = known
            ? await applications.FindByClientIdAsync(credentials.Id!, ct).ConfigureAwait(false) : null;
        if (application is null || credentials.Secret is not { } secret ||
            !await applications.HasClientTypeAsync(application, ClientTypes.Confidential, ct).ConfigureAwait(false) ||
            !await applications.ValidateClientSecretAsync(application, secret, ct).ConfigureAwait(false))
        {
            Rejected(logger, "switch_credentials");
            http.Response.Headers.WWWAuthenticate = "Basic";
            return Error(PlatformErrors.Unauthenticated);
        }
        if (!await applications.HasPermissionAsync(application, Permissions.Endpoints.Authorization, ct).ConfigureAwait(false))
        {
            Rejected(logger, "switch_permission");
            return Error(PlatformErrors.AuthzDenied);
        }
        if (Value(form, "sub") is not { } subject || Value(form, "sid") is not { } sid ||
            !Guid.TryParseExact(subject, "D", out var personId) || !Guid.TryParseExact(sid, "D", out var sessionId))
            return Error(PlatformErrors.InputInvalid);

        var authorizations = http.RequestServices.GetRequiredService<IOpenIddictAuthorizationManager>();
        var applicationId = await applications.GetIdAsync(application, ct).ConfigureAwait(false);
        if (!await HoldsAsync(authorizations, subject, applicationId!, Statuses.Valid, sid, ct).ConfigureAwait(false))
        {
            Rejected(logger, "switch_not_held");
            return Error(PlatformErrors.Unauthenticated);
        }
        if (http.RequestServices.GetRequiredService<IdentityAccountGate>().Service is not { } accounts)
            return Error(PlatformErrors.NotFound);
        var current = await accounts.Sessions.FindActiveAccountSessionAsync(sessionId, personId, ct).ConfigureAwait(false);
        if (current is null) return Error(PlatformErrors.Unauthenticated);
        var outcome = await accounts.SignIn.BeginSwitchAsync(current, IdentityAccountEndpoints.ContextOf(http), ct).ConfigureAwait(false);
        return await IdentityAccountEndpoints.Complete(http, outcome).ConfigureAwait(false);
    }

    // 带密钥的同源网关在跳转外部 OIDC 应用（如 OTA、MES）前，为当前已认证账号签发 30 秒单次有效的发行方 SSO Cookie 桥接票据（POST /connect/session/bridge）。
    private static async Task<IResult> Bridge(HttpContext http)
    {
        var ct = http.RequestAborted;
        http.Response.Headers.CacheControl = "private, no-store";
        if (!http.Request.HasFormContentType) return Error(PlatformErrors.UnsupportedMediaType);
        IFormCollection form;
        try { form = await http.Request.ReadFormAsync(ct).ConfigureAwait(false); }
        catch (InvalidDataException) { return Error(PlatformErrors.InputInvalid); }

        var header = http.Request.Headers.Authorization;
        if (header.Count > 0 && (form.ContainsKey("client_id") || form.ContainsKey("client_secret"))) return Error(PlatformErrors.InputInvalid);
        var options = http.RequestServices.GetRequiredService<IdentityServerOptions>();
        var applications = http.RequestServices.GetRequiredService<IOpenIddictApplicationManager>();
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Kun.Identity.Server.ClientBridge");
        (string? Id, string? Secret) credentials = header.Count > 0 ? Basic(header.Count == 1 ? header[0] : null) : (Value(form, "client_id"), Value(form, "client_secret", MaxSecretLength));
        var catalog = http.RequestServices.GetService<IdentityClientCatalog>();
        var known = credentials.Id is { } id && (catalog?.Find(id) is not null || options.Clients.Any(client => client.Application.ClientId == id));
        var application = known
            ? await applications.FindByClientIdAsync(credentials.Id!, ct).ConfigureAwait(false) : null;
        if (application is null || credentials.Secret is not { } secret ||
            !await applications.HasClientTypeAsync(application, ClientTypes.Confidential, ct).ConfigureAwait(false) ||
            !await applications.ValidateClientSecretAsync(application, secret, ct).ConfigureAwait(false))
        {
            Rejected(logger, "bridge_credentials");
            http.Response.Headers.WWWAuthenticate = "Basic";
            return Error(PlatformErrors.Unauthenticated);
        }
        if (!await applications.HasPermissionAsync(application, Permissions.Endpoints.Authorization, ct).ConfigureAwait(false))
        {
            Rejected(logger, "bridge_permission");
            return Error(PlatformErrors.AuthzDenied);
        }
        if (Value(form, "sub") is not { } subject || Value(form, "sid") is not { } sid ||
            Value(form, "target", MaxTargetLength) is not { } rawTarget ||
            !Guid.TryParseExact(subject, "D", out var personId) || !Guid.TryParseExact(sid, "D", out var sessionId) ||
            !Uri.TryCreate(rawTarget, UriKind.Absolute, out var targetUri) ||
            targetUri.Scheme is not ("http" or "https") ||
            targetUri.UserInfo.Length > 0)
            return Error(PlatformErrors.InputInvalid);

        var authorizations = http.RequestServices.GetRequiredService<IOpenIddictAuthorizationManager>();
        var applicationId = await applications.GetIdAsync(application, ct).ConfigureAwait(false);
        if (!await HoldsAsync(authorizations, subject, applicationId!, Statuses.Valid, sid, ct).ConfigureAwait(false))
        {
            Rejected(logger, "bridge_not_held");
            return Error(PlatformErrors.Unauthenticated);
        }
        if (http.RequestServices.GetRequiredService<IdentityAccountGate>().Service is not { } accounts)
            return Error(PlatformErrors.NotFound);
        var current = await accounts.Sessions.FindActiveAccountSessionAsync(sessionId, personId, ct).ConfigureAwait(false);
        if (current is null) return Error(PlatformErrors.Unauthenticated);

        if (!await IsAllowedBridgeTargetAsync(options, catalog, accounts, targetUri, current.TenantId, ct).ConfigureAwait(false))
        {
            Rejected(logger, "bridge_target_not_allowed");
            return Error(PlatformErrors.InputInvalid);
        }

        var nowUnix = accounts.Clock.GetUtcNow().ToUnixTimeSeconds();
        SweepBridgeTickets(nowUnix);
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var expiresAtUnix = nowUnix + 30;
        ActiveBridgeTickets[nonce] = expiresAtUnix;

        var protector = http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(BridgeProtectorPurpose);
        var sealedTicket = protector.Protect(JsonSerializer.Serialize(
            new SsoBridgeTicket(nonce, personId, sessionId, targetUri.AbsoluteUri, expiresAtUnix),
            BridgeJsonOptions));
        var bridgeUrl = options.Issuer.AbsoluteUri.TrimEnd('/') + SsoLandingPath + "?ticket=" + Uri.EscapeDataString(sealedTicket);
        return Results.Json(new { bridge_url = bridgeUrl }, BridgeJsonOptions);
    }

    // 浏览器顶层导航落点（GET /connect/sso-bridge?ticket=...）：原子核销一次性票据，在发行方域种植 qian.identity.signin Cookie 后 302 至目标应用，实现免二次登录 SSO。
    private static async Task<IResult> SsoLanding(HttpContext http)
    {
        var ct = http.RequestAborted;
        http.Response.Headers.CacheControl = "private, no-store";
        if (http.Request.Query["ticket"] is not { Count: 1 } tickets ||
            tickets[0] is not { Length: > 0 and <= 4096 } rawTicket)
            return Error(PlatformErrors.InputInvalid);

        if (http.RequestServices.GetRequiredService<IdentityAccountGate>().Service is not { } accounts)
            return Error(PlatformErrors.NotFound);

        SsoBridgeTicket? payload;
        try
        {
            var protector = http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(BridgeProtectorPurpose);
            payload = JsonSerializer.Deserialize<SsoBridgeTicket>(protector.Unprotect(rawTicket), BridgeJsonOptions);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return Error(PlatformErrors.Unauthenticated);
        }

        var nowUnix = accounts.Clock.GetUtcNow().ToUnixTimeSeconds();
        SweepBridgeTickets(nowUnix);
        if (payload is null ||
            string.IsNullOrEmpty(payload.Nonce) ||
            !ActiveBridgeTickets.TryRemove(payload.Nonce, out var storedExp) ||
            nowUnix > payload.ExpiresAtUnix ||
            nowUnix > storedExp ||
            !Uri.TryCreate(payload.Target, UriKind.Absolute, out var targetUri) ||
            targetUri.Scheme is not ("http" or "https") ||
            targetUri.UserInfo.Length > 0)
        {
            return Error(PlatformErrors.Unauthenticated);
        }

        var current = await accounts.Sessions.FindActiveAccountSessionAsync(payload.SessionId, payload.PersonId, ct).ConfigureAwait(false);
        var validation = current is null
            ? null
            : await accounts.Sessions.ValidateAsync(current.SessionId, current.PersonId, current.MembershipId, ct).ConfigureAwait(false);
        if (current is null || validation is null)
            return Error(PlatformErrors.Unauthenticated);

        var options = http.RequestServices.GetRequiredService<IdentityServerOptions>();
        var activeSession = current with { IdentityRevision = validation.IdentityRevision };
        await http.SignInAsync(
            options.SignInScheme,
            IdentityAccountEndpoints.CookiePrincipal(activeSession),
            new AuthenticationProperties { IsPersistent = false, ExpiresUtc = current.ExpiresAt }).ConfigureAwait(false);
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
        http.Response.Redirect(targetUri.AbsoluteUri);
        return Results.Empty;
    }

    private static async Task<bool> IsAllowedBridgeTargetAsync(
        IdentityServerOptions options,
        IdentityClientCatalog? catalog,
        IdentityAccountService accounts,
        Uri targetUri,
        Guid? sessionTenantId,
        CancellationToken ct)
    {
        if (options.AllowLoopbackHttp && (targetUri.IsLoopback || targetUri.Host is "localhost" or "127.0.0.1" or "[::1]"))
            return true;

        var authority = targetUri.GetLeftPart(UriPartial.Authority);
        if (string.Equals(options.Issuer.GetLeftPart(UriPartial.Authority), authority, StringComparison.OrdinalIgnoreCase))
            return true;

        var clients = catalog?.All ?? options.Clients;
        foreach (var client in clients)
        {
            foreach (var uri in client.Application.RedirectUris.Concat(client.Application.PostLogoutRedirectUris))
            {
                if (uri.IsAbsoluteUri &&
                    uri.Scheme is "http" or "https" &&
                    string.Equals(uri.GetLeftPart(UriPartial.Authority), authority, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return await accounts.OrgConsole.IsAllowedSsoTargetUrlAsync(targetUri, sessionTenantId, ct).ConfigureAwait(false);
    }

    private static void SweepBridgeTickets(long nowUnix)
    {
        foreach (var (key, exp) in ActiveBridgeTickets)
        {
            if (exp < nowUnix) ActiveBridgeTickets.TryRemove(key, out _);
        }
    }

    // 授权登记时记下了它所属的账号会话（授权端点写的 sid 属性）；先取全再逐个看，不在查询还开着的时候做别的事。
    private static async Task<bool> HoldsAsync(IOpenIddictAuthorizationManager authorizations, string subject, string applicationId, string? status, string sid, CancellationToken ct)
    {
        var candidates = new List<object>();
        await foreach (var authorization in authorizations.FindAsync(subject, applicationId, status, AuthorizationTypes.AdHoc, null, ct).ConfigureAwait(false)) candidates.Add(authorization);
        foreach (var authorization in candidates)
        {
            var properties = await authorizations.GetPropertiesAsync(authorization, ct).ConfigureAwait(false);
            if (properties.TryGetValue("sid", out var value) && value.ValueKind == JsonValueKind.String && value.GetString() == sid) return true;
        }
        return false;
    }

    // Authorization: Basic base64(client_id:client_secret)，两段各自按表单编码（RFC 6749 §2.3.1）。格式不对、不是 Basic 都按没有凭据处理。
    private static (string? Id, string? Secret) Basic(string? header)
    {
        if (header is null || header.Length > 4 * MaxSecretLength || !header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return default;
        string pair;
        try { pair = Encoding.UTF8.GetString(Convert.FromBase64String(header["Basic ".Length..].Trim())); }
        catch (FormatException) { return default; }
        var split = pair.IndexOf(':', StringComparison.Ordinal);
        if (split <= 0) return default;
        return (Checked(WebUtility.UrlDecode(pair[..split]), MaxValueLength), Checked(WebUtility.UrlDecode(pair[(split + 1)..]), MaxSecretLength));
    }

    private static string? Value(IFormCollection form, string name, int max = MaxValueLength) => form[name] is { Count: 1 } values ? Checked(values[0], max) : null;

    private static string? Checked(string? value, int max) => value is { Length: > 0 } && value.Length <= max && !value.Any(char.IsControl) ? value : null;

    private static KunErrorResult Error(ErrorCode code) => KunResults.Error(new Error(code));

    [LoggerMessage(EventId = 2301, Level = LogLevel.Information, Message = "客户端发起的结束登录被拒；Reason={Reason}")]
    private static partial void Rejected(ILogger logger, string reason);
}
