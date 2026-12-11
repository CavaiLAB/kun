using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using static Kun.Identity.Server.Tests.AccountSupport;
using static Kun.Identity.Server.Tests.OrgConsoleTests;

namespace Kun.Identity.Server.Tests;

public sealed class OrgInvitationFlowTests(PostgresFixture postgres, RedisFixture redis) : IClassFixture<PostgresFixture>, IClassFixture<RedisFixture>
{
    private const string Address = "invitee@example.test";
    private static readonly string[] Emails = [Address];

    [Fact]
    public async Task 邮件邀请经验证码提交_等待期间不能登录_审批后建档并实时通知_审计能检测篡改()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        var ct = deadline.Token;
        using var smtp = new TcpListener(IPAddress.Loopback, 0);
        smtp.Start();
        await using var host = await Start(postgres, redis.ConnectionString, builder =>
        {
            builder.Configuration["Identity:Channels:Email:Enabled"] = "true";
            builder.Configuration["Identity:Channels:Email:Host"] = "127.0.0.1";
            builder.Configuration["Identity:Channels:Email:Port"] = ((IPEndPoint)smtp.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
            builder.Configuration["Identity:Channels:Email:Security"] = "Local";
            builder.Configuration["Identity:Channels:Email:From"] = "notice@example.test";
        });
        var (tenant, _, admin) = await AdminAsync(host);
        var org = await RootAsync(admin, tenant);
        var directory = await RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/directory");
        var pos = directory.Body.GetProperty("positions").EnumerateArray().Single(x => x.GetProperty("isDefault").GetBoolean()).GetProperty("id").GetGuid();
        var roles = await RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/rbac");
        var role = roles.Body.GetProperty("roles").EnumerateArray().Single(x => x.GetProperty("code").GetString() == "role.space_member").GetProperty("id").GetGuid();

        var inviteMail = IntegrationMailTransportTests.ReceiveAsync(smtp, ct);
        var created = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/invitations",
            new { kind = "email", emails = Emails, organizationId = org, positionId = pos, roleId = role, customMessage = "<欢迎>" });
        Assert.Equal(HttpStatusCode.OK, created.Status);
        var invite = created.Body.GetProperty("items")[0];
        Assert.True(invite.GetProperty("emailDelivered").GetBoolean());
        var token = Token(invite);
        using (var delivered = await inviteMail)
        {
            Assert.Equal(Address, delivered.To.Mailboxes.Single().Address);
            Assert.Contains(token, delivered.HtmlBody, StringComparison.Ordinal);
            Assert.Contains("&lt;欢迎&gt;", delivered.HtmlBody, StringComparison.Ordinal);
        }
        Assert.NotEqual(token, await host.Text("SELECT invite_token FROM plugin_qian_identity.org_invitations"));

