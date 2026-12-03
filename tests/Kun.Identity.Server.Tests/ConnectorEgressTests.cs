using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using static Kun.Identity.Server.Tests.ConnectionSupport;

namespace Kun.Identity.Server.Tests;

// 连接器的出网组件（ADR-025 D25.13，契约草案第 7.7 节）：真实的 SocketsHttpHandler 连进程内的假服务（回环、端口 0）。
// 解析器是替身：系统解析不了的名字由它说了算，并记下解析了几次；建连可以换成「记下要连的地址、实际连本机假服务」，用来证明连的就是核过的那个地址。
// 回环地址上的 HTTP 只在开发开关打开时收，所以要走主机名的用例都用 localhost 这个名字（它的解析同样交给替身，不走系统）。
public sealed class ConnectorEgressTests
{
    private const string NotAllowed = "CONNECTION_ADDRESS_NOT_ALLOWED";
    private const string BadGateway = "BAD_GATEWAY";
    private const string Resource = "https://mcp.example.test/mcp";
    private const string Issuer = "https://auth.example.test";

    private static HttpRequestMessage Get(string url) => new(HttpMethod.Get, url);

    private static Dictionary<string, string?> Open(int index, string id, params string[] allowed) =>
        Entry(index, id, Resource, Issuer, [.. allowed.Select((address, i) => ("AllowedInternalAddresses:" + i, (string?)address))]);

