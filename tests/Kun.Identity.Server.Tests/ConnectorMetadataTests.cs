using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using static Kun.Identity.Server.Tests.ConnectionSupport;

namespace Kun.Identity.Server.Tests;

// 核对连接器对方的元数据（ADR-025 §4.1）：进程内两个假服务，一个当 MCP 服务（资源），一个当授权服务器，都在回环地址上，登记里明写放行 127.0.0.1。
// 核对全程经出网组件；核不过时发起连接回 502（地址不放行是 CONNECTION_ADDRESS_NOT_ALLOWED，其余是 BAD_GATEWAY），连接器显示为 unavailable，
// 原因只进服务端日志（连接器编号与原因类别），错误与日志里没有地址，也没有对方答复的原文。
public sealed class ConnectorMetadataTests
{
    private const string BadGateway = "BAD_GATEWAY";
    private const string NotAllowed = "CONNECTION_ADDRESS_NOT_ALLOWED";
    private const string Marker = "upstream-said-something-secret";

    private sealed class Scenario : IAsyncDisposable
    {
        private Scenario(FakeUpstream mcp, FakeUpstream auth, string host, string issuerPath)
        {
            Mcp = mcp; Auth = auth; Host = host; IssuerPath = issuerPath;
            Challenge = $"http://{host}:{mcp.Port}/.well-known/oauth-protected-resource/mcp";
            ServerPath = issuerPath.Length == 0 ? "/.well-known/oauth-authorization-server" : "/.well-known/oauth-authorization-server" + issuerPath;
            ResourceDocument = new JsonObject
            {
                ["resource"] = Resource,
                ["authorization_servers"] = new JsonArray(Issuer),
                ["scopes_supported"] = new JsonArray("mcp.read", "mcp.write"),
                ["bearer_methods_supported"] = new JsonArray("header"),
                ["resource_documentation"] = Marker
            };
            ServerDocument = new JsonObject
            {
                ["issuer"] = Issuer,
                ["authorization_endpoint"] = Issuer + "/authorize",
                ["token_endpoint"] = Issuer + "/token",
                ["revocation_endpoint"] = Issuer + "/revoke",
                ["code_challenge_methods_supported"] = new JsonArray("S256"),
                ["response_types_supported"] = new JsonArray("code"),
                ["authorization_response_iss_parameter_supported"] = true,
                ["token_endpoint_auth_methods_supported"] = new JsonArray("client_secret_basic", "client_secret_post"),
                ["scopes_supported"] = new JsonArray("mcp.read", "offline_access"),
                ["service_documentation"] = Marker
            };
        }

        internal FakeUpstream Mcp { get; }
        internal FakeUpstream Auth { get; }
        internal FakeResolver Resolver { get; } = new();
        internal AccountsHost.CapturedLogs Logs { get; } = new();
        internal AccountsHost.ManualClock Clock { get; } = new(new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero));
        internal ConnectorRegistry Registry { get; private set; } = null!;
        internal ConnectorEgress Egress { get; private set; } = null!;
        internal ConnectorMetadataService Service { get; private set; } = null!;
        internal ConnectorRegistration Connector => Registry.All[0];
        internal string Host { get; }
        internal string IssuerPath { get; }
        internal string Resource => $"http://{Host}:{Mcp.Port}/mcp";
        internal string Issuer => $"http://{Host}:{Auth.Port}{IssuerPath}";
        internal JsonObject ResourceDocument { get; set; }
        internal JsonObject ServerDocument { get; set; }
        internal string? RawResource { get; set; }
        internal string? Challenge { get; set; }
        internal int ProbeStatus { get; set; } = StatusCodes.Status401Unauthorized;
        internal bool ServeAtPath { get; set; } = true;
        internal bool ServeAtRoot { get; set; }
        internal string ServerPath { get; set; }
        internal int Fetches => Mcp.Requests.Count + Auth.Requests.Count;

