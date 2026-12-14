using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Kun.Configuration;
using Kun.Plugin.Sdk;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server.Tests;

// 连接器代持授权（S1-IDP-049）：授权流程、PKCE S256、iss 核对、重放与并发、令牌存密钥库、写入端口隔离、重连与审计。
public sealed class ConnectionAuthorizationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => ConnectionSupport.Ct;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task 功能项在兑换前或最终发布前关闭_撤回暂存凭据且不发布(bool commit, bool offline)
    {
        var gate = new ClosingGate(commit, offline);
        await using var harness = await ConnectionHarness.StartAsync(postgres, featureGate: gate);
        await harness.EnableConnectorAsync(harness.Alice);
        var browser = await harness.SignedInBrowserAsync(harness.Alice.Phone, harness.Alpha.Id);
        var (flow, _) = await harness.BeginAndApproveCallbackAsync(browser);
        Assert.Equal("CONNECTION_NOT_ENABLED", await harness.Host.Text(
            "SELECT error_code FROM plugin_kun_identity.connector_flows WHERE id = @id AND status = 'failed'", ("id", flow)));
        Assert.Equal(commit ? 1 : 0, harness.Upstream.TokenExchanges.Count);
        // 回调补偿与后台收回竞争同一租约，任意一方先完成后，另一方重读回执都不应再次吊销。
        await harness.Host.Service.Connections.ProcessPendingRevocationsAsync(10, Ct);
        Assert.Equal(commit ? 2 : 0, harness.Upstream.Revocations.Count);
        if (commit)
        {
            Assert.Single(harness.Upstream.Revocations, c => c.Token == harness.Upstream.RefreshFor(1));
            Assert.Single(harness.Upstream.Revocations, c => c.Token == harness.Upstream.AccessFor(1));
            Assert.Equal("1", await harness.Host.Text("SELECT count(*) FROM plugin_kun_identity.connection_revocations WHERE completed_at IS NOT NULL"));
        }
        Assert.Equal(commit, gate.CheckedCommit);
        Assert.Equal(0, harness.Secrets.TenantReferenceCount);
        Assert.Equal("0", await harness.Host.Text("SELECT count(*) FROM plugin_kun_identity.connection_grants"));
        Assert.DoesNotContain(await harness.ConnectionAuditsAsync(), record => record.CapabilityId == ConnectionAudit.ConnectCapability);
    }

    [Fact]
    public async Task 整包停用后恢复通道只撤销本租户本人既有授权()
    {
        var gate = new PackageGate();
        await using var harness = await ConnectionHarness.StartAsync(postgres, featureGate: gate);
        await harness.EnableConnectorAsync(harness.Alice);
        var alice = await harness.SignedInBrowserAsync(harness.Alice.Phone, harness.Alpha.Id);
        await harness.BeginAndApproveCallbackAsync(alice);
        gate.Open = false;
        var bob = await harness.SignedInBrowserAsync(harness.Bob.Phone, harness.Alpha.Id);
        var beta = await harness.SignedInBrowserAsync(harness.BetaUser.Phone, harness.Beta.Id);
        const string path = "api/identity/recovery/connections/example-mcp:disconnect";
        var (hidden, _, view) = await alice.Json(HttpMethod.Get, "api/identity/connections");
        view.Dispose();
        Assert.Equal(HttpStatusCode.NotFound, hidden);
        foreach (var other in new[] { bob, beta })
        {
            var (_, _, denied) = await other.Json(HttpMethod.Post, path);
            denied.Dispose();
            Assert.Equal("1", await Active());
        }
        var (status, _, response) = await alice.Json(HttpMethod.Post, path);
        response.Dispose();
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("0", await Active());
        Assert.Single(harness.Upstream.TokenExchanges);
        Task<string> Active() => harness.Host.Text("SELECT count(*) FROM plugin_kun_identity.connection_grants WHERE status='active'");
    }

    private sealed class PackageGate : IFeatureGate
    {
        internal bool Open { get; set; } = true;
        public FeatureBinding? BindingFor(string operation) => new("acme.test", "1.0.0", operation);
        public ValueTask<FeatureDecision> CheckAsync(FeatureRequest request, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new FeatureDecision(Open, "test", "test", 1, 1, "test"));
        public ValueTask<FeatureDecision> CheckForCommitAsync(FeatureRequest request, System.Data.Common.DbTransaction transaction,
            CancellationToken cancellationToken = default) => CheckAsync(request, cancellationToken);
    }

    private sealed class ClosingGate(bool commit, bool offline) : IFeatureGate
    {
        private int _checks;
        internal bool CheckedCommit { get; private set; }
        public FeatureBinding? BindingFor(string operation) => operation == "connections.connect" ? new("acme.test", "1.0.0", "connect") : null;
        public ValueTask<FeatureDecision> CheckAsync(FeatureRequest request, CancellationToken cancellationToken = default) =>
            Result(request.Operation != "connections.connect" || ++_checks == 1 || commit);
        public ValueTask<FeatureDecision> CheckForCommitAsync(FeatureRequest request, System.Data.Common.DbTransaction transaction,
            CancellationToken cancellationToken = default)
        {
            CheckedCommit = request.Subject is { Kind: "user", TenantId: not null, MembershipId: not null } &&
                transaction.Connection is not null && transaction.IsolationLevel == System.Data.IsolationLevel.Serializable;
            return offline ? throw new IOException() : Result(false);
        }
        private static ValueTask<FeatureDecision> Result(bool allow) => ValueTask.FromResult(new FeatureDecision(allow, "test", "test", 1, 1, "test"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 换码期间关停重开或撤销会话不会留下授权和令牌(bool revokeSession)
    {
        await using var harness = await ConnectionHarness.StartAsync(postgres);
        await harness.EnableConnectorAsync(harness.Alice);
        var browser = await harness.SignedInBrowserAsync(harness.Alice.Phone, harness.Alpha.Id);
        var exchangeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Upstream.BeforeTokenReply = () =>
        {
            exchangeStarted.TrySetResult();
            return allowReply.Task.WaitAsync(Ct);
        };
        var callback = harness.BeginAndApproveCallbackAsync(browser);
        try
        {
            await exchangeStarted.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            if (revokeSession)
            {
                await harness.Host.Exec("UPDATE plugin_kun_identity.sessions SET revoked_at = now() WHERE id IN (SELECT session_id FROM plugin_kun_identity.connector_flows WHERE purpose = 'connection')");
            }
            else
            {
                var admin = harness.GatewayMemberClient(harness.Alice, ConnectionGatewayEndpoints.ManagePermission);
                using var disabled = await admin.PutAsJsonAsync("/api/connections/admin/connectors/example-mcp", new { enabled = false, expected_revision = 1 }, Ct);
                Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
                await harness.EnableConnectorAsync(harness.Alice, expectedRevision: 2);
            }
        }
        finally { allowReply.TrySetResult(); }
        var (flow, _) = await callback;
        Assert.Equal(revokeSession ? "UNAUTHENTICATED" : "CONNECTION_NOT_ENABLED",
            await harness.Host.Text("SELECT error_code FROM plugin_kun_identity.connector_flows WHERE id = @id AND status = 'failed'", ("id", flow)));
        Assert.Equal(0, harness.Secrets.TenantReferenceCount);
        Assert.Equal("0", await harness.Host.Text("SELECT count(*) FROM plugin_kun_identity.connection_grants"));
        Assert.Equal(2, harness.Upstream.Revocations.Count);
        Assert.DoesNotContain(await harness.ConnectionAuditsAsync(), record => record.CapabilityId == ConnectionAudit.ConnectCapability);
    }

    [Fact]
    public async Task 受限角色的真实审计随授权事务回滚且成功撤权留一笔()
    {
        await using var harness = await ConnectionHarness.StartAsync(postgres, installTenantAuditShadow: true);
        await harness.EnableConnectorAsync(harness.Alice);
        var browser = await harness.SignedInBrowserAsync(harness.Alice.Phone, harness.Alpha.Id);
        // 迁移测试库中的延迟约束在审计已写、业务即将提交时触发，核验回滚包含真实审计链。
        await harness.Host.Exec("""
            CREATE FUNCTION plugin_kun_identity.test_abort_publish() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN RAISE EXCEPTION 'test rollback'; END; $$;
            CREATE CONSTRAINT TRIGGER test_abort_publish AFTER UPDATE ON plugin_kun_identity.connection_grants
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (NEW.status = 'active')
                EXECUTE FUNCTION plugin_kun_identity.test_abort_publish();
            """);
        var (failed, _) = await harness.BeginAndApproveCallbackAsync(browser);
        Assert.Equal("failed", await harness.Host.Text("SELECT status FROM plugin_kun_identity.connector_flows WHERE id=@id", ("id", failed)));
        Assert.Equal("0", await harness.Host.Text("SELECT count(*) FROM plugin_kun_identity.connection_grants"));
        Assert.Equal(0, harness.Secrets.TenantReferenceCount);
        Assert.Equal("0", await Count(ConnectionAudit.ConnectCapability));
        await harness.Host.Exec("DROP TRIGGER test_abort_publish ON plugin_kun_identity.connection_grants");
        await harness.BeginAndApproveCallbackAsync(browser);
        Assert.Equal("1", await Count(ConnectionAudit.EnableCapability));
        Assert.Equal("1", await Count(ConnectionAudit.ConnectCapability));
        var (status, _, raw) = await browser.Json(HttpMethod.Post, "api/identity/connections/example-mcp:disconnect");
        raw.Dispose();
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("1", await Count(ConnectionAudit.DisconnectCapability));
        Assert.Empty(harness.TenantAuditShadow.Snapshot()); // 租户视图中的同键实现从未接收身份事务。
        Task<string> Count(string capability) => harness.Host.Text("SELECT count(*) FROM plugin_kun_audit.audit_entries WHERE tenant_id=@tenant AND capability_id=@id",
            ("tenant", harness.Alpha.Id.ToString("D")), ("id", capability));
    }

    [Fact]
    public async Task 恢复中断的重连时必须先完成旧授权的吊销()
    {
        await using var harness = await ConnectionHarness.StartAsync(postgres);
        await harness.EnableConnectorAsync(harness.Alice);
        var browser = await harness.SignedInBrowserAsync(harness.Alice.Phone, harness.Alpha.Id);
        await harness.BeginAndApproveCallbackAsync(browser);
        await harness.Host.Exec("""
            UPDATE plugin_kun_identity.connection_grants SET status='disconnecting', revoke_reason='reconnected';
            INSERT INTO plugin_kun_identity.connection_revocations (grant_id,owner_tenant_id,created_at,next_attempt_at,attempts)
                SELECT id,tenant_id::uuid,now(),now()+interval '1 hour',0 FROM plugin_kun_identity.connection_grants;
            """);
        var (flow, _) = await harness.BeginAndApproveCallbackAsync(browser);
        Assert.Equal("completed", await harness.Host.Text("SELECT status FROM plugin_kun_identity.connector_flows WHERE id=@id", ("id", flow)));
        Assert.Equal(2, harness.Upstream.Revocations.Count);
        Assert.True(harness.Upstream.Revocations.All(call => call.Token == harness.Upstream.AccessFor(1) || call.Token == harness.Upstream.RefreshFor(1)));
        Assert.Equal("1", await harness.Host.Text("SELECT count(*) FROM plugin_kun_identity.connection_grants"));
    }

    [Fact]
    public async Task 超时重连保留旧授权且只吊销新签发的凭据()
    {
        await using var harness = await ConnectionHarness.StartAsync(postgres);
        await harness.EnableConnectorAsync(harness.Alice);
        var browser = await harness.SignedInBrowserAsync(harness.Alice.Phone, harness.Alpha.Id);
        await harness.BeginAndApproveCallbackAsync(browser);
        var original = await harness.Host.Text("SELECT id::text FROM plugin_kun_identity.connection_grants WHERE status='active'");
        harness.Upstream.BeforeTokenReply = () =>
        {
            harness.Host.Clock.Advance(TimeSpan.FromMinutes(2));
            return Task.CompletedTask;
        };
        var (flow, _) = await harness.BeginAndApproveCallbackAsync(browser);
        var result = await harness.Host.Text("SELECT error_code FROM plugin_kun_identity.connector_flows WHERE id=@id", ("id", flow));
        Assert.Equal("GATEWAY_TIMEOUT", result);
        Assert.Equal(original, await harness.Host.Text("SELECT id::text FROM plugin_kun_identity.connection_grants WHERE status='active'"));
        Assert.Equal(2, harness.Upstream.Revocations.Count);
        Assert.True(harness.Upstream.Revocations.All(call => call.Token == harness.Upstream.AccessFor(2) || call.Token == harness.Upstream.RefreshFor(2)));
    }

    [Fact]
    public async Task 同一人切换租户或身份修订后_账号页写入须重新取当前上下文()
    {
        await using var harness = await ConnectionHarness.StartAsync(postgres);
        var other = await AccountSupport.Join(harness.Host, harness.Beta, harness.Alice.Person.Id);
        await harness.EnableConnectorAsync(harness.BetaUser);
        var browser = await harness.SignedInBrowserAsync(harness.Alice.Phone, harness.Alpha.Id);
        var alpha = await browser.ConnectionCsrf();
        Assert.NotNull(alpha.Context);
        var (_, options, initial) = await browser.Json(HttpMethod.Post, "api/identity/session/switch", new { });
        initial.Dispose();
        var (status, _, selected) = await browser.Select(options.GetProperty("ticket").GetString()!, other.Id);
        selected.Dispose();
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(HttpStatusCode.BadRequest, await Begin(alpha));
        var beta = await browser.ConnectionCsrf();
        Assert.Equal(HttpStatusCode.BadRequest, await Begin((beta.Header, beta.Token, alpha.Context)));
        Assert.Equal(HttpStatusCode.BadRequest, await Begin((beta.Header, beta.Token, null)));
        Assert.Equal(HttpStatusCode.OK, await Begin(beta));
        await harness.Host.Exec("UPDATE plugin_kun_identity.memberships SET identity_revision = identity_revision + 1 WHERE id = @id", ("id", other.Id));
        Assert.Equal(HttpStatusCode.BadRequest, await Begin(beta));
        Assert.Equal(HttpStatusCode.OK, await Begin(await browser.ConnectionCsrf()));

        async Task<HttpStatusCode> Begin((string Header, string Token, string? Context) view)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/identity/connections/example-mcp/begin") { Content = JsonContent.Create(new { }) };
            request.Headers.Add(view.Header, view.Token);
            if (view.Context is not null) request.Headers.Add("X-Connection-Context", view.Context);
            using var response = await browser.Http.SendAsync(request, Ct);
            return response.StatusCode;
        }
    }

    [Fact]
    public async Task 完整授权流程_PKCE与resource与offline_access_令牌只进密钥库_无泄露_响应符合契约Schema()
    {
        await using var harness = await ConnectionHarness.StartAsync(postgres);
        var accountContract = DirectoryAgentContract.Load(ConnectionContractTests.AccountPath);
        var gatewayContract = DirectoryAgentContract.Load(ConnectionContractTests.GatewayPath);

        var browser = await harness.SignedInBrowserAsync(harness.Alice.Phone, harness.Alpha.Id);
        // 缺省关：列表为空，发起连接 409 CONNECTION_NOT_ENABLED。
        var (listStatus0, listBody0, r0) = await browser.Json(HttpMethod.Get, "api/identity/connections");
        r0.Dispose();
        Assert.Equal(HttpStatusCode.OK, listStatus0);
        Assert.Empty(listBody0.GetProperty("items").EnumerateArray());
        Assert.Empty(accountContract.Validate(accountContract.Document["components"]!["schemas"]!["ConnectionList"]!, listBody0));

        var (disabledStatus, disabledBody, r1) = await browser.Json(HttpMethod.Post, "api/identity/connections/example-mcp/begin", new { });
        r1.Dispose();
        Assert.Equal(HttpStatusCode.Conflict, disabledStatus);
        Assert.Equal("CONNECTION_NOT_ENABLED", disabledBody.GetProperty("code").GetString());

        // 平台身份：列表为空，发起 409 CONNECTION_NOT_ENABLED。
        var platformBrowser = await harness.SignedInBrowserAsync(harness.PlatformUser.Phone, null);
        var (platListStatus, platListBody, r2) = await platformBrowser.Json(HttpMethod.Get, "api/identity/connections");
        r2.Dispose();
        Assert.Equal(HttpStatusCode.OK, platListStatus);
        Assert.Empty(platListBody.GetProperty("items").EnumerateArray());
        var (platBeginStatus, platBeginBody, r3) = await platformBrowser.Json(HttpMethod.Post, "api/identity/connections/example-mcp/begin", new { });
        r3.Dispose();
        Assert.Equal(HttpStatusCode.Conflict, platBeginStatus);
        Assert.Equal("CONNECTION_NOT_ENABLED", platBeginBody.GetProperty("code").GetString());

        // 管理员打开连接器；输入校验（坏 return_url、未知字段、缺防伪、未登记连接器）。
        await harness.EnableConnectorAsync(harness.Alice);
        var (badUrlStatus, badUrlBody, r4) = await browser.Json(HttpMethod.Post, "api/identity/connections/example-mcp/begin", new { return_url = "https://evil.test/phish" });
        r4.Dispose();
        Assert.Equal(HttpStatusCode.BadRequest, badUrlStatus);
        Assert.Equal("INPUT_INVALID", badUrlBody.GetProperty("code").GetString());
        Assert.Equal("#/return_url", badUrlBody.GetProperty("errors")[0].GetProperty("pointer").GetString());

        var (extraFieldStatus, extraFieldBody, r5) = await browser.Json(HttpMethod.Post, "api/identity/connections/example-mcp/begin", new { tenant_id = harness.Alpha.Id });
        r5.Dispose();
        Assert.Equal(HttpStatusCode.BadRequest, extraFieldStatus);
        Assert.Equal("BAD_REQUEST", extraFieldBody.GetProperty("code").GetString());

        var (unknownStatus, _, r6) = await browser.Json(HttpMethod.Post, "api/identity/connections/no-such-mcp/begin", new { });
        r6.Dispose();
        Assert.Equal(HttpStatusCode.NotFound, unknownStatus);

        // 缺防伪令牌被拒。
        var (noCsrfStatus, _, r7) = await browser.Json(HttpMethod.Post, "api/identity/connections/example-mcp/begin", new { }, csrf: false);
        r7.Dispose();
        Assert.Equal(HttpStatusCode.BadRequest, noCsrfStatus);

        // 打开后未连接状态：返回 not_connected。
        var (listStatus1, listBody1, r8) = await browser.Json(HttpMethod.Get, "api/identity/connections");
        r8.Dispose();
        Assert.Equal(HttpStatusCode.OK, listStatus1);
        Assert.Empty(accountContract.Validate(accountContract.Document["components"]!["schemas"]!["ConnectionList"]!, listBody1));
        Assert.Equal("not_connected", listBody1.GetProperty("items")[0].GetProperty("status").GetString());

        // 发起连接 + 回调 + 换令牌。
        var (flowId, redirectUri) = await harness.BeginAndApproveCallbackAsync(browser, "example-mcp", "/account/settings");
        var authQuery = QueryHelpers.ParseQuery(new Uri(redirectUri).Query);
        Assert.Equal("code", authQuery["response_type"].ToString());
        Assert.Equal("kun-client-1", authQuery["client_id"].ToString());
        Assert.Equal(harness.Host.Issuer + "connect/grant/callback/example-mcp", authQuery["redirect_uri"].ToString());
        Assert.Equal("S256", authQuery["code_challenge_method"].ToString());
        Assert.Equal(harness.Upstream.Resource, authQuery["resource"].ToString());
        Assert.Contains("offline_access", authQuery["scope"].ToString().Split(' '));
        Assert.Contains("mcp.read", authQuery["scope"].ToString().Split(' '));

        // 核对上游收到的换令牌请求：带 Basic client auth、resource、PKCE verifier。
        var exchange = Assert.Single(harness.Upstream.TokenExchanges);
        var expectedBasic = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("kun-client-1:" + harness.ClientSecretValue));
        Assert.True(expectedBasic == exchange.AuthHeader, "上游客户端凭据不匹配。");
        Assert.Equal(harness.Upstream.Resource, exchange.Resource);

        // 落点读取流程结果：completed，带 return_url；其他浏览器与别的成员读不到（404）。
        var (flowStatus, flowBody, r9) = await browser.Json(HttpMethod.Get, $"api/identity/connection-flows/{flowId:D}");
        r9.Dispose();
        Assert.Equal(HttpStatusCode.OK, flowStatus);
        Assert.Empty(accountContract.Validate(accountContract.Document["components"]!["schemas"]!["ConnectionFlow"]!, flowBody));
        Assert.Equal("completed", flowBody.GetProperty("status").GetString());
        Assert.Equal("/account/settings", flowBody.GetProperty("return_url").GetString());

        // 登录连接器读不到这条代持授权流程（用途隔离）。
        var (loginFlowStatus, _, r10) = await browser.Json(HttpMethod.Get, $"api/identity/connector-flows/{flowId:D}");
        r10.Dispose();
        Assert.Equal(HttpStatusCode.NotFound, loginFlowStatus);

        var otherBrowser = await harness.SignedInBrowserAsync(harness.Alice.Phone, harness.Alpha.Id);
        var (otherBrowserFlow, _, r11) = await otherBrowser.Json(HttpMethod.Get, $"api/identity/connection-flows/{flowId:D}");
        r11.Dispose();
        Assert.Equal(HttpStatusCode.NotFound, otherBrowserFlow);

        var bobBrowser = await harness.SignedInBrowserAsync(harness.Bob.Phone, harness.Alpha.Id);
        var (bobFlow, _, r12) = await bobBrowser.Json(HttpMethod.Get, $"api/identity/connection-flows/{flowId:D}");
        r12.Dispose();
        Assert.Equal(HttpStatusCode.NotFound, bobFlow);

        // 连接列表显示 connected 且符合账号页与网关两份契约 Schema。
        var (listStatus2, listBody2, r13) = await browser.Json(HttpMethod.Get, "api/identity/connections");
        r13.Dispose();
        Assert.Equal(HttpStatusCode.OK, listStatus2);
        Assert.Empty(accountContract.Validate(accountContract.Document["components"]!["schemas"]!["ConnectionList"]!, listBody2));
        var item = listBody2.GetProperty("items")[0];
        Assert.Equal("connected", item.GetProperty("status").GetString());
        Assert.Contains("mcp.read", item.GetProperty("scopes").EnumerateArray().Select(e => e.GetString()));

        var gwClient = harness.GatewayMemberClient(harness.Alice);
        using var gwResp = await gwClient.GetAsync("/api/connections", Ct);
        Assert.Equal(HttpStatusCode.OK, gwResp.StatusCode);
        using var gwDoc = JsonDocument.Parse(await gwResp.Content.ReadAsStringAsync(Ct));
        Assert.Empty(gatewayContract.Validate(gatewayContract.Document["components"]!["schemas"]!["ConnectionList"]!, gwDoc.RootElement));
        Assert.Equal("connected", gwDoc.RootElement.GetProperty("items")[0].GetProperty("status").GetString());

        // 核对密钥库与数据库：引用路径严格取自核验过的租户、连接器、成员与授权记录编号；数据库只存引用、不存令牌明文。
        var storedRef = harness.Secrets.SingleTenantReference;
        var grantId = Guid.Parse(await harness.Host.Text("SELECT id::text FROM plugin_kun_identity.connection_grants"));
        var dbTokenRef = await harness.Host.Text("SELECT token_ref FROM plugin_kun_identity.connection_grants");
        var expectedRef = $"secretRef://tenant/{harness.Alpha.Id:D}/connections/example-mcp/{harness.Alice.Member.Id:D}/{grantId:D}";
        Assert.True(expectedRef == storedRef, "密钥库的引用与授权记录不匹配。");
        Assert.True(expectedRef == dbTokenRef, "授权记录中的引用不匹配。");
        var storedJson = harness.Secrets.ReadUtf8(storedRef)!;
        Assert.True(storedJson.Contains(harness.Upstream.AccessFor(1), StringComparison.Ordinal), "密钥库缺少预期的令牌。");
        Assert.True(storedJson.Contains(harness.Upstream.RefreshFor(1), StringComparison.Ordinal), "密钥库缺少预期的令牌。");

        // 核对审计：connection.connect，带 on_behalf_of = membershipId，不含敏感信息。
        var connectAudit = Assert.Single(await harness.ConnectionAuditsAsync(), r => r.CapabilityId == ConnectionAudit.ConnectCapability);
        Assert.Equal(harness.Alpha.Id.ToString("D"), connectAudit.TenantId);
        Assert.Equal("user", connectAudit.ActorType);
        Assert.Equal(harness.Alice.Person.Id.ToString("D"), connectAudit.ActorId);
        Assert.Equal(harness.Alice.Member.Id.ToString("D"), connectAudit.OnBehalfOf);
        Assert.Equal("success", connectAudit.Result);
        Assert.Equal("example-mcp", connectAudit.Payload.GetProperty("connectorId").GetString());
        Assert.Equal(grantId, connectAudit.Payload.GetProperty("grantId").GetGuid());

        // 零泄露检查：日志、审计、流程响应、连接列表与数据库流程行里不含访问令牌、刷新令牌、授权码、state、verifier、client secret 或 token_ref。
        var forbidden = new[]
        {
            harness.Upstream.AccessFor(1), harness.Upstream.RefreshFor(1), exchange.Code,
            authQuery["state"].ToString(), exchange.Verifier, harness.ClientSecretValue, storedRef
        };
        var logDump = string.Join("\n", harness.Host.Logs.Entries.Select(e => e.Message));
        var auditDump = string.Join("\n", (await harness.ConnectionAuditsAsync()).Select(a => a.Payload.GetRawText() + " " + a.Resource));
        var httpDump = listBody2.GetRawText() + "\n" + gwDoc.RootElement.GetRawText() + "\n" + flowBody.GetRawText();
        foreach (var secret in forbidden)
        {
            Assert.False(logDump.Contains(secret, StringComparison.Ordinal), "敏感字段进入持久化或可观测输出。");
            Assert.False(auditDump.Contains(secret, StringComparison.Ordinal), "敏感字段进入持久化或可观测输出。");
            Assert.False(httpDump.Contains(secret, StringComparison.Ordinal), "敏感字段进入持久化或可观测输出。");
        }
        var flowDump = await harness.Host.Text("SELECT COALESCE(return_url,'') || ' ' || COALESCE(error_detail,'') || ' ' || nonce FROM plugin_kun_identity.connector_flows WHERE id = @id", ("id", flowId));
        Assert.False(flowDump.Contains(authQuery["state"].ToString(), StringComparison.Ordinal), "敏感字段进入持久化或可观测输出。");
        Assert.False(flowDump.Contains(exchange.Verifier, StringComparison.Ordinal), "敏感字段进入持久化或可观测输出。");
    }

    [Fact]
    public async Task 写入端口隔离_容器与选项不暴露ISecretStore或主密钥()
    {
        await using var harness = await ConnectionHarness.StartAsync(postgres);
        Assert.Null(harness.Host.Services.GetService<ConnectionSecretAccess>());
        Assert.Null(harness.Host.Services.GetService<ISecretStore>());
        Assert.Null(harness.Host.Services.GetService<ISecretResolver>());
        var optionProps = typeof(IdentityServerOptions).GetProperties();
        Assert.DoesNotContain(optionProps, prop => typeof(ISecretStore).IsAssignableFrom(prop.PropertyType) ||
            prop.PropertyType.Name.Contains("SecretStore", StringComparison.Ordinal) ||
            prop.PropertyType.Name.Contains("MasterKey", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 回调安全_iss核对先于error_跨浏览器与重复参数与过期被拒_并发与重放只换一次令牌_限流回429()
    {
        await using var harness = await ConnectionHarness.StartAsync(postgres, upstream => upstream.TokenDelay = TimeSpan.FromMilliseconds(80));
        await harness.EnableConnectorAsync(harness.Alice);
        var browser = await harness.SignedInBrowserAsync(harness.Alice.Phone, harness.Alpha.Id);

        // 1. iss 对不上时，即使同时带了 error=access_denied 也必须判 CONNECTION_FLOW_STATE_INVALID，不看 error。
        var (badIssFlow, _) = await harness.BeginAndApproveCallbackAsync(browser, "example-mcp", overrideIss: "https://attacker.test", error: "access_denied", errorDescription: "SHOULD_NOT_APPEAR");
        var (_, badIssBody, r1) = await browser.Json(HttpMethod.Get, $"api/identity/connection-flows/{badIssFlow:D}");
        r1.Dispose();
        Assert.Equal("failed", badIssBody.GetProperty("status").GetString());
        Assert.Equal("CONNECTION_FLOW_STATE_INVALID", badIssBody.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain("SHOULD_NOT_APPEAR", badIssBody.GetRawText(), StringComparison.Ordinal);

        // 2. 对方声明支持 iss 而回调省略 iss -> 流程失败 CONNECTION_FLOW_STATE_INVALID。
        var (missingIssFlow, _) = await harness.BeginAndApproveCallbackAsync(browser, "example-mcp", omitIss: true);
        var (_, missingIssBody, r2) = await browser.Json(HttpMethod.Get, $"api/identity/connection-flows/{missingIssFlow:D}");
        r2.Dispose();
        Assert.Equal("failed", missingIssBody.GetProperty("status").GetString());
        Assert.Equal("CONNECTION_FLOW_STATE_INVALID", missingIssBody.GetProperty("error").GetProperty("code").GetString());

        // 3. iss 对得上且对方带 error -> CONNECTION_DENIED，error_description 不泄露。
        var (deniedFlow, _) = await harness.BeginAndApproveCallbackAsync(browser, "example-mcp", error: "access_denied", errorDescription: "UPSTREAM_TEXT_LEAK_CHECK");
        var (_, deniedBody, r3) = await browser.Json(HttpMethod.Get, $"api/identity/connection-flows/{deniedFlow:D}");
        r3.Dispose();
        Assert.Equal("failed", deniedBody.GetProperty("status").GetString());
        Assert.Equal("CONNECTION_DENIED", deniedBody.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain("UPSTREAM_TEXT_LEAK_CHECK", deniedBody.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("UPSTREAM_TEXT_LEAK_CHECK", string.Join("\n", harness.Host.Logs.Entries.Select(e => e.Message)), StringComparison.Ordinal);

        // 4. 重复参数、未知 state、跨浏览器回调 -> 直接回 422 CONNECTION_FLOW_STATE_INVALID，不跳转，原流程仍是 pending。
        var (_, startBody, r4) = await browser.Json(HttpMethod.Post, "api/identity/connections/example-mcp/begin", new { });
        r4.Dispose();
        var pendingFlowId = Guid.Parse(startBody.GetProperty("flow").GetString()!);
        var query = QueryHelpers.ParseQuery(new Uri(startBody.GetProperty("redirect_uri").GetString()!).Query);
        var state = query["state"].ToString();
        var code = harness.Upstream.IssueCode(query);

        using (var dupResp = await browser.Http.GetAsync($"/connect/grant/callback/example-mcp?state={state}&code={code}&code={code}&iss={Uri.EscapeDataString(harness.Upstream.Issuer)}", Ct))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, dupResp.StatusCode);
            using var dupDoc = JsonDocument.Parse(await dupResp.Content.ReadAsStringAsync(Ct));
            Assert.Equal("CONNECTION_FLOW_STATE_INVALID", dupDoc.RootElement.GetProperty("code").GetString());
        }
        using (var unknownStateResp = await browser.Http.GetAsync("/connect/grant/callback/example-mcp?state=unknown-state&code=x", Ct))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, unknownStateResp.StatusCode);

        var foreignBrowser = harness.Host.NewBrowser();
        using (var foreignResp = await foreignBrowser.Http.GetAsync($"/connect/grant/callback/example-mcp?state={state}&code={code}&iss={Uri.EscapeDataString(harness.Upstream.Issuer)}", Ct))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, foreignResp.StatusCode);

        // 5. 并发 5 路同一回调 + 随后重放：只换一次令牌，每次都 302 到落点。
        var validCallback = $"/connect/grant/callback/example-mcp?state={state}&code={code}&iss={Uri.EscapeDataString(harness.Upstream.Issuer)}";
        var exchangesBefore = harness.Upstream.TokenExchanges.Count;
        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => browser.Http.GetAsync(validCallback, Ct)));
        foreach (var resp in responses)
        {
            using (resp)
            {
                Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
                Assert.Equal($"{ConnectionHarness.LandingPath}?flow={pendingFlowId:D}", resp.Headers.Location?.OriginalString);
            }
        }
        using (var replayResp = await browser.Http.GetAsync(validCallback, Ct))
            Assert.Equal(HttpStatusCode.Redirect, replayResp.StatusCode);
        Assert.Equal(exchangesBefore + 1, harness.Upstream.TokenExchanges.Count);

        // 6. 过期的 state：回调直接回 422 不跳转；读流程时转为 failed CONNECTION_FLOW_STATE_INVALID。
        var (_, expStart, r5) = await browser.Json(HttpMethod.Post, "api/identity/connections/example-mcp/begin", new { });
        r5.Dispose();
        var expFlowId = Guid.Parse(expStart.GetProperty("flow").GetString()!);
        var expQuery = QueryHelpers.ParseQuery(new Uri(expStart.GetProperty("redirect_uri").GetString()!).Query);
        var expCode = harness.Upstream.IssueCode(expQuery);
        harness.Host.Clock.Advance(TimeSpan.FromMinutes(11));
        using (var expResp = await browser.Http.GetAsync($"/connect/grant/callback/example-mcp?state={expQuery["state"]}&code={expCode}&iss={Uri.EscapeDataString(harness.Upstream.Issuer)}", Ct))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, expResp.StatusCode);
        var (_, expFlowBody, r6) = await browser.Json(HttpMethod.Get, $"api/identity/connection-flows/{expFlowId:D}");
        r6.Dispose();
        Assert.Equal("failed", expFlowBody.GetProperty("status").GetString());
        Assert.Equal("CONNECTION_FLOW_STATE_INVALID", expFlowBody.GetProperty("error").GetProperty("code").GetString());

        // 7. 限流：窗口重置后连续发起超过上限回 429 RATE_LIMITED 并带 Retry-After。
        harness.Host.Service.Connections.MaxBeginsPerMinute = 3;
        harness.Host.Clock.Advance(TimeSpan.FromMinutes(2));
        for (var i = 0; i < 3; i++)
        {
            var (okStatus, _, rOk) = await browser.Json(HttpMethod.Post, "api/identity/connections/example-mcp/begin", new { });
            rOk.Dispose();
            Assert.Equal(HttpStatusCode.OK, okStatus);
        }
        var (limitedStatus, limitedBody, limitedRaw) = await browser.Json(HttpMethod.Post, "api/identity/connections/example-mcp/begin", new { });
        using (limitedRaw)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, limitedStatus);
            Assert.True(limitedRaw.Headers.RetryAfter?.Delta is not null || limitedRaw.Headers.TryGetValues("Retry-After", out _));
            Assert.Equal("RATE_LIMITED", limitedBody.GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task 对方不声明支持iss且回调无iss时放行_回调前被禁用不换令牌()
    {
        await using var harness = await ConnectionHarness.StartAsync(postgres, upstream => upstream.IssuerParameterSupported = false);
        await harness.EnableConnectorAsync(harness.Alice);
        var browser = await harness.SignedInBrowserAsync(harness.Alice.Phone, harness.Alpha.Id);

        // 对方不声明支持 iss 且回调没有 iss -> 正常完成。
        var (okFlow, _) = await harness.BeginAndApproveCallbackAsync(browser, "example-mcp", omitIss: true);
        var (_, okBody, r1) = await browser.Json(HttpMethod.Get, $"api/identity/connection-flows/{okFlow:D}");
        r1.Dispose();
        Assert.Equal("completed", okBody.GetProperty("status").GetString());

        // 发起后管理员关掉连接器 -> 回调不换令牌，流程失败 CONNECTION_NOT_ENABLED。
        var (_, midStart, r2) = await browser.Json(HttpMethod.Post, "api/identity/connections/example-mcp/begin", new { });
        r2.Dispose();
        var midFlowId = Guid.Parse(midStart.GetProperty("flow").GetString()!);
        var midQuery = QueryHelpers.ParseQuery(new Uri(midStart.GetProperty("redirect_uri").GetString()!).Query);
        var midCode = harness.Upstream.IssueCode(midQuery);

        var adminGw = harness.GatewayMemberClient(harness.Alice, ConnectionGatewayEndpoints.ManagePermission);
        using (var disableResp = await adminGw.PutAsync("/api/connections/admin/connectors/example-mcp",
            new StringContent(JsonSerializer.Serialize(new { enabled = false, expected_revision = 1 }), Encoding.UTF8, "application/json"), Ct))
            Assert.Equal(HttpStatusCode.OK, disableResp.StatusCode);

        var exchangesBefore = harness.Upstream.TokenExchanges.Count;
        using (var cbResp = await browser.Http.GetAsync($"/connect/grant/callback/example-mcp?state={midQuery["state"]}&code={midCode}", Ct))
            Assert.Equal(HttpStatusCode.Redirect, cbResp.StatusCode);
        Assert.Equal(exchangesBefore, harness.Upstream.TokenExchanges.Count);

        var (_, midBody, r3) = await browser.Json(HttpMethod.Get, $"api/identity/connection-flows/{midFlowId:D}");
        r3.Dispose();
        Assert.Equal("failed", midBody.GetProperty("status").GetString());
        Assert.Equal("CONNECTION_NOT_ENABLED", midBody.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task 重连先吊销旧令牌并只留一条授权记录_密钥库写不进去时吊销刚拿到的新令牌且不建记录()
    {
        await using var harness = await ConnectionHarness.StartAsync(postgres);
        await harness.EnableConnectorAsync(harness.Alice);
        var browser = await harness.SignedInBrowserAsync(harness.Alice.Phone, harness.Alpha.Id);

        // 首次连接。
        var (firstFlow, _) = await harness.BeginAndApproveCallbackAsync(browser, "example-mcp");
        var (_, firstBody, r1) = await browser.Json(HttpMethod.Get, $"api/identity/connection-flows/{firstFlow:D}");
        r1.Dispose();
        Assert.Equal("completed", firstBody.GetProperty("status").GetString());
        var firstRef = harness.Secrets.SingleTenantReference;

        // 重连：旧令牌（先 refresh 再 access）被吊销、旧密钥被删除、只留一条新的授权记录。
        var (secondFlow, _) = await harness.BeginAndApproveCallbackAsync(browser, "example-mcp");
        var (_, secondBody, r2) = await browser.Json(HttpMethod.Get, $"api/identity/connection-flows/{secondFlow:D}");
        r2.Dispose();
        Assert.Equal("completed", secondBody.GetProperty("status").GetString());

        var revokes = harness.Upstream.Revocations.ToArray();
        Assert.Equal(2, revokes.Length);
        Assert.True(harness.Upstream.RefreshFor(1) == revokes[0].Token && revokes[0].TokenTypeHint == "refresh_token", "吊销次序或凭据不匹配。");
        Assert.True(harness.Upstream.AccessFor(1) == revokes[1].Token && revokes[1].TokenTypeHint == "access_token", "吊销次序或凭据不匹配。");
        Assert.False(harness.Secrets.Contains(firstRef));
        var secondRef = harness.Secrets.SingleTenantReference;
        Assert.True(firstRef != secondRef, "重连应使用独立引用。");
        Assert.Equal("1", await harness.Host.Text("SELECT COUNT(*) FROM plugin_kun_identity.connection_grants"));
        Assert.Equal(2, (await harness.ConnectionAuditsAsync()).Count(r => r.CapabilityId == ConnectionAudit.ConnectCapability));

        // 密钥库写入失败：刚拿到的令牌到对方吊销、流程失败 UNAVAILABLE、旧连接不受影响。
        harness.Secrets.FailWrites = true;
        var (failFlow, _) = await harness.BeginAndApproveCallbackAsync(browser, "example-mcp");
        var (_, failBody, r3) = await browser.Json(HttpMethod.Get, $"api/identity/connection-flows/{failFlow:D}");
        r3.Dispose();
        Assert.Equal("failed", failBody.GetProperty("status").GetString());
        Assert.Equal("UNAVAILABLE", failBody.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains(harness.Upstream.Revocations, call => call.Token == harness.Upstream.RefreshFor(3) && call.TokenTypeHint == "refresh_token");
        Assert.Contains(harness.Upstream.Revocations, call => call.Token == harness.Upstream.AccessFor(3) && call.TokenTypeHint == "access_token");
        Assert.True(secondRef == harness.Secrets.SingleTenantReference, "旧授权的引用已改变。");
        Assert.Equal("1", await harness.Host.Text("SELECT COUNT(*) FROM plugin_kun_identity.connection_grants"));
    }

    [Fact]
    public async Task 令牌端点地址不放行时发起连接不连对方_返回CONNECTION_ADDRESS_NOT_ALLOWED()
    {
        using var trap = new TcpTrap();
        await using var harness = await ConnectionHarness.StartAsync(postgres,
            upstream => upstream.OverrideTokenEndpoint = $"http://127.0.0.2:{trap.Port}/token");
        await harness.EnableConnectorAsync(harness.Alice);
        var browser = await harness.SignedInBrowserAsync(harness.Alice.Phone, harness.Alpha.Id);

        var (status, body, raw) = await browser.Json(HttpMethod.Post, "api/identity/connections/example-mcp/begin", new { });
        raw.Dispose();
        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Equal("CONNECTION_ADDRESS_NOT_ALLOWED", body.GetProperty("code").GetString());
        Assert.DoesNotContain("127.0.0.2", body.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0, trap.Accepted);
    }
}