    private static async Task<string> Text(Task<HttpResponseMessage> send)
    {
        using var response = await send;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    private static void NoAddressIn(AccountsHost.CapturedLogs logs, Exception error, params string[] addresses)
    {
        foreach (var address in addresses)
        {
            Assert.DoesNotContain(address, error.ToString(), StringComparison.Ordinal);
            Assert.All(logs.Entries, entry => Assert.DoesNotContain(address, entry.Message, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task 回环假服务要明写放行才连得上_开发开关只放宽scheme不放宽地址()
    {
        using var trap = new TcpTrap();
        await using var upstream = await FakeUpstream.StartAsync();
        upstream.Handle = http => http.Response.WriteAsync("ok");
        var logs = new AccountsHost.CapturedLogs();
        var registry = Registry(true, Open(0, "closed"), Open(1, "open", "127.0.0.1"));
        using var egress = Egress(registry, logs);

        var (code, reason, error) = await Failure(() => egress.SendAsync(registry.Find("closed")!, Get($"http://127.0.0.1:{trap.Port}/"), Ct));
        Assert.Equal(NotAllowed, code); Assert.Equal(EgressReasons.InternalAddress, reason);
        Assert.Equal(0, trap.Accepted);
        var refusal = Assert.Single(logs.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Equal(ConnectorEgress.LogCategory, refusal.Category);
        Assert.Contains("closed", refusal.Message, StringComparison.Ordinal); Assert.Contains(EgressReasons.InternalAddress, refusal.Message, StringComparison.Ordinal);
        NoAddressIn(logs, error, "127.0.0.1", trap.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));

        // localhost 经系统解析（不出网）也是回环：同样不连。
        (code, _, _) = await Failure(() => egress.SendAsync(registry.Find("closed")!, Get($"http://localhost:{trap.Port}/"), Ct));
        Assert.Equal(NotAllowed, code); Assert.Equal(0, trap.Accepted);

        // 明写了 127.0.0.1 的连接器连得上。
        Assert.Equal("ok", await Text(egress.SendAsync(registry.Find("open")!, Get(upstream.Origin + "/ping"), Ct)));
    }

    [Fact]
    public async Task 生产配置下没明写的回环一律拒绝_明写了照D25_13放行但只走HTTPS()
    {
        using var trap = new TcpTrap();
        var logs = new AccountsHost.CapturedLogs();
        var registry = Registry(false, Open(0, "prod"), Open(1, "sidecar", "127.0.0.1"));
        using var egress = Egress(registry, logs);
        var prod = registry.Find("prod")!;

        // 地址在建连以前就核：不放行时 TLS 握手都没有开始，陷阱收不到连接。
        foreach (var url in new[] { $"https://127.0.0.1:{trap.Port}/", $"https://localhost:{trap.Port}/", $"https://[::1]:{trap.Port}/", $"https://[::ffff:127.0.0.1]:{trap.Port}/" })
        {
            var (code, reason, _) = await Failure(() => egress.SendAsync(prod, Get(url), Ct));
            Assert.Equal(NotAllowed, code); Assert.Equal(EgressReasons.InternalAddress, reason);
        }
        // 回环地址上的 HTTP 在生产配置下连 scheme 这一关都过不去。
        var (plain, plainReason, _) = await Failure(() => egress.SendAsync(prod, Get($"http://127.0.0.1:{trap.Port}/"), Ct));
        Assert.Equal(BadGateway, plain); Assert.Equal(EgressReasons.EndpointNotAllowed, plainReason);
        Assert.Equal(0, trap.Accepted);

        // 明写地址通过地址核对，生产未指定出口时仍不建连。
        var (sidecar, sidecarReason, _) = await Failure(() => egress.SendAsync(registry.Find("sidecar")!, Get($"https://127.0.0.1:{trap.Port}/"), Ct));
        Assert.Equal(BadGateway, sidecar); Assert.Equal(EgressReasons.ProxyRequired, sidecarReason);
        Assert.Equal(0, trap.Accepted);
    }

    [Fact]
    public async Task 独立出口不可用时不回退到直连()
    {
        using var destination = new TcpTrap();
        using var unavailable = new TcpTrap();
        var entries = Open(0, "prod", "127.0.0.1");
        entries[ConnectorProxy.Section] = $"http://127.0.0.1:{unavailable.Port}";
        var registry = Registry(false, entries);
        using var egress = Egress(registry, new AccountsHost.CapturedLogs());
        using var request = Get($"https://127.0.0.1:{destination.Port}/");
        Assert.Equal(BadGateway, (await Failure(() => egress.SendAsync(registry.All[0], request, Ct))).Code);
        Assert.True(unavailable.Accepted > 0);
        Assert.Equal(0, destination.Accepted);
    }

    [Fact]
    public async Task 出口拒绝后不再请求其他已核过的目标()
    {
        using var destination = new TcpTrap();
        await using var proxy = new TestConnectorProxy(new IPEndPoint(IPAddress.Loopback, destination.Port)) { Deny = true };
        var resolver = new FakeResolver();
        resolver.Map("mcp.example.test", "127.0.0.1", "127.0.0.2");
        var entry = Open(0, "prod", "127.0.0.1", "127.0.0.2");
        entry[ConnectorProxy.Section] = proxy.Address.ToString();
        var registry = Registry(false, entry);
        using var egress = Egress(registry, new AccountsHost.CapturedLogs(), resolver);
        using var request = Get($"https://mcp.example.test:{destination.Port}/");
        Assert.Equal(BadGateway, (await Failure(() => egress.SendAsync(registry.All[0], request, Ct))).Code);
        Assert.Single(proxy.Attempts);
        Assert.Empty(proxy.Targets);
        Assert.Equal(0, destination.Accepted);
    }

    [Fact]
    public async Task 开发HTTP的所有实际目标都必须是登记的回环地址()
    {
        var resolver = new FakeResolver();
        resolver.Map("localhost", "127.0.0.1", "192.0.2.10");
        var registry = Registry(true, Open(0, "local", "127.0.0.1"));
        var seen = new ConcurrentQueue<IPEndPoint>();
        using var egress = Egress(registry, new AccountsHost.CapturedLogs(), resolver, RedirectTo(1, seen));
        var uri = new Uri("http://localhost/mcp");
        Assert.Equal(NotAllowed, (await Failure(() => egress.CheckHostAsync(registry.All[0], uri, Ct))).Code);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        Assert.Equal(NotAllowed, (await Failure(() => egress.SendAsync(registry.All[0], request, Ct))).Code);
        Assert.Empty(seen);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task 本机TLS使用系统解析和真实套接字_校验证书链与主机名(bool ipv6, bool tlsProxy)
    {
        if (ipv6) Assert.SkipUnless(System.Net.Sockets.Socket.OSSupportsIPv6, "本机未启用 IPv6");
        var loopback = ipv6 ? IPAddress.IPv6Loopback : tlsProxy ? IPAddress.Loopback
            : (await Dns.GetHostAddressesAsync("localhost", Ct)).First(IPAddress.IsLoopback);
        using var caKey = RSA.Create(2048);
        var ca = new CertificateRequest("CN=Kun connector test CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        ca.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        ca.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var now = DateTimeOffset.UtcNow;
        using var root = ca.CreateSelfSigned(now.AddHours(-1), now.AddDays(2));
        var host = tlsProxy || ipv6 ? "resource.example.test" : "localhost";
        X509Certificate2 Issue(string dnsName)
        {
            using var key = RSA.Create(2048);
            var leaf = new CertificateRequest("CN=" + dnsName, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName(dnsName);
            leaf.CertificateExtensions.Add(names.Build());
            leaf.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            leaf.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
            using var issued = leaf.Create(root, now.AddMinutes(-5), now.AddDays(1), RandomNumberGenerator.GetBytes(16));
            return issued.CopyWithPrivateKey(key);
        }
        using var certificate = Issue(host);
        using var proxyCertificate = tlsProxy ? Issue("localhost") : null;
        await using var server = await FakeUpstream.StartAsync(certificate, loopback);
        server.Handle = context => context.Response.WriteAsync("ok");
        await using var proxy = new TestConnectorProxy(new IPEndPoint(loopback, server.Port), proxyCertificate);
        var entries = Open(0, "trusted", "127.0.0.1", "::1").Concat(Open(1, "untrusted", "127.0.0.1", "::1"));
        var registry = ConnectorRegistry.Read(Settings(entries.Append(new(ConnectorProxy.Section, proxy.Address.ToString())).Append(new(ConnectorRegistry.LandingPathKey, "/account/connections"))), false);
        var resolver = tlsProxy || ipv6 ? new FakeResolver() : null;
        resolver?.Map("resource.example.test", loopback.ToString());
        using var egress = Egress(registry, new AccountsHost.CapturedLogs(), resolver);
        if (tlsProxy)
        {
            foreach (var entry in registry.All)
            {
                var outer = egress.ProxyOf(entry.Id)!.ProxyTls.CertificateChainPolicy!;
                Assert.True(outer.DisableCertificateDownloads);
                outer.TrustMode = X509ChainTrustMode.CustomRootTrust;
                outer.CustomTrustStore.Add(root);
            }
        }
        // 加信任只作用于测试连接池，保留真实 TLS 握手、主机名校验和生产链策略。
        var policy = egress.HandlerOf("trusted").SslOptions.CertificateChainPolicy!;
        Assert.True(policy.DisableCertificateDownloads);
        policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        policy.CustomTrustStore.Add(root);
        var uri = $"https://{host}:{server.Port}/";
        Assert.Equal("ok", await Text(egress.SendAsync(registry.All[0], Get(uri), Ct)));
        Assert.Equal(host, Assert.Single(server.ServerNames));
        Assert.Equal(BadGateway, (await Failure(() => egress.SendAsync(registry.All[0], Get(server.Origin), Ct))).Code);
        Assert.Equal(BadGateway, (await Failure(() => egress.SendAsync(registry.All[1], Get(uri), Ct))).Code);
        Assert.Single(server.Requests);
        Assert.Equal(3, proxy.Targets.Count);
        Assert.All(proxy.Targets, target => Assert.Equal(new IPEndPoint(loopback, server.Port), target));
        if (tlsProxy)
        {
            Assert.Contains("localhost", proxy.ServerNames);
            Assert.All(proxy.ServerNames, name => Assert.Equal("localhost", name));
            var wrongName = new UriBuilder(proxy.Address) { Host = "127.0.0.1" }.Uri;
            using var wrong = new ConnectorProxy(wrongName);
            wrong.ProxyTls.CertificateChainPolicy!.TrustMode = X509ChainTrustMode.CustomRootTrust;
            wrong.ProxyTls.CertificateChainPolicy.CustomTrustStore.Add(root);
            await Assert.ThrowsAsync<HttpRequestException>(async () => await wrong.OpenTunnelAsync(new IPEndPoint(loopback, server.Port), Ct));
            Assert.Equal(3, proxy.Targets.Count);
        }
    }

    [Fact]
    public async Task 每次新建连接按这一次解析出的地址核_只连核过的那一个地址()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        // 每个响应都要求断开：每个请求都得新建连接。
        upstream.Handle = http =>
        {
            http.Response.Headers.Connection = "close";
            return http.Response.WriteAsync("ok");
        };
        var resolver = new FakeResolver();
        // 前两次解析成分别登记的回环地址，第三次解析到未登记的地址。
        resolver.Map("localhost", call => call switch { 1 => ["127.0.0.1"], 2 => ["127.0.0.2"], _ => ["10.0.0.9"] });
        var seen = new ConcurrentQueue<IPEndPoint>();
        var logs = new AccountsHost.CapturedLogs();
        var registry = Registry(true, Open(0, "a", "127.0.0.1", "127.0.0.2"));
        using var egress = Egress(registry, logs, resolver, RedirectTo(upstream.Port, seen));
        var url = $"http://localhost:{upstream.Port}/mcp";

        Assert.Equal("ok", await Text(egress.SendAsync(registry.All[0], Get(url), Ct)));
        Assert.Equal(1, resolver.Calls("localhost"));
        Assert.Equal([new IPEndPoint(IPAddress.Parse("127.0.0.1"), upstream.Port)], seen);

        Assert.Equal("ok", await Text(egress.SendAsync(registry.All[0], Get(url), Ct)));
        Assert.Equal(2, resolver.Calls("localhost"));
        Assert.Equal(new IPEndPoint(IPAddress.Parse("127.0.0.2"), upstream.Port), seen.Last());

        var (code, reason, error) = await Failure(() => egress.SendAsync(registry.All[0], Get(url), Ct));
        Assert.Equal(NotAllowed, code); Assert.Equal(EgressReasons.InternalAddress, reason);
        Assert.Equal(3, resolver.Calls("localhost"));
        Assert.Equal(2, seen.Count);
        Assert.Equal(2, upstream.Requests.Count);
        // 主机名照原样带给对方（TLS 时也按它做 SNI 与证书校验），连的却是核过的地址。
        Assert.All(upstream.Requests, request => Assert.Equal($"localhost:{upstream.Port}", request.Host));
        NoAddressIn(logs, error, "10.0.0.9");
    }

    [Fact]
    public async Task 解析结果后来变成内网_新建的连接被拒_用真实的套接字()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        upstream.Handle = http =>
        {
            http.Response.Headers.Connection = "close";
            return http.Response.WriteAsync("ok");
        };
        var resolver = new FakeResolver();
        resolver.Map("localhost", call => call == 1 ? ["127.0.0.1"] : ["10.0.0.9"]);
        var registry = Registry(true, Open(0, "a", "127.0.0.1"));
        using var egress = Egress(registry, new AccountsHost.CapturedLogs(), resolver);
        var url = $"http://localhost:{upstream.Port}/mcp";
        Assert.Equal("ok", await Text(egress.SendAsync(registry.All[0], Get(url), Ct)));
        var (code, _, _) = await Failure(() => egress.SendAsync(registry.All[0], Get(url), Ct));
        Assert.Equal(NotAllowed, code);
        Assert.Equal(2, resolver.Calls("localhost"));
        Assert.Single(upstream.Requests);
    }

    [Fact]
    public async Task 一个名字解析出多个地址_有一个不放行就整体拒绝_都放行时按顺序连()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        upstream.Handle = http => http.Response.WriteAsync("ok");
        var resolver = new FakeResolver();
        var registry = Registry(true, Open(0, "a", "127.0.0.1", "::1"));
        using var egress = Egress(registry, new AccountsHost.CapturedLogs(), resolver);
        var url = $"http://localhost:{upstream.Port}/mcp";

        foreach (var (answer, expected) in new[]
        {
            (new[] { "127.0.0.1", "10.20.30.40" }, EgressReasons.InternalAddress),
            (new[] { "10.20.30.40", "127.0.0.1" }, EgressReasons.InternalAddress),
            (new[] { "127.0.0.1", "192.168.0.10", "192.0.2.10" }, EgressReasons.InternalAddress),
            (new[] { "127.0.0.1", "169.254.169.254" }, EgressReasons.CloudMetadata),
            (new[] { "127.0.0.1", "::ffff:100.100.100.200" }, EgressReasons.CloudMetadata)
        })
        {
            resolver.Map("localhost", answer);
            var (code, reason, _) = await Failure(() => egress.SendAsync(registry.All[0], Get(url), Ct));
            Assert.Equal(NotAllowed, code); Assert.Equal(expected, reason);
        }
        Assert.Empty(upstream.Requests);

        // 都是明写放行的：按解析的顺序连。
        resolver.Map("localhost", "127.0.0.1", "::1");
        Assert.Equal("ok", await Text(egress.SendAsync(registry.All[0], Get(url), Ct)));
    }

    [Fact]
    public async Task 连不上时只换下一个核过的地址_不再解析()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        upstream.Handle = http => http.Response.WriteAsync("ok");
        var resolver = new FakeResolver();
        resolver.Map("localhost", "127.0.0.1", "127.0.0.2");
        var seen = new ConcurrentQueue<IPEndPoint>();
        var registry = Registry(true, Open(0, "a", "127.0.0.1", "127.0.0.2"));
        using var egress = Egress(registry, new AccountsHost.CapturedLogs(), resolver,
            RedirectTo(upstream.Port, seen, fail: endpoint => endpoint.Address.Equals(IPAddress.Parse("127.0.0.1"))));
        Assert.Equal("ok", await Text(egress.SendAsync(registry.All[0], Get($"http://localhost:{upstream.Port}/"), Ct)));
        Assert.Equal([new IPEndPoint(IPAddress.Parse("127.0.0.1"), upstream.Port), new IPEndPoint(IPAddress.Parse("127.0.0.2"), upstream.Port)], seen);
        Assert.Equal(1, resolver.Calls("localhost"));
    }

    [Theory]
    // 十进制、八进制、十六进制与缩写的 IPv4 写法：Uri 规范成 127.0.0.1，照样拒绝，也不去解析
    [InlineData("http://2130706433:{0}/", EgressReasons.InternalAddress)]
    [InlineData("http://0x7f.1:{0}/", EgressReasons.InternalAddress)]
    [InlineData("http://0x7f000001:{0}/", EgressReasons.InternalAddress)]
    [InlineData("http://017700000001:{0}/", EgressReasons.InternalAddress)]
    [InlineData("http://0177.0.0.1:{0}/", EgressReasons.InternalAddress)]
    [InlineData("http://127.1:{0}/", EgressReasons.InternalAddress)]
    // IPv6 的各种写法
    [InlineData("http://[::ffff:127.0.0.1]:{0}/", EgressReasons.InternalAddress)]
    [InlineData("http://[::ffff:7f00:1]:{0}/", EgressReasons.InternalAddress)]
    [InlineData("http://[0:0:0:0:0:ffff:7f00:1]:{0}/", EgressReasons.InternalAddress)]
    [InlineData("https://[64:ff9b::7f00:1]:{0}/", EgressReasons.InternalAddress)]
    [InlineData("https://[::7f00:1]:{0}/", EgressReasons.InternalAddress)]
    [InlineData("https://[2002:7f00:1::1]:{0}/", EgressReasons.InternalAddress)]
    [InlineData("https://[fe80::1%25lo0]:{0}/", EgressReasons.InternalAddress)]
    [InlineData("https://[fd12::5]:{0}/", EgressReasons.InternalAddress)]
    [InlineData("https://10.0.0.1:{0}/", EgressReasons.InternalAddress)]
    [InlineData("https://100.64.0.1:{0}/", EgressReasons.InternalAddress)]
    [InlineData("https://0.0.0.0:{0}/", EgressReasons.InternalAddress)]
    // 云元数据地址
    [InlineData("https://169.254.169.254:{0}/latest/meta-data/", EgressReasons.CloudMetadata)]
    [InlineData("https://[fd00:ec2::254]:{0}/", EgressReasons.CloudMetadata)]
    [InlineData("https://100.100.100.200:{0}/", EgressReasons.CloudMetadata)]
    [InlineData("https://[::ffff:a9fe:a9fe]:{0}/", EgressReasons.CloudMetadata)]
    [InlineData("https://[64:ff9b::a9fe:a9fe]:{0}/", EgressReasons.CloudMetadata)]
    [InlineData("https://2852039166:{0}/", EgressReasons.CloudMetadata)]
    public async Task IP字面量的各种写法都绕不过(string template, string expected)
    {
        using var trap = new TcpTrap();
        var resolver = new FakeResolver();
        var logs = new AccountsHost.CapturedLogs();
        var registry = Registry(true, Open(0, "a"));
        using var egress = Egress(registry, logs, resolver);
        var url = string.Format(System.Globalization.CultureInfo.InvariantCulture, template, trap.Port);
        var (code, reason, error) = await Failure(() => egress.SendAsync(registry.All[0], Get(url), Ct));
        Assert.Equal(NotAllowed, code); Assert.Equal(expected, reason);
        Assert.Equal(0, resolver.Total);
        Assert.Equal(0, trap.Accepted);
        NoAddressIn(logs, error, new Uri(url).IdnHost);
    }

    [Fact]
    public async Task 放行名单只对登记它的连接器有效_连接池不跨连接器()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        upstream.Handle = http => http.Response.WriteAsync("ok");
        var registry = Registry(true, Open(0, "a", "127.0.0.1"), Open(1, "b"));
        using var egress = Egress(registry, new AccountsHost.CapturedLogs());
        var url = upstream.Origin + "/mcp";
        // A 先连上，池里留着一条到同一主机、同一端口的活连接；B 发往同一个地址照样被拒，用不上 A 的连接。
        Assert.Equal("ok", await Text(egress.SendAsync(registry.Find("a")!, Get(url), Ct)));
        var (code, _, _) = await Failure(() => egress.SendAsync(registry.Find("b")!, Get(url), Ct));
        Assert.Equal(NotAllowed, code);
        Assert.Equal("ok", await Text(egress.SendAsync(registry.Find("a")!, Get(url), Ct)));
        Assert.Equal(2, upstream.Requests.Count);
        Assert.NotSame(egress.HandlerOf("a"), egress.HandlerOf("b"));
    }

    [Theory]
    [InlineData(StatusCodes.Status301MovedPermanently)]
    [InlineData(StatusCodes.Status302Found)]
    [InlineData(StatusCodes.Status307TemporaryRedirect)]
    [InlineData(StatusCodes.Status308PermanentRedirect)]
    public async Task 不跟随重定向(int status)
    {
        using var trap = new TcpTrap();
        await using var upstream = await FakeUpstream.StartAsync();
        upstream.Handle = http =>
        {
            http.Response.StatusCode = status;
            http.Response.Headers.Location = $"http://127.0.0.1:{trap.Port}/steal";
            return Task.CompletedTask;
        };
        var registry = Registry(true, Open(0, "a", "127.0.0.1"));
        using var egress = Egress(registry, new AccountsHost.CapturedLogs());
        using var response = await egress.SendAsync(registry.All[0], Get(upstream.Origin + "/"), Ct);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal(0, trap.Accepted);
        Assert.Single(upstream.Requests);
    }

    [Fact]
    public async Task 不经代理_不带Cookie_不解压_不往外带追踪头_UserAgent固定()
    {
        var registry = Registry(true, Open(0, "a", "127.0.0.1"));
        using var egress = Egress(registry, new AccountsHost.CapturedLogs());
        var handler = egress.HandlerOf("a");
        // 关掉代理以后，进程的 HTTP_PROXY / HTTPS_PROXY / ALL_PROXY 与系统代理都不起作用，ConnectCallback 拿到的就是要连的主机本身。
        Assert.False(handler.UseProxy); Assert.Null(handler.Proxy);
        Assert.False(handler.AllowAutoRedirect); Assert.False(handler.UseCookies);
        Assert.Equal(DecompressionMethods.None, handler.AutomaticDecompression);
        Assert.Null(handler.ActivityHeadersPropagator);
        Assert.NotNull(handler.ConnectCallback);
        Assert.Equal(ConnectorEgress.ConnectTimeout, handler.ConnectTimeout);
        Assert.Equal(TimeSpan.FromMinutes(5), handler.PooledConnectionLifetime);

        await using var upstream = await FakeUpstream.StartAsync();
        upstream.Handle = http => http.Response.WriteAsync("ok");
        using (new Activity("connector-egress-test").SetIdFormat(ActivityIdFormat.W3C).Start())
        {
            using var request = Get(upstream.Origin + "/");
            request.Headers.UserAgent.ParseAdd("caller/1.0");
            Assert.Equal("ok", await Text(egress.SendAsync(registry.All[0], request, Ct)));
        }
        var seen = Assert.Single(upstream.Requests);
        Assert.Equal(ConnectorEgress.UserAgent, seen.Headers["User-Agent"]);
        foreach (var header in new[] { "traceparent", "tracestate", "Request-Id", "Accept-Encoding", "Cookie", "Proxy-Authorization" })
            Assert.False(seen.Headers.ContainsKey(header), header);
    }

    [Fact]
    public async Task 读小响应_大小有上限_带编码的不认_慢的超时()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        upstream.Handle = async http =>
        {
            switch (http.Request.Path.Value)
            {
                case "/declared":
                    http.Response.ContentLength = 2048;
                    await http.Response.Body.WriteAsync(new byte[2048], http.RequestAborted);
                    break;
                case "/chunked":
                    for (var i = 0; i < 3; i++)
                    {
                        await http.Response.Body.WriteAsync(new byte[1024], http.RequestAborted);
                        await http.Response.Body.FlushAsync(http.RequestAborted);
                    }
                    break;
                case "/gzip":
                    http.Response.Headers.ContentEncoding = "gzip";
                    await http.Response.Body.WriteAsync(new byte[] { 0x1f, 0x8b, 0x08, 0x00 }, http.RequestAborted);
                    break;
                case "/slow-headers":
                    await Task.Delay(TimeSpan.FromSeconds(30), http.RequestAborted);
                    break;
                case "/slow-body":
                    await http.Response.WriteAsync("{", http.RequestAborted);
                    await http.Response.Body.FlushAsync(http.RequestAborted);
                    await Task.Delay(TimeSpan.FromSeconds(30), http.RequestAborted);
                    break;
                case "/missing":
                    http.Response.StatusCode = StatusCodes.Status404NotFound;
                    await http.Response.WriteAsync("nope", http.RequestAborted);
                    break;
                default:
                    http.Response.ContentType = "application/json";
                    await http.Response.WriteAsync("{\"ok\":true}", http.RequestAborted);
                    break;
            }
        };
        var registry = Registry(true, Open(0, "a", "127.0.0.1"));
        using var egress = Egress(registry, new AccountsHost.CapturedLogs());
        var connector = registry.All[0];
        Task<EgressReply> Fetch(string path, TimeSpan? timeout = null) =>
            egress.FetchAsync(connector, Get(upstream.Origin + path), 1024, timeout ?? TimeSpan.FromSeconds(5), Ct);

        var reply = await Fetch("/fine");
        Assert.Equal(HttpStatusCode.OK, reply.Status); Assert.Equal("application/json", reply.MediaType); Assert.Equal("{\"ok\":true}"u8.ToArray(), reply.Body);
        Assert.Equal(HttpStatusCode.NotFound, (await Fetch("/missing")).Status);

        foreach (var (path, expected) in new[] { ("/declared", EgressReasons.ResponseTooLarge), ("/chunked", EgressReasons.ResponseTooLarge), ("/gzip", EgressReasons.ResponseEncoded) })
        {
            var (code, reason, _) = await Failure(() => Fetch(path));
            Assert.Equal(BadGateway, code); Assert.Equal(expected, reason);
        }
        Assert.All(upstream.Requests, request => Assert.False(request.Headers.ContainsKey("Accept-Encoding")));
        Assert.Equal(upstream.Requests.Count, upstream.Requests.Select(request => request.ConnectionId).Distinct().Count());

        foreach (var path in new[] { "/slow-headers", "/slow-body" })
        {
            var watch = Stopwatch.StartNew();
            var (code, reason, _) = await Failure(() => Fetch(path, TimeSpan.FromMilliseconds(300)));
            Assert.Equal("GATEWAY_TIMEOUT", code); Assert.Equal(EgressReasons.ResponseTimeout, reason);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), path + " 用了 " + watch.Elapsed);
        }
    }

