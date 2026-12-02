using System.Net;
using Kun.Identity.Abstractions;
using Kun.Testing.Containers;
using Microsoft.Extensions.DependencyInjection;
using static Kun.Identity.Server.Tests.AccountSupport;

namespace Kun.Identity.Server.Tests;

public sealed class SelfRegistrationTests(PostgresFixture postgres, RedisFixture redis) : IClassFixture<PostgresFixture>, IClassFixture<RedisFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // 发件端口把投递给该测试邮箱的最后一个验证码保存在夹具内，HTTP 响应始终只含挑战标识。
    private sealed class Mailbox : IIdentityCodeDelivery
    {
        internal string? LastCode { get; private set; }
        public bool IsAvailable(string channel) => channel == "email";
        public Task SendAsync(string channel, string destination, string code, CancellationToken ct)
        {
            Assert.Equal("email", channel);
            LastCode = code;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task 验证邮箱后建立账号_再次提交不会改写_获得成员授权后才可登录()
    {
        var outbox = new Mailbox();
        await using var host = await AccountsHost.Start(postgres, redis: redis.ConnectionString, configure: builder =>
        {
            builder.Configuration["Identity:Channels:Registration"] = "true";
            builder.Services.AddSingleton<IIdentityCodeDelivery>(outbox);
        });
        var browser = host.NewBrowser();
        var capabilities = await browser.Json(HttpMethod.Get, "api/identity/login-methods");
        Assert.True(capabilities.Body.GetProperty("registration").GetBoolean());
        Assert.False(capabilities.Body.GetProperty("sms").GetBoolean());
        var user = "user" + Guid.NewGuid().ToString("N")[..10];
        var email = user + "@example.test";
        var issued = await browser.Json(HttpMethod.Post, "api/identity/codes", new { client_id = "web", purpose = "register", channel = "email", identifier = email });
        Assert.Equal(HttpStatusCode.OK, issued.Status);
        var challenge = issued.Body.GetProperty("challenge_id").GetString()!;
        Assert.NotNull(outbox.LastCode);
        Assert.Null(await host.Accounts.FindPersonAsync(user, Ct));
        object Verify(string password) => new { client_id = "web", username = user, email, password, challenge_id = challenge, code = outbox.LastCode };

        var csrf = await browser.Json(HttpMethod.Post, "api/identity/register/verify", Verify(Password), csrf: false);
        Assert.False(csrf.Raw.IsSuccessStatusCode);
        var weak = await browser.Json(HttpMethod.Post, "api/identity/register/verify", Verify("x"));
        Assert.Equal("PASSWORD_POLICY_VIOLATION", weak.Body.GetProperty("code").GetString());
        var registered = await browser.Json(HttpMethod.Post, "api/identity/register/verify", Verify(Password));
        Assert.Equal(HttpStatusCode.OK, registered.Status);
        Assert.Equal("registered", registered.Body.GetProperty("status").GetString());
        Assert.False(browser.HasAccountCookie);
        Assert.True(await host.Accounts.IsIdentifierVerifiedAsync(email, Ct));
        var person = await host.Accounts.FindPersonAsync(user, Ct);
        Assert.NotNull(person);
        Assert.Equal(person.Id, (await host.Accounts.FindPersonAsync(email, Ct))!.Id);
        var repeated = await browser.Json(HttpMethod.Post, "api/identity/register/verify", Verify("Changed-By-Retry-1"));
        Assert.Equal(HttpStatusCode.Unauthorized, repeated.Status);
        var unassigned = await browser.Login(user, Password);
        Assert.Equal("NO_AVAILABLE_TENANT", unassigned.Body.GetProperty("code").GetString());
        Assert.False(browser.HasAccountCookie);
        var tenant = host.Tenants.Add("studio");
        var membership = await Join(host, tenant, person.Id);
        var login = await browser.Login(email, Password);
        Assert.Equal("authenticated", login.Body.GetProperty("status").GetString());
        Assert.Equal(membership.Id, login.Body.GetProperty("membership_id").GetGuid());
        Assert.False(login.Body.GetProperty("platform").GetBoolean());
    }

    [Fact]
    public async Task 缺少渠道与注册开关时能力和写接口均关闭()
    {
        await using var host = await AccountsHost.Start(postgres);
        var browser = host.NewBrowser();
        var methods = await browser.Json(HttpMethod.Get, "api/identity/login-methods");
        foreach (var channel in new[] { "registration", "email", "sms", "wechat" }) Assert.False(methods.Body.GetProperty(channel).GetBoolean(), channel);
        Assert.Equal(["password"], methods.Body.GetProperty("methods").EnumerateArray().Select(item => item.GetString()));
        var result = await browser.Json(HttpMethod.Post, "api/identity/register/verify",
            new { client_id = "web", username = "sample", email = "sample@example.test", password = Password, challenge_id = "", code = "" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.Status);
        Assert.Null(await host.Accounts.FindPersonAsync("sample", Ct));
    }
}
