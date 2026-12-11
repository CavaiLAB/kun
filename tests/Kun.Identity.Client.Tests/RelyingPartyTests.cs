using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kun.Runtime;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Kun.Identity.Client.Tests;

// 验收 1：对强制 PKCE 的真实 kun-identity 完成服务端换码并建立 kun.sid 会话；篡改 nonce、iss 或重放 state 的回调一律拒绝。
// 另覆盖刷新的单飞（发行方的 refresh 轮换零容忍复用）、登出的防伪校验与组件卸载，以及会话主体经网关签发器铸成 S2S 后下游接受。
public sealed class RelyingPartyTests(PostgresFixture postgres, RedisFixture redis) : IClassFixture<PostgresFixture>, IClassFixture<RedisFixture>, IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly X509Certificate2 _tls = RelyingParty.CreateTlsCertificate();

    public void Dispose() => _tls.Dispose();

    [Fact]
    public async Task 服务端取回的访问凭据与验签主体一致_刷新仍绑定原会话()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"));
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls);
        var (browser, cookies) = RelyingParty.Browser(_tls);
        using var client = browser;
        var store = rp.Services.GetRequiredService<ISessionStore>();
        var tokens = rp.Services.GetRequiredService<IdentitySessionTokens>();
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = rp.Services };
        Assert.Null(await tokens.GetValidatedAccessAsync(context, Ct));
        await SignIn(identity, client, address);
        var id = cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]!.Value;
        context.Request.Headers.Cookie = IdentityClientDefaults.SessionCookieName + "=" + id;
        var active = (await store.GetAsync(id, Ct))!;
        var verified = await tokens.GetValidatedAccessAsync(context, Ct);
        Assert.NotNull(verified);
        Assert.True(verified.AccessToken == active.AccessToken, "返回的凭据与当前会话不同");
        Assert.Equal(active.UserId, verified.Principal.Subject);
        Assert.Equal(active.TenantId, verified.Principal.TenantId);
        Assert.True(verified.Principal.SessionId == active.ProviderSessionId, "发行方会话不符");
        Assert.NotNull(verified.Principal.MembershipId);
        Assert.NotNull(verified.Principal.IdentityRevision);
        Assert.Equal("{}", JsonSerializer.Serialize(verified));
        Assert.Equal(nameof(ValidatedSessionAccess), verified.ToString());

        await store.SetAsync(id, active with { ExpiresAt = DateTimeOffset.UtcNow }, TimeSpan.FromHours(1), Ct);
        var refreshed = await tokens.GetValidatedAccessAsync(context, Ct);
        Assert.NotNull(refreshed);
        var current = (await store.GetAsync(id, Ct))!;
        Assert.True(refreshed.AccessToken == current.AccessToken && refreshed.AccessToken != active.AccessToken, "没有返回本次轮换后验签的凭据");
        Assert.True(verified.Principal.SessionId == refreshed.Principal.SessionId && verified.Principal.MembershipId == refreshed.Principal.MembershipId);
        foreach (var wrong in new[] { current with { UserId = Guid.NewGuid().ToString() }, current with { TenantId = Guid.NewGuid().ToString() },
            current with { ProviderSessionId = Guid.NewGuid().ToString() }, current with { Issuer = null }, current with { AccessToken = "not-a-test-jwt" } })
        {
            await store.SetAsync(id, wrong, TimeSpan.FromHours(1), Ct);
            Assert.Null(await tokens.GetValidatedAccessAsync(context, Ct));
        }
        await store.DeleteAsync(id, Ct);
        Assert.Null(await tokens.GetValidatedAccessAsync(context, Ct));
    }

    [Fact]
    public async Task 发行方已签发刷新结果但会话已撤销_旧请求不能重建Redis记录或用户索引()
    {
        var issued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"));
        var counter = new RefreshCounter { AfterResponse = async ct => { issued.TrySetResult(); await release.Task.WaitAsync(ct); } };
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls,
            configure: services => services.AddHttpClient(IdentityClientDefaults.HttpClientName).AddHttpMessageHandler(() => counter));
        var (browser, cookies) = RelyingParty.Browser(_tls);
        using var client = browser;
        await SignIn(identity, client, address);
        var id = cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]!.Value;
        var store = Assert.IsAssignableFrom<ISessionRefreshRegistry>(rp.Services.GetRequiredService<ISessionStore>());
        var before = (await store.GetAsync(id, Ct))!;
        var expired = before with { ExpiresAt = DateTimeOffset.UtcNow };
        await store.SetAsync(id, expired, TimeSpan.FromHours(1), Ct);
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = rp.Services };
        context.Request.Headers.Cookie = IdentityClientDefaults.SessionCookieName + "=" + id;
        var pending = rp.Services.GetRequiredService<IdentitySessionTokens>().GetValidatedAccessAsync(context, Ct).AsTask();
        try
        {
            await issued.Task.WaitAsync(TimeSpan.FromSeconds(8), Ct);
            Assert.Equal(1, await store.RevokeUserAsync(before.UserId, Ct));
        }
        finally { release.TrySetResult(); }
        Assert.Null(await pending);
        Assert.Null(await store.GetAsync(id, Ct));
        Assert.Equal(0, await store.RevokeUserAsync(before.UserId, Ct));

        // 新登录已绑定另一条发行方会话时，迟到的写回和失败清理也不能影响它。
        var winner = before with { ProviderSessionId = Guid.NewGuid().ToString("D") };
        await store.SetAsync(id, winner, TimeSpan.FromHours(1), Ct);
        Assert.False(await store.TryFinishRefreshAsync(id, expired, before, TimeSpan.FromHours(1), Ct));
        Assert.False(await store.TryFinishRefreshAsync(id, expired, null, TimeSpan.FromHours(1), Ct));
        Assert.True((await store.GetAsync(id, Ct))?.ProviderSessionId == winner.ProviderSessionId);
        Assert.Equal(1, await store.RevokeUserAsync(before.UserId, Ct));
    }

    [Fact]
    public async Task 访问令牌验签后注销_末次读取拒绝交出已撤销的令牌()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"));
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls);
        var (browser, cookies) = RelyingParty.Browser(_tls);
        using var client = browser;
        await SignIn(identity, client, address);
        var id = cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]!.Value;
        var store = rp.Services.GetRequiredService<ISessionStore>();
        var gate = new FinalSessionRead(rp.Services, store);
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = gate };
        context.Request.Headers.Cookie = IdentityClientDefaults.SessionCookieName + "=" + id;
        var pending = rp.Services.GetRequiredService<IdentitySessionTokens>().GetValidatedAccessAsync(context, Ct).AsTask();
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(8), Ct);
            await store.DeleteAsync(id, Ct);
        }
        finally { gate.Release.TrySetResult(); }
        Assert.Null(await pending);
    }

    [Fact]
    public async Task 强制PKCE换码_建立kun_sid会话_主体取自访问令牌的规范身份_重放state被拒()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"));
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls);
        var (browser, cookies) = RelyingParty.Browser(_tls);
        using var _ = browser;
        using (var anonymous = await browser.GetAsync(new Uri(address, "me"), Ct)) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await identity.SignInAsync(browser);
        var (callback, authorize) = await Authorize(browser, address, "/me?tab=1");
        // 授权请求：PKCE 只用 S256，state / nonce 都是随机值；verifier 不出 RP。受众经 resource 指定（见下一个用例），RP 再按 Resource 校验。
        Assert.Equal("S256", authorize["code_challenge_method"]); Assert.Equal(43, authorize["code_challenge"].ToString().Length);
        Assert.False(string.IsNullOrEmpty(authorize["state"])); Assert.False(string.IsNullOrEmpty(authorize["nonce"]));
        Assert.Equal(IdentityServerHost.ClientId, authorize["client_id"]); Assert.False(authorize.ContainsKey("code_verifier"));
        Assert.Equal(identity.Issuer, QueryHelpers.ParseQuery(callback.Query)["iss"]);
        using (var completed = await browser.GetAsync(callback, Ct))
        {
            Assert.True(completed.StatusCode == HttpStatusCode.Redirect, await completed.Content.ReadAsStringAsync(Ct));
            Assert.Equal("/me?tab=1", completed.Headers.Location!.OriginalString);
        }
        var session = cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName];
        Assert.NotNull(session); Assert.True(session.Secure); Assert.True(session.HttpOnly);
        Assert.Null(cookies.GetCookies(address)["kun.challenge"]);
        using (var me = await browser.GetAsync(new Uri(address, "me"), Ct))
        {
            var body = await me.Content.ReadAsStringAsync(Ct);
            Assert.True(me.StatusCode == HttpStatusCode.OK, body);
            var json = JsonDocument.Parse(body).RootElement;
            Assert.Equal(identity.Person.ToString("D"), json.GetProperty("subject").GetString());
            Assert.Equal(json.GetProperty("subject").GetString(), json.GetProperty("userId").GetString());
            Assert.Equal("User", json.GetProperty("kind").GetString());
            Assert.Equal(identity.Tenant.ToString("D"), json.GetProperty("tenant").GetString());
            Assert.Equal(identity.Membership.ToString("D"), json.GetProperty("membership").GetString());
            Assert.True(json.GetProperty("revision").GetInt64() >= 0);
            Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", json.GetProperty("session").GetString());
            Assert.NotEqual(session.Value, json.GetProperty("session").GetString());
        }
        // 同一回调再来一次：事务已消费（Cookie 已删、state 已登记使用），按失效的登录请求拒绝，不建立新会话。
        using (var replay = await browser.GetAsync(callback, Ct)) await AssertError(replay, HttpStatusCode.UnprocessableEntity, "AUTH_CONNECTOR_STATE_INVALID");
        // 日志不含会话标识、授权码或令牌。
        var code = QueryHelpers.ParseQuery(callback.Query)["code"].ToString();
        var leaked = rp.Logs.Messages.Where(message => message.Contains(session.Value, StringComparison.Ordinal) || message.Contains(code, StringComparison.Ordinal)).ToArray();
        Assert.True(leaked.Length == 0, string.Join("\n", leaked));
    }

    [Fact]
    public async Task 浏览器停留超过五分钟_以全新授权恢复原页面_迟到的回调不会清掉新事务()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"));
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls, clock);
        var (browser, cookies) = RelyingParty.Browser(_tls);
        using var _ = browser;
        browser.DefaultRequestHeaders.Accept.ParseAdd("text/html");
        await identity.SignInAsync(browser);
        const string landing = "/app/?section=integrations";
        var (oldCallback, original) = await Authorize(browser, address, landing);
        clock.Set(clock.GetUtcNow().AddMinutes(6));

        using var apiRequest = new HttpRequestMessage(HttpMethod.Get, oldCallback);
        apiRequest.Headers.Accept.ParseAdd("application/json");
        using var apiError = await browser.SendAsync(apiRequest, Ct);
        await AssertError(apiError, HttpStatusCode.UnprocessableEntity, "AUTH_CONNECTOR_STATE_INVALID");
        using var restart = await browser.GetAsync(oldCallback, Ct);
        Assert.Equal(HttpStatusCode.Redirect, restart.StatusCode);
        var authorize = restart.Headers.Location!;
        Assert.Equal("/connect/authorize", authorize.AbsolutePath);
        var fresh = QueryHelpers.ParseQuery(authorize.Query);
        foreach (var key in new[] { "state", "nonce", "code_challenge" }) Assert.NotEqual(original[key].ToString(), fresh[key].ToString());
        Assert.Null(cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]);

        // 即使浏览器再次从历史进入同一条回调，也只能手动重开。正在进行的新授权仍可完成。
        using var late = await browser.GetAsync(oldCallback, Ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, late.StatusCode);
        Assert.Equal("text/html", late.Content.Headers.ContentType!.MediaType);
        var page = await late.Content.ReadAsStringAsync(Ct);
        Assert.Contains("href=\"/auth/login\"", page);
        Assert.DoesNotContain(original["state"].ToString(), page);
        Assert.Equal("no-referrer", late.Headers.GetValues("Referrer-Policy").Single());
        using var callback = await browser.GetAsync(authorize, Ct);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        using var signedIn = await browser.GetAsync(callback.Headers.Location!, Ct);
        Assert.Equal(landing, signedIn.Headers.Location?.OriginalString);
        using var session = await browser.GetAsync(new Uri(address, "auth/session"), Ct);
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
    }

    [Fact]
    public async Task 授权请求带resource_客户端登记两个资源时访问令牌只有Resource一个受众()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"));
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls);
        var (browser, cookies) = RelyingParty.Browser(_tls);
        using var _ = browser;
        await identity.SignInAsync(browser);
        var (callback, authorize) = await Authorize(browser, address, "/me");
        // RFC 8707：规范模式的授权请求恰好带一个 resource，就是配置的 Resource（发行方对多资源客户端不带 resource 的请求一律拒绝）。
        Assert.Equal(IdentityServerHost.Resource, Assert.Single(authorize["resource"]));
        using (var completed = await browser.GetAsync(callback, Ct))
            Assert.True(completed.StatusCode == HttpStatusCode.Redirect, await completed.Content.ReadAsStringAsync(Ct));
        // 发行方为该客户端登记了两个资源，访问令牌只带 RP 要的那一个，拿到另一个资源服务器不会被接受。
        var id = cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]!.Value;
        var stored = (await rp.Services.GetRequiredService<ISessionStore>().GetAsync(id, Ct))!;
        Assert.Equal([IdentityServerHost.Resource], new JsonWebToken(stored.AccessToken).Audiences);
        Assert.DoesNotContain(IdentityServerHost.OtherResource, new JsonWebToken(stored.AccessToken).Audiences);
    }

    [Fact]
    public async Task 篡改nonce的id_token被拒绝_iss不一致与发行方错误也不建立会话()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"));
        var tamper = new NonceTamper(identity.Certificate);
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls,
            configure: services => services.AddHttpClient(IdentityClientDefaults.HttpClientName).AddHttpMessageHandler(() => tamper));
        var (browser, cookies) = RelyingParty.Browser(_tls);
        using var _ = browser;
        await identity.SignInAsync(browser);
        // 发行方用自己的私钥重新签名、只改 nonce：签名有效，nonce 与本次事务不符，仍须拒绝。
        tamper.Enabled = true;
        var (callback, _) = await Authorize(browser, address, "/me");
        using (var rejected = await browser.GetAsync(callback, Ct)) await AssertError(rejected, HttpStatusCode.Unauthorized, "OIDC_TOKEN_INVALID");
        Assert.True(tamper.Modified);
        Assert.Null(cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]);
        tamper.Enabled = false;
        // RFC 9207：回调里的 iss 不是配置的发行方（混淆攻击）。
        var (forged, _) = await Authorize(browser, address, "/me");
        var query = QueryHelpers.ParseQuery(forged.Query).ToDictionary(item => item.Key, item => (string?)item.Value.ToString());
        query["iss"] = "https://attacker.example/";
        using (var mixed = await browser.GetAsync(QueryHelpers.AddQueryString(new Uri(address, "auth/callback").ToString(), query), Ct))
            await AssertError(mixed, HttpStatusCode.BadRequest, "OIDC_ISSUER_MISMATCH");
        // 发行方以 OAuth 错误结束：与连接器回调同一个 AUTH_CONNECTOR_DENIED；上游 error 只进日志（任意文本记为 server_error），不进文案。
        var (denied, _) = await Authorize(browser, address, "/me");
        var state = QueryHelpers.ParseQuery(denied.Query)["state"].ToString();
        using (var cancelled = await browser.GetAsync(QueryHelpers.AddQueryString(new Uri(address, "auth/callback").ToString(),
            new Dictionary<string, string?> { ["error"] = "access_denied", ["state"] = state, ["iss"] = identity.Issuer }), Ct))
        {
            var problem = await AssertError(cancelled, HttpStatusCode.UnprocessableEntity, "AUTH_CONNECTOR_DENIED");
            Assert.DoesNotContain("access_denied", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        }
        Assert.Contains(rp.Logs.Messages, message => message.Contains("error=access_denied", StringComparison.Ordinal));
        Assert.Null(cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]);
        // 正常的回调仍然成功：拒绝不影响后续登录。
        var (good, _) = await Authorize(browser, address, "/me");
        using (var completed = await browser.GetAsync(good, Ct)) Assert.Equal(HttpStatusCode.Redirect, completed.StatusCode);
        Assert.NotNull(cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]);
    }

    [Fact]
    public async Task 访问令牌临近到期_并发请求只用一次refresh_token_轮换后可继续刷新()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"));
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var counter = new RefreshCounter();
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls, clock,
            services => services.AddHttpClient(IdentityClientDefaults.HttpClientName).AddHttpMessageHandler(() => counter));
        var (browser, cookies) = RelyingParty.Browser(_tls);
        using var __ = browser;
        await SignIn(identity, browser, address);
        Assert.Equal(0, counter.Count);
        var store = rp.Services.GetRequiredService<ISessionStore>();
        var id = cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]!.Value;
        var before = (await store.GetAsync(id, Ct))!;
        // 发行方的访问令牌 15 分钟；RP 时钟拨到到期前约 30 秒，落进「到期前 1 分钟刷新」窗口（发行方仍用真实时钟）。
        clock.Set(DateTimeOffset.UtcNow.AddMinutes(14.5));
        await Concurrently(browser, address, rp);
        Assert.Equal(1, counter.Count);
        var after = (await store.GetAsync(id, Ct))!;
        Assert.NotEqual(before.RefreshToken, after.RefreshToken); Assert.NotEqual(before.AccessToken, after.AccessToken);
        // 再次临近到期（改会话记录的到期时间）：第二次刷新必须用轮换后存回的 refresh token——旧的已作废，复用会让发行方吊销整族。
        await store.SetAsync(id, after with { ExpiresAt = clock.GetUtcNow().AddSeconds(30) }, TimeSpan.FromHours(1), Ct);
        await Concurrently(browser, address, rp);
        Assert.Equal(2, counter.Count);
        using var token = await browser.GetAsync(new Uri(address, "token"), Ct);
        Assert.True((await token.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("present").GetBoolean());
    }

    [Fact]
    public async Task 会话快照不含令牌_强制刷新单飞且要求防伪_刷新失败即结束会话_prompt只透传select_account()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"));
        var counter = new RefreshCounter();
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls,
            configure: services => services.AddHttpClient(IdentityClientDefaults.HttpClientName).AddHttpMessageHandler(() => counter));
        var (browser, cookies) = RelyingParty.Browser(_tls);
        using var _ = browser;
        using (var anonymous = await browser.GetAsync(new Uri(address, "auth/session"), Ct)) await AssertError(anonymous, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        using (var anonymousRefresh = await browser.PostAsync(new Uri(address, "auth/session/refresh"), null, Ct)) Assert.Equal(HttpStatusCode.Unauthorized, anonymousRefresh.StatusCode);
        await SignIn(identity, browser, address);
        // 快照：规范身份字段 + id_token 的 name；没有令牌、会话标识或 Cookie 值。
        using (var session = await browser.GetAsync(new Uri(address, "auth/session"), Ct))
        {
            var body = await session.Content.ReadAsStringAsync(Ct);
            Assert.True(session.StatusCode == HttpStatusCode.OK, body);
            Assert.True(session.Headers.CacheControl?.NoStore);
            var json = JsonDocument.Parse(body).RootElement;
            Assert.Equal(identity.Person.ToString("D"), json.GetProperty("subject").GetString());
            Assert.Equal("user", json.GetProperty("kind").GetString());
            Assert.Equal(identity.Tenant.ToString("D"), json.GetProperty("tenantId").GetString());
            Assert.Equal(identity.Membership.ToString("D"), json.GetProperty("membershipId").GetString());
            Assert.True(json.GetProperty("identityRevision").GetInt64() >= 0);
            Assert.Equal("张三", json.GetProperty("displayName").GetString());
            Assert.Equal(["subject", "kind", "tenantId", "membershipId", "identityRevision", "displayName"], json.EnumerateObject().Select(property => property.Name));
            Assert.DoesNotContain("eyJ", body, StringComparison.Ordinal);
            Assert.DoesNotContain(cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]!.Value, body, StringComparison.Ordinal);
        }
        // 强制刷新：非安全方法要防伪令牌；成功后 refresh token 已轮换，且只向发行方发了一次 refresh。
        using (var forged = await browser.PostAsync(new Uri(address, "auth/session/refresh"), null, Ct)) Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Equal(0, counter.Count);
        var store = rp.Services.GetRequiredService<ISessionStore>();
        var id = cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]!.Value;
        var before = (await store.GetAsync(id, Ct))!;
        using (var refreshed = await Post(browser, address, "auth/session/refresh"))
        {
            var body = await refreshed.Content.ReadAsStringAsync(Ct);
            Assert.True(refreshed.StatusCode == HttpStatusCode.OK, body);
            Assert.Equal("张三", JsonDocument.Parse(body).RootElement.GetProperty("displayName").GetString());
        }
        Assert.Equal(1, counter.Count);
        var after = (await store.GetAsync(id, Ct))!;
        Assert.NotEqual(before.RefreshToken, after.RefreshToken); Assert.NotEqual(before.AccessToken, after.AccessToken);
        // prompt 透传：只放行 select_account；发行方对带有效 Cookie 的 select_account 跳同源选择页（return_url 为去掉 prompt 的授权地址）。其余值不转发。
        using (var plain = await browser.GetAsync(new Uri(address, "auth/login?returnTo=%2Fme&prompt=login"), Ct))
        {
            Assert.Equal(HttpStatusCode.Redirect, plain.StatusCode);
            Assert.DoesNotContain("prompt", plain.Headers.Location!.Query, StringComparison.Ordinal);
        }
        using (var select = await browser.GetAsync(new Uri(address, "auth/login?returnTo=%2Fme&prompt=select_account"), Ct))
        {
            Assert.Equal(HttpStatusCode.Redirect, select.StatusCode);
            var authorize = select.Headers.Location!;
            Assert.Contains("prompt=select_account", authorize.Query, StringComparison.Ordinal);
            using var selection = await browser.GetAsync(authorize, Ct);
            Assert.Equal(HttpStatusCode.Redirect, selection.StatusCode);
            var location = selection.Headers.Location!.OriginalString;
            Assert.StartsWith("/login/select-tenant?return_url=", location, StringComparison.Ordinal);
            var resume = QueryHelpers.ParseQuery(location["/login/select-tenant".Length..])["return_url"].ToString();
            Assert.StartsWith("/connect/authorize?", resume, StringComparison.Ordinal); Assert.DoesNotContain("prompt", resume, StringComparison.Ordinal);
            // 选择页不换会话、直接回到授权地址：以当前身份签新码，RP 回调重建会话（旧会话删除）。
            using var issued = await browser.GetAsync(new Uri(new Uri(identity.Issuer), resume), Ct);
            Assert.Equal(HttpStatusCode.Redirect, issued.StatusCode);
            using var completed = await browser.GetAsync(issued.Headers.Location!, Ct);
            Assert.True(completed.StatusCode == HttpStatusCode.Redirect, await completed.Content.ReadAsStringAsync(Ct));
            Assert.Equal("/me", completed.Headers.Location!.OriginalString);
            Assert.NotEqual(id, cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]!.Value);
            Assert.Null(await store.GetAsync(id, Ct));
        }
        // 刷新失败（会话里的 refresh token 已不被发行方接受）：会话结束，401 且 Cookie 删除，后续请求匿名。
        id = cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]!.Value;
        var current = (await store.GetAsync(id, Ct))!;
        await store.SetAsync(id, current with { RefreshToken = "no-longer-valid" }, TimeSpan.FromHours(1), Ct);
        using (var failed = await Post(browser, address, "auth/session/refresh")) await AssertError(failed, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        Assert.Null(cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]);
        Assert.Null(await store.GetAsync(id, Ct));
        using (var gone = await browser.GetAsync(new Uri(address, "auth/session"), Ct)) Assert.Equal(HttpStatusCode.Unauthorized, gone.StatusCode);
    }

    // 带防伪请求头的 POST（先取 /auth/csrf）。
    private static async Task<HttpResponseMessage> Post(HttpClient browser, Uri address, string path)
    {
        using var csrf = await browser.GetAsync(new Uri(address, "auth/csrf"), Ct);
        var token = await csrf.Content.ReadFromJsonAsync<JsonElement>(Ct);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, path));
        request.Headers.Add(token.GetProperty("headerName").GetString()!, token.GetProperty("token").GetString());
        return await browser.SendAsync(request, Ct);
    }

    [Fact]
    public async Task 登出必须带防伪令牌_卸载组件后登录端点404且会话不再生效()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"));
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls);
        var (browser, cookies) = RelyingParty.Browser(_tls);
        using var _ = browser;
        await SignIn(identity, browser, address);
        using (var forged = await browser.PostAsync(new Uri(address, "auth/logout"), null, Ct)) Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        using (var still = await browser.GetAsync(new Uri(address, "me"), Ct)) Assert.Equal(HttpStatusCode.OK, still.StatusCode);
        using (var csrf = await browser.GetAsync(new Uri(address, "auth/csrf"), Ct))
        {
            Assert.True(csrf.Headers.CacheControl?.NoStore);
            var token = await csrf.Content.ReadFromJsonAsync<JsonElement>(Ct);
            using var logout = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "auth/logout"));
            logout.Headers.Add(token.GetProperty("headerName").GetString()!, token.GetProperty("token").GetString());
            using var done = await browser.SendAsync(logout, Ct);
            Assert.Equal(HttpStatusCode.NoContent, done.StatusCode);
        }
        Assert.Null(cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]);
        using (var after = await browser.GetAsync(new Uri(address, "me"), Ct)) Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        // 再登录一次，然后卸载组件：浏览器端点消失，旧会话 Cookie 不再被认可。
        await SignIn(identity, browser, address);
        await rp.Loader.UnmountAsync("identity", ScopeKey.Global, Ct);
        using (var login = await browser.GetAsync(new Uri(address, "auth/login"), Ct)) Assert.Equal(HttpStatusCode.NotFound, login.StatusCode);
        using (var me = await browser.GetAsync(new Uri(address, "me"), Ct)) Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
    }

    // 以下五条：经网关退出登录时缺省连身份服务里的账号会话一起结束（S1-IDP-046）。

    [Fact]
    public async Task 退出登录连身份服务里的账号会话一起结束_再点登录要重新认证_访问令牌过期也不先刷新_并发与重复退出都成功()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"));
        var traffic = new IssuerTraffic();
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls,
            configure: services => services.AddHttpClient(IdentityClientDefaults.HttpClientName).AddHttpMessageHandler(() => traffic));
        var (browser, cookies) = RelyingParty.Browser(_tls);
        using var _ = browser;
        await SignIn(identity, browser, address);
        var store = rp.Services.GetRequiredService<ISessionStore>();
        var id = cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]!.Value;
        var session = (await store.GetAsync(id, Ct))!;
        using (var signedIn = await browser.GetAsync(new Uri(new Uri(identity.Issuer), "api/identity/me"), Ct)) Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);

        // 人很久没动以后点退出：会话里的访问令牌早已过期（身份令牌网关本来就不留）。先取好防伪令牌，再把访问令牌改成过期。
        var csrf = await Csrf(browser, address);
        await store.SetAsync(id, session with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-30) }, TimeSpan.FromHours(1), Ct);
        // 连点两下：两个请求并发，都成功。
        var clicks = await Task.WhenAll(Logout(browser, address, csrf), Logout(browser, address, csrf));
        foreach (var click in clicks) using (click) Assert.True(click.StatusCode == HttpStatusCode.NoContent, await click.Content.ReadAsStringAsync(Ct));
        Assert.Null(cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]);
        Assert.Null(await store.GetAsync(id, Ct));

        // 网关服务端对服务端地请身份服务结束这次登录：表单只有 sub 与 sid，客户端凭据在请求头里，没有任何令牌；也没有为这个马上要结束的会话去刷新。
        Assert.InRange(traffic.SessionEnds.Count, 1, 2);
        Assert.All(traffic.SessionEnds, call => Assert.Equal(("sub=" + identity.Person.ToString("D") + "&sid=" + session.ProviderSessionId, "Basic", HttpStatusCode.NoContent), call));
        Assert.Equal(0, traffic.Refreshes);

        // 身份服务里的那次登录也结束了：账号 Cookie 不再被认可；再点「登录」，授权端点不直接签码，而是带人去重新登录。
        using (var signedOut = await browser.GetAsync(new Uri(new Uri(identity.Issuer), "api/identity/me"), Ct)) Assert.Equal(HttpStatusCode.Unauthorized, signedOut.StatusCode);
        using (var login = await browser.GetAsync(new Uri(address, "auth/login?returnTo=%2Fme"), Ct))
        {
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            using var authorize = await browser.GetAsync(login.Headers.Location!, Ct);
            Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
            Assert.Equal("/Account/Login", authorize.Headers.Location!.AbsolutePath);
            Assert.DoesNotContain("code=", authorize.Headers.Location.Query, StringComparison.Ordinal);
        }
        // 没有会话时再退出：幂等的空操作，也不再去找身份服务。
        var calls = traffic.SessionEnds.Count;
        using (var again = await browser.PostAsync(new Uri(address, "auth/logout"), null, Ct)) Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
        Assert.Equal(calls, traffic.SessionEnds.Count);
        // 日志不含本地会话标识、发行方的会话标识与令牌。
        var leaked = rp.Logs.Messages.Where(message => message.Contains(id, StringComparison.Ordinal) || message.Contains(session.ProviderSessionId!, StringComparison.Ordinal) ||
            message.Contains(session.AccessToken, StringComparison.Ordinal)).ToArray();
        Assert.True(leaked.Length == 0, string.Join("\n", leaked));
    }

    [Fact]
    public async Task 身份服务不可达或答复异常时退出报错_本地会话保留_恢复后重试成功()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"));
        var traffic = new IssuerTraffic();
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls,
            configure: services => services.AddHttpClient(IdentityClientDefaults.HttpClientName).AddHttpMessageHandler(() => traffic));
        var (browser, cookies) = RelyingParty.Browser(_tls);
        using var _ = browser;
        await SignIn(identity, browser, address);
        var store = rp.Services.GetRequiredService<ISessionStore>();
        var id = cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]!.Value;
        var csrf = await Csrf(browser, address);

        // 连不上、身份服务出错、凭据被拒、不带错误码的 404（代理、组件没挂载）：都不知道那次登录结束了没有，
        // 所以报错、本地会话原样留着，页面提示重试——不让人以为退干净了。
        foreach (var failure in new[] { IssuerFailure.Unreachable, IssuerFailure.ServerError, IssuerFailure.Unauthorized, IssuerFailure.BareNotFound })
        {
            traffic.SessionEndFailure = failure;
            using (var failed = await Logout(browser, address, csrf)) await AssertError(failed, HttpStatusCode.BadGateway, "BAD_GATEWAY");
            Assert.Equal(id, cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]?.Value);
            using var me = await browser.GetAsync(new Uri(address, "me"), Ct);
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        }
        // 访问令牌已过期、身份服务整个连不上：退出照样只是报错。退出不取访问令牌，所以不会先去刷新、刷新失败又把本地会话悄悄删掉。
        var session = (await store.GetAsync(id, Ct))!;
        await store.SetAsync(id, session with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-30) }, TimeSpan.FromHours(1), Ct);
        traffic.SessionEndFailure = IssuerFailure.None; traffic.Down = true;
        using (var failed = await Logout(browser, address, csrf)) await AssertError(failed, HttpStatusCode.BadGateway, "BAD_GATEWAY");
        Assert.NotNull(await store.GetAsync(id, Ct));
        Assert.Equal(id, cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]?.Value);
        Assert.Equal(0, traffic.Refreshes);
        Assert.Contains(rp.Logs.Messages, message => message.Contains("无法访问发行方", StringComparison.Ordinal));

        // 身份服务恢复以后重试：两边都结束。
        traffic.Down = false;
        using (var done = await Logout(browser, address, csrf)) Assert.Equal(HttpStatusCode.NoContent, done.StatusCode);
        Assert.Null(await store.GetAsync(id, Ct));
        Assert.Null(cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]);
        using (var signedOut = await browser.GetAsync(new Uri(new Uri(identity.Issuer), "api/identity/me"), Ct)) Assert.Equal(HttpStatusCode.Unauthorized, signedOut.StatusCode);
    }

    [Fact]
    public async Task 身份服务答复查无此会话或会话早已结束_退出照常清掉本地会话()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"));
        var traffic = new IssuerTraffic();
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls,
            configure: services => services.AddHttpClient(IdentityClientDefaults.HttpClientName).AddHttpMessageHandler(() => traffic));
        var (browser, cookies) = RelyingParty.Browser(_tls);
        using var _ = browser;
        var store = rp.Services.GetRequiredService<ISessionStore>();

        // 身份服务答复「这个客户端名下没有这个会话」（这里把本地记的发行方会话标识换成一个不存在的）：那边没有可结束的东西，本地照常清掉，不能变成退不出去。
        await SignIn(identity, browser, address);
        var id = cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]!.Value;
        var session = (await store.GetAsync(id, Ct))!;
        await store.SetAsync(id, session with { ProviderSessionId = Guid.CreateVersion7().ToString("D") }, TimeSpan.FromHours(1), Ct);
        using (var done = await Logout(browser, address, await Csrf(browser, address))) Assert.Equal(HttpStatusCode.NoContent, done.StatusCode);
        Assert.Null(await store.GetAsync(id, Ct));
        Assert.Equal(HttpStatusCode.NotFound, Assert.Single(traffic.SessionEnds).Status);

        // 身份服务那边的会话早已结束（这里是运营停用账号；这个发行方没有登记后通道，本地会话还在）：身份服务照样答复成功，本地清掉。
        await SignIn(identity, browser, address);
        id = cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]!.Value;
        var csrf = await Csrf(browser, address);
        await identity.DisablePersonAsync();
        using (var done = await Logout(browser, address, csrf)) Assert.Equal(HttpStatusCode.NoContent, done.StatusCode);
        Assert.Null(await store.GetAsync(id, Ct));
        Assert.Null(cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]);
        Assert.Equal([HttpStatusCode.NotFound, HttpStatusCode.NoContent], traffic.SessionEnds.Select(call => call.Status));
    }

    [Fact]
    public async Task 身份服务没有公布结束会话的端点时_退出只结束本地会话并记一条警告()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"));
        // 旧版本的身份服务：发现文档里没有这一项。
        var traffic = new IssuerTraffic { HideSessionEndEndpoint = true };
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls,
            configure: services => services.AddHttpClient(IdentityClientDefaults.HttpClientName).AddHttpMessageHandler(() => traffic));
        var (browser, cookies) = RelyingParty.Browser(_tls);
        using var _ = browser;
        await SignIn(identity, browser, address);
        using (var done = await Logout(browser, address, await Csrf(browser, address))) Assert.Equal(HttpStatusCode.NoContent, done.StatusCode);
        Assert.Null(cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]);
        Assert.Empty(traffic.SessionEnds);
        Assert.Contains(rp.Logs.Messages, message => message.Contains("只结束了本地会话", StringComparison.Ordinal));
        // 身份服务里的登录还在：再点登录直接签码回来（升级身份服务以后才连着退）。
        await SignIn(identity, browser, address);
        Assert.NotNull(cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]);
    }

    [Fact]
    public async Task 任意发行方模式的退出保持只结束本地会话_即使发行方公布了结束会话的端点()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"), singleResource: true);
        var traffic = new IssuerTraffic();
        // 没配 Resource：会话主体只取自 id_token，不假定对面是 Kun 的身份服务。
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls, canonical: false,
            configure: services => services.AddHttpClient(IdentityClientDefaults.HttpClientName).AddHttpMessageHandler(() => traffic));
        var (browser, cookies) = RelyingParty.Browser(_tls);
        using var _ = browser;
        await SignIn(identity, browser, address);
        var id = cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]!.Value;
        using (var forged = await browser.PostAsync(new Uri(address, "auth/logout"), null, Ct)) Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        using (var done = await Logout(browser, address, await Csrf(browser, address))) Assert.Equal(HttpStatusCode.NoContent, done.StatusCode);
        Assert.Null(cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]);
        Assert.Null(await rp.Services.GetRequiredService<ISessionStore>().GetAsync(id, Ct));
        Assert.Empty(traffic.SessionEnds);
        // 发行方的登录还在：再点登录直接签码回来。
        using (var still = await browser.GetAsync(new Uri(new Uri(identity.Issuer), "api/identity/me"), Ct)) Assert.Equal(HttpStatusCode.OK, still.StatusCode);
        await SignIn(identity, browser, address);
    }

    [Fact]
    public async Task 管理写操作只接受与当前网关会话同时签发的连接上下文()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"), _tls);
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls);
        var (browser, _) = RelyingParty.Browser(_tls);
        using var owned = browser;
        await SignIn(identity, browser, address);
        var first = await Context();
        Assert.Equal(HttpStatusCode.NoContent, await Submit(first.Header, first.Token, first.Proof));
        Assert.Equal(HttpStatusCode.BadRequest, await Submit(first.Header, first.Token, null));
        var second = await Context();
        Assert.Equal(HttpStatusCode.BadRequest, await Submit(second.Header, second.Token, first.Proof));
        using (var ended = await Logout(browser, address, await Csrf(browser, address))) Assert.Equal(HttpStatusCode.NoContent, ended.StatusCode);
        await SignIn(identity, browser, address);
        Assert.Equal(HttpStatusCode.BadRequest, await Submit(second.Header, second.Token, second.Proof));
        var current = await Context();
        Assert.Equal(HttpStatusCode.NoContent, await Submit(current.Header, current.Token, current.Proof));

        async Task<(string Header, string Token, string Proof)> Context()
        {
            using var response = await browser.GetAsync(new Uri(address, "auth/csrf"), Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.True(json.TryGetProperty("connection_context", out var proof) && proof.ValueKind == JsonValueKind.String);
            return (json.GetProperty("headerName").GetString()!, json.GetProperty("token").GetString()!, proof.GetString()!);
        }

        async Task<HttpStatusCode> Submit(string header, string token, string? proof)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, new Uri(address, "api/connections/admin/connectors/example"));
            request.Headers.Add(header, token);
            if (proof is not null) request.Headers.Add("X-Connection-Context", proof);
            using var response = await browser.SendAsync(request, Ct);
            return response.StatusCode;
        }
    }

    // 取一枚防伪令牌（要有会话）。
    private static async Task<(string Header, string Token)> Csrf(HttpClient browser, Uri address)
    {
        using var csrf = await browser.GetAsync(new Uri(address, "auth/csrf"), Ct);
        Assert.Equal(HttpStatusCode.OK, csrf.StatusCode);
        var token = await csrf.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return (token.GetProperty("headerName").GetString()!, token.GetProperty("token").GetString()!);
    }

    private static async Task<HttpResponseMessage> Logout(HttpClient browser, Uri address, (string Header, string Token) csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "auth/logout"));
        request.Headers.Add(csrf.Header, csrf.Token);
        return await browser.SendAsync(request, Ct);
    }

    [Fact]
    public async Task 身份服务吊销会话后经后通道登出_RP的本地会话随之失效()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"), _tls);
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls);
        var (browser, _) = RelyingParty.Browser(_tls);
        using var __ = browser;
        await SignIn(identity, browser, address);
        using (var before = await browser.GetAsync(new Uri(address, "me"), Ct)) Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        await identity.DisablePersonAsync();
        // 投递是身份服务的后台工作（吊销即时写库，旁路随后投递 logout_token）；RP 按 issuer + sid 吊销本地会话。
        var revoked = false;
        for (var attempt = 0; attempt < 100 && !revoked; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
            using var me = await browser.GetAsync(new Uri(address, "me"), Ct);
            revoked = me.StatusCode == HttpStatusCode.Unauthorized;
        }
        Assert.True(revoked, string.Join("\n", rp.Logs.Messages));
    }

    [Fact]
    public async Task 会话的规范主体经网关签发器铸成S2S_下游按aud接受_上一跳透传给另一受众被拒()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"));
        using var gateway = new GatewayKeys();
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls,
            configure: services => services.AddSingleton(provider => gateway.Issuer(provider.GetRequiredService<IHostEnvironment>())));
        await using var platform = await Downstream.Start(gateway, "jiangxin-platform");
        await using var other = await Downstream.Start(gateway, "kun-identity");
        var (browser, _) = RelyingParty.Browser(_tls);
        using var __ = browser;
        await SignIn(identity, browser, address);
        using var me = await browser.GetAsync(new Uri(address, "me"), Ct);
        var session = (await me.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("session").GetString();
        // 网关形态：RP 宿主把 kun.session 认证出的主体交给 Kun 网关签发器，为 jiangxin-platform 签发。
        var token = await browser.GetStringAsync(new Uri(address, "gateway/jiangxin-platform"), Ct);
        var accepted = await platform.WhoAmI(token);
        Assert.Equal(identity.Person.ToString("D"), accepted.GetProperty("subject").GetString());
        Assert.Equal("User", accepted.GetProperty("kind").GetString());
        Assert.Equal(identity.Tenant.ToString("D"), accepted.GetProperty("tenant").GetString());
        Assert.Equal(identity.Membership.ToString("D"), accepted.GetProperty("membership").GetString());
        Assert.Equal(session, accepted.GetProperty("session").GetString());
        Assert.True(accepted.GetProperty("revision").GetInt64() >= 0);
        // jiangxin-platform 把收到的令牌原样转给 kun-identity（透传上一跳令牌）：受众不是后者，拒绝。
        Assert.Equal(HttpStatusCode.Unauthorized, await platform.Forward(token, other));
        await other.AssertRejected(token);
    }

    // 浏览器从 RP 发起登录，跟到发行方授权端点；返回发行方给 RP 回调的地址与 RP 发出的授权请求参数。
    private static async Task<(Uri Callback, Dictionary<string, Microsoft.Extensions.Primitives.StringValues> Authorize)> Authorize(HttpClient browser, Uri address, string returnTo)
    {
        using var login = await browser.GetAsync(new Uri(address, "auth/login?returnTo=" + Uri.EscapeDataString(returnTo)), Ct);
        Assert.True(login.StatusCode == HttpStatusCode.Redirect, await login.Content.ReadAsStringAsync(Ct));
        var authorize = login.Headers.Location!;
        using var redirect = await browser.GetAsync(authorize, Ct);
        Assert.True(redirect.StatusCode == HttpStatusCode.Redirect, await redirect.Content.ReadAsStringAsync(Ct));
        var callback = redirect.Headers.Location!;
        Assert.StartsWith(new Uri(address, "auth/callback").ToString(), callback.ToString(), StringComparison.Ordinal);
        return (callback, QueryHelpers.ParseQuery(authorize.Query));
    }

    private static async Task Concurrently(HttpClient browser, Uri address, RelyingParty rp)
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => browser.GetAsync(new Uri(address, "me"), Ct)));
        foreach (var response in responses)
            using (response) Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct) + "\n" + string.Join("\n", rp.Logs.Messages));
    }

    private static async Task SignIn(IdentityServerHost identity, HttpClient browser, Uri address)
    {
        await identity.SignInAsync(browser);
        var (callback, _) = await Authorize(browser, address, "/me");
        using var completed = await browser.GetAsync(callback, Ct);
        Assert.True(completed.StatusCode == HttpStatusCode.Redirect, await completed.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<JsonElement> AssertError(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == status, body);
        var problem = JsonDocument.Parse(body).RootElement;
        Assert.Equal(code, problem.GetProperty("code").GetString());
        return problem;
    }

    internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private long _ticks = start.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        internal void Set(DateTimeOffset now) => Interlocked.Exchange(ref _ticks, now.UtcTicks);
    }

    // 统计 RP 发往令牌端点的 refresh_token 授权次数。
    private sealed class FinalSessionRead(IServiceProvider services, ISessionStore store) : IServiceProvider, ISessionStore
    {
        private int _reads;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public object? GetService(Type type) => type == typeof(ISessionStore) ? this : services.GetService(type);
        public async Task<SessionData?> GetAsync(string id, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _reads) == 2)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return await store.GetAsync(id, cancellationToken);
        }
        public Task SetAsync(string id, SessionData session, TimeSpan ttl, CancellationToken cancellationToken = default) => store.SetAsync(id, session, ttl, cancellationToken);
        public Task DeleteAsync(string id, CancellationToken cancellationToken = default) => store.DeleteAsync(id, cancellationToken);
    }

    private sealed class RefreshCounter : DelegatingHandler
    {
        private int _count;
        internal int Count => Volatile.Read(ref _count);
        internal Func<CancellationToken, Task>? AfterResponse { get; init; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var refreshing = request.Method == HttpMethod.Post && request.Content is not null &&
                (await request.Content.ReadAsStringAsync(cancellationToken)).Contains("grant_type=refresh_token", StringComparison.Ordinal);
            if (refreshing) Interlocked.Increment(ref _count);
            var response = await base.SendAsync(request, cancellationToken);
            if (refreshing && AfterResponse is { } wait) await wait(cancellationToken);
            return response;
        }
    }

    internal enum IssuerFailure { None, Unreachable, ServerError, Unauthorized, BareNotFound }

    // 夹在 RP 与发行方之间：记下发往结束会话端点的请求（表单、凭据的方式、发行方的答复）与 refresh 的次数；可让结束会话的请求失败、让发行方整个连不上，
    // 或者把发现文档里的结束会话端点去掉（旧版本的身份服务）。
    private sealed class IssuerTraffic : DelegatingHandler
    {
        private int _refreshes;
        internal System.Collections.Concurrent.ConcurrentQueue<(string Form, string? Scheme, HttpStatusCode Status)> SessionEnds { get; } = new();
        internal int Refreshes => Volatile.Read(ref _refreshes);
        internal volatile IssuerFailure SessionEndFailure;
        internal volatile bool Down;
        internal bool HideSessionEndEndpoint { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var form = request.Method == HttpMethod.Post && request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
            if (form.Contains("grant_type=refresh_token", StringComparison.Ordinal)) Interlocked.Increment(ref _refreshes);
            if (Down) throw new HttpRequestException("发行方连不上（测试）。");
            if (path == "/connect/session/end")
            {
                switch (SessionEndFailure)
                {
                    case IssuerFailure.Unreachable: throw new HttpRequestException("发行方连不上（测试）。");
                    case IssuerFailure.ServerError: return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                    case IssuerFailure.Unauthorized: return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                    case IssuerFailure.BareNotFound: return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                var answer = await base.SendAsync(request, cancellationToken);
                SessionEnds.Enqueue((form, request.Headers.Authorization?.Scheme, answer.StatusCode));
                return answer;
            }
            var response = await base.SendAsync(request, cancellationToken);
            if (!HideSessionEndEndpoint || path != "/.well-known/openid-configuration" || !response.IsSuccessStatusCode) return response;
            var document = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))!.AsObject();
            Assert.True(document.Remove("kun_session_end_endpoint"));
            response.Content.Dispose(); response.Content = new StringContent(document.ToJsonString(), Encoding.UTF8, "application/json");
            return response;
        }
    }

    // 只在开启时改写令牌端点响应里的 id_token：换掉 nonce 后用发行方的私钥重新签名（kid 不变），签名仍然有效。
    private sealed class NonceTamper(X509Certificate2 certificate) : DelegatingHandler
    {
        internal volatile bool Enabled;
        internal bool Modified { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (!Enabled || request.RequestUri!.AbsolutePath != "/connect/token" || !response.IsSuccessStatusCode) return response;
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))!.AsObject();
            var original = new JsonWebToken(body["id_token"]!.GetValue<string>());
            var payload = JsonNode.Parse(Base64UrlEncoder.DecodeBytes(original.EncodedPayload))!.AsObject(); payload["nonce"] = "tampered-nonce";
            var credentials = new X509SigningCredentials(certificate, SecurityAlgorithms.RsaSha256);
            body["id_token"] = new JsonWebTokenHandler().CreateToken(payload.ToJsonString(), credentials);
            response.Content.Dispose(); response.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            Modified = true;
            return response;
        }
    }
}