    [Fact]
    public async Task 只核不连_授权端点的主机照样按地址规则核()
    {
        var resolver = new FakeResolver();
        resolver.Map("login.connector.test", "10.0.0.7");
        resolver.Map("public.connector.test", "192.0.2.10", "2001:db8::10");
        resolver.Map("metadata.connector.test", "192.0.2.10", "169.254.169.254");
        var logs = new AccountsHost.CapturedLogs();
        var registry = Registry(false, Open(0, "a"), Open(1, "b", "10.0.0.7"));
        using var egress = Egress(registry, logs, resolver);
        var a = registry.Find("a")!;

        var (code, reason, error) = await Failure(() => egress.CheckHostAsync(a, new Uri("https://login.connector.test/authorize"), Ct));
        Assert.Equal(NotAllowed, code); Assert.Equal(EgressReasons.InternalAddress, reason);
        await egress.CheckHostAsync(registry.Find("b")!, new Uri("https://login.connector.test/authorize"), Ct);
        await egress.CheckHostAsync(a, new Uri("https://public.connector.test/token"), Ct);
        (code, reason, _) = await Failure(() => egress.CheckHostAsync(registry.Find("b")!, new Uri("https://metadata.connector.test/revoke"), Ct));
        Assert.Equal(NotAllowed, code); Assert.Equal(EgressReasons.CloudMetadata, reason);
        (code, reason, _) = await Failure(() => egress.CheckHostAsync(a, new Uri("https://unknown.connector.test/"), Ct));
        Assert.Equal(BadGateway, code); Assert.Equal(EgressReasons.UpstreamFailed, reason);
        (code, reason, _) = await Failure(() => egress.CheckHostAsync(a, new Uri("https://[fd00:ec2::254]/"), Ct));
        Assert.Equal(NotAllowed, code); Assert.Equal(EgressReasons.CloudMetadata, reason);
        NoAddressIn(logs, error, "10.0.0.7", "login.connector.test");
    }

