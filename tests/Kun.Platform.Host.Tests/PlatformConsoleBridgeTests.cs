using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Kun.Testing;
using Kun.Testing.Containers;
using Kun.Testing.Gateway;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Kun.Platform.Host.Tests;

// 与直连发行方的引导测试互补。只在网关源保留浏览器 Cookie，经真实 BFF 完成整段冷启和登录。
public sealed class PlatformConsoleBridgeTests
{
    [Fact]
    public async Task 同源网关_冷启动探针通过后初始化_账号换取默认企业会话与一致的权限快照()
    {
        var ct = TestContext.Current.CancellationToken;
        await RunAsync(null, ct);

        // 只在显式传入私有临时目录时，再起一套空库供跨仓浏览器联验。自动化断言始终执行。
        if (Environment.GetEnvironmentVariable("KUN_CONSOLE_PREVIEW_DIRECTORY") is { Length: > 0 } preview)
        {
            Assert.True(Path.IsPathFullyQualified(preview));
            Assert.True(File.Exists(Path.Combine(preview, "auth", "assets", "first-run-v1.json")));
            Assert.True(File.Exists(Path.Combine(preview, "admin", "index.html")));
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromHours(8));
            await RunAsync(preview, limit.Token);
        }
    }

    private static async Task RunAsync(string? preview, CancellationToken ct)
    {
        await using var postgres = new PostgresFixture();
        await postgres.InitializeAsync(ct);
        await using var redis = new RedisFixture();
        await redis.InitializeAsync(ct);
        using var tls = GatewayTestHost.Certificate();
        using var gatewayPort = LoopbackPort.Reserve();
        using var platformPort = LoopbackPort.Reserve();
        using var rsa = RSA.Create(2048);
        var issuer = new Uri($"http://127.0.0.1:{platformPort.Port}/");
        var shell = new Uri($"https://localhost:{gatewayPort.Port}/");
        var directory = Directory.CreateTempSubdirectory("kun-console-bridge-");
        try
        {
            var (settings, secret) = await PlatformIdentityHostTests.Prepare(postgres, directory.FullName, issuer, shell);
            if (preview is null)
            {
                var assets = Directory.CreateDirectory(Path.Combine(settings["Identity:PagesRoot"]!, "assets"));
                await File.WriteAllTextAsync(Path.Combine(assets.FullName, "first-run-v1.json"), """{"page":"/login/setup"}""", ct);
            }
            else settings["Identity:PagesRoot"] = Path.Combine(preview, "auth");
            foreach (var key in settings.Keys.Where(k => k.StartsWith("ConnectionFiles:", StringComparison.Ordinal) ||
                k.StartsWith("Identity:TrustedProxyNetworks:", StringComparison.Ordinal)).ToList()) settings.Remove(key);
            // 预览目录的生命周期由启动器负责。推荐路径与部署者显式配置的浏览根相互独立。
            var data = preview is null ? Directory.CreateDirectory(Path.Combine(directory.FullName, "data")).FullName :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".jiangxin", "g0-preview-data");
            Assert.True(Directory.Exists(data));
            settings["Bootstrap:DefaultDataDirectory"] = data;
            settings["Bootstrap:Directory"] = Path.Combine(directory.FullName, "bootstrap");
            settings["Bootstrap:DefaultProfile"] = "standalone";
            settings["Bootstrap:Issuer"] = issuer.AbsoluteUri;

            var (routes, clusters) = PlatformIdentityHostTests.ProductionRoutes(issuer);
            await using var gateway = await GatewayTestHost.Start(gatewayPort, tls, issuer.AbsoluteUri,
                settings["Identity:Clients:0:ClientId"]!, settings["Identity:Clients:0:Resource"]!, secret, redis.ConnectionString,
                settings["S2S:Issuer"]!, routes, clusters, rsa, map: app =>
                {
                    if (preview is not null) MapPages(app, preview);
                });
            settings["S2S:JwksUri"] = new Uri(gateway.HttpAddress, ".well-known/jwks.json").AbsoluteUri;
            string[] args = ["--environment=Development", "--patch", Path.Combine(directory.FullName, "environment.yml")];
            var pg = new NpgsqlConnectionStringBuilder(postgres.ConnectionString);
            var database = new { host = pg.Host, port = pg.Port, database = pg.Database, username = pg.Username, password = pg.Password, sslMode = "disable" };
            var adminPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
            var (browser, cookies) = GatewayTestHost.Browser(tls);
            using var owned = browser;
            browser.BaseAddress = shell;
            platformPort.Dispose();
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (var cold = PlatformBootstrapMode.BuildColdStartHost(args, PlatformIdentity.Extend, builder =>
            {
                builder.Configuration.AddInMemoryCollection(settings);
                builder.WebHost.UseUrls(issuer.AbsoluteUri);
                builder.Logging.ClearProviders();
                PlatformIdentity.Configure(builder);
            }, onCompleted: () => completed.TrySetResult()))
            {
                await cold.StartAsync(ct);
                var setup = await browser.GetFromJsonAsync<JsonElement>("auth/identity/setup", ct);
                Assert.Equal("local", setup.GetProperty("state").GetString());
                Assert.Equal(data, setup.GetProperty("defaultDataDirectory").GetString());
                if (preview is null)
                {
                    var listing = await Post("setup/directories", new { });
                    Assert.Equal(data, listing.GetProperty("current").GetString());
                    Assert.Equal(directory.FullName, listing.GetProperty("parent").GetString());
                    Assert.Equal(data, listing.GetProperty("presets")[0].GetProperty("path").GetString());
                    var parent = await Post("setup/directories", new { path = directory.FullName });
                    Assert.Contains(parent.GetProperty("directories").EnumerateArray(), d => d.GetProperty("path").GetString() == data);
                    var probe = await Post("setup/probe", new { target = "postgres", postgres = database });
                    Assert.True(probe.GetProperty("ok").GetBoolean());
                    Assert.NotNull(cookies.GetCookies(new Uri(shell, "auth/identity/setup"))["kun.probe.postgres"]);
                    await Post("setup", new
                    {
                        username = "consoleadmin",
                        password = adminPassword,
                        bootstrap = new
                        {
                            profile = "standalone",
                            postgres = database,
                            redis = new { enabled = false, host = "", port = 6379 },
                            site = new { systemName = "本机联验", dataDirectory = data }
                        }
                    });
                    Assert.True(completed.Task.IsCompletedSuccessfully);
                }
                else
                {
                    await GatewayTestHost.WritePrivate(Path.Combine(preview, "connection.json"),
                        JsonSerializer.Serialize(new
                        {
                            url = shell,
                            pin = Convert.ToBase64String(SHA256.HashData(tls.PublicKey.ExportSubjectPublicKeyInfo())),
                            postgres = database,
                            redis = redis.ConnectionString,
                            data
                        }));
                    while (!completed.Task.IsCompleted && !File.Exists(Path.Combine(preview, "stop"))) await Task.Delay(200, ct);
                    if (!completed.Task.IsCompleted) return;
                }
                await cold.StopAsync(ct);
            }

            await using var online = PlatformIdentityHostTests.Build(args, settings, platformPort.Port);
            await online.StartAsync(ct);
            Assert.Equal("complete", (await browser.GetFromJsonAsync<JsonElement>("auth/identity/setup", ct)).GetProperty("state").GetString());
            if (preview is not null)
            {
                await File.WriteAllTextAsync(Path.Combine(preview, "online"), "ready", ct);
                while (!File.Exists(Path.Combine(preview, "stop"))) await Task.Delay(300, ct);
                return;
            }

            var result = await Post("login", new { identifier = "consoleadmin", password = adminPassword });
            Assert.Equal("authenticated", result.GetProperty("status").GetString());
            var session = await browser.GetFromJsonAsync<JsonElement>("auth/session", ct);
            var access = await browser.GetFromJsonAsync<JsonElement>("api/integrations/console-access", ct);
            foreach (var key in new[] { "subject", "tenantId", "membershipId", "identityRevision" })
            {
                Assert.NotEqual(JsonValueKind.Null, session.GetProperty(key).ValueKind);
                Assert.Equal(session.GetProperty(key).GetRawText(), access.GetProperty(key).GetRawText());
            }
            Assert.True(access.GetProperty("allowed").GetBoolean());
            Assert.True(access.GetProperty("singleEnterprise").GetBoolean());
            Assert.True(access.GetProperty("isAdministrator").GetBoolean());
            Assert.False(access.GetProperty("isPlatform").GetBoolean());
            Assert.Equal(3000, access.GetProperty("ttlMs").GetInt32());
            const string logPath = "api/integrations/audit/runtime-logs?limit=20";
            using (var workspace = await browser.GetAsync(logPath, ct))
                Assert.Equal(HttpStatusCode.Forbidden, workspace.StatusCode);
            var choice = await Post("session/switch", new { });
            Assert.Equal("selection_required", choice.GetProperty("status").GetString());
            var selected = await Post("login/select", new { ticket = choice.GetProperty("ticket").GetString(), membership_id = (string?)null });
            Assert.Equal("authenticated", selected.GetProperty("status").GetString());
            var platformAccess = await browser.GetFromJsonAsync<JsonElement>("api/integrations/console-access", ct);
            var operatorSession = await browser.GetFromJsonAsync<JsonElement>("auth/session", ct);
            foreach (var key in new[] { "subject", "identityRevision" })
                Assert.Equal(operatorSession.GetProperty(key).GetRawText(), platformAccess.GetProperty(key).GetRawText());
            Assert.True(platformAccess.GetProperty("isPlatform").GetBoolean());
            Assert.True(platformAccess.GetProperty("isAdministrator").GetBoolean());
            using var runtimeLogs = await browser.GetAsync(logPath, ct);
            Assert.Equal(HttpStatusCode.OK, runtimeLogs.StatusCode);
            var logs = await runtimeLogs.Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.False(string.IsNullOrWhiteSpace(logs.GetProperty("host").GetString()));
            Assert.True(logs.TryGetProperty("items", out _));
            // 真宿主要求显式标注可省略的构造参数。客户端沿用原协议，只提交本次修改的值。
            const string permissionPath = "api/integrations/apps/k3s_observability/me/permissions";
            const string overviewPath = "api/integrations/cluster-observability/overview";
            var appPath = $"api/integrations/org-console/{session.GetProperty("tenantId").GetGuid():D}/apps/k3s_observability";
            using (var disabled = await browser.GetAsync(overviewPath, ct))
                Assert.Equal(HttpStatusCode.Forbidden, disabled.StatusCode);
            var mounted = await Write(HttpMethod.Put, appPath, new { name = "K3s 节点与可观测中心", enabled = true });
            Assert.True(mounted.GetProperty("enabled").GetBoolean());
            var snapshot = await browser.GetFromJsonAsync<JsonElement>(permissionPath, ct);
            foreach (var key in new[] { "subject", "identityRevision" })
                Assert.Equal(operatorSession.GetProperty(key).GetRawText(), snapshot.GetProperty(key).GetRawText());
            Assert.Equal("k3s_observability", snapshot.GetProperty("appCode").GetString());
            Assert.Equal(6, snapshot.GetProperty("menus").GetArrayLength());
            Assert.Equal(6, snapshot.GetProperty("buttons").GetArrayLength());
            var overview = await browser.GetFromJsonAsync<JsonElement>(overviewPath, ct);
            Assert.Equal("host_runtime", overview.GetProperty("sourceMode").GetString());
            var unmounted = await Write(HttpMethod.Put, appPath, new { name = "K3s 节点与可观测中心", enabled = false });
            Assert.False(unmounted.GetProperty("enabled").GetBoolean());
            using (var revoked = await browser.GetAsync(overviewPath, ct))
                Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
            var notification = await Write(HttpMethod.Post, "api/integrations/notifications/simulate", new { category = "approval" });
            Assert.Equal("approval", notification.GetProperty("category").GetString());
            Assert.NotEqual(Guid.Empty, notification.GetProperty("id").GetGuid());
            Assert.False(string.IsNullOrWhiteSpace(notification.GetProperty("title").GetString()));
            // 应用试登录会单独追加回调地址。没有传名称时须沿用原有名称。
            const string applications = "api/integrations/applications";
            const string callback = "https://app.example.test/return";
            const string trial = "https://app.example.test/trial";
            var app = await Write(HttpMethod.Post, applications,
                new { name = "授权回调测试", appKind = "spa", redirectUris = new[] { callback } });
            var clientId = app.GetProperty("application").GetProperty("clientId").GetString();
            var updated = await Write(HttpMethod.Put, applications + "/" + clientId, new { redirectUris = new[] { callback, trial } });
            Assert.Equal("授权回调测试", updated.GetProperty("displayName").GetString());
            Assert.Contains(updated.GetProperty("redirectUris").EnumerateArray(), uri => uri.GetString() == trial);
            Assert.Empty(cookies.GetCookies(issuer));

            async Task<JsonElement> Write(HttpMethod method, string path, object body)
            {
                var csrf = await browser.GetFromJsonAsync<JsonElement>("auth/csrf", ct);
                using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
                request.Headers.Add(csrf.GetProperty("headerName").GetString()!, csrf.GetProperty("token").GetString()!);
                using var response = await browser.SendAsync(request, ct);
                Assert.True(response.StatusCode == HttpStatusCode.OK, $"{method} {path} returned {(int)response.StatusCode}");
                return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            }

            async Task<JsonElement> Post(string path, object body)
            {
                var csrf = await browser.GetFromJsonAsync<JsonElement>("auth/identity/csrf", ct);
                using var request = new HttpRequestMessage(HttpMethod.Post, "auth/identity/" + path) { Content = JsonContent.Create(body) };
                request.Headers.Add(csrf.GetProperty("header").GetString()!, csrf.GetProperty("token").GetString()!);
                using var response = await browser.SendAsync(request, ct);
                response.EnsureSuccessStatusCode();
                return response.StatusCode == HttpStatusCode.NoContent ? default : await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            }
        }
        finally { directory.Delete(true); }
    }

    private static void MapPages(WebApplication app, string root)
    {
        app.MapGet("/favicon.ico", () => Results.NoContent()).AllowAnonymous();
        var types = new FileExtensionContentTypeProvider();
        foreach (var (url, folder) in new[] { ("/login", "auth"), ("/admin", "admin") })
        {
            var page = Path.Combine(root, folder, "index.html");
            app.MapGet(url + "/", (HttpContext http) => Serve(http, page)).AllowAnonymous();
            foreach (var asset in Directory.EnumerateFiles(Path.Combine(root, folder, "assets")))
            {
                var name = Path.GetFileName(asset);
                if (!name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')) continue;
                app.MapGet(url + "/assets/" + name, (HttpContext http) => Serve(http, asset)).AllowAnonymous();
            }
        }
        foreach (var page in new[] { "platform", "setup", "select-tenant", "consent", "connector/{id}", "account", "account/{section}" })
            app.MapGet("/login/" + page, (HttpContext http) => Serve(http, Path.Combine(root, "auth", "index.html"))).AllowAnonymous();

        IResult Serve(HttpContext http, string file)
        {
            if (!http.Request.IsHttps || http.Request.Host.Host != "localhost" || !types.TryGetContentType(file, out var type))
                return Results.NotFound();
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers.ContentSecurityPolicy = "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; object-src 'none'; base-uri 'none'; frame-ancestors 'none'";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.File(file, type);
        }
    }
}
