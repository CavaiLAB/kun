using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using static Kun.Identity.Server.Tests.AccountSupport;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Kun.Identity.Server.Tests;

// 公开客户端每次登录都要人在浏览器里确认（S1-IDP-045，RFC 8252 §8.6）。在真实的协议面、内置账号模型与 PostgreSQL 上验证：
// 没有「这一次请求对应的、还没用过的允许」就不签发，浏览器已经登录、请求带什么 prompt 都一样；允许只对这一次请求（全部参数、账号会话、工作空间），用一次就作废，
// 过了时限作废；决定只能 POST 提交、带防伪令牌，不进任何地址；确认页显示的内容来自服务端的登记与当前会话；拒绝带 access_denied 回到已校验的回调；
// 机密客户端不经过这一步；允许与拒绝都留审计，日志里没有请求参数。
public sealed class PublicClientConsentTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Desktop = "desktop", DesktopName = "桌面端（测试登记的显示名）";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static string Id(Guid id) => id.ToString("D");

    private static IdentityClientRegistration DesktopClient()
    {
        var descriptor = new OpenIddictApplicationDescriptor
        { ClientId = Desktop, ClientType = ClientTypes.Public, ApplicationType = ApplicationTypes.Native, ConsentType = ConsentTypes.Explicit, DisplayName = DesktopName };
        descriptor.RedirectUris.UnionWith([new Uri("http://127.0.0.1/callback"), new Uri("http://[::1]/callback")]);
        descriptor.Permissions.UnionWith([Permissions.Endpoints.Authorization, Permissions.Endpoints.Token, Permissions.Endpoints.EndSession, Permissions.Endpoints.Revocation,
            Permissions.GrantTypes.AuthorizationCode, Permissions.GrantTypes.RefreshToken, Permissions.ResponseTypes.Code, Permissions.Prefixes.Scope + "qian.api"]);
        return new IdentityClientRegistration { Application = descriptor, Resources = [AccountsHost.Resource] };
    }

    [Fact]
    public async Task 浏览器已经登录也不静默签发_先到确认页_不点就一直不签发_允许后才签发_一条允许只用一次_下次登录照样要问()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, person, _, _) = await SignedIn(host);
        var request = NewRequest();
        // 已登录的浏览器带着账号 Cookie 发起授权：不签发，302 到同源的确认页；地址里只有流程编号与回去的授权地址。
        var page = await Asked(browser, request);
        Assert.Equal("/" + request.Url, page.ReturnUrl);
        // 不点：同一个请求再来多少遍都只是回到确认页，换一个流程编号，库里始终只有这一条等待确认的记录；原来的流程编号随之作废。
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var again = await Asked(browser, request);
            Assert.NotEqual(page.Flow, again.Flow);
            Assert.Equal(HttpStatusCode.NotFound, (await browser.Consent(page.Flow)).Status);
            page = again;
        }
        Assert.Equal("1|pending", await host.Text($"SELECT count(*) || '|' || min(status) FROM plugin_qian_identity.consent_requests WHERE client_id = '{Desktop}'"));
        // 库里只有哈希，没有流程编号与请求参数的原文。
        Assert.Equal("32|32", await host.Text($"SELECT length(binding_hash) || '|' || length(flow_hash) FROM plugin_qian_identity.consent_requests WHERE client_id = '{Desktop}'"));
        Assert.Equal("0", await host.Text("SELECT count(*) FROM plugin_qian_identity.consent_requests r WHERE r::text LIKE '%' || @challenge || '%' OR r::text LIKE '%' || @state || '%' OR r::text LIKE '%' || @flow || '%'",
            ("challenge", request.Challenge), ("state", request.State), ("flow", page.Flow)));

        // 点「允许」：回到原来的授权请求，这一次才签发到这次请求的回调上；换码成功。
        var allowed = await browser.Decide(page.Flow, "allow");
        Assert.Equal((HttpStatusCode.OK, "allowed"), (allowed.Status, allowed.Body.GetProperty("status").GetString()));
        var code = await Issued(browser, page.ReturnUrl, request);
        var exchanged = await Token(browser, new() { ["grant_type"] = "authorization_code", ["client_id"] = Desktop, ["code"] = code, ["redirect_uri"] = request.Redirect, ["code_verifier"] = request.Verifier });
        Assert.True(exchanged.Status == HttpStatusCode.OK, exchanged.Body.ToString());
        Assert.Equal(Id(person), new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(exchanged.Body.GetProperty("access_token").GetString()).Subject);

        // 同一条允许用第二次：记录在签发时已经删掉，同一个授权地址再来一遍只是重新去确认页；原来的流程编号再提交也改不到任何记录。
        Assert.Equal("0", await host.Text($"SELECT count(*) FROM plugin_qian_identity.consent_requests WHERE client_id = '{Desktop}' AND status <> 'pending'"));
        var second = await Asked(browser, request);
        Assert.NotEqual(page.Flow, second.Flow);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.Decide(page.Flow, "allow")).Status);
        await Asked(browser, request);
        // 下一次登录（新的请求）照样要问：不记住上次的选择。
        await Asked(browser, NewRequest());
    }

    [Fact]
    public async Task 确认页的内容来自服务端登记与当前会话_请求里自报的文字不显示_别的会话读不到也决定不了()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, _, phone, tenant) = await SignedIn(host);
        // 请求里夹带自报的名字：协议库不认识这些参数，照样放进来；确认页一个字都不显示。
        var request = NewRequest(extra: new() { ["client_name"] = "冒名的应用", ["display_name"] = "冒名的应用", ["app_name"] = "冒名的应用" });
        var page = await Asked(browser, request);
        var shown = await browser.Consent(page.Flow);
        Assert.Equal(HttpStatusCode.OK, shown.Status);
        Assert.Equal((Desktop, DesktopName), (shown.Body.GetProperty("client").GetProperty("id").GetString(), shown.Body.GetProperty("client").GetProperty("name").GetString()));
        Assert.Equal("成员", shown.Body.GetProperty("account").GetProperty("display_name").GetString());
        Assert.Equal((Id(tenant.Id), tenant.Name, false), (shown.Body.GetProperty("tenant").GetProperty("id").GetString(), shown.Body.GetProperty("tenant").GetProperty("name").GetString(),
            shown.Body.GetProperty("platform").GetBoolean()));
        // 令牌回到哪里：这一次请求的回调（协议库已按登记校验过）的主机与端口，并标明是本机回环地址。
        Assert.Equal((new Uri(request.Redirect).Authority, true), (shown.Body.GetProperty("redirect").GetProperty("host").GetString(), shown.Body.GetProperty("redirect").GetProperty("loopback").GetBoolean()));
        Assert.InRange(shown.Body.GetProperty("expires_at").GetDateTimeOffset() - host.Clock.GetUtcNow(), TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(5));
        var text = shown.Body.GetRawText();
        Assert.DoesNotContain("冒名", text, StringComparison.Ordinal);
        Assert.DoesNotContain(request.Challenge, text, StringComparison.Ordinal);
        Assert.DoesNotContain(request.State, text, StringComparison.Ordinal);
        // 响应不缓存、不许被嵌入。
        Assert.Equal("no-store", string.Join(", ", shown.Raw.Headers.GetValues("Cache-Control")));
        Assert.Contains("frame-ancestors 'none'", Assert.Single(shown.Raw.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);

        // 没登录的浏览器：401。别人的会话、同一个人在另一个浏览器里的会话：读不到（404，与不存在不可区分），也决定不了。
        var anonymous = host.NewBrowser();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.Consent(page.Flow)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.Decide(page.Flow, "allow")).Status);
        var (stranger, _, _, _) = await SignedIn(host);
        var sameLater = host.NewBrowser();
        Assert.Equal("authenticated", (await sameLater.Login(phone, Password, Desktop)).Body.GetProperty("status").GetString());
        foreach (var other in new[] { stranger, sameLater })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await other.Consent(page.Flow)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await other.Decide(page.Flow, "allow")).Status);
        }
        // 别的会话的那些尝试没有改到记录：发起请求的浏览器回到授权地址，仍然没有签发。
        Assert.Equal("pending", await host.Text($"SELECT status FROM plugin_qian_identity.consent_requests WHERE client_id = '{Desktop}'"));
        await Asked(browser, request);

        // 平台身份没有租户：platform 为 true，没有 tenant。
        var (_, platformPhone) = await CreatePerson(host, name: "平台运营", platform: true);
        var platform = host.NewBrowser();
        Assert.Equal("authenticated", (await platform.Login(platformPhone, Password, Desktop)).Body.GetProperty("status").GetString());
        var platformPage = await Asked(platform, NewRequest());
        var platformShown = await platform.Consent(platformPage.Flow);
        Assert.Equal((true, "平台运营", false), (platformShown.Body.GetProperty("platform").GetBoolean(), platformShown.Body.GetProperty("account").GetProperty("display_name").GetString(),
            platformShown.Body.TryGetProperty("tenant", out _)));
    }

    [Fact]
    public async Task 允许只对这一次请求_换端口_换challenge_换任何参数的另一个请求都沾不到_并发两个请求只允许一个时另一个不通过()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, _, _, _) = await SignedIn(host);
        // 同一个浏览器里并发两个请求：一个是人刚在应用里点的（first），另一个是别的程序在另一个本机端口上、用自己的 PKCE 发起的（other）。
        var first = NewRequest(); var other = NewRequest();
        Assert.NotEqual(first.Redirect, other.Redirect);
        var firstPage = await Asked(browser, first); var otherPage = await Asked(browser, other);
        Assert.Equal(HttpStatusCode.OK, (await browser.Decide(firstPage.Flow, "allow")).Status);
        // 只允许了 first：other 回到授权地址拿不到授权码；与 first 只差一个参数的请求也都拿不到。
        await Asked(browser, other);
        foreach (var variant in new[]
        {
            // 同一套 PKCE、换一个端口。
            first with { Redirect = $"http://127.0.0.1:{Port()}/callback" },
            // 同一个端口、换一个地址族。
            first with { Redirect = first.Redirect.Replace("127.0.0.1", "[::1]", StringComparison.Ordinal) },
            // 同一个端口、换一套 PKCE。
            first with { Verifier = NewRequest().Verifier },
            // 回调与 PKCE 都相同，只换 state、nonce 或 scope。
            first with { State = "another-state" }, first with { Nonce = "another-nonce" }, first with { Scope = "openid qian.api" },
            // 多带一个参数。
            first with { Extra = new() { ["login_hint"] = "someone" } }
        })
            await Asked(browser, variant);
        // first 自己回到授权地址：签发到 first 的回调上。
        var code = await Issued(browser, firstPage.ReturnUrl, first);
        // 别的程序拿着 first 的授权码也换不了令牌（它没有 first 的 PKCE 校验串）；first 换码成功。
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_grant"), Error(await Token(browser, new()
        { ["grant_type"] = "authorization_code", ["client_id"] = Desktop, ["code"] = code, ["redirect_uri"] = first.Redirect, ["code_verifier"] = other.Verifier })));
        // first 签发以后，other 依然没有通过；other 自己的确认页还在，要人另点一次。
        var otherAgain = await Asked(browser, other);
        Assert.NotEqual(otherPage.Flow, otherAgain.Flow);
    }

    [Fact]
    public async Task 并发_一个允许同时被多个相同的授权请求读取时至多一个签发_允许与拒绝同时提交只有一个生效()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, _, _, _) = await SignedIn(host);
        // 允许以后，同一个授权地址并发来八次：读走决定与删掉记录是同一条语句，恰好一个拿到授权码，其余的都被带回确认页。
        var request = NewRequest();
        var page = await Asked(browser, request);
        Assert.Equal(HttpStatusCode.OK, (await browser.Decide(page.Flow, "allow")).Status);
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => browser.Http.GetAsync(page.ReturnUrl, Ct)));
        try
        {
            var locations = responses.Select(response => response.Headers.Location?.OriginalString ?? "").ToArray();
            Assert.All(responses, response => Assert.Equal(HttpStatusCode.Redirect, response.StatusCode));
            Assert.Single(locations, location => location.StartsWith(request.Redirect + "?", StringComparison.Ordinal) && location.Contains("code=", StringComparison.Ordinal));
            Assert.Equal(7, locations.Count(location => location.StartsWith("/login/consent?flow=", StringComparison.Ordinal)));
        }
        finally { foreach (var response in responses) response.Dispose(); }

        // 同一条等待确认的记录上，「允许」与「拒绝」同时提交：条件更新只让一个改到，另一个 404；回到授权地址时按改到的那个处理。
        for (var round = 0; round < 4; round++)
        {
            var contested = NewRequest();
            var contestedPage = await Asked(browser, contested);
            var decisions = await Task.WhenAll(browser.Decide(contestedPage.Flow, "allow"), browser.Decide(contestedPage.Flow, "deny"));
            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.NotFound], decisions.Select(decision => decision.Status).Order());
            var winner = decisions.Single(decision => decision.Status == HttpStatusCode.OK).Body.GetProperty("status").GetString();
            using var resumed = await browser.Http.GetAsync(contestedPage.ReturnUrl, Ct);
            var query = QueryHelpers.ParseQuery(new Uri(resumed.Headers.Location!.OriginalString).Query);
            Assert.Equal(winner == "allowed", query.ContainsKey("code"));
            Assert.Equal(winner == "denied", query.TryGetValue("error", out var error) && error == "access_denied");
        }
    }

    [Fact]
    public async Task 账号会话与工作空间也在绑定里_切换工作空间以后原来的允许不作数()
    {
        await using var world = await TwoTenants(postgres, clients: [DesktopClient()]);
        var (host, _, _, _, phone, inA, inB) = world;
        var browser = host.NewBrowser();
        var login = await browser.Login(phone, Password, Desktop);
        Assert.Equal("authenticated", (await browser.Select(login.Body.GetProperty("ticket").GetString()!, inA.Id)).Body.GetProperty("status").GetString());
        var request = NewRequest();
        var page = await Asked(browser, request);
        Assert.Equal(HttpStatusCode.OK, (await browser.Decide(page.Flow, "allow")).Status);
        // 允许以后、回到授权地址以前，同一个浏览器换进了另一个工作空间（新的账号会话）：原来的允许是给甲方那个会话的，不作数，要重新确认。
        var begin = await browser.Json(HttpMethod.Post, "api/identity/session/switch", new { });
        Assert.Equal("authenticated", (await browser.Select(begin.Body.GetProperty("ticket").GetString()!, inB.Id)).Body.GetProperty("status").GetString());
        var afterSwitch = await Asked(browser, request);
        Assert.NotEqual(page.Flow, afterSwitch.Flow);
        var shown = await browser.Consent(afterSwitch.Flow);
        Assert.Equal("乙方成员", shown.Body.GetProperty("account").GetProperty("display_name").GetString());
        // 在乙方的会话里确认以后才签发，令牌是乙方的。
        Assert.Equal(HttpStatusCode.OK, (await browser.Decide(afterSwitch.Flow, "allow")).Status);
        var code = await Issued(browser, afterSwitch.ReturnUrl, request);
        var exchanged = await Token(browser, new() { ["grant_type"] = "authorization_code", ["client_id"] = Desktop, ["code"] = code, ["redirect_uri"] = request.Redirect, ["code_verifier"] = request.Verifier });
        Assert.Equal(Id(inB.Id), new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(exchanged.Body.GetProperty("access_token").GetString()).GetClaim("membership_id").Value);
    }

    [Fact]
    public async Task 拒绝_带access_denied与原state和iss回到这次请求的回调_不签发_回调没过校验时照旧不回跳也不问()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, _, _, _) = await SignedIn(host);
        var request = NewRequest();
        var page = await Asked(browser, request);
        var denied = await browser.Decide(page.Flow, "deny");
        Assert.Equal((HttpStatusCode.OK, "denied"), (denied.Status, denied.Body.GetProperty("status").GetString()));
        using (var response = await browser.Http.GetAsync(page.ReturnUrl, Ct))
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            var location = response.Headers.Location!.OriginalString;
            Assert.StartsWith(request.Redirect + "?", location, StringComparison.Ordinal);
            var query = QueryHelpers.ParseQuery(new Uri(location).Query);
            Assert.Equal(("access_denied", request.State, host.Issuer), (query["error"].ToString(), query["state"].ToString(), query["iss"].ToString()));
            Assert.False(query.ContainsKey("code"));
        }
        // 拒绝也只用一次：同一个授权地址再来一遍是重新去确认页，不是再回一次拒绝。
        await Asked(browser, request);
        // 回调没过协议库的校验（不是登记的地址）：直接 400，不回跳，也不会走到确认这一步。
        var before = await host.Text($"SELECT count(*) FROM plugin_qian_identity.consent_requests WHERE client_id = '{Desktop}'");
        foreach (var redirect in new[] { $"http://localhost:{Port()}/callback", $"https://desktop.example/callback", $"http://127.0.0.1:{Port()}/other" })
        {
            using var rejected = await browser.Http.GetAsync((request with { Redirect = redirect }).Url, Ct);
            Assert.True(rejected.StatusCode == HttpStatusCode.BadRequest && rejected.Headers.Location is null, redirect + " " + rejected.StatusCode);
        }
        Assert.Equal(before, await host.Text($"SELECT count(*) FROM plugin_qian_identity.consent_requests WHERE client_id = '{Desktop}'"));
    }

    [Fact]
    public async Task 超时按没有同意处理_过了时限的确认读不到也点不了_允许以后迟迟不回授权地址也作废()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, _, _, _) = await SignedIn(host);
        var request = NewRequest();
        // 等人确认的时限是五分钟：到点以前读得到，过了读不到、点不了，回到授权地址是重新问。
        var page = await Asked(browser, request);
        host.Clock.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.OK, (await browser.Consent(page.Flow)).Status);
        host.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(HttpStatusCode.NotFound, (await browser.Consent(page.Flow)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.Decide(page.Flow, "allow")).Status);
        var fresh = await Asked(browser, request);
        // 过期的记录在下一次建记录时清掉。
        Assert.Equal("1", await host.Text($"SELECT count(*) FROM plugin_qian_identity.consent_requests WHERE client_id = '{Desktop}'"));
        // 点了「允许」以后要在一分钟内回到授权地址用掉：过了这个时间，这个允许作废，仍然不签发。
        Assert.Equal(HttpStatusCode.OK, (await browser.Decide(fresh.Flow, "allow")).Status);
        host.Clock.Advance(TimeSpan.FromSeconds(61));
        var late = await Asked(browser, request);
        // 一分钟以内回去就签发。
        Assert.Equal(HttpStatusCode.OK, (await browser.Decide(late.Flow, "allow")).Status);
        host.Clock.Advance(TimeSpan.FromSeconds(50));
        await Issued(browser, late.ReturnUrl, request);
    }

    [Fact]
    public async Task 决定只能POST提交_JSON加防伪令牌_缺了被拒_GET与地址里的参数都算不得决定()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, _, _, _) = await SignedIn(host);
        var request = NewRequest();
        var page = await Asked(browser, request);
        // 不带防伪令牌：拒绝，记录不变。
        var forged = await browser.Decide(page.Flow, "allow", csrf: false);
        Assert.Equal((HttpStatusCode.BadRequest, "INPUT_INVALID"), (forged.Status, forged.Body.GetProperty("code").GetString()));
        // 不是 JSON（跨站表单能发出的那几种内容类型）：415。
        var (header, token) = await browser.Csrf();
        using (var form = new HttpRequestMessage(HttpMethod.Post, "connect/consent") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["flow"] = page.Flow, ["decision"] = "allow" }) })
        {
            form.Headers.Add(header, token);
            using var response = await browser.Http.SendAsync(form, Ct);
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        }
        // 决定只认 allow 与 deny 两个值，请求体里不许有别的字段。
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.Decide(page.Flow, "yes")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.Json(HttpMethod.Post, "connect/consent", new { flow = page.Flow, decision = "allow", remember = true })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.Json(HttpMethod.Post, "connect/consent", new { flow = page.Flow })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.Json(HttpMethod.Post, "connect/consent", new { decision = "allow" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.Json(HttpMethod.Get, "connect/consent")).Status);
        // GET 只读：地址里带 decision 不算决定。授权地址里夹带的 decision、consent 参数也不算（而且它成了另一个请求）。
        Assert.Equal(HttpStatusCode.OK, (await browser.Json(HttpMethod.Get, "connect/consent?flow=" + page.Flow + "&decision=allow")).Status);
        Assert.Equal("pending", await host.Text($"SELECT status FROM plugin_qian_identity.consent_requests WHERE client_id = '{Desktop}'"));
        await Asked(browser, request with { Extra = new() { ["decision"] = "allow", ["consent"] = "allow", ["flow"] = page.Flow } });
        // 以上都没有让请求通过：回到授权地址仍然去确认页。
        await Asked(browser, request);
    }

    [Fact]
    public async Task prompt_none的公开客户端请求回consent_required_不静默通过_机密客户端照旧不问_发现文档的prompt声明与实际一致()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, _, _, _) = await SignedIn(host);
        // 已登录、prompt=none：不许出界面就没法让人确认，按 OIDC Core 3.1.2.6 带 consent_required 回到回调，不签发，也不留等待确认的记录。
        var silent = NewRequest(extra: new() { ["prompt"] = "none" });
        using (var response = await browser.Http.GetAsync(silent.Url, Ct))
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.StartsWith(silent.Redirect + "?", response.Headers.Location!.OriginalString, StringComparison.Ordinal);
            var query = QueryHelpers.ParseQuery(new Uri(response.Headers.Location.OriginalString).Query);
            Assert.Equal(("consent_required", silent.State), (query["error"].ToString(), query["state"].ToString()));
            Assert.False(query.ContainsKey("code"));
        }
        Assert.Equal("0", await host.Text($"SELECT count(*) FROM plugin_qian_identity.consent_requests WHERE client_id = '{Desktop}'"));
        // 没登录、prompt=none：照旧是 login_required。
        using (var response = await host.NewBrowser().Http.GetAsync(silent.Url, Ct))
            Assert.Equal("login_required", QueryHelpers.ParseQuery(new Uri(response.Headers.Location!.OriginalString).Query)["error"].ToString());
        // prompt=consent、prompt=login 照旧按 interaction_required 拒绝：要不要确认由客户端类型决定，不由请求指定。
        foreach (var prompt in new[] { "consent", "login" })
        {
            var asking = NewRequest(extra: new() { ["prompt"] = prompt });
            using var response = await browser.Http.GetAsync(asking.Url, Ct);
            Assert.True(response.Headers.Location is not null, prompt + " " + response.StatusCode + " " + await response.Content.ReadAsStringAsync(Ct));
            Assert.Equal("interaction_required", QueryHelpers.ParseQuery(new Uri(response.Headers.Location!.OriginalString).Query)["error"].ToString());
        }
        // 机密客户端不经过确认：已登录的浏览器直接拿到授权码，带 prompt=none 也一样；库里没有它的确认记录。
        foreach (var prompt in new string?[] { null, "none" })
        {
            var web = NewRequest(client: "web", redirect: host.Redirect, extra: prompt is null ? null : new() { ["prompt"] = prompt });
            using var response = await browser.Http.GetAsync(web.Url, Ct);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.StartsWith(host.Redirect + "?", response.Headers.Location!.OriginalString, StringComparison.Ordinal);
            Assert.True(QueryHelpers.ParseQuery(new Uri(response.Headers.Location.OriginalString).Query).ContainsKey("code"));
        }
        Assert.Equal("0", await host.Text("SELECT count(*) FROM plugin_qian_identity.consent_requests"));
        Assert.Equal("explicit|implicit", await host.Text($"SELECT string_agg(consent_type, '|' ORDER BY client_id) FROM plugin_qian_identity.open_iddict_applications WHERE client_id IN ('{Desktop}', 'web')"));
        // 发现文档：prompt_values_supported 不列 consent。
        using var metadata = JsonDocument.Parse(await browser.Http.GetStringAsync(".well-known/openid-configuration", Ct));
        Assert.Equal(["login", "none", "select_account"], metadata.RootElement.GetProperty("prompt_values_supported").EnumerateArray().Select(value => value.GetString()!).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task 允许与拒绝都留审计_日志里没有授权码_PKCE的challenge_state与流程编号()
    {
        // 日志开到最细，身份服务自己与框架的输出都收下来。
        await using var host = await AccountsHost.Start(postgres, logLevel: LogLevel.Trace, clients: [DesktopClient()]);
        var (browser, person, _, tenant) = await SignedIn(host);
        var allowedRequest = NewRequest(); var deniedRequest = NewRequest();
        var allowedPage = await Asked(browser, allowedRequest);
        Assert.Equal(HttpStatusCode.OK, (await browser.Consent(allowedPage.Flow)).Status);
        Assert.Equal(HttpStatusCode.OK, (await browser.Decide(allowedPage.Flow, "allow")).Status);
        var code = await Issued(browser, allowedPage.ReturnUrl, allowedRequest);
        var deniedPage = await Asked(browser, deniedRequest);
        Assert.Equal(HttpStatusCode.OK, (await browser.Decide(deniedPage.Flow, "deny")).Status);
        using (var response = await browser.Http.GetAsync(deniedPage.ReturnUrl, Ct)) Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        // 没有决定的请求、被拒的提交不留审计。
        await Asked(browser, NewRequest());
        Assert.Equal(HttpStatusCode.NotFound, (await browser.Decide(allowedPage.Flow, "allow")).Status);

        // 审计沿用登录审计：阶段 consent，结果 allowed / denied，各一条；记客户端、账号、成员、租户与会话的哈希。
        Assert.Equal("allowed,denied", await host.Text("SELECT string_agg(outcome, ',' ORDER BY occurred_at) FROM plugin_qian_identity.login_audits WHERE stage = 'consent'"));
        Assert.Equal("2", await host.Text("""
            SELECT count(*) FROM plugin_qian_identity.login_audits a JOIN plugin_qian_identity.sessions s ON s.person_id = a.person_id
            WHERE a.stage = 'consent' AND a.client_id = @client AND a.person_id = @person::uuid AND a.tenant_id = @tenant AND a.membership_id = s.membership_id
              AND length(a.session_hash) = 16 AND a.session_hash <> s.id::text AND a.identifier_masked IS NULL AND a.reason IS NULL
            """, ("client", Desktop), ("person", Id(person)), ("tenant", Id(tenant.Id))));
        // 审计行里没有请求参数。
        Assert.Equal("0", await host.Text("SELECT count(*) FROM plugin_qian_identity.login_audits a WHERE a.stage = 'consent' AND (a::text LIKE '%' || @challenge || '%' OR a::text LIKE '%' || @state || '%')",
            ("challenge", allowedRequest.Challenge), ("state", allowedRequest.State)));

        // 日志：授权码、PKCE 的 challenge 与校验串、state、流程编号的原文都不出现。
        Assert.NotEmpty(host.Logs.Messages);
        var secrets = new[] { code, allowedRequest.Challenge, allowedRequest.Verifier, allowedRequest.State, allowedPage.Flow, deniedRequest.Challenge, deniedRequest.State, deniedPage.Flow };
        Assert.Empty(host.Logs.Entries.Where(entry => secrets.Any(secret => entry.Message.Contains(secret, StringComparison.Ordinal)))
            .Select(entry => entry.Category + "｜" + entry.Level + "｜" + entry.Message[..Math.Min(entry.Message.Length, 120)]).Distinct());
    }

    // ---- 辅助 ----

    // 一个租户成员经账号接口登录（client_id 是桌面端），浏览器拿到账号 Cookie。
    [Fact]
    public async Task 带着空的prompt参数的请求_允许以后照样签发_不在确认页上打转()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, _, _, _) = await SignedIn(host);
        // 回去的授权地址不带 prompt；绑定也不算它，回去时才对得上刚才得到的允许。
        var request = NewRequest(extra: new() { ["prompt"] = "" });
        var page = await Asked(browser, request);
        Assert.DoesNotContain("prompt", page.ReturnUrl, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await browser.Decide(page.Flow, "allow")).Status);
        await Issued(browser, page.ReturnUrl, request);
        // 允许只用一次：带不带空的 prompt，再来都要重新确认。
        await Asked(browser, request);
    }

    private static async Task<(AccountsHost.Browser Browser, Guid Person, string Phone, Kun.Tenancy.TenantDescriptor Tenant)> SignedIn(AccountsHost.Running host)
    {
        var tenant = host.Tenants.Add("desk-" + Guid.NewGuid().ToString("N")[..8]);
        var (person, phone) = await CreatePerson(host);
        await Join(host, tenant, person.Id);
        var browser = host.NewBrowser();
        Assert.Equal("authenticated", (await browser.Login(phone, Password, Desktop)).Body.GetProperty("status").GetString());
        return (browser, person.Id, phone, tenant);
    }

    private static int Port() => Random.Shared.Next(49152, 65535);

    // 一次授权请求的全部参数：桌面端在本机临时端口上的回调、自己的一套 PKCE、state 与 nonce。
    private sealed record Request(string Client, string Redirect, string Verifier, string State, string Nonce, string Scope, Dictionary<string, string>? Extra)
    {
        internal string Challenge => Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)));
        internal string Url
        {
            get
            {
                var query = new Dictionary<string, string?>
                {
                    ["client_id"] = Client,
                    ["redirect_uri"] = Redirect,
                    ["response_type"] = "code",
                    ["scope"] = Scope,
                    ["state"] = State,
                    ["nonce"] = Nonce,
                    ["code_challenge_method"] = "S256",
                    ["code_challenge"] = Challenge
                };
                foreach (var (key, value) in Extra ?? []) query[key] = value;
                return QueryHelpers.AddQueryString("connect/authorize", query);
            }
        }
    }

    private static Request NewRequest(string client = Desktop, string? redirect = null, Dictionary<string, string>? extra = null) => new(client, redirect ?? $"http://127.0.0.1:{Port()}/callback",
        Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(48)), Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(24)), Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(24)),
        "openid offline_access qian.api", extra);

    // 发出授权请求并断言：没有签发，被带到了同源的确认页；地址里只有流程编号与回去的授权地址，没有决定。
    private static async Task<(string Flow, string ReturnUrl)> Asked(AccountsHost.Browser browser, Request request)
    {
        using var response = await browser.Authorize(request.Url, decision: null);
        var location = response.Headers.Location?.OriginalString ?? "";
        Assert.True(response.StatusCode == HttpStatusCode.Redirect && location.StartsWith("/login/consent?flow=", StringComparison.Ordinal), (int)response.StatusCode + " " + location);
        var query = QueryHelpers.ParseQuery(location[location.IndexOf('?', StringComparison.Ordinal)..]);
        Assert.Equal(["flow", "return_url"], query.Keys.Order(StringComparer.Ordinal));
        var page = AccountsHost.Browser.ConsentPage(response)!.Value;
        Assert.Matches("^[A-Za-z0-9_-]{43}$", page.Flow);
        Assert.StartsWith("/connect/authorize?", page.ReturnUrl, StringComparison.Ordinal);
        return page;
    }

    // 回到授权地址并断言：这一次签发了，授权码落在这次请求的回调上，带原来的 state。
    private static async Task<string> Issued(AccountsHost.Browser browser, string returnUrl, Request request)
    {
        using var response = await browser.Http.GetAsync(returnUrl, Ct);
        var location = response.Headers.Location?.OriginalString ?? "";
        Assert.True(response.StatusCode == HttpStatusCode.Redirect && location.StartsWith(request.Redirect + "?", StringComparison.Ordinal), (int)response.StatusCode + " " + location);
        var query = QueryHelpers.ParseQuery(new Uri(location).Query);
        Assert.Equal(request.State, query["state"].ToString());
        return query["code"].ToString();
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Token(AccountsHost.Browser browser, Dictionary<string, string> form)
    {
        using var response = await browser.Http.PostAsync("connect/token", new FormUrlEncodedContent(form), Ct);
        return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone());
    }

    private static (HttpStatusCode Status, string? Error) Error((HttpStatusCode Status, JsonElement Body) response) =>
        (response.Status, response.Body.TryGetProperty("error", out var error) ? error.GetString() : null);
}
