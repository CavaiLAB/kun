using System.Net;
using System.Text.Json;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Kun.Tenancy;
using Kun.Testing.Containers;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Kun.Identity.Server.Tests;

// 登录方式的后台配置（S1-IDP-053），在真实 PostgreSQL 与 Redis 上：从没配过时的缺省值、按客户端登记的端类型分网页与客户端两个入口、
// 设置的顺序与开关、回落成账号密码、可用状态与原因、企业 SSO 的连接器（全局的、默认企业域名的、各企业自带的）与企业名称搜索、限流。
// 管理接口经网关、超管旁路与平台审计的整条路在 Kun.Platform.Host.Tests 的 PlatformIdentityHostTests 里验。响应都按契约 Schema 严格校验。
public sealed class LoginMethodTests(PostgresFixture postgres, RedisFixture redis) : IClassFixture<PostgresFixture>, IClassFixture<RedisFixture>
{
    private const string Desktop = "desktop-app";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DirectoryAgentContract Contract = DirectoryAgentContract.Load(LoginMethodContractTests.PublicContract);

    // 与平台宿主登记桌面端的形状相同：公开、本机应用、回环回调，端类型 desktop（平台宿主对公开客户端的缺省）。
    private static IdentityClientRegistration DesktopClient()
    {
        var descriptor = new OpenIddictApplicationDescriptor { ClientId = Desktop, ClientType = ClientTypes.Public, ApplicationType = ApplicationTypes.Native, ConsentType = ConsentTypes.Explicit };
        descriptor.RedirectUris.Add(new Uri("http://127.0.0.1/callback"));
        descriptor.Permissions.UnionWith([Permissions.Endpoints.Authorization, Permissions.Endpoints.Token, Permissions.GrantTypes.AuthorizationCode,
            Permissions.GrantTypes.RefreshToken, Permissions.ResponseTypes.Code, Permissions.Prefixes.Scope + "qian.api"]);
        return new IdentityClientRegistration { Application = descriptor, Resources = [AccountsHost.Resource], DeviceType = "desktop" };
    }

    // 两个渠道都能投递的替身；共享缓存是否可用由宿主传不传 Redis 决定。
    private sealed class Delivery : IIdentityCodeDelivery
    {
        public bool IsAvailable(string channel) => channel is "email" or "sms";
        public Task SendAsync(string channel, string destination, string code, CancellationToken ct) => Task.CompletedTask;
    }

    private static async Task<JsonElement> Methods(AccountsHost.Browser browser, string? client = null)
    {
        var response = await browser.Json(HttpMethod.Get, "api/identity/login-methods" + (client is null ? "" : "?client_id=" + Uri.EscapeDataString(client)));
        Assert.Equal(HttpStatusCode.OK, response.Status);
        Assert.Contains("no-store", response.Raw.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        Assert.Empty(Contract.ValidateComponent("LoginMethods", response.Body));
        return response.Body;
    }

    private static string[] Ids(JsonElement body) => [.. body.GetProperty("methods").EnumerateArray().Select(item => item.GetString()!)];

    private static LoginMethodsInput Input(long revision, LoginMethodSetting[]? methods = null, SsoSetting? sso = null, TermsSetting? terms = null) =>
        new(revision, methods ?? [.. LoginMethodDocument.Default.Methods], sso ?? new SsoSetting(), terms ?? new TermsSetting());

    private static LoginMethodService.MethodView Method(LoginMethodService.SettingsView view, string id) => view.Methods.Single(item => item.Id == id);

    [Fact]
    public async Task 从没配过时_网页只剩账号密码_客户端回落成账号密码_原来四个字段照旧_管理视图给出不可用的原因()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var browser = host.NewBrowser();
        var web = await Methods(browser);
        Assert.Equal("web", web.GetProperty("surface").GetString());
        Assert.Equal(["password"], Ids(web));
        foreach (var flag in new[] { "registration", "email", "sms", "wechat" }) Assert.False(web.GetProperty(flag).GetBoolean(), flag);
        Assert.False(web.TryGetProperty("sso", out _));
        Assert.False(web.TryGetProperty("terms", out _));
        // 客户端缺省不显示账号密码；别的方式都不可用时回落成账号密码，免得谁都登录不了。
        var desktop = await Methods(browser, Desktop);
        Assert.Equal("desktop", desktop.GetProperty("surface").GetString());
        Assert.Equal(["password"], Ids(desktop));
        // 不认识的、端类型不是 desktop 的公开客户端（mobile）、不能发起授权的机器客户端，都按网页。
        foreach (var client in new[] { "nobody", "mobile", "machine", "web" }) Assert.Equal("web", (await Methods(browser, client)).GetProperty("surface").GetString());

        var view = await host.Service.LoginMethods.ViewAsync(Ct);
        Assert.Equal(0, view.Revision);
        Assert.Equal(LoginMethodIds.All, view.Methods.Select(item => item.Id));
        Assert.Equal([(true, false), (true, true), (true, true), (true, true), (true, true)], view.Methods.Select(item => (item.Web, item.Desktop)));
        Assert.Equal([true, false, false, false, false], view.Methods.Select(item => item.Available));
        Assert.Equal([null, LoginMethodService.WechatNotConfigured, LoginMethodService.DeliveryNotBound, LoginMethodService.DeliveryNotBound, LoginMethodService.NoConnector],
            view.Methods.Select(item => item.Reason));
        Assert.Null(view.Sso.DefaultDomain);
        Assert.Null(view.Sso.DomainSuffix);
        Assert.Equal((false, LoginMethodService.DomainNone), (view.Sso.SearchEnabled, view.Sso.DefaultDomainStatus));
        Assert.Equal(new TermsSetting(), view.Terms);
    }