    [Fact]
    public async Task 地址的scheme与形状先核_不合规的不解析不连()
    {
        var resolver = new FakeResolver();
        var registry = Registry(true, Open(0, "a", "127.0.0.1"));
        using var egress = Egress(registry, new AccountsHost.CapturedLogs(), resolver);
        var tooLongHost = string.Join('.', Enumerable.Repeat(new string('a', 50), 6));
        foreach (var url in new[] { "http://192.0.2.10/", "http://public.connector.test/", "https://user:secret@public.connector.test/", "https://@public.connector.test/", "http://localhost.:8080/", "http://loopback:8080/", "https://" + tooLongHost + "/" })
        {
            var (code, reason, _) = await Failure(() => egress.SendAsync(registry.All[0], Get(url), Ct));
            Assert.Equal(BadGateway, code); Assert.Equal(EgressReasons.EndpointNotAllowed, reason);
        }
        // CheckHostAsync 对超长主机名也返回 502 EndpointNotAllowed，不抛未处理的 ArgumentOutOfRangeException。
        var (longCode, longReason, _) = await Failure(() => egress.CheckHostAsync(registry.All[0], new Uri("https://" + tooLongHost + "/auth"), Ct));
        Assert.Equal(BadGateway, longCode); Assert.Equal(EgressReasons.EndpointNotAllowed, longReason);
        Assert.Equal(0, resolver.Total);
        // 别的登记里的同名连接器不认：放行名单与连接池都绑在这一份登记上。
        var other = Registry(true, Open(0, "a"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => egress.SendAsync(other.All[0], Get("https://public.connector.test/"), Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => egress.CheckHostAsync(other.All[0], new Uri("https://public.connector.test/"), Ct));
    }

    [Fact]
    public async Task 连不上_TLS失败与对方答复不合规时_整条异常链里也没有主机端口与对方原文()
    {
        const string marker = "upstream-said-something-secret";
        // 一个只回不合规响应头的 TCP 服务：HTTP 栈的异常消息会带上这一行。
        var raw = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        raw.Start();
        var rawPort = ((IPEndPoint)raw.LocalEndpoint).Port;
        var serve = Task.Run(async () =>
        {
            using var client = await raw.AcceptTcpClientAsync(Ct);
            var stream = client.GetStream();
            var request = new byte[4096];
            Assert.True(await stream.ReadAsync(request, Ct) > 0);
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n" + marker + "\r\nContent-Length: 0\r\n\r\n"), Ct);
        }, Ct);
        // 一个没人听的端口：建连被拒。
        var closed = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var closedPort = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        // 收了连接就关掉：TLS 握手失败。
        using var trap = new TcpTrap();

        var resolver = new FakeResolver();
        resolver.Map("localhost", "127.0.0.1");
        var logs = new AccountsHost.CapturedLogs();
        var registry = Registry(true, Open(0, "a", "127.0.0.1"));
        using var egress = Egress(registry, logs, resolver);
        foreach (var (url, port) in new[] { ($"http://localhost:{rawPort}/", rawPort), ($"http://localhost:{closedPort}/", closedPort), ($"https://localhost:{trap.Port}/", trap.Port) })
        {
            var (code, reason, error) = await Failure(() => egress.SendAsync(registry.All[0], Get(url), Ct));
            Assert.Equal(BadGateway, code); Assert.Equal(EgressReasons.UpstreamFailed, reason);
            var chain = error.ToString();
            foreach (var text in new[] { "localhost", "127.0.0.1", ":" + port.ToString(System.Globalization.CultureInfo.InvariantCulture), marker })
                Assert.DoesNotContain(text, chain, StringComparison.Ordinal);
            // 只留 HTTP 栈的错误类别名，够分清是连接、TLS 还是协议出的错。
            var failure = Assert.IsType<ConnectorEgressFailure>(error.InnerException);
            Assert.Null(failure.InnerException);
            Assert.Contains(Enum.GetNames<HttpRequestError>(), name => failure.Message.EndsWith("（" + name + "）", StringComparison.Ordinal));
        }
        await serve;
        raw.Stop();
        Assert.All(logs.Entries, entry => Assert.DoesNotContain(marker, entry.Message, StringComparison.Ordinal));
    }

    private static readonly int[] LogEvents = [2401, 2402, 2403];
    private static readonly string[] LogParameters = ["connectorId", "reason"];
    private static readonly string[] LogPlaceholders = ["ConnectorId", "Reason"];

    [Fact]
    public void 连接器的日志点只带编号与原因类别_不带地址密钥与令牌()
    {
        // 登记、地址规则、出网与核对的全部日志点：参数与模板占位符都只有连接器编号和原因类别（原因是固定的几个类别名），
        // 地址、主机、密钥引用、令牌与对方答复的原文都没有路进日志。
        const BindingFlags all = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var points = new[] { typeof(ConnectorEgress), typeof(ConnectorMetadataService), typeof(ConnectorRegistry), typeof(ConnectorAddressPolicy) }
            .SelectMany(type => type.GetMethods(all))
            .Select(method => (Method: method, Attribute: method.GetCustomAttribute<LoggerMessageAttribute>()))
            .Where(point => point.Attribute is not null).ToArray();
        Assert.Equal(LogEvents, points.Select(point => point.Attribute!.EventId).Order());
        foreach (var (method, attribute) in points)
        {
            Assert.All(method.GetParameters().Where(parameter => parameter.ParameterType != typeof(ILogger)),
                parameter => Assert.Contains(parameter.Name, LogParameters));
            Assert.All(attribute!.Message.Split('{').Skip(1).Select(part => part[..part.IndexOf('}', StringComparison.Ordinal)]),
                placeholder => Assert.Contains(placeholder, LogPlaceholders));
        }
    }
}
