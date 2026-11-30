using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Kun.Identity.AspNetCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Client;

/// <summary>登录页长时间停留时，只保留重新发起授权所需的页面和选账号意图。</summary>
internal sealed class BrowserLoginRecovery
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(8);
    private readonly ITimeLimitedDataProtector _protector;
    private readonly TimeProvider _clock;
    private readonly string _cookieName;
    private readonly string _path;

    public BrowserLoginRecovery(IdentityClientOptions options, IDataProtectionProvider protection, TimeProvider clock)
    {
        _clock = clock;
        var callback = options.RedirectUri!;
        _protector = protection.CreateProtector("Kun.Identity.Client.BrowserReturn.v1", options.ClientId, callback.AbsoluteUri)
            .ToTimeLimitedDataProtector();
        // Cookie 按主机隔离，但同机不同端口可以运行独立安装。
        var app = SHA256.HashData(Encoding.UTF8.GetBytes(options.ClientId + "\n" + callback.AbsoluteUri));
        _cookieName = "kun.login-return." + Convert.ToHexStringLower(app.AsSpan(0, 12));
        _path = callback.AbsolutePath;
    }

    internal static bool IsDocument(HttpRequest request) =>
        (!request.Headers.TryGetValue("Sec-Fetch-Mode", out var mode) || mode == "navigate") &&
        (!request.Headers.TryGetValue("Sec-Fetch-Dest", out var dest) || dest == "document") &&
        request.GetTypedHeaders().Accept.Any(value => value.MediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase) && value.Quality is not 0);

    internal void Remember(HttpContext http, string authorizeUrl, string returnTo, bool selectAccount)
    {
        var state = QueryHelpers.ParseQuery(new Uri(authorizeUrl).Query)["state"].ToString();
        var ticket = _protector.Protect(state + "\n" + (selectAccount ? "1" : "0") + "\n" + returnTo, _clock.GetUtcNow() + Lifetime);
        var options = Cookie();
        options.MaxAge = Lifetime;
        http.Response.Cookies.Append(_cookieName, ticket, options);
    }

    internal async Task<(string Path, bool SelectAccount)?> TakeAsync(HttpContext http, string state, bool forRetry)
    {
        if (state.Length == 0 || http.Request.Cookies[_cookieName] is not { Length: > 0 and <= 4096 } ticket) return null;
        string[] parts;
        DateTimeOffset expires;
        try { parts = _protector.Unprotect(ticket, out expires).Split('\n', 3); }
        catch (CryptographicException) { return null; }
        if (parts.Length != 3 || parts[0] != state) return null;
        var challengeExpiry = expires - Lifetime + ChallengeHelper.ChallengeCookieTtl;
        if (forRetry && _clock.GetUtcNow().ToUnixTimeSeconds() < challengeExpiry.ToUnixTimeSeconds()) return null;
        http.Response.Cookies.Delete(_cookieName, Cookie());
        var registry = http.RequestServices.GetRequiredService<ISessionRegistry>();
        if (!await registry.TryUseNonceAsync(_cookieName, state, Lifetime, http.RequestAborted).ConfigureAwait(false)) return null;
        return (parts[2], parts[1] == "1");
    }

    private CookieOptions Cookie() => new() { Path = _path, HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax };

    internal static Task ShowRestartAsync(HttpContext http, string loginPath)
    {
        var login = HtmlEncoder.Default.Encode(loginPath);
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
        var html = $$"""
            <!doctype html>
            <html lang="zh-CN">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>重新登录</title>
              <style>
                body {
                  margin: 0; min-height: 100vh; display: grid; place-items: center;
                  background: #f6f8fc; color: #172033; font: 16px/1.6 system-ui, sans-serif;
                }
                main {
                  box-sizing: border-box; width: min(26rem, 92vw); padding: 2rem;
                  background: white; border: 1px solid #dce2ed; border-radius: 12px;
                }
                h1 { margin: 0; font-size: 1.4rem; }
                p { margin: .75rem 0 1.5rem; color: #46536a; }
                a {
                  display: inline-block; padding: .5rem 1.25rem; border-radius: 6px;
                  background: #245be5; color: white; text-decoration: none;
                }
                a:focus-visible { outline: 3px solid #182b55; outline-offset: 3px; }
              </style>
            </head>
            <body>
              <main>
                <h1>登录请求已失效</h1>
                <p>继续后会重新验证你的登录状态。</p>
                <a href="{{login}}">继续登录</a>
              </main>
            </body>
            </html>
            """;
        return Results.Content(html, "text/html; charset=utf-8", statusCode: StatusCodes.Status422UnprocessableEntity).ExecuteAsync(http);
    }
}
