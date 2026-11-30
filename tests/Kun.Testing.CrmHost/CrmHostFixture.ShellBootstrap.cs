using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Kun.Identity.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    private protected const string ShellGatewayIssuer = Kun.Testing.PlatformHttp.Issuer;
    // JWT 的头与载荷段都以 base64url 编码的 "{" 开头；任何令牌样式串（访问令牌、S2S、id_token）都会命中。
    private protected static readonly Regex TokenLike = new(@"eyJ[A-Za-z0-9_-]{2,}\.[A-Za-z0-9_-]{2,}", RegexOptions.CultureInvariant);
}

public abstract partial class CrmHostFixture
{
    // 外壳目录替身：一个同源远程与三个清单地址不合格的远程（绝对地址、协议相对、缺 federation）；租户与 scope 都合法，只有清单地址不合格。
    private protected const string ShellCatalogWithForeignManifests = """
        {"tenant":{"id":"TENANT-A","name":"甲方"},"remotes":[
          {"id":"qian.sample.crm","version":"1.0.0","scope":"global","manifest":{"$schema":"https://qian.dev/schemas/ui/v2","federation":{"manifest":"/remotes/qian.sample.crm/mf-manifest.json","exposes":["CustomersPage"]}}},
          {"id":"cdn.remote","version":"1.0.0","scope":"global","manifest":{"federation":{"manifest":"https://cdn.example/mf-manifest.json","exposes":["Page"]}}},
          {"id":"relative.remote","version":"1.0.0","scope":"tenant:TENANT-A","manifest":{"federation":{"manifest":"//evil.example/mf-manifest.json","exposes":["Page"]}}},
          {"id":"missing.federation","version":"1.0.0","scope":"global","manifest":{}}]}
        """;

    // 与浏览器直调同一路由、同一受众：session 与 GET /auth/session 逐字段相同；remotes 与外壳目录、navigation 与能力导航、permissions 与有效权限里放行的权限码一致。
    private protected static async Task<string[]> AssertConsistent(HttpClient browser, Uri address, JsonNode bootstrap, string tenantId, string displayName)
    {
        Assert.Equal(await SessionSnapshot(browser, address), bootstrap["session"]!.ToJsonString());
        Assert.Equal((tenantId, displayName, "user"), ((string?)bootstrap["session"]!["tenantId"], (string?)bootstrap["session"]!["displayName"], (string?)bootstrap["session"]!["kind"]));
        Assert.False((bool)bootstrap["managed"]!);
        var context = bootstrap["context"]!;
        Assert.Equal((tenantId, "command tenant", "zh-CN", "light"), ((string?)context["tenant"]!["id"], (string?)context["tenant"]!["name"], (string?)context["locale"], (string?)context["theme"]));
        Assert.Null(context["app"]);
        Assert.Equal((string?)bootstrap["session"]!["membershipId"], (string?)context["membership"]!["id"]);
        var shell = JsonNode.Parse(await Through(browser, address, "api/capabilities/shell"))!;
        Assert.Equal(tenantId, (string?)shell["tenant"]!["id"]);
        Assert.True(JsonNode.DeepEquals(shell["remotes"], bootstrap["remotes"]), bootstrap["remotes"]!.ToJsonString());
        Assert.Equal(bootstrap["mounted"]!.ToJsonString(), bootstrap["entitled"]!.ToJsonString());
        var navigation = JsonNode.Parse(await Through(browser, address, "api/capabilities/navigation"))!;
        Assert.True(JsonNode.DeepEquals(navigation["items"], bootstrap["navigation"]), bootstrap["navigation"]?.ToJsonString());
        var allowed = JsonNode.Parse(await Through(browser, address, "api/authz/me/permissions"))!["items"]!.AsArray()
            .Where(item => (bool)item!["allowed"]!).Select(item => (string)item!["permission"]!).Order(StringComparer.Ordinal).ToArray();
        var permissions = bootstrap["permissions"]!.AsArray().Select(item => (string)item!).ToArray();
        Assert.Equal(allowed, permissions);
        Assert.Equal(permissions, context["membership"]!["permissions"]!.AsArray().Select(item => (string)item!));
        return permissions;
    }

