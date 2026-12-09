using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kun.Common;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Kun.Identity.Abstractions;
using Kun.Identity.AspNetCore;
using Kun.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Microsoft.IdentityModel.Tokens;

namespace Kun.Identity.Client;

/// <summary>
/// 浏览器登录事务（服务端换码，BFF）：login 生成 PKCE + state + nonce 并跳转发行方；回调先消费一次性事务（state 校验与重放拒绝，
/// PKCE 材料随事务 Cookie 用后即删），再比对 RFC 9207 的 iss、读 error，然后带原始 verifier 与 nonce 换码，建立 <c>qian.sid</c> 会话。
/// 外壳直接换码的令牌端点属于 D5 的待定方案，这里不提供。外壳只拿会话快照（GET session）与强制刷新（POST session/refresh），浏览器零令牌（S1-YUE-002）。
/// </summary>
internal static partial class IdentityClientEndpoints
{
    // OAuth 2.0 / OIDC / RFC 8707 定义的授权错误码；其余一律记为 server_error，不把发行方的任意文本带进错误详情。
    private static readonly HashSet<string> ProviderErrors = new(StringComparer.Ordinal)
    {
        "invalid_request", "unauthorized_client", "access_denied", "unsupported_response_type", "invalid_scope", "server_error", "temporarily_unavailable",
        "interaction_required", "login_required", "account_selection_required", "consent_required", "invalid_request_uri", "invalid_request_object",
        "request_not_supported", "request_uri_not_supported", "registration_not_supported", "invalid_target"
    };

    internal static Task LoginAsync(HttpContext http)
    {
        var options = http.RequestServices.GetRequiredService<IdentityClientOptions>();
        var returnTo = ReturnPath(options, http.Request.Query["returnTo"]);
        // prompt 只透传白名单里的 select_account（外壳切换租户：发行方跳同源选择页后签新授权码）；其余值不转发，也不让调用方借 none 把登录改成静默探测。
        var selectAccount = Single(http.Request.Query, "prompt") == "select_account";
        return BeginLoginAsync(http, options, returnTo, selectAccount, remember: BrowserLoginRecovery.IsDocument(http.Request));
    }