    [Fact]
    public async Task 投递已绑但共享缓存连不上时_原因是共享缓存不可用()
    {
        await using var host = await AccountsHost.Start(postgres, configure: builder => builder.Services.AddSingleton<IIdentityCodeDelivery>(new Delivery()));
        var view = await host.Service.LoginMethods.ViewAsync(Ct);
        Assert.Equal([LoginMethodService.CacheUnavailable, LoginMethodService.CacheUnavailable], new[] { Method(view, "sms").Reason, Method(view, "email").Reason });
        Assert.Equal(["password"], Ids(await Methods(host.NewBrowser())));
    }

    [Fact]
    public async Task 渠道可用时按设置的顺序与开关给出_两个入口各管各的_旧的三个字段跟着开关_修订号对不上被拒_协议链接()
    {
        await using var host = await AccountsHost.Start(postgres, redis: redis.ConnectionString, clients: [DesktopClient()],
            configure: builder => builder.Services.AddSingleton<IIdentityCodeDelivery>(new Delivery()));
        var browser = host.NewBrowser();
        var service = host.Service.LoginMethods;
        var web = await Methods(browser);
        Assert.Equal(["password", "sms", "email"], Ids(web));
        Assert.Equal((true, true), (web.GetProperty("sms").GetBoolean(), web.GetProperty("email").GetBoolean()));
        Assert.Equal(["sms", "email"], Ids(await Methods(browser, Desktop)));

        // 改顺序与开关：网页关掉手机号，客户端打开账号密码。旧的三个字段跟着这个入口的开关走。
        await service.EditAsync(Input(0, [new("email", true, true), new("sms", false, true), new("password", true, true), new("wechat", true, true), new("sso", true, true)],
            terms: new("https://terms.example.test/service", null)), Ct);
        web = await Methods(browser);
        Assert.Equal(["email", "password"], Ids(web));
        Assert.Equal((true, false, false), (web.GetProperty("email").GetBoolean(), web.GetProperty("sms").GetBoolean(), web.GetProperty("wechat").GetBoolean()));
        // 只填了一个协议链接：只给这一个，另一个省略。
        var terms = web.GetProperty("terms");
        Assert.Equal("https://terms.example.test/service", terms.GetProperty("service_url").GetString());
        Assert.False(terms.TryGetProperty("privacy_url", out _));
        Assert.Equal(["email", "sms", "password"], Ids(await Methods(browser, Desktop)));

        // 别人先改了：拿旧修订号写被拒，库里不变。
        var conflict = await Assert.ThrowsAsync<ErrorException>(() => service.EditAsync(Input(0), Ct));
        Assert.Equal(("CONFLICT", "#/revision"), (conflict.Error.Code.Code, conflict.Error.Pointer));
        Assert.Equal(1, (await service.ViewAsync(Ct)).Revision);

        // 两个入口都关掉全部方式：各自回落成账号密码。
        await service.EditAsync(Input(1, [.. LoginMethodIds.All.Select(id => new LoginMethodSetting(id, false, false))]), Ct);
        Assert.Equal(["password"], Ids(await Methods(browser)));
        Assert.Equal(["password"], Ids(await Methods(browser, Desktop)));
        Assert.Equal(2, (await service.ViewAsync(Ct)).Revision);

        // 有 Redis 时搜索的限流各副本共用计数：键里只有来源地址的摘要。
        await service.EditAsync(Input(2, sso: new(SearchEnabled: true)), Ct);
        await host.MountAsync(ConnectorsPlugin.Define("global-idp", Kun.Runtime.ScopeKey.Global, new FakeConnector()));
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i <= LoginMethodService.SearchPerMinute; i++)
            statuses.Add((await browser.Json(HttpMethod.Get, "api/identity/sso/enterprises?q=" + Uri.EscapeDataString("示例"))).Status);
        Assert.Equal([.. Enumerable.Repeat(HttpStatusCode.OK, LoginMethodService.SearchPerMinute), HttpStatusCode.TooManyRequests], statuses);
        var prefix = "kun:identity:limit:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(host.Issuer))) + ":sso-search:";
        var key = Assert.Single(host.Redis!.GetServers().Single().Keys(pattern: prefix + "*").Select(item => item.ToString()));
        Assert.DoesNotContain("127.0.0.1", key, StringComparison.Ordinal);
        Assert.Equal(prefix.Length + 64, key.Length);
    }

    [Fact]
    public async Task 企业SSO_各企业自带的连接器逐个租户查并缓存一分钟_默认企业域名只在能用时给登录页()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var browser = host.NewBrowser();
        var service = host.Service.LoginMethods;
        var shili = host.Tenants.Add("shili", name: "示例精工科技有限公司");
        var slzb = host.Tenants.Add("slzb", TenantStatus.Trial, name: "示例智能装备有限公司");
        host.Tenants.Add("slwl", name: "示例物流有限公司");
        var sljc = host.Tenants.Add("sljc", TenantStatus.Suspended, name: "示例旧厂");
        Assert.Equal(LoginMethodService.NoConnector, Method(await service.ViewAsync(Ct), "sso").Reason);
        await host.MountAsync(
            ConnectorsPlugin.Define("c-shili", ConnectorFlow.TenantScope(shili.Id), new FakeConnector()),
            ConnectorsPlugin.Define("c-slzb", ConnectorFlow.TenantScope(slzb.Id), new FakeConnector()),
            ConnectorsPlugin.Define("c-sljc", ConnectorFlow.TenantScope(sljc.Id), new FakeConnector()));
        // 刚才逐个租户查过一遍，结果缓存一分钟：这一分钟里仍不可用，也不再去目录列租户。
        var listed = host.Tenants.Listed;
        Assert.False(Method(await service.ViewAsync(Ct), "sso").Available);
        Assert.Equal(listed, host.Tenants.Listed);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(Method(await service.ViewAsync(Ct), "sso").Available);
        var desktop = await Methods(browser, Desktop);
        Assert.Equal(["sso"], Ids(desktop));
        var sso = desktop.GetProperty("sso");
        Assert.False(sso.TryGetProperty("default_domain", out _));
        Assert.False(sso.GetProperty("search_enabled").GetBoolean());

        // 默认企业域名：大写规整成小写；对应的企业能用企业 SSO 时登录页拿到它。
        await service.EditAsync(Input(0, sso: new("ShiLi", ".Sso.Example.COM", true)), Ct);
        var view = await service.ViewAsync(Ct);
        Assert.Equal("shili", view.Sso.DefaultDomain);
        Assert.Equal(".sso.example.com", view.Sso.DomainSuffix);
        Assert.Equal((true, LoginMethodService.DomainReady), (view.Sso.SearchEnabled, view.Sso.DefaultDomainStatus));
        sso = (await Methods(browser, Desktop)).GetProperty("sso");
        Assert.Equal(("shili", ".sso.example.com", true),
            (sso.GetProperty("default_domain").GetString(), sso.GetProperty("domain_suffix").GetString(), sso.GetProperty("search_enabled").GetBoolean()));
        // 没有连接器、冻结、查不到：管理视图说明原因，登录页不给，免得预填一个点了也登录不了的域名。
        foreach (var (code, status) in new[] { ("slwl", LoginMethodService.DomainNoConnector), ("sljc", LoginMethodService.DomainUnavailable), ("nosuch", LoginMethodService.DomainUnavailable) })
        {
            await service.EditAsync(Input((await service.ViewAsync(Ct)).Revision, sso: new(code)), Ct);
            Assert.Equal(status, (await service.ViewAsync(Ct)).Sso.DefaultDomainStatus);
            Assert.False((await Methods(browser, Desktop)).GetProperty("sso").TryGetProperty("default_domain", out _), code);
        }
        // 企业 SSO 在客户端关掉：方式里没有它，也就不给它的设置。
        var methods = LoginMethodDocument.Default.Methods.Select(item => item.Id == "sso" ? item with { Desktop = false } : item).ToArray();
        await service.EditAsync(Input((await service.ViewAsync(Ct)).Revision, methods, new("shili")), Ct);
        desktop = await Methods(browser, Desktop);
        Assert.Equal(["password"], Ids(desktop));
        Assert.False(desktop.TryGetProperty("sso", out _));
        Assert.Equal("shili", (await Methods(browser)).GetProperty("sso").GetProperty("default_domain").GetString());
    }

    [Fact]
    public async Task 企业名称搜索_关着一律404_只回能登录且自带连接器的企业的名称与域名_关键词2到64个字_平台级连接器不算_不受名称匹配的企业数量限制_按来源地址限流()
    {
        await using var host = await AccountsHost.Start(postgres);
        var browser = host.NewBrowser();
        var service = host.Service.LoginMethods;
        var shili = host.Tenants.Add("shili", name: "示例精工科技有限公司");
        var slzb = host.Tenants.Add("slzb", TenantStatus.Trial, name: "示例智能装备有限公司");
        host.Tenants.Add("slwl", name: "示例物流有限公司");
        var sljc = host.Tenants.Add("sljc", TenantStatus.Suspended, name: "示例旧厂");
        var other = host.Tenants.Add("other", name: "无关企业");
        await host.MountAsync(
            ConnectorsPlugin.Define("c-shili", ConnectorFlow.TenantScope(shili.Id), new FakeConnector()),
            ConnectorsPlugin.Define("c-slzb", ConnectorFlow.TenantScope(slzb.Id), new FakeConnector()),
            ConnectorsPlugin.Define("c-sljc", ConnectorFlow.TenantScope(sljc.Id), new FakeConnector()),
            ConnectorsPlugin.Define("c-other", ConnectorFlow.TenantScope(other.Id), new FakeConnector()));
        Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Raw)> Search(string? q) =>
            browser.Json(HttpMethod.Get, "api/identity/sso/enterprises" + (q is null ? "" : "?q=" + Uri.EscapeDataString(q)));
        (string?, string?)[] Items(JsonElement body)
        {
            Assert.Empty(Contract.ValidateComponent("EnterpriseList", body));
            return [.. body.GetProperty("items").EnumerateArray().Select(item => (item.GetProperty("name").GetString(), item.GetProperty("domain").GetString()))];
        }

        // 缺省关着：合法与不合法的关键词都是同一个 404，不区分企业存不存在。
        foreach (var q in new[] { "示例", "示", null })
        {
            var off = await Search(q);
            Assert.Equal((HttpStatusCode.NotFound, "NOT_FOUND"), (off.Status, off.Body.GetProperty("code").GetString()));
        }
        await service.EditAsync(Input(0, sso: new(SearchEnabled: true)), Ct);
        var found = await Search(" 示例 ");
        Assert.Equal(HttpStatusCode.OK, found.Status);
        // 物流公司没有连接器、旧厂冻结、灯塔名称不含关键词：都不在结果里。每项只有名称与企业域名。
        Assert.Equal([("示例智能装备有限公司", "slzb"), ("示例精工科技有限公司", "shili")], Items(found.Body));
        Assert.All(found.Body.GetProperty("items").EnumerateArray(), item => Assert.Equal(["domain", "name"], item.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)));
        Assert.Empty(Items((await Search("%%")).Body));
        foreach (var bad in new[] { "示", " ", "", null, new string('示', LoginMethodService.KeywordMax + 1) })
        {
            var rejected = await Search(bad);
            Assert.Equal((HttpStatusCode.BadRequest, "INPUT_INVALID", "#/q"),
                (rejected.Status, rejected.Body.GetProperty("code").GetString(), rejected.Body.GetProperty("pointer").GetString()));
        }

        // 企业 SSO 在网页与客户端都关了：搜索也关，照旧 404。
        var closed = LoginMethodDocument.Default.Methods.Select(item => item.Id == "sso" ? item with { Web = false, Desktop = false } : item).ToArray();
        await service.EditAsync(Input(1, closed, new(SearchEnabled: true)), Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await Search("示例")).Status);
        await service.EditAsync(Input(2, sso: new(SearchEnabled: true)), Ct);

        // 平台级的连接器对各企业都看得见，登录时物流公司也能用它（默认企业域名填物流公司算可用）；搜索只认企业自带的，结果不变。
        await host.MountAsync(ConnectorsPlugin.Define("global-idp", Kun.Runtime.ScopeKey.Global, new FakeConnector("global-idp")));
        Assert.Equal([("示例智能装备有限公司", "slzb"), ("示例精工科技有限公司", "shili")], Items((await Search("示例")).Body));
        await service.EditAsync(Input(3, sso: new("slwl", SearchEnabled: true)), Ct);
        Assert.Equal(LoginMethodService.DomainReady, (await service.ViewAsync(Ct)).Sso.DefaultDomainStatus);

        // 名称匹配的企业再多，开通了的也搜得到：先取自带连接器的企业再按名称匹配（新加的企业最多一分钟后进到候选里）。
        for (var i = 1; i <= 250; i++) host.Tenants.Add("pl" + i.ToString("D4", System.Globalization.CultureInfo.InvariantCulture), name: "示例批量企业" + i.ToString("D4", System.Globalization.CultureInfo.InvariantCulture));
        var last = host.Tenants.Add("pl9999", name: "示例批量企业9999");
        await host.MountAsync(ConnectorsPlugin.Define("c-last", ConnectorFlow.TenantScope(last.Id), new FakeConnector()));
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal([("示例批量企业9999", "pl9999")], Items((await Search("批量")).Body));

        // 限流：每个来源地址每分钟 30 次（没有 Redis 时按本副本计数），超了 429 并带 Retry-After；前面这些请求也算在内。
        HttpResponseMessage? limited = null;
        for (var i = 0; i <= LoginMethodService.SearchPerMinute && limited is null; i++)
            if ((await Search("示例")).Raw is { StatusCode: HttpStatusCode.TooManyRequests } response) limited = response;
        Assert.NotNull(limited);
        Assert.Equal("60", limited.Headers.RetryAfter!.ToString());
    }

    [Fact]
    public async Task 设置不合规时指到字段_库里不变_空白当作没填_存着的文档缺了方式按缺省补上()
    {
        await using var host = await AccountsHost.Start(postgres);
        var service = host.Service.LoginMethods;
        var all = LoginMethodDocument.Default.Methods.ToArray();
        async Task<string?> Rejected(LoginMethodsInput input)
        {
            var error = await Assert.ThrowsAsync<ErrorException>(() => service.EditAsync(input, Ct));
            Assert.Equal("INPUT_INVALID", error.Error.Code.Code);
            return error.Error.Pointer;
        }

        Assert.Equal("#/methods", await Rejected(Input(0, all[..4])));
        Assert.Equal("#/methods", await Rejected(Input(0, [.. all[..4], all[0]])));
        Assert.Equal("#/methods", await Rejected(Input(0, [.. all[..4], new("qrcode", true, true)])));
        Assert.Equal("#/methods", await Rejected(new LoginMethodsInput(0, null, new SsoSetting(), new TermsSetting())));
        Assert.Equal("#/sso", await Rejected(new LoginMethodsInput(0, all, null, new TermsSetting())));
        Assert.Equal("#/terms", await Rejected(new LoginMethodsInput(0, all, new SsoSetting(), null)));
        foreach (var domain in new[] { "a-b", "示例", "has space", new string('a', 65) })
            Assert.Equal("#/sso/defaultDomain", await Rejected(Input(0, sso: new(domain))));
        foreach (var suffix in new[] { "bad suffix", ".-a.example", "a..example", ".", "a_b.example", "-a", "a.example-" })
            Assert.Equal("#/sso/domainSuffix", await Rejected(Input(0, sso: new(DomainSuffix: suffix))));
        foreach (var url in new[] { "http://example.test/terms", "javascript:alert(1)", "https://user@example.test/terms", "/terms", "https://exa mple.test/", "ftp://example.test/",
                     "https://example.test/" + new string('a', 2048), "https:example.test/terms", "https:/example.test/terms", "https:///terms", "//example.test/terms" })
            Assert.Equal("#/terms/serviceUrl", await Rejected(Input(0, terms: new(url))));
        Assert.Equal("#/terms/privacyUrl", await Rejected(Input(0, terms: new(null, "http://example.test/privacy"))));
        Assert.Equal(0, (await service.ViewAsync(Ct)).Revision);

        // 空白当作没填；合规的值去掉首尾空白后存下。
        await service.EditAsync(Input(0, sso: new("  ", " ", false), terms: new(" https://example.test/terms ", "")), Ct);
        var view = await service.ViewAsync(Ct);
        Assert.Equal(1, view.Revision);
        Assert.Null(view.Sso.DefaultDomain);
        Assert.Null(view.Sso.DomainSuffix);
        Assert.Equal(new TermsSetting("https://example.test/terms", null), view.Terms);

        // 协议链接存规范化后的写法：协议与主机转成小写，只有主机时补上末尾的斜杠，非 ASCII 的路径按百分号编码。
        await service.EditAsync(Input(1, terms: new("HTTPS://Example.TEST/Terms", "https://example.test")), Ct);
        Assert.Equal(new TermsSetting("https://example.test/Terms", "https://example.test/"), (await service.ViewAsync(Ct)).Terms);
        await service.EditAsync(Input(2, terms: new("https://example.test/\u6761\u6b3e", null)), Ct);
        Assert.Equal("https://example.test/%E6%9D%A1%E6%AC%BE", (await service.ViewAsync(Ct)).Terms.ServiceUrl);

        // 存着的文档：不认识与重复的方式丢掉，缺了的按缺省值补在后面（以后加了方式，老文档照样能读）；缺了的节按缺省值。
        await host.Exec("""
            UPDATE plugin_qian_identity.login_method_config SET revision = 7, document = '{"methods":[{"id":"sso","web":false,"desktop":true},{"id":"qrcode","web":true,"desktop":true},
              {"id":"sso","web":true,"desktop":true}],"sso":{"defaultDomain":null,"domainSuffix":null,"searchEnabled":true}}'::jsonb WHERE id = 1
            """);
        view = await service.ViewAsync(Ct);
        Assert.Equal(7, view.Revision);
        Assert.Equal(["sso", "password", "wechat", "sms", "email"], view.Methods.Select(item => item.Id));
        Assert.Equal((false, true), (view.Methods[0].Web, view.Methods[0].Desktop));
        Assert.True(view.Sso.SearchEnabled);
        Assert.Equal(new TermsSetting(), view.Terms);
    }

    [Fact]
    public async Task 企业信息设置与公开品牌摘要脱敏_位图魔数校验_邮箱后缀白名单拦截与SSO关联域名下发()
    {
        await using var host = await AccountsHost.Start(postgres, redis: redis.ConnectionString, clients: [DesktopClient()],
            configure: builder => builder.Services.AddSingleton<IIdentityCodeDelivery>(new Delivery()));
        var browser = host.NewBrowser();
        var enterprise = host.Service.Enterprise;
        var loginMethods = host.Service.LoginMethods;

        // 1. 初始未配置企业信息：管理视图 configured 为 false，公开 login-methods 不带 enterprise。
        var initialEnterprise = await enterprise.ViewAsync(Ct);
        Assert.Equal((0L, false), (initialEnterprise.Revision, initialEnterprise.Configured));
        Assert.False((await Methods(browser)).TryGetProperty("enterprise", out _));

        // 2. 拒绝 SVG Logo 与非法邮箱/编码，接受真实 PNG 位图；保存后公开接口只回品牌摘要，不泄漏联系人电话与邮箱。
        var svgDataUrl = "data:image/svg+xml;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("<svg onload='alert(1)'/>"));
        var badLogo = await Assert.ThrowsAsync<ErrorException>(() => enterprise.EditAsync(
            new EnterpriseProfileInput(0, "华辰精密制造", "华辰智造", "huachen", "装备制造", svgDataUrl, "李工", "13800138000", "admin@huachen.com", "华辰智造工作区"), Ct));
        Assert.Equal(("INPUT_INVALID", "#/logoDataUrl"), (badLogo.Error.Code.Code, badLogo.Error.Pointer));

        var validPng = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a5x8AAAAASUVORK5CYII=";
        await enterprise.EditAsync(new EnterpriseProfileInput(
            0,
            " 华辰精密制造股份有限公司 ",
            " 华辰智造 ",
            " HuaChen-01 ",
            "高端装备制造",
            validPng,
            "李工",
            "+86 13800138000",
            "Admin@HuaChen.com",
            "华辰智造 · 匠心工作区",
            "请使用公司账号登录智能体工作区。"), Ct);

        var conflict = await Assert.ThrowsAsync<ErrorException>(() => enterprise.EditAsync(
            new EnterpriseProfileInput(0, "华辰精密制造", "华辰智造", null, null, null, "李工", "13800138000", "admin@huachen.com", "华辰工作区"), Ct));
        Assert.Equal(("CONFLICT", "#/revision"), (conflict.Error.Code.Code, conflict.Error.Pointer));

        var savedEnterprise = await enterprise.ViewAsync(Ct);
        Assert.Equal((1L, true, "huachen-01", "admin@huachen.com"), (savedEnterprise.Revision, savedEnterprise.Configured, savedEnterprise.Code, savedEnterprise.ContactEmail));

        var publicWeb = await Methods(browser);
        var brand = publicWeb.GetProperty("enterprise");
        Assert.Equal("华辰精密制造股份有限公司", brand.GetProperty("name").GetString());
        Assert.Equal("华辰智造", brand.GetProperty("short_name").GetString());
        Assert.Equal("huachen-01", brand.GetProperty("code").GetString());
        Assert.Equal("华辰智造 · 匠心工作区", brand.GetProperty("portal_title").GetString());
        Assert.False(brand.TryGetProperty("contact_phone", out _));
        Assert.False(brand.TryGetProperty("contact_email", out _));

        // 3. 邮箱后缀白名单与 SSO 关联域名：开启 enterpriseOnly 但域名为空时拒绝；配置白名单后非白名单邮箱无法发码。
        var emptyAllowList = await Assert.ThrowsAsync<ErrorException>(() => loginMethods.EditAsync(
            new LoginMethodsInput(0, [.. LoginMethodDocument.Default.Methods], new SsoSetting(), new TermsSetting(), new EmailLoginSetting(true, [])), Ct));
        Assert.Equal(("INPUT_INVALID", "#/email/allowedDomains"), (emptyAllowList.Error.Code.Code, emptyAllowList.Error.Pointer));

        await host.MountAsync(ConnectorsPlugin.Define("global-idp", Kun.Runtime.ScopeKey.Global, new FakeConnector()));
        await loginMethods.EditAsync(new LoginMethodsInput(
            0,
            [.. LoginMethodDocument.Default.Methods],
            new SsoSetting("huachen", null, false, ["@HuaChen.com", "sub.huachen.com"]),
            new TermsSetting(),
            new EmailLoginSetting(true, ["@HuaChen.com", "huachen.cn"])), Ct);

        var desktopMethods = await Methods(browser, Desktop);
        Assert.Equal(["huachen.com", "huachen.cn"],
            desktopMethods.GetProperty("email_policy").GetProperty("allowed_domains").EnumerateArray().Select(x => x.GetString()!));
        Assert.Equal(["huachen.com", "sub.huachen.com"],
            desktopMethods.GetProperty("sso").GetProperty("email_domains").EnumerateArray().Select(x => x.GetString()!));

        // 非白名单邮箱请求发码返回 400 INPUT_INVALID (#/identifier)，企业白名单邮箱正常发码。
        var blockedCode = await browser.Json(HttpMethod.Post, "api/identity/codes",
            new { client_id = Desktop, purpose = "login", channel = "email", identifier = "outsider@example.org" }, csrf: true);
        blockedCode.Raw.Dispose();
        Assert.Equal((HttpStatusCode.BadRequest, "INPUT_INVALID", "#/identifier"),
            (blockedCode.Status, blockedCode.Body.GetProperty("code").GetString(), blockedCode.Body.GetProperty("pointer").GetString()));

        var allowedCode = await browser.Json(HttpMethod.Post, "api/identity/codes",
            new { client_id = Desktop, purpose = "login", channel = "email", identifier = "engineer@huachen.com" }, csrf: true);
        allowedCode.Raw.Dispose();
        Assert.Equal(HttpStatusCode.OK, allowedCode.Status);
    }
}
