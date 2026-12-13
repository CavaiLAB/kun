using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Kun.Testing;
using Kun.Testing.Containers;
using Kun.Testing.Gateway;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Kun.Platform.Host.Tests;

public sealed class PlatformBootstrapModeTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task 未配库冷启动引导_实时探针通过后落盘0600凭据_自动执行迁移建超管并永久封口()
    {
        var ct = TestContext.Current.CancellationToken;
        using var tls = GatewayTestHost.Certificate();
        using var gatewayPort = LoopbackPort.Reserve();
        using var platformPort = LoopbackPort.Reserve();
        using var rsa = RSA.Create(2048);
        var issuer = new Uri($"http://127.0.0.1:{platformPort.Port}/");
        var shell = new Uri($"https://localhost:{gatewayPort.Port}/");
        var directory = Directory.CreateTempSubdirectory("kun-cold-bootstrap-");
        var bootstrapDir = Path.Combine(directory.FullName, "bootstrap-state");
        try
        {
            await using var redis = new RedisFixture();
            await redis.InitializeAsync(ct);
            var (settings, secret) = await PlatformIdentityHostTests.Prepare(postgres, directory.FullName, issuer, shell);
            var assets = Directory.CreateDirectory(Path.Combine(settings["Identity:PagesRoot"]!, "assets"));
            await File.WriteAllTextAsync(Path.Combine(assets.FullName, "first-run-v1.json"), """{"page":"/login/setup"}""", ct);
            settings.Remove("Identity:TrustedProxyNetworks:0");
            settings.Remove("Identity:TrustedProxyNetworks:1");

            // 移除全部预置数据库连接文件，模拟零数据库配置的首次冷启动容器！
            settings.Remove("ConnectionFiles:App");
            settings.Remove("ConnectionFiles:PlatformAuthz");
            settings.Remove("ConnectionFiles:PlatformAudit");
            settings.Remove("ConnectionFiles:Migrations");
            settings.Remove("ConnectionFiles:MigrationAdmin");
            settings["Bootstrap:Directory"] = bootstrapDir;
            settings["Bootstrap:DefaultProfile"] = "standalone";
            settings["Bootstrap:Issuer"] = issuer.AbsoluteUri;

            var (routes, clusters) = PlatformIdentityHostTests.ProductionRoutes(issuer);
            await using var gateway = await GatewayTestHost.Start(
                gatewayPort, tls, issuer.AbsoluteUri, "jiangxin-gateway", "https://api.kun.test", secret,
                redis.ConnectionString, "https://gateway.kun.test/s2s", routes, clusters, rsa);
            settings["S2S:JwksUri"] = new Uri(gateway.HttpAddress, ".well-known/jwks.json").AbsoluteUri;

            string[] args = ["--environment=Development", "--patch", Path.Combine(directory.FullName, "environment.yml")];
            Assert.True(PlatformBootstrapMode.ShouldEnterColdStart(
                new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
                args));

            platformPort.Dispose();
            var adminPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
            for (var attempt = 0; attempt < 2; attempt++)
            {
                // 第二轮模拟角色及成员已经落库、私有卷封口尚未写入即断电。
                if (attempt == 1) File.Delete(Path.Combine(bootstrapDir, PlatformBootstrapMode.SealedFileName));
                var completedSignal = false;
                await using (var coldHost = PlatformBootstrapMode.BuildColdStartHost(
                    args,
                    PlatformIdentity.Extend,
                    builder =>
                    {
                        builder.Configuration.AddInMemoryCollection(settings);
                        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, platformPort.Port));
                        PlatformIdentity.Configure(builder);
                    },
                    onCompleted: () => completedSignal = true))
                {
                    await coldHost.StartAsync(ct);
                    using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true });

                    // 1. 冷启动下 /readyz 返回 503 bootstrap_pending，/login 302 跳转 /login/setup，/api/identity/setup 报告 databaseConfigured = false
                    using (var ready = await browser.GetAsync(new Uri(issuer, "readyz"), ct))
                        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
                    using (var loginRedirect = await browser.GetAsync(new Uri(issuer, "login"), ct))
                    {
                        Assert.Equal(HttpStatusCode.Redirect, loginRedirect.StatusCode);
                        Assert.Equal("/login/setup", loginRedirect.Headers.Location!.OriginalString);
                    }

                    var status = await browser.GetFromJsonAsync<JsonElement>(new Uri(issuer, "api/identity/setup"), ct);
                    Assert.Equal("local", status.GetProperty("state").GetString());
                    Assert.False(status.GetProperty("databaseConfigured").GetBoolean());
                    Assert.Equal("standalone", status.GetProperty("defaultProfile").GetString());

                    // 2. 领取 CSRF 并对 PostgreSQL 发起实时探针
                    var csrf = await browser.GetFromJsonAsync<JsonElement>(new Uri(issuer, "api/identity/csrf"), ct);
                    var csrfHeader = csrf.GetProperty("header").GetString()!;
                    var csrfToken = csrf.GetProperty("token").GetString()!;

                    var pg = new NpgsqlConnectionStringBuilder(postgres.ConnectionString);
                    async Task RejectUnconfirmedAsync(string? database)
                    {
                        using var unconfirmed = new HttpRequestMessage(HttpMethod.Post, new Uri(issuer, "api/identity/setup"))
                        {
                            Content = JsonContent.Create(new
                            {
                                username = "bypass",
                                password = Convert.ToHexString(RandomNumberGenerator.GetBytes(20)),
                                bootstrap = new
                                {
                                    profile = "standalone",
                                    postgres = new
                                    {
                                        host = pg.Host,
                                        port = pg.Port,
                                        database,
                                        username = pg.Username,
                                        password = pg.Password,
                                        sslMode = "disable"
                                    }
                                }
                            })
                        };
                        unconfirmed.Headers.Add(csrfHeader, csrfToken);
                        using var rejected = await browser.SendAsync(unconfirmed, ct);
                        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                        if (attempt == 0) Assert.False(File.Exists(Path.Combine(bootstrapDir, PlatformBootstrapMode.PostgresSecretFileName)));
                    }
                    await RejectUnconfirmedAsync(pg.Database);
                    using (var probeReq = new HttpRequestMessage(HttpMethod.Post, new Uri(issuer, "api/identity/setup/probe"))
                    {
                        Content = JsonContent.Create(new
                        {
                            target = "postgres",
                            postgres = new
                            {
                                host = pg.Host,
                                port = pg.Port,
                                database = pg.Database,
                                username = pg.Username,
                                password = pg.Password,
                                sslMode = "disable"
                            }
                        })
                    })
                    {
                        probeReq.Headers.Add(csrfHeader, csrfToken);
                        using var probeRes = await browser.SendAsync(probeReq, ct);
                        Assert.Equal(HttpStatusCode.OK, probeRes.StatusCode);
                        var probeBody = await probeRes.Content.ReadFromJsonAsync<JsonElement>(ct);
                        Assert.True(probeBody.GetProperty("ok").GetBoolean());
                    }

                    await RejectUnconfirmedAsync("changed-after-probe");

                    // 3. 提交单机引导配置 + 初始超管账号：落盘 0600 连接文件、自动执行 EF 迁移、建超管并永久封口
                    using (var setupReq = new HttpRequestMessage(HttpMethod.Post, new Uri(issuer, "api/identity/setup"))
                    {
                        Content = JsonContent.Create(new
                        {
                            username = "coldbootadmin",
                            password = adminPassword,
                            bootstrap = new
                            {
                                profile = "standalone",
                                postgres = new
                                {
                                    host = pg.Host,
                                    port = pg.Port,
                                    database = pg.Database,
                                    username = pg.Username,
                                    password = pg.Password,
                                    sslMode = "disable"
                                },
                                redis = new { enabled = false, host = "", port = 6379 },
                                site = new { systemName = "单机测试平台", dataDirectory = Path.Combine(bootstrapDir, "data") }
                            }
                        })
                    })
                    {
                        setupReq.Headers.Add(csrfHeader, csrfToken);
                        using var setupRes = await browser.SendAsync(setupReq, ct);
                        Assert.Equal(HttpStatusCode.NoContent, setupRes.StatusCode);
                    }

                    Assert.True(completedSignal);
                    Assert.True(PlatformBootstrapMode.IsSealed(bootstrapDir));
                    var pgSecretPath = Path.Combine(bootstrapDir, PlatformBootstrapMode.PostgresSecretFileName);
                    var configJsonPath = Path.Combine(bootstrapDir, PlatformBootstrapMode.ConfigFileName);
                    Assert.True(File.Exists(pgSecretPath));
                    Assert.True(File.Exists(configJsonPath));
                    if (!OperatingSystem.IsWindows())
                    {
                        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(pgSecretPath));
                    }
                    // 脱敏元数据文件绝不包含数据库明文密码
                    if (!string.IsNullOrEmpty(pg.Password))
                    {
                        Assert.DoesNotContain(pg.Password, await File.ReadAllTextAsync(configJsonPath, ct), StringComparison.Ordinal);
                    }

                    // 再次调用 POST /api/identity/setup 永久拒绝（409 Conflict）
                    using (var repeatReq = new HttpRequestMessage(HttpMethod.Post, new Uri(issuer, "api/identity/setup"))
                    {
                        Content = JsonContent.Create(new { username = "attacker", password = adminPassword })
                    })
                    {
                        repeatReq.Headers.Add(csrfHeader, csrfToken);
                        using var repeatRes = await browser.SendAsync(repeatReq, ct);
                        Assert.Equal(HttpStatusCode.Conflict, repeatRes.StatusCode);
                    }

                    await coldHost.StopAsync(ct);

                }
            }

            // 4. 切换到正式在线 PlatformHost（无需手工传 ConnectionFiles，自动从已封口 Bootstrap:Directory 加载），超管立即可登录！
            Assert.False(PlatformBootstrapMode.ShouldEnterColdStart(
                    new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
                    args));

            await using (var onlinePlatform = PlatformIdentityHostTests.Build(args, settings, platformPort.Port))
            {
                await onlinePlatform.StartAsync(ct);
                var (authBrowser, _) = GatewayTestHost.Browser(tls);
                using var ownedBrowser = authBrowser;
                Assert.Equal("authenticated", await PlatformIdentityHostTests.SignIn(authBrowser, issuer, "coldbootadmin", adminPassword, null, null));
                await PlatformFirstRunTests.SwitchToPlatformAsync(authBrowser, issuer, ct);
                await gateway.CompleteLogin(authBrowser);
                using var tenantsRes = await authBrowser.GetAsync(new Uri(shell, "api/tenancy/tenants"), ct);
                Assert.Equal(HttpStatusCode.OK, tenantsRes.StatusCode);
            }
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
