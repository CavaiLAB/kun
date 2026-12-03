using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Http;

namespace Kun.Identity.Server.Tests;

public sealed class ConnectionBrokerTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Mcp = "/api/connections/example-mcp/mcp";
    private const string Self = "/api/identity/connections/usage";
    private const string Admin = "/api/connections/admin/usage";
    private static CancellationToken Ct => ConnectionSupport.Ct;

    [Fact]
    public async Task 两端白名单与原样请求体_成员缓存与租户三数()
    {
        await using var h = await ConnectionHarness.StartAsync(postgres);
        await h.EnableConnectorAsync(h.Alice);
        var alice = await h.SignedInBrowserAsync(h.Alice.Phone, h.Alpha.Id);
        var bob = await h.SignedInBrowserAsync(h.Bob.Phone, h.Alpha.Id);
        await h.BeginAndApproveCallbackAsync(alice);
        await h.BeginAndApproveCallbackAsync(bob);
        var gateway = h.GatewayMemberClient(h.Alice, ConnectionGatewayEndpoints.ReadPermission);
        var other = h.GatewayMemberClient(h.Bob);
        var marker = Guid.NewGuid().ToString("N");
        var projection = new List<(string Method, bool Headers, bool Bearer, string Body)>();
        h.Upstream.McpReply = async http =>
        {
            using var reader = new StreamReader(http.Request.Body, Encoding.UTF8);
            var text = await reader.ReadToEndAsync(http.RequestAborted);
            var header = http.Request.Headers;
            var knownBearer = header.Authorization.ToString() == "Bearer " + h.Upstream.AccessFor(http.Request.Method == "POST" ? 1 : 2);
            projection.Add((http.Request.Method,
                header["Mcp-Session-Id"] == "session" && header["Mcp-Param-Unit"] == "mm" &&
                header["Last-Event-ID"] == "4" && header["Mcp-Name"].Count == 0 &&
                !header.ContainsKey(TestGatewayAuthHandler.HeaderName) && !header.ContainsKey("Cookie") &&
                !header.ContainsKey("traceparent") && !header.ContainsKey("Origin") && header.UserAgent == ConnectorEgress.UserAgent,
                knownBearer, text));
            http.Response.Headers["Mcp-Session-Id"] = "next-session";
            http.Response.Headers.SetCookie = "server-cookie=fixture";
            http.Response.Headers.WWWAuthenticate = "Bearer";
            http.Response.Headers["X-Internal"] = "private";
            await http.Response.WriteAsJsonAsync(new { received = true }, http.RequestAborted);
        };
        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Get, HttpMethod.Delete })
        {
            using var input = new HttpRequestMessage(method, Mcp);
            input.Headers.TryAddWithoutValidation("Authorization", "Bearer " + marker);
            input.Headers.TryAddWithoutValidation("Cookie", "source=fixture");
            input.Headers.Add("Origin", "https://example.test");
            input.Headers.Add("Mcp-Session-Id", "session");
            input.Headers.Add("Last-Event-ID", "4");
            input.Headers.Add("Mcp-Param-Unit", "mm");
            input.Headers.Add("Mcp-Name", "redacted");
            input.Headers.Connection.Add("Mcp-Name");
            if (method == HttpMethod.Post) input.Content = new StringContent(" { \"v\" : 1 } ", Encoding.UTF8, "application/json");
            using var reply = await (method == HttpMethod.Post ? gateway : other).SendAsync(input, Ct);
            Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
            Assert.Equal("next-session", Assert.Single(reply.Headers.GetValues("Mcp-Session-Id")));
            Assert.False(reply.Headers.Contains("Set-Cookie") || reply.Headers.Contains("WWW-Authenticate") || reply.Headers.Contains("X-Internal"));
            Assert.True(reply.Headers.CacheControl?.NoStore);
        }
        Assert.Collection(projection, call => Assert.Equal("POST", call.Method), call => Assert.Equal("GET", call.Method), call => Assert.Equal("DELETE", call.Method));
        Assert.All(projection, call => Assert.True(call.Headers && call.Bearer));
        Assert.Equal(" { \"v\" : 1 } ", projection[0].Body);
        Assert.Equal(2, h.Secrets.Operations.Count(op => op.Op == "resolve" && op.TenantId is not null));
        Assert.DoesNotContain(h.Host.Logs.Entries, entry => entry.Level >= Microsoft.Extensions.Logging.LogLevel.Information &&
            entry.Message.Contains("/api/connections/{connectorId}/mcp", StringComparison.Ordinal));
        Assert.Equal(1, await Requests(alice.Http, Self));
        Assert.Equal(2, await Requests(bob.Http, Self));
        Assert.Equal(3, await Requests(gateway, Admin));
        Assert.Equal(0, await Requests(h.GatewayMemberClient(h.BetaUser, ConnectionGatewayEndpoints.ReadPermission), Admin));
        await Error(other, Mcp + "?probe=1", HttpStatusCode.BadRequest, "INPUT_INVALID");
        await Error(other, "/api/connections/unknown/mcp", HttpStatusCode.NotFound, "NOT_FOUND");
        await Error(other, Mcp, HttpStatusCode.MethodNotAllowed, "METHOD_NOT_ALLOWED", HttpMethod.Put);
        using var big = await other.PostAsync(Mcp, new ByteArrayContent(new byte[4 * 1024 * 1024 + 1]), Ct);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
        var rows = await Report(gateway, Admin);
        var row = Assert.Single(rows.GetProperty("items").EnumerateArray());
        Assert.Equal(6, row.GetProperty("requests").GetInt32());
        Assert.Equal(3, row.GetProperty("refused").GetInt32());
        Assert.Equal(0, row.GetProperty("upstream_errors").GetInt32());
        Assert.Equal(5, row.EnumerateObject().Count());
        await Error(gateway, Admin + "?from=2026-01-01&to=2026-04-01", HttpStatusCode.BadRequest, "INPUT_INVALID");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 临近过期并发仅刷一次_完整写回_再收到401只重试一次(bool rotate)
    {
        await using var h = await ConnectionHarness.StartAsync(postgres, oauth => { oauth.InitialLifetimeSeconds = 45; oauth.RotateRefresh = rotate; });
        await Connect(h);
        h.Upstream.TokenDelay = TimeSpan.FromMilliseconds(150);
        var calls = 0;
        var accept = true;
        h.Upstream.McpReply = async http =>
        {
            Interlocked.Increment(ref calls);
            if (accept && http.Request.Headers.Authorization.ToString() == "Bearer " + h.Upstream.AccessFor(2))
                await http.Response.WriteAsJsonAsync(new { ok = true }, http.RequestAborted);
            else http.Response.StatusCode = 401;
        };
        var gateway = h.GatewayMemberClient(h.Alice);
        var burst = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => gateway.GetAsync(Mcp, Ct)));
        try { Assert.All(burst, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode)); }
        finally { foreach (var response in burst) response.Dispose(); }
        Assert.Equal(1, h.Upstream.RefreshCalls);
        Assert.Equal(1, h.Secrets.Operations.Count(op => op.Op == "rotate"));
        Assert.Equal("2", await h.Host.Text("SELECT token_version FROM plugin_qian_identity.connection_grants"));
        accept = false;
        await Error(gateway, Mcp, HttpStatusCode.Conflict, "CONNECTION_REAUTH_REQUIRED");
        Assert.Equal(2, h.Upstream.RefreshCalls);
        Assert.Equal(8, calls);
        Assert.Equal("reauth_required", await h.Host.Text("SELECT status FROM plugin_qian_identity.connection_grants"));
        var audit = Assert.Single(await h.ConnectionAuditsAsync(), record => record.CapabilityId == ConnectionAudit.RefreshCapability);
        Assert.Equal("invalid_token", audit.Payload.GetProperty("oauthError").GetString());
        Assert.Equal(h.Alice.Member.Id.ToString("D"), audit.OnBehalfOf);
        await Error(gateway, Mcp, HttpStatusCode.Conflict, "CONNECTION_REAUTH_REQUIRED");
        Assert.Equal(8, calls);
    }

    [Theory]
    [InlineData(400, false, "CONNECTION_REAUTH_REQUIRED")]
    [InlineData(200, true, "CONNECTION_REAUTH_REQUIRED")]
    [InlineData(503, false, "BAD_GATEWAY")]
    public async Task 刷新拒绝_写回失败与三十秒冷却(int upstreamStatus, bool rejectWrite, string expected)
    {
        await using var h = await ConnectionHarness.StartAsync(postgres, oauth => oauth.InitialLifetimeSeconds = 40);
        await Connect(h);
        h.Upstream.RefreshStatus = upstreamStatus;
        h.Secrets.FailWrites = rejectWrite;
        var client = h.GatewayMemberClient(h.Alice);
        await Error(client, Mcp, expected == "BAD_GATEWAY" ? HttpStatusCode.BadGateway : HttpStatusCode.Conflict, expected);
        Assert.Equal(1, h.Upstream.RefreshCalls);
        var audit = Assert.Single(await h.ConnectionAuditsAsync(), record => record.CapabilityId == ConnectionAudit.RefreshCapability);
        Assert.Equal(rejectWrite ? "token_write_failed" : upstreamStatus == 503 ? "upstream_unavailable" : "oauth_error", audit.Payload.GetProperty("cause").GetString());
        if (upstreamStatus == 503)
        {
            await Error(client, Mcp, HttpStatusCode.BadGateway, expected);
            Assert.Equal(1, h.Upstream.RefreshCalls);
            h.Host.Clock.Advance(TimeSpan.FromSeconds(31));
            h.Upstream.RefreshStatus = 200;
            h.Upstream.McpReply = http => http.Response.WriteAsJsonAsync(new { ok = true }, http.RequestAborted);
            using var retry = await client.GetAsync(Mcp, Ct);
            Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
            Assert.Equal(2, h.Upstream.RefreshCalls);
        }
        else
        {
            Assert.Equal("reauth_required", await h.Host.Text("SELECT status FROM plugin_qian_identity.connection_grants"));
            Assert.Equal(rejectWrite ? 2 : 0, h.Upstream.Revocations.Count);
        }
    }

    [Fact]
    public async Task 上游已轮换但答复中断时不会二次使用旧凭据()
    {
        await using var h = await ConnectionHarness.StartAsync(postgres, oauth => { oauth.InitialLifetimeSeconds = 30; oauth.InterruptRefreshResponse = true; });
        await Connect(h);
        var client = h.GatewayMemberClient(h.Alice);
        await Error(client, Mcp, HttpStatusCode.Conflict, "CONNECTION_REAUTH_REQUIRED");
        h.Host.Clock.Advance(TimeSpan.FromSeconds(31));
        await Error(client, Mcp, HttpStatusCode.Conflict, "CONNECTION_REAUTH_REQUIRED");
        Assert.Equal(1, h.Upstream.RefreshCalls);
        Assert.Equal("reauth_required", await h.Host.Text("SELECT status FROM plugin_qian_identity.connection_grants"));
        Assert.Single(await h.ConnectionAuditsAsync(), record => record.CapabilityId == ConnectionAudit.RefreshCapability);
    }

    [Fact]
    public async Task 上游协议状态挑战与错误映射_撤权立即阻止热缓存()
    {
        await using var h = await ConnectionHarness.StartAsync(postgres);
        var browser = await Connect(h);
        var client = h.GatewayMemberClient(h.Alice, ConnectionGatewayEndpoints.ReadPermission);
        var status = 403;
        var challenge = "insufficient_scope";
        var count = 0;
        h.Upstream.McpReply = async http =>
        {
            ++count;
            http.Response.StatusCode = status;
            http.Response.Headers.WWWAuthenticate = $"Bearer realm=\"mock\", error=\"{challenge}\"";
            http.Response.Headers.RetryAfter = "12";
            http.Response.Headers.Location = "/other";
            await http.Response.WriteAsJsonAsync(new { fixture = true }, http.RequestAborted);
        };
        await Error(client, Mcp, HttpStatusCode.Conflict, "CONNECTION_SCOPE_INSUFFICIENT");
        challenge = "different";
        using (var pass = await client.GetAsync(Mcp, Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, pass.StatusCode);
            Assert.False(pass.Headers.Contains("WWW-Authenticate"));
            Assert.True((await pass.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("fixture").GetBoolean());
        }
        status = 302;
        await Error(client, Mcp, HttpStatusCode.BadGateway, "BAD_GATEWAY");
        status = 503;
        using (var mapped = await client.GetAsync(Mcp, Ct))
        {
            Assert.Equal(HttpStatusCode.BadGateway, mapped.StatusCode);
            Assert.Equal("BAD_GATEWAY", (await mapped.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
            Assert.Equal(TimeSpan.FromSeconds(12), mapped.Headers.RetryAfter?.Delta);
        }
        status = 429;
        using (var limited = await client.GetAsync(Mcp, Ct))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(12), limited.Headers.RetryAfter?.Delta);
        }
        var (disconnected, _, raw) = await browser.Json(HttpMethod.Post, "api/identity/connections/example-mcp:disconnect");
        raw.Dispose();
        Assert.Equal(HttpStatusCode.OK, disconnected);
        await Error(client, Mcp, HttpStatusCode.Conflict, "CONNECTION_REQUIRED");
        Assert.Equal(5, count);
        var report = await Report(client, Admin);
        var row = Assert.Single(report.GetProperty("items").EnumerateArray());
        Assert.Equal(6, row.GetProperty("requests").GetInt32());
        Assert.Equal(2, row.GetProperty("refused").GetInt32());
        Assert.Equal(2, row.GetProperty("upstream_errors").GetInt32());
    }

    [Fact]
    public async Task 八路SSE立即送达_第九路限流_断开传播到上游并释放槽位()
    {
        await using var h = await ConnectionHarness.StartAsync(postgres);
        await Connect(h);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Upstream.McpReply = async http =>
        {
            http.Response.ContentType = "text/event-stream";
            await http.Response.WriteAsync("data: ready\n\n", http.RequestAborted);
            await http.Response.Body.FlushAsync(http.RequestAborted);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, http.RequestAborted); }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { disconnected.TrySetResult(); }
        };
        var gateway = h.GatewayMemberClient(h.Alice);
        var streams = new List<HttpResponseMessage>();
        try
        {
            for (var i = 0; i < 8; i++)
            {
                var response = await gateway.GetAsync(Mcp, HttpCompletionOption.ResponseHeadersRead, Ct);
                streams.Add(response);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal("no", Assert.Single(response.Headers.GetValues("X-Accel-Buffering")));
                var source = await response.Content.ReadAsStreamAsync(Ct);
                using var reader = new StreamReader(source, leaveOpen: true);
                Assert.Equal("data: ready", await reader.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct));
            }
            using var limited = await gateway.GetAsync(Mcp, Ct);
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
            Assert.NotNull(limited.Headers.RetryAfter);
            streams[0].Dispose();
            await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(12), Ct);
            using var release = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            release.CancelAfter(TimeSpan.FromSeconds(10));
            while (await h.Host.Text("SELECT count(*) FROM plugin_qian_identity.connection_stream_slots WHERE membership_id=@id", ("id", h.Alice.Member.Id)) != "7")
                await Task.Delay(20, release.Token);
            using var retry = await gateway.GetAsync(Mcp, HttpCompletionOption.ResponseHeadersRead, Ct);
            Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        }
        finally { foreach (var stream in streams) stream.Dispose(); }
    }

    [Fact]
    public async Task 第180个UTC日仍可查询_第181个日物理清除()
    {
        await using var h = await ConnectionHarness.StartAsync(postgres);
        var today = DateOnly.FromDateTime(h.Host.Clock.GetUtcNow().UtcDateTime);
        var kept = today.AddDays(-178);
        var expired = today.AddDays(-179);
        foreach (var day in new[] { kept, expired })
        {
            await h.Host.Exec("""
                INSERT INTO plugin_qian_identity.connection_usage_days VALUES (@day,@tenant);
                INSERT INTO plugin_qian_identity.connection_usage (tenant_id,membership_id,connector_id,date,requests,refused,upstream_errors)
                VALUES (@tenantText,@member,'example-mcp',@day,2,1,0)
                """, ("day", day), ("tenant", h.Alpha.Id), ("tenantText", h.Alpha.Id.ToString("D")), ("member", h.Alice.Member.Id));
        }
        h.Host.Clock.Advance(TimeSpan.FromDays(1));
        var range = $"?from={expired:yyyy-MM-dd}&to={kept:yyyy-MM-dd}";
        var reader = await h.SignedInBrowserAsync(h.Alice.Phone, h.Alpha.Id);
        Assert.Equal(2, await Requests(reader.Http, Self + range));
        Assert.Equal(2, await Requests(h.GatewayMemberClient(h.Alice, ConnectionGatewayEndpoints.ReadPermission), Admin + range));
        await h.Host.Service.Connections.ProcessPendingRevocationsAsync(10, Ct);
        Assert.Equal("1", await h.Host.Text("SELECT count(*) FROM plugin_qian_identity.connection_usage"));
        Assert.Equal("1", await h.Host.Text("SELECT count(*) FROM plugin_qian_identity.connection_usage_days"));
        Assert.Equal(kept.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), await h.Host.Text("SELECT date::text FROM plugin_qian_identity.connection_usage"));
    }

    [Fact]
    public async Task 两个身份宿主共库共密钥_独立缓存仅刷一次_另一副本热缓存挡不住断开()
    {
        await using var first = await ConnectionHarness.StartAsync(postgres, oauth => oauth.InitialLifetimeSeconds = 30);
        var account = await Connect(first);
        await using var second = await ConnectionHarness.StartAsync(postgres, primary: first);
        Assert.NotEqual(first.Host.Issuer, second.Host.Issuer);
        first.Upstream.TokenDelay = TimeSpan.FromMilliseconds(200);
        var forwarded = 0;
        first.Upstream.McpReply = async http =>
        {
            Interlocked.Increment(ref forwarded);
            Assert.True(http.Request.Headers.Authorization.ToString() == "Bearer " + first.Upstream.AccessFor(2));
            await http.Response.WriteAsJsonAsync(new { ok = true }, http.RequestAborted);
        };
        var one = first.GatewayMemberClient(first.Alice);
        var two = second.GatewayMemberClient(second.Alice);
        var replies = await Task.WhenAll(one.GetAsync(Mcp, Ct), two.GetAsync(Mcp, Ct));
        try { Assert.All(replies, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode)); }
        finally { foreach (var response in replies) response.Dispose(); }
        Assert.Equal(1, first.Upstream.RefreshCalls);
        Assert.Equal(1, first.Secrets.Operations.Count(op => op.Op == "rotate"));
        var reads = first.Secrets.Operations.Count(op => op.Op == "resolve" && op.TenantId is not null);
        using (var warm = await two.GetAsync(Mcp, Ct)) Assert.Equal(HttpStatusCode.OK, warm.StatusCode);
        Assert.Equal(reads, first.Secrets.Operations.Count(op => op.Op == "resolve" && op.TenantId is not null));
        var (status, _, raw) = await account.Json(HttpMethod.Post, "api/identity/connections/example-mcp:disconnect");
        raw.Dispose();
        Assert.Equal(HttpStatusCode.OK, status);
        await Error(two, Mcp, HttpStatusCode.Conflict, "CONNECTION_REQUIRED");
        Assert.Equal(3, forwarded);
    }

    [Fact]
    public async Task 取刷新凭据期间会话已注销_不向对方提交()
    {
        await using var h = await ConnectionHarness.StartAsync(postgres, oauth => oauth.InitialLifetimeSeconds = 40);
        await Connect(h);
        h.Secrets.BeforeVersionRead = () => h.Host.Exec("UPDATE plugin_qian_identity.sessions SET revoked_at=now() WHERE id=@id", ("id", h.Alice.SessionId));
        await Error(h.GatewayMemberClient(h.Alice), Mcp, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        Assert.Equal(0, h.Upstream.RefreshCalls);
        Assert.Equal("1", await h.Host.Text("SELECT count(*) FROM plugin_qian_identity.connection_grants WHERE status='active' AND refresh_started_at IS NULL"));
    }

    [Fact]
    public async Task 重连收回旧授权与旧授权准备刷新可以交错完成()
    {
        await using var h = await ConnectionHarness.StartAsync(postgres, oauth => oauth.InitialLifetimeSeconds = 30);
        var browser = await Connect(h);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Secrets.BeforeVersionRead = () => { entered.TrySetResult(); return release.Task.WaitAsync(Ct); };
        var client = h.GatewayMemberClient(h.Alice);
        var request = client.GetAsync(Mcp, Ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var reconnect = h.BeginAndApproveCallbackAsync(browser);
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            wait.CancelAfter(TimeSpan.FromSeconds(10));
            while (await h.Host.Text("SELECT count(*) FROM plugin_qian_identity.connection_grants WHERE revoke_reason='reconnected'") == "0")
                await Task.Delay(15, wait.Token);
        }
        finally { release.TrySetResult(); }
        using var result = await request.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        await reconnect.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(0, h.Upstream.RefreshCalls);
        Assert.Equal("1", await h.Host.Text("SELECT count(*) FROM plugin_qian_identity.connection_grants WHERE status='active'"));
    }

    [Fact]
    public void 过期缓存即使无人再取也能清走()
    {
        var cache = new ConnectionAccessCache();
        var now = DateTimeOffset.UtcNow;
        var grant = new ConnectionGrantRow { Id = Guid.NewGuid() };
        Assert.Null(cache.Find(grant, now, out var generation));
        cache.Remember(grant, Guid.NewGuid().ToString("N"), now.AddMinutes(1), now, generation);
        Assert.Equal(0, cache.Prune(now));
        Assert.Equal(1, cache.Prune(now.AddMinutes(1)));
        Assert.Equal(0, cache.Prune(now.AddMinutes(3)));
    }

    [Fact]
    public async Task 无类型的202只接受实际空正文_响应不能用逐跳标记藏正文()
    {
        await using var h = await ConnectionHarness.StartAsync(postgres);
        await Connect(h);
        var client = h.GatewayMemberClient(h.Alice);
        h.Upstream.McpReply = http => { http.Response.StatusCode = 202; return Task.CompletedTask; };
        using (var empty = await client.GetAsync(Mcp, Ct)) Assert.Equal(HttpStatusCode.Accepted, empty.StatusCode);
        h.Upstream.McpReply = async http =>
        {
            http.Response.StatusCode = 202;
            await http.Response.Body.WriteAsync(new byte[] { 1 }, http.RequestAborted);
        };
        await Error(client, Mcp, HttpStatusCode.BadGateway, "BAD_GATEWAY");
        h.Upstream.McpReply = async http =>
        {
            http.Response.Headers.Connection = "Content-Type";
            await http.Response.WriteAsJsonAsync(new { ok = true }, http.RequestAborted);
        };
        await Error(client, Mcp, HttpStatusCode.BadGateway, "BAD_GATEWAY");
    }

    private static async Task<AccountsHost.Browser> Connect(ConnectionHarness h)
    {
        await h.EnableConnectorAsync(h.Alice);
        var browser = await h.SignedInBrowserAsync(h.Alice.Phone, h.Alpha.Id);
        await h.BeginAndApproveCallbackAsync(browser);
        return browser;
    }

    private static async Task<JsonElement> Report(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task<long> Requests(HttpClient client, string path) =>
        (await Report(client, path)).GetProperty("items").EnumerateArray().Sum(row => row.GetProperty("requests").GetInt64());

    private static async Task Error(HttpClient client, string path, HttpStatusCode status, string code, HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        using var response = await client.SendAsync(request, Ct);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
    }
}
