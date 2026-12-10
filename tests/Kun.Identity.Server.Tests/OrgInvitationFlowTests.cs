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
}
