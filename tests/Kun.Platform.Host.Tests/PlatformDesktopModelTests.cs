using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Kun.Gateway;
using Kun.Testing;
using Kun.Testing.Containers;
using Kun.Testing.Gateway;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Npgsql;

namespace Kun.Platform.Host.Tests;

// 桌面客户端这类公开客户端的访问令牌经网关调平台宿主里的模型调用面（S1-MGW-024），端到端真跑：生产入口装配的平台宿主并入同进程身份分支（打开模型组件，接一个假的模型上游）；
// 网关是网关组件的真实组合（GatewayTestHost，不含网关宿主的原生审计与 Apollo），用网关宿主交付的路由表；公开客户端照桌面客户端的方式登录
// （授权码、PKCE、本机回环回调、不带 resource、scope 含 offline_access）。宿主装配、开户与公开客户端登录沿用 PlatformIdentityHostTests 的夹具；
// 密码都在运行时生成，引导密码从准备好的 Secret 文件读。
public sealed class PlatformDesktopModelTests(PostgresFixture postgres) : PlatformTestFixture(postgres), IClassFixture<PostgresFixture>
{
    private const string DesktopClientId = "desktop-model", DesktopName = "桌面客户端";
    // 另一个公开客户端：登记的 Resource 与网关受众（Gateway:IdentityAudience）不一致。
    private const string ForeignClientId = "desktop-foreign", ForeignName = "受众不符的桌面客户端", ForeignResource = "https://elsewhere.qian.test";
    private const string Visible = "api/models/available", Models = "api/models/v1/models", Completions = "api/models/v1/chat/completions";
    // 假上游发出流式回复的第一块以后，最多等这么久让客户端收到它；攒齐了才回的话，客户端在上游发完以前什么都收不到，只能等到这里超时。
    private static readonly TimeSpan FirstChunkWait = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task 公开客户端不带resource登录后访问令牌受众是网关受众_经网关列模型只见开放给本租户的_非流式与流式对话转到上游并原样回来_流式逐块到达_刷新后照样能调_受众不符的公开客户端401_没有租户的人403_现状吊销自己的刷新令牌后旧访问令牌到期前照样能调()
    {
        using var tls = GatewayTestHost.Certificate(); using var gatewayPort = LoopbackPort.Reserve(); using var platformPort = LoopbackPort.Reserve();
        var shell = new Uri($"https://localhost:{gatewayPort.Port}/"); var issuer = new Uri($"http://127.0.0.1:{platformPort.Port}/");
        var directory = Directory.CreateTempSubdirectory("kun-desktop-model-");
        try
        {
            // 一、假的模型上游（OpenAI 兼容）：记下收到的每个请求；流式回复先发一块，等客户端经平台宿主与网关收到它，再发后面的。
            var calls = new ConcurrentQueue<UpstreamCall>();
            var firstChunkSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var streamedInOrder = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reply = JsonNode.Parse("""
                {"id":"chatcmpl-fixture","object":"chat.completion","created":1764633600,"model":"fixture-chat",
                 "choices":[{"index":0,"message":{"role":"assistant","content":"你好，我是假上游。"},"finish_reason":"stop"}],
                 "usage":{"prompt_tokens":3,"completion_tokens":7,"total_tokens":10},"provider_private":"upstream-only"}
                """)!;
            var replyText = reply.ToJsonString();
            var upstreamBuilder = WebApplication.CreateSlimBuilder();
            upstreamBuilder.WebHost.UseUrls("http://127.0.0.1:0"); upstreamBuilder.Logging.ClearProviders();
            await using var upstream = upstreamBuilder.Build();
            upstream.MapPost("/v1/chat/completions", async (HttpContext http) =>
            {
                var body = (await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted))!.AsObject();
                calls.Enqueue(new UpstreamCall(body, http.Request.Headers.Authorization.ToString()));
                if ((bool?)body["stream"] != true)
                {
                    http.Response.ContentType = "application/json";
                    await http.Response.WriteAsync(replyText, http.RequestAborted);
                    return;
                }
                http.Response.ContentType = "text/event-stream";
                await http.Response.WriteAsync("data: " + Chunk("你") + "\n\n", http.RequestAborted);
                await http.Response.Body.FlushAsync(http.RequestAborted);
                streamedInOrder.TrySetResult(await Task.WhenAny(firstChunkSeen.Task, Task.Delay(FirstChunkWait, http.RequestAborted)) == firstChunkSeen.Task);
                await http.Response.WriteAsync("data: " + Chunk("好") + "\n\ndata: [DONE]\n\n", http.RequestAborted);
            });
            await upstream.StartAsync(Ct);
            var upstreamBase = upstream.Urls.Single() + "/v1";

            // 二、平台宿主的配置照同进程形状准备；网关 BFF 是 Identity:Clients:0，它登记的 Resource 就是网关受众。再登记两个公开客户端：受众一致的与不一致的。
            //     环境 overlay 打开模型组件（缺省组合里是关的），批准的出口是假上游。
            var (settings, clientSecret) = await PlatformIdentityHostTests.Prepare(Postgres, directory.FullName, issuer, shell);
            var audience = settings["Identity:Clients:0:Resource"]!;
            PublicClient(settings, 1, DesktopClientId, DesktopName, audience);
            PublicClient(settings, 2, ForeignClientId, ForeignName, ForeignResource);
            var overlay = Path.Combine(directory.FullName, "environment.yml");
            var entries = JsonNode.Parse(await File.ReadAllTextAsync(overlay, Ct))!.AsArray();
            entries.Add(new JsonObject
            {
                ["id"] = "model-gateway",
                ["disabled"] = false,
                ["config"] = new JsonObject
                {
                    ["approvedUpstreams"] = new JsonArray(new JsonObject { ["id"] = "fixture", ["provider"] = "openai-compatible", ["baseUrl"] = upstreamBase })
                }
            });
            await File.WriteAllTextAsync(overlay, entries.ToJsonString(), Ct);
            string[] args = ["--environment=Development", "--patch", overlay];

            // 三、网关照网关宿主交付的路由表起（/api/models/... 走兜底路由 /api/{**rest} 到平台簇），再起平台宿主：迁移、系统组件修订、引导首个平台运营，最后是在线副本。
            await using var redis = new RedisFixture(); await redis.InitializeAsync(Ct);
            var (routes, clusters) = PlatformIdentityHostTests.ProductionRoutes(issuer);
            using var signing = RSA.Create(2048);
            await using var gateway = await GatewayTestHost.Start(gatewayPort, tls, issuer.AbsoluteUri, settings["Identity:Clients:0:ClientId"]!, audience, clientSecret,
                redis.ConnectionString, settings["S2S:Issuer"]!, routes, clusters, signing,
                rateLimits: new GatewayRateLimits { KeyPrefix = "qian:desktop-model:" + Guid.NewGuid().ToString("N"), IpPermitLimit = 10_000, TenantPermitLimit = 10_000, UserPermitLimit = 10_000 });
            settings["S2S:JwksUri"] = new Uri(gateway.HttpAddress, ".well-known/jwks.json").AbsoluteUri;
            await using (var job = PlatformIdentityHostTests.Build(["--migrate-only", .. args], settings)) await PlatformMigrations.RunAsync(job, Ct);
            await using (var job = PlatformIdentityHostTests.Build([PlatformSystemRevisions.Argument, .. args], settings)) await PlatformSystemRevisions.RunAsync(job, Ct);
            await using (var job = PlatformIdentityHostTests.Build([PlatformOperatorBootstrap.Argument, .. args], settings)) await PlatformOperatorBootstrap.RunAsync(job, Ct);
            platformPort.Dispose();
            await using var platform = PlatformIdentityHostTests.Build(args, settings, platformPort.Port);
            await platform.StartAsync(Ct);
            var runtime = platform.Services.GetRequiredService<PlatformRuntime>();
            Assert.True(runtime.IsReady);
            Assert.Contains(runtime.Profile.Entries, entry => entry.Id == "model-gateway");

            // 四、平台运营经网关登录（首登改掉引导密码），开一个租户；再经网关的运营簇配模型目录：
            //     chat 开放给这个租户，hidden 开放给别的租户，draft 开放给这个租户但没有启用。
            var operatorName = settings["Bootstrap:Username"]!;
            var operatorPassword = NewPassword();
            var (operatorBrowser, _) = GatewayTestHost.Browser(tls); using var _operator = operatorBrowser;
            Assert.Equal("password_change_required", await PlatformIdentityHostTests.SignIn(operatorBrowser, issuer, operatorName,
                (await File.ReadAllTextAsync(settings["Bootstrap:PasswordFile"]!, Ct)).TrimEnd('\r', '\n'), null, operatorPassword));
            await gateway.CompleteLogin(operatorBrowser);
            var csrf = await PlatformIdentityHostTests.Csrf(operatorBrowser, shell);
            var adminInitial = NewPassword(); var adminPassword = NewPassword();
            var administrator = await PlatformIdentityHostTests.NewAdmin(operatorBrowser, shell, csrf, "桌面租户管理员", "deskadmin", adminInitial);
            var tenant = await PlatformIdentityHostTests.OpenTenant(operatorBrowser, shell, csrf, runtime, "desk", "桌面租户", administrator, adminInitial,
                [.. PlatformIdentityHostTests.PreinstalledSystem, "qian.model-gateway"]);
            await Catalog(operatorBrowser, shell, csrf, "upstreams",
                new { id = "fixture", label = "假上游", provider = "openai-compatible", baseUrl = upstreamBase, credentialRef = (string?)null, revision = 0 });
            await Catalog(operatorBrowser, shell, csrf, "models", Model("chat", "fixture-chat", tenant));
            await Catalog(operatorBrowser, shell, csrf, "models", Model("hidden", "fixture-hidden", Guid.CreateVersion7()));
            await Catalog(operatorBrowser, shell, csrf, "models", Model("draft", "fixture-draft", tenant));
            await Catalog(operatorBrowser, shell, csrf, "models/chat:enable", new { revision = 1 });
            await Catalog(operatorBrowser, shell, csrf, "models/hidden:enable", new { revision = 1 });

            // 五、租户管理员在浏览器里登录身份服务（首登改密），桌面客户端照它的方式登录：授权码、PKCE、本机回环回调、不带 resource、scope 含 offline_access，人在确认页点「允许」。
            //     不带 resource 时单资源客户端按登记缺省（RFC 8707），访问令牌的受众就是登记的 Resource，即网关受众；令牌是本租户的人。
            var (adminBrowser, _) = GatewayTestHost.Browser(tls); using var _admin = adminBrowser;
            Assert.Equal("password_change_required", await PlatformIdentityHostTests.SignIn(adminBrowser, issuer, "deskadmin", adminInitial, tenant, adminPassword));
            var first = await PlatformIdentityHostTests.DesktopSignIn(adminBrowser, issuer, DesktopClientId, DesktopName);
            var access = first.GetProperty("access_token").GetString()!;
            var claims = new JsonWebToken(access);
            Assert.Equal([audience], claims.Audiences);
            Assert.Equal((tenant.ToString("D"), "user"), (claims.GetClaim("tenant_id").Value, claims.GetClaim("principal_kind").Value));
            Assert.Contains("offline_access", claims.GetClaim("scope").Value.Split(' '));

            // 桌面客户端调 API 不带 Cookie，只带 Bearer。
            using var api = new HttpClient(new SocketsHttpHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null && certificate.GetCertHashString() == tls.GetCertHashString()
                }
            })
            { BaseAddress = shell };

            // 六、经网关列模型：看得到开放给本租户的 chat，看不到开放给别的租户的 hidden 与没启用的 draft。
            Assert.Equal(["chat"], JsonNode.Parse(await Ok(await Call(api, Visible, access)))!.AsArray().Select(model => (string?)model!["name"]));
            var listed = JsonNode.Parse(await Ok(await Call(api, Models, access)))!;
            Assert.Equal("list", (string?)listed["object"]);
            Assert.Equal(["chat"], listed["data"]!.AsArray().Select(model => (string?)model!["id"]));

            // 七、经网关调对话，非流式：假上游收到改成上游模型名的请求，不带任何凭据（没配 credentialRef，桌面客户端的令牌与网关的 S2S 令牌都不往外带）；
            //     回复的内容原样回来，模型名换成逻辑名，上游私有的字段不往外带（平台的投影规则）。
            var message = JsonNode.Parse(await Ok(await Call(api, Completions, access, Ask("chat"))))!;
            Assert.Equal("chat", (string?)message["model"]);
            foreach (var field in new[] { "id", "object", "created", "choices", "usage" }) Assert.True(JsonNode.DeepEquals(reply[field], message[field]), field);
            Assert.Null(message["provider_private"]);
            var sent = Assert.Single(calls);
            Assert.Equal(("fixture-chat", false, ""), ((string?)sent.Body["model"], (bool?)sent.Body["stream"], sent.Authorization));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""[{"role":"user","content":"你好"}]"""), sent.Body["messages"]));

            // 八、流式：响应头一到就开始读，收到第一块才放行上游发后面的。逐块到达时上游在等待期内等到放行；攒齐了才回则等到超时。
            using (var streaming = await Call(api, Completions, access, Ask("chat", stream: true), HttpCompletionOption.ResponseHeadersRead))
            {
                Assert.Equal(HttpStatusCode.OK, streaming.StatusCode);
                Assert.Equal("text/event-stream", streaming.Content.Headers.ContentType?.MediaType);
                // 平台宿主让前面的反向代理别缓冲的头，网关原样转出来。
                Assert.Equal(["no"], streaming.Headers.GetValues("X-Accel-Buffering"));
                using var reading = CancellationTokenSource.CreateLinkedTokenSource(Ct); reading.CancelAfter(FirstChunkWait * 4);
                using var reader = new StreamReader(await streaming.Content.ReadAsStreamAsync(reading.Token));
                var events = new List<string>();
                while (await reader.ReadLineAsync(reading.Token) is { } line)
                {
                    if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
                    events.Add(line["data: ".Length..]);
                    firstChunkSeen.TrySetResult();
                    if (events[^1] == "[DONE]") break;
                }
                Assert.True(await streamedInOrder.Task, "流式回复没有逐块到达：上游发出第一块以后，客户端在等待期内没收到它。");
                Assert.Equal("[DONE]", events[^1]);
                var chunks = events[..^1].Select(item => JsonNode.Parse(item)!).ToArray();
                Assert.Equal(["你", "好"], chunks.Select(chunk => (string?)chunk["choices"]![0]!["delta"]!["content"]));
                Assert.All(chunks, chunk => Assert.Equal("chat", (string?)chunk["model"]));
            }
            Assert.Equal(2, calls.Count);
            Assert.True((bool?)calls.Last().Body["stream"]);

            // 没开放给本租户的、没启用的模型调不到，请求不到上游。
            await AssertHttp(await Call(api, Completions, access, Ask("hidden")), HttpStatusCode.NotFound, "NOT_FOUND");
            await AssertHttp(await Call(api, Completions, access, Ask("draft")), HttpStatusCode.NotFound, "NOT_FOUND");
            Assert.Equal(2, calls.Count);

            // 九、刷新：只带 client_id 与刷新令牌（不带密钥、不带 resource），换到新的访问令牌，受众不变，照样能列模型、能调对话。
            var refreshed = await PlatformIdentityHostTests.DesktopToken(issuer, new()
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = DesktopClientId,
                ["refresh_token"] = first.GetProperty("refresh_token").GetString()!
            }, HttpStatusCode.OK);
            var renewed = refreshed.GetProperty("access_token").GetString()!;
            Assert.NotEqual(access, renewed);
            Assert.Equal([audience], new JsonWebToken(renewed).Audiences);
            Assert.Equal(["chat"], JsonNode.Parse(await Ok(await Call(api, Models, renewed)))!["data"]!.AsArray().Select(model => (string?)model!["id"]));
            Assert.Equal("chat", (string?)JsonNode.Parse(await Ok(await Call(api, Completions, renewed, Ask("chat"))))!["model"]);
            Assert.Equal(3, calls.Count);

            // 十、反例一：登记的 Resource 与网关受众不一致的公开客户端。同一个人照样登录，令牌的受众是它登记的 Resource；网关验受众不过，
            //     401 UNAUTHENTICATED（带 invalid_token 的 Bearer 质询），请求不到平台与上游。
            var foreign = await PlatformIdentityHostTests.DesktopSignIn(adminBrowser, issuer, ForeignClientId, ForeignName);
            var foreignAccess = foreign.GetProperty("access_token").GetString()!;
            Assert.Equal([ForeignResource], new JsonWebToken(foreignAccess).Audiences);
            foreach (var (path, body) in new (string, object?)[] { (Visible, null), (Models, null), (Completions, Ask("chat")) })
            {
                var rejected = await Call(api, path, foreignAccess, body);
                Assert.Contains("invalid_token", rejected.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
                await AssertHttp(rejected, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
            }
            Assert.Equal(3, calls.Count);

            // 十一、反例二：没有租户的人（平台运营，平台身份）用同一个公开客户端登录，令牌的 tenant_id 是 null；网关照常签 S2S 转给平台，模型调用面只收带租户的人，403。
            var platformDesktop = await PlatformIdentityHostTests.DesktopSignIn(operatorBrowser, issuer, DesktopClientId, DesktopName);
            var platformAccess = platformDesktop.GetProperty("access_token").GetString()!;
            Assert.Equal(JsonClaimValueTypes.JsonNull, new JsonWebToken(platformAccess).GetClaim("tenant_id").ValueType);
            await AssertHttp(await Call(api, Visible, platformAccess), HttpStatusCode.Forbidden, "AUTHZ_DENIED");
            await AssertHttp(await Call(api, Models, platformAccess), HttpStatusCode.Forbidden, "AUTHZ_DENIED");
            await AssertHttp(await Call(api, Completions, platformAccess, Ask("chat")), HttpStatusCode.Forbidden, "AUTHZ_DENIED");
            Assert.Equal(3, calls.Count);

            // 十二、反例三（现状）：桌面客户端退出登录，吊销自己的刷新令牌。它自己那份账号会话随即结束（原因 logout），刷新被拒，身份服务的 userinfo 也拒这张访问令牌；
            //      但网关只验访问令牌本身（签名、签发方、受众、有效期），平台宿主只比对身份修订下限，都不查会话，所以这张旧访问令牌在到期以前（15 分钟）经网关照样能列模型、能调对话。
            using (var revocation = new HttpClient())
            using (var revoked = await revocation.PostAsync(new Uri(issuer, "connect/revocation"), new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["token"] = refreshed.GetProperty("refresh_token").GetString()!,
                ["token_type_hint"] = "refresh_token",
                ["client_id"] = DesktopClientId
            }), Ct))
                Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
            Assert.Equal(["logout"], await Strings($"SELECT revoke_reason FROM plugin_qian_identity.sessions WHERE id = '{new JsonWebToken(renewed).GetClaim("sid").Value}'"));
            await PlatformIdentityHostTests.DesktopToken(issuer, new()
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = DesktopClientId,
                ["refresh_token"] = refreshed.GetProperty("refresh_token").GetString()!
            }, HttpStatusCode.BadRequest);
            using (var identity = new HttpClient())
            using (var userinfo = new HttpRequestMessage(HttpMethod.Get, new Uri(issuer, "connect/userinfo")))
            {
                userinfo.Headers.Authorization = new AuthenticationHeaderValue("Bearer", renewed);
                using var projected = await identity.SendAsync(userinfo, Ct);
                Assert.Equal(HttpStatusCode.Unauthorized, projected.StatusCode);
            }
            Assert.Equal(["chat"], JsonNode.Parse(await Ok(await Call(api, Models, renewed)))!["data"]!.AsArray().Select(model => (string?)model!["id"]));
            Assert.Equal("chat", (string?)JsonNode.Parse(await Ok(await Call(api, Completions, renewed, Ask("chat"))))!["model"]);
            Assert.Equal(4, calls.Count);
        }
        finally { NpgsqlConnection.ClearAllPools(); directory.Delete(true); }
    }

    private sealed record UpstreamCall(JsonObject Body, string Authorization);

    // 公开客户端照平台宿主说明登记：不带密钥，回调是不带端口的本机回环地址。
    private static void PublicClient(Dictionary<string, string?> settings, int index, string id, string name, string resource)
    {
        var prefix = $"Identity:Clients:{index}:";
        settings[prefix + "ClientId"] = id;
        settings[prefix + "ClientType"] = "public";
        settings[prefix + "DisplayName"] = name;
        settings[prefix + "RedirectUri"] = "http://127.0.0.1/callback";
        settings[prefix + "Resource"] = resource;
    }

    private static string NewPassword() => "Kun-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12));

    private static object Model(string name, string remoteName, Guid tenant) =>
        new { name, label = "测试模型 " + name, upstreamId = "fixture", remoteName, kind = "chat", capacity = 1024, allTenants = false, tenants = new[] { tenant }, revision = 0 };

    private static object Ask(string model, bool stream = false) => new { model, messages = new[] { new { role = "user", content = "你好" } }, stream };

    private static string Chunk(string content) =>
        new JsonObject
        {
            ["id"] = "chatcmpl-fixture-stream",
            ["object"] = "chat.completion.chunk",
            ["created"] = 1764633600,
            ["model"] = "fixture-chat",
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = new JsonObject { ["content"] = content } })
        }.ToJsonString();

    // 模型目录的写接口经网关的运营簇：浏览器会话带防伪令牌，每次写带新的幂等键，成功是 204。
    private static async Task Catalog(HttpClient browser, Uri shell, (string Header, string Token) csrf, string path, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(shell, "api/model-gateway/" + path)) { Content = JsonContent.Create(body, body.GetType()) };
        request.Headers.Add(csrf.Header, csrf.Token);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
        using var response = await browser.SendAsync(request, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.NoContent, path + " " + (int)response.StatusCode + " " + await response.Content.ReadAsStringAsync(Ct));
    }

    // 桌面客户端的一次 API 调用：只带 Bearer，有请求体时是 POST。
    private static async Task<HttpResponseMessage> Call(HttpClient api, string path, string token, object? body = null, HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType());
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await api.SendAsync(request, completion, Ct);
    }

    private static async Task<string> Ok(HttpResponseMessage response)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(Ct);
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.RequestMessage?.RequestUri?.AbsolutePath + " " + (int)response.StatusCode + " " + text);
            return text;
        }
    }

    private async Task<string[]> Strings(string sql)
    {
        await using var connection = new NpgsqlConnection(Postgres.ConnectionString); await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection); await using var reader = await command.ExecuteReaderAsync(Ct);
        var values = new List<string>();
        while (await reader.ReadAsync(Ct)) values.Add(reader.GetString(0));
        return [.. values];
    }
}
