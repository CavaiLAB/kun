using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kun.Gateway;
using Kun.Testing;
using Kun.Testing.Containers;
using Kun.Testing.Gateway;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.Tokens;

namespace Kun.Identity.Server.Tests;

public sealed class ConnectionGatewayStreamTests(PostgresFixture postgres, RedisFixture redis) : IClassFixture<PostgresFixture>, IClassFixture<RedisFixture>
{
    private static CancellationToken Ct => ConnectionSupport.Ct;

    [Fact]
    public async Task 正式网关换签和身份代发逐帧转回_实际静默105秒后继续_取消到达假MCP()
    {
        using var tls = GatewayTestHost.Certificate();
        using var signing = RSA.Create(2048);
        using var verification = RSA.Create(signing.ExportParameters(false));
        using var port = LoopbackPort.Reserve();
        const string issuer = "https://gateway.test/s2s";
        const string audience = "jiangxin-platform";

        await using var accounts = await ConnectionHarness.StartAsync(postgres);
        await accounts.EnableConnectorAsync(accounts.Alice);
        var account = await accounts.SignedInBrowserAsync(accounts.Alice.Phone, accounts.Alpha.Id);
        await accounts.BeginAndApproveCallbackAsync(account);
        var code = await account.Code() ?? throw new InvalidOperationException("测试成员未获得授权码");
        using var exchange = await account.Grant("web", new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code.Code,
            ["code_verifier"] = code.Verifier,
            ["redirect_uri"] = accounts.Host.Redirect
        });
        Assert.Equal(HttpStatusCode.OK, exchange.StatusCode);
        var external = (await exchange.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("access_token").GetString()!;
        await using var broker = await ConnectionHarness.StartAsync(postgres, primary: accounts, gatewayValidation: new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = issuer,
            ValidateAudience = true,
            ValidAudience = audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new RsaSecurityKey(verification),
            ValidateLifetime = true,
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            ClockSkew = TimeSpan.FromSeconds(30)
        });
        await using var gateway = await GatewayTestHost.Start(port, tls, accounts.Host.Issuer, "web", AccountsHost.Resource, accounts.Host.Secret,
            redis.ConnectionString, issuer,
            [new GatewayRoute("connections-mcp", "/api/connections/{connectorId}/mcp", audience) { Credential = "access-token", Streaming = true, RateLimiterPolicy = "user" }],
            [new GatewayCluster(audience, broker.Host.Issuer)], signing);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visited = 0;
        var clean = false;
        accounts.Upstream.McpReply = async http =>
        {
            Interlocked.Increment(ref visited);
            clean = http.Request.Headers.Authorization.ToString() == "Bearer " + accounts.Upstream.AccessFor(1) &&
                http.Request.Headers["Last-Event-ID"] == "40" && http.Request.Headers["MCP-Protocol-Version"] == "2025-11-25" &&
                !http.Request.Headers.ContainsKey("Cookie") && !http.Request.Headers.ContainsKey("traceparent");
            http.Response.ContentType = "text/event-stream";
            http.Response.Headers["Mcp-Session-Id"] = "stream-session";
            http.Response.Headers.SetCookie = "fixture=value";
            http.Response.Headers.WWWAuthenticate = "Bearer";
            try
            {
                await http.Response.WriteAsync("id: 41\ndata: first\n\n", http.RequestAborted);
                await http.Response.Body.FlushAsync(http.RequestAborted);
                await release.Task.WaitAsync(http.RequestAborted);
                await Task.Delay(TimeSpan.FromSeconds(105), http.RequestAborted);
                await http.Response.WriteAsync("id: 42\ndata: second\n\n", http.RequestAborted);
                await http.Response.Body.FlushAsync(http.RequestAborted);
                await Task.Delay(Timeout.InfiniteTimeSpan, http.RequestAborted);
            }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { canceled.TrySetResult(); }
        };

        var (agent, _) = GatewayTestHost.Browser(tls);
        using var client = agent;
        var target = new Uri(gateway.Address, "/api/connections/example-mcp/mcp");
        using (var anonymous = await client.GetAsync(target, Ct)) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", external);
        request.Headers.Add("Last-Event-ID", "40");
        request.Headers.Add("MCP-Protocol-Version", "2025-11-25");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using (var result = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.Equal("no", Assert.Single(result.Headers.GetValues("X-Accel-Buffering")));
            Assert.Equal("stream-session", Assert.Single(result.Headers.GetValues("Mcp-Session-Id")));
            Assert.False(result.Headers.Contains("Set-Cookie") || result.Headers.Contains("WWW-Authenticate"));
            await using var body = await result.Content.ReadAsStreamAsync(Ct);
            using var lines = new StreamReader(body, Encoding.UTF8);
            Assert.Equal("id: 41", await lines.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct));
            Assert.Equal("data: first", await lines.ReadLineAsync(Ct));
            Assert.Equal("", await lines.ReadLineAsync(Ct));
            var start = Stopwatch.GetTimestamp();
            release.SetResult();
            Assert.Equal("id: 42", await lines.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(135), Ct));
            Assert.True(Stopwatch.GetElapsedTime(start) > TimeSpan.FromSeconds(100));
            Assert.Equal("data: second", await lines.ReadLineAsync(Ct));
        }
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Equal(1, visited);
        Assert.True(clean);
        Assert.Equal("1", await broker.Host.Text("SELECT sum(requests) FROM plugin_kun_identity.connection_usage"));
        var disclosure = broker.Host.Logs.Messages.Any(line => line.Contains(external, StringComparison.Ordinal) ||
            line.Contains(accounts.Upstream.AccessFor(1), StringComparison.Ordinal) || line.Contains(accounts.Upstream.RefreshFor(1), StringComparison.Ordinal));
        Assert.False(disclosure, "代发日志包含测试凭据");
    }
}
