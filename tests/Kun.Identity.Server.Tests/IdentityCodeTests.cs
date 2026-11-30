using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Kun.Identity.Abstractions;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using static Kun.Identity.Server.Tests.AccountSupport;

namespace Kun.Identity.Server.Tests;

public sealed class IdentityCodeTests(PostgresFixture postgres, RedisFixture redis) : IClassFixture<PostgresFixture>, IClassFixture<RedisFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Delivery : IIdentityCodeDelivery
    {
        private readonly ConcurrentDictionary<(string, string), string> _messages = [];
        public bool IsAvailable(string channel) => channel is "email" or "sms";
        public Task SendAsync(string channel, string destination, string code, CancellationToken ct)
        {
            _messages[(channel, destination)] = code;
            return Task.CompletedTask;
        }
        internal string Code(string channel, string destination) => _messages[(channel, destination)];
    }

    private Task<AccountsHost.Running> Start(Delivery delivery) => AccountsHost.Start(postgres, redis: redis.ConnectionString, configure: builder =>
    {
        builder.Services.AddSingleton<IIdentityCodeDelivery>(delivery);
        builder.Configuration["Identity:Channels:Registration"] = "true";
    });

    [Theory]
    [InlineData("email")]
    [InlineData("sms")]
    public async Task 验证后进入统一的选择与签发流水线_验证码只接受一次(string channel)
    {
        var delivery = new Delivery();
        await using var host = await Start(delivery);
        var email = $"{Guid.NewGuid():N}@example.org";
        var (person, phone) = await CreatePerson(host, extra: [new(IdentifierKind.Email, email, true)]);
        var selectedMembership = await Join(host, host.Tenants.Add("one"), person.Id);
        await Join(host, host.Tenants.Add("two"), person.Id);
        var destination = channel == "email" ? email : IdentifierRules.Normalize(IdentifierKind.Phone, phone, "86")!;
        var input = channel == "email" ? email.ToUpperInvariant() : phone;
        var browser = host.NewBrowser();
        var issueBody = new { client_id = "web", purpose = "login", channel, identifier = input };
        using var csrfFailure = await browser.Post("api/identity/codes", issueBody, csrf: false);
        Assert.Equal(HttpStatusCode.BadRequest, csrfFailure.StatusCode);
        var issue = await browser.Json(HttpMethod.Post, "api/identity/codes", issueBody);
        Assert.Equal(HttpStatusCode.OK, issue.Status);
        Assert.Contains("no-store", issue.Raw.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        Assert.False(issue.Body.TryGetProperty("code", out _));
        var challenge = issue.Body.GetProperty("challenge_id").GetString()!;
        Assert.Equal(300, issue.Body.GetProperty("expires_in").GetInt32());
        Assert.Equal(60, issue.Body.GetProperty("retry_after").GetInt32());

        var limited = await browser.Json(HttpMethod.Post, "api/identity/codes", issueBody);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.Status);
        Assert.InRange(limited.Raw.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1, 60);
        var answer = new { client_id = "web", channel, identifier = input, challenge_id = challenge, code = delivery.Code(channel, destination) };
        using var verifyCsrf = await browser.Post("api/identity/codes/login", answer, csrf: false);
        Assert.Equal(HttpStatusCode.BadRequest, verifyCsrf.StatusCode);
        var login = await browser.Json(HttpMethod.Post, "api/identity/codes/login", answer);
        Assert.Equal(HttpStatusCode.OK, login.Status);
        Assert.Equal("selection_required", login.Body.GetProperty("status").GetString());
        Assert.Equal(2, login.Body.GetProperty("choices").GetArrayLength());
        Assert.False(browser.HasAccountCookie);
        var choice = await browser.Select(login.Body.GetProperty("ticket").GetString()!, selectedMembership.Id);
        Assert.Equal(HttpStatusCode.OK, choice.Status);
        Assert.True(browser.HasAccountCookie);
        var me = await browser.Json(HttpMethod.Get, "api/identity/me");
        Assert.Equal(person.Id, me.Body.GetProperty("person_id").GetGuid());
        var methods = me.Body.GetProperty("amr").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Contains("otp", methods);
        Assert.Contains(channel, methods);
        var replayBrowser = host.NewBrowser();
        var replay = await replayBrowser.Json(HttpMethod.Post, "api/identity/codes/login", answer);
        Assert.Equal("INVALID_CREDENTIALS", replay.Body.GetProperty("code").GetString());
        Assert.False(replayBrowser.HasAccountCookie);
    }

    [Fact]
    public async Task 未绑定目的地的发码回包一致_之后认领邮箱不能用之前的码登录()
    {
        var delivery = new Delivery();
        await using var host = await Start(delivery);
        var browser = host.NewBrowser();
        var email = $"{Guid.NewGuid():N}@example.org";
        var issue = await browser.Json(HttpMethod.Post, "api/identity/codes", new { client_id = "web", purpose = "login", channel = "email", identifier = email });
        Assert.Equal(HttpStatusCode.OK, issue.Status);
        var challenge = issue.Body.GetProperty("challenge_id").GetString();
        var code = delivery.Code("email", email);
        var (person, _) = await CreatePerson(host, platform: true);
        await host.Accounts.BindIdentifierAsync(person.Id, new IdentifierInput(IdentifierKind.Email, email, true), Ct);
        var login = await browser.Json(HttpMethod.Post, "api/identity/codes/login", new { client_id = "web", channel = "email", identifier = email, challenge_id = challenge, code });
        Assert.Equal("INVALID_CREDENTIALS", login.Body.GetProperty("code").GetString());
        Assert.False(browser.HasAccountCookie);
    }

    [Fact]
    public async Task 注册验证码绑定客户端用途与邮箱_并发兑现恰好一次()
    {
        var delivery = new Delivery();
        await using var host = await Start(delivery);
        var email = $"{Guid.NewGuid():N}@example.org";
        var issued = await host.Service.SignIn.IssueCodeAsync("web", "register", "email", email, "127.0.0.1", Ct);
        var code = delivery.Code("email", email);
        Assert.False(await host.Service.SignIn.ConsumeRegistrationCodeAsync("mobile", email, issued.ChallengeId, code, Ct));
        Assert.False(await host.Service.SignIn.ConsumeRegistrationCodeAsync("web", "other@example.org", issued.ChallengeId, code, Ct));
        Assert.False(await host.Service.SignIn.ConsumeRegistrationCodeAsync("machine", email, issued.ChallengeId, code, Ct));
        await CreatePerson(host, platform: true, extra: [new(IdentifierKind.Email, email, true)]);
        var login = await host.Service.SignIn.SignInCodeAsync("web", "email", email, issued.ChallengeId, code, null, new LoginContext(), Ct);
        Assert.Equal("INVALID_CREDENTIALS", login.Error!.Code.Code);
        var verified = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
            host.Service.SignIn.ConsumeRegistrationCodeAsync("web", email, issued.ChallengeId, code, Ct)));
        Assert.Single(verified, result => result);
    }

    [Fact]
    public async Task 同目的地并发投递仅一次_五次错误销毁_投递失败能立刻再发()
    {
        using var connection = await ConnectionMultiplexer.ConnectAsync(redis.ConnectionString);
        var store = new IdentityCodeStore(connection.GetDatabase(), Guid.NewGuid().ToString("N"), new EphemeralDataProtectionProvider());
        var scope = new IdentityCodeScope("web", "register", "email", "example@example.org");
        static Task<string> Owner(CancellationToken ct) => Task.FromResult("registration");
        await Assert.ThrowsAsync<HttpRequestException>(() => store.IssueAsync(scope, "127.0.0.1", Owner,
            (_, _) => throw new HttpRequestException(), Ct));
        string? code = null;
        var sends = 0;
        async Task<IssuedIdentityCode?> Issue()
        {
            try
            {
                return await store.IssueAsync(scope, "127.0.0.1", Owner, (value, _) =>
                {
                    Interlocked.Increment(ref sends);
                    code = value;
                    return Task.CompletedTask;
                }, Ct);
            }
            catch (IdentityCodeRateLimitException) { return null; }
        }
        var attempts = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Issue()));
        var accepted = Assert.Single(attempts, result => result is not null)!;
        Assert.Equal(1, sends);
        Assert.NotNull(code);
        var wrong = code == "000000" ? "000001" : "000000";
        for (var i = 0; i < 5; i++) Assert.False(await store.ConsumeAsync(scope, "registration", accepted.ChallengeId, wrong, Ct));
        Assert.False(await store.ConsumeAsync(scope, "registration", accepted.ChallengeId, code, Ct));
    }

    [Fact]
    public async Task 同一发行方的副本可兑现_读取挑战和存储不足以从其他密钥环兑现_过期即失效()
    {
        using var connection = await ConnectionMultiplexer.ConnectAsync(redis.ConnectionString);
        var db = connection.GetDatabase();
        var protection = new EphemeralDataProtectionProvider();
        var issuer = Guid.NewGuid().ToString("N");
        var first = new IdentityCodeStore(db, issuer, protection);
        var second = new IdentityCodeStore(db, issuer, protection);
        var separateKeys = new IdentityCodeStore(db, issuer, new EphemeralDataProtectionProvider());
        var scope = new IdentityCodeScope("web", "register", "email", "first@example.org");
        string? code = null;
        Task<IssuedIdentityCode> Issue(IdentityCodeScope target) => first.IssueAsync(target, "127.0.0.1", _ => Task.FromResult("registration"),
            (answer, _) => { code = answer; return Task.CompletedTask; }, Ct);
        var issued = await Issue(scope);
        Assert.False(await separateKeys.ConsumeAsync(scope, "registration", issued.ChallengeId, code!, Ct));
        Assert.True(await second.ConsumeAsync(scope, "registration", issued.ChallengeId, code!, Ct));

        scope = scope with { Destination = "second@example.org" };
        issued = await Issue(scope);
        var partition = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(issuer)));
        var server = connection.GetServer(connection.GetEndPoints()[0]);
        var active = Assert.Single(server.Keys(pattern: "kun:otp:{" + partition + "}:active:*"));
        var ttl = await db.KeyTimeToLiveAsync(active);
        Assert.InRange(ttl!.Value.TotalSeconds, 285, 300);
        Assert.True(await db.KeyExpireAsync(active, TimeSpan.FromMilliseconds(50)));
        await Task.Delay(150, Ct);
        Assert.False(await second.ConsumeAsync(scope, "registration", issued.ChallengeId, code!, Ct));
    }
}
