using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Kun.Configuration.Secrets;
using Kun.Testing;
using Kun.Testing.Containers;
using Kun.Testing.Gateway;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Kun.Platform.Host.Tests;

public sealed class PlatformVaultTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task 离线迁移_四个受限登录_真实网关登录_写入恢复和删除只返回元数据()
    {
        var ct = TestContext.Current.CancellationToken;
        using var tls = GatewayTestHost.Certificate();
        using var gatewayPort = LoopbackPort.Reserve();
        using var platformPort = LoopbackPort.Reserve();
        using var rsa = RSA.Create(2048);
        var issuer = new Uri($"http://127.0.0.1:{platformPort.Port}/");
        var shell = new Uri($"https://localhost:{gatewayPort.Port}/");
        var directory = Directory.CreateTempSubdirectory("kun-vault-");
        try
        {
            await using var redis = new RedisFixture(); await redis.InitializeAsync(ct);
            var (settings, secret) = await PlatformIdentityHostTests.Prepare(postgres, directory.FullName, issuer, shell);
            await ConfigureVault(settings, directory.FullName);
            settings.Remove("Identity:TrustedProxyNetworks:0");
            settings.Remove("Identity:TrustedProxyNetworks:1");
            var (routes, clusters) = PlatformIdentityHostTests.ProductionRoutes(issuer);
            await using var gateway = await GatewayTestHost.Start(gatewayPort, tls, issuer.AbsoluteUri, "jiangxin-gateway", "https://api.kun.test", secret,
                redis.ConnectionString, "https://gateway.kun.test/s2s", routes, clusters, rsa);
            settings["S2S:JwksUri"] = new Uri(gateway.HttpAddress, ".well-known/jwks.json").AbsoluteUri;
            string[] args = ["--environment=Development", "--patch", Path.Combine(directory.FullName, "environment.yml")];
            await using (var migration = PlatformIdentityHostTests.Build(["--migrate-only", .. args], settings)) await PlatformMigrations.RunAsync(migration, ct);
            await using (var migration = PlatformIdentityHostTests.Build(["--migrate-only", .. args], settings)) await PlatformMigrations.RunAsync(migration, ct);
            settings.Remove("Vault:MigrationConnectionFile");
            await using (var job = PlatformIdentityHostTests.Build([PlatformOperatorBootstrap.Argument, .. args], settings)) await PlatformOperatorBootstrap.RunAsync(job, ct);
            platformPort.Dispose();
            await using var platform = PlatformIdentityHostTests.Build(args, settings, platformPort.Port);
            await platform.StartAsync(ct);
            Assert.Null(platform.Services.GetService<VaultDirectory>());
            Assert.Null(platform.Services.GetService<EncryptedSecretStore>());
            var (browser, _) = GatewayTestHost.Browser(tls); using var owned = browser;
            var entries = new Uri(shell, "api/integrations/vault/entries");
            using var anonymous = await browser.GetAsync(entries, ct);
            Assert.False(anonymous.IsSuccessStatusCode);
            Assert.Equal("password_change_required", await PlatformIdentityHostTests.SignIn(browser, issuer, "ops", "Bootstrap-Horse-2026", null, "Operator-Horse-2026"));
            await gateway.CompleteLogin(browser);
            var csrf = await PlatformIdentityHostTests.Csrf(browser, shell);
            var value = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            var operation = Guid.NewGuid();
            var input = new { purpose = "connector", displayName = "测试", reason = "新增", changes = new[] { new { key = "TOKEN", value, expectedVersion = 0 } } };

            async Task<string> Send(string path, object? body, Guid? id, HttpStatusCode expected)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, entries.AbsoluteUri + "/abc" + path);
                if (body is not null) request.Content = JsonContent.Create(body, body.GetType());
                request.Headers.Add(csrf.Header, csrf.Token);
                if (id.HasValue) request.Headers.Add("Idempotency-Key", id.Value.ToString("D"));
                using var response = await browser.SendAsync(request, ct);
                var text = await response.Content.ReadAsStringAsync(ct);
                Assert.DoesNotContain(value, text, StringComparison.Ordinal);
                Assert.True(expected == response.StatusCode, $"期望 {expected}，收到 {response.StatusCode} {text}");
                return text;
            }
            await Send("", input, null, HttpStatusCode.BadRequest);
            var first = await Send("", input, operation, HttpStatusCode.OK);
            Assert.Equal(first, await Send("", input, operation, HttpStatusCode.OK));
            Assert.Equal(first, await Send("/recover", null, operation, HttpStatusCode.OK));
            var published = await browser.GetStringAsync(entries, ct);
            Assert.DoesNotContain(value, published, StringComparison.Ordinal);
            var versions = JsonSerializer.Deserialize<JsonElement>(published);
            Assert.Equal(1, Assert.Single(versions.EnumerateArray()).GetProperty("publishedVersion").GetInt64());
            async Task<HttpStatusCode> Bind(string consumer, bool bound)
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, new Uri(shell, "api/integrations/vault/bindings"))
                {
                    Content = JsonContent.Create(new { reference = "secretRef://platform/vault/connector/abc/TOKEN", consumer, slot = "client", bound })
                };
                request.Headers.Add(csrf.Header, csrf.Token);
                using var response = await browser.SendAsync(request, ct);
                return response.StatusCode;
            }
            Assert.Equal(HttpStatusCode.Forbidden, await Bind("kun.config", true));
            Assert.Equal(HttpStatusCode.NoContent, await Bind("kun.identity.server", true));
            await Send("/delete", new { reason = "仍有引用" }, Guid.NewGuid(), HttpStatusCode.Conflict);
            Assert.Equal(HttpStatusCode.NoContent, await Bind("kun.identity.server", false));
            await Send("/delete", new { reason = "注销" }, Guid.NewGuid(), HttpStatusCode.NoContent);
            Assert.Equal("[]", await browser.GetStringAsync(entries, ct));
            await Send("", input, Guid.NewGuid(), HttpStatusCode.Conflict);
        }
        finally { directory.Delete(true); }
    }

    private async Task ConfigureVault(Dictionary<string, string?> settings, string root)
    {
        settings["Vault:Enabled"] = "true";
        settings["Vault:Approved:kun.identity.server:0:Name"] = "vault/connector/abc/TOKEN";
        settings["Vault:Approved:kun.identity.server:0:Scope"] = "platform";
        settings["Vault:CurrentKeyId"] = "v1";
        async Task FileSetting(string name, string contents)
        {
            var path = Path.Combine(root, name.Replace(':', '-'));
            await GatewayTestHost.WritePrivate(path, contents);
            settings["Vault:" + name] = path;
        }
        await FileSetting("KeyFiles:v1", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        await FileSetting("MigrationConnectionFile", postgres.ConnectionString);
        foreach (var name in new[] { "SecretTenant", "SecretPlatform", "DirectoryTenant", "DirectoryPlatform" })
        {
            var role = "vault_" + name.ToLowerInvariant();
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            await PlatformIdentityHostTests.Admin(postgres, $"CREATE ROLE {role} LOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD '{password}'; GRANT CONNECT ON DATABASE {PostgresFixture.DatabaseName} TO {role}");
            settings["Vault:" + name + "Role"] = role;
            await FileSetting(name + "ConnectionFile", new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Username = role, Password = password }.ConnectionString);
        }
    }
}