        // allowLoopback：登记里明写放行 127.0.0.1；不放行时资源地址与 issuer 改用 localhost 这个名字（启动校验不收没放行的 IP 字面量），解析器替身把它解析成 127.0.0.1。
        internal static async Task<Scenario> StartAsync(bool allowLoopback = true, string issuerPath = "", TimeSpan? requestTimeout = null, params (string Key, string? Value)[] extra)
        {
            var mcp = await FakeUpstream.StartAsync();
            var auth = await FakeUpstream.StartAsync();
            var scenario = new Scenario(mcp, auth, allowLoopback ? "127.0.0.1" : "localhost", issuerPath);
            scenario.Resolver.Map("localhost", "127.0.0.1");
            mcp.Handle = scenario.HandleMcp;
            auth.Handle = scenario.HandleAuth;
            (string, string?)[] settings = [("ClientSecretRef", "secretRef://platform/connectors/example-mcp"), .. allowLoopback ? [("AllowedInternalAddresses:0", (string?)"127.0.0.1")] : Array.Empty<(string, string?)>(), .. extra];
            scenario.Registry = Registry(true, Entry(0, "example-mcp", scenario.Resource, scenario.Issuer, settings));
            scenario.Egress = Egress(scenario.Registry, scenario.Logs, scenario.Resolver);
            scenario.Service = new ConnectorMetadataService(scenario.Registry, scenario.Egress, scenario.Logs.CreateLogger(ConnectorEgress.LogCategory), scenario.Clock)
            {
                RequestTimeout = requestTimeout ?? TimeSpan.FromSeconds(5),
                ValidationTimeout = TimeSpan.FromSeconds(20)
            };
            return scenario;
        }

