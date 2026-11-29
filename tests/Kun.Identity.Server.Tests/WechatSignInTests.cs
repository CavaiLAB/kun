using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kun.Identity.Abstractions;
using Kun.Testing.Containers;
using Microsoft.Extensions.DependencyInjection;
using static Kun.Identity.Server.Tests.AccountSupport;

namespace Kun.Identity.Server.Tests;

public sealed class WechatSignInTests(PostgresFixture postgres, RedisFixture redis) : IClassFixture<PostgresFixture>, IClassFixture<RedisFixture>
{
    private const string Prefix = "api/identity/wechat/";
    private const string AppId = "wx0000000000000000";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(HttpStatusCode Status, JsonElement Json)> Post(AccountsHost.Browser browser, string path, object body, bool csrf = true)
    {
        var (status, data, response) = await browser.Json(HttpMethod.Post, Prefix + path, body, csrf);
        response.Dispose();
        return (status, data);
    }

    private Task<AccountsHost.Running> Start(string secretPath, Upstream calls) =>
        AccountsHost.Start(postgres, redis: redis.ConnectionString, configure: builder =>
        {
            builder.Configuration["Identity:Channels:Wechat:Enabled"] = "true";
            builder.Configuration["Identity:Channels:Wechat:AppId"] = AppId;
            builder.Configuration["Identity:Channels:Wechat:AppSecretFile"] = secretPath;
            builder.Services.AddHttpClient(WechatSignInHosting.Client).ConfigurePrimaryHttpMessageHandler(() => calls);
        });

    [Fact]
    public async Task 未配置扫码和共享缓存时宿主仍能启动且报告渠道未开通()
    {
        await using var host = await AccountsHost.Start(postgres);
        Assert.False(WechatSignInHosting.Available(host.Services));
        var result = await Post(host.NewBrowser(), "start", new { client_id = "web" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.Status);
    }

    [Fact]
    public async Task 扫码与桌面是两个凭据_本人同意后只有发起浏览器的一次轮询能取得会话()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "test-only-secret", Ct);
            var calls = new Upstream { Phone = NextPhone() };
            var relative = Path.GetRelativePath(Environment.CurrentDirectory, path);
            Assert.False(new WechatChannelOptions(true, AppId, relative, "release").IsConfigured);
            await using var host = await Start(path, calls);
            var (user, _) = await CreatePerson(host, phone: calls.Phone);
            var member = await Join(host, host.Tenants.Add("wx"), user.Id);
            var desktop = host.NewBrowser(); var other = host.NewBrowser(); var mobile = host.NewBrowser();

