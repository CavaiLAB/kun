using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kun.Gateway.Host;
using Kun.Identity;
using Kun.Identity.Client;
using Kun.Identity.Client.Tests;
using Kun.Testing;
using Kun.Testing.Containers;
using Kun.Testing.Gateway;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Yarp.ReverseProxy.Configuration;

namespace Kun.Gateway.IntegrationTests;

/// <summary>
/// 连接器的两条网关路由（S1-GW-006）：照网关宿主交付的 appsettings.json 起网关（真实 Kestrel、身份服务、PKCE 登录与 Redis），
/// 下游是进程内的身份服务替身。代发端点本身由 S1-IDP-050 做，这里只验网关一侧：只收访问令牌、流式不缓冲、活动超时、头原样转。
/// </summary>
public sealed class GatewayConnectionRouteTests(PostgresFixture postgres, RedisFixture redis) : IClassFixture<PostgresFixture>, IClassFixture<RedisFixture>
{
    private const string Issuer = "https://gateway.kun.test/s2s";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task 已验签委托身份经网关调用连接器得到403且没有下游请求()
    {
        await Run(async h =>
        {
            var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = h.Identity.Issuer,
                Audience = IdentityServerHost.Resource,
                TokenType = "at+jwt",
                SigningCredentials = new SigningCredentials(new X509SecurityKey(h.Identity.Certificate), SecurityAlgorithms.RsaSha256),
                Claims = new Dictionary<string, object>
                {
                    ["sub"] = Guid.NewGuid().ToString("D"),
                    ["principal_kind"] = "user",
                    ["act"] = new Dictionary<string, object> { ["sub"] = Guid.NewGuid().ToString("D") }
                }
            });
            string[] paths = ["api/connections/gated/mcp", "api/connections/admin/usage"];
            foreach (var path in paths)
            {
                using var input = new HttpRequestMessage(HttpMethod.Get, new Uri(h.Gateway.Address, path));
                input.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await h.Bearer.SendAsync(input, Ct);
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                Assert.Equal("AUTHZ_DENIED", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
            }
            Assert.Empty(h.Upstream.Requests);
        });
    }

    [Fact]
    public async Task 代发路由的SSE事件逐条到达不被攒着_MCP头原样转_换签且不带Cookie与客户端的转发头()
    {
        await Run(async h =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Mcp(h, "gated"))
            { Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", h.AccessToken);
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            var mcp = new Dictionary<string, string>
            {
                ["MCP-Protocol-Version"] = "2025-11-25",
                ["Mcp-Session-Id"] = "client-session-1",
                ["Mcp-Method"] = "tools/call",
                ["Mcp-Name"] = "search",
                ["Mcp-Param-Query"] = "quarterly report",
                ["Last-Event-ID"] = "41"
            };
            foreach (var (name, value) in mcp) request.Headers.TryAddWithoutValidation(name, value);
            foreach (var (name, value) in new Dictionary<string, string>
            {
                ["Forwarded"] = "for=203.0.113.9;host=evil.example",
                ["X-Forwarded-For"] = "203.0.113.9",
                ["X-Forwarded-Host"] = "evil.example",
                ["X-Forwarded-Proto"] = "http"
            }) request.Headers.TryAddWithoutValidation(name, value);
            // 浏览器客户端带着会话 Cookie：同时带访问令牌时按访问令牌认人，Cookie 不往下游带。
            var sending = h.Browser.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
            var seen = await h.Upstream.Next(Ct);
            // 下游已经写出响应头、还没写任何事件：响应头先到调用方，不等第一个事件。
            using var response = await sending.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("upstream-session-1", Assert.Single(response.Headers.GetValues("Mcp-Session-Id")));
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.Equal("no", Assert.Single(response.Headers.GetValues("X-Accel-Buffering")));
            await using var stream = await response.Content.ReadAsStreamAsync(Ct);
            using var reader = new StreamReader(stream);
            for (var index = 0; index < Upstream.GatedEvents; index++)
            {
                // 下一个事件要等这一个到了调用方才放行：网关要是攒着，这里会等到超时。
                h.Upstream.Gate.Release();
                Assert.Equal($"data: event-{index}", await NextData(reader, TimeSpan.FromSeconds(10)));
            }
            Assert.Null(await NextData(reader, TimeSpan.FromSeconds(10)));

            Assert.Equal(("POST", "mcp", "/api/connections/gated/mcp"), (seen.Method, seen.Route, seen.Path));
            Assert.Equal("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", seen.Body);
            foreach (var (name, value) in mcp) Assert.Equal(value, seen.Header(name));
            Assert.Equal("application/json, text/event-stream", seen.Header("Accept"));
            // 访问令牌换成网关签给平台的短时令牌；Cookie、Forwarded 不往下游带，X-Forwarded-* 是网关重写的值。
            var authorization = seen.Header("Authorization")!;
            Assert.StartsWith("Bearer ", authorization, StringComparison.Ordinal);
            Assert.NotEqual(h.AccessToken, authorization[7..]);
            var s2s = new JsonWebToken(authorization[7..]);
            Assert.Equal(Issuer, s2s.Issuer);
            Assert.Equal("jiangxin-platform", Assert.Single(s2s.Audiences));
            Assert.Null(seen.Header("Cookie"));
            Assert.Null(seen.Header("Forwarded"));
            Assert.True(IPAddress.TryParse(seen.Header("X-Forwarded-For"), out var peer) && IPAddress.IsLoopback(peer));
            Assert.Equal("https", seen.Header("X-Forwarded-Proto"));
            // 客户端自带的 X-Forwarded-Host 不往下带。代理路径上这个头现在是请求的 Host（转发组件缺省的 X-Forwarded 变换在网关的变换之后执行），
            // 不是网关说明里写的配置主机名；这是各条路由共有的现状，不在本任务里改。
            Assert.Equal(h.Gateway.Address.Authority, seen.Header("X-Forwarded-Host"));

            // 下游自己的协议答复原样转回：2026-07-28 的 MCP 服务对 GET 回 405、不带体，网关不替它写 ErrorDetail。
            using var legacy = new HttpRequestMessage(HttpMethod.Get, Mcp(h, "legacy"));
            legacy.Headers.Authorization = new AuthenticationHeaderValue("Bearer", h.AccessToken);
            legacy.Headers.Accept.ParseAdd("text/event-stream");
            using var refused = await h.Bearer.SendAsync(legacy, Ct);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, refused.StatusCode);
            Assert.Equal("POST", Assert.Single(refused.Content.Headers.Allow));
            Assert.Null(refused.Content.Headers.ContentType);
            Assert.Empty(await refused.Content.ReadAsByteArrayAsync(Ct));
            Assert.Equal("mcp", (await h.Upstream.Next(Ct)).Route);
        });
    }

    [Fact]
    public async Task 静默超过cluster活动超时的流_代发路由不被掐断_同一cluster的别的路由照旧被掐断_路由上写的超时生效()
    {
        // 转发组件缺省的活动超时是 100 秒，测试不等这么久：把 cluster 上的活动超时设成 1 秒顶替它，下游的流中间先静默 3 秒、再静默 6 秒。
        // 代发路由没写超时，流式路由的缺省（10 分钟）不受 cluster 的约束；同一 cluster 上的 /api/connections/{**rest} 照旧 1 秒被掐断；
        // 测试另加的流式路由写了 4 秒，熬过 3 秒的静默、在 6 秒的静默里被掐断。
        GatewayRoute explicitTimeout = new("streams-explicit", "/api/streams/{**rest}", "jiangxin-platform") { RateLimiterPolicy = "user", Streaming = true, ActivityTimeoutSeconds = 4 };
        await Run(async h =>
        {
            var timer = Stopwatch.StartNew();
            var outcomes = await Task.WhenAll(
                Stream(h, Mcp(h, "quiet")),
                Stream(h, new Uri(h.Gateway.Address, "api/connections/quiet/stream")),
                Stream(h, new Uri(h.Gateway.Address, "api/streams/quiet")));
            TestContext.Current.SendDiagnosticMessage($"quiet streams elapsed_ms={timer.ElapsedMilliseconds}");
            string[] events = ["data: event-0", "data: event-1", "data: event-2"];
            Assert.Equal(events, outcomes[0].Events);
            Assert.True(outcomes[0].Completed);
            Assert.Equal(events[..1], outcomes[1].Events);
            Assert.False(outcomes[1].Completed);
            Assert.Equal(events[..2], outcomes[2].Events);
            Assert.False(outcomes[2].Completed);
            // 被掐断的两条，网关同时取消了发往下游的请求，下游的连接跟着放掉。
            var seen = h.Upstream.Requests.ToDictionary(item => item.Path, StringComparer.Ordinal);
            Assert.Equal(3, seen.Count);
            Assert.True(await seen["/api/connections/quiet/mcp"].Finished.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            Assert.False(await seen["/api/connections/quiet/stream"].Finished.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            Assert.False(await seen["/api/streams/quiet"].Finished.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        }, [explicitTimeout], clusterIdle: TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task 登录会话调代发路由回401且不转发_访问令牌照常转_同带Cookie与坏令牌不降级_连接查询照旧收会话()
    {
        await Run(async h =>
        {
            // 只带登录会话：读、不带防伪令牌的写、带防伪令牌的写，一律 401，都到不了下游。
            await Unauthenticated(h.Browser, HttpMethod.Get, Mcp(h, "demo"), "会话 GET");
            await Unauthenticated(h.Browser, HttpMethod.Post, Mcp(h, "demo"), "会话 POST", Json());
            using (var csrf = await h.Browser.GetAsync(new Uri(h.Gateway.Address, "auth/csrf"), Ct))
            {
                csrf.EnsureSuccessStatusCode();
                using var antiforgery = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync(Ct));
                await Unauthenticated(h.Browser, HttpMethod.Post, Mcp(h, "demo"), "会话 POST 带防伪令牌", Json(),
                    (antiforgery.RootElement.GetProperty("headerName").GetString()!, antiforgery.RootElement.GetProperty("token").GetString()!));
            }
            // 同带会话 Cookie 与坏的 Authorization：空值、只有方案名、别的方案、无效令牌、两个令牌拼在一起，都不退回到会话。
            string[] invalid = ["", "Bearer", "Bearer ", "Basic dXNlcjpwYXNz", "Bearer invalid-token", $"Bearer {h.AccessToken}, Bearer {h.AccessToken}"];
            for (var index = 0; index < invalid.Length; index++)
                await Unauthenticated(h.Browser, HttpMethod.Post, Mcp(h, "demo"), "会话加坏的 Authorization #" + index, Json(), ("Authorization", invalid[index]));
            // 什么凭据都不带的也一样，进不了转发，连接不会被它拿去长时间占着。
            await Unauthenticated(h.Bearer, HttpMethod.Get, Mcp(h, "demo"), "匿名 GET");
            // 头名大小写、空值与重复的头，用原始 HTTP 报文发（HttpClient 会把头名改成规范写法）。
            var cookie = $"Cookie: {IdentityClientDefaults.SessionCookieName}={h.SessionCookie}\r\n";
            Assert.Equal(401, await Raw(h, cookie + "AUTHORIZATION:\r\n"));
            Assert.Equal(401, await Raw(h, cookie + $"Authorization: Bearer {h.AccessToken}\r\nAuthorization: Bearer {h.AccessToken}\r\n"));
            Assert.Equal(401, await Raw(h, cookie));
            Assert.Empty(h.Upstream.Requests);

            // 访问令牌照常转；头名与方案名都写成小写也认（头名不分大小写，RFC 6750 的方案名也不分）。
            Assert.Equal(200, await Raw(h, $"authorization: bearer {h.AccessToken}\r\n"));
            Assert.Equal("mcp", (await h.Upstream.Next(Ct)).Route);
            // 带着访问令牌、碰巧也带着会话 Cookie 的写请求：不要防伪令牌，按访问令牌认人，Cookie 不往下游带。
            using (var both = new HttpRequestMessage(HttpMethod.Post, Mcp(h, "demo")) { Content = Json() })
            {
                both.Headers.Authorization = new AuthenticationHeaderValue("Bearer", h.AccessToken);
                using var response = await h.Browser.SendAsync(both, Ct);
                Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
            }
            var forwarded = await h.Upstream.Next(Ct);
            Assert.Null(forwarded.Header("Cookie"));
            Assert.NotEqual("Bearer " + h.AccessToken, forwarded.Header("Authorization"));

            // 另一条 /api/connections/{**rest} 照旧两种都收：本人的连接、管理接口经登录会话也走得通（契约草案第 6.2 节）。
            string[] queries = ["api/connections", "api/connections/", "api/connections/admin/grants"];
            foreach (var path in queries)
            {
                using var response = await h.Browser.GetAsync(new Uri(h.Gateway.Address, path), Ct);
                Assert.True(response.StatusCode == HttpStatusCode.OK, path + " " + await response.Content.ReadAsStringAsync(Ct));
                var seen = await h.Upstream.Next(Ct);
                Assert.Equal("other", seen.Route);
                Assert.Equal(Issuer, new JsonWebToken(seen.Header("Authorization")![7..]).Issuer);
            }
        });
    }

    [Fact]
    public async Task 路径的大小写_尾斜杠_编码与点段_网关与下游按同一套路由归类_会话进不了代发端点()
    {
        // 网关按路由匹配判断是不是代发路由，下游（身份服务）照同一个模板映射代发端点。同一条请求两边的判断要一致：
        // 网关当成别的路由放行了会话、下游却把它当代发端点，就绕开了「只收访问令牌」。这里逐个变体对一遍。
        string[] mcp =
        [
            "/api/connections/demo/mcp", "/api/connections/demo/mcp/", "/API/CONNECTIONS/demo/MCP", "/api/connections/demo/mcp?x=1",
            "/api/connections/demo/./mcp", "/api/connections/other/../demo/mcp", "/api/connections/x/%2e%2e/demo/mcp",
            "/api/connections/%64emo/mcp", "/api/connections/demo/%6Dcp", "/api/connections/admin/mcp"
        ];
        string[] other =
        [
            "/api/connections/demo%2Fmcp", "/api/connections/demo/mcp%2F", "/api/connections/demo%2fmcp", "/api/connections//demo/mcp",
            "/api/connections/demo/mcp/extra", "/api/connections/demo/%256Dcp", "/api/connections/demo%252Fmcp", "/api/connections/demo/mcp%20"
        ];
        await Run(async h =>
        {
            foreach (var (path, expected) in mcp.Select(path => (path, "mcp")).Concat(other.Select(path => (path, "other"))))
            {
                var target = new Uri(h.Gateway.Address.GetLeftPart(UriPartial.Authority) + path, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
                using (var withSession = new HttpRequestMessage(HttpMethod.Get, target))
                using (var response = await h.Browser.SendAsync(withSession, Ct))
                {
                    // 网关当成代发路由的，会话回 401；当成别的路由的，会话照常转到下游，由下游归类。
                    var gatewaySaysMcp = response.StatusCode == HttpStatusCode.Unauthorized;
                    if (!gatewaySaysMcp)
                    {
                        Assert.True(response.StatusCode == HttpStatusCode.OK, path + " " + response.StatusCode);
                        Assert.Equal("other", (await h.Upstream.Next(Ct)).Route);
                    }
                    Assert.True(gatewaySaysMcp == (expected == "mcp"), $"{path}：网关把它当成{(gatewaySaysMcp ? "代发路由" : "别的路由")}");
                }
                using var withToken = new HttpRequestMessage(HttpMethod.Get, target);
                withToken.Headers.Authorization = new AuthenticationHeaderValue("Bearer", h.AccessToken);
                using (var response = await h.Bearer.SendAsync(withToken, Ct))
                    Assert.True(response.StatusCode == HttpStatusCode.OK, path + " " + response.StatusCode);
                var seen = await h.Upstream.Next(Ct);
                TestContext.Current.SendDiagnosticMessage($"{path} -> gateway {expected}, upstream {seen.Route} {seen.RawTarget}");
                Assert.True(seen.Route == expected, $"{path}：下游收到 {seen.RawTarget}，归成 {seen.Route}");
            }
            Assert.Empty(h.Upstream.Requests);
        });
    }

    [Fact]
    public async Task 拆分部署把两条连接器路由换到身份服务的簇_受众随之换_不带尾段的路径也走连接器路由_兜底照旧是平台()
    {
        // 拆分部署（ADR-025 §12.2 第 2 条）只改两条路由的 Cluster。三个簇指向同一个替身，靠内部令牌的受众分辨请求走的是哪条路由。
        await Run(async h =>
        {
            using (var request = new HttpRequestMessage(HttpMethod.Post, Mcp(h, "demo")) { Content = Json() })
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", h.AccessToken);
                using var response = await h.Bearer.SendAsync(request, Ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
            Assert.Equal(("mcp", "kun-identity"), RouteAndAudience(await h.Upstream.Next(Ct)));
            await Unauthenticated(h.Browser, HttpMethod.Post, Mcp(h, "demo"), "拆分部署下会话 POST", Json());
            string[] connections = ["api/connections", "api/connections/", "api/connections/admin/grants"];
            foreach (var path in connections)
            {
                using var response = await h.Browser.GetAsync(new Uri(h.Gateway.Address, path), Ct);
                Assert.True(response.StatusCode == HttpStatusCode.OK, path + " " + response.StatusCode);
                Assert.Equal(("other", "kun-identity"), RouteAndAudience(await h.Upstream.Next(Ct)));
            }
            using (var response = await h.Browser.GetAsync(new Uri(h.Gateway.Address, "api/connectionsx"), Ct))
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(("other", "jiangxin-platform"), RouteAndAudience(await h.Upstream.Next(Ct)));
            Assert.Empty(h.Upstream.Requests);
        }, connectionsCluster: "kun-identity");

        static (string Route, string Audience) RouteAndAudience(Seen seen) => (seen.Route, Assert.Single(new JsonWebToken(seen.Header("Authorization")![7..]).Audiences));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 宿主把UseRouting放在UseKunGateway之后_代发路由一律拒绝_会话与访问令牌都到不了下游(bool suppressFrameworkCheck)
    {
        // 宿主要先 UseRouting 再 UseKunGateway。顺序反了，授权中间件在路由之前跑，框架的端点中间件对带授权要求的代理端点直接抛错（500）；
        // 宿主要是还关了这项检查（RouteOptions.SuppressCheckForUnhandledSecurityMetadata），请求会走进代理管线，这时由网关自己拦：
        // 只收访问令牌的路由见不到入站凭据检查的记号就 401、不转发，记一条错误日志。带有效访问令牌也拒：这是配置错误，宁可拒绝。
        using var tls = GatewayTestHost.Certificate(); using var key = RSA.Create(2048);
        using var reservation = LoopbackPort.Reserve(); using var misorderedReservation = LoopbackPort.Reserve();
        var address = new Uri($"https://localhost:{reservation.Port}/");
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"));
        await using var upstream = await Upstream.Start();
        var routes = Delivered();
        GatewayCluster[] clusters = [new("jiangxin-platform", upstream.Address), new("jiangxin-operations", upstream.Address)];
        // 照要求的顺序装的网关：在这里登录，拿到会话 Cookie 与访问令牌。
        await using var gateway = await GatewayTestHost.Start(reservation, tls, identity.Issuer, IdentityServerHost.ClientId, IdentityServerHost.Resource,
            identity.Secret, redis.ConnectionString, Issuer, routes, clusters, key);
        var (browserClient, cookies) = GatewayTestHost.Browser(tls); using var browser = browserClient;
        await identity.SignInAsync(browser); await gateway.CompleteLogin(browser);
        var session = cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]; Assert.NotNull(session);
        var stored = await gateway.Services.GetRequiredService<ISessionStore>().GetAsync(session.Value, Ct); Assert.NotNull(stored);
        // 顺序配错的网关，同一套路由与下游。不在它上面登录（匿名请求在它那里先被兜底授权策略拦下），会话照多副本共用会话存储的样子搬过去：
        // 配错的副本上线时，别的副本签下的会话照样会带进来。
        var logs = new LogCapture();
        await using var misordered = await GatewayTestHost.Start(misorderedReservation, tls, identity.Issuer, IdentityServerHost.ClientId, IdentityServerHost.Resource,
            identity.Secret, redis.ConnectionString, Issuer, routes, clusters, key, routingAfterGateway: true, configure: services =>
            {
                services.AddSingleton<ILoggerProvider>(logs);
                if (suppressFrameworkCheck) services.Configure<RouteOptions>(options => options.SuppressCheckForUnhandledSecurityMetadata = true);
            });
        await misordered.Services.GetRequiredService<ISessionStore>().SetAsync(session.Value, stored, TimeSpan.FromMinutes(5), Ct);
        var target = new Uri(misordered.Address, "api/connections/demo/mcp");
        var (bearerClient, _) = GatewayTestHost.Browser(tls); using var bearer = bearerClient;
        var token = ("Authorization", "Bearer " + stored.AccessToken);
        if (suppressFrameworkCheck)
        {
            await Unauthenticated(browser, HttpMethod.Get, target, "顺序配错：会话 GET");
            await Unauthenticated(bearer, HttpMethod.Post, target, "顺序配错：访问令牌 POST", Json(), token);
        }
        else
        {
            using (var response = await browser.GetAsync(target, Ct)) Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            using var request = new HttpRequestMessage(HttpMethod.Post, target) { Content = Json() };
            request.Headers.TryAddWithoutValidation(token.Item1, token.Item2);
            using (var response = await bearer.SendAsync(request, Ct)) Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        }
        Assert.Empty(upstream.Requests);
        // 两次请求各一条错误日志：关了框架检查的是网关这一条（事件 70，只带路由 id），没关的是框架抛的错。令牌与 Cookie 不进日志。
        var errors = logs.Entries.Where(entry => entry.Level >= LogLevel.Error).ToArray();
        Assert.Equal(2, errors.Length);
        Assert.All(errors, entry =>
        {
            Assert.DoesNotContain(stored.AccessToken, entry.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(session.Value, entry.Message, StringComparison.Ordinal);
            if (!suppressFrameworkCheck) { Assert.Equal(nameof(InvalidOperationException), entry.Exception); return; }
            Assert.Equal(("Kun.Gateway", 70, LogLevel.Error), (entry.Category, entry.Id.Id, entry.Level));
            Assert.Contains("connections-mcp", entry.Message, StringComparison.Ordinal);
            Assert.Contains("UseRouting", entry.Message, StringComparison.Ordinal);
        });
    }

    private async Task Run(Func<Harness, Task> body, GatewayRoute[]? extra = null, TimeSpan? clusterIdle = null, string? connectionsCluster = null)
    {
        using var tls = GatewayTestHost.Certificate(); using var key = RSA.Create(2048); using var reservation = LoopbackPort.Reserve();
        var address = new Uri($"https://localhost:{reservation.Port}/");
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"));
        await using var upstream = await Upstream.Start();
        // connectionsCluster：把交付表里的两条连接器路由换到另一个簇（拆分部署的形状），簇也指向替身。
        var routes = Delivered().Select(route => connectionsCluster is not null && route.Id is "connections-mcp" or "connections"
            ? route with { Cluster = connectionsCluster } : route).ToList();
        routes.InsertRange(routes.FindIndex(route => route.Id == "platform"), extra ?? []);
        var clusters = new List<GatewayCluster> { new("jiangxin-platform", upstream.Address), new("jiangxin-operations", upstream.Address) };
        if (connectionsCluster is not null) clusters.Add(new(connectionsCluster, upstream.Address));
        await using var gateway = await GatewayTestHost.Start(reservation, tls, identity.Issuer, IdentityServerHost.ClientId, IdentityServerHost.Resource,
            identity.Secret, redis.ConnectionString, Issuer, routes, clusters, key,
            configure: services => { if (clusterIdle is { } idle) services.AddSingleton<IProxyConfigFilter>(new ClusterIdle("jiangxin-platform", idle)); });
        var (browserClient, cookies) = GatewayTestHost.Browser(tls); using var browser = browserClient;
        await identity.SignInAsync(browser); await gateway.CompleteLogin(browser);
        var session = cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]; Assert.NotNull(session);
        var stored = await gateway.Services.GetRequiredService<ISessionStore>().GetAsync(session.Value, Ct);
        Assert.NotNull(stored?.AccessToken);
        var (bearerClient, _) = GatewayTestHost.Browser(tls); using var bearer = bearerClient;
        await body(new Harness(gateway, upstream, browser, bearer, stored.AccessToken, session.Value, identity));
    }

    /// <summary>网关宿主交付的路由表，经宿主自己的读取代码。</summary>
    internal static GatewayRoute[] Delivered() => GatewayRouteTable.Read(new ConfigurationBuilder()
        .AddJsonFile(Path.Combine(Root(), "hosts/Kun.Gateway.Host/appsettings.json"), optional: false, reloadOnChange: false).Build().GetSection("Gateway:Routes"));

    private static Uri Mcp(Harness h, string connector) => new(h.Gateway.Address, $"api/connections/{connector}/mcp");

    private static StringContent Json() => new("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json");

    // 断言网关回 401 的 ErrorDetail 与 Bearer 质询。label 写进失败信息，令牌不写进去。
    private static async Task Unauthenticated(HttpClient client, HttpMethod method, Uri target, string label, HttpContent? content = null, (string Name, string Value)? header = null)
    {
        using var request = new HttpRequestMessage(method, target) { Content = content };
        if (header is { } extra) request.Headers.TryAddWithoutValidation(extra.Name, extra.Value);
        using var response = await client.SendAsync(request, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{label}: {response.StatusCode} {body}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var detail = JsonDocument.Parse(body);
        Assert.Equal("UNAUTHENTICATED", detail.RootElement.GetProperty("code").GetString());
        Assert.Contains(response.Headers.WwwAuthenticate, challenge => challenge.Scheme == "Bearer");
    }

    // 经网关的明文监听发一条原始 HTTP/1.1 的 GET 到代发路由，返回状态码。
    private static async Task<int> Raw(Harness h, string headers)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(h.Gateway.HttpAddress.Host, h.Gateway.HttpAddress.Port, Ct);
        await using var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET /api/connections/demo/mcp HTTP/1.1\r\nHost: {h.Gateway.HttpAddress.Authority}\r\n{headers}Connection: close\r\n\r\n"), Ct);
        using var reader = new StreamReader(stream, Encoding.ASCII);
        var status = await reader.ReadLineAsync(Ct);
        Assert.NotNull(status);
        return int.Parse(status.Split(' ')[1], CultureInfo.InvariantCulture);
    }

    // 读到下一行 data:；流正常结束回 null。
    private static async Task<string?> NextData(StreamReader reader, TimeSpan timeout)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct); deadline.CancelAfter(timeout);
        while (await reader.ReadLineAsync(deadline.Token) is { } line)
            if (line.StartsWith("data:", StringComparison.Ordinal)) return line;
        return null;
    }

    // 读完一条 SSE 流：收到的 data: 行，以及流是正常结束（true）还是被中途掐断（false）。
    private static async Task<(string[] Events, bool Completed)> Stream(Harness h, Uri target)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, target) { Content = Json() };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", h.AccessToken);
        using var response = await h.Bearer.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, target + " " + response.StatusCode);
        var events = new List<string>();
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(Ct);
            using var reader = new StreamReader(stream);
            while (await NextData(reader, TimeSpan.FromSeconds(30)) is { } line) events.Add(line);
            return (events.ToArray(), true);
        }
        catch (IOException) { return (events.ToArray(), false); }
    }

    private static string Root()
    {
        var path = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(path, "Kun.slnx"))) path = Directory.GetParent(path)!.FullName;
        return path;
    }

    private sealed record Harness(GatewayTestHost Gateway, Upstream Upstream, HttpClient Browser, HttpClient Bearer, string AccessToken, string SessionCookie, IdentityServerHost Identity);

    // 收下网关写的日志，核对级别、事件号与内容（令牌、Cookie 不能出现在里面）。
    private sealed class LogCapture : ILoggerProvider
    {
        internal ConcurrentQueue<(string Category, LogLevel Level, EventId Id, string Message, string? Exception)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
        public void Dispose() { }

        private sealed class Logger(LogCapture owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Entries.Enqueue((category, logLevel, eventId, formatter(state, exception), exception?.GetType().Name));
        }
    }

    // 顶替转发组件缺省的 100 秒：只改指定 cluster 的活动超时，与网关宿主按 Gateway:Clusters 配的一样落在 cluster 上。
    private sealed class ClusterIdle(string cluster, TimeSpan timeout) : IProxyConfigFilter
    {
        public ValueTask<ClusterConfig> ConfigureClusterAsync(ClusterConfig config, CancellationToken cancel) => ValueTask.FromResult(config.ClusterId == cluster
            ? config with { HttpRequest = (config.HttpRequest ?? new()) with { ActivityTimeout = timeout } } : config);
        public ValueTask<RouteConfig> ConfigureRouteAsync(RouteConfig route, ClusterConfig? cluster, CancellationToken cancel) => ValueTask.FromResult(route);
    }

    private sealed record Seen(string Method, string Path, string RawTarget, string Route, IReadOnlyDictionary<string, string> Headers, string Body)
    {
        internal string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
        /// <summary>下游这边的处理是走完了（true），还是被调用方或网关取消了（false）。</summary>
        internal TaskCompletionSource<bool> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>身份服务替身：照契约草案的模板映射代发端点，其余路径归为别的；按连接器编号或路径选回什么。</summary>
    private sealed class Upstream(WebApplication app) : IAsyncDisposable
    {
        internal const int GatedEvents = 3;
        internal string Address => app.Urls.Single();
        internal ConcurrentQueue<Seen> Requests { get; } = new();
        internal SemaphoreSlim Gate { get; } = new(0);
        private readonly SemaphoreSlim _arrived = new(0);

        internal static async Task<Upstream> Start()
        {
            var builder = WebApplication.CreateSlimBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
            var app = builder.Build(); var upstream = new Upstream(app);
            app.Map("/api/connections/{connectorId}/mcp", http => upstream.Handle(http, "mcp"));
            app.Map("/{**path}", http => upstream.Handle(http, "other"));
            await app.StartAsync(Ct); return upstream;
        }

        /// <summary>取下一条收到的请求；10 秒内没有就失败。</summary>
        internal async Task<Seen> Next(CancellationToken cancellationToken)
        {
            Assert.True(await _arrived.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken), "下游没有收到请求。");
            Assert.True(Requests.TryDequeue(out var seen));
            return seen;
        }

        private async Task Handle(HttpContext http, string route)
        {
            var ct = http.RequestAborted;
            using var reader = new StreamReader(http.Request.Body);
            var seen = new Seen(http.Request.Method, http.Request.Path.Value ?? "", http.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget, route,
                http.Request.Headers.ToDictionary(item => item.Key, item => item.Value.ToString(), StringComparer.OrdinalIgnoreCase), await reader.ReadToEndAsync(ct));
            Requests.Enqueue(seen); _arrived.Release();
            try
            {
                var connector = route == "mcp" ? http.GetRouteValue("connectorId") as string : null;
                if (connector == "gated") await Sse(http, Enumerable.Repeat(TimeSpan.Zero, GatedEvents).ToArray(), gated: true);
                else if (connector == "quiet" || http.Request.Path.Value is "/api/connections/quiet/stream" or "/api/streams/quiet")
                    await Sse(http, [TimeSpan.Zero, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6)], gated: false);
                else if (connector == "legacy" && HttpMethods.IsGet(http.Request.Method))
                {
                    http.Response.StatusCode = StatusCodes.Status405MethodNotAllowed; http.Response.Headers.Allow = "POST";
                }
                else await http.Response.WriteAsJsonAsync(new Dictionary<string, string> { ["route"] = route }, ct);
                seen.Finished.TrySetResult(true);
            }
            catch (OperationCanceledException) { seen.Finished.TrySetResult(false); }
            catch (IOException) { seen.Finished.TrySetResult(false); }
        }

        // 写一条 SSE 流：每个事件之前先等对应的间隔（gated 时改为等测试放行），写完立刻 flush。
        private async Task Sse(HttpContext http, TimeSpan[] gaps, bool gated)
        {
            var ct = http.RequestAborted;
            http.Response.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-store"; http.Response.Headers["X-Accel-Buffering"] = "no";
            http.Response.Headers["Mcp-Session-Id"] = "upstream-session-1";
            await http.Response.StartAsync(ct); await http.Response.Body.FlushAsync(ct);
            for (var index = 0; index < gaps.Length; index++)
            {
                if (gated) await Gate.WaitAsync(ct); else await Task.Delay(gaps[index], ct);
                await http.Response.WriteAsync($"id: {index}\ndata: event-{index}\n\n", ct);
                await http.Response.Body.FlushAsync(ct);
            }
        }

        public async ValueTask DisposeAsync() { await app.DisposeAsync(); Gate.Dispose(); _arrived.Dispose(); }
    }
}