        var browser = host.NewBrowser();
        var guestPath = $"api/identity/invitations/{token}";
        var ready = await browser.Http.GetAsync(guestPath, ct);
        using (ready)
        {
            Assert.True(ready.Headers.CacheControl?.NoStore);
            using var body = JsonDocument.Parse(await ready.Content.ReadAsStringAsync(ct));
            Assert.Equal("ready", body.RootElement.GetProperty("status").GetString());
            Assert.Equal(Address, body.RootElement.GetProperty("lockedEmail").GetString());
        }
        using (var csrf = await browser.Post(guestPath + "/send-code", new { email = Address }, csrf: false))
            Assert.Equal(HttpStatusCode.BadRequest, csrf.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.Json(HttpMethod.Post, guestPath + "/send-code", new { email = "other@example.test" })).Status);

        var codeMail = IntegrationMailTransportTests.ReceiveAsync(smtp, ct);
        var challenge = await browser.Json(HttpMethod.Post, guestPath + "/send-code", new { email = Address });
        Assert.Equal(HttpStatusCode.OK, challenge.Status);
        Assert.Equal(300, challenge.Body.GetProperty("expires_in").GetInt32());
        Assert.False(challenge.Body.TryGetProperty("code", out _));
        using var codeMessage = await codeMail;
        var match = Regex.Match(codeMessage.HtmlBody ?? "", @"<strong>(\d{6})</strong>", RegexOptions.CultureInvariant);
        Assert.True(match.Success);
        var challengeId = challenge.Body.GetProperty("challenge_id").GetString();

        using var adminStream = await admin.GetAsync("api/integrations/notifications/stream", HttpCompletionOption.ResponseHeadersRead, ct);
        Assert.Equal("text/event-stream", adminStream.Content.Headers.ContentType?.MediaType);
        using var adminEvents = new StreamReader(await adminStream.Content.ReadAsStreamAsync(ct));
        Assert.Equal("event: connected", await adminEvents.ReadLineAsync(ct));
        Assert.Equal("data: {\"ok\":true}", await adminEvents.ReadLineAsync(ct));
        Assert.Equal("", await adminEvents.ReadLineAsync(ct));
        var badCode = match.Groups[1].Value == "000000" ? "111111" : "000000";
        var denied = await browser.Json(HttpMethod.Post, guestPath + "/apply",
            new { email = Address, challenge_id = challengeId, code = badCode, display_name = "读者", password = Password });
        Assert.Equal(HttpStatusCode.BadRequest, denied.Status);
        var applied = await browser.Json(HttpMethod.Post, guestPath + "/apply",
            new { email = Address, challenge_id = challengeId, code = match.Groups[1].Value, display_name = "读者", password = Password, remark = "现场调试" });
        Assert.Equal(HttpStatusCode.OK, applied.Status);
        Assert.Equal("pending_approval", applied.Body.GetProperty("status").GetString());
        var application = applied.Body.GetProperty("application_id").GetGuid();
        Assert.Equal("event: notification", await adminEvents.ReadLineAsync(ct));
        Assert.Contains("invitations", (await adminEvents.ReadLineAsync(ct))!, StringComparison.Ordinal);
        Assert.Equal("", await adminEvents.ReadLineAsync(ct));
        var replay = await browser.Json(HttpMethod.Post, guestPath + "/apply",
            new { email = Address, challenge_id = challengeId, code = match.Groups[1].Value, display_name = "读者", password = Password });
        Assert.Equal(HttpStatusCode.BadRequest, replay.Status);
        Assert.Equal("0", await host.Text("SELECT count(*) FROM plugin_qian_identity.memberships WHERE person_id = (SELECT person_id FROM plugin_qian_identity.org_join_applications WHERE id = @app)", ("app", application)));

        var pending = await browser.Json(HttpMethod.Post, "api/identity/login", new { client_id = "web", identifier = Address, password = Password });
        Assert.Equal(HttpStatusCode.OK, pending.Status);
        Assert.Equal("pending_approval", pending.Body.GetProperty("status").GetString());
        var pendingChoice = Assert.Single(pending.Body.GetProperty("choices").EnumerateArray());
        Assert.True(pendingChoice.GetProperty("pending").GetBoolean());
        Assert.Equal(application, pendingChoice.GetProperty("application_id").GetGuid());
        Assert.Equal("制造企业", pendingChoice.GetProperty("organization_name").GetString());
        Assert.Equal("默认成员岗", pendingChoice.GetProperty("position_name").GetString());
        Assert.False(pending.Body.TryGetProperty("ticket", out _));
        Assert.False(browser.HasAccountCookie);

        using var waitingStream = await browser.Http.GetAsync(guestPath + "/events", HttpCompletionOption.ResponseHeadersRead, ct);
        using var guestEvents = new StreamReader(await waitingStream.Content.ReadAsStreamAsync(ct));
        Assert.Equal("event: status", await guestEvents.ReadLineAsync(ct));
        Assert.Equal("data: {\"status\":\"pending_approval\"}", await guestEvents.ReadLineAsync(ct));
        Assert.Equal("", await guestEvents.ReadLineAsync(ct));

        // 另一个订阅实例只能通过 Redis 收到这次审批。
        var peerServices = new ServiceCollection().AddSingleton(host.Services.GetRequiredService<IConnectionMultiplexer>()).BuildServiceProvider();
        await using var peer = new NotificationPushHub(peerServices);
        using var remote = await peer.SubscribeAsync(tenant.ToString("D"), true, x => x.InvitationHash == OrgConsoleService.Hash(token), ct);
        var approvalMail = IntegrationMailTransportTests.ReceiveAsync(smtp, ct);
        var approved = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/applications/{application}/approve", new { reviewNote = "已通过" });
        Assert.Equal(HttpStatusCode.OK, approved.Status);
        Assert.Equal("approved", approved.Body.GetProperty("status").GetString());
        var member = approved.Body.GetProperty("membershipId").GetGuid();
        using (var mail = await approvalMail) Assert.Contains("已获批准", mail.Subject, StringComparison.Ordinal);
        Assert.Equal("event: status", await guestEvents.ReadLineAsync(ct));
        Assert.Equal("data: {\"status\":\"approved\"}", await guestEvents.ReadLineAsync(ct));
        Assert.Equal("approved", (await remote.Channel.Reader.ReadAsync(ct)).Status);
        await peerServices.DisposeAsync();

        Assert.Equal("2", await host.Text("SELECT count(*) FROM plugin_qian_identity.member_relations WHERE membership_id = @member AND is_primary", ("member", member)));
        Assert.Equal(Address, await host.Text("SELECT email FROM plugin_qian_identity.user_profiles WHERE membership_id = @member", ("member", member)));
        Assert.Equal("active", await host.Text("SELECT status FROM plugin_qian_identity.memberships WHERE id = @member", ("member", member)));
        Assert.StartsWith("$argon2id$", await host.Text("SELECT password_hash FROM plugin_qian_identity.persons WHERE id = (SELECT person_id FROM plugin_qian_identity.memberships WHERE id = @member)", ("member", member)), StringComparison.Ordinal);

        var loggedIn = await browser.Json(HttpMethod.Post, "api/identity/login", new { client_id = "web", identifier = Address, password = Password });
        Assert.Equal(HttpStatusCode.OK, loggedIn.Status);
        Assert.Equal("authenticated", loggedIn.Body.GetProperty("status").GetString());
        Assert.True(browser.HasAccountCookie);
        using var consentRedirect = await browser.Authorize(QueryHelpers.AddQueryString("connect/authorize", new Dictionary<string, string?>
        {
            ["client_id"] = "mobile",
            ["redirect_uri"] = host.Issuer + "mobile-callback",
            ["response_type"] = "code",
            ["scope"] = "openid qian.api",
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32)),
            ["nonce"] = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(24))
        }), decision: null);
        var consentPage = Assert.NotNull(AccountsHost.Browser.ConsentPage(consentRedirect));
        var consent = await browser.Consent(consentPage.Flow);
        Assert.Equal(HttpStatusCode.OK, consent.Status);
        Assert.Equal("制造企业", consent.Body.GetProperty("tenant_name").GetString());
        Assert.Equal("制造企业", consent.Body.GetProperty("organization_name").GetString());
        Assert.Equal("默认成员岗", consent.Body.GetProperty("position_name").GetString());
        Assert.Equal(Address, consent.Body.GetProperty("email").GetString());

        var logins = await RequestAsync(admin, HttpMethod.Get, "api/integrations/audit/logins?status=succeeded");
        Assert.Equal(HttpStatusCode.OK, logins.Status);
        Assert.Contains(logins.Body.GetProperty("items").EnumerateArray(), x => x.GetProperty("outcome").GetString() == "succeeded");
        var duplicate = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/applications/{application}/approve", new { });
        Assert.Equal(member, duplicate.Body.GetProperty("membershipId").GetGuid());

        var audit = await RequestAsync(admin, HttpMethod.Get, "api/integrations/audit/overview");
        Assert.True(audit.Body.GetProperty("chainValid").GetBoolean());
        var operations = await RequestAsync(admin, HttpMethod.Get, "api/integrations/audit/operations");
        Assert.Equal(3, operations.Body.GetProperty("total").GetInt32());
        foreach (var entry in operations.Body.GetProperty("items").EnumerateArray())
        {
            var json = entry.GetProperty("payloadJson").GetString()!;
            Assert.DoesNotContain(Address, json, StringComparison.Ordinal);
            Assert.DoesNotContain(token, json, StringComparison.Ordinal);
            Assert.DoesNotContain(Password, json, StringComparison.Ordinal);
            var payload = FormattableString.Invariant($"{entry.GetProperty("previousHash").GetString()}|{entry.GetProperty("sequence").GetInt64()}|{entry.GetProperty("occurredAt").GetDateTimeOffset().ToUnixTimeMilliseconds()}|{entry.GetProperty("actor").GetString()}|{entry.GetProperty("action").GetString()}|{json}");
            Assert.Equal("sha256:" + OrgConsoleService.Hash(payload), entry.GetProperty("entryHash").GetString());
        }
        await host.Exec("UPDATE plugin_qian_identity.operation_audit_entries SET summary = '修改过的摘要' WHERE sequence = 2");
        Assert.False((await RequestAsync(admin, HttpMethod.Get, "api/integrations/audit/overview")).Body.GetProperty("chainValid").GetBoolean());
    }

    [Fact]
    public async Task 部门邀请配置生成八位邀请码_按层级返回可选子部门_无下级时为空_免审批可直接加入选定子部门()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        var ct = deadline.Token;
        using var smtp = new TcpListener(IPAddress.Loopback, 0);
        smtp.Start();
        await using var host = await Start(postgres, redis.ConnectionString, builder =>
        {
            builder.Configuration["Identity:Channels:Email:Enabled"] = "true";
            builder.Configuration["Identity:Channels:Email:Host"] = "127.0.0.1";
            builder.Configuration["Identity:Channels:Email:Port"] = ((IPEndPoint)smtp.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
            builder.Configuration["Identity:Channels:Email:Security"] = "Local";
            builder.Configuration["Identity:Channels:Email:From"] = "notice@example.test";
        });
        var (tenant, _, admin) = await AdminAsync(host);
        var rootCompany = await RootAsync(admin, tenant);

        // 创建层级：公司(rootCompany) -> 研发中心(rdDept) -> 芯片架构组(chipTeam)，以及无子部门的市场部(mktDept)
        var rdRes = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/orgs",
            new { parentId = rootCompany, orgType = "dept", name = "研发中心", code = "dept.rd" });
        Assert.Equal(HttpStatusCode.OK, rdRes.Status);
        var rdDept = rdRes.Body.GetProperty("id").GetGuid();
        // 部门 ID 创建后锁定不可修改
        var mutateCode = await RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/orgs/{rdDept}",
            new { orgType = "dept", name = "研发中心", code = "dept.rd.changed" });
        Assert.Equal(HttpStatusCode.BadRequest, mutateCode.Status);

        var chipRes = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/orgs",
            new { parentId = rdDept, orgType = "dept", name = "芯片架构组", code = "dept.chip" });
        var chipTeam = chipRes.Body.GetProperty("id").GetGuid();

        var mktRes = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/orgs",
            new { parentId = rootCompany, orgType = "dept", name = "市场部", code = "dept.mkt" });
        var mktDept = mktRes.Body.GetProperty("id").GetGuid();

        // 保存全局邀请配置
        var globalRes = await RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/invitations/global-settings",
            new { enabled = true, allowAllMembers = true, nonAdminScope = "specified", specifiedOrgIds = new[] { rootCompany }, nonAdminExpiresDays = 7, nonAdminRequireApproval = false });
        Assert.Equal(HttpStatusCode.OK, globalRes.Status);
        Assert.Equal(7, globalRes.Body.GetProperty("nonAdminExpiresDays").GetInt32());

        // 1. 叶子部门（市场部，下方无任何子部门）开启邀请：返回 8 位邀请码，且 selectableDepartments 为空数组
        var leafCfg = await RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/invitations/department-settings",
            new { organizationId = mktDept, enabled = true, expiresDays = 14, requireApproval = true, rotate = true });
        Assert.Equal(HttpStatusCode.OK, leafCfg.Status);
        var leafCode = leafCfg.Body.GetProperty("inviteCode").GetString()!;
        Assert.Matches(@"^[A-Z0-9]{4} [A-Z0-9]{4}$", leafCode);

        var browser = host.NewBrowser();
        var byCodeRes = await browser.Http.GetAsync($"api/identity/invitations/by-code/{leafCode.Replace(" ", "", StringComparison.Ordinal)}", ct);
        Assert.Equal(HttpStatusCode.OK, byCodeRes.StatusCode);
        using var byCodeDoc = JsonDocument.Parse(await byCodeRes.Content.ReadAsStringAsync(ct));
        var leafToken = byCodeDoc.RootElement.GetProperty("token").GetString()!;

        using var leafViewRes = await browser.Http.GetAsync($"api/identity/invitations/{leafToken}", ct);
        using var leafViewDoc = JsonDocument.Parse(await leafViewRes.Content.ReadAsStringAsync(ct));
        Assert.Empty(leafViewDoc.RootElement.GetProperty("selectableDepartments").EnumerateArray());

        // 2. 公司级（rootCompany，下方含多级子部门）开启免审批邀请：返回全部下级部门，受邀人可选择加入芯片架构组并立即生效
        var companyCfg = await RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/invitations/department-settings",
            new { organizationId = rootCompany, enabled = true, expiresDays = 42, requireApproval = false, rotate = true });
        Assert.Equal(HttpStatusCode.OK, companyCfg.Status);
        var companyToken = Token(companyCfg.Body);

        using var companyViewRes = await browser.Http.GetAsync($"api/identity/invitations/{companyToken}", ct);
        using var companyViewDoc = JsonDocument.Parse(await companyViewRes.Content.ReadAsStringAsync(ct));
        Assert.False(companyViewDoc.RootElement.GetProperty("requireApproval").GetBoolean());
        var selectable = companyViewDoc.RootElement.GetProperty("selectableDepartments").EnumerateArray().ToArray();
        Assert.Equal(3, selectable.Length);
        Assert.Contains(selectable, x => x.GetProperty("id").GetGuid() == chipTeam && x.GetProperty("parentId").GetGuid() == rdDept);

        // 试图越权选择不在当前邀请部门子树下的组织（例如对市场部邀请提交研发中心 ID）会被拒绝
        var mail1 = IntegrationMailTransportTests.ReceiveAsync(smtp, ct);
        var ch1 = await browser.Json(HttpMethod.Post, $"api/identity/invitations/{leafToken}/send-code", new { email = "cross@example.test" });
        using var msg1 = await mail1;
        var code1 = Regex.Match(msg1.HtmlBody ?? "", @"<strong>(\d{6})</strong>", RegexOptions.CultureInvariant).Groups[1].Value;
        var badSubtree = await browser.Json(HttpMethod.Post, $"api/identity/invitations/{leafToken}/apply",
            new { email = "cross@example.test", challenge_id = ch1.Body.GetProperty("challenge_id").GetString(), code = code1, display_name = "越界者", password = Password, organization_id = chipTeam });
        Assert.Equal(HttpStatusCode.BadRequest, badSubtree.Status);

        // 在公司邀请下选择二级子部门「芯片架构组」提交，免审批直接成为正式成员并归属芯片架构组
        var mail2 = IntegrationMailTransportTests.ReceiveAsync(smtp, ct);
        var ch2 = await browser.Json(HttpMethod.Post, $"api/identity/invitations/{companyToken}/send-code", new { email = "chip.eng@example.test" });
        using var msg2 = await mail2;
        var code2 = Regex.Match(msg2.HtmlBody ?? "", @"<strong>(\d{6})</strong>", RegexOptions.CultureInvariant).Groups[1].Value;
        var directJoin = await browser.Json(HttpMethod.Post, $"api/identity/invitations/{companyToken}/apply",
            new { email = "chip.eng@example.test", challenge_id = ch2.Body.GetProperty("challenge_id").GetString(), code = code2, display_name = "林架构", password = Password, organization_id = chipTeam });
        Assert.Equal(HttpStatusCode.OK, directJoin.Status);
        Assert.Equal("approved", directJoin.Body.GetProperty("status").GetString());
        Assert.Equal("芯片架构组", directJoin.Body.GetProperty("organization_name").GetString());

        // 链接邀请保持可复用，后续成员依然可以继续访问
        using var stillReadyRes = await browser.Http.GetAsync($"api/identity/invitations/{companyToken}", ct);
        using var stillReadyDoc = JsonDocument.Parse(await stillReadyRes.Content.ReadAsStringAsync(ct));
        Assert.Equal("ready", stillReadyDoc.RootElement.GetProperty("status").GetString());
    }
}
