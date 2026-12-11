using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kun.Core.MultiTenancy;
using Kun.Identity.Abstractions;
using Kun.Security;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using static Kun.Identity.Server.Tests.AccountSupport;

namespace Kun.Identity.Server.Tests;

public sealed class OrgConsoleTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string[] Emails = ["reader@example.test"];

    [Theory]
    [InlineData(null, "group", true)]
    [InlineData(null, "company", true)]
    [InlineData(null, "dept", false)]
    [InlineData("group", "company", true)]
    [InlineData("group", "sub", true)]
    [InlineData("company", "company", false)]
    [InlineData("company", "sub", true)]
    [InlineData("sub", "dept", true)]
    [InlineData("dept", "dept", true)]
    [InlineData("dept", "company", false)]
    [InlineData("dept", "group", false)]
    [InlineData("sub", "sub", false)]
    public void 组织类型层级矩阵(string? parent, string child, bool allowed) =>
        Assert.Equal(allowed, OrgConsoleService.AllowsOrganizationType(parent, child));

    [Fact]
    public async Task 租户管理员只能管理自己的空间_组织类型与删除约束返回结构化错误()
    {
        await using var host = await Start(postgres);
        var (tenant, actor, admin) = await AdminAsync(host);
        var other = host.Tenants.Add("otherspace");
        IIdentityService identity = host.Service;
        using (host.Tenant.BeginScope(tenant))
            Assert.True(await identity.IsWorkspaceAdministratorAsync(actor, Ct));
        using (host.Tenant.BeginScope(other.Id))
            Assert.False(await identity.IsWorkspaceAdministratorAsync(actor, Ct));
        var root = await RootAsync(admin, tenant);
        var dept = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/orgs",
            new { parentId = root, orgType = "dept", name = "制造部", code = "dept.mfg" });
        Assert.Equal(HttpStatusCode.OK, dept.Status);
        var id = dept.Body.GetProperty("id").GetGuid();
        var updated = await RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/orgs/{id}",
            new { orgType = "dept", name = "制造工程部", code = "dept.mfg" });
        Assert.Equal(HttpStatusCode.OK, updated.Status);
        Assert.Equal(root, updated.Body.GetProperty("parentId").GetGuid());
        var badParent = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/orgs",
            new { parentId = id, orgType = "company", name = "非法公司", code = "company.bad" });
        Assert.Equal(HttpStatusCode.BadRequest, badParent.Status);
        Assert.Equal("INPUT_INVALID", badParent.Body.GetProperty("code").GetString());
        var crossTenant = await RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{other.Id:D}/directory");
        Assert.Equal(HttpStatusCode.Forbidden, crossTenant.Status);
        Assert.Equal("AUTHZ_DENIED", crossTenant.Body.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await RequestAsync(admin, HttpMethod.Get, $"api/integrations/audit/operations?tenantId={other.Id:D}")).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await RequestAsync(admin, HttpMethod.Delete, $"api/integrations/org-console/{tenant}/orgs/{root}")).Status);
        var create = await RequestAsync(admin, HttpMethod.Post, "api/integrations/org-console/spaces", new { code = "cross", name = "额外空间" });
        Assert.Equal(HttpStatusCode.Forbidden, create.Status);
        var wrongMember = host.NewBrowser();
        var principal = ConnectionHarness.MakePrincipal(actor.ToString("D"), other.Id.ToString("D"), PrincipalKind.User, null, Guid.NewGuid());
        Authenticate(wrongMember.Http, principal);
        Assert.Equal(HttpStatusCode.Forbidden, (await RequestAsync(wrongMember.Http, HttpMethod.Get, $"api/integrations/org-console/{other.Id:D}/directory")).Status);

        var pos = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/positions",
            new { organizationId = id, name = "工艺工程师", code = "pos.eng", isResponsible = true, isDefault = false });
        Assert.Equal(HttpStatusCode.OK, pos.Status);
        var posId = pos.Body.GetProperty("id").GetGuid();
        var createdMember = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/members",
            new { identifier = "worker1", displayName = "员工甲", organizationId = root });
        Assert.Equal(HttpStatusCode.OK, createdMember.Status);
        var memberId = createdMember.Body.GetProperty("membershipId").GetGuid();
        var bound = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/members/batch",
            new { action = "bind_node", membershipIds = new[] { memberId }, organizationId = id, positionId = posId });
        Assert.Equal(HttpStatusCode.OK, bound.Status);
        var posMembers = await RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/members?orgId={id}&positionId={posId}");
        Assert.Single(posMembers.Body.GetProperty("items").EnumerateArray());
        var unbound = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/members/batch",
            new { action = "unbind_node", membershipIds = new[] { memberId }, organizationId = id, positionId = posId });
        Assert.Equal(HttpStatusCode.OK, unbound.Status);
        var posMembersAfter = await RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/members?orgId={id}&positionId={posId}");
        Assert.Empty(posMembersAfter.Body.GetProperty("items").EnumerateArray());
        var stillActive = await RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/members?orgId={root}");
        Assert.Contains(stillActive.Body.GetProperty("items").EnumerateArray(), m => m.GetProperty("membershipId").GetGuid() == memberId);

        var roleSaved = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/rbac/roles",
            new { code = "role.pos.qa", name = "质检岗角色", category = "position", dataScope = "dept", description = "质检放行附加权限" });
        Assert.Equal(HttpStatusCode.OK, roleSaved.Status);
        Assert.Equal("质检放行附加权限", roleSaved.Body.GetProperty("description").GetString());
    }

    [Fact]
    public async Task 没有邮件连接时仍创建有效邀请_内置服务可查且不可删除()
    {
        await using var host = await Start(postgres);
        var (tenant, _, admin) = await AdminAsync(host);
        var root = await RootAsync(admin, tenant);
        var sent = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/invitations",
            new { kind = "email", emails = Emails, organizationId = root });
        Assert.Equal(HttpStatusCode.OK, sent.Status);
        var invite = sent.Body.GetProperty("items")[0];
        Assert.False(invite.GetProperty("emailDelivered").GetBoolean());
        Assert.NotEmpty(invite.GetProperty("emailError").GetString()!);
        var token = Token(invite);
        var resolved = await RequestAsync(host.NewBrowser().Http, HttpMethod.Get, $"api/identity/invitations/{token}");
        Assert.Equal("ready", resolved.Body.GetProperty("status").GetString());
        var revoked = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/invitations/{invite.GetProperty("id").GetGuid()}/revoke");
        Assert.Equal(HttpStatusCode.NoContent, revoked.Status);
        var after = await RequestAsync(host.NewBrowser().Http, HttpMethod.Get, $"api/identity/invitations/{token}");
        Assert.Equal("revoked", after.Body.GetProperty("status").GetString());

        var list = await RequestAsync(admin, HttpMethod.Get, "api/integrations/agent-services");
        Assert.Equal(4, list.Body.GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, (await RequestAsync(admin, HttpMethod.Delete, "api/integrations/agent-services/mainWorkspace")).Status);
        var added = await RequestAsync(admin, HttpMethod.Post, "api/integrations/agent-services", new { code = "inspection", name = "质检服务", agentName = "inspection", description = "样品巡检" });
        Assert.Equal(HttpStatusCode.OK, added.Status);
        Assert.Equal("custom", added.Body.GetProperty("type").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await RequestAsync(admin, HttpMethod.Delete, "api/integrations/agent-services/" + added.Body.GetProperty("id").GetString())).Status);
    }

    [Fact]
    public async Task 没有Redis时通知仍在进程内推送并支持标记已读()
    {
        await using var host = await Start(postgres);
        var (_, _, admin) = await AdminAsync(host);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        using var stream = await admin.GetAsync("api/integrations/notifications/stream", HttpCompletionOption.ResponseHeadersRead, ct);
        using var events = new StreamReader(await stream.Content.ReadAsStreamAsync(ct));
        Assert.Equal("event: connected", await events.ReadLineAsync(ct));
        Assert.Equal("data: {\"ok\":true}", await events.ReadLineAsync(ct));
        Assert.Equal("", await events.ReadLineAsync(ct));
        var sent = await RequestAsync(admin, HttpMethod.Post, "api/integrations/notifications/simulate", new { title = "测试通知", category = "security" });
        Assert.Equal(HttpStatusCode.OK, sent.Status);
        var id = sent.Body.GetProperty("id").GetGuid();
        Assert.Equal("event: notification", await events.ReadLineAsync(ct));
        Assert.Contains(id.ToString("D"), (await events.ReadLineAsync(ct))!, StringComparison.Ordinal);
        var unread = await RequestAsync(admin, HttpMethod.Get, "api/integrations/notifications?unreadOnly=true");
        Assert.Equal(1, unread.Body.GetProperty("unreadCount").GetInt32());
        Assert.Equal(HttpStatusCode.NoContent, (await RequestAsync(admin, HttpMethod.Post, $"api/integrations/notifications/{id:D}/read")).Status);
        var read = await RequestAsync(admin, HttpMethod.Get, "api/integrations/notifications?unreadOnly=true");
        Assert.Equal(0, read.Body.GetProperty("unreadCount").GetInt32());
        Assert.Empty(read.Body.GetProperty("items").EnumerateArray());
    }

    internal static Task<AccountsHost.Running> Start(PostgresFixture postgres, string? redis = null, Action<WebApplicationBuilder>? setup = null) =>
        AccountsHost.Start(postgres, redis: redis, configure: builder =>
        {
            builder.Services.AddDeliveryIntegrations();
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddSingleton<ICurrentUser, TestGatewayCurrentUser>();
            builder.Services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, TestGatewayAuthHandler>(TestGatewayAuthHandler.SchemeName, _ => { });
            builder.Services.AddSingleton<IStartupFilter, OperationsGateway>();
            setup?.Invoke(builder);
        }, mapEndpoints: app => app.MapDeliveryIntegrations(() => throw new InvalidOperationException("测试请求使用租户管理员。")));

    internal static async Task<(Guid Tenant, Guid Actor, HttpClient Client)> AdminAsync(AccountsHost.Running host)
    {
        var tenant = host.Tenants.Add("factory", name: "制造企业");
        var (person, _) = await CreatePerson(host, "空间管理员");
        var member = await Join(host, tenant, person.Id, "空间管理员", admin: true);
        var browser = host.NewBrowser();
        Authenticate(browser.Http, ConnectionHarness.MakePrincipal(person.Id.ToString("D"), tenant.Id.ToString("D"),
            PrincipalKind.User, member.Id.ToString("D"), Guid.NewGuid()));
        return (tenant.Id, person.Id, browser.Http);
    }

    internal static async Task<Guid> RootAsync(HttpClient client, Guid tenant)
    {
        var spaces = await RequestAsync(client, HttpMethod.Get, "api/integrations/org-console/spaces");
        Assert.Equal(HttpStatusCode.OK, spaces.Status);
        Assert.Equal(tenant, Assert.Single(spaces.Body.GetProperty("items").EnumerateArray()).GetProperty("tenantId").GetGuid());
        var directory = await RequestAsync(client, HttpMethod.Get, $"api/integrations/org-console/{tenant}/directory");
        return Assert.Single(directory.Body.GetProperty("organizations").EnumerateArray()).GetProperty("id").GetGuid();
    }

    internal static string Token(JsonElement invite) => new Uri(invite.GetProperty("inviteUrl").GetString()!).Query["?token=".Length..];

    internal static void Authenticate(HttpClient client, Principal principal) => client.DefaultRequestHeaders.Add(TestGatewayAuthHandler.HeaderName,
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new TestGatewayEnvelope(principal, []))));

    internal static async Task<(HttpStatusCode Status, JsonElement Body)> RequestAsync(HttpClient client, HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await client.SendAsync(request, Ct);
        var value = await response.Content.ReadAsStringAsync(Ct);
        if (value.Length == 0) return (response.StatusCode, default);
        using var json = JsonDocument.Parse(value);
        return (response.StatusCode, json.RootElement.Clone());
    }

    private sealed class OperationsGateway : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (http, nextRequest) =>
            {
                if (!http.Request.Path.StartsWithSegments("/api/integrations"))
                {
                    await nextRequest(http);
                    return;
                }
                var auth = await http.AuthenticateAsync(TestGatewayAuthHandler.SchemeName);
                if (auth.Succeeded) http.User = auth.Principal;
                var tenant = Guid.TryParse(http.User.FindFirst("tenant_id")?.Value, out var id) ? id : (Guid?)null;
                using var scope = http.RequestServices.GetRequiredService<ITenantContext>().BeginScope(tenant);
                await nextRequest(http);
            });
            next(app);
        };
    }
}
