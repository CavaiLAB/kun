using System.Buffers;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Kun.Identity.Abstractions;
using Kun.Identity.AspNetCore;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace Kun.Identity.Client;

/// <summary>
/// 同源管理端认证 BFF 端点（<c>{PathPrefix}/identity/*</c>）：让网关托管的管理端在不发生跨源顶层跳转的前提下完成首次超管初始化、
/// 登录渠道协商与登录提交；当身份服务返回 <c>authenticated</c> 时，服务端在本次请求内用瞬时账号 Cookie 走完标准 OIDC PKCE 授权码换取，
/// 签发网关同源 <c>kun.sid</c> HttpOnly 会话，浏览器侧继续保持零令牌。仅在配置了 <see cref="IdentityClientOptions.Resource"/> 与
/// <see cref="IdentityClientOptions.RedirectUri"/> 的规范模式下映射。
/// </summary>
internal static partial class IdentityClientConsoleEndpoints
{
    private static readonly string[] ProbeCookies = ["kun.probe.postgres", "kun.probe.redis"];
    private const int MaxBodyBytes = 16 * 1024;
    private const string UpstreamPrefix = "/api/identity";
    private const string ChangePasswordPath = UpstreamPrefix + "/login/password";

    internal sealed class ConsoleAuthEndpoint;

    internal static void Map(IEndpointRouteBuilder endpoints, IdentityClientOptions options)
    {
        if (options.RedirectUri is null || options.Resource is null) return;
        var mark = new ConsoleAuthEndpoint();
        var prefix = options.PathPrefix + "/identity";
        endpoints.MapGet(prefix + "/csrf", (RequestDelegate)CsrfAsync).AllowAnonymous().WithMetadata(mark);
        endpoints.MapGet(prefix + "/setup", (RequestDelegate)(http => ForwardGetAsync(http, UpstreamPrefix + "/setup", preserveClientOrigin: true))).AllowAnonymous().WithMetadata(mark);
        endpoints.MapPost(prefix + "/setup", (RequestDelegate)(http => ForwardPostAsync(http, UpstreamPrefix + "/setup", injectClientId: false, completeSignIn: false, preserveClientOrigin: true))).AllowAnonymous().WithMetadata(mark);
        endpoints.MapPost(prefix + "/setup/probe", (RequestDelegate)(http => ForwardPostAsync(http, UpstreamPrefix + "/setup/probe", injectClientId: false, completeSignIn: false, preserveClientOrigin: true))).AllowAnonymous().WithMetadata(mark);
        endpoints.MapPost(prefix + "/setup/directories", (RequestDelegate)(http => ForwardPostAsync(http, UpstreamPrefix + "/setup/directories", injectClientId: false, completeSignIn: false, preserveClientOrigin: true))).AllowAnonymous().WithMetadata(mark);
        endpoints.MapGet(prefix + "/login-methods", (RequestDelegate)LoginMethodsAsync).AllowAnonymous().WithMetadata(mark);
        endpoints.MapGet(prefix + "/captcha", (RequestDelegate)(http => ForwardGetAsync(http, UpstreamPrefix + "/captcha"))).AllowAnonymous().WithMetadata(mark);
        endpoints.MapGet(prefix + "/connectors", (RequestDelegate)(http => ForwardGetAsync(http, UpstreamPrefix + "/connectors" + OptionalSingleQuery(http.Request.Query, "tenant")))).AllowAnonymous().WithMetadata(mark);
        endpoints.MapGet(prefix + "/sso/enterprises", (RequestDelegate)(http => ForwardGetAsync(http, UpstreamPrefix + "/sso/enterprises" + OptionalSingleQuery(http.Request.Query, "q")))).AllowAnonymous().WithMetadata(mark);
        endpoints.MapPost(prefix + "/codes", (RequestDelegate)(http => ForwardPostAsync(http, UpstreamPrefix + "/codes", injectClientId: true, completeSignIn: false))).AllowAnonymous().WithMetadata(mark);
        endpoints.MapPost(prefix + "/codes/login", (RequestDelegate)(http => ForwardPostAsync(http, UpstreamPrefix + "/codes/login", injectClientId: true, completeSignIn: true))).AllowAnonymous().WithMetadata(mark);
        endpoints.MapPost(prefix + "/register/verify", (RequestDelegate)(http => ForwardPostAsync(http, UpstreamPrefix + "/register/verify", injectClientId: true, completeSignIn: false))).AllowAnonymous().WithMetadata(mark);
        endpoints.MapPost(prefix + "/wechat/start", (RequestDelegate)(http => ForwardPostAsync(http, UpstreamPrefix + "/wechat/start", injectClientId: true, completeSignIn: false))).AllowAnonymous().WithMetadata(mark);
        endpoints.MapPost(prefix + "/wechat/status", (RequestDelegate)(http => ForwardPostAsync(http, UpstreamPrefix + "/wechat/status", injectClientId: true, completeSignIn: true))).AllowAnonymous().WithMetadata(mark);
        endpoints.MapPost(prefix + "/login", (RequestDelegate)(http => ForwardPostAsync(http, UpstreamPrefix + "/login", injectClientId: true, completeSignIn: true))).AllowAnonymous().WithMetadata(mark);
        endpoints.MapPost(prefix + "/login/select", (RequestDelegate)(http => ForwardPostAsync(http, UpstreamPrefix + "/login/select", injectClientId: false, completeSignIn: true))).AllowAnonymous().WithMetadata(mark);
        endpoints.MapPost(prefix + "/login/password", (RequestDelegate)(http => ForwardPostAsync(http, ChangePasswordPath, injectClientId: false, completeSignIn: true))).AllowAnonymous().WithMetadata(mark);
        endpoints.MapPost(prefix + "/session/switch", (RequestDelegate)SessionSwitchAsync).AllowAnonymous().WithMetadata(mark);
        endpoints.MapGet(options.PathPrefix + "/sso/launch", (RequestDelegate)SsoLaunchAsync).AllowAnonymous().WithMetadata(mark);
    }

