using System.Net;
using System.Text.Json;
using Kun.Identity.Abstractions;
using Kun.Runtime;
using Kun.Testing.Containers;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Kun.Identity.Server.Tests;

public sealed class AuthPluginsAndProbingTests(PostgresFixture postgres, RedisFixture redis) : IClassFixture<PostgresFixture>, IClassFixture<RedisFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Delivery : IIdentityCodeDelivery
    {
        public bool IsAvailable(string channel) => channel is "email" or "sms";
        public Task SendAsync(string channel, string destination, string code, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class PendingFirstRun : IIdentityFirstRun
    {
        public Task<bool> IsInitializedAsync(CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<bool> InitializeAsync(Func<CancellationToken, Task<Guid>> prepareAccount, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    [Fact]
    public async Task 登录渠道组件按需挂载与热卸载_未挂载渠道标为plugin_not_installed且端点回404()
    {
        await using var host = await AccountsHost.Start(
            postgres,
            redis: redis.ConnectionString,
            configure: builder =>
            {
                builder.Configuration["Identity:Channels:Registration"] = "true";
                builder.Services.AddSingleton<IIdentityCodeDelivery>(new Delivery());
            });

        var empty = JsonSerializer.SerializeToElement(new { });
        await host.Loader.MountAsync([
            new(new PluginEntry("auth.password", "kun.identity.auth.password", "1.0.0", ScopeKey.Global, 0, empty),
                new PasswordAuthChannelComponent(),
                [new ServiceKey(IdentityDefinition.AuthChannelsKey.Name + ":password")]),
            new(new PluginEntry("auth.email", "kun.identity.auth.email", "1.0.0", ScopeKey.Global, 0, empty),
                new EmailAuthChannelComponent(),
                [new ServiceKey(IdentityDefinition.AuthChannelsKey.Name + ":email")])
        ], Ct);

        await host.Service.LoginMethods.EditAsync(
            new LoginMethodsInput(
                0,
                [.. LoginMethodDocument.Default.Methods.Select(m => new LoginMethodSetting(m.Id, true, true))],
                new SsoSetting(),
                new TermsSetting()),
            Ct);

        var settingsView = await host.Service.LoginMethods.ViewAsync(Ct);
        Assert.True(settingsView.Methods.Single(m => m.Id == LoginMethodIds.Password).Available);
        Assert.True(settingsView.Methods.Single(m => m.Id == LoginMethodIds.Email).Available);
        Assert.Equal((false, LoginMethodService.PluginNotInstalled),
            (settingsView.Methods.Single(m => m.Id == LoginMethodIds.Sms).Available,
             settingsView.Methods.Single(m => m.Id == LoginMethodIds.Sms).Reason));
        Assert.Equal((false, LoginMethodService.PluginNotInstalled),
            (settingsView.Methods.Single(m => m.Id == LoginMethodIds.Wechat).Available,
             settingsView.Methods.Single(m => m.Id == LoginMethodIds.Wechat).Reason));
        Assert.Equal((false, LoginMethodService.PluginNotInstalled),
            (settingsView.Methods.Single(m => m.Id == LoginMethodIds.Sso).Available,
             settingsView.Methods.Single(m => m.Id == LoginMethodIds.Sso).Reason));

        var browser = host.NewBrowser();
        var publicMethods = await browser.Json(HttpMethod.Get, "api/identity/login-methods");
        publicMethods.Raw.Dispose();
        var activeMethods = publicMethods.Body.GetProperty("methods").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal([LoginMethodIds.Password, LoginMethodIds.Email], activeMethods);

        // 未挂载的短信、微信、SSO 连接器端点一律返回 404，已挂载的邮箱发码返回 200。
        var smsAttempt = await browser.Json(HttpMethod.Post, "api/identity/codes",
            new { client_id = "web", purpose = "login", channel = "sms", identifier = "+8613800138000" }, csrf: true);
        smsAttempt.Raw.Dispose();
        Assert.Equal(HttpStatusCode.NotFound, smsAttempt.Status);

        var wechatAttempt = await browser.Json(HttpMethod.Post, "api/identity/wechat/start",
            new { client_id = "web" }, csrf: true);
        wechatAttempt.Raw.Dispose();
        Assert.Equal(HttpStatusCode.NotFound, wechatAttempt.Status);

        var ssoAttempt = await browser.Json(HttpMethod.Get, "api/identity/connectors");
        ssoAttempt.Raw.Dispose();
        Assert.Equal(HttpStatusCode.NotFound, ssoAttempt.Status);

        var emailAttempt = await browser.Json(HttpMethod.Post, "api/identity/codes",
            new { client_id = "web", purpose = "login", channel = "email", identifier = "operator@example.com" }, csrf: true);
        emailAttempt.Raw.Dispose();
        Assert.Equal(HttpStatusCode.OK, emailAttempt.Status);

        // 热卸载 auth.email 后，邮箱发码与注册验证也立即收敛为 404。
        await host.Loader.UnmountAsync("auth.email", ScopeKey.Global, Ct);
        var emailAfterUnmount = await browser.Json(HttpMethod.Post, "api/identity/codes",
            new { client_id = "web", purpose = "login", channel = "email", identifier = "operator@example.com" }, csrf: true);
        emailAfterUnmount.Raw.Dispose();
        Assert.Equal(HttpStatusCode.NotFound, emailAfterUnmount.Status);

        var registerAfterUnmount = await browser.Json(HttpMethod.Post, "api/identity/register/verify",
            new { client_id = "web", email = "operator@example.com", username = "opuser", password = "Strong-Password-1", challenge_id = "c1", code = "123456" }, csrf: true);
        registerAfterUnmount.Raw.Dispose();
        Assert.Equal(HttpStatusCode.NotFound, registerAfterUnmount.Status);
    }

    [Fact]
    public async Task 初始化形态组件与实时连通性探测_支持PostgreSQL与Redis真连并拦截云元数据网段SSRF()
    {
        await using var host = await AccountsHost.Start(
            postgres,
            redis: redis.ConnectionString,
            configure: builder => builder.Services.AddSingleton<IIdentityFirstRun>(new PendingFirstRun()));

        var empty = JsonSerializer.SerializeToElement(new { });
        await host.Loader.MountAsync([
            new(new PluginEntry("identity.setup", "kun.identity.setup", "1.0.0", ScopeKey.Global, 0, empty),
                new IdentitySetupComponent(),
                [IdentityDefinition.SetupKey]),
            new(new PluginEntry("identity.setup.standalone", "kun.identity.setup.standalone", "1.0.0", ScopeKey.Global, 0, empty),
                new StandaloneSetupProfileComponent(),
                [new ServiceKey(IdentityDefinition.SetupProfilesKey.Name + ":standalone")]),
            new(new PluginEntry("identity.setup.cluster", "kun.identity.setup.cluster", "1.0.0", ScopeKey.Global, 0, empty),
                new ClusterSetupProfileComponent(),
                [new ServiceKey(IdentityDefinition.SetupProfilesKey.Name + ":cluster")])
        ], Ct);

        var browser = host.NewBrowser();
        var setupStatus = await browser.Json(HttpMethod.Get, "api/identity/setup");
        setupStatus.Raw.Dispose();
        Assert.Equal(HttpStatusCode.OK, setupStatus.Status);
        var profiles = setupStatus.Body.GetProperty("profiles").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(["cluster", "standalone"], profiles);

        // 1. 真实 PostgreSQL 探测成功
        var pgConn = new NpgsqlConnectionStringBuilder(postgres.ConnectionString);
        var pgProbe = await browser.Json(HttpMethod.Post, "api/identity/setup/probe", new
        {
            target = "postgres",
            postgres = new
            {
                host = pgConn.Host,
                port = pgConn.Port,
                database = pgConn.Database,
                username = pgConn.Username,
                password = pgConn.Password,
                sslMode = "disable"
            }
        }, csrf: true);
        pgProbe.Raw.Dispose();
        Assert.Equal(HttpStatusCode.OK, pgProbe.Status);
        Assert.True(pgProbe.Body.GetProperty("ok").GetBoolean());
        Assert.Contains("PostgreSQL", pgProbe.Body.GetProperty("detail").GetString());

        // 2. 真实 Redis 探测成功
        var redisParts = redis.ConnectionString.Split(':', 2);
        var redisProbe = await browser.Json(HttpMethod.Post, "api/identity/setup/probe", new
        {
            target = "redis",
            redis = new { enabled = true, host = redisParts[0], port = int.Parse(redisParts[1], System.Globalization.CultureInfo.InvariantCulture) }
        }, csrf: true);
        redisProbe.Raw.Dispose();
        Assert.Equal(HttpStatusCode.OK, redisProbe.Status);
        Assert.True(redisProbe.Body.GetProperty("ok").GetBoolean());

        // 3. 169.254.169.254 云元数据地址被 SSRF 保护直接拦截
        var ssrfProbe = await browser.Json(HttpMethod.Post, "api/identity/setup/probe", new
        {
            target = "storage",
            storage = new
            {
                provider = "s3",
                endpointUrl = "http://169.254.169.254",
                region = "us-east-1",
                bucket = "meta",
                accessKeyId = "ak",
                secretAccessKey = "sk",
                forcePathStyle = true
            }
        }, csrf: true);
        ssrfProbe.Raw.Dispose();
        Assert.Equal(HttpStatusCode.OK, ssrfProbe.Status);
        Assert.False(ssrfProbe.Body.GetProperty("ok").GetBoolean());
        Assert.Contains("受限链路本地或云元数据网段", ssrfProbe.Body.GetProperty("detail").GetString());

        // 4. 目录选择器浏览与新建子目录成功，伪文件系统 /proc 被直接拦截
        var tempRoot = Directory.CreateTempSubdirectory("kun-setup-dir-");
        try
        {
            var configuration = host.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
            var address = "api/identity/setup/directories";
            var product = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, ".jiangxin"));
            var data = Directory.CreateDirectory(Path.Combine(product.FullName, "data"));
            Directory.CreateDirectory(Path.Combine(tempRoot.FullName, ".unrelated"));
            configuration["Bootstrap:DefaultDataDirectory"] = data.FullName;
            var defaults = await browser.Json(HttpMethod.Post, address, new { }, csrf: true);
            defaults.Raw.Dispose();
            Assert.Equal(HttpStatusCode.OK, defaults.Status);
            Assert.Equal(data.FullName, defaults.Body.GetProperty("current").GetString());
            Assert.Equal(product.FullName, defaults.Body.GetProperty("parent").GetString());
            Assert.Equal(data.FullName, defaults.Body.GetProperty("presets")[0].GetProperty("path").GetString());
            Assert.Contains(defaults.Body.GetProperty("breadcrumbs").EnumerateArray(), p => p.GetProperty("name").GetString() == ".jiangxin");
            var home = await browser.Json(HttpMethod.Post, address, new { path = tempRoot.FullName }, csrf: true);
            home.Raw.Dispose();
            Assert.Equal([".jiangxin"], home.Body.GetProperty("directories").EnumerateArray().Select(x => x.GetProperty("name").GetString()));
            foreach (var denied in new[] { "/proc", "/sys", "/dev", "/proc/self", Path.Combine(tempRoot.FullName, ".unrelated"), "relative", data.FullName + "\0" })
            {
                var result = await browser.Json(HttpMethod.Post, address, new { path = denied }, csrf: true);
                result.Raw.Dispose();
                Assert.Equal(HttpStatusCode.BadRequest, result.Status);
            }
            configuration["Bootstrap:DataRoots:0:Path"] = "relative";
            var invalid = await browser.Json(HttpMethod.Post, address, new { path = tempRoot.FullName }, csrf: true);
            invalid.Raw.Dispose();
            Assert.Equal(HttpStatusCode.BadRequest, invalid.Status);
            configuration["Bootstrap:DataRoots:0:Path"] = product.FullName;
            configuration["Bootstrap:DataRoots:0:Label"] = "工作数据";
            var named = await browser.Json(HttpMethod.Post, address, new { }, csrf: true);
            named.Raw.Dispose();
            Assert.Equal("工作数据", named.Body.GetProperty("presets")[0].GetProperty("label").GetString());
            Assert.Single(named.Body.GetProperty("breadcrumbs").EnumerateArray());
            Assert.False(named.Body.TryGetProperty("parent", out var parent) && parent.ValueKind != System.Text.Json.JsonValueKind.Null);
            configuration["Bootstrap:DataRoots:0:Path"] = null;
            configuration["Bootstrap:DataRoots:0:Label"] = null;
            configuration["Bootstrap:DataRoots:0"] = tempRoot.FullName;
            Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "existing-data"));
            Directory.CreateSymbolicLink(Path.Combine(tempRoot.FullName, "escape"), tempRoot.Parent!.FullName);
            foreach (var denied in new[] { tempRoot.Parent.FullName, Path.Combine(tempRoot.FullName, "escape"), Path.Combine(tempRoot.FullName, "..") })
            {
                var outside = await browser.Json(HttpMethod.Post, "api/identity/setup/directories", new { path = denied }, csrf: true);
                outside.Raw.Dispose();
                Assert.Equal(HttpStatusCode.BadRequest, outside.Status);
            }
            var browse = await browser.Json(HttpMethod.Post, "api/identity/setup/directories", new
            {
                path = tempRoot.FullName
            }, csrf: true);
            browse.Raw.Dispose();
            Assert.Equal(HttpStatusCode.OK, browse.Status);
            Assert.Equal(tempRoot.FullName, browse.Body.GetProperty("current").GetString());
            Assert.Contains("existing-data", browse.Body.GetProperty("directories").EnumerateArray().Select(d => d.GetProperty("name").GetString()));

            var createDir = await browser.Json(HttpMethod.Post, "api/identity/setup/directories", new
            {
                path = tempRoot.FullName,
                createName = "jiangxin-data"
            }, csrf: true);
            createDir.Raw.Dispose();
            Assert.Equal(HttpStatusCode.OK, createDir.Status);
            Assert.Equal(Path.Combine(tempRoot.FullName, "jiangxin-data"), createDir.Body.GetProperty("current").GetString());
            Assert.True(Directory.Exists(Path.Combine(tempRoot.FullName, "jiangxin-data")));

            var procAttempt = await browser.Json(HttpMethod.Post, "api/identity/setup/directories", new
            {
                path = "/proc"
            }, csrf: true);
            procAttempt.Raw.Dispose();
            Assert.Equal(HttpStatusCode.BadRequest, procAttempt.Status);
        }
        finally
        {
            tempRoot.Delete(true);
        }
    }
}