        internal Task HandleMcp(HttpContext http)
        {
            var path = http.Request.Path.Value;
            if (HttpMethods.IsPost(http.Request.Method) && path == "/mcp")
            {
                http.Response.StatusCode = ProbeStatus;
                if (ProbeStatus == StatusCodes.Status401Unauthorized)
                    http.Response.Headers.WWWAuthenticate = Challenge is null ? "Bearer realm=\"mcp\"" : $"Bearer realm=\"mcp\", resource_metadata=\"{Challenge}\"";
                return Task.CompletedTask;
            }
            if (HttpMethods.IsGet(http.Request.Method) && (ServeAtPath && path == "/.well-known/oauth-protected-resource/mcp" || ServeAtRoot && path == "/.well-known/oauth-protected-resource"))
                return Json(http, RawResource ?? ResourceDocument.ToJsonString());
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        internal Task HandleAuth(HttpContext http)
        {
            if (HttpMethods.IsGet(http.Request.Method) && http.Request.Path.Value == ServerPath) return Json(http, ServerDocument.ToJsonString());
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        internal static Task Json(HttpContext http, string body)
        {
            http.Response.ContentType = "application/json";
            return http.Response.WriteAsync(body, http.RequestAborted);
        }

        /// <summary>核对不过：错误码、原因类别都对，连接器显示为 unavailable，错误与日志里没有地址、没有对方的原文。</summary>
        internal async Task Rejected(string code, string reason)
        {
            var error = await Assert.ThrowsAsync<Kun.Errors.ErrorException>(() => Service.GetAsync(Connector, Ct));
            Assert.Equal(code, error.Error.Code.Code);
            Assert.Equal(ConnectorAvailability.Unavailable, Service.Availability(Connector.Id));
            var logged = Assert.Single(Logs.Entries, entry => entry.Message.Contains("没有核对过", StringComparison.Ordinal));
            Assert.Equal(LogLevel.Warning, logged.Level);
            Assert.Contains("example-mcp", logged.Message, StringComparison.Ordinal);
            Assert.EndsWith("Reason=" + reason, logged.Message, StringComparison.Ordinal);
            foreach (var secret in new[] { "127.0.0.1", "localhost", "connector.test", Marker })
            {
                Assert.DoesNotContain(secret, error.Message, StringComparison.Ordinal);
                Assert.All(Logs.Entries, entry => Assert.DoesNotContain(secret, entry.Message, StringComparison.Ordinal));
            }
        }

        public async ValueTask DisposeAsync()
        {
            Service.Dispose();
            Egress.Dispose();
            await Mcp.DisposeAsync();
            await Auth.DisposeAsync();
        }
    }

    [Fact]
    public async Task 质询里的resource_metadata取到元数据_核对通过_端点与标记记下_结果缓存一小时()
    {
        await using var s = await Scenario.StartAsync();
        Assert.Equal(ConnectorAvailability.Unknown, s.Service.Availability("example-mcp"));
        var metadata = await s.Service.GetAsync(s.Connector, Ct);
        Assert.Equal(s.Issuer, metadata.Issuer);
        Assert.Equal(new Uri(s.Issuer + "/authorize"), metadata.AuthorizationEndpoint);
        Assert.Equal(new Uri(s.Issuer + "/token"), metadata.TokenEndpoint);
        Assert.Equal(new Uri(s.Issuer + "/revoke"), metadata.RevocationEndpoint);
        Assert.True(metadata.IssuerParameterSupported); Assert.True(metadata.OfflineAccessSupported);
        Assert.Equal(["mcp.read", "mcp.write"], metadata.ResourceScopes);
        Assert.Equal("client_secret_basic", metadata.TokenEndpointAuthMethod);
        Assert.Equal(ConnectorAvailability.Available, s.Service.Availability("example-mcp"));

        // 先是一个不带令牌的 MCP 请求，再取质询里给的资源元数据，最后取授权服务器元数据。
        var probe = s.Mcp.Requests.First();
        Assert.Equal(("POST", "/mcp"), (probe.Method, probe.Path));
        Assert.False(probe.Headers.ContainsKey("Authorization"));
        Assert.Equal(1, s.Mcp.Count("/.well-known/oauth-protected-resource/mcp"));
        Assert.Equal(1, s.Auth.Count("/.well-known/oauth-authorization-server"));
        Assert.Contains(s.Logs.Entries, entry => entry.Level == LogLevel.Information && entry.Message.Contains("example-mcp", StringComparison.Ordinal));

        var fetches = s.Fetches;
        s.Clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Same(metadata, await s.Service.GetAsync(s.Connector, Ct));
        Assert.Equal(fetches, s.Fetches);
        s.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.NotSame(metadata, await s.Service.GetAsync(s.Connector, Ct));
        Assert.Equal(fetches * 2, s.Fetches);
    }

    [Fact]
    public async Task 质询里没有resource_metadata时退回众所周知地址_先路径插入式再根上的()
    {
        await using (var s = await Scenario.StartAsync())
        {
            s.Challenge = null;
            await s.Service.GetAsync(s.Connector, Ct);
            Assert.Equal(["/mcp", "/.well-known/oauth-protected-resource/mcp"], s.Mcp.Requests.Select(request => request.Path));
        }
        await using (var s = await Scenario.StartAsync())
        {
            // 不是 401 的答复（不认人的服务）同样退回；路径插入式没有就取根上的。
            s.ProbeStatus = StatusCodes.Status404NotFound; s.ServeAtPath = false; s.ServeAtRoot = true;
            await s.Service.GetAsync(s.Connector, Ct);
            Assert.Equal(["/mcp", "/.well-known/oauth-protected-resource/mcp", "/.well-known/oauth-protected-resource"], s.Mcp.Requests.Select(request => request.Path));
        }
        await using (var s = await Scenario.StartAsync())
        {
            // 路径插入式回了 200 却不是 JSON 对象（比如单页应用的兜底页）：换下一个。
            s.Challenge = null; s.ServeAtRoot = true;
            s.Mcp.Handle = http => http.Request.Path == "/.well-known/oauth-protected-resource/mcp" ? Scenario.Json(http, "<!doctype html>") : s.HandleMcp(http);
            await s.Service.GetAsync(s.Connector, Ct);
        }
    }

    [Theory]
    [InlineData("trailing-slash")]
    [InlineData("case")]
    [InlineData("other-host")]
    [InlineData("missing")]
    [InlineData("number")]
    public async Task 资源元数据的resource与登记的不逐字节相同就不通过(string variant)
    {
        await using var s = await Scenario.StartAsync();
        if (variant == "missing") s.ResourceDocument.Remove("resource");
        else s.ResourceDocument["resource"] = variant switch
        {
            "trailing-slash" => s.Resource + "/",
            "case" => s.Resource.Replace("/mcp", "/MCP", StringComparison.Ordinal),
            "other-host" => $"http://localhost:{s.Mcp.Port}/mcp",
            _ => JsonValue.Create(42)
        };
        await s.Rejected(BadGateway, MetadataReasons.ResourceMismatch);
    }

    [Theory]
    [InlineData("other", MetadataReasons.IssuerNotListed)]
    [InlineData("trailing-slash", MetadataReasons.IssuerNotListed)]
    [InlineData("empty", MetadataReasons.IssuerNotListed)]
    [InlineData("missing", MetadataReasons.IssuerNotListed)]
    [InlineData("string", MetadataReasons.MetadataInvalid)]
    public async Task 登记的Issuer不在authorization_servers里就不通过(string variant, string reason)
    {
        await using var s = await Scenario.StartAsync();
        if (variant == "missing") s.ResourceDocument.Remove("authorization_servers");
        else s.ResourceDocument["authorization_servers"] = variant switch
        {
            "other" => new JsonArray("https://evil.connector.test"),
            "trailing-slash" => new JsonArray(s.Issuer + "/"),
            "empty" => new JsonArray(),
            _ => JsonValue.Create(s.Issuer)
        };
        await s.Rejected(BadGateway, reason);
        Assert.Empty(s.Auth.Requests);
    }

    [Theory]
    [InlineData("trailing-slash")]
    [InlineData("other")]
    [InlineData("missing")]
    public async Task 授权服务器元数据的issuer与登记的不逐字节相同就不通过(string variant)
    {
        await using var s = await Scenario.StartAsync();
        if (variant == "missing") s.ServerDocument.Remove("issuer");
        else s.ServerDocument["issuer"] = variant == "other" ? "https://evil.connector.test" : s.Issuer + "/";
        await s.Rejected(BadGateway, MetadataReasons.IssuerMismatch);
    }

    [Theory]
    [InlineData("plain", MetadataReasons.PkceUnsupported)]
    [InlineData("lowercase", MetadataReasons.PkceUnsupported)]
    [InlineData("missing", MetadataReasons.PkceUnsupported)]
    [InlineData("string", MetadataReasons.MetadataInvalid)]
    public async Task 没有S256就不通过(string variant, string reason)
    {
        await using var s = await Scenario.StartAsync();
        if (variant == "missing") s.ServerDocument.Remove("code_challenge_methods_supported");
        else s.ServerDocument["code_challenge_methods_supported"] = variant switch
        {
            "plain" => new JsonArray("plain"),
            "lowercase" => new JsonArray("s256"),
            _ => JsonValue.Create("S256")
        };
        await s.Rejected(BadGateway, reason);
    }

    [Theory]
    [InlineData("token_endpoint", "http://auth.connector.test/token", MetadataReasons.EndpointNotHttps)]
    [InlineData("authorization_endpoint", "ftp://auth.connector.test/authorize", MetadataReasons.EndpointNotHttps)]
    [InlineData("revocation_endpoint", "http://192.0.2.10/revoke", MetadataReasons.EndpointNotHttps)]
    [InlineData("authorization_endpoint", "https://user@auth.connector.test/authorize", MetadataReasons.EndpointInvalid)]
    [InlineData("revocation_endpoint", "https://auth.connector.test/revoke#x", MetadataReasons.EndpointInvalid)]
    [InlineData("token_endpoint", "/token", MetadataReasons.EndpointInvalid)]
    [InlineData("token_endpoint", "", MetadataReasons.EndpointInvalid)]
    [InlineData("token_endpoint", null, MetadataReasons.EndpointInvalid)]
    [InlineData("authorization_endpoint", null, MetadataReasons.EndpointInvalid)]
    public async Task 端点要合HTTPS规则(string field, string? value, string reason)
    {
        await using var s = await Scenario.StartAsync();
        if (value is null) s.ServerDocument.Remove(field);
        else s.ServerDocument[field] = value;
        await s.Rejected(BadGateway, reason);
    }

    [Theory]
    [InlineData("authorization_endpoint", "https://login.connector.test/authorize", "10.0.0.7", EgressReasons.InternalAddress)]
    [InlineData("token_endpoint", "https://token.connector.test/token", "192.168.1.20", EgressReasons.InternalAddress)]
    [InlineData("revocation_endpoint", "https://revoke.connector.test/revoke", "169.254.169.254", EgressReasons.CloudMetadata)]
    [InlineData("token_endpoint", "https://[fd00:ec2::254]/token", null, EgressReasons.CloudMetadata)]
    public async Task 元数据里的端点解析到没放行的地址_回CONNECTION_ADDRESS_NOT_ALLOWED(string field, string endpoint, string? address, string reason)
    {
        await using var s = await Scenario.StartAsync();
        var host = new Uri(endpoint).IdnHost;
        if (address is not null) s.Resolver.Map(host, "192.0.2.10", address);
        s.ServerDocument[field] = endpoint;
        await s.Rejected(NotAllowed, reason);
    }

    [Fact]
    public async Task 元数据里的端点都解析到公网地址时通过_身份服务不去连它们()
    {
        await using var s = await Scenario.StartAsync();
        s.Resolver.Map("login.connector.test", "192.0.2.10");
        s.Resolver.Map("token.connector.test", "198.51.100.7", "2001:db8::7");
        s.Resolver.Map("revoke.connector.test", "203.0.113.9");
        s.ServerDocument["authorization_endpoint"] = "https://login.connector.test/authorize?prompt=consent";
        s.ServerDocument["token_endpoint"] = "https://token.connector.test/token";
        s.ServerDocument["revocation_endpoint"] = "https://revoke.connector.test/revoke";
        var metadata = await s.Service.GetAsync(s.Connector, Ct);
        Assert.Equal("https://login.connector.test/authorize?prompt=consent", metadata.AuthorizationEndpoint.AbsoluteUri);
        Assert.Equal(1, s.Resolver.Calls("login.connector.test")); Assert.Equal(1, s.Resolver.Calls("token.connector.test")); Assert.Equal(1, s.Resolver.Calls("revoke.connector.test"));
    }

    [Theory]
    [InlineData("https://169.254.169.254/latest/meta-data/", NotAllowed, EgressReasons.CloudMetadata)]
    [InlineData("https://internal.connector.test/prm", NotAllowed, EgressReasons.InternalAddress)]
    [InlineData("http://192.0.2.10/prm", BadGateway, MetadataReasons.ResourceMetadataInvalid)]
    [InlineData("not a url", BadGateway, MetadataReasons.ResourceMetadataInvalid)]
    [InlineData("https://user@public.connector.test/prm", BadGateway, MetadataReasons.ResourceMetadataInvalid)]
    public async Task 质询里给的资源元数据地址同样要合规_同样核地址(string location, string code, string reason)
    {
        await using var s = await Scenario.StartAsync();
        s.Resolver.Map("internal.connector.test", "10.1.1.1");
        s.Challenge = location;
        await s.Rejected(code, reason);
        Assert.Equal(0, s.Mcp.Count("/.well-known/oauth-protected-resource/mcp"));
        Assert.Empty(s.Auth.Requests);
    }

    [Fact]
    public async Task 资源地址本身没放行时一个请求都不发()
    {
        await using var s = await Scenario.StartAsync(allowLoopback: false);
        await s.Rejected(NotAllowed, EgressReasons.InternalAddress);
        Assert.Empty(s.Mcp.Requests); Assert.Empty(s.Auth.Requests);
    }

    [Fact]
    public async Task 不跟随重定向()
    {
        using var trap = new TcpTrap();
        await using (var s = await Scenario.StartAsync())
        {
            s.Mcp.Handle = http =>
            {
                if (http.Request.Path != "/.well-known/oauth-protected-resource/mcp") return s.HandleMcp(http);
                http.Response.StatusCode = StatusCodes.Status302Found;
                http.Response.Headers.Location = $"http://127.0.0.1:{trap.Port}/.well-known/oauth-protected-resource/mcp";
                return Task.CompletedTask;
            };
            await s.Rejected(BadGateway, MetadataReasons.UpstreamRedirect);
        }
        await using (var s = await Scenario.StartAsync())
        {
            s.Auth.Handle = http =>
            {
                http.Response.StatusCode = StatusCodes.Status301MovedPermanently;
                http.Response.Headers.Location = $"http://127.0.0.1:{trap.Port}/";
                return Task.CompletedTask;
            };
            await s.Rejected(BadGateway, MetadataReasons.UpstreamRedirect);
        }
        Assert.Equal(0, trap.Accepted);
    }

    [Fact]
    public async Task 超大的元数据不读完就不通过()
    {
        await using (var s = await Scenario.StartAsync())
        {
            s.RawResource = "{\"padding\":\"" + new string('x', 100 * 1024) + "\"}";
            await s.Rejected(BadGateway, EgressReasons.ResponseTooLarge);
        }
        await using (var s = await Scenario.StartAsync())
        {
            s.ServerDocument["padding"] = new string('x', ConnectorMetadataService.MaxDocumentBytes);
            await s.Rejected(BadGateway, EgressReasons.ResponseTooLarge);
        }
    }

    [Fact]
    public async Task 慢的元数据与慢的探测都超时_不通过()
    {
        await using (var s = await Scenario.StartAsync(requestTimeout: TimeSpan.FromMilliseconds(300)))
        {
            s.Mcp.Handle = async http =>
            {
                if (http.Request.Path == "/.well-known/oauth-protected-resource/mcp") await Task.Delay(TimeSpan.FromSeconds(30), http.RequestAborted);
                await s.HandleMcp(http);
            };
            var watch = Stopwatch.StartNew();
            await s.Rejected(BadGateway, EgressReasons.ResponseTimeout);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "用了 " + watch.Elapsed);
        }
        await using (var s = await Scenario.StartAsync(requestTimeout: TimeSpan.FromMilliseconds(300)))
        {
            s.Mcp.Handle = async http =>
            {
                if (HttpMethods.IsPost(http.Request.Method)) await Task.Delay(TimeSpan.FromSeconds(30), http.RequestAborted);
                await s.HandleMcp(http);
            };
            await s.Rejected(BadGateway, EgressReasons.ResponseTimeout);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 元数据的无效字符串按固定原因缓存失败(bool invalidUtf8)
    {
        await using var s = await Scenario.StartAsync();
        var body = invalidUtf8
            ? new byte[] { (byte)'{', (byte)'"', (byte)'x', (byte)'"', (byte)':', (byte)'"', 0xff, (byte)'"', (byte)'}' }
            : """{"x":"\uD800"}"""u8.ToArray();
        s.Auth.Handle = http => http.Response.Body.WriteAsync(body, http.RequestAborted).AsTask();
        await s.Rejected(BadGateway, MetadataReasons.MetadataInvalid);
        var count = s.Fetches;
        await s.Rejected(BadGateway, MetadataReasons.MetadataInvalid);
        Assert.Equal(count, s.Fetches);
    }

    [Fact]
    public async Task 对方出错与不是JSON对象的答复都不通过()
    {
        await using (var s = await Scenario.StartAsync())
        {
            s.Auth.Handle = http =>
            {
                http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return http.Response.WriteAsync(Marker, http.RequestAborted);
            };
            await s.Rejected(BadGateway, MetadataReasons.UpstreamStatus);
        }
        await using (var s = await Scenario.StartAsync())
        {
            s.RawResource = "[\"" + Marker + "\"]";
            await s.Rejected(BadGateway, MetadataReasons.ResourceMetadataUnavailable);
        }
        await using (var s = await Scenario.StartAsync())
        {
            // 同名字段重复：一个解析器取前一个、另一个取后一个的话，核过的和用的就不是同一个值。
            s.RawResource = "{\"resource\":\"" + s.Resource + "\",\"authorization_servers\":[\"" + s.Issuer + "\"],\"resource\":\"https://evil.connector.test/mcp\"}";
            await s.Rejected(BadGateway, MetadataReasons.ResourceMetadataUnavailable);
        }
        await using (var s = await Scenario.StartAsync())
        {
            s.ServerDocument["authorization_response_iss_parameter_supported"] = "yes";
            await s.Rejected(BadGateway, MetadataReasons.MetadataInvalid);
        }
    }

    [Fact]
    public async Task 授权服务器元数据照顺序找_OIDC发现的退路_issuer带路径时的三个地址()
    {
        await using (var s = await Scenario.StartAsync())
        {
            s.ServerPath = "/.well-known/openid-configuration";
            await s.Service.GetAsync(s.Connector, Ct);
            Assert.Equal(["/.well-known/oauth-authorization-server", "/.well-known/openid-configuration"], s.Auth.Requests.Select(request => request.Path));
        }
        await using (var s = await Scenario.StartAsync(issuerPath: "/tenant1"))
        {
            s.ServerPath = "/tenant1/.well-known/openid-configuration";
            var metadata = await s.Service.GetAsync(s.Connector, Ct);
            Assert.Equal(s.Issuer, metadata.Issuer);
            Assert.Equal(["/.well-known/oauth-authorization-server/tenant1", "/.well-known/openid-configuration/tenant1", "/tenant1/.well-known/openid-configuration"],
                s.Auth.Requests.Select(request => request.Path));
        }
    }

    [Fact]
    public async Task 令牌端点的认证方式_登记写的要在对方列的里面_没写时按对方元数据选()
    {
        await using (var s = await Scenario.StartAsync(extra: ("TokenEndpointAuthMethod", "client_secret_post")))
        {
            s.ServerDocument["token_endpoint_auth_methods_supported"] = new JsonArray("client_secret_basic", "private_key_jwt");
            await s.Rejected(BadGateway, MetadataReasons.TokenAuthMethodUnsupported);
        }
        await using (var s = await Scenario.StartAsync())
        {
            s.ServerDocument["token_endpoint_auth_methods_supported"] = new JsonArray("client_secret_post");
            Assert.Equal("client_secret_post", (await s.Service.GetAsync(s.Connector, Ct)).TokenEndpointAuthMethod);
        }
        await using (var s = await Scenario.StartAsync())
        {
            s.ServerDocument.Remove("token_endpoint_auth_methods_supported");
            Assert.Equal("client_secret_basic", (await s.Service.GetAsync(s.Connector, Ct)).TokenEndpointAuthMethod);
        }
        await using (var s = await Scenario.StartAsync(extra: ("ClientSecretRef", null)))
        {
            // 对方明确列了认证方式且不含 none 时，公开客户端不通过（不论是否显式写 TokenEndpointAuthMethod=none）。
            await s.Rejected(BadGateway, MetadataReasons.TokenAuthMethodUnsupported);
        }
        await using (var s = await Scenario.StartAsync(extra: ("ClientSecretRef", null)))
        {
            s.ServerDocument["token_endpoint_auth_methods_supported"] = new JsonArray("none", "client_secret_basic");
            Assert.Equal("none", (await s.Service.GetAsync(s.Connector, Ct)).TokenEndpointAuthMethod);
        }
        await using (var s = await Scenario.StartAsync(extra: ("ClientSecretRef", null)))
        {
            s.ServerDocument.Remove("token_endpoint_auth_methods_supported");
            Assert.Equal("none", (await s.Service.GetAsync(s.Connector, Ct)).TokenEndpointAuthMethod);
        }
        await using (var s = await Scenario.StartAsync(extra: [("ClientSecretRef", null), ("TokenEndpointAuthMethod", "none")]))
        {
            await s.Rejected(BadGateway, MetadataReasons.TokenAuthMethodUnsupported);
        }
        // 超长主机名或空用户信息端点被拒并进入负缓存，不抛 500；Dispose 可幂等调用。
        await using (var s = await Scenario.StartAsync())
        {
            s.ServerDocument["authorization_endpoint"] = "https://" + new string('a', 260) + "/authorize";
            await s.Rejected(BadGateway, MetadataReasons.EndpointInvalid);
            Assert.Equal(ConnectorAvailability.Unavailable, s.Service.Availability(s.Connector.Id));
            s.Service.Dispose();
            s.Service.Dispose();
        }
        await using (var s = await Scenario.StartAsync())
        {
            s.ServerDocument["authorization_endpoint"] = "https://@auth.example.test/authorize";
            await s.Rejected(BadGateway, MetadataReasons.EndpointInvalid);
        }
    }

    [Fact]
    public async Task 没通过的结果缓存30秒_期间不去对方取_过了再核()
    {
        await using var s = await Scenario.StartAsync();
        s.ResourceDocument["resource"] = s.Resource + "/";
        await s.Rejected(BadGateway, MetadataReasons.ResourceMismatch);
        var fetches = s.Fetches;
        s.Clock.Advance(TimeSpan.FromSeconds(29));
        var cached = await Assert.ThrowsAsync<Kun.Errors.ErrorException>(() => s.Service.GetAsync(s.Connector, Ct));
        Assert.Equal(BadGateway, cached.Error.Code.Code);
        Assert.Equal(fetches, s.Fetches);

        s.ResourceDocument["resource"] = s.Resource;
        s.Clock.Advance(TimeSpan.FromSeconds(2));
        await s.Service.GetAsync(s.Connector, Ct);
        Assert.True(s.Fetches > fetches);
        Assert.Equal(ConnectorAvailability.Available, s.Service.Availability(s.Connector.Id));
    }

    [Fact]
    public async Task 同一个连接器同一时间只核一次_别的调用等它的结果()
    {
        await using var s = await Scenario.StartAsync();
        s.Mcp.Handle = async http =>
        {
            if (http.Request.Path == "/.well-known/oauth-protected-resource/mcp") await Task.Delay(TimeSpan.FromMilliseconds(300), http.RequestAborted);
            await s.HandleMcp(http);
        };
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => s.Service.GetAsync(s.Connector, Ct)));
        Assert.All(results, result => Assert.Same(results[0], result));
        Assert.Equal(1, s.Mcp.Count("/.well-known/oauth-protected-resource/mcp"));
        Assert.Equal(1, s.Auth.Count("/.well-known/oauth-authorization-server"));
    }

    [Fact]
    public async Task 调用方不等了核对照样做完并缓存()
    {
        await using var s = await Scenario.StartAsync();
        var release = new TaskCompletionSource();
        s.Mcp.Handle = async http =>
        {
            if (http.Request.Path == "/.well-known/oauth-protected-resource/mcp") await release.Task.WaitAsync(http.RequestAborted);
            await s.HandleMcp(http);
        };
        using var impatient = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.Service.GetAsync(s.Connector, impatient.Token));
        release.SetResult();
        var metadata = await s.Service.GetAsync(s.Connector, Ct);
        Assert.Equal(s.Issuer, metadata.Issuer);
        Assert.Equal(1, s.Mcp.Count("/.well-known/oauth-protected-resource/mcp"));
    }
}