    private protected static async Task<JsonNode> Bootstrap(HttpClient browser, Uri address, CookieContainer cookies) => (await BootstrapText(browser, address, cookies)).Node;

    // 200、private no-store；响应体不含令牌样式串、不含 qian.sid 的值，也不出现令牌字段名。
    private protected static async Task<(JsonNode Node, string Text)> BootstrapText(HttpClient browser, Uri address, CookieContainer cookies)
    {
        using var response = await browser.GetAsync(new Uri(address, "api/shell/bootstrap"), Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        Assert.True(response.Headers.CacheControl is { Private: true, NoStore: true });
        Assert.DoesNotMatch(TokenLike, text);
        var sid = cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]?.Value;
        Assert.False(string.IsNullOrEmpty(sid)); Assert.DoesNotContain(sid, text, StringComparison.Ordinal);
        foreach (var name in new[] { "access_token", "refresh_token", "id_token", "accessToken", "refreshToken", "idToken", "Bearer" })
            Assert.DoesNotContain(name, text, StringComparison.OrdinalIgnoreCase);
        return (JsonNode.Parse(text)!, text);
    }

    private protected static async Task<string> SessionSnapshot(HttpClient browser, Uri address) => JsonNode.Parse(await Through(browser, address, "auth/session"))!.ToJsonString();

    private protected static async Task<string> Through(HttpClient browser, Uri address, string path)
    {
        using var response = await browser.GetAsync(new Uri(address, path), Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, path + " " + text);
        return text;
    }

    // POST /auth/session/refresh：先取防伪令牌（Kun Cookie 中间件对已认证的非安全方法校验）。
    private protected static async Task<string> RefreshSession(HttpClient browser, Uri address)
    {
        var csrf = JsonNode.Parse(await Through(browser, address, "auth/csrf"))!;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "auth/session/refresh"));
        request.Headers.Add((string)csrf["headerName"]!, (string)csrf["token"]!);
        using var response = await browser.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        return text;
    }

    // 在发行方的账号接口完成密码登录（先取防伪令牌）；tenant 为 null 即平台身份。
    private protected static async Task ShellSignIn(HttpClient browser, RunningApp host, string phone, string? tenant)
    {
        var issuer = new Uri(host.Identity.Issuer);
        using var csrf = await browser.GetAsync(new Uri(issuer, "api/identity/csrf"), Ct); csrf.EnsureSuccessStatusCode();
        var token = await csrf.Content.ReadFromJsonAsync<JsonElement>(Ct);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(issuer, "api/identity/login"))
        { Content = JsonContent.Create(new { client_id = GatewayClientId, identifier = phone, password = IdentityPassword, tenant_id = tenant is null ? (Guid?)null : Guid.Parse(tenant) }) };
        request.Headers.Add(token.GetProperty("header").GetString()!, token.GetProperty("token").GetString());
        using var response = await browser.SendAsync(request, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        Assert.Equal("authenticated", JsonDocument.Parse(body).RootElement.GetProperty("status").GetString());
    }

    // 网关外壳 bootstrap 的两条警告（事件 62 平台表面缺失、63 清单地址不是同源路径）：级别与结构化参数。
    private protected sealed class ShellLogs : ILoggerProvider
    {
        internal ConcurrentQueue<(int EventId, LogLevel Level, IReadOnlyDictionary<string, object?> Values)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Sink(categoryName, Entries);
        public void Dispose() { }
        private sealed class Sink(string category, ConcurrentQueue<(int EventId, LogLevel Level, IReadOnlyDictionary<string, object?> Values)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (category == "Kun.Gateway" && eventId.Id is 62 or 63 && state is IEnumerable<KeyValuePair<string, object?>> values)
                    entries.Enqueue((eventId.Id, logLevel, values.ToDictionary(pair => pair.Key, pair => pair.Value)));
            }
        }
    }

    // 平台表面宿主收到的每个请求（路径）：匿名的 bootstrap 不调下游，平台身份的只调平台控制台目录。
    private protected sealed class RequestLog(ConcurrentQueue<string> seen) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (http, inner) => { seen.Enqueue(http.Request.Path.Value ?? ""); await inner(http); });
            next(app);
        };
    }
}