    private static Task CsrfAsync(HttpContext http)
    {
        var options = http.RequestServices.GetRequiredService<IdentityClientOptions>();
        var tokens = http.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(http);
        return http.Response.WriteAsJsonAsync(
            new ConsoleCsrfToken(tokens.HeaderName ?? IdentityClientDefaults.AntiforgeryHeader, tokens.RequestToken!, options.ClientId),
            IdentityClientJsonContext.Default.ConsoleCsrfToken,
            cancellationToken: http.RequestAborted);
    }

    private static Task LoginMethodsAsync(HttpContext http)
    {
        var options = http.RequestServices.GetRequiredService<IdentityClientOptions>();
        return ForwardGetAsync(http, UpstreamPrefix + "/login-methods?client_id=" + Uri.EscapeDataString(options.ClientId));
    }

    private static async Task SessionSwitchAsync(HttpContext http)
    {
        if (!http.Request.HasJsonContentType())
        {
            await WriteErrorAsync(http, PlatformErrors.UnsupportedMediaType).ConfigureAwait(false);
            return;
        }
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = MaxBodyBytes;
        if (http.Request.ContentLength is > MaxBodyBytes)
        {
            http.Response.Headers.Connection = "close";
            await WriteErrorAsync(http, PlatformErrors.PayloadTooLarge).ConfigureAwait(false);
            return;
        }
        if (!await http.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(http).ConfigureAwait(false))
        {
            await WriteErrorAsync(http, PlatformErrors.InputInvalid).ConfigureAwait(false);
            return;
        }

        byte[] rawBody;
        try
        {
            rawBody = await ReadBoundedBodyAsync(http.Request.Body, http.RequestAborted).ConfigureAwait(false);
        }
        catch (PayloadTooLargeException)
        {
            http.Response.Headers.Connection = "close";
            await WriteErrorAsync(http, PlatformErrors.PayloadTooLarge).ConfigureAwait(false);
            return;
        }
        catch (BadHttpRequestException)
        {
            await WriteErrorAsync(http, PlatformErrors.BadRequest).ConfigureAwait(false);
            return;
        }
        if (!IsValidJsonObject(rawBody))
        {
            await WriteErrorAsync(http, PlatformErrors.BadRequest).ConfigureAwait(false);
            return;
        }

        var ct = http.RequestAborted;
        var services = http.RequestServices;
        var options = services.GetRequiredService<IdentityClientOptions>();
        if (http.Request.Cookies[IdentityClientDefaults.SessionCookieName] is not { Length: > 0 } sessionId)
        {
            await WriteErrorAsync(http, PlatformErrors.Unauthenticated).ConfigureAwait(false);
            return;
        }
        var session = await services.GetRequiredService<Kun.Identity.ISessionStore>().GetAsync(sessionId, ct).ConfigureAwait(false);
        if (session is not { ProviderSessionId.Length: > 0, UserId.Length: > 0 } || session.Issuer?.TrimEnd('/') != options.Issuer)
        {
            await WriteErrorAsync(http, PlatformErrors.Unauthenticated).ConfigureAwait(false);
            return;
        }
        var validated = await services.GetRequiredService<IdentitySessionTokens>().GetValidatedAccessAsync(http, ct).ConfigureAwait(false);
        if (validated is null || validated.Principal.Subject != session.UserId)
        {
            await WriteErrorAsync(http, PlatformErrors.Unauthenticated).ConfigureAwait(false);
            return;
        }

        var runtime = services.GetRequiredService<IdentityClientRuntime>();
        string secret;
        try
        {
            secret = await runtime.ClientSecretAsync(ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            LogUnavailable(http, error);
            await WriteErrorAsync(http, PlatformErrors.BadGateway).ConfigureAwait(false);
            return;
        }
        if (string.IsNullOrEmpty(secret))
        {
            await WriteErrorAsync(http, PlatformErrors.Unauthenticated).ConfigureAwait(false);
            return;
        }

        var httpClient = services.GetRequiredService<IHttpClientFactory>().CreateClient(IdentityClientDefaults.HttpClientName);
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(WebUtility.UrlEncode(options.ClientId) + ":" + WebUtility.UrlEncode(secret)));
        using var request = new HttpRequestMessage(HttpMethod.Post, UpstreamUri(options, "/connect/session/switch"))
        {
            Content = new FormUrlEncodedContent([new("sub", session.UserId), new("sid", session.ProviderSessionId!)])
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", basic);
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        AttachClientHeaders(http, request, preserveClientOrigin: false);

        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            LogUnavailable(http, error);
            await WriteErrorAsync(http, PlatformErrors.BadGateway).ConfigureAwait(false);
            return;
        }
        using (response)
        {
            await CopyUpstreamResponseAsync(http, response).ConfigureAwait(false);
        }
    }

