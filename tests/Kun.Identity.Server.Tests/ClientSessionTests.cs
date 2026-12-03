using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kun.Identity.Abstractions;
using Kun.Tenancy;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using OpenIddict.Abstractions;
using static Kun.Identity.Server.Tests.AccountSupport;
using static Kun.Identity.Server.Tests.SessionSupport;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Kun.Identity.Server.Tests;

// 公开客户端登录后有自己的一份账号会话（S1-IDP-047）。在真实的协议面、内置账号模型与 PostgreSQL 上验证：
// 授权码换成令牌时才建这份会话，令牌的 sid 是它自己；内容照搬批准时的浏览器会话，绝对寿命从点「允许」起算；会话列表里单独一行、可单独下线；
// 浏览器里退出、切换工作空间不影响它；它吊销自己的刷新令牌时只结束自己这一份；改密、停用、成员停用、租户冻结、全部下线照旧覆盖它；
// 批准以后身份修订变了或浏览器会话没了，换码被拒；授权码重放与并发换码不多建会话；单端模式与并发上限照规则算；
// 带密钥的客户端全程不变；升级前签出、挂在浏览器会话上的令牌照旧工作。
public sealed class ClientSessionTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Desktop = "desktop";
    private const string Sessions = "plugin_qian_identity.sessions";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // 与平台宿主登记桌面端的形状相同：公开、本机应用、不带密钥、回环回调，端类型 desktop（平台宿主对公开客户端的缺省）。
    private static IdentityClientRegistration DesktopClient(string device = "desktop")
    {
        var descriptor = new OpenIddictApplicationDescriptor { ClientId = Desktop, ClientType = ClientTypes.Public, ApplicationType = ApplicationTypes.Native, ConsentType = ConsentTypes.Explicit, DisplayName = "桌面端" };
        descriptor.RedirectUris.UnionWith([new Uri("http://127.0.0.1/callback"), new Uri("http://[::1]/callback")]);
        descriptor.Permissions.UnionWith([Permissions.Endpoints.Authorization, Permissions.Endpoints.Token, Permissions.Endpoints.EndSession, Permissions.Endpoints.Revocation,
            Permissions.GrantTypes.AuthorizationCode, Permissions.GrantTypes.RefreshToken, Permissions.ResponseTypes.Code, Permissions.Prefixes.Scope + "qian.api"]);
        return new IdentityClientRegistration { Application = descriptor, Resources = [AccountsHost.Resource], DeviceType = device };
    }

    [Fact]
    public async Task 公开客户端换到的令牌sid是自己那份会话_换码时才建_内容照搬批准时的浏览器会话_绝对寿命从点允许起算_会话列表里单独一行()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, person, _, tenant, member) = await SignedIn(host);
        var loggedInAt = host.Clock.GetUtcNow();
        var cookie = await CookieSession(browser);
        // 浏览器登录十分钟以后才从桌面端发起登录：认证时刻是浏览器那次的，批准时刻是现在。
        host.Clock.Advance(TimeSpan.FromMinutes(10));
        var request = NewRequest();
        var page = AccountsHost.Browser.ConsentPage(await browser.Authorize(request.Url, decision: null))!.Value;
        Assert.Equal(HttpStatusCode.OK, (await browser.Decide(page.Flow, "allow")).Status);
        var approvedAt = host.Clock.GetUtcNow();
        host.Clock.Advance(TimeSpan.FromSeconds(30));
        var code = await Issued(browser, page.ReturnUrl, request);
        // 授权码签发了、还没换成令牌：会话表里只有浏览器那一份，没有一条从没用过的会话。
        Assert.Equal("1", await host.Text($"SELECT count(*) FROM {Sessions} WHERE person_id = @p::uuid", ("p", Id(person))));
        host.Clock.Advance(TimeSpan.FromSeconds(20));
        var exchangedAt = host.Clock.GetUtcNow();
        var signed = await Exchanged(browser, request, code);

        // 令牌里的 sid 是桌面端自己那份会话，访问令牌与 id_token 一致；auth_time 仍是浏览器那次认证的时刻。
        Assert.NotEqual(cookie, signed.Sid);
        var idToken = new JsonWebToken(signed.IdToken);
        Assert.Equal(Id(signed.Sid), idToken.GetClaim("sid").Value);
        Assert.Equal(loggedInAt.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), idToken.GetClaim("auth_time").Value);
        var access = new JsonWebToken(signed.Access);
        Assert.Equal((Id(person), Id(tenant.Id), Id(member), Desktop), (access.Subject, access.GetClaim("tenant_id").Value, access.GetClaim("membership_id").Value, access.GetClaim("client_id").Value));

        // 会话行：客户端与端类型是桌面端自己的，人、成员、租户、认证方式与认证时刻照搬浏览器会话，记下由哪份浏览器会话批准而来；
        // 建立时刻是换码的时刻，绝对寿命从点「允许」的时刻起算一个 AbsoluteLifetime（缺省 30 天），不是从浏览器最初认证的时刻。
        Assert.Equal($"{Desktop}|desktop|{Id(person)}|{Id(member)}|{Id(tenant.Id)}|pwd|{Id(cookie)}|{loggedInAt.ToUnixTimeSeconds()}|{exchangedAt.ToUnixTimeSeconds()}|{(approvedAt + TimeSpan.FromDays(30)).ToUnixTimeSeconds()}",
            await host.Text($"""
                SELECT client_id || '|' || device_type || '|' || person_id || '|' || membership_id || '|' || tenant_id || '|' || array_to_string(amr, ',') || '|' || origin_session_id || '|' ||
                    extract(epoch FROM authenticated_at)::bigint || '|' || extract(epoch FROM created_at)::bigint || '|' || extract(epoch FROM absolute_expires_at)::bigint
                FROM {Sessions} WHERE id = @s::uuid
                """, ("s", Id(signed.Sid))));
        // 浏览器会话还是原样：没有被替换，也不带「由谁批准」的标记。
        Assert.Equal("1", await host.Text($"SELECT count(*) FROM {Sessions} WHERE id = @s::uuid AND revoked_at IS NULL AND origin_session_id IS NULL AND authorization_id IS NULL", ("s", Id(cookie))));
        // 协议授权记录挂在桌面端自己这份会话上。
        Assert.Equal(Id(signed.Sid), await host.Text($"SELECT a.properties::jsonb ->> 'sid' FROM plugin_qian_identity.open_iddict_authorizations a JOIN {Sessions} s ON s.authorization_id = a.id WHERE s.id = @s::uuid", ("s", Id(signed.Sid))));

        // 会话列表：桌面端单独一行，client_id 是它自己，device_type 是它登记的端类型；浏览器那一行是当前会话。
        var list = await browser.Json(HttpMethod.Get, "api/identity/sessions");
        var rows = list.Body.GetProperty("sessions").EnumerateArray().ToDictionary(row => row.GetProperty("id").GetGuid());
        Assert.Equal(new[] { cookie, signed.Sid }.Order(), rows.Keys.Order());
        Assert.Equal((Desktop, "desktop", "client", false), (rows[signed.Sid].GetProperty("client_id").GetString(), rows[signed.Sid].GetProperty("device_type").GetString(),
            rows[signed.Sid].GetProperty("kind").GetString(), rows[signed.Sid].GetProperty("current").GetBoolean()));
        Assert.Equal((Desktop, "browser", true), (rows[cookie].GetProperty("client_id").GetString(), rows[cookie].GetProperty("kind").GetString(), rows[cookie].GetProperty("current").GetBoolean()));

        // 审计与事件：这份会话的建立记一条登录审计（阶段 client_session，与认证那一条分开），发一条登录事件；确认页那一步的审计照旧一条。
        Assert.Equal("1|1|1", await host.Text("""
            SELECT (SELECT count(*) FROM plugin_qian_identity.login_audits WHERE person_id = @p::uuid AND stage = 'authenticate' AND outcome = 'success') || '|' ||
                   (SELECT count(*) FROM plugin_qian_identity.login_audits WHERE person_id = @p::uuid AND stage = 'consent' AND outcome = 'allowed') || '|' ||
                   (SELECT count(*) FROM plugin_qian_identity.login_audits WHERE person_id = @p::uuid AND stage = 'client_session' AND outcome = 'success' AND client_id = @c AND session_hash = @h
                        AND tenant_id = @t AND membership_id = @m::uuid)
            """, ("p", Id(person)), ("c", Desktop), ("h", AuditHash(signed.Sid)), ("t", Id(tenant.Id)), ("m", Id(member))));
        var logins = await EventsOf(host, "identity.login.v1");
        var login = Assert.Single(logins, e => e.Payload.GetProperty("session_id").GetString() == Id(signed.Sid));
        Assert.Equal((Desktop, tenant.Id), (login.Payload.GetProperty("client_id").GetString(), login.TenantId));

        // 刷新与 userinfo 都对照桌面端自己这份会话；刷新后 sid 不变。
        var refreshed = await Refreshed(browser, Desktop, signed.Refresh);
        Assert.Equal(HttpStatusCode.OK, refreshed.Status);
        Assert.Equal(Id(signed.Sid), new JsonWebToken(refreshed.Body.GetProperty("access_token").GetString()).GetClaim("sid").Value);
        using var userinfo = new HttpRequestMessage(HttpMethod.Get, "connect/userinfo");
        userinfo.Headers.Authorization = new("Bearer", refreshed.Body.GetProperty("access_token").GetString());
        using var info = await browser.Http.SendAsync(userinfo, Ct);
        Assert.Equal(HttpStatusCode.OK, info.StatusCode);
    }

    [Fact]
    public async Task 平台身份的人登录桌面端_自己那份会话没有租户与成员_令牌的tenant_id是null_刷新照常()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (person, phone) = await CreatePerson(host, name: "平台运营", platform: true);
        var browser = host.NewBrowser();
        Assert.Equal("authenticated", (await browser.Login(phone, Password, Desktop)).Body.GetProperty("status").GetString());
        var cookie = await CookieSession(browser);
        var desktop = await DesktopSignIn(browser);
        Assert.NotEqual(cookie, desktop.Sid);
        Assert.Equal($"{Id(cookie)}|true|true", await host.Text($"SELECT origin_session_id || '|' || (tenant_id IS NULL) || '|' || (membership_id IS NULL) FROM {Sessions} WHERE id = @s::uuid", ("s", Id(desktop.Sid))));
        // 平台身份：访问令牌里 tenant_id 是 JSON null，没有 membership_id；刷新以后仍然如此。
        var refreshed = await Refreshed(browser, Desktop, desktop.Refresh);
        Assert.True(refreshed.Status == HttpStatusCode.OK, refreshed.Body.ToString());
        foreach (var token in new[] { desktop.Access, refreshed.Body.GetProperty("access_token").GetString()! })
        {
            var payload = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(token.Split('.')[1])).RootElement;
            Assert.Equal((JsonValueKind.Null, false, Id(desktop.Sid), Id(person.Id)), (payload.GetProperty("tenant_id").ValueKind, payload.TryGetProperty("membership_id", out _),
                payload.GetProperty("sid").GetString(), payload.GetProperty("sub").GetString()));
        }
        // 登录事件的信封不带租户。
        var login = Assert.Single(await EventsOf(host, "identity.login.v1"), e => e.Payload.GetProperty("session_id").GetString() == Id(desktop.Sid));
        Assert.Null(login.TenantId);
    }

    [Fact]
    public async Task 带密钥的客户端全程不变_sid仍是浏览器会话_不多建会话_浏览器退出后它的刷新失败_而桌面端的刷新仍成功()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, person, _, _, _) = await SignedIn(host, client: "web");
        var cookie = await CookieSession(browser);
        var web = await WebTokens(host, browser);
        // 机密客户端：令牌的 sid 就是浏览器那份账号会话，会话表里没有多出一行。
        Assert.Equal(cookie, web.Sid);
        Assert.Equal("1", await host.Text($"SELECT count(*) FROM {Sessions} WHERE person_id = @p::uuid", ("p", Id(person))));
        var desktop = await DesktopSignIn(browser);
        Assert.Equal("2", await host.Text($"SELECT count(*) FROM {Sessions} WHERE person_id = @p::uuid", ("p", Id(person))));

        // 浏览器里退出：结束浏览器那份会话。挂在它上面的机密客户端授权随之失效；桌面端自己那份不受影响。
        Assert.Equal(HttpStatusCode.Redirect, await Logout(host, browser, idToken: null));
        Assert.Equal("logout", await host.Text($"SELECT revoke_reason FROM {Sessions} WHERE id = @s::uuid", ("s", Id(cookie))));
        Assert.Equal(HttpStatusCode.BadRequest, await Refresh(browser, "web", web.Refresh));
        await Processed(host, cookie);
        var afterLogout = await Refreshed(browser, Desktop, desktop.Refresh);
        Assert.True(afterLogout.Status == HttpStatusCode.OK, afterLogout.Body.ToString());
        Assert.Equal(Id(desktop.Sid), new JsonWebToken(afterLogout.Body.GetProperty("access_token").GetString()).GetClaim("sid").Value);
        Assert.Equal("1", await host.Text($"SELECT count(*) FROM {Sessions} WHERE id = @s::uuid AND revoked_at IS NULL", ("s", Id(desktop.Sid))));
    }

    [Fact]
    public async Task 浏览器切换工作空间以后_桌面端的刷新仍成功_身份还是批准时的那个工作空间()
    {
        await using var world = await TwoTenants(postgres, clients: [DesktopClient()]);
        var (host, a, _, _, phone, inA, inB) = world;
        var browser = host.NewBrowser();
        var login = await browser.Login(phone, Password, Desktop);
        Assert.Equal("authenticated", (await browser.Select(login.Body.GetProperty("ticket").GetString()!, inA.Id)).Body.GetProperty("status").GetString());
        var cookie = await CookieSession(browser);
        var desktop = await DesktopSignIn(browser);

        // 浏览器换进乙方：原来那份浏览器会话被替换（吊销原因 switch），浏览器拿到新的会话。
        var begin = await browser.Json(HttpMethod.Post, "api/identity/session/switch", new { });
        Assert.Equal("authenticated", (await browser.Select(begin.Body.GetProperty("ticket").GetString()!, inB.Id)).Body.GetProperty("status").GetString());
        Assert.Equal("switch", await host.Text($"SELECT revoke_reason FROM {Sessions} WHERE id = @s::uuid", ("s", Id(cookie))));
        await Processed(host, cookie);

        // 桌面端不跟着换：刷新成功，仍是甲方的成员身份、同一份会话。
        var refreshed = await Refreshed(browser, Desktop, desktop.Refresh);
        Assert.True(refreshed.Status == HttpStatusCode.OK, refreshed.Body.ToString());
        var access = new JsonWebToken(refreshed.Body.GetProperty("access_token").GetString());
        Assert.Equal((Id(desktop.Sid), Id(a.Id), Id(inA.Id)), (access.GetClaim("sid").Value, access.GetClaim("tenant_id").Value, access.GetClaim("membership_id").Value));
    }

    [Fact]
    public async Task 桌面端吊销自己的刷新令牌_自己那份会话结束_原因logout_浏览器会话还在_别的客户端不受影响_机密客户端吊销令牌不结束会话()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, person, _, _, _) = await SignedIn(host, client: "web");
        var cookie = await CookieSession(browser);
        var web = await WebTokens(host, browser);
        var desktop = await DesktopSignIn(browser);
        // 另一个公开客户端（移动端）在同一个浏览器会话上批准出来的、它自己的会话。
        var mobileCode = (await browser.Code("mobile"))!.Value;
        var mobile = Signed.From(await Token(browser, new()
        { ["grant_type"] = "authorization_code", ["client_id"] = "mobile", ["code"] = mobileCode.Code, ["redirect_uri"] = host.Issuer + "mobile-callback", ["code_verifier"] = mobileCode.Verifier }));
        Assert.Equal(3, new[] { cookie, desktop.Sid, mobile.Sid }.Distinct().Count());

        // 桌面端退出登录：吊销自己的刷新令牌。它自己那份会话随即结束，原因 logout；刷新失败。
        Assert.Equal(HttpStatusCode.OK, await Revoke(browser, Desktop, desktop.Refresh));
        Assert.Equal("logout|user:" + Id(person), await host.Text($"SELECT revoke_reason || '|' || revoked_by FROM {Sessions} WHERE id = @s::uuid", ("s", Id(desktop.Sid))));
        Assert.Equal(HttpStatusCode.BadRequest, await Refresh(browser, Desktop, desktop.Refresh));
        // 浏览器会话、移动端的会话都还在；挂在浏览器会话上的机密客户端、移动端照常刷新；浏览器的账号 Cookie 照常可用。
        Assert.Equal("2", await host.Text($"SELECT count(*) FROM {Sessions} WHERE person_id = @p::uuid AND revoked_at IS NULL", ("p", Id(person))));
        Assert.Equal(HttpStatusCode.OK, (await browser.Json(HttpMethod.Get, "api/identity/me")).Status);
        var webRotated = await Refreshed(browser, "web", web.Refresh);
        Assert.Equal(HttpStatusCode.OK, webRotated.Status);
        var mobileRotated = await Refreshed(browser, "mobile", mobile.Refresh);
        Assert.Equal(HttpStatusCode.OK, mobileRotated.Status);
        // 旁路照现有通路收尾：登出事件一条（不是 session_revoked），授权记录随之吊销。
        await Eventually(async () => (await EventsOf(host, "identity.logout.v1")).Any(e => e.Payload.GetProperty("session_id").GetString() == Id(desktop.Sid)), Settle, "桌面端退出的 identity.logout.v1");
        Assert.Null(await Revoked(host, desktop.Sid));
        Assert.Equal("revoked", await host.Text($"SELECT a.status FROM plugin_qian_identity.open_iddict_authorizations a JOIN {Sessions} s ON s.authorization_id = a.id WHERE s.id = @s::uuid", ("s", Id(desktop.Sid))));

        // 带密钥的客户端吊销自己的刷新令牌：照旧只吊销令牌本身，浏览器会话不结束。
        Assert.Equal(HttpStatusCode.OK, await Revoke(browser, "web", webRotated.Body.GetProperty("refresh_token").GetString()!, host.Secret));
        Assert.Equal("1", await host.Text($"SELECT count(*) FROM {Sessions} WHERE id = @s::uuid AND revoked_at IS NULL", ("s", Id(cookie))));
        Assert.Equal(HttpStatusCode.OK, (await browser.Json(HttpMethod.Get, "api/identity/me")).Status);
        // 移动端的会话始终没有被动过。
        Assert.Equal("1", await host.Text($"SELECT count(*) FROM {Sessions} WHERE id = @s::uuid AND revoked_at IS NULL", ("s", Id(mobile.Sid))));
    }

    [Fact]
    public async Task 会话列表里单独让桌面端下线_它的刷新立刻失败_浏览器照常_管理员也可以单独让它下线()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, person, _, tenant, _) = await SignedIn(host);
        var cookie = await CookieSession(browser);
        var desktop = await DesktopSignIn(browser);
        var revoked = await browser.Json(HttpMethod.Post, $"api/identity/sessions/{Id(desktop.Sid)}:revoke");
        Assert.Equal((HttpStatusCode.OK, 1), (revoked.Status, revoked.Body.GetProperty("revoked").GetInt32()));
        Assert.Equal(HttpStatusCode.BadRequest, await Refresh(browser, Desktop, desktop.Refresh));
        Assert.Equal("user_revoke", await host.Text($"SELECT revoke_reason FROM {Sessions} WHERE id = @s::uuid", ("s", Id(desktop.Sid))));
        Assert.Equal(HttpStatusCode.OK, (await browser.Json(HttpMethod.Get, "api/identity/me")).Status);
        Assert.Equal([cookie], (await browser.Json(HttpMethod.Get, "api/identity/sessions")).Body.GetProperty("sessions").EnumerateArray().Select(row => row.GetProperty("id").GetGuid()));

        // 重新登录桌面端；本租户的管理员在列表里看得到它，单独让它下线。
        var again = await DesktopSignIn(browser);
        var (admin, adminPhone) = await CreatePerson(host, "管理员");
        await Join(host, tenant, admin.Id, admin: true);
        var adminBrowser = host.NewBrowser();
        Assert.Equal("authenticated", (await adminBrowser.Login(adminPhone, Password, "web", tenant.Id)).Body.GetProperty("status").GetString());
        var seen = await adminBrowser.Json(HttpMethod.Get, $"api/identity/sessions?person={Id(person)}");
        Assert.Contains(seen.Body.GetProperty("sessions").EnumerateArray(), row => row.GetProperty("id").GetGuid() == again.Sid && row.GetProperty("client_id").GetString() == Desktop);
        Assert.Equal(HttpStatusCode.OK, (await adminBrowser.Json(HttpMethod.Post, $"api/identity/sessions/{Id(again.Sid)}:revoke")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, await Refresh(browser, Desktop, again.Refresh));
        Assert.Equal("admin_revoke", await host.Text($"SELECT revoke_reason FROM {Sessions} WHERE id = @s::uuid", ("s", Id(again.Sid))));
        Assert.Equal(HttpStatusCode.OK, (await browser.Json(HttpMethod.Get, "api/identity/me")).Status);
    }

    [Theory]
    [InlineData("password")]
    [InlineData("reset")]
    [InlineData("disable")]
    [InlineData("member")]
    [InlineData("tenant")]
    [InlineData("revoke_all")]
    [InlineData("admin_revoke_all")]
    public async Task 全部下线这一类照旧覆盖桌面端_它那份会话被吊销_刷新失败(string change)
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, person, _, tenant, member) = await SignedIn(host);
        var desktop = await DesktopSignIn(browser);
        switch (change)
        {
            case "password":
                using (var current = Proof(Password)) using (var next = Proof("Changed-Pass-2")) await host.Accounts.ChangePasswordAsync(person, new PasswordChange(current, next), Ct);
                break;
            case "reset":
                using (var reset = Proof("Reset-By-Ops-1")) await host.Accounts.ResetPasswordAsync(person, new PasswordReset(reset, "ops_reset") { RequireChange = false }, Ct);
                break;
            case "disable":
                await host.Accounts.SetPersonStatusAsync(person, AccountStatuses.Disabled, "ops", Ct);
                break;
            case "member":
                using (host.Tenant.BeginScope(tenant.Id)) await host.Accounts.SetMembershipStatusAsync(member, AccountStatuses.Disabled, "ops", Ct);
                break;
            case "tenant":
                // 租户冻结：tenant.suspended.v1 的处理器吊销该租户的全部会话。
                host.Tenants.SetStatus(tenant.Id, TenantStatus.Suspended);
                await new TenantSuspendedSessionHandler(host.Services).HandleAsync(new TenantSuspended(tenant.Id, TenantStatus.Active), default!, Ct);
                break;
            case "revoke_all":
                Assert.Equal(HttpStatusCode.OK, (await browser.Json(HttpMethod.Post, $"api/identity/persons/{Id(person)}:revoke-all")).Status);
                break;
            case "admin_revoke_all":
                var (admin, adminPhone) = await CreatePerson(host, "管理员");
                await Join(host, tenant, admin.Id, admin: true);
                var adminBrowser = host.NewBrowser();
                Assert.Equal("authenticated", (await adminBrowser.Login(adminPhone, Password, "web", tenant.Id)).Body.GetProperty("status").GetString());
                Assert.Equal(HttpStatusCode.OK, (await adminBrowser.Json(HttpMethod.Post, $"api/identity/persons/{Id(person)}:revoke-all")).Status);
                break;
        }
        Assert.Equal(HttpStatusCode.BadRequest, await Refresh(browser, Desktop, desktop.Refresh));
        Assert.Equal("0", await host.Text($"SELECT count(*) FROM {Sessions} WHERE person_id = @p::uuid AND revoked_at IS NULL", ("p", Id(person))));
        Assert.Equal("1", await host.Text($"SELECT count(*) FROM {Sessions} WHERE id = @s::uuid AND revoked_at IS NOT NULL", ("s", Id(desktop.Sid))));
    }

    [Theory]
    [InlineData("identifier", "identity_changed")]
    [InlineData("password", null)]
    [InlineData("disable", null)]
    [InlineData("browser_logout", "session_invalid")]
    [InlineData("browser_revoked", "session_invalid")]
    public async Task 批准以后换码以前_身份修订变了或浏览器会话没了_换码被拒_不留会话(string change, string? reason)
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, person, phone, _, _) = await SignedIn(host);
        var cookie = await CookieSession(browser);
        var request = NewRequest();
        var code = await Approved(browser, request);
        switch (change)
        {
            case "identifier":
                // 换手机号：身份修订递增，会话不吊销——浏览器那份会话还有效，拒绝靠的是行锁里比对批准时依据的修订。
                await host.Accounts.ReplaceIdentifierAsync(person, IdentifierKind.Phone, phone, new IdentifierInput(IdentifierKind.Phone, NextPhone(), true), Ct);
                Assert.Equal("1", await host.Text($"SELECT count(*) FROM {Sessions} WHERE id = @s::uuid AND revoked_at IS NULL", ("s", Id(cookie))));
                break;
            case "password":
                using (var current = Proof(Password)) using (var next = Proof("Changed-Pass-2")) await host.Accounts.ChangePasswordAsync(person, new PasswordChange(current, next), Ct);
                break;
            case "disable":
                await host.Accounts.SetPersonStatusAsync(person, AccountStatuses.Disabled, "ops", Ct);
                break;
            case "browser_logout":
                Assert.Equal(HttpStatusCode.Redirect, await Logout(host, browser, idToken: null));
                break;
            case "browser_revoked":
                await host.Service.RevokeSessionsAsync(new SessionRevocation(person, cookie, "forced", "ops"), Ct);
                break;
        }
        var refused = await Token(browser, new() { ["grant_type"] = "authorization_code", ["client_id"] = Desktop, ["code"] = code, ["redirect_uri"] = request.Redirect, ["code_verifier"] = request.Verifier });
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_grant"), (refused.Status, refused.Body.TryGetProperty("error", out var error) ? error.GetString() : null));
        Assert.False(refused.Body.TryGetProperty("access_token", out _));
        // 没有留下桌面端的会话，也没有登录事件；拒绝留一条审计（原因看是哪一道拦下的）。
        Assert.Equal("0", await host.Text($"SELECT count(*) FROM {Sessions} WHERE person_id = @p::uuid AND origin_session_id IS NOT NULL", ("p", Id(person))));
        Assert.Equal("0", await host.Text("SELECT count(*) FROM plugin_qian_identity.login_audits WHERE person_id = @p::uuid AND stage = 'client_session' AND outcome = 'success'", ("p", Id(person))));
        if (reason is not null)
            Assert.Equal("1", await host.Text("SELECT count(*) FROM plugin_qian_identity.login_audits WHERE person_id = @p::uuid AND stage = 'client_session' AND outcome = 'failure' AND reason = @r AND client_id = @c",
                ("p", Id(person)), ("r", reason), ("c", Desktop)));
    }

    [Fact]
    public async Task 换码带错PKCE校验串或换了回调_协议库先拒绝_不建会话_不留审计()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, person, _, _, _) = await SignedIn(host);
        var request = NewRequest();
        var code = await Approved(browser, request);
        // 别的程序拿到了授权码，没有这次请求的 PKCE 校验串，或者换一个回调：协议库在到达令牌端点的应用逻辑以前就拒绝，会话没有建。
        foreach (var form in new[]
        {
            new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["client_id"] = Desktop, ["code"] = code, ["redirect_uri"] = request.Redirect, ["code_verifier"] = NewRequest().Verifier },
            new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["client_id"] = Desktop, ["code"] = code, ["redirect_uri"] = NewRequest().Redirect, ["code_verifier"] = request.Verifier },
            new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["client_id"] = Desktop, ["code"] = code, ["redirect_uri"] = request.Redirect }
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await Token(browser, form)).Status);
        Assert.Equal("0", await host.Text($"SELECT count(*) FROM {Sessions} WHERE person_id = @p::uuid AND origin_session_id IS NOT NULL", ("p", Id(person))));
        Assert.Equal("0", await host.Text("SELECT count(*) FROM plugin_qian_identity.login_audits WHERE person_id = @p::uuid AND stage = 'client_session'", ("p", Id(person))));
    }

    [Fact]
    public async Task 授权码重放_不多建会话_协议库整族吊销令牌以后这份会话随对账结束_不留孤儿()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, person, _, _, _) = await SignedIn(host);
        await StopProcessor(host);
        var request = NewRequest();
        var code = await Approved(browser, request);
        var form = () => new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["client_id"] = Desktop, ["code"] = code, ["redirect_uri"] = request.Redirect, ["code_verifier"] = request.Verifier };
        var signed = Signed.From(await Token(browser, form()));
        // 同一个授权码再用一次：被拒，协议库把这次授权连同已签出的令牌整族吊销；会话没有多出来。
        Assert.Equal(HttpStatusCode.BadRequest, (await Token(browser, form())).Status);
        Assert.Equal("1", await host.Text($"SELECT count(*) FROM {Sessions} WHERE person_id = @p::uuid AND origin_session_id IS NOT NULL", ("p", Id(person))));
        Assert.Equal(HttpStatusCode.BadRequest, await Refresh(browser, Desktop, signed.Refresh));
        // 这次授权名下的令牌已经整族吊销，这份会话没有任何令牌可用：对账把它结束（原因 grant_revoked），不在会话列表里留一条用不了的会话。
        // 刚建立不到一分钟的会话对账不碰（换码建好会话到令牌入库之间有一小段时间）。
        await host.Service.Sessions.ReconcileTenantsAsync(Ct);
        Assert.Equal("1", await host.Text($"SELECT count(*) FROM {Sessions} WHERE id = @s::uuid AND revoked_at IS NULL", ("s", Id(signed.Sid))));
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.Service.Sessions.ReconcileTenantsAsync(Ct);
        Assert.Equal("grant_revoked|service:qian.identity", await host.Text($"SELECT revoke_reason || '|' || revoked_by FROM {Sessions} WHERE id = @s::uuid", ("s", Id(signed.Sid))));
        Assert.Equal("1", await host.Text($"SELECT count(*) FROM {Sessions} WHERE person_id = @p::uuid AND revoked_at IS NULL", ("p", Id(person))));
        // 对账只动没有令牌可用的那一份：再登录一次并刷新过几轮，新的会话不受影响。
        var again = await DesktopSignIn(browser);
        var rotated = await Refreshed(browser, Desktop, again.Refresh);
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.Service.Sessions.ReconcileTenantsAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, await Refresh(browser, Desktop, rotated.Body.GetProperty("refresh_token").GetString()!));
        Assert.Equal("1", await host.Text($"SELECT count(*) FROM {Sessions} WHERE id = @s::uuid AND revoked_at IS NULL", ("s", Id(again.Sid))));
    }

    [Fact]
    public async Task 并发换码_同一个授权码同时来八次_至多建一份会话_至多一个拿到令牌_对账以后没有孤儿()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, person, _, _, _) = await SignedIn(host);
        await StopProcessor(host);
        for (var round = 0; round < 3; round++)
        {
            var request = NewRequest();
            var code = await Approved(browser, request);
            var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Token(browser, new()
            { ["grant_type"] = "authorization_code", ["client_id"] = Desktop, ["code"] = code, ["redirect_uri"] = request.Redirect, ["code_verifier"] = request.Verifier })));
            var winners = responses.Where(response => response.Status == HttpStatusCode.OK).ToArray();
            Assert.InRange(winners.Length, 0, 1);
            Assert.All(responses.Except(winners), response => Assert.Equal(HttpStatusCode.BadRequest, response.Status));
            // 这一轮至多多出一份桌面端的会话。
            Assert.InRange(int.Parse(await host.Text($"SELECT count(*) FROM {Sessions} WHERE person_id = @p::uuid AND origin_session_id IS NOT NULL AND revoked_at IS NULL", ("p", Id(person))), System.Globalization.CultureInfo.InvariantCulture), 0, 1);
            // 落败的请求里若有在授权码已兑换之后才到的，协议库按重放处理、把这次授权名下的令牌整族吊销；对账以后，会话在不在与它还有没有令牌可用一致。
            host.Clock.Advance(TimeSpan.FromMinutes(2));
            await host.Service.Sessions.ReconcileTenantsAsync(Ct);
            Assert.Equal("0", await host.Text($"""
                SELECT count(*) FROM {Sessions} s WHERE s.person_id = @p::uuid AND s.origin_session_id IS NOT NULL AND s.revoked_at IS NULL
                  AND NOT EXISTS (SELECT 1 FROM plugin_qian_identity.open_iddict_tokens t WHERE t.authorization_id = s.authorization_id
                    AND t.type IN (@access, @refresh) AND t.status = 'valid' AND (t.expiration_date IS NULL OR t.expiration_date > @now))
                """, ("p", Id(person)), ("access", TokenTypeIdentifiers.AccessToken), ("refresh", TokenTypeIdentifiers.RefreshToken), ("now", host.Clock.GetUtcNow())));
            if (winners.Length == 1)
            {
                var signed = Signed.From(winners[0]);
                // 这一轮至多签发一枚刷新令牌。会话可能因有效的访问令牌而保留，刷新另核它自己的状态。
                var canRefresh = await host.Text($"""
                    SELECT count(*) FROM {Sessions} s JOIN plugin_qian_identity.open_iddict_tokens t ON t.authorization_id = s.authorization_id
                    JOIN plugin_qian_identity.open_iddict_authorizations a ON a.id = s.authorization_id
                    WHERE s.id = @s::uuid AND s.revoked_at IS NULL AND a.status = 'valid' AND t.type = @type AND t.status = 'valid'
                      AND (t.expiration_date IS NULL OR t.expiration_date > @now)
                    """, ("s", Id(signed.Sid)), ("type", TokenTypeIdentifiers.RefreshToken), ("now", host.Clock.GetUtcNow()));
                Assert.Equal(canRefresh == "1" ? HttpStatusCode.OK : HttpStatusCode.BadRequest, await Refresh(browser, Desktop, signed.Refresh));
            }
            // 收拾这一轮：下一轮从只有浏览器会话开始。
            await host.Exec($"UPDATE {Sessions} SET revoked_at = now(), revoke_reason = 'test', revocation_processed_at = now() WHERE person_id = @p::uuid AND origin_session_id IS NOT NULL AND revoked_at IS NULL", ("p", Id(person)));
        }
    }

    [Fact]
    public async Task 对账回收只有身份令牌的会话并保留还有访问令牌的会话()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, _, _, _, _) = await SignedIn(host);
        await StopProcessor(host);
        var first = await DesktopSignIn(browser);
        var second = await DesktopSignIn(browser);
        await host.Exec($"""
            UPDATE plugin_qian_identity.open_iddict_tokens t SET status = 'revoked' FROM {Sessions} s
            WHERE s.authorization_id = t.authorization_id AND
              ((s.id = @first::uuid AND t.type <> @identity) OR (s.id = @second::uuid AND t.type <> @access))
            """, ("first", Id(first.Sid)), ("second", Id(second.Sid)), ("identity", TokenTypeIdentifiers.IdentityToken), ("access", TokenTypeIdentifiers.AccessToken));
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.Service.Sessions.ReconcileTenantsAsync(Ct);
        Assert.Equal("grant_revoked", await host.Text($"SELECT revoke_reason FROM {Sessions} WHERE id = @s::uuid", ("s", Id(first.Sid))));
        Assert.Equal("1", await host.Text($"SELECT count(*) FROM {Sessions} WHERE id = @s::uuid AND revoked_at IS NULL", ("s", Id(second.Sid))));
        var now = host.Clock.GetUtcNow();
        await host.Exec($"""
            UPDATE plugin_qian_identity.open_iddict_tokens t SET expiration_date = @now
              FROM {Sessions} s WHERE s.id = @s::uuid AND t.authorization_id = s.authorization_id AND t.type = @access;
            UPDATE plugin_qian_identity.open_iddict_tokens t SET status = 'redeemed', redemption_date = @now
              FROM {Sessions} s WHERE s.id = @s::uuid AND t.authorization_id = s.authorization_id AND t.type = @refresh
            """, ("s", Id(second.Sid)), ("now", now), ("access", TokenTypeIdentifiers.AccessToken), ("refresh", TokenTypeIdentifiers.RefreshToken));
        await host.Service.Sessions.ReconcileTenantsAsync(Ct);
        Assert.Equal("1", await host.Text($"SELECT count(*) FROM {Sessions} WHERE id = @s::uuid AND revoked_at IS NULL", ("s", Id(second.Sid))));
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.Service.Sessions.ReconcileTenantsAsync(Ct);
        Assert.Equal("grant_revoked", await host.Text($"SELECT revoke_reason FROM {Sessions} WHERE id = @s::uuid", ("s", Id(second.Sid))));
    }

    [Fact]
    public async Task 并发_换码与全部下线同时发生_要么换码被拒_要么新建的会话也被吊销_不会漏下一份()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, person, _, _, _) = await SignedIn(host);
        var request = NewRequest();
        var code = await Approved(browser, request);
        // 换码走到「写入桌面端会话」这一步时停住（此时已锁住 Person、确认过浏览器会话有效），这时本人发起全部下线。
        var hold = host.Gate.Arm(StatementGate.SessionInsert);
        var exchange = Token(browser, new() { ["grant_type"] = "authorization_code", ["client_id"] = Desktop, ["code"] = code, ["redirect_uri"] = request.Redirect, ["code_verifier"] = request.Verifier });
        await hold.Reached.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        var revokeAll = browser.Json(HttpMethod.Post, $"api/identity/persons/{Id(person)}:revoke-all");
        // 全部下线先锁 Person：它排在换码的事务后面，放行以前完不成。
        await Task.Delay(500, Ct);
        Assert.False(revokeAll.IsCompleted);
        hold.Release();
        var exchanged = await exchange;
        Assert.Equal(HttpStatusCode.OK, (await revokeAll).Status);
        // 换码先提交，全部下线随后看得到新建的那一份：浏览器会话与桌面端会话都被吊销，刚换到的刷新令牌用不了。
        Assert.Equal("0", await host.Text($"SELECT count(*) FROM {Sessions} WHERE person_id = @p::uuid AND revoked_at IS NULL", ("p", Id(person))));
        if (exchanged.Status == HttpStatusCode.OK)
            Assert.Equal(HttpStatusCode.BadRequest, await Refresh(browser, Desktop, exchanged.Body.GetProperty("refresh_token").GetString()!));
    }

    [Fact]
    public async Task 单端模式_桌面端登录不挤掉批准它的浏览器会话_第二台电脑的桌面端登录挤掉第一台()
    {
        await using var host = await AccountsHost.Start(postgres, new IdentityAccountOptions { Session = new SessionPolicy { SingleSessionPerDeviceType = true } }, clients: [DesktopClient()]);
        var tenant = host.Tenants.Add("acme");
        var (person, phone) = await CreatePerson(host);
        await Join(host, tenant, person.Id);

        // 第一台电脑：浏览器经网关登录（端类型 pc），再登录桌面端（端类型 desktop）。两份都在。
        var first = host.NewBrowser();
        Assert.Equal("authenticated", (await first.Login(phone, Password, "web", tenant.Id)).Body.GetProperty("status").GetString());
        var firstCookie = await CookieSession(first);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var firstDesktop = await DesktopSignIn(first);
        Assert.Empty(await RevokedSessions(host, person.Id));

        // 第二台电脑：浏览器登录挤掉第一台的浏览器会话（都是 pc，单端模式本来的规则）；桌面端登录挤掉第一台的桌面端会话，不动第二台的浏览器会话。
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var second = host.NewBrowser();
        Assert.Equal("authenticated", (await second.Login(phone, Password, "web", tenant.Id)).Body.GetProperty("status").GetString());
        var secondCookie = await CookieSession(second);
        Assert.Equal(new[] { firstCookie }, await RevokedSessions(host, person.Id));
        var firstRotated = await Refreshed(first, Desktop, firstDesktop.Refresh);
        Assert.Equal(HttpStatusCode.OK, firstRotated.Status);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var secondDesktop = await DesktopSignIn(second);
        Assert.Equal("single_device", await host.Text($"SELECT revoke_reason FROM {Sessions} WHERE id = @s::uuid", ("s", Id(firstDesktop.Sid))));
        Assert.Equal(new[] { secondCookie, secondDesktop.Sid }.Order(), (await host.Service.ListSessionsAsync(person.Id, Ct)).Select(s => s.Id).Order());
        Assert.Equal(HttpStatusCode.BadRequest, await Refresh(first, Desktop, firstRotated.Body.GetProperty("refresh_token").GetString()!));
        Assert.Equal(HttpStatusCode.OK, await Refresh(second, Desktop, secondDesktop.Refresh));
        Assert.Equal(HttpStatusCode.OK, (await second.Json(HttpMethod.Get, "api/identity/me")).Status);
    }

    [Fact]
    public async Task 单端模式_浏览器那次登录由桌面端发起_两份会话同一个端类型_批准它的那份浏览器会话不被这次登录挤掉()
    {
        await using var host = await AccountsHost.Start(postgres, new IdentityAccountOptions { Session = new SessionPolicy { SingleSessionPerDeviceType = true } }, clients: [DesktopClient()]);
        // 由桌面端发起的登录：登录页带的 client_id 是桌面端，浏览器会话的端类型取它登记的 desktop，与桌面端自己那份相同。
        var (browser, person, _, _, _) = await SignedIn(host);
        var cookie = await CookieSession(browser);
        Assert.Equal("desktop", await host.Text($"SELECT device_type FROM {Sessions} WHERE id = @s::uuid", ("s", Id(cookie))));
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var desktop = await DesktopSignIn(browser);
        Assert.Empty(await RevokedSessions(host, person));
        Assert.Equal(HttpStatusCode.OK, (await browser.Json(HttpMethod.Get, "api/identity/me")).Status);
        // 同一个浏览器里再登录一次桌面端（比如桌面端重装）：先前那份桌面端会话被挤掉，浏览器会话仍在。
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var again = await DesktopSignIn(browser);
        Assert.Equal(new[] { desktop.Sid }, await RevokedSessions(host, person));
        Assert.Equal("single_device", await host.Text($"SELECT revoke_reason FROM {Sessions} WHERE id = @s::uuid", ("s", Id(desktop.Sid))));
        Assert.Equal(HttpStatusCode.OK, await Refresh(browser, Desktop, again.Refresh));
        Assert.Equal(HttpStatusCode.OK, (await browser.Json(HttpMethod.Get, "api/identity/me")).Status);
    }

    [Fact]
    public async Task 并发上限_桌面端这份算一个名额_名额不够时挤掉最早的_挤掉的是批准它的浏览器会话时桌面端照常可用()
    {
        // 上限 2：浏览器一份、桌面端一份，正好，谁也不挤。
        await using (var roomy = await AccountsHost.Start(postgres, new IdentityAccountOptions { Session = new SessionPolicy { MaxConcurrentSessions = 2 } }, clients: [DesktopClient()]))
        {
            var (browser, person, phone, _, _) = await SignedIn(roomy);
            roomy.Clock.Advance(TimeSpan.FromSeconds(1));
            var desktop = await DesktopSignIn(browser);
            Assert.Empty(await RevokedSessions(roomy, person));
            // 第三份（另一个浏览器再登录）挤掉最早的那份，也就是第一个浏览器会话；桌面端那份不受影响。
            roomy.Clock.Advance(TimeSpan.FromSeconds(1));
            var cookie = await CookieSession(browser);
            Assert.Equal("authenticated", (await roomy.NewBrowser().Login(phone, Password, "web")).Body.GetProperty("status").GetString());
            Assert.Equal(new[] { cookie }, await RevokedSessions(roomy, person));
            await Processed(roomy, cookie);
            Assert.Equal(HttpStatusCode.OK, await Refresh(browser, Desktop, desktop.Refresh));
        }

        // 上限 1：桌面端这份会话建立时，最早的会话就是刚用来批准它的那份浏览器会话，被挤掉（原因 concurrency_limit）。
        // 结果自洽：桌面端的会话有效、令牌可刷新，授权记录挂在它自己这份会话上，不随浏览器会话的吊销收尾而失效；浏览器这边已下线。
        await using var tight = await AccountsHost.Start(postgres, new IdentityAccountOptions { Session = new SessionPolicy { MaxConcurrentSessions = 1 } }, clients: [DesktopClient()]);
        {
            var (browser, person, _, _, _) = await SignedIn(tight);
            var cookie = await CookieSession(browser);
            tight.Clock.Advance(TimeSpan.FromSeconds(1));
            var desktop = await DesktopSignIn(browser);
            Assert.Equal(new[] { cookie }, await RevokedSessions(tight, person));
            Assert.Equal("concurrency_limit", await tight.Text($"SELECT revoke_reason FROM {Sessions} WHERE id = @s::uuid", ("s", Id(cookie))));
            Assert.Equal(new[] { desktop.Sid }, (await tight.Service.ListSessionsAsync(person, Ct)).Select(s => s.Id));
            Assert.Equal(HttpStatusCode.Unauthorized, (await browser.Json(HttpMethod.Get, "api/identity/me")).Status);
            await Processed(tight, cookie);
            var refreshed = await Refreshed(browser, Desktop, desktop.Refresh);
            Assert.True(refreshed.Status == HttpStatusCode.OK, refreshed.Body.ToString());
            Assert.Equal("valid", await tight.Text($"SELECT a.status FROM plugin_qian_identity.open_iddict_authorizations a JOIN {Sessions} s ON s.authorization_id = a.id WHERE s.id = @s::uuid", ("s", Id(desktop.Sid))));
        }
    }

    [Fact]
    public async Task 升级前签出的令牌与授权码_挂在浏览器会话上_照旧能换码与刷新_吊销它不结束浏览器会话_浏览器退出时照旧一起失效()
    {
        var registration = DesktopClient();
        await using var host = await AccountsHost.Start(postgres, clients: [registration]);
        var (browser, person, _, _, _) = await SignedIn(host);
        var cookie = await CookieSession(browser);

        // 造升级前的授权：那时的授权端点不分客户端类型，授权记录与令牌都挂在浏览器的账号会话上。
        // 这里在签发的那一刻把登记暂时当成机密客户端来走同一条旧路径（数据库里它仍是公开客户端，换码不带密钥）。
        async Task<(Request Request, string Code)> LegacyCode()
        {
            var request = NewRequest();
            registration.Application.ClientType = ClientTypes.Confidential;
            try
            {
                using var response = await browser.Http.GetAsync(request.Url, Ct);
                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
                return (request, QueryHelpers.ParseQuery(new Uri(response.Headers.Location!.OriginalString).Query)["code"].ToString());
            }
            finally { registration.Application.ClientType = ClientTypes.Public; }
        }

        // 升级前签出的授权码，升级后才换码：照旧挂在浏览器会话上，不建新的会话。
        var (legacyRequest, legacyCode) = await LegacyCode();
        var legacy = await Exchanged(browser, legacyRequest, legacyCode);
        Assert.Equal(cookie, legacy.Sid);
        Assert.Equal("1", await host.Text($"SELECT count(*) FROM {Sessions} WHERE person_id = @p::uuid", ("p", Id(person))));
        // 照旧能刷新，sid 仍是浏览器会话。
        var rotated = await Refreshed(browser, Desktop, legacy.Refresh);
        Assert.True(rotated.Status == HttpStatusCode.OK, rotated.Body.ToString());
        Assert.Equal(Id(cookie), new JsonWebToken(rotated.Body.GetProperty("access_token").GetString()).GetClaim("sid").Value);
        // 吊销这枚旧的刷新令牌：只吊销令牌本身，不结束浏览器会话（它不是桌面端自己的会话）。
        Assert.Equal(HttpStatusCode.OK, await Revoke(browser, Desktop, rotated.Body.GetProperty("refresh_token").GetString()!));
        Assert.Equal("1", await host.Text($"SELECT count(*) FROM {Sessions} WHERE id = @s::uuid AND revoked_at IS NULL", ("s", Id(cookie))));
        Assert.Equal(HttpStatusCode.OK, (await browser.Json(HttpMethod.Get, "api/identity/me")).Status);

        // 另一枚旧令牌：浏览器退出时照旧跟着失效（旧的方式一直工作到它结束）；升级后新登录的桌面端不受这次退出影响。
        var (otherRequest, otherCode) = await LegacyCode();
        var other = await Exchanged(browser, otherRequest, otherCode);
        Assert.Equal(cookie, other.Sid);
        var modern = await DesktopSignIn(browser);
        Assert.NotEqual(cookie, modern.Sid);
        Assert.Equal(HttpStatusCode.Redirect, await Logout(host, browser, idToken: null));
        Assert.Equal(HttpStatusCode.BadRequest, await Refresh(browser, Desktop, other.Refresh));
        Assert.Equal(HttpStatusCode.OK, await Refresh(browser, Desktop, modern.Refresh));
    }

    [Fact]
    public async Task 迁移在已有数据上直接跑_旧的会话行照旧是浏览器会话_新加的两列为空()
    {
        using var context = new IdentityDesignTimeFactory().CreateDbContext([]);
        var migrator = context.GetService<IMigrator>();
        const string previous = "20261201031414_ConsentRequests";
        await using var db = new NpgsqlConnection(postgres.ConnectionString); await db.OpenAsync(Ct);
        async Task Run(string sql) { await using var command = new NpgsqlCommand(sql, db); await command.ExecuteNonQueryAsync(Ct); }
        async Task<string> Scalar(string sql) { await using var command = new NpgsqlCommand(sql, db); return Convert.ToString(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture) ?? ""; }
        // 库停在上一个迁移，里面已有一个人和他的两份会话（一份有效、一份已吊销）。
        await Run("DROP SCHEMA IF EXISTS plugin_qian_identity CASCADE;" + migrator.GenerateScript(null, previous));
        var person = Guid.CreateVersion7(); var live = Guid.NewGuid(); var gone = Guid.NewGuid();
        await Run($"""
            INSERT INTO plugin_qian_identity.persons (id, display_name, status, platform_access, must_change_password, failed_attempts, identity_revision, tenant_ids, created_at)
            VALUES ('{person:D}', '旧数据', 'active', false, false, 0, 0, ARRAY[]::text[], now());
            INSERT INTO {Sessions} (id, person_id, client_id, device_type, amr, identity_revision, created_at, authenticated_at, last_seen_at, absolute_expires_at, revoked_at, revoke_reason)
            VALUES ('{live:D}', '{person:D}', 'desktop', 'pc', ARRAY['pwd'], 0, now(), now(), now(), now() + interval '30 days', NULL, NULL),
                   ('{gone:D}', '{person:D}', 'web', 'pc', ARRAY['pwd'], 0, now(), now(), now(), now() + interval '30 days', now(), 'logout');
            """);
        // 跑到最新：不需要回填，也不改已有的行。
        await Run(migrator.GenerateScript(previous, null));
        Assert.Equal("2", await Scalar($"SELECT count(*) FROM {Sessions} WHERE person_id = '{person:D}' AND origin_session_id IS NULL AND authorization_id IS NULL"));
        Assert.Equal("1", await Scalar($"SELECT count(*) FROM {Sessions} WHERE person_id = '{person:D}' AND revoked_at IS NULL"));
        Assert.Equal("authorization_id:character varying:YES,origin_session_id:uuid:YES", await Scalar("""
            SELECT string_agg(column_name || ':' || data_type || ':' || is_nullable, ',' ORDER BY column_name) FROM information_schema.columns
            WHERE table_schema = 'plugin_qian_identity' AND table_name = 'sessions' AND column_name IN ('origin_session_id', 'authorization_id')
            """));
    }

    // ---- 辅助 ----

    // 一个租户成员经账号接口登录，浏览器拿到账号 Cookie。client 缺省是桌面端（由桌面端发起的登录）；传 web 则是经网关登录的浏览器。
    private static async Task<(AccountsHost.Browser Browser, Guid Person, string Phone, TenantDescriptor Tenant, Guid Member)> SignedIn(AccountsHost.Running host, string client = Desktop)
    {
        var tenant = host.Tenants.Add("desk-" + Guid.NewGuid().ToString("N")[..8]);
        var (person, phone) = await CreatePerson(host);
        var member = await Join(host, tenant, person.Id);
        var browser = host.NewBrowser();
        Assert.Equal("authenticated", (await browser.Login(phone, Password, client)).Body.GetProperty("status").GetString());
        return (browser, person.Id, phone, tenant, member.Id);
    }

    // 吊销的旁路处理完成（协议授权族已按该会话收尾）：之后还能刷新的，才说明没有被这次吊销连带。
    private static Task Processed(AccountsHost.Running host, Guid session) =>
        Eventually(async () => await host.Text($"SELECT count(*) FROM {Sessions} WHERE id = @s::uuid AND revocation_processed_at IS NOT NULL", ("s", Id(session))) == "1", Settle, "吊销的旁路处理");

    private static int Port() => Random.Shared.Next(49152, 65535);

    private sealed record Request(string Redirect, string Verifier, string State, string Nonce)
    {
        internal string Url => QueryHelpers.AddQueryString("connect/authorize", new Dictionary<string, string?>
        {
            ["client_id"] = Desktop,
            ["redirect_uri"] = Redirect,
            ["response_type"] = "code",
            ["scope"] = "openid offline_access qian.api",
            ["state"] = State,
            ["nonce"] = Nonce,
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)))
        });
    }

    private static Request NewRequest() => new($"http://127.0.0.1:{Port()}/callback", Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(48)),
        Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(24)), Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(24)));

    // 回到授权地址：签发授权码到这次请求的回调上。
    private static async Task<string> Issued(AccountsHost.Browser browser, string returnUrl, Request request)
    {
        using var response = await browser.Http.GetAsync(returnUrl, Ct);
        var location = response.Headers.Location?.OriginalString ?? "";
        Assert.True(response.StatusCode == HttpStatusCode.Redirect && location.StartsWith(request.Redirect + "?", StringComparison.Ordinal), (int)response.StatusCode + " " + location);
        var query = QueryHelpers.ParseQuery(new Uri(location).Query);
        Assert.True(query.ContainsKey("code"), location);
        return query["code"].ToString();
    }

    // 发起授权、替用户点「允许」、拿到授权码（还没换成令牌）。
    private static async Task<string> Approved(AccountsHost.Browser browser, Request request)
    {
        using var response = await browser.Authorize(request.Url);
        var location = response.Headers.Location?.OriginalString ?? "";
        Assert.True(response.StatusCode == HttpStatusCode.Redirect && location.StartsWith(request.Redirect + "?", StringComparison.Ordinal), (int)response.StatusCode + " " + location);
        return QueryHelpers.ParseQuery(new Uri(location).Query)["code"].ToString();
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Token(AccountsHost.Browser browser, Dictionary<string, string> form)
    {
        using var response = await browser.Http.PostAsync("connect/token", new FormUrlEncodedContent(form), Ct);
        return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone());
    }

    private sealed record Signed(Guid Sid, string Access, string Refresh, string IdToken)
    {
        internal static Signed From((HttpStatusCode Status, JsonElement Body) response)
        {
            Assert.True(response.Status == HttpStatusCode.OK, response.Body.ToString());
            var access = response.Body.GetProperty("access_token").GetString()!;
            return new(Guid.ParseExact(new JsonWebToken(access).GetClaim("sid").Value, "D"), access, response.Body.GetProperty("refresh_token").GetString()!, response.Body.GetProperty("id_token").GetString()!);
        }
    }

    private static async Task<Signed> Exchanged(AccountsHost.Browser browser, Request request, string code) => Signed.From(await Token(browser, new()
    { ["grant_type"] = "authorization_code", ["client_id"] = Desktop, ["code"] = code, ["redirect_uri"] = request.Redirect, ["code_verifier"] = request.Verifier }));

    // 桌面端走完一次登录：授权、确认、换码。
    private static async Task<Signed> DesktopSignIn(AccountsHost.Browser browser)
    {
        var request = NewRequest();
        return await Exchanged(browser, request, await Approved(browser, request));
    }

    // 机密客户端 web 在这个浏览器会话上走完授权码流程。
    private static async Task<Signed> WebTokens(AccountsHost.Running host, AccountsHost.Browser browser)
    {
        var code = (await browser.Code("web"))!.Value;
        using var response = await browser.Grant("web", new() { ["grant_type"] = "authorization_code", ["code"] = code.Code, ["redirect_uri"] = host.Redirect, ["code_verifier"] = code.Verifier });
        return Signed.From((response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone()));
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Refreshed(AccountsHost.Browser browser, string client, string refresh)
    {
        using var response = await browser.Grant(client, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh });
        return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone());
    }

    // 客户端吊销自己的令牌（RFC 7009）：机密客户端带密钥，公开客户端只带 client_id。
    private static async Task<HttpStatusCode> Revoke(AccountsHost.Browser browser, string client, string token, string? secret = null)
    {
        var form = new Dictionary<string, string> { ["token"] = token, ["token_type_hint"] = "refresh_token", ["client_id"] = client };
        if (secret is not null) form["client_secret"] = secret;
        using var response = await browser.Http.PostAsync("connect/revocation", new FormUrlEncodedContent(form), Ct);
        return response.StatusCode;
    }
}
