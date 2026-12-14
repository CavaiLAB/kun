using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Kun.Identity.Abstractions;
using Kun.Testing;
using Kun.Testing.Containers;
using Kun.Testing.Gateway;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Platform.Host.Tests;

public sealed class PlatformFirstRunTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    internal static async Task SwitchToPlatformAsync(HttpClient browser, Uri issuer, CancellationToken ct)
    {
        async Task<JsonElement> SubmitAsync(string path, object body)
        {
            var csrf = await browser.GetFromJsonAsync<JsonElement>(new Uri(issuer, "api/identity/csrf"), ct);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(issuer, "api/identity/" + path)) { Content = JsonContent.Create(body) };
            request.Headers.Add(csrf.GetProperty("header").GetString()!, csrf.GetProperty("token").GetString());
            using var response = await browser.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        }
        var selection = await SubmitAsync("session/switch", new { });
        Assert.Equal("selection_required", selection.GetProperty("status").GetString());
        Assert.Equal(2, selection.GetProperty("choices").GetArrayLength());
        var signed = await SubmitAsync("login/select", new { ticket = selection.GetProperty("ticket").GetString(), membership_id = (Guid?)null });
        Assert.Equal("authenticated", signed.GetProperty("status").GetString());
    }

    [Fact]
    public async Task 首次引导需要安装者身份_并发只创建一人_可用账号登录_撤销后不重开()
    {
        var ct = TestContext.Current.CancellationToken;
        using var tls = GatewayTestHost.Certificate();
        using var gatewayPort = LoopbackPort.Reserve();
        using var platformPort = LoopbackPort.Reserve();
        using var rsa = RSA.Create(2048);
        var issuer = new Uri($"http://127.0.0.1:{platformPort.Port}/");
        var shell = new Uri($"https://localhost:{gatewayPort.Port}/");
        var directory = Directory.CreateTempSubdirectory("kun-first-run-");
        try
        {
            await using var redis = new RedisFixture(); await redis.InitializeAsync(ct);
            var (settings, secret) = await PlatformIdentityHostTests.Prepare(postgres, directory.FullName, issuer, shell);
            var assets = Directory.CreateDirectory(Path.Combine(settings["Identity:PagesRoot"]!, "assets"));
            await File.WriteAllTextAsync(Path.Combine(assets.FullName, "first-run-v1.json"), """{"page":"/login/setup"}""", ct);
            settings.Remove("Identity:TrustedProxyNetworks:0");
            settings.Remove("Identity:TrustedProxyNetworks:1");
            var (routes, clusters) = PlatformIdentityHostTests.ProductionRoutes(issuer);
            await using var gateway = await GatewayTestHost.Start(gatewayPort, tls, issuer.AbsoluteUri, "jiangxin-gateway", "https://api.kun.test", secret,
                redis.ConnectionString, "https://gateway.kun.test/s2s", routes, clusters, rsa);
            settings["S2S:JwksUri"] = new Uri(gateway.HttpAddress, ".well-known/jwks.json").AbsoluteUri;
            string[] args = ["--environment=Development", "--patch", Path.Combine(directory.FullName, "environment.yml")];
            await using (var migration = PlatformIdentityHostTests.Build(["--migrate-only", .. args], settings)) await PlatformMigrations.RunAsync(migration, ct);
            platformPort.Dispose();
            await using var platform = PlatformIdentityHostTests.Build(args, settings, platformPort.Port);
            await platform.StartAsync(ct);
            var (browser, _) = GatewayTestHost.Browser(tls); using var owned = browser;
            var api = new Uri(issuer, "api/identity/setup");
            var login = new Uri(issuer, "login?ReturnUrl=%2Fconnect%2Fauthorize%3Fclient_id%3Dkun-gateway");
            using var entry = await browser.GetAsync(login, ct);
            Assert.Equal(HttpStatusCode.Redirect, entry.StatusCode);
            Assert.Equal("/login/setup" + login.Query, entry.Headers.Location!.OriginalString);
            async Task<string?> State() => (await browser.GetFromJsonAsync<JsonElement>(api, ct)).GetProperty("state").GetString();
            Assert.Equal("local", await State());
            using var noToken = await browser.PostAsJsonAsync(api, new { username = "ops", password = "Example-Password" }, ct);
            Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
            var token = await browser.GetFromJsonAsync<JsonElement>(new Uri(issuer, "api/identity/csrf"), ct);
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
            async Task<HttpStatusCode> Submit(string username, string? setupKey = null, string? usePassword = null)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, api) { Content = JsonContent.Create(new { username, password = usePassword ?? password, setupKey }) };
                request.Headers.Add(token.GetProperty("header").GetString()!, token.GetProperty("token").GetString());
                using var response = await browser.SendAsync(request, ct);
                return response.StatusCode;
            }

            browser.DefaultRequestHeaders.Add("X-Forwarded-For", "192.0.2.5");
            Assert.Equal("installer", await State());
            Assert.Equal(HttpStatusCode.Forbidden, await Submit("forwarded"));
            browser.DefaultRequestHeaders.Remove("X-Forwarded-For");
            var configuration = platform.Services.GetRequiredService<IConfiguration>();
            var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var keyPath = Path.Combine(directory.FullName, "setup.key");
            await GatewayTestHost.WritePrivate(keyPath, key);
            configuration["Bootstrap:SetupKeyFile"] = keyPath;
            Assert.Equal("key", await State());
            Assert.Equal(HttpStatusCode.Forbidden, await Submit("wrong", new string('x', 64)));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, await Submit("weak", key, "short"));
            var accounts = platform.Services.GetRequiredService<PlatformRuntime>().Global("identity").IdentityAccounts();
            await accounts.CreatePersonAsync(new CreatePerson("Existing", [new IdentifierInput(IdentifierKind.Username, "existing", true)]), ct);
            Assert.Equal(HttpStatusCode.Conflict, await Submit("existing", key));
            var names = new[] { "installalpha", "installbeta" };
            var results = await Task.WhenAll(names.Select(name => Submit(name, key)));
            Assert.Single(results, status => status == HttpStatusCode.NoContent);
            Assert.Single(results, status => status == HttpStatusCode.Conflict);
            var winner = Array.IndexOf(results, HttpStatusCode.NoContent);
            Assert.Null(await accounts.FindPersonAsync(names[1 - winner], ct));
            Assert.Equal("complete", await State());
            Assert.Equal(HttpStatusCode.Conflict, await Submit("another", key));
            Assert.Equal("authenticated", await PlatformIdentityHostTests.SignIn(browser, issuer, names[winner], password, null, null));
            await SwitchToPlatformAsync(browser, issuer, ct);
            await gateway.CompleteLogin(browser);
            using var access = await browser.GetAsync(new Uri(shell, "api/tenancy/tenants"), ct);
            Assert.Equal(HttpStatusCode.OK, access.StatusCode);
            await PlatformIdentityHostTests.Admin(postgres, "DELETE FROM plugin_kun_authz.role_assignments WHERE tenant_id IS NULL");
            // 新的判定实例没有进程缓存，撤销后的持久状态仍然关闭首次入口。
            Assert.True(await new PlatformFirstRun(platform.Services, platform.Services.GetRequiredService<PlatformRuntime>()).IsInitializedAsync(ct));
            using var normal = await browser.GetAsync(login, ct);
            Assert.Equal(HttpStatusCode.OK, normal.StatusCode);
        }
        finally { directory.Delete(true); }
    }
}
