using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kun.Tenancy;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace Kun.Identity.Server.Tests;

public sealed class ConnectionIsolationEvidenceTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Mcp = "/api/connections/example-mcp/mcp";
    private const string Setting = "/api/connections/admin/connectors/example-mcp";
    private static CancellationToken Ct => ConnectionSupport.Ct;

    [Theory]
    [InlineData("admin", HttpStatusCode.Conflict, "CONNECTION_REQUIRED")]
    [InlineData("disable", HttpStatusCode.Conflict, "CONNECTION_NOT_ENABLED")]
    [InlineData("remove", HttpStatusCode.Unauthorized, "UNAUTHENTICATED")]
    [InlineData("suspend", HttpStatusCode.Unauthorized, "UNAUTHENTICATED")]
    public async Task 第一副本撤权后第二副本立即拒绝热缓存_另一个租户照常调用(string operation, HttpStatusCode status, string code)
    {
        await using var first = await ConnectionHarness.StartAsync(postgres, oauth => oauth.ResourceScopes = ["mcp.read", "mcp.write", "docs.read"], useSecondConnector: true);
        await first.EnableConnectorAsync(first.Alice);
        await first.EnableConnectorAsync(first.Alice, "second-mcp");
        await first.EnableConnectorAsync(first.BetaUser);
        var bob = await first.SignedInBrowserAsync(first.Bob.Phone, first.Alpha.Id);
        await first.BeginAndApproveCallbackAsync(bob);
        await first.BeginAndApproveCallbackAsync(bob, "second-mcp");
        await first.BeginAndApproveCallbackAsync(await first.SignedInBrowserAsync(first.BetaUser.Phone, first.Beta.Id));
        await using var peer = await ConnectionHarness.StartAsync(postgres, primary: first, useSecondConnector: true);
        var member = peer.GatewayMemberClient(peer.Bob);
        var beta = peer.GatewayMemberClient(peer.BetaUser);
        var admin = first.GatewayMemberClient(first.Alice, ConnectionGatewayEndpoints.ManagePermission);
        var received = new ConcurrentQueue<int>();
        first.Upstream.McpReply = async http =>
        {
            var bearer = http.Request.Headers.Authorization.ToString();
            received.Enqueue(Enumerable.Range(1, 3).SingleOrDefault(i => bearer == "Bearer " + first.Upstream.AccessFor(i)));
            await http.Response.WriteAsJsonAsync(new { ok = true }, http.RequestAborted);
        };
        await Ok(member, Mcp);
        await Ok(member, "/api/connections/second-mcp/mcp");
        await Ok(beta, Mcp);
        switch (operation)
        {
            case "admin":
                var grant = await first.Host.Text("SELECT id::text FROM plugin_qian_identity.connection_grants WHERE membership_id=@member AND connector_id='example-mcp'", ("member", first.Bob.Member.Id));
                using (var reply = await admin.PostAsync($"/api/connections/admin/grants/{grant}:revoke", null, Ct)) Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
                break;
            case "disable":
                await first.Host.Exec("UPDATE plugin_qian_identity.connection_grants SET access_expires_at=now() WHERE membership_id=@member AND connector_id='example-mcp'", ("member", first.Bob.Member.Id));
                using (var reply = await admin.PutAsJsonAsync(Setting, new { enabled = false, expected_revision = 1 }, Ct))
                {
                    Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
                    Assert.Equal(1, (await reply.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("revoking").GetInt32());
                }
                break;
            case "remove":
                using (first.Host.Tenant.BeginScope(first.Alpha.Id))
                    await first.Host.Service.Directory.DeleteMemberAsync(first.Bob.Member.Id, "directory_delete", Ct);
                break;
            case "suspend":
                first.Host.Tenants.SetStatus(first.Alpha.Id, TenantStatus.Suspended);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(operation));
        }
        await Rejected(member, Mcp, status, code);
        await Ok(beta, Mcp);
        if (operation is "disable" or "admin")
        {
            await Ok(member, "/api/connections/second-mcp/mcp");
            Assert.Equal([1, 2, 3, 3, 2], received.ToArray());
        }
        else Assert.Equal([1, 2, 3, 3], received.ToArray());
        Assert.Equal(0, first.Upstream.RefreshCalls);
    }

    [Fact]
    public async Task 代发与刷新都执行出网地址核验_拒绝只按登记连接器计数()
    {
        await using var first = await ConnectionHarness.StartAsync(postgres, oauth => oauth.UseLocalhostName = true,
            configureSettings: settings => settings[ConnectionSupport.Prefix + "0:AllowedInternalAddresses:1"] = "::1");
        await first.EnableConnectorAsync(first.Alice);
        await first.BeginAndApproveCallbackAsync(await first.SignedInBrowserAsync(first.Alice.Phone, first.Alpha.Id));
        await using var peer = await ConnectionHarness.StartAsync(postgres, primary: first,
            configureSettings: settings => settings[ConnectionSupport.Prefix + "0:AllowedInternalAddresses:0"] = "127.0.0.2");
        var measurement = new ConcurrentQueue<(string Name, bool Safe)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, active) =>
        {
            if (instrument.Meter.Name == "Kun.Identity.Connections") active.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            var safe = tags.Length == 1 && tags[0].Key == "connector" && tags[0].Value is string id && ConnectorRegistry.IsValidId(id);
            measurement.Enqueue((instrument.Name, safe));
        });
        listener.Start();
        var forwarded = 0;
        first.Upstream.McpReply = http => { Interlocked.Increment(ref forwarded); return Task.CompletedTask; };
        var client = peer.GatewayMemberClient(peer.Alice);
        await Rejected(client, Mcp, HttpStatusCode.BadGateway, "CONNECTION_ADDRESS_NOT_ALLOWED");
        await first.Host.Exec("UPDATE plugin_qian_identity.connection_grants SET access_expires_at=now()");
        await Rejected(client, Mcp, HttpStatusCode.BadGateway, "CONNECTION_ADDRESS_NOT_ALLOWED");
        Assert.Equal(0, forwarded);
        Assert.Equal(0, first.Upstream.RefreshCalls);
        var failure = Assert.Single(await first.ConnectionAuditsAsync(), r => r.CapabilityId == ConnectionAudit.RefreshCapability);
        Assert.Equal("address_not_allowed", failure.Payload.GetProperty("cause").GetString());
        Assert.Equal("2/2/0", await first.Host.Text("SELECT requests || '/' || refused || '/' || upstream_errors FROM plugin_qian_identity.connection_usage"));
        Assert.Contains(measurement, x => x.Name == "kun.connections.requests");
        Assert.Contains(measurement, x => x.Name == "kun.connections.refused");
        Assert.All(measurement, x => Assert.True(x.Safe));
    }

    [Fact]
    public async Task 关掉连接器后即使对方吊销超时仍删除本地并审计()
    {
        await using var h = await ConnectionHarness.StartAsync(postgres, oauth => oauth.OmitRefreshToken = true);
        await h.EnableConnectorAsync(h.Alice);
        await h.BeginAndApproveCallbackAsync(await h.SignedInBrowserAsync(h.Bob.Phone, h.Alpha.Id));
        h.Upstream.StallRevocation = true;
        var admin = h.GatewayMemberClient(h.Alice, ConnectionGatewayEndpoints.ManagePermission);
        using (var reply = await admin.PutAsJsonAsync(Setting, new { enabled = false, expected_revision = 1 }, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
            Assert.Equal(1, (await reply.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("revoking").GetInt32());
        }
        await Rejected(h.GatewayMemberClient(h.Bob), Mcp, HttpStatusCode.Conflict, "CONNECTION_NOT_ENABLED");
        await h.Host.Service.Connections.ProcessPendingRevocationsAsync(10, Ct);
        Assert.Single(h.Upstream.Revocations);
        Assert.Equal(0, h.Secrets.TenantReferenceCount);
        Assert.Equal("0", await h.Host.Text("SELECT count(*) FROM plugin_qian_identity.connection_grants"));
        var audit = Assert.Single(await h.ConnectionAuditsAsync(), r => r.CapabilityId == ConnectionAudit.RevokeCapability);
        Assert.Equal("failed", audit.Payload.GetProperty("upstreamRevocation").GetString());
        Assert.Equal("tenant_disabled", audit.Payload.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task 回调与刷新重新核令牌端点_另一连接器的回调不能消费流程()
    {
        await using var denied = await FakeUpstream.StartAsync(listenAddress: IPAddress.IPv6Loopback);
        await using var h = await ConnectionHarness.StartAsync(postgres, useSecondConnector: true);
        await h.EnableConnectorAsync(h.Alice);
        await h.EnableConnectorAsync(h.Alice, "second-mcp");
        var alice = await h.SignedInBrowserAsync(h.Alice.Phone, h.Alpha.Id);
        var bob = await h.SignedInBrowserAsync(h.Bob.Phone, h.Alpha.Id);
        await h.BeginAndApproveCallbackAsync(bob);
        var (begin, flow, raw) = await alice.Json(HttpMethod.Post, "api/identity/connections/example-mcp/begin", new { });
        raw.Dispose();
        Assert.Equal(HttpStatusCode.OK, begin);
        var id = flow.GetProperty("flow").GetGuid();
        var query = QueryHelpers.ParseQuery(new Uri(flow.GetProperty("redirect_uri").GetString()!).Query);
        var args = new Dictionary<string, string?> { ["state"] = query["state"], ["iss"] = h.Upstream.Issuer, ["code"] = h.Upstream.IssueCode(query) };
        using (var wrong = await alice.Http.GetAsync(QueryHelpers.AddQueryString("/connect/grant/callback/second-mcp", args), Ct))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.StatusCode);
        var (_, pending, stillPending) = await alice.Json(HttpMethod.Get, $"api/identity/connection-flows/{id:D}");
        stillPending.Dispose();
        Assert.Equal("pending", pending.GetProperty("status").GetString());
        h.Upstream.OverrideTokenEndpoint = denied.Origin + "/token";
        h.MetadataClock.Advance(TimeSpan.FromHours(2));
        using (var callback = await alice.Http.GetAsync(QueryHelpers.AddQueryString("/connect/grant/callback/example-mcp", args), Ct))
            Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        var (_, failed, complete) = await alice.Json(HttpMethod.Get, $"api/identity/connection-flows/{id:D}");
        complete.Dispose();
        Assert.Equal("failed", failed.GetProperty("status").GetString());
        Assert.Equal("CONNECTION_ADDRESS_NOT_ALLOWED", failed.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("0", await h.Host.Text("SELECT count(*) FROM plugin_qian_identity.connection_grants WHERE membership_id=@id", ("id", h.Alice.Member.Id)));
        await h.Host.Exec("UPDATE plugin_qian_identity.connection_grants SET access_expires_at=now() WHERE membership_id=@id", ("id", h.Bob.Member.Id));
        await Rejected(h.GatewayMemberClient(h.Bob), Mcp, HttpStatusCode.BadGateway, "CONNECTION_ADDRESS_NOT_ALLOWED");
        Assert.Equal(0, h.Upstream.RefreshCalls);
        Assert.Single(h.Upstream.TokenExchanges);
        Assert.True(denied.Requests.IsEmpty, "未登记端点收到了请求。");
        var audit = Assert.Single(await h.ConnectionAuditsAsync(), r => r.CapabilityId == ConnectionAudit.RefreshCapability);
        Assert.Equal("address_not_allowed", audit.Payload.GetProperty("cause").GetString());
    }

    [Fact]
    public async Task 已收到刷新请求的对方超时_只尝试一次并要求重连()
    {
        await using var h = await ConnectionHarness.StartAsync(postgres, oauth => oauth.InitialLifetimeSeconds = 30);
        await h.EnableConnectorAsync(h.Alice);
        await h.BeginAndApproveCallbackAsync(await h.SignedInBrowserAsync(h.Alice.Phone, h.Alpha.Id));
        h.Upstream.StallRefresh = true;
        var client = h.GatewayMemberClient(h.Alice);
        await Rejected(client, Mcp, HttpStatusCode.Conflict, "CONNECTION_REAUTH_REQUIRED");
        h.Host.Clock.Advance(TimeSpan.FromMinutes(1));
        await Rejected(client, Mcp, HttpStatusCode.Conflict, "CONNECTION_REAUTH_REQUIRED");
        Assert.Equal(1, h.Upstream.RefreshCalls);
        Assert.Single(await h.ConnectionAuditsAsync(), r => r.CapabilityId == ConnectionAudit.RefreshCapability);
    }

    [Fact]
    public async Task 无会话的MCP新修订_跨端保留方法名称和参数_服务决定405()
    {
        await using var h = await ConnectionHarness.StartAsync(postgres);
        await h.EnableConnectorAsync(h.Alice);
        await h.BeginAndApproveCallbackAsync(await h.SignedInBrowserAsync(h.Alice.Phone, h.Alpha.Id));
        var client = h.GatewayMemberClient(h.Alice);
        var valid = false;
        h.Upstream.McpReply = async http =>
        {
            if (http.Request.Method != "POST") { http.Response.StatusCode = 405; return; }
            var request = await http.Request.ReadFromJsonAsync<JsonElement>(http.RequestAborted);
            valid = http.Request.Headers["MCP-Protocol-Version"] == "2026-07-28" && !http.Request.Headers.ContainsKey("Mcp-Session-Id") &&
                http.Request.Headers["Mcp-Method"] == request.GetProperty("method").GetString() &&
                http.Request.Headers["Mcp-Name"] == request.GetProperty("params").GetProperty("name").GetString() &&
                http.Request.Headers["Mcp-Param-Unit"] == request.GetProperty("params").GetProperty("arguments").GetProperty("unit").GetString();
            await http.Response.WriteAsJsonAsync(new { jsonrpc = "2.0", id = 1, result = new { content = Array.Empty<object>() } }, http.RequestAborted);
        };
        using var input = new HttpRequestMessage(HttpMethod.Post, Mcp)
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "measure", arguments = new { unit = "mm" } } })
        };
        input.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        input.Headers.Add("Mcp-Method", "tools/call");
        input.Headers.Add("Mcp-Name", "measure");
        input.Headers.Add("Mcp-Param-Unit", "mm");
        using var reply = await client.SendAsync(input, Ct);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        Assert.True(valid);
        Assert.Equal(1, (await reply.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32());
        foreach (var verb in new[] { HttpMethod.Get, HttpMethod.Delete })
        {
            using var request = new HttpRequestMessage(verb, Mcp);
            request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
            using var unsupported = await client.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, unsupported.StatusCode);
        }
    }

    private static async Task Ok(HttpClient client, string path)
    {
        using var reply = await client.GetAsync(path, Ct);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
    }

    private static async Task Rejected(HttpClient client, string path, HttpStatusCode status, string code)
    {
        using var reply = await client.GetAsync(path, Ct);
        Assert.Equal(status, reply.StatusCode);
        var body = await reply.Content.ReadAsStringAsync(Ct);
        using var json = JsonDocument.Parse(body);
        Assert.Equal(code, json.RootElement.GetProperty("code").GetString());
        Assert.False(body.Contains("127.0.0.", StringComparison.Ordinal), "错误答复包含本机地址");
    }
}
