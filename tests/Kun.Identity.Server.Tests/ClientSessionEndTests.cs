using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using static Kun.Identity.Server.Tests.AccountSupport;
using static Kun.Identity.Server.Tests.SessionSupport;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Kun.Identity.Server.Tests;

// 带密钥的客户端不靠浏览器结束账号会话（S1-IDP-046）：POST /connect/session/end，表单带 sub 与 sid，客户端用密钥认证。
// 真实的协议面、内置账号模型与 PostgreSQL。两个机密客户端共用同一次登录：web（登记了后通道登出地址）与 console（没有登记），
// 另有公开客户端 mobile 与只开客户端凭据的 machine。调用方是一个不带任何 Cookie 的 HTTP 客户端——这条路不经过浏览器。
public sealed partial class ClientSessionEndTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Console = "console", ConsoleRedirect = "https://console.example.org/callback";

    private static (IdentityClientRegistration Registration, string Secret) ConsoleClient()
    {
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var descriptor = new OpenIddictApplicationDescriptor { ClientId = Console, ClientSecret = secret, ClientType = ClientTypes.Confidential, ConsentType = ConsentTypes.Implicit };
        descriptor.RedirectUris.Add(new Uri(ConsoleRedirect));
        descriptor.Permissions.UnionWith([Permissions.Endpoints.Authorization, Permissions.Endpoints.Token, Permissions.Endpoints.EndSession, Permissions.Endpoints.Revocation,
            Permissions.GrantTypes.AuthorizationCode, Permissions.GrantTypes.RefreshToken, Permissions.ResponseTypes.Code, Permissions.Prefixes.Scope + "qian.api"]);
        return (new IdentityClientRegistration { Application = descriptor, Resources = [AccountsHost.Resource] }, secret);
    }

    private sealed record Held(string Subject, string SessionId, string RefreshToken);

    // console 沿用浏览器里已有的账号 Cookie 走一遍授权码流程（同一个账号会话下的第二个客户端），拿到自己的令牌。
    private static async Task<Held> ConsoleTokens(AccountsHost.Browser browser, string secret)
    {
        var verifier = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(48));
        using var authorized = await browser.Authorize(QueryHelpers.AddQueryString("connect/authorize", new Dictionary<string, string?>
        {
            ["client_id"] = Console,
            ["redirect_uri"] = ConsoleRedirect,
            ["response_type"] = "code",
            ["scope"] = "openid offline_access qian.api",
            ["nonce"] = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(24)),
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
        }));
        Assert.Equal(HttpStatusCode.Redirect, authorized.StatusCode);
        var code = QueryHelpers.ParseQuery(authorized.Headers.Location!.Query)["code"].ToString();
        using var exchanged = await browser.Http.PostAsync("connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = ConsoleRedirect,
            ["code_verifier"] = verifier,
            ["client_id"] = Console,
            ["client_secret"] = secret
        }), Ct);
        var body = await exchanged.Content.ReadAsStringAsync(Ct);
        Assert.True(exchanged.StatusCode == HttpStatusCode.OK, body);
        using var json = JsonDocument.Parse(body);
        var access = new JsonWebToken(json.RootElement.GetProperty("access_token").GetString());
        return new Held(access.Subject, access.GetClaim("sid").Value, json.RootElement.GetProperty("refresh_token").GetString()!);
    }

    private static async Task<HttpStatusCode> ConsoleRefresh(AccountsHost.Browser browser, string secret, string refreshToken)
    {
        using var response = await browser.Http.PostAsync("connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken, ["client_id"] = Console, ["client_secret"] = secret }), Ct);
        return response.StatusCode;
    }

    private static AuthenticationHeaderValue Basic(string client, string secret) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(WebUtility.UrlEncode(client) + ":" + WebUtility.UrlEncode(secret))));

    // 不带 Cookie 的服务端调用。credentials 为 null 时不带任何客户端凭据；form 里可以另放 client_id / client_secret（表单认证）。
    private static async Task<(HttpStatusCode Status, string? Code, bool SetsCookie)> End(AccountsHost.Running host, AuthenticationHeaderValue? credentials, Dictionary<string, string> form)
    {
        using var server = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri(host.Issuer) };
        using var request = new HttpRequestMessage(HttpMethod.Post, "connect/session/end") { Content = new FormUrlEncodedContent(form) };
        request.Headers.Authorization = credentials;
        using var response = await server.SendAsync(request, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        string? code = null;
        if (body.Length > 0 && response.Content.Headers.ContentType?.MediaType == "application/problem+json")
            using (var problem = JsonDocument.Parse(body)) code = problem.RootElement.GetProperty("code").GetString();
        return (response.StatusCode, code, response.Headers.Contains("Set-Cookie"));
    }

    private static Dictionary<string, string> Target(string subject, string sessionId) => new() { ["sub"] = subject, ["sid"] = sessionId };

    private static Task<string> Deliveries(AccountsHost.Running host, string sessionId) =>
        host.Text("SELECT coalesce(string_agg(client_id, ',' ORDER BY client_id), '') FROM plugin_qian_identity.logout_deliveries WHERE session_id = @s", ("s", sessionId));

    [Fact]
    public async Task 带密钥的客户端结束自己持有授权的账号会话_旧账号Cookie要重新登录_同会话其他客户端的refresh失效并收到后通道登出()
    {
        var (console, secret) = ConsoleClient();
        await using var host = await AccountsHost.Start(postgres, clients: [console]);
        var tenant = host.Tenants.Add("acme");
        var (person, phone) = await CreatePerson(host);
        await Join(host, tenant, person.Id);
        var browser = host.NewBrowser();
        var (session, web) = await SignIn(host, browser, phone, tenant.Id);
        var held = await ConsoleTokens(browser, secret);
        Assert.Equal((Id(person.Id), Id(session)), (held.Subject, held.SessionId));

        // 发现文档公布这个端点（Kun 私有的元数据），依赖方不用另配地址。
        using (var discovery = JsonDocument.Parse(await browser.Http.GetStringAsync(".well-known/openid-configuration", Ct)))
            Assert.Equal(host.Issuer + "connect/session/end", discovery.RootElement.GetProperty("kun_session_end_endpoint").GetString());

        // console 只凭自己的密钥加 sub、sid 结束这次登录：不带账号 Cookie、不带任何令牌，响应也不动 Cookie。
        var ended = await End(host, Basic(Console, secret), Target(held.Subject, held.SessionId));
        Assert.Equal((HttpStatusCode.NoContent, false), (ended.Status, ended.SetsCookie));

        // 账号会话即时失效：浏览器里旧的账号 Cookie 换不到授权码（被带去重新登录），两个客户端的 refresh 都被拒。
        Assert.Equal("logout", await host.Text("SELECT revoke_reason FROM plugin_qian_identity.sessions WHERE id = @s::uuid", ("s", Id(session))));
        Assert.Null(await browser.Code());
        Assert.Equal(HttpStatusCode.BadRequest, await Refresh(browser, "web", web.RefreshToken!));
        Assert.Equal(HttpStatusCode.BadRequest, await ConsoleRefresh(browser, secret, held.RefreshToken));

        // 与浏览器里的登出同一条收尾：登出事件一条（不是 session_revoked），登记了后通道登出地址的 web 收到 logout_token。
        await Eventually(async () => (await EventsOf(host, "identity.logout.v1")).Count == 1, Settle, "登出事件");
        var envelope = Assert.Single(await EventsOf(host, "identity.logout.v1"));
        Assert.Equal((Id(session), "logout", Id(person.Id), tenant.Id),
            (envelope.Payload.GetProperty("session_id").GetString(), envelope.Payload.GetProperty("reason").GetString(), envelope.Payload.GetProperty("person_id").GetString(), envelope.TenantId));
        Assert.Empty(await EventsOf(host, "identity.session_revoked.v1"));
        await Eventually(() => Task.FromResult(!host.LogoutTokens.IsEmpty), Settle, "web 收到后通道登出令牌");
        using var kun = host.Kun("web");
        var verified = await kun.ValidateLogoutTokenAsync(Assert.Single(host.LogoutTokens), Ct);
        Assert.Equal((Id(person.Id), Id(session)), (verified.Subject, verified.SessionId));
        Assert.Equal("web", await Deliveries(host, Id(session)));

        // 日志里没有会话标识与客户端密钥。
        Assert.DoesNotContain(host.Logs.Messages, message => message.Contains(Id(session), StringComparison.Ordinal) || message.Contains(secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task 表单里带客户端凭据也可以_会话不是签给这个客户端的或不存在_一律同样被拒_会话仍然有效()
    {
        var (console, secret) = ConsoleClient();
        await using var host = await AccountsHost.Start(postgres, clients: [console]);
        var tenant = host.Tenants.Add("acme");
        var (victim, victimPhone) = await CreatePerson(host, "只登录了 web 的人");
        var (owner, ownerPhone) = await CreatePerson(host, "登录了 console 的人");
        await Join(host, tenant, victim.Id); await Join(host, tenant, owner.Id);
        var victimBrowser = host.NewBrowser(); var ownerBrowser = host.NewBrowser();
        // 受害者的会话只签给了 web；console 在另一个人的会话上持有授权。
        var (victimSession, victimTokens) = await SignIn(host, victimBrowser, victimPhone, tenant.Id);
        var (ownerSession, _) = await SignIn(host, ownerBrowser, ownerPhone, tenant.Id);
        var held = await ConsoleTokens(ownerBrowser, secret);

        // console 的凭据是真的，但受害者的会话没有签给它：拒绝。不存在的会话、别人的 sub 配自己的 sid 得到一模一样的答复，不透露会话存不存在。
        var foreign = await End(host, Basic(Console, secret), Target(Id(victim.Id), Id(victimSession)));
        var missing = await End(host, Basic(Console, secret), Target(Id(victim.Id), Id(Guid.CreateVersion7())));
        var mixed = await End(host, Basic(Console, secret), Target(Id(victim.Id), held.SessionId));
        Assert.Equal((HttpStatusCode.NotFound, "NOT_FOUND"), (foreign.Status, foreign.Code));
        Assert.Equal(foreign, missing); Assert.Equal(foreign, mixed);
        // 受害者与 console 自己的会话都还在。
        Assert.NotNull(await victimBrowser.Code());
        Assert.Equal(HttpStatusCode.OK, await Refresh(victimBrowser, "web", victimTokens.RefreshToken!));
        Assert.Equal("2", await host.Text("SELECT count(*) FROM plugin_qian_identity.sessions WHERE id = ANY(@ids) AND revoked_at IS NULL", ("ids", new[] { victimSession, ownerSession })));
        Assert.Equal("", await Deliveries(host, Id(victimSession)));

        // 反过来，web 结束自己持有授权的会话可以；凭据放在表单里（client_secret_post）同样认。
        var own = Target(Id(victim.Id), Id(victimSession)); own["client_id"] = "web"; own["client_secret"] = host.Secret;
        Assert.Equal(HttpStatusCode.NoContent, (await End(host, null, own)).Status);
        Assert.Null(await victimBrowser.Code());
        // console 的那一个会话不受影响。
        Assert.Equal(HttpStatusCode.OK, await ConsoleRefresh(ownerBrowser, secret, held.RefreshToken));
    }

    [Fact]
    public async Task 公开客户端_密钥不对_不带凭据_没有结束会话权限的客户端_都不能用_请求不合规也不执行()
    {
        var (console, secret) = ConsoleClient();
        await using var host = await AccountsHost.Start(postgres, clients: [console]);
        var tenant = host.Tenants.Add("acme");
        var (person, phone) = await CreatePerson(host);
        await Join(host, tenant, person.Id);
        // 同一次登录下 web、console 与公开客户端 mobile 都持有授权。
        var browser = host.NewBrowser();
        var (session, _) = await SignIn(host, browser, phone, tenant.Id);
        var held = await ConsoleTokens(browser, secret);
        var mobile = await browser.Code("mobile");
        Assert.NotNull(mobile);
        using (var exchanged = await browser.Grant("mobile", new() { ["grant_type"] = "authorization_code", ["code"] = mobile.Value.Code, ["redirect_uri"] = host.Issuer + "mobile-callback", ["code_verifier"] = mobile.Value.Verifier }))
            Assert.Equal(HttpStatusCode.OK, exchanged.StatusCode);
        var target = Target(held.Subject, held.SessionId);
        Dictionary<string, string> With(params (string Key, string Value)[] extra)
        {
            var form = new Dictionary<string, string>(target);
            foreach (var (key, value) in extra) form[key] = value;
            return form;
        }

        // 公开客户端没有密钥，证明不了自己：即使它在这个会话上持有授权也不行。带一个随便的密钥、带空密钥都一样。
        var unauthenticated = new[]
        {
            await End(host, null, With(("client_id", "mobile"))),
            await End(host, null, With(("client_id", "mobile"), ("client_secret", "anything"))),
            await End(host, Basic("mobile", ""), target),
            // 机密客户端：密钥不对、不带凭据、客户端不存在。
            await End(host, Basic(Console, secret + "0"), target),
            await End(host, null, With(("client_id", Console))),
            await End(host, null, target),
            await End(host, Basic("nobody", secret), target),
            await End(host, new AuthenticationHeaderValue("Basic", "%%%"), target),
            await End(host, new AuthenticationHeaderValue("Bearer", held.RefreshToken), target)
        };
        Assert.All(unauthenticated, result => Assert.Equal((HttpStatusCode.Unauthorized, "UNAUTHENTICATED"), (result.Status, result.Code)));
        // 只开客户端凭据的 machine 没有结束会话端点的权限：密钥是真的也拒绝。
        var machine = await End(host, Basic("machine", host.Secret), target);
        Assert.Equal((HttpStatusCode.Forbidden, "AUTHZ_DENIED"), (machine.Status, machine.Code));
        // 两种认证方式并用、缺 sub 或 sid、值带控制字符：请求不合规。
        foreach (var invalid in new[]
        {
            await End(host, Basic(Console, secret), With(("client_id", Console), ("client_secret", secret))),
            await End(host, Basic(Console, secret), new() { ["sid"] = held.SessionId }),
            await End(host, Basic(Console, secret), new() { ["sub"] = held.Subject }),
            await End(host, Basic(Console, secret), Target(held.Subject, held.SessionId + "\n"))
        })
            Assert.Equal((HttpStatusCode.BadRequest, "INPUT_INVALID"), (invalid.Status, invalid.Code));
        // 只认表单 POST：JSON 请求体不认，GET 没有这个路由。
        using (var server = new HttpClient { BaseAddress = new Uri(host.Issuer) })
        {
            using var json = new HttpRequestMessage(HttpMethod.Post, "connect/session/end") { Content = new StringContent("{\"sub\":\"x\",\"sid\":\"y\"}", Encoding.UTF8, "application/json") };
            json.Headers.Authorization = Basic(Console, secret);
            using var unsupported = await server.SendAsync(json, Ct);
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, unsupported.StatusCode);
            using var get = await server.GetAsync("connect/session/end?sub=" + held.Subject + "&sid=" + held.SessionId, Ct);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, get.StatusCode);
        }

        // 以上没有一个结束了会话。
        Assert.Equal("1", await host.Text("SELECT count(*) FROM plugin_qian_identity.sessions WHERE id = @s::uuid AND revoked_at IS NULL", ("s", Id(session))));
        Assert.NotNull(await browser.Code());
        Assert.Equal(HttpStatusCode.OK, await ConsoleRefresh(browser, secret, held.RefreshToken));
        // 被拒的请求不把客户端密钥或会话标识写进日志。
        Assert.DoesNotContain(host.Logs.Messages, message => message.Contains(secret, StringComparison.Ordinal) || message.Contains(held.SessionId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task 重复调用_并发调用_与浏览器里的登出并发_都成功_后通道投递只登记一次_登出事件只有一条()
    {
        var (console, secret) = ConsoleClient();
        await using var host = await AccountsHost.Start(postgres, clients: [console]);
        var tenant = host.Tenants.Add("acme");
        var (person, phone) = await CreatePerson(host);
        await Join(host, tenant, person.Id);
        var browser = host.NewBrowser();
        var (session, web) = await SignIn(host, browser, phone, tenant.Id);
        var held = await ConsoleTokens(browser, secret);

        // 浏览器先取好登出确认表单（防伪字段），再与 8 个并发的服务端调用一起提交。
        var form = new Dictionary<string, string> { ["client_id"] = "web", ["post_logout_redirect_uri"] = "https://rp.example.org/signed-out" };
        using (var confirmation = await browser.Http.GetAsync(QueryHelpers.AddQueryString("connect/logout", form.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value))), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, confirmation.StatusCode);
            foreach (Match field in HiddenInputs().Matches(await confirmation.Content.ReadAsStringAsync(Ct))) form[WebUtility.HtmlDecode(field.Groups[1].Value)] = WebUtility.HtmlDecode(field.Groups[2].Value);
        }
        var calls = Enumerable.Range(0, 8).Select(_ => End(host, Basic(Console, secret), Target(held.Subject, held.SessionId))).ToArray();
        var submitted = browser.Http.PostAsync("connect/logout", new FormUrlEncodedContent(form), Ct);
        Assert.All(await Task.WhenAll(calls), result => Assert.Equal(HttpStatusCode.NoContent, result.Status));
        using (var page = await submitted) Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);

        // 会话已经结束以后再调：照样成功（幂等），不是「没有这个会话」。
        Assert.Equal(HttpStatusCode.NoContent, (await End(host, Basic(Console, secret), Target(held.Subject, held.SessionId))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, await Refresh(browser, "web", web.RefreshToken!));
        Assert.Equal(HttpStatusCode.BadRequest, await ConsoleRefresh(browser, secret, held.RefreshToken));

        // 旁路收尾走完：投递只登记了一条（给登记了后通道地址的 web），web 只收到一枚 logout_token，登出事件只有一条。
        await Eventually(async () => await host.Text("SELECT count(*) FROM plugin_qian_identity.sessions WHERE id = @s::uuid AND revocation_processed_at IS NOT NULL", ("s", Id(session))) == "1", Settle, "吊销旁路处理完成");
        await Eventually(() => Task.FromResult(!host.LogoutTokens.IsEmpty), Settle, "web 收到后通道登出令牌");
        Assert.Equal(HttpStatusCode.NoContent, (await End(host, Basic(Console, secret), Target(held.Subject, held.SessionId))).Status);
        await host.Service.Sessions.ProcessRevocationsAsync(100, Ct);
        await Task.Delay(TimeSpan.FromSeconds(2), Ct); // 后通道投递每秒检查一次：多等一轮，确认没有第二枚
        Assert.Equal("web", await Deliveries(host, Id(session)));
        Assert.Single(host.LogoutTokens);
        Assert.Single(await EventsOf(host, "identity.logout.v1"));
        Assert.Empty(await EventsOf(host, "identity.session_revoked.v1"));
    }

    // 公开客户端（桌面端这类）登录后有自己的一份账号会话（S1-IDP-047）：哪怕它是在浏览器里已有的那次登录上经确认页拿的授权，
    // 机密客户端结束浏览器那次登录，也牵连不到它，它的 refresh 与 userinfo 照常；浏览器那份会话确实结束了。
    [Fact]
    public async Task 公开客户端借浏览器里同一次登录拿的授权_机密客户端结束这次登录以后_它自己那份会话不受牵连_refresh与userinfo照常()
    {
        await using var host = await AccountsHost.Start(postgres);
        var tenant = host.Tenants.Add("acme");
        var (person, phone) = await CreatePerson(host);
        await Join(host, tenant, person.Id);
        var browser = host.NewBrowser();
        var (session, _) = await SignIn(host, browser, phone, tenant.Id);
        // 浏览器里已经登录：公开客户端的授权请求经确认页点了「允许」就签发，没有再登录一次；换码时它得到自己的一份会话。
        var code = await browser.Code("mobile");
        Assert.NotNull(code);
        string access, refresh;
        using (var exchanged = await browser.Grant("mobile", new() { ["grant_type"] = "authorization_code", ["code"] = code.Value.Code, ["redirect_uri"] = host.Issuer + "mobile-callback", ["code_verifier"] = code.Value.Verifier }))
        {
            Assert.Equal(HttpStatusCode.OK, exchanged.StatusCode);
            using var json = JsonDocument.Parse(await exchanged.Content.ReadAsStringAsync(Ct));
            access = json.RootElement.GetProperty("access_token").GetString()!; refresh = json.RootElement.GetProperty("refresh_token").GetString()!;
        }
        Assert.NotEqual(Id(session), new JsonWebToken(access).GetClaim("sid").Value);
        async Task<HttpStatusCode> UserInfo()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "connect/userinfo");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            using var response = await browser.Http.SendAsync(request, Ct);
            return response.StatusCode;
        }
        Assert.Equal(HttpStatusCode.OK, await UserInfo());

        Assert.Equal(HttpStatusCode.NoContent, (await End(host, Basic("web", host.Secret), Target(Id(person.Id), Id(session)))).Status);
        // 浏览器那次登录结束了：旧的账号 Cookie 换不到授权码。
        Assert.Null(await browser.Code("web"));
        // 公开客户端自己那份会话还在。
        Assert.Equal(HttpStatusCode.OK, await UserInfo());
        Assert.Equal(HttpStatusCode.OK, await Refresh(browser, "mobile", refresh));
        // 带密钥的客户端也结束不了公开客户端自己那份会话：它在那份会话上没有持有过授权，答复与会话不存在相同。
        Assert.Equal(HttpStatusCode.NotFound, (await End(host, Basic("web", host.Secret), Target(Id(person.Id), new JsonWebToken(access).GetClaim("sid").Value))).Status);
        Assert.Equal(HttpStatusCode.OK, await UserInfo());
    }

    [Fact]
    public async Task 带密钥网关签发一次性SSO桥接票据_无Cookie浏览器跳转后免二次登录直接完成外部应用OIDC授权且防重放与防开放重定向()
    {
        var (console, secret) = ConsoleClient();
        await using var host = await AccountsHost.Start(postgres, clients: [console]);
        var tenant = host.Tenants.Add("acme");
        var (person, phone) = await CreatePerson(host);
        await Join(host, tenant, person.Id);

        // 模拟网关侧已通过服务端瞬时换码持有有效会话（sub + sid），但用户真实浏览器尚未在发行方域持有 qian.identity.signin Cookie
        var gatewayJar = host.NewBrowser();
        var (session, _) = await SignIn(host, gatewayJar, phone, tenant.Id);

        using var server = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri(host.Issuer) };

        // 1. 未登记的任意外部域名目标地址被拒绝（防开放重定向）
        using (var untrustedReq = new HttpRequestMessage(HttpMethod.Post, "connect/session/bridge")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["sub"] = Id(person.Id),
                ["sid"] = Id(session),
                ["target"] = "https://evil.example.invalid/phish"
            })
        })
        {
            untrustedReq.Headers.Authorization = Basic("web", host.Secret);
            using var untrustedRes = await server.SendAsync(untrustedReq, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, untrustedRes.StatusCode);
        }

        // 2. 已登记的外部依赖方（console.example.org）签发一次性 30 秒桥接地址
        string bridgeUrl;
        using (var bridgeReq = new HttpRequestMessage(HttpMethod.Post, "connect/session/bridge")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["sub"] = Id(person.Id),
                ["sid"] = Id(session),
                ["target"] = "https://console.example.org/app"
            })
        })
        {
            bridgeReq.Headers.Authorization = Basic("web", host.Secret);
            using var bridgeRes = await server.SendAsync(bridgeReq, Ct);
            Assert.Equal(HttpStatusCode.OK, bridgeRes.StatusCode);
            using var doc = JsonDocument.Parse(await bridgeRes.Content.ReadAsStringAsync(Ct));
            bridgeUrl = doc.RootElement.GetProperty("bridge_url").GetString()!;
            Assert.StartsWith(host.Issuer + "connect/sso-bridge?ticket=", bridgeUrl, StringComparison.Ordinal);
        }

        // 3. 全新无 Cookie 浏览器先确认此时直接请求 /connect/authorize 会被要求登录（拿不到 code）
        var userBrowser = host.NewBrowser();
        Assert.Null(await userBrowser.Code("web"));

        // 浏览器访问一次性桥接落点：种植发行方 SSO Cookie 并 302 跳转至目标应用
        var relativeBridge = bridgeUrl[host.Issuer.Length..];
        using (var landingRes = await userBrowser.Http.GetAsync(relativeBridge, Ct))
        {
            Assert.Equal(HttpStatusCode.Redirect, landingRes.StatusCode);
            Assert.Equal("https://console.example.org/app", landingRes.Headers.Location?.AbsoluteUri);
            Assert.True(landingRes.Headers.Contains("Set-Cookie"));
        }

        // 4. 目标应用发起 OIDC /connect/authorize 时免二次登录，直接签发授权码并换取同一账号会话下的令牌
        var held = await ConsoleTokens(userBrowser, secret);
        Assert.Equal((Id(person.Id), Id(session)), (held.Subject, held.SessionId));

        // 5. 同一桥接票据重复访问立即拒绝（单次原子核销）
        using (var replayRes = await host.NewBrowser().Http.GetAsync(relativeBridge, Ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, replayRes.StatusCode);
        }
    }

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\">", RegexOptions.CultureInvariant)]
    private static partial Regex HiddenInputs();
}