    private static async Task SsoLaunchAsync(HttpContext http)
    {
        if (http.Request.Headers.TryGetValue("Sec-Fetch-Site", out var fetchSite) &&
            string.Equals(fetchSite.ToString(), "cross-site", StringComparison.OrdinalIgnoreCase))
        {
            await WriteErrorAsync(http, PlatformErrors.AuthzDenied).ConfigureAwait(false);
            return;
        }

        if (http.Request.Query["target"] is not { Count: 1 } targetValues ||
            targetValues[0] is not { Length: > 0 and <= 2048 } rawTarget ||
            !Uri.TryCreate(rawTarget, UriKind.Absolute, out var targetUri) ||
            targetUri.Scheme is not ("http" or "https") ||
            targetUri.UserInfo.Length > 0)
        {
            await WriteErrorAsync(http, PlatformErrors.InputInvalid).ConfigureAwait(false);
            return;
        }

        var ct = http.RequestAborted;
        var services = http.RequestServices;
        var options = services.GetRequiredService<IdentityClientOptions>();
        if (http.Request.Cookies[IdentityClientDefaults.SessionCookieName] is not { Length: > 0 } sessionId)
        {
            http.Response.Redirect("/admin/");
            return;
        }
        var session = await services.GetRequiredService<Kun.Identity.ISessionStore>().GetAsync(sessionId, ct).ConfigureAwait(false);
        if (session is not { ProviderSessionId.Length: > 0, UserId.Length: > 0 } || session.Issuer?.TrimEnd('/') != options.Issuer)
        {
            http.Response.Redirect("/admin/");
            return;
        }
        var validated = await services.GetRequiredService<IdentitySessionTokens>().GetValidatedAccessAsync(http, ct).ConfigureAwait(false);
        if (validated is null || validated.Principal.Subject != session.UserId)
        {
            http.Response.Redirect("/admin/");
            return;
        }

        var runtime = services.GetRequiredService<IdentityClientRuntime>();
        string secret;
        try
        {
            secret = await runtime.ClientSecretAsync(ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            LogUnavailable(http, error);
            await WriteErrorAsync(http, PlatformErrors.BadGateway).ConfigureAwait(false);
            return;
        }
        if (string.IsNullOrEmpty(secret))
        {
            await WriteErrorAsync(http, PlatformErrors.Unauthenticated).ConfigureAwait(false);
            return;
        }

        var httpClient = services.GetRequiredService<IHttpClientFactory>().CreateClient(IdentityClientDefaults.HttpClientName);
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(WebUtility.UrlEncode(options.ClientId) + ":" + WebUtility.UrlEncode(secret)));
        using var request = new HttpRequestMessage(HttpMethod.Post, UpstreamUri(options, "/connect/session/bridge"))
        {
            Content = new FormUrlEncodedContent([
                new("sub", session.UserId),
                new("sid", session.ProviderSessionId!),
                new("target", targetUri.AbsoluteUri)
            ])
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", basic);
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        AttachClientHeaders(http, request, preserveClientOrigin: false);

        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            LogUnavailable(http, error);
            await WriteErrorAsync(http, PlatformErrors.BadGateway).ConfigureAwait(false);
            return;
        }

        using (response)
        {
            if (response.StatusCode != HttpStatusCode.OK)
            {
                await CopyUpstreamResponseAsync(http, response).ConfigureAwait(false);
                return;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            string? bridgeUrl = null;
            try
            {
                using var doc = JsonDocument.Parse(bytes);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("bridge_url", out var urlProp) &&
                    urlProp.ValueKind == JsonValueKind.String)
                {
                    bridgeUrl = urlProp.GetString();
                }
            }
            catch (JsonException)
            {
                bridgeUrl = null;
            }

            if (string.IsNullOrEmpty(bridgeUrl) ||
                !Uri.TryCreate(bridgeUrl, UriKind.Absolute, out var landingUri) ||
                landingUri.Scheme is not ("http" or "https") ||
                landingUri.UserInfo.Length > 0)
            {
                await WriteErrorAsync(http, PlatformErrors.BadGateway).ConfigureAwait(false);
                return;
            }

            http.Response.Redirect(landingUri.AbsoluteUri);
        }
    }