    private static async Task BeginLoginAsync(HttpContext http, IdentityClientOptions options, string returnTo, bool selectAccount, bool remember)
    {
        var services = http.RequestServices;
        string url;
        try
        {
            url = await services.GetRequiredService<ChallengeHelper>().BuildLoginUrlAsync(http, IdentityClientDefaults.ProviderName, options.RedirectUri!.AbsoluteUri,
                returnTo, options.Scope, http.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException or SecurityTokenException or TaskCanceledException && !http.RequestAborted.IsCancellationRequested)
        {
            Unavailable(http, error);
            await Error(http, PlatformErrors.BadGateway).ConfigureAwait(false);
            return;
        }
        // RFC 8707：规范模式在授权请求里带 resource，发行方据此把访问令牌受众收窄到 Resource；任意发行方模式不带。
        // Kun 的换码请求（OidcCodeExchange）与刷新不能追加参数，两者沿用授权码已绑定的资源。
        if (options.Resource is { } resource) url += "&resource=" + Uri.EscapeDataString(resource);
        if (selectAccount) url += "&prompt=select_account";
        if (remember) services.GetRequiredService<BrowserLoginRecovery>().Remember(http, url, returnTo, selectAccount);
        http.Response.Redirect(url);
    }

    // 当前会话的规范身份快照与显示名（id_token 的 name，经 Kun 会话主体带出），不含任何令牌；没有会话或令牌校验失败即 401。
    internal static async Task SessionAsync(HttpContext http)
    {
        if (http.User.Identity?.IsAuthenticated != true || http.Items[IdentityClientCurrentUser.PrincipalKey] is not Principal principal)
        {
            await Error(http, PlatformErrors.Unauthenticated).ConfigureAwait(false);
            return;
        }
        await WriteSession(http, principal, http.User.FindFirst(ClaimTypes.Name)?.Value).ConfigureAwait(false);
    }

    // 强制单飞刷新服务端访问令牌（防伪校验由 Kun Cookie 中间件对已认证的非安全方法执行）：成功回新快照；刷新失败即会话结束，401 且 Cookie 已删。
    internal static async Task SessionRefreshAsync(HttpContext http)
    {
        var services = http.RequestServices;
        if (http.User.Identity?.IsAuthenticated != true)
        {
            await Error(http, PlatformErrors.Unauthenticated).ConfigureAwait(false);
            return;
        }
        var refreshed = await services.GetRequiredService<IdentitySessionTokens>().RefreshNowAsync(http, http.RequestAborted).ConfigureAwait(false);
        var identity = refreshed is null ? null : await services.GetRequiredService<IdentityAccessTokens>().ValidateAsync(refreshed.AccessToken, sessionOnly: true, http.RequestAborted).ConfigureAwait(false);
        if (identity is null)
        {
            if (!http.Response.HasStarted) http.Response.Cookies.Delete(IdentityClientDefaults.SessionCookieName, new CookieOptions { Path = "/" });
            await Error(http, PlatformErrors.Unauthenticated).ConfigureAwait(false);
            return;
        }
        await WriteSession(http, identity.Snapshot, refreshed!.Name ?? http.User.FindFirst(ClaimTypes.Name)?.Value).ConfigureAwait(false);
    }

    private static Task WriteSession(HttpContext http, Principal principal, string? displayName) =>
        http.Response.WriteAsJsonAsync(new SessionView(principal.Subject, principal.Kind == PrincipalKind.Service ? "service" : "user", principal.TenantId, principal.MembershipId,
            principal.IdentityRevision, displayName), IdentityClientJsonContext.Default.SessionView, cancellationToken: http.RequestAborted);

    internal static async Task CallbackAsync(HttpContext http)
    {
        var services = http.RequestServices; var options = services.GetRequiredService<IdentityClientOptions>(); var ct = http.RequestAborted;
        var query = http.Request.Query;
        var state = Single(query, "state") ?? "";
        var transaction = await services.GetRequiredService<ChallengeHelper>().ConsumeAsync(http, state, ct).ConfigureAwait(false);
        var recovery = services.GetRequiredService<BrowserLoginRecovery>();
        if (transaction is null || transaction.Client != IdentityClientDefaults.ProviderName || transaction.RedirectUri != options.RedirectUri!.AbsoluteUri)
        {
            // 旧授权码始终丢弃。只有本浏览器的原始落点可以发起一次全新的 PKCE 授权。
            if (BrowserLoginRecovery.IsDocument(http.Request) && !query.ContainsKey("error") && Single(query, "code") is { Length: > 0 and <= 2048 } &&
                await recovery.TakeAsync(http, state, forRetry: true).ConfigureAwait(false) is { } destination)
            {
                var logger = Logger(http);
                Log.CallbackRejected(logger, "state");
                await BeginLoginAsync(http, options, ReturnPath(options, destination.Path), destination.SelectAccount, remember: false).ConfigureAwait(false);
            }
            else await Reject(http, "state", IdentityErrors.ConnectorStateInvalid).ConfigureAwait(false);
            return;
        }
        await recovery.TakeAsync(http, state, forRetry: false).ConfigureAwait(false);
        var runtime = services.GetRequiredService<IdentityClientRuntime>();
        IOidcClient client; OidcConfiguration discovery;
        try { client = await runtime.ClientAsync(ct).ConfigureAwait(false); discovery = await client.DiscoverAsync(ct).ConfigureAwait(false); }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException or SecurityTokenException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            Unavailable(http, error);
            await Error(http, PlatformErrors.BadGateway).ConfigureAwait(false);
            return;
        }
        var issuer = query["iss"];
        if (issuer.Count > 1 || issuer.Count == 1 && issuer[0] != discovery.Issuer || issuer.Count == 0 && (options.RequireIssuerParameter || discovery.RequiresIssuerParameter))
        {
            await Reject(http, "iss", IdentityErrors.OidcIssuerMismatch).ConfigureAwait(false);
            return;
        }
        if (query.ContainsKey("error"))
        {
            var code = Single(query, "error") is { } value && ProviderErrors.Contains(value) ? value : "server_error";
            var logger = Logger(http);
            Log.ProviderRejected(logger, code);
            await Error(http, IdentityErrors.ConnectorDenied).ConfigureAwait(false);
            return;
        }
        if (Single(query, "code") is not { Length: > 0 and <= 2048 } authorizationCode)
        {
            await Reject(http, "code", IdentityErrors.ConnectorStateInvalid).ConfigureAwait(false);
            return;
        }
        OidcTokenResponse tokens;
        try
        {
            tokens = await client.ExchangeCodeAsync(new OidcCodeExchange(authorizationCode, options.RedirectUri.AbsoluteUri, transaction.CodeVerifier, transaction.Nonce)
            { ResponseIssuer = issuer.Count == 0 ? null : issuer[0] }, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException or SecurityTokenException or ArgumentException or FormatException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            await Reject(http, "exchange:" + error.GetType().Name, IdentityErrors.OidcTokenInvalid).ConfigureAwait(false);
            return;
        }
        // 规范模式：会话建立前就确认访问令牌能投影出与 id_token 同一主体的规范身份，避免登录成功却始终无法认证。
        if (options.Resource is not null && (tokens.ValidatedPrincipal?.Identity is not ClaimsIdentity idToken ||
            await services.GetRequiredService<IdentityAccessTokens>().ValidateAsync(tokens.AccessToken, sessionOnly: true, ct).ConfigureAwait(false) is not { } identity ||
            !identity.Matches(idToken)))
        {
            await Reject(http, "access_token", IdentityErrors.OidcTokenInvalid).ConfigureAwait(false);
            return;
        }
        var previous = http.Request.Cookies[IdentityClientDefaults.SessionCookieName];
        await services.GetRequiredService<SignInHelper>().SignInAsync(http, tokens, ct).ConfigureAwait(false);
        // 新会话总是新标识；同一浏览器的旧会话随之作废，不留孤儿会话。
        if (!string.IsNullOrEmpty(previous)) await services.GetRequiredService<ISessionStore>().DeleteAsync(previous, ct).ConfigureAwait(false);
        http.Response.Redirect(transaction.ReturnUrl);
    }

    // 防伪校验由 Kun Cookie 中间件对已认证的非安全方法统一执行；没有会话时登出是幂等的空操作。
    // 规范模式（配置了 Resource，对接 Kun 的身份服务）缺省连身份服务里的那次登录一起结束：先服务端对服务端地请身份服务结束这个会话对应的账号会话
    // （表单只有登录时验过签的 sub 与 sid，客户端用自己的密钥认证；不带任何令牌，浏览器也不离开页面），成了再删本地会话与 Cookie。
    //   - 身份服务答复已结束，或者答复这个客户端名下没有这个会话：那边没有可结束的了，照常清本地。
    //   - 身份服务连不上或答复异常：那次登录结束了没有不知道，回 BAD_GATEWAY、本地会话保留，页面提示重试，不让人以为已经退干净。
    //   - 走不了这条路（身份服务的发现文档没有公布这个端点，或者本客户端是没有密钥的公开客户端）：只结束本地会话，记一条警告。
    // 任意发行方模式（没配 Resource）不假定对面是 Kun 的身份服务，保持只结束本地会话。
    internal static async Task LogoutAsync(HttpContext http)
    {
        var services = http.RequestServices; var options = services.GetRequiredService<IdentityClientOptions>(); var ct = http.RequestAborted;
        if (options.Resource is not null && await ProviderSessionAsync(http, options, ct).ConfigureAwait(false) is { } session)
        {
            OidcSessionEndResult result;
            try
            {
                var client = await services.GetRequiredService<IdentityClientRuntime>().ClientAsync(ct).ConfigureAwait(false);
                result = await client.EndSessionAsync(session.UserId, session.ProviderSessionId!, ct).ConfigureAwait(false);
            }
            catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException or SecurityTokenException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                Unavailable(http, error);
                await Error(http, PlatformErrors.BadGateway).ConfigureAwait(false);
                return;
            }
            if (result == OidcSessionEndResult.NotSupported)
            {
                var logger = Logger(http);
                Log.ProviderLogoutUnsupported(logger);
            }
        }
        await services.GetRequiredService<SignInHelper>().SignOutAsync(http, ct).ConfigureAwait(false);
        http.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    // 这次请求带着的、还存活的本地会话，且它记着本发行方的会话标识；否则没有可请身份服务结束的东西。
    // 只在 Kun 的 Cookie 中间件认出了这个会话时才算：认出来的非安全方法都校验过防伪令牌，跨站请求触发不了身份服务那边的退出。
    private static async Task<SessionData?> ProviderSessionAsync(HttpContext http, IdentityClientOptions options, CancellationToken ct)
    {
        if (!http.Items.ContainsKey(LogoutSessionKey) && http.User.Identity?.IsAuthenticated != true) return null;
        if (http.Request.Cookies[IdentityClientDefaults.SessionCookieName] is not { Length: > 0 } id) return null;
        var session = await http.RequestServices.GetRequiredService<ISessionStore>().GetAsync(id, ct).ConfigureAwait(false);
        return session is { ProviderSessionId.Length: > 0, UserId.Length: > 0 } && session.Issuer?.TrimEnd('/') == options.Issuer ? session : null;
    }

    /// <summary>登出端点的标记：规范模式的中间件据它不为登出请求取访问令牌。</summary>
    internal sealed class LogoutEndpoint;

    /// <summary>规范模式的中间件在登出请求上留的记号：Kun 的 Cookie 中间件认出了会话（防伪已校验）。</summary>
    internal static readonly object LogoutSessionKey = new();

    internal static async Task CsrfAsync(HttpContext http)
    {
        if (http.User.Identity?.IsAuthenticated != true)
        {
            await Error(http, PlatformErrors.Unauthenticated).ConfigureAwait(false);
            return;
        }
        var tokens = http.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(http);
        var proof = BrowserBinding(http)?.Issue(tokens.RequestToken!, ConnectionProtector(http).Protect);
        await http.Response.WriteAsJsonAsync(new CsrfToken(tokens.HeaderName ?? IdentityClientDefaults.AntiforgeryHeader, tokens.RequestToken!, proof),
            IdentityClientJsonContext.Default.CsrfToken, cancellationToken: http.RequestAborted).ConfigureAwait(false);
    }

    private static IDataProtector ConnectionProtector(HttpContext http) =>
        http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector("kun.connections.gateway-view.v1");

    private static ConnectionBrowserBinding? BrowserBinding(HttpContext http)
    {
        if (http.User.Identity is not ClaimsIdentity { AuthenticationType: IdentityClientDefaults.SessionScheme } user) return null;
        return Guid.TryParseExact(user.FindFirst(ClaimTypes.NameIdentifier)?.Value, "D", out var person) &&
            Guid.TryParseExact(user.FindFirst(IdentityClaimNames.SessionId)?.Value, "D", out var session) &&
            Guid.TryParseExact(user.FindFirst(IdentityClaimNames.TenantId)?.Value, "D", out var tenant) &&
            Guid.TryParseExact(user.FindFirst(IdentityClaimNames.MembershipId)?.Value, "D", out var member) &&
            long.TryParse(user.FindFirst(IdentityClaimNames.IdentityRevision)?.Value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var revision) ? new(person, session, tenant, member, revision) : null;
    }

    internal static bool ValidConnectionView(HttpContext http)
    {
        if (!http.Request.Path.StartsWithSegments("/api/connections/admin") || HttpMethods.IsGet(http.Request.Method) ||
            HttpMethods.IsHead(http.Request.Method) || HttpMethods.IsOptions(http.Request.Method)) return true;
        // 显式 Authorization 由网关走独立的访问令牌路径；此处只约束已认出的浏览器会话。
        if (http.Request.Headers.ContainsKey("Authorization") || http.User.Identity is not { AuthenticationType: IdentityClientDefaults.SessionScheme }) return true;
        return http.Request.Headers[IdentityClientDefaults.AntiforgeryHeader] is { Count: 1 } csrf &&
            http.Request.Headers[ConnectionBrowserBinding.Header] is { Count: 1 } proof &&
            BrowserBinding(http)?.Matches(csrf[0], proof[0], ConnectionProtector(http).Unprotect) == true;
    }

    // returnTo：同源相对路径，解码后不得含 . / .. 段（浏览器会先归一化路径，否则可绕过白名单）；白名单按路径段前缀匹配；不合法时回缺省落点。
    internal static string ReturnPath(IdentityClientOptions options, StringValues values)
    {
        if (values.Count != 1 || !IdentityClientOptions.IsLocalPath(values[0])) return options.DefaultReturnPath;
        var value = values[0]!;
        var end = value.IndexOfAny(['?', '#']);
        string path;
        try { path = Uri.UnescapeDataString(end < 0 ? value : value[..end]); }
        catch (UriFormatException) { return options.DefaultReturnPath; }
        if (!IdentityClientOptions.IsLocalPath(path) || path.Split('/').Any(segment => segment is "." or "..")) return options.DefaultReturnPath;
        return options.AllowedReturnPaths.Count == 0 || options.AllowedReturnPaths.Any(prefix => prefix == "/" || path == prefix.TrimEnd('/') ||
            path.StartsWith(prefix.TrimEnd('/') + "/", StringComparison.Ordinal)) ? value : options.DefaultReturnPath;
    }

    private static string? Single(IQueryCollection query, string name) => query[name] is { Count: 1 } values ? values[0] : null;

    private static Task Reject(HttpContext http, string reason, ErrorCode code)
    {
        var logger = Logger(http);
        Log.CallbackRejected(logger, reason);
        if (code == IdentityErrors.ConnectorStateInvalid && BrowserLoginRecovery.IsDocument(http.Request))
            return BrowserLoginRecovery.ShowRestartAsync(http, http.RequestServices.GetRequiredService<IdentityClientOptions>().LoginPath);
        return Error(http, code);
    }

    private static Task Error(HttpContext http, ErrorCode code, IReadOnlyDictionary<string, string>? args = null) =>
        KunResults.Error(new Error(code, args)).ExecuteAsync(http);

    private static void Unavailable(HttpContext http, Exception error)
    {
        var logger = Logger(http);
        var type = error.GetType().Name;
        Log.ProviderUnavailable(logger, type);
    }

    private static ILogger Logger(HttpContext http) => http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Kun.Identity.Client");

    private static partial class Log
    {
        [LoggerMessage(EventId = 40, Level = LogLevel.Information, Message = "Identity Client 拒绝登录回调；reason={Reason}。")]
        internal static partial void CallbackRejected(ILogger logger, string reason);
        [LoggerMessage(EventId = 41, Level = LogLevel.Warning, Message = "Identity Client 无法访问发行方；error_type={ErrorType}。")]
        internal static partial void ProviderUnavailable(ILogger logger, string errorType);
        [LoggerMessage(EventId = 42, Level = LogLevel.Information, Message = "Identity Client 收到发行方的授权错误；error={Error}。")]
        internal static partial void ProviderRejected(ILogger logger, string error);
        [LoggerMessage(EventId = 43, Level = LogLevel.Warning, Message = "Identity Client 没法请发行方结束登录（发行方没有公布结束会话的端点，或者本客户端没有密钥），只结束了本地会话。")]
        internal static partial void ProviderLogoutUnsupported(ILogger logger);
    }
}

internal sealed record CsrfToken(string HeaderName, string Token, [property: JsonPropertyName("connection_context")] string? ConnectionContext);

/// <summary>GET {PathPrefix}/session 的响应：规范身份快照字段加显示名；不含令牌、会话标识或 Cookie 值。</summary>
internal sealed record SessionView(string Subject, string Kind, string? TenantId, string? MembershipId, long? IdentityRevision, string? DisplayName);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(CsrfToken))]
[JsonSerializable(typeof(SessionView))]
[JsonSerializable(typeof(ConsoleCsrfToken))]
[JsonSerializable(typeof(ConsoleUpstreamCsrf))]
internal sealed partial class IdentityClientJsonContext : JsonSerializerContext;