            Assert.Equal(HttpStatusCode.BadRequest, (await Post(desktop, "start", new { client_id = "web" }, false)).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await Post(desktop, "start", new { client_id = "machine" })).Status);
            var (created, code) = await Post(desktop, "start", new { client_id = "web" });
            Assert.Equal(HttpStatusCode.OK, created);
            Assert.StartsWith("data:image/png;base64,", code.GetProperty("qr_image").GetString(), StringComparison.Ordinal);
            var challenge = code.GetProperty("challenge_id").GetString()!;
            var scene = calls.Scene;
            Assert.NotEqual(scene, challenge);
            var status = new { client_id = "web", challenge_id = challenge };
            Assert.Equal("pending", (await Post(desktop, "status", status)).Json.GetProperty("status").GetString());
            Assert.Equal("expired", (await Post(other, "status", status)).Json.GetProperty("status").GetString());
            Assert.Equal("expired", (await Post(desktop, "status", new { client_id = "mobile", challenge_id = challenge })).Json.GetProperty("status").GetString());
            Assert.Equal(HttpStatusCode.BadRequest, (await Post(mobile, "status", new { client_id = "web", challenge_id = scene })).Status);

            Assert.Equal(HttpStatusCode.Unauthorized, (await Post(mobile, "confirm", new { scene, js_code = "wrong", phone_code = "grant" }, false)).Status);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Post(mobile, "confirm", new { scene, js_code = "login", phone_code = "other-app" }, false)).Status);
            Assert.Equal("pending", (await Post(desktop, "status", status)).Json.GetProperty("status").GetString());
            var confirm = new { scene, js_code = "login", phone_code = "grant" };
            var confirms = await Task.WhenAll(Post(mobile, "confirm", confirm, false), Post(mobile, "confirm", confirm, false));
            Assert.Single(confirms, c => c.Status == HttpStatusCode.NoContent);
            Assert.Single(confirms, c => c.Status == HttpStatusCode.Unauthorized);
            Assert.Equal("expired", (await Post(other, "status", status)).Json.GetProperty("status").GetString());
            var polls = await Task.WhenAll(Post(desktop, "status", status), Post(desktop, "status", status));
            var granted = Assert.Single(polls, p => p.Json.GetProperty("status").GetString() == "authenticated");
            Assert.Equal(member.Id, granted.Json.GetProperty("membership_id").GetGuid());
            Assert.Single(polls, p => p.Json.GetProperty("status").GetString() == "expired");
            var (_, me, response) = await desktop.Json(HttpMethod.Get, "api/identity/me"); response.Dispose();
            Assert.Contains("wechat", me.GetProperty("amr").EnumerateArray().Select(x => x.GetString()));
            var (mobileStatus, _, mobileResponse) = await mobile.Json(HttpMethod.Get, "api/identity/me"); mobileResponse.Dispose();
            Assert.Equal(HttpStatusCode.Unauthorized, mobileStatus);

            var (_, replacement) = await Post(desktop, "start", new { client_id = "web" });
            var key = host.Services.GetRequiredService<WechatScanStore>().Key(calls.Scene);
            var db = host.Redis!.GetDatabase();
            Assert.InRange((await db.KeyTimeToLiveAsync(key))!.Value.TotalSeconds, 270, 300);
            await db.KeyExpireAsync(key, TimeSpan.Zero);
            var expired = await Post(desktop, "status", new { client_id = "web", challenge_id = replacement.GetProperty("challenge_id").GetString() });
            Assert.Equal("expired", expired.Json.GetProperty("status").GetString());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task 只能登录已验证手机号且确认后被更改的账号依据不再有效()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "test-only-secret", Ct);
            var calls = new Upstream { Phone = NextPhone() };
            await using var host = await Start(path, calls);
            var user = await host.Accounts.CreatePersonAsync(new CreatePerson("扫码", [new(IdentifierKind.Phone, calls.Phone, false)]), Ct);
            await Join(host, host.Tenants.Add("wxrev"), user.Id);
            var desktop = host.NewBrowser(); var mobile = host.NewBrowser();

            async Task<string> Scan()
            {
                var (status, code) = await Post(desktop, "start", new { client_id = "web" });
                Assert.Equal(HttpStatusCode.OK, status);
                var confirm = await Post(mobile, "confirm", new { scene = calls.Scene, js_code = "login", phone_code = "grant" }, false);
                Assert.Equal(HttpStatusCode.NoContent, confirm.Status);
                return code.GetProperty("challenge_id").GetString()!;
            }
            async Task AssertDenied(string challenge)
            {
                var (status, json) = await Post(desktop, "status", new { client_id = "web", challenge_id = challenge });
                Assert.Equal(HttpStatusCode.Unauthorized, status);
                Assert.Equal("INVALID_CREDENTIALS", json.GetProperty("code").GetString());
            }
            await AssertDenied(await Scan());
            await host.Accounts.BindIdentifierAsync(user.Id, new(IdentifierKind.Phone, calls.Phone, true), Ct);
            var second = await Scan();
            using var changed = Proof("New-verified-pass-12!");
            await host.Accounts.ResetPasswordAsync(user.Id, new PasswordReset(changed, "重置"), Ct);
            await AssertDenied(second);
        }
        finally { File.Delete(path); }
    }

    // 替换命名 HttpClient 的传输层；手机号来自微信响应，扫码端提交体里不含手机号。
    private sealed class Upstream : HttpMessageHandler
    {
        internal string Phone { get; init; } = "";
        internal string Scene { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Assert.Equal("api.weixin.qq.com", request.RequestUri.Host);
            if (path == "/cgi-bin/stable_token") return Json(new { access_token = "server-test-token", expires_in = 7200 });
            if (path == "/sns/jscode2session") return request.RequestUri.Query.Contains("js_code=login", StringComparison.Ordinal)
                ? Json(new { openid = "test-openid" }) : Json(new { errcode = 40029 });
            Assert.Equal("?access_token=server-test-token", request.RequestUri.Query);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            if (path == "/wxa/getwxacodeunlimit")
            {
                Assert.Equal(WechatPlatformClient.PagePath, body.GetProperty("page").GetString());
                Scene = body.GetProperty("scene").GetString()!;
                var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a5x8AAAAASUVORK5CYII=");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            }
            Assert.Equal("/wxa/business/getuserphonenumber", path);
            var app = body.GetProperty("code").GetString() == "grant" ? AppId : "wrong";
            return Json(new { errcode = 0, phone_info = new { purePhoneNumber = Phone, countryCode = "86", watermark = new { appid = app } } });
        }
        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
