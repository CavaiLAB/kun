using System.Net;
using System.Text;
using System.Text.Json;
using Kun.Identity.Abstractions;
using Kun.Security;
using Kun.Testing.Containers;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server.Tests;

// 连接器代持授权（S1-IDP-049）：断开与收回、密钥库删不掉的后台重试、租户启用状态与关掉即收回（D25.12）、
// 成员删除连带收回 vs 停用/锁定、经网关主体与权限边界、管理员列表 D25.15 / D25.16 与登记变更检测。
public sealed class ConnectionManagementTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => ConnectionSupport.Ct;

    [Fact]
    public async Task 断开与收回_先吊销刷新再访问_失败与不支持都照删_密钥删不掉回503且后台重试完成()
    {
        await using var harness = await ConnectionHarness.StartAsync(postgres);
        var accountContract = DirectoryAgentContract.Load(ConnectionContractTests.AccountPath);
        await harness.EnableConnectorAsync(harness.Alice);

        var aliceBrowser = await harness.SignedInBrowserAsync(harness.Alice.Phone, harness.Alpha.Id);
        // 没有连接时断开回 404。
        var (missingStatus, _, r0) = await aliceBrowser.Json(HttpMethod.Post, "api/identity/connections/example-mcp:disconnect");
        r0.Dispose();
        Assert.Equal(HttpStatusCode.NotFound, missingStatus);

        // 1. 正常断开：先吊销 refresh_token 再 access_token，删除密钥与记录，回 revoked，记 connection.disconnect 审计。
        await harness.BeginAndApproveCallbackAsync(aliceBrowser, "example-mcp");
        var grantId1 = Guid.Parse(await harness.Host.Text("SELECT id::text FROM plugin_qian_identity.connection_grants"));
        var (discStatus, discBody, r1) = await aliceBrowser.Json(HttpMethod.Post, "api/identity/connections/example-mcp:disconnect");
        r1.Dispose();
        Assert.Equal(HttpStatusCode.OK, discStatus);
        Assert.Empty(accountContract.Validate(accountContract.Document["components"]!["schemas"]!["RevocationResult"]!, discBody));
        Assert.Equal("revoked", discBody.GetProperty("upstream_revocation").GetString());
        var revokes = harness.Upstream.Revocations.ToArray();
        Assert.Equal(2, revokes.Length);
        Assert.Equal("refresh_token", revokes[0].TokenTypeHint);
        Assert.Equal("access_token", revokes[1].TokenTypeHint);
        Assert.Equal(0, harness.Secrets.TenantReferenceCount);
        Assert.Equal("0", await harness.Host.Text("SELECT COUNT(*) FROM plugin_qian_identity.connection_grants"));
        var discAudit = Assert.Single(await harness.ConnectionAuditsAsync(), r => r.CapabilityId == ConnectionAudit.DisconnectCapability);
        Assert.Equal(harness.Alice.Member.Id.ToString("D"), discAudit.OnBehalfOf);
        Assert.Equal(grantId1, discAudit.Payload.GetProperty("grantId").GetGuid());
        Assert.Equal("revoked", discAudit.Payload.GetProperty("upstreamRevocation").GetString());

        // 2. 上游吊销失败（500）：本地照删，回 failed。
        await harness.BeginAndApproveCallbackAsync(aliceBrowser, "example-mcp");
        harness.Upstream.FailRevocation = true;
        var (failRevStatus, failRevBody, r2) = await aliceBrowser.Json(HttpMethod.Post, "api/identity/connections/example-mcp:disconnect");
        r2.Dispose();
        Assert.Equal(HttpStatusCode.OK, failRevStatus);
        Assert.Equal("failed", failRevBody.GetProperty("upstream_revocation").GetString());
        Assert.Equal(0, harness.Secrets.TenantReferenceCount);
        Assert.Equal("0", await harness.Host.Text("SELECT COUNT(*) FROM plugin_qian_identity.connection_grants"));
        harness.Upstream.FailRevocation = false;

        // 3. 密钥库删除失败：回 503 UNAVAILABLE，记录停在 disconnecting（成员列表显示 not_connected，管理员列表显示 disconnecting，connected_members=0），
        //    此时未写断开审计；密钥库恢复后，后台处理器完成删除并写恰好一条断开审计。
        await harness.BeginAndApproveCallbackAsync(aliceBrowser, "example-mcp");
        var grantId3 = Guid.Parse(await harness.Host.Text("SELECT id::text FROM plugin_qian_identity.connection_grants"));
        var auditCountBefore = (await harness.ConnectionAuditsAsync()).Count(r => r.CapabilityId == ConnectionAudit.DisconnectCapability);
        harness.Secrets.FailDeletes = true;
        var (unavailStatus, unavailBody, r3) = await aliceBrowser.Json(HttpMethod.Post, "api/identity/connections/example-mcp:disconnect");
        r3.Dispose();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailStatus);
        Assert.Equal("UNAVAILABLE", unavailBody.GetProperty("code").GetString());
        Assert.Equal("disconnecting", await harness.Host.Text("SELECT status FROM plugin_qian_identity.connection_grants WHERE id = @id", ("id", grantId3)));
        Assert.Equal(auditCountBefore, (await harness.ConnectionAuditsAsync()).Count(r => r.CapabilityId == ConnectionAudit.DisconnectCapability));

        // 成员列表显示 not_connected（契约 §5.3）。
        var (_, memListBody, r4) = await aliceBrowser.Json(HttpMethod.Get, "api/identity/connections");
        r4.Dispose();
        Assert.Equal("not_connected", memListBody.GetProperty("items")[0].GetProperty("status").GetString());

        // 管理员连接器列表 connected_members 不算 disconnecting（D25.16）；成员连接列表显示 disconnecting。
        var adminClient = harness.GatewayMemberClient(harness.Alice, ConnectionGatewayEndpoints.ReadPermission, ConnectionGatewayEndpoints.ManagePermission);
        using (var connListResp = await adminClient.GetAsync("/api/connections/admin/connectors", Ct))
        using (var connListDoc = JsonDocument.Parse(await connListResp.Content.ReadAsStringAsync(Ct)))
            Assert.Equal(0, connListDoc.RootElement.GetProperty("items")[0].GetProperty("connected_members").GetInt64());
        using (var grantsResp = await adminClient.GetAsync("/api/connections/admin/grants", Ct))
        using (var grantsDoc = JsonDocument.Parse(await grantsResp.Content.ReadAsStringAsync(Ct)))
            Assert.Equal("disconnecting", grantsDoc.RootElement.GetProperty("items")[0].GetProperty("status").GetString());

        // 恢复密钥库并推进时钟，后台重试完成删除并记一条断开审计。
        harness.Secrets.FailDeletes = false;
        harness.Host.Clock.Advance(TimeSpan.FromSeconds(5));
        // 常驻处理器可能已经领到同一条；以存储、授权和唯一审计的最终状态验收。
        await harness.Host.Service.Connections.ProcessPendingRevocationsAsync(10, Ct);
        Assert.Equal("0", await harness.Host.Text("SELECT COUNT(*) FROM plugin_qian_identity.connection_grants"));
        Assert.Equal(0, harness.Secrets.TenantReferenceCount);
        Assert.Equal(auditCountBefore + 1, (await harness.ConnectionAuditsAsync()).Count(r => r.CapabilityId == ConnectionAudit.DisconnectCapability));
    }

    [Fact]
    public async Task 对方没有吊销端点回unsupported_管理员收回记审计且跨租户404()
    {
        await using var harness = await ConnectionHarness.StartAsync(postgres, upstream => upstream.SupportRevocation = false);
        await harness.EnableConnectorAsync(harness.Alice);
        var bobBrowser = await harness.SignedInBrowserAsync(harness.Bob.Phone, harness.Alpha.Id);
        await harness.BeginAndApproveCallbackAsync(bobBrowser, "example-mcp");
        var grantId = Guid.Parse(await harness.Host.Text("SELECT id::text FROM plugin_qian_identity.connection_grants"));

        // Beta 租户管理员拿着 Alpha 的 grantId 收回 -> 404 NOT_FOUND（RLS + 租户隔离）。
        var betaAdmin = harness.GatewayMemberClient(harness.BetaUser, ConnectionGatewayEndpoints.ManagePermission);
        using (var foreignResp = await betaAdmin.PostAsync($"/api/connections/admin/grants/{grantId:D}:revoke", null, Ct))
            Assert.Equal(HttpStatusCode.NotFound, foreignResp.StatusCode);

        // Alpha 管理员收回：回 unsupported，本地已删，记 connection.revoke（reason=admin，actor=管理员，on_behalf_of=被收回成员）。
        var alphaAdmin = harness.GatewayMemberClient(harness.Alice, ConnectionGatewayEndpoints.ManagePermission);
        using var revokeResp = await alphaAdmin.PostAsync($"/api/connections/admin/grants/{grantId:D}:revoke", null, Ct);
        Assert.Equal(HttpStatusCode.OK, revokeResp.StatusCode);
        using var revokeDoc = JsonDocument.Parse(await revokeResp.Content.ReadAsStringAsync(Ct));
        Assert.Equal("unsupported", revokeDoc.RootElement.GetProperty("upstream_revocation").GetString());
        Assert.Equal("0", await harness.Host.Text("SELECT COUNT(*) FROM plugin_qian_identity.connection_grants"));

        var audit = Assert.Single(await harness.ConnectionAuditsAsync(), r => r.CapabilityId == ConnectionAudit.RevokeCapability);
        Assert.Equal("user", audit.ActorType);
        Assert.Equal(harness.Alice.Person.Id.ToString("D"), audit.ActorId);
        Assert.Equal(harness.Bob.Member.Id.ToString("D"), audit.OnBehalfOf);
        Assert.Equal("admin", audit.Payload.GetProperty("reason").GetString());
        Assert.Equal(harness.Bob.Member.Id, audit.Payload.GetProperty("membershipId").GetGuid());
        Assert.Equal("unsupported", audit.Payload.GetProperty("upstreamRevocation").GetString());
    }

    [Fact]
    public async Task 租户启用状态_乐观并发与无变化不记审计_关掉即收回D25_12_收回中途重开照样删完且可重连()
    {
        await using var harness = await ConnectionHarness.StartAsync(postgres);
        var gatewayContract = DirectoryAgentContract.Load(ConnectionContractTests.GatewayPath);
        var admin = harness.GatewayMemberClient(harness.Alice, ConnectionGatewayEndpoints.ReadPermission, ConnectionGatewayEndpoints.ManagePermission);

        // 缺省关、修订号 0。
        using (var initResp = await admin.GetAsync("/api/connections/admin/connectors", Ct))
        using (var initDoc = JsonDocument.Parse(await initResp.Content.ReadAsStringAsync(Ct)))
        {
            Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);
            Assert.Empty(gatewayContract.Validate(gatewayContract.Document["components"]!["schemas"]!["TenantConnectorList"]!, initDoc.RootElement));
            var item = initDoc.RootElement.GetProperty("items")[0];
            Assert.False(item.GetProperty("enabled").GetBoolean());
            Assert.Equal(0, item.GetProperty("revision").GetInt64());
            Assert.Equal(0, item.GetProperty("connected_members").GetInt64());
        }

        // 修订号对不上回 409 CONFLICT。
        using (var conflictResp = await admin.PutAsync("/api/connections/admin/connectors/example-mcp",
            new StringContent(JsonSerializer.Serialize(new { enabled = true, expected_revision = 5 }), Encoding.UTF8, "application/json"), Ct))
            Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);

        // 状态没变（false -> false）：不涨修订号、不记审计、revoking=0。
        using (var noopResp = await admin.PutAsync("/api/connections/admin/connectors/example-mcp",
            new StringContent(JsonSerializer.Serialize(new { enabled = false, expected_revision = 0 }), Encoding.UTF8, "application/json"), Ct))
        using (var noopDoc = JsonDocument.Parse(await noopResp.Content.ReadAsStringAsync(Ct)))
        {
            Assert.Equal(HttpStatusCode.OK, noopResp.StatusCode);
            Assert.Empty(gatewayContract.Validate(gatewayContract.Document["components"]!["schemas"]!["ConnectorEnabledState"]!, noopDoc.RootElement));
            Assert.Equal(0, noopDoc.RootElement.GetProperty("revision").GetInt64());
            Assert.Equal(0, noopDoc.RootElement.GetProperty("revoking").GetInt64());
        }
        Assert.Empty(await harness.ConnectionAuditsAsync());

        // 打开（0 -> 1）：记 connection.enable 审计。
        using (var enableResp = await admin.PutAsync("/api/connections/admin/connectors/example-mcp",
            new StringContent(JsonSerializer.Serialize(new { enabled = true, expected_revision = 0 }), Encoding.UTF8, "application/json"), Ct))
        using (var enableDoc = JsonDocument.Parse(await enableResp.Content.ReadAsStringAsync(Ct)))
        {
            Assert.Equal(HttpStatusCode.OK, enableResp.StatusCode);
            Assert.Equal(1, enableDoc.RootElement.GetProperty("revision").GetInt64());
            Assert.Equal(0, enableDoc.RootElement.GetProperty("revoking").GetInt64());
        }
        var enableAudit = Assert.Single(await harness.ConnectionAuditsAsync(), r => r.CapabilityId == ConnectionAudit.EnableCapability);
        Assert.Equal(0, enableAudit.Payload.GetProperty("revisionBefore").GetInt64());
        Assert.Equal(1, enableAudit.Payload.GetProperty("revisionAfter").GetInt64());

        // 两位成员各自连接。
        var aliceBrowser = await harness.SignedInBrowserAsync(harness.Alice.Phone, harness.Alpha.Id);
        var bobBrowser = await harness.SignedInBrowserAsync(harness.Bob.Phone, harness.Alpha.Id);
        await harness.BeginAndApproveCallbackAsync(aliceBrowser, "example-mcp");
        await harness.BeginAndApproveCallbackAsync(bobBrowser, "example-mcp");

        using (var listResp = await admin.GetAsync("/api/connections/admin/connectors", Ct))
        using (var listDoc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync(Ct)))
            Assert.Equal(2, listDoc.RootElement.GetProperty("items")[0].GetProperty("connected_members").GetInt64());

        // 先让密钥库删除暂时失败，验证「关掉即收回中途再打开，旧记录照样删完且允许重新连接」。
        harness.Secrets.FailDeletes = true;
        using (var disableResp = await admin.PutAsync("/api/connections/admin/connectors/example-mcp",
            new StringContent(JsonSerializer.Serialize(new { enabled = false, expected_revision = 1 }), Encoding.UTF8, "application/json"), Ct))
        using (var disableDoc = JsonDocument.Parse(await disableResp.Content.ReadAsStringAsync(Ct)))
        {
            Assert.Equal(HttpStatusCode.OK, disableResp.StatusCode);
            Assert.Empty(gatewayContract.Validate(gatewayContract.Document["components"]!["schemas"]!["ConnectorEnabledState"]!, disableDoc.RootElement));
            Assert.False(disableDoc.RootElement.GetProperty("enabled").GetBoolean());
            Assert.Equal(2, disableDoc.RootElement.GetProperty("revision").GetInt64());
            Assert.Equal(2, disableDoc.RootElement.GetProperty("revoking").GetInt64());
        }
        var disableAudit = Assert.Single(await harness.ConnectionAuditsAsync(), r => r.CapabilityId == ConnectionAudit.DisableCapability);
        Assert.Equal(2, disableAudit.Payload.GetProperty("revoking").GetInt64());

        // 关掉后立刻拒绝发起，connected_members 立刻归零。
        var (blockedBegin, _, rBlocked) = await aliceBrowser.Json(HttpMethod.Post, "api/identity/connections/example-mcp/begin", new { });
        rBlocked.Dispose();
        Assert.Equal(HttpStatusCode.Conflict, blockedBegin);
        using (var zeroResp = await admin.GetAsync("/api/connections/admin/connectors", Ct))
        using (var zeroDoc = JsonDocument.Parse(await zeroResp.Content.ReadAsStringAsync(Ct)))
            Assert.Equal(0, zeroDoc.RootElement.GetProperty("items")[0].GetProperty("connected_members").GetInt64());

        // 收回还没完成就重新打开（2 -> 3），爱丽丝立即重新连接成功；随后密钥库恢复，后台把原来的 2 条旧 disconnecting 记录全部吊销并删完！
        using (var reopenResp = await admin.PutAsync("/api/connections/admin/connectors/example-mcp",
            new StringContent(JsonSerializer.Serialize(new { enabled = true, expected_revision = 2 }), Encoding.UTF8, "application/json"), Ct))
            Assert.Equal(HttpStatusCode.OK, reopenResp.StatusCode);

        await harness.BeginAndApproveCallbackAsync(aliceBrowser, "example-mcp");

        harness.Secrets.FailDeletes = false;
        harness.Host.Clock.Advance(TimeSpan.FromSeconds(10));
        await harness.Host.Service.Connections.ProcessPendingRevocationsAsync(20, Ct);

        // 只剩爱丽丝重连后的那 1 条 active 记录；2 条被收回的旧记录均已删完并各记一条 tenant_disabled 审计（主体是 service）。
        Assert.Equal("1", await harness.Host.Text("SELECT COUNT(*) FROM plugin_qian_identity.connection_grants"));
        Assert.Equal("active", await harness.Host.Text("SELECT status FROM plugin_qian_identity.connection_grants"));
        var revokeAudits = (await harness.ConnectionAuditsAsync()).Where(r => r.CapabilityId == ConnectionAudit.RevokeCapability).ToArray();
        Assert.Equal(2, revokeAudits.Length);
        Assert.All(revokeAudits, audit =>
        {
            Assert.Equal("service", audit.ActorType);
            Assert.Equal(ConnectionAudit.ServiceActor, audit.ActorId);
            Assert.Equal("tenant_disabled", audit.Payload.GetProperty("reason").GetString());
            Assert.False(string.IsNullOrEmpty(audit.OnBehalfOf));
        });
    }

    [Fact]
    public async Task 成员停用或锁定保留连接_成员从目录删除连带收回并记member_removed审计()
    {
        await using var harness = await ConnectionHarness.StartAsync(postgres);
        await harness.EnableConnectorAsync(harness.Alice);
        var bobBrowser = await harness.SignedInBrowserAsync(harness.Bob.Phone, harness.Alpha.Id);
        await harness.BeginAndApproveCallbackAsync(bobBrowser, "example-mcp");

        // 停用成员：不删除授权记录；经网关访问回 401 UNAUTHENTICATED；恢复并重新建立会话后照常可见。
        using (harness.Host.Tenant.BeginScope(harness.Alpha.Id))
            await harness.Host.Accounts.SetMembershipStatusAsync(harness.Bob.Member.Id, AccountStatuses.Disabled, "admin_disable", Ct);
        Assert.Equal("active", await harness.Host.Text("SELECT status FROM plugin_qian_identity.connection_grants"));
        var bobGw = harness.GatewayMemberClient(harness.Bob);
        using (var disabledGwResp = await bobGw.GetAsync("/api/connections", Ct))
            Assert.Equal(HttpStatusCode.Unauthorized, disabledGwResp.StatusCode);

        using (harness.Host.Tenant.BeginScope(harness.Alpha.Id))
            await harness.Host.Accounts.SetMembershipStatusAsync(harness.Bob.Member.Id, AccountStatuses.Active, "admin_restore", Ct);
        // 成员停用曾吊销了之前的会话，重新登录后原授权记录照旧在（connected）。
        var bobRestoredBrowser = await harness.SignedInBrowserAsync(harness.Bob.Phone, harness.Alpha.Id);
        var (_, restoredList, rRestored) = await bobRestoredBrowser.Json(HttpMethod.Get, "api/identity/connections");
        rRestored.Dispose();
        Assert.Equal("connected", restoredList.GetProperty("items")[0].GetProperty("status").GetString());

        // 从目录删除成员：同事务置为 disconnecting，后台收回并记 member_removed 审计。
        using (harness.Host.Tenant.BeginScope(harness.Alpha.Id))
            await harness.Host.Service.Directory.DeleteMemberAsync(harness.Bob.Member.Id, "directory_delete", Ct);
        await harness.Host.Service.Connections.ProcessPendingRevocationsAsync(10, Ct);

        Assert.Equal("0", await harness.Host.Text("SELECT COUNT(*) FROM plugin_qian_identity.connection_grants"));
        Assert.Equal(0, harness.Secrets.TenantReferenceCount);
        var audit = Assert.Single(await harness.ConnectionAuditsAsync(), r => r.CapabilityId == ConnectionAudit.RevokeCapability);
        Assert.Equal("service", audit.ActorType);
        Assert.Equal(ConnectionAudit.ServiceActor, audit.ActorId);
        Assert.Equal(harness.Bob.Member.Id.ToString("D"), audit.OnBehalfOf);
        Assert.Equal("member_removed", audit.Payload.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task 网关主体与权限边界_D25_15只回五字段_unavailable与registration_changed状态正确()
    {
        await using var harness = await ConnectionHarness.StartAsync(postgres, useSecondConnector: true);
        var gatewayContract = DirectoryAgentContract.Load(ConnectionContractTests.GatewayPath);
        await harness.EnableConnectorAsync(harness.Alice, "example-mcp");

        // 1. 服务主体与委托主体（带 act）全线 403 AUTHZ_DENIED。
        var serviceClient = harness.GatewayClient(
            ConnectionHarness.MakePrincipal("svc-bot", harness.Alpha.Id.ToString("D"), PrincipalKind.Service, null, Guid.NewGuid()),
            ConnectionGatewayEndpoints.ReadPermission, ConnectionGatewayEndpoints.ManagePermission);
        var delegatedClient = harness.GatewayClient(
            ConnectionHarness.MakePrincipal(harness.Alice.Person.Id.ToString("D"), harness.Alpha.Id.ToString("D"), PrincipalKind.User,
                harness.Alice.Member.Id.ToString("D"), harness.Alice.SessionId,
                new DelegationActor { Subject = "agent-1", Kind = PrincipalKind.Agent }),
            ConnectionGatewayEndpoints.ReadPermission, ConnectionGatewayEndpoints.ManagePermission);
        foreach (var client in new[] { serviceClient, delegatedClient })
        {
            using var r1 = await client.GetAsync("/api/connections", Ct);
            Assert.Equal(HttpStatusCode.Forbidden, r1.StatusCode);
            using var r2 = await client.GetAsync("/api/connections/admin/connectors", Ct);
            Assert.Equal(HttpStatusCode.Forbidden, r2.StatusCode);
            using var r3 = await client.GetAsync("/api/connections/admin/grants", Ct);
            Assert.Equal(HttpStatusCode.Forbidden, r3.StatusCode);
            using var usage = await client.GetAsync("/api/connections/admin/usage", Ct);
            Assert.Equal(HttpStatusCode.Forbidden, usage.StatusCode);
            using var broker = await client.GetAsync("/api/connections/example-mcp/mcp", Ct);
            Assert.Equal(HttpStatusCode.Forbidden, broker.StatusCode);
        }

        // 2. 平台身份：GET /api/connections 返回空列表，管理接口回 403。
        var platformClient = harness.GatewayClient(
            ConnectionHarness.MakePrincipal(harness.PlatformUser.Person.Id.ToString("D"), null, PrincipalKind.User, null, harness.PlatformUser.SessionId),
            ConnectionGatewayEndpoints.ReadPermission, ConnectionGatewayEndpoints.ManagePermission);
        using (var platSelf = await platformClient.GetAsync("/api/connections", Ct))
        using (var platSelfDoc = JsonDocument.Parse(await platSelf.Content.ReadAsStringAsync(Ct)))
        {
            Assert.Equal(HttpStatusCode.OK, platSelf.StatusCode);
            Assert.Empty(platSelfDoc.RootElement.GetProperty("items").EnumerateArray());
        }
        using (var platAdmin = await platformClient.GetAsync("/api/connections/admin/connectors", Ct))
            Assert.Equal(HttpStatusCode.Forbidden, platAdmin.StatusCode);

        using (var usage = await platformClient.GetAsync("/api/connections/admin/usage", Ct))
            Assert.Equal(HttpStatusCode.Forbidden, usage.StatusCode);
        using (var broker = await platformClient.GetAsync("/api/connections/example-mcp/mcp", Ct))
        {
            Assert.Equal(HttpStatusCode.Conflict, broker.StatusCode);
            using var body = JsonDocument.Parse(await broker.Content.ReadAsStringAsync(Ct));
            Assert.Equal("CONNECTION_NOT_ENABLED", body.RootElement.GetProperty("code").GetString());
        }

        // 3. 普通成员（无权限）与只读管理员（只有 connection:read）的 RBAC 边界。
        var bobNoPerm = harness.GatewayMemberClient(harness.Bob);
        using (var r = await bobNoPerm.GetAsync("/api/connections/admin/connectors", Ct))
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        var readOnlyAdmin = harness.GatewayMemberClient(harness.Alice, ConnectionGatewayEndpoints.ReadPermission);
        using (var r = await readOnlyAdmin.GetAsync("/api/connections/admin/connectors", Ct))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        using (var r = await readOnlyAdmin.PutAsync("/api/connections/admin/connectors/example-mcp",
            new StringContent("{\"enabled\":false,\"expected_revision\":1}", Encoding.UTF8, "application/json"), Ct))
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);

        // 4. D25.15：成员连接列表严格只有 5 个字段（id / member / connector_id / status / connected_at），不含用量、最近使用时间或 scopes；
        //    支持筛选（合法但未登记的连接器回空列表；非法格式回 400）与分页，符合 GrantList 契约 Schema。
        var aliceBrowser = await harness.SignedInBrowserAsync(harness.Alice.Phone, harness.Alpha.Id);
        await harness.BeginAndApproveCallbackAsync(aliceBrowser, "example-mcp");

        using (var grantsResp = await readOnlyAdmin.GetAsync("/api/connections/admin/grants?connector=example-mcp&limit=10&offset=0", Ct))
        using (var grantsDoc = JsonDocument.Parse(await grantsResp.Content.ReadAsStringAsync(Ct)))
        {
            Assert.Equal(HttpStatusCode.OK, grantsResp.StatusCode);
            Assert.Empty(gatewayContract.Validate(gatewayContract.Document["components"]!["schemas"]!["GrantList"]!, grantsDoc.RootElement));
            Assert.Equal(1, grantsDoc.RootElement.GetProperty("total").GetInt64());
            var grantObj = grantsDoc.RootElement.GetProperty("items")[0];
            var propNames = grantObj.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(["connected_at", "connector_id", "id", "member", "status"], propNames);
        }
        using (var emptyFilter = await readOnlyAdmin.GetAsync("/api/connections/admin/grants?connector=unregistered-ok", Ct))
        using (var emptyDoc = JsonDocument.Parse(await emptyFilter.Content.ReadAsStringAsync(Ct)))
        {
            Assert.Equal(HttpStatusCode.OK, emptyFilter.StatusCode);
            Assert.Empty(emptyDoc.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(0, emptyDoc.RootElement.GetProperty("total").GetInt64());
        }
        using (var badFilter = await readOnlyAdmin.GetAsync("/api/connections/admin/grants?connector=BAD_ID!", Ct))
            Assert.Equal(HttpStatusCode.BadRequest, badFilter.StatusCode);
        using (var badLimit = await readOnlyAdmin.GetAsync("/api/connections/admin/grants?limit=201", Ct))
            Assert.Equal(HttpStatusCode.BadRequest, badLimit.StatusCode);

        // 5. 登记变更检测：授权记录的 client_id / issuer / resource 与当前登记不同时，成员列表返回 reauth_required + registration_changed。
        await harness.Host.Exec("UPDATE plugin_qian_identity.connection_grants SET client_id = 'old-client-id'");
        var (_, changedListBody, rChanged) = await aliceBrowser.Json(HttpMethod.Get, "api/identity/connections");
        rChanged.Dispose();
        var changedItem = changedListBody.GetProperty("items")[0];
        Assert.Equal("reauth_required", changedItem.GetProperty("status").GetString());
        Assert.Equal("registration_changed", changedItem.GetProperty("reauth_reason").GetString());

        // 6. 元数据核对失败后，未连接的连接器在成员列表与管理列表里都显示 unavailable。
        await harness.EnableConnectorAsync(harness.Alice, "second-mcp");
        harness.Upstream.FailMetadata = true;
        var (beginFailStatus, _, rFail) = await aliceBrowser.Json(HttpMethod.Post, "api/identity/connections/second-mcp/begin", new { });
        rFail.Dispose();
        Assert.Equal(HttpStatusCode.BadGateway, beginFailStatus);
        var (_, unavailMemberBody, rUnavail) = await aliceBrowser.Json(HttpMethod.Get, "api/identity/connections");
        rUnavail.Dispose();
        var secondMember = unavailMemberBody.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("connector").GetProperty("id").GetString() == "second-mcp");
        Assert.Equal("unavailable", secondMember.GetProperty("status").GetString());
        using var unavailAdminResp = await readOnlyAdmin.GetAsync("/api/connections/admin/connectors", Ct);
        using var unavailAdminDoc = JsonDocument.Parse(await unavailAdminResp.Content.ReadAsStringAsync(Ct));
        var secondAdmin = unavailAdminDoc.RootElement.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("connector").GetProperty("id").GetString() == "second-mcp");
        Assert.Equal("unavailable", secondAdmin.GetProperty("status").GetString());
    }

    [Fact]
    public async Task 吊销端点地址不放行时不去吊销_本地照删且回failed()
    {
        using var trap = new TcpTrap();
        await using var harness = await ConnectionHarness.StartAsync(postgres);
        await harness.EnableConnectorAsync(harness.Alice);
        var browser = await harness.SignedInBrowserAsync(harness.Alice.Phone, harness.Alpha.Id);

        // 连接时元数据正常；之后元数据缓存过期，吊销端点变成未放行的回环地址 127.0.0.2（D25.13）。
        await harness.BeginAndApproveCallbackAsync(browser, "example-mcp");
        harness.Upstream.OverrideRevocationEndpoint = $"http://127.0.0.2:{trap.Port}/revoke";
        harness.MetadataClock.Advance(TimeSpan.FromHours(2));

        var (status, body, raw) = await browser.Json(HttpMethod.Post, "api/identity/connections/example-mcp:disconnect");
        raw.Dispose();
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("failed", body.GetProperty("upstream_revocation").GetString());
        Assert.Equal("0", await harness.Host.Text("SELECT COUNT(*) FROM plugin_qian_identity.connection_grants"));
        Assert.Equal(0, harness.Secrets.TenantReferenceCount);
        Assert.Equal(0, trap.Accepted);
        _ = harness.Host.Services.GetRequiredService<ConnectorMetadataService>();
    }
}
