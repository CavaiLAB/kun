using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Kun.Identity.Abstractions;
using Kun.Testing.Containers;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Client.Tests;

public sealed class ConsoleAuthEndpointsTests(PostgresFixture postgres, RedisFixture redis)
    : IClassFixture<PostgresFixture>, IClassFixture<RedisFixture>, IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly X509Certificate2 _tls = RelyingParty.CreateTlsCertificate();

    public void Dispose() => _tls.Dispose();

    [Fact]
    public async Task 仅上游确认改密后会话失败才引导重新登录且不下发会话()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"), platform: true, requirePasswordChange: true);
        var store = new UnavailableSessions();
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls,
            configure: services => services.AddSingleton<ISessionStore>(store));
        var (browser, cookies) = RelyingParty.Browser(_tls);
        using var client = browser;

        async Task<JsonElement> Post(string path, object body, HttpStatusCode expected)
        {
            using var csrf = await client.GetAsync(new Uri(address, "auth/identity/csrf"), Ct);
            var credentials = await csrf.Content.ReadFromJsonAsync<JsonElement>(Ct);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "auth/identity/" + path)) { Content = JsonContent.Create(body) };
            request.Headers.TryAddWithoutValidation(credentials.GetProperty("header").GetString()!, credentials.GetProperty("token").GetString());
            using var response = await client.SendAsync(request, Ct);
            Assert.Equal(expected, response.StatusCode);
            Assert.Null(cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]);
            return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        }

        var pending = await Post("login", new { identifier = IdentityServerHost.Phone, password = IdentityServerHost.Password }, HttpStatusCode.OK);
        var ticket = pending.GetProperty("ticket").GetString();
        var weak = await Post("login/password", new { ticket, new_password = "x" }, HttpStatusCode.UnprocessableEntity);
        Assert.Equal("PASSWORD_POLICY_VIOLATION", weak.GetProperty("code").GetString());
        Assert.Equal(0, store.Writes);

        const string next = "Changed-Password-27";
        var changed = await Post("login/password", new { ticket, new_password = next }, HttpStatusCode.Conflict);
        Assert.Equal("PASSWORD_CHANGED_LOGIN_REQUIRED", changed.GetProperty("code").GetString());
        Assert.Contains(IdentityErrors.PasswordChangedLoginRequired, IdentityErrors.All);
        Assert.False(IdentityErrors.PasswordChangedLoginRequired.Retryable);
        Assert.DoesNotContain("test-store", changed.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(1, store.Writes);

        // 再用新密码走正常登录，只有会话故障，不应误报改密。
        var login = await Post("login", new { identifier = IdentityServerHost.Phone, password = next }, HttpStatusCode.BadGateway);
        Assert.Equal("BAD_GATEWAY", login.GetProperty("code").GetString());
        Assert.Equal(2, store.Writes);
    }

    private sealed class UnavailableSessions : ISessionStore
    {
        public int Writes { get; private set; }
        public Task<SessionData?> GetAsync(string sessionId, CancellationToken cancellationToken = default) => Task.FromResult<SessionData?>(null);
        public Task DeleteAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetAsync(string sessionId, SessionData data, TimeSpan ttl, CancellationToken cancellationToken = default)
        {
            Writes++;
            throw new InvalidOperationException("test-store");
        }
    }

    [Fact]
    public async Task 同源登录无需跨源跳转即可建立网关会话并支持正常登出()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"));
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls);
        var (browser, cookies) = RelyingParty.Browser(_tls);
        using var client = browser;

        // 1. 取网关同源防伪令牌与 client_id
        using var csrfRes = await client.GetAsync(new Uri(address, "auth/identity/csrf"), Ct);
        Assert.Equal(HttpStatusCode.OK, csrfRes.StatusCode);
        var csrfDoc = JsonDocument.Parse(await csrfRes.Content.ReadAsStringAsync(Ct)).RootElement;
        var header = csrfDoc.GetProperty("header").GetString()!;
        var token = csrfDoc.GetProperty("token").GetString()!;
        Assert.Equal(IdentityServerHost.ClientId, csrfDoc.GetProperty("client_id").GetString());

        // 2. 读登录方式目录
        using var methodsRes = await client.GetAsync(new Uri(address, "auth/identity/login-methods"), Ct);
        Assert.Equal(HttpStatusCode.OK, methodsRes.StatusCode);

        // 3. 缺失防伪令牌时拒绝写操作
        using (var noCsrfReq = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "auth/identity/login"))
        {
            Content = new StringContent("""{"identifier":"13900000001","password":"Correct-Horse-9"}""", Encoding.UTF8, "application/json")
        })
        {
            using var noCsrfRes = await client.SendAsync(noCsrfReq, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, noCsrfRes.StatusCode);
            var err = JsonDocument.Parse(await noCsrfRes.Content.ReadAsStringAsync(Ct)).RootElement;
            Assert.Equal("INPUT_INVALID", err.GetProperty("code").GetString());
        }

        // 4. 即使请求体伪造其他 client_id，网关也会强制改写为自身登记的 ClientId，当场完成 OIDC PKCE 换码并写入 kun.sid
        using (var loginReq = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "auth/identity/login"))
        {
            Content = new StringContent(
                $$"""{"client_id":"forged-client","identifier":"{{IdentityServerHost.Phone}}","password":"{{IdentityServerHost.Password}}"}""",
                Encoding.UTF8,
                "application/json")
        })
        {
            loginReq.Headers.TryAddWithoutValidation(header, token);
            using var loginRes = await client.SendAsync(loginReq, Ct);
            var loginBody = await loginRes.Content.ReadAsStringAsync(Ct);
            Assert.True(loginRes.StatusCode == HttpStatusCode.OK, loginBody);
            var loginJson = JsonDocument.Parse(loginBody).RootElement;
            Assert.Equal("authenticated", loginJson.GetProperty("status").GetString());
        }

        Assert.NotNull(cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]);
        // 浏览器从未访问身份服务源，因此身份服务域名下没有任何 Cookie
        Assert.Empty(cookies.GetCookies(new Uri(identity.Issuer)));

        // 5. 同源会话立即生效
        using var sessionRes = await client.GetAsync(new Uri(address, "auth/session"), Ct);
        Assert.Equal(HttpStatusCode.OK, sessionRes.StatusCode);
        var sessionJson = JsonDocument.Parse(await sessionRes.Content.ReadAsStringAsync(Ct)).RootElement;
        Assert.Equal(identity.Person.ToString("D"), sessionJson.GetProperty("subject").GetString());

        // 6. 退出登录同步清理网关与发行方会话
        using var authedCsrfRes = await client.GetAsync(new Uri(address, "auth/csrf"), Ct);
        Assert.Equal(HttpStatusCode.OK, authedCsrfRes.StatusCode);
        var authedCsrf = JsonDocument.Parse(await authedCsrfRes.Content.ReadAsStringAsync(Ct)).RootElement;
        using var logoutReq = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "auth/logout"));
        logoutReq.Headers.TryAddWithoutValidation(authedCsrf.GetProperty("headerName").GetString()!, authedCsrf.GetProperty("token").GetString()!);
        using var logoutRes = await client.SendAsync(logoutReq, Ct);
        Assert.Equal(HttpStatusCode.NoContent, logoutRes.StatusCode);

        using var afterLogout = await client.GetAsync(new Uri(address, "auth/session"), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, afterLogout.StatusCode);
    }

    [Fact]
    public async Task 同源首次超管初始化保留直连回环免密钥语义并拒绝代理伪造绕过()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"), platform: true, uninitialized: true);
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls);
        var (browser, cookies) = RelyingParty.Browser(_tls);
        using var client = browser;

        // 1. 携带代理转发头进入网关时，不得被误判为安装机本机直连（禁止免密钥绕过）
        using (var proxiedProbe = new HttpRequestMessage(HttpMethod.Get, new Uri(address, "auth/identity/setup")))
        {
            proxiedProbe.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.10");
            using var proxiedProbeRes = await client.SendAsync(proxiedProbe, Ct);
            Assert.Equal(HttpStatusCode.OK, proxiedProbeRes.StatusCode);
            var proxiedState = JsonDocument.Parse(await proxiedProbeRes.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("state").GetString();
            Assert.NotEqual("local", proxiedState);
        }

        using var csrfRes = await client.GetAsync(new Uri(address, "auth/identity/csrf"), Ct);
        csrfRes.EnsureSuccessStatusCode();
        var csrfDoc = JsonDocument.Parse(await csrfRes.Content.ReadAsStringAsync(Ct)).RootElement;
        var header = csrfDoc.GetProperty("header").GetString()!;
        var token = csrfDoc.GetProperty("token").GetString()!;

        using (var proxiedCreate = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "auth/identity/setup"))
        {
            Content = new StringContent("""{"username":"superadmin","password":"Strong-Password-9!"}""", Encoding.UTF8, "application/json")
        })
        {
            proxiedCreate.Headers.TryAddWithoutValidation(header, token);
            proxiedCreate.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.10");
            using var proxiedCreateRes = await client.SendAsync(proxiedCreate, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, proxiedCreateRes.StatusCode);
        }

        // 2. 本机回环直连网关时识别为 local，可直接完成首个超管创建并原地登录进入管理端会话
        using (var localProbeRes = await client.GetAsync(new Uri(address, "auth/identity/setup"), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, localProbeRes.StatusCode);
            var localState = JsonDocument.Parse(await localProbeRes.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("state").GetString();
            Assert.Equal("local", localState);
        }

        using (var createReq = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "auth/identity/setup"))
        {
            Content = new StringContent("""{"username":"superadmin","password":"Strong-Password-9!"}""", Encoding.UTF8, "application/json")
        })
        {
            createReq.Headers.TryAddWithoutValidation(header, token);
            using var createRes = await client.SendAsync(createReq, Ct);
            var body = await createRes.Content.ReadAsStringAsync(Ct);
            Assert.True(createRes.StatusCode == HttpStatusCode.NoContent, body);
        }

        using (var afterProbeRes = await client.GetAsync(new Uri(address, "auth/identity/setup"), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, afterProbeRes.StatusCode);
            var afterState = JsonDocument.Parse(await afterProbeRes.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("state").GetString();
            Assert.Equal("complete", afterState);
        }

        using (var loginReq = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "auth/identity/login"))
        {
            Content = new StringContent("""{"identifier":"superadmin","password":"Strong-Password-9!"}""", Encoding.UTF8, "application/json")
        })
        {
            loginReq.Headers.TryAddWithoutValidation(header, token);
            using var loginRes = await client.SendAsync(loginReq, Ct);
            var loginBody = await loginRes.Content.ReadAsStringAsync(Ct);
            Assert.True(loginRes.StatusCode == HttpStatusCode.OK, loginBody);
            Assert.Equal("authenticated", JsonDocument.Parse(loginBody).RootElement.GetProperty("status").GetString());
        }

        Assert.NotNull(cookies.GetCookies(address)[IdentityClientDefaults.SessionCookieName]);
        using var sessionRes = await client.GetAsync(new Uri(address, "auth/session"), Ct);
        Assert.Equal(HttpStatusCode.OK, sessionRes.StatusCode);
    }

    [Fact]
    public async Task 同源切换空间不退出当前会话即可返回可选身份并在确认选择后原子切换会话()
    {
        var address = RelyingParty.ReserveAddress();
        await using var identity = await IdentityServerHost.Start(postgres, new Uri(address, "auth/callback"), platform: true);
        var membershipId = await identity.AddMembershipInExistingTenantAsync("张三（研发部）");
        await using var rp = await RelyingParty.Start(identity, redis.ConnectionString, address, _tls);
        var (browser, _) = RelyingParty.Browser(_tls);
        using var client = browser;

        async Task<(string Header, string Token)> ReadCsrfAsync()
        {
            using var res = await client.GetAsync(new Uri(address, "auth/identity/csrf"), Ct);
            res.EnsureSuccessStatusCode();
            var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(Ct)).RootElement;
            return (doc.GetProperty("header").GetString()!, doc.GetProperty("token").GetString()!);
        }

        // 0. 未登录时调 session/switch 返回 401
        var (anonHeader, anonToken) = await ReadCsrfAsync();
        using (var anonSwitch = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "auth/identity/session/switch"))
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        })
        {
            anonSwitch.Headers.TryAddWithoutValidation(anonHeader, anonToken);
            using var anonRes = await client.SendAsync(anonSwitch, Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, anonRes.StatusCode);
        }

        // 1. 多身份用户先登录进入平台身份（membership_id = null）
        string initialTicket;
        using (var loginReq = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "auth/identity/login"))
        {
            Content = new StringContent($$"""{"identifier":"{{IdentityServerHost.Phone}}","password":"{{IdentityServerHost.Password}}"}""", Encoding.UTF8, "application/json")
        })
        {
            loginReq.Headers.TryAddWithoutValidation(anonHeader, anonToken);
            using var loginRes = await client.SendAsync(loginReq, Ct);
            Assert.Equal(HttpStatusCode.OK, loginRes.StatusCode);
            var json = JsonDocument.Parse(await loginRes.Content.ReadAsStringAsync(Ct)).RootElement;
            Assert.Equal("selection_required", json.GetProperty("status").GetString());
            initialTicket = json.GetProperty("ticket").GetString()!;
        }

        using (var pickPlatformReq = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "auth/identity/login/select"))
        {
            Content = new StringContent($$"""{"ticket":"{{initialTicket}}","membership_id":null}""", Encoding.UTF8, "application/json")
        })
        {
            pickPlatformReq.Headers.TryAddWithoutValidation(anonHeader, anonToken);
            using var pickRes = await client.SendAsync(pickPlatformReq, Ct);
            Assert.Equal(HttpStatusCode.OK, pickRes.StatusCode);
        }

        using (var beforeSession = await client.GetAsync(new Uri(address, "auth/session"), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, beforeSession.StatusCode);
            var json = JsonDocument.Parse(await beforeSession.Content.ReadAsStringAsync(Ct)).RootElement;
            Assert.Equal(JsonValueKind.Null, json.GetProperty("tenantId").ValueKind);
        }

        // 2. 已登录状态下发起切换空间：返回 selection_required 与全部身份选项，且在未确认（模拟取消）前原平台会话完全保持有效
        var (authedHeader, authedToken) = await ReadCsrfAsync();
        string switchTicket;
        using (var switchReq = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "auth/identity/session/switch"))
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        })
        {
            switchReq.Headers.TryAddWithoutValidation(authedHeader, authedToken);
            using var switchRes = await client.SendAsync(switchReq, Ct);
            var switchBody = await switchRes.Content.ReadAsStringAsync(Ct);
            Assert.True(switchRes.StatusCode == HttpStatusCode.OK, switchBody);
            var switchJson = JsonDocument.Parse(switchBody).RootElement;
            Assert.Equal("selection_required", switchJson.GetProperty("status").GetString());
            Assert.Equal(2, switchJson.GetProperty("choices").GetArrayLength());
            switchTicket = switchJson.GetProperty("ticket").GetString()!;
        }

        using (var stillAlive = await client.GetAsync(new Uri(address, "auth/session"), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, stillAlive.StatusCode);
            var json = JsonDocument.Parse(await stillAlive.Content.ReadAsStringAsync(Ct)).RootElement;
            Assert.Equal(JsonValueKind.Null, json.GetProperty("tenantId").ValueKind);
        }

        // 3. 用户确认选择企业租户身份后，网关会话原子切换为该租户身份
        using (var confirmReq = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "auth/identity/login/select"))
        {
            Content = new StringContent($$"""{"ticket":"{{switchTicket}}","membership_id":"{{membershipId:D}}"}""", Encoding.UTF8, "application/json")
        })
        {
            confirmReq.Headers.TryAddWithoutValidation(authedHeader, authedToken);
            using var confirmRes = await client.SendAsync(confirmReq, Ct);
            var confirmBody = await confirmRes.Content.ReadAsStringAsync(Ct);
            Assert.True(confirmRes.StatusCode == HttpStatusCode.OK, confirmBody);
            Assert.Equal("authenticated", JsonDocument.Parse(confirmBody).RootElement.GetProperty("status").GetString());
        }

        using (var switchedSession = await client.GetAsync(new Uri(address, "auth/session"), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, switchedSession.StatusCode);
            var json = JsonDocument.Parse(await switchedSession.Content.ReadAsStringAsync(Ct)).RootElement;
            Assert.Equal(identity.Tenant.ToString("D"), json.GetProperty("tenantId").GetString());
            Assert.Equal(membershipId.ToString("D"), json.GetProperty("membershipId").GetString());
        }
    }
}