    private static async Task ForwardGetAsync(HttpContext http, string relativePathAndQuery, bool preserveClientOrigin = false)
    {
        var options = http.RequestServices.GetRequiredService<IdentityClientOptions>();
        var client = http.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(IdentityClientDefaults.HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, UpstreamUri(options, relativePathAndQuery));
        AttachClientHeaders(http, request, preserveClientOrigin);
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, http.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !http.RequestAborted.IsCancellationRequested)
        {
            LogUnavailable(http, error);
            await WriteErrorAsync(http, PlatformErrors.BadGateway).ConfigureAwait(false);
            return;
        }
        using (response)
        {
            await CopyUpstreamResponseAsync(http, response).ConfigureAwait(false);
        }
    }

    private static async Task ForwardPostAsync(HttpContext http, string relativePath, bool injectClientId, bool completeSignIn, bool preserveClientOrigin = false)
    {
        if (!http.Request.HasJsonContentType())
        {
            await WriteErrorAsync(http, PlatformErrors.UnsupportedMediaType).ConfigureAwait(false);
            return;
        }
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = MaxBodyBytes;
        if (http.Request.ContentLength is > MaxBodyBytes)
        {
            http.Response.Headers.Connection = "close";
            await WriteErrorAsync(http, PlatformErrors.PayloadTooLarge).ConfigureAwait(false);
            return;
        }
        if (!await http.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(http).ConfigureAwait(false))
        {
            await WriteErrorAsync(http, PlatformErrors.InputInvalid).ConfigureAwait(false);
            return;
        }

        byte[] rawBody;
        try
        {
            rawBody = await ReadBoundedBodyAsync(http.Request.Body, http.RequestAborted).ConfigureAwait(false);
        }
        catch (PayloadTooLargeException)
        {
            http.Response.Headers.Connection = "close";
            await WriteErrorAsync(http, PlatformErrors.PayloadTooLarge).ConfigureAwait(false);
            return;
        }
        catch (BadHttpRequestException)
        {
            await WriteErrorAsync(http, PlatformErrors.BadRequest).ConfigureAwait(false);
            return;
        }

        var options = http.RequestServices.GetRequiredService<IdentityClientOptions>();
        byte[] outboundBody;
        if (injectClientId)
        {
            if (RewriteClientId(rawBody, options.ClientId) is not { } rewritten)
            {
                await WriteErrorAsync(http, PlatformErrors.BadRequest).ConfigureAwait(false);
                return;
            }
            outboundBody = rewritten;
        }
        else
        {
            if (!IsValidJsonObject(rawBody))
            {
                await WriteErrorAsync(http, PlatformErrors.BadRequest).ConfigureAwait(false);
                return;
            }
            outboundBody = rawBody;
        }

        var httpClient = http.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(IdentityClientDefaults.HttpClientName);
        var jar = new Dictionary<string, string>(StringComparer.Ordinal);
        var ct = http.RequestAborted;

        // 1. 先在瞬时 Cookie 罐内向身份服务领取一次性防伪令牌（绝不跨请求共享）。
        ConsoleUpstreamCsrf? upstreamCsrf;
        try
        {
            using var csrfReq = new HttpRequestMessage(HttpMethod.Get, UpstreamUri(options, UpstreamPrefix + "/csrf"));
            AttachClientHeaders(http, csrfReq, preserveClientOrigin);
            using var csrfRes = await httpClient.SendAsync(csrfReq, ct).ConfigureAwait(false);
            if (!csrfRes.IsSuccessStatusCode)
            {
                await WriteErrorAsync(http, PlatformErrors.BadGateway).ConfigureAwait(false);
                return;
            }
            CaptureCookies(csrfRes, jar);
            await using var csrfStream = await csrfRes.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            upstreamCsrf = await JsonSerializer.DeserializeAsync(csrfStream, IdentityClientJsonContext.Default.ConsoleUpstreamCsrf, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            LogUnavailable(http, error);
            await WriteErrorAsync(http, PlatformErrors.BadGateway).ConfigureAwait(false);
            return;
        }

        if (upstreamCsrf is null || string.IsNullOrEmpty(upstreamCsrf.Token))
        {
            await WriteErrorAsync(http, PlatformErrors.BadGateway).ConfigureAwait(false);
            return;
        }

        // 2. 携带上游防伪令牌转发请求体。
        HttpResponseMessage upstreamResponse;
        byte[] responseBytes;
        try
        {
            using var postReq = new HttpRequestMessage(HttpMethod.Post, UpstreamUri(options, relativePath))
            {
                Content = new ByteArrayContent(outboundBody)
            };
            postReq.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            AttachClientHeaders(http, postReq, preserveClientOrigin);
            if (relativePath == UpstreamPrefix + "/setup")
                foreach (var name in ProbeCookies)
                    if (http.Request.Cookies[name] is { Length: > 0 and <= 1024 } proof &&
                        proof.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) jar[name] = proof;
            AttachCookies(postReq, jar);
            postReq.Headers.TryAddWithoutValidation(
                string.IsNullOrEmpty(upstreamCsrf.Header) ? IdentityClientDefaults.AntiforgeryHeader : upstreamCsrf.Header,
                upstreamCsrf.Token);
            upstreamResponse = await httpClient.SendAsync(postReq, ct).ConfigureAwait(false);
            using (upstreamResponse)
            {
                CaptureCookies(upstreamResponse, jar);
                // 只转运受保护的短时探测凭证；上游账号、防伪 Cookie 永不透传。
                if (relativePath == UpstreamPrefix + "/setup/probe")
                    foreach (var name in ProbeCookies)
                        if (jar.TryGetValue(name, out var proof))
                            http.Response.Cookies.Append(name, proof, new CookieOptions
                            {
                                Path = options.PathPrefix + "/identity/setup",
                                HttpOnly = true,
                                Secure = http.Request.IsHttps,
                                SameSite = SameSiteMode.Strict,
                                MaxAge = TimeSpan.FromMinutes(5)
                            });
                responseBytes = await upstreamResponse.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (!completeSignIn || upstreamResponse.StatusCode != HttpStatusCode.OK || !IsAuthenticatedStatus(responseBytes))
                {
                    CopyResponseStatusAndHeaders(http, upstreamResponse);
                    if (responseBytes.Length > 0) await http.Response.Body.WriteAsync(responseBytes, ct).ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            LogUnavailable(http, error);
            await WriteErrorAsync(http, PlatformErrors.BadGateway).ConfigureAwait(false);
            return;
        }

        // 3. 身份服务已签发账号会话（置于瞬时 jar 中）：当场走完标准 OIDC 授权码 + PKCE 换取，建立网关 kun.sid 会话。
        var originalCookies = http.Response.Headers.SetCookie;
        ErrorCode? exchangeError;
        try
        {
            exchangeError = await EstablishGatewaySessionAsync(http, options, httpClient, jar, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && !http.Response.HasStarted)
        {
            var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Kun.Identity.Client");
            Log.ConsoleSessionFailed(logger, error.GetType().Name);
            exchangeError = PlatformErrors.BadGateway;
        }
        if (exchangeError is not null)
        {
            // 上游已明确返回 authenticated，改密票据已消费。不能退回改密表单或重放上游请求。
            http.Response.Headers.SetCookie = originalCookies;
            var failure = relativePath == ChangePasswordPath ? IdentityErrors.PasswordChangedLoginRequired : exchangeError;
            await WriteErrorAsync(http, failure).ConfigureAwait(false);
            return;
        }

        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = "application/json; charset=utf-8";
        await http.Response.Body.WriteAsync(responseBytes, ct).ConfigureAwait(false);
    }

    private static async Task<ErrorCode?> EstablishGatewaySessionAsync(
        HttpContext http,
        IdentityClientOptions options,
        HttpClient httpClient,
        Dictionary<string, string> jar,
        CancellationToken ct)
    {
        var services = http.RequestServices;
        var runtime = services.GetRequiredService<IdentityClientRuntime>();
        Kun.Identity.IOidcClient oidcClient;
        Kun.Identity.OidcConfiguration discovery;
        try
        {
            oidcClient = await runtime.ClientAsync(ct).ConfigureAwait(false);
            discovery = await oidcClient.DiscoverAsync(ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException or SecurityTokenException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            LogUnavailable(http, error);
            return PlatformErrors.BadGateway;
        }

        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var nonce = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

        var authorizeUrl = QueryHelpers.AddQueryString(discovery.AuthorizationEndpoint, new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = options.ClientId,
            ["redirect_uri"] = options.RedirectUri!.AbsoluteUri,
            ["scope"] = options.Scope,
            ["state"] = state,
            ["nonce"] = nonce,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["resource"] = options.Resource!
        });

        Uri? location;
        try
        {
            using var authorizeReq = new HttpRequestMessage(HttpMethod.Get, authorizeUrl);
            AttachCookies(authorizeReq, jar);
            using var authorizeRes = await httpClient.SendAsync(authorizeReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (authorizeRes.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.Redirect or HttpStatusCode.SeeOther) ||
                authorizeRes.Headers.Location is null)
            {
                return IdentityErrors.ConnectorStateInvalid;
            }
            location = authorizeRes.Headers.Location.IsAbsoluteUri
                ? authorizeRes.Headers.Location
                : new Uri(new Uri(discovery.AuthorizationEndpoint), authorizeRes.Headers.Location);
        }
        catch (Exception error) when (error is HttpRequestException or UriFormatException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            LogUnavailable(http, error);
            return PlatformErrors.BadGateway;
        }

        if (Uri.Compare(location, options.RedirectUri, UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.Unescaped, StringComparison.Ordinal) != 0)
            return IdentityErrors.ConnectorStateInvalid;

        var query = QueryHelpers.ParseQuery(location.Query);
        if (!query.TryGetValue("state", out var gotStates) || gotStates.Count != 1 || gotStates[0] is not { } gotState ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(gotState), Encoding.UTF8.GetBytes(state)))
            return IdentityErrors.ConnectorStateInvalid;

        query.TryGetValue("iss", out var issuerValues);
        if (issuerValues.Count > 1 ||
            issuerValues.Count == 1 && issuerValues[0] != discovery.Issuer ||
            issuerValues.Count == 0 && (options.RequireIssuerParameter || discovery.RequiresIssuerParameter))
            return IdentityErrors.OidcIssuerMismatch;

        if (query.ContainsKey("error"))
            return IdentityErrors.ConnectorDenied;

        if (!query.TryGetValue("code", out var codes) || codes.Count != 1 || codes[0] is not { Length: > 0 and <= 2048 } code)
            return IdentityErrors.ConnectorStateInvalid;

        Kun.Identity.OidcTokenResponse tokens;
        try
        {
            tokens = await oidcClient.ExchangeCodeAsync(
                new Kun.Identity.OidcCodeExchange(code, options.RedirectUri.AbsoluteUri, verifier, nonce)
                {
                    ResponseIssuer = issuerValues.Count == 0 ? null : issuerValues[0]
                }, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException or SecurityTokenException or ArgumentException or FormatException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return IdentityErrors.OidcTokenInvalid;
        }

        if (tokens.ValidatedPrincipal?.Identity is not ClaimsIdentity idToken ||
            await services.GetRequiredService<IdentityAccessTokens>().ValidateAsync(tokens.AccessToken, sessionOnly: true, ct).ConfigureAwait(false) is not { } identity ||
            !identity.Matches(idToken))
        {
            return IdentityErrors.OidcTokenInvalid;
        }

        var previous = http.Request.Cookies[IdentityClientDefaults.SessionCookieName];
        await services.GetRequiredService<SignInHelper>().SignInAsync(http, tokens, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(previous))
            await services.GetRequiredService<Kun.Identity.ISessionStore>().DeleteAsync(previous, ct).ConfigureAwait(false);

        return null;
    }

    private static Uri UpstreamUri(IdentityClientOptions options, string relativePathAndQuery) =>
        new(options.Issuer + relativePathAndQuery);

    private static string OptionalSingleQuery(IQueryCollection query, string name) =>
        query[name] is { Count: 1 } values && !string.IsNullOrEmpty(values[0]) && values[0]!.Length <= 256
            ? "?" + name + "=" + Uri.EscapeDataString(values[0]!)
            : "";

    private static void AttachClientHeaders(HttpContext inbound, HttpRequestMessage outbound, bool preserveClientOrigin)
    {
        if (inbound.Request.Headers.UserAgent is { Count: > 0 } ua)
            outbound.Headers.TryAddWithoutValidation("User-Agent", ua.ToString());
        if (inbound.Request.Headers.AcceptLanguage is { Count: > 0 } lang)
            outbound.Headers.TryAddWithoutValidation("Accept-Language", lang.ToString());

        // 严格保护首次初始化的本机免密钥判定：仅当浏览器真实直连本网关回环地址且无任何代理转发头时，才保持直连回环语义；
        // 任何非回环或经前置代理进入的请求一律附带 X-Forwarded-For / X-Forwarded-Proto，使上游强制要求安装密钥。
        var directLoopback = preserveClientOrigin &&
            IsLoopback(inbound.Connection.RemoteIpAddress) &&
            IsLoopback(inbound.Connection.LocalIpAddress) &&
            !HasForwardedHeaders(inbound.Request.Headers);

        if (!directLoopback)
        {
            outbound.Headers.TryAddWithoutValidation("X-Forwarded-For", inbound.Connection.RemoteIpAddress?.ToString() ?? "unknown");
            outbound.Headers.TryAddWithoutValidation("X-Forwarded-Proto", inbound.Request.Scheme);
        }
    }

    private static bool IsLoopback(IPAddress? address) =>
        address is not null && IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    private static bool HasForwardedHeaders(IHeaderDictionary headers) =>
        headers.Keys.Any(key =>
            key.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("X-Original-", StringComparison.OrdinalIgnoreCase));

    private static void CaptureCookies(HttpResponseMessage response, Dictionary<string, string> jar)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var setCookies)) return;
        foreach (var raw in setCookies)
        {
            var semi = raw.IndexOf(';');
            var pair = semi < 0 ? raw : raw[..semi];
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            var name = pair[..eq].Trim();
            var value = pair[(eq + 1)..].Trim();
            if (name.Length == 0) continue;
            if (value.Length == 0) jar.Remove(name);
            else jar[name] = value;
        }
    }

    private static void AttachCookies(HttpRequestMessage request, Dictionary<string, string> jar)
    {
        if (jar.Count == 0) return;
        var sb = new StringBuilder();
        foreach (var (k, v) in jar)
        {
            if (sb.Length > 0) sb.Append("; ");
            sb.Append(k).Append('=').Append(v);
        }
        request.Headers.TryAddWithoutValidation("Cookie", sb.ToString());
    }

    private static async Task<byte[]> ReadBoundedBodyAsync(Stream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > MaxBodyBytes) throw new PayloadTooLargeException();
                ms.Write(buffer, 0, read);
            }
            return ms.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool IsValidJsonObject(byte[] raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static byte[]? RewriteClientId(byte[] raw, string clientId)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var buffer = new ArrayBufferWriter<byte>(raw.Length + 64);
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("client_id", clientId);
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.NameEquals("client_id")) continue;
                    prop.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            return buffer.WrittenSpan.ToArray();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsAuthenticatedStatus(byte[] jsonBytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonBytes);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("status", out var status) &&
                status.ValueKind == JsonValueKind.String &&
                status.ValueEquals("authenticated");
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task CopyUpstreamResponseAsync(HttpContext http, HttpResponseMessage upstream)
    {
        CopyResponseStatusAndHeaders(http, upstream);
        if (upstream.StatusCode == HttpStatusCode.NoContent) return;
        await upstream.Content.CopyToAsync(http.Response.Body, http.RequestAborted).ConfigureAwait(false);
    }

    private static void CopyResponseStatusAndHeaders(HttpContext http, HttpResponseMessage upstream)
    {
        http.Response.StatusCode = (int)upstream.StatusCode;
        if (upstream.Content.Headers.ContentType is { } contentType)
            http.Response.ContentType = contentType.ToString();
        if (upstream.Headers.RetryAfter is { } retryAfter)
            http.Response.Headers.RetryAfter = retryAfter.ToString();
    }

    private static Task WriteErrorAsync(HttpContext http, ErrorCode code) =>
        KunResults.Error(new Error(code)).ExecuteAsync(http);

    private static void LogUnavailable(HttpContext http, Exception error)
    {
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Kun.Identity.Client");
        Log.ConsoleUpstreamUnavailable(logger, error.GetType().Name);
    }

    private sealed class PayloadTooLargeException : Exception;

    private static partial class Log
    {
        [LoggerMessage(EventId = 44, Level = LogLevel.Warning, Message = "Identity Client 同源认证转发无法访问发行方；error_type={ErrorType}。")]
        internal static partial void ConsoleUpstreamUnavailable(ILogger logger, string errorType);

        [LoggerMessage(EventId = 45, Level = LogLevel.Warning, Message = "Identity Client 同源登录建立网关会话失败，error_type={ErrorType}。")]
        internal static partial void ConsoleSessionFailed(ILogger logger, string errorType);
    }
}

internal sealed record ConsoleCsrfToken(
    [property: JsonPropertyName("header")] string Header,
    [property: JsonPropertyName("token")] string Token,
    [property: JsonPropertyName("client_id")] string ClientId);

internal sealed record ConsoleUpstreamCsrf(
    [property: JsonPropertyName("header")] string? Header,
    [property: JsonPropertyName("token")] string? Token);
