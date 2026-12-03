using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenIddict.Abstractions;
using static Kun.Identity.Server.Tests.ConnectionSupport;

namespace Kun.Identity.Server.Tests;

// 连接器的登记（ADR-025 §4.1、取舍五）：从 Identity:Connections:Connectors 读，宿主启动时只校验字段、不访问对方；
// AllowedInternalAddresses 只收逐个 IP，写了网段、主机名或云元数据地址启动失败（D25.13）。错误消息只写配置路径，不回显值。
public sealed class ConnectorRegistryTests
{
    private const string Resource = "https://mcp.example.test/mcp";
    private const string Issuer = "https://auth.example.test";

    [Fact]
    public void 完整的登记读得出_顺序照配置_引用不进ToString()
    {
        var registry = Registry(false,
            Entry(0, "example-mcp", Resource, Issuer, ("ClientSecretRef", "secretRef://platform/connectors/example-mcp"), ("TokenEndpointAuthMethod", "client_secret_post"),
                ("Scopes:0", "read"), ("Scopes:1", "write"), ("AllowedInternalAddresses:0", "10.0.0.5"), ("AllowedInternalAddresses:1", "fd12::5"), ("AllowedInternalAddresses:2", "10.0.0.5")),
            Entry(1, "second", "https://second.example.test", "https://auth.example.test/tenant1/", ("DisplayName", "第二个")));
        Assert.Equal(["example-mcp", "second"], registry.All.Select(connector => connector.Id));
        var first = registry.Find("example-mcp")!;
        Assert.Equal(Resource, first.Resource); Assert.Equal(Issuer, first.Issuer); Assert.Equal("client-1", first.ClientId);
        Assert.Equal("secretRef://platform/connectors/example-mcp", first.ClientSecretRef); Assert.Equal("client_secret_post", first.TokenEndpointAuthMethod);
        Assert.Equal(["read", "write"], first.Scopes);
        Assert.Equal([IPAddress.Parse("10.0.0.5"), IPAddress.Parse("fd12::5")], first.Addresses.AllowedInternal);
        // 资源地址与 issuer 照原文保存：逐字节比对靠它，不能被 Uri 规范化（补斜杠、改大小写）。
        var second = registry.Find("second")!;
        Assert.Equal("https://second.example.test", second.Resource); Assert.Equal("https://auth.example.test/tenant1/", second.Issuer);
        Assert.Null(second.ClientSecretRef); Assert.Empty(second.Scopes); Assert.Empty(second.Addresses.AllowedInternal);
        Assert.Null(registry.Find("missing")); Assert.Null(registry.Find(null));
        Assert.Equal("ConnectorRegistration(example-mcp)", first.ToString());
        Assert.DoesNotContain("secretRef", first.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void 没有这个配置节就是空表()
    {
        Assert.Empty(ConnectorRegistry.Read(null, false).All);
        Assert.Empty(ConnectorRegistry.Read(Settings([]), false).All);
        Assert.Empty(ConnectorRegistry.Read(Settings([new("Identity:Connections:LandingPath", "/account/connections")]), false).All);
    }

    [Theory]
    [InlineData("https://egress.example.test:8443", true)]
    [InlineData("http://127.0.0.1:3128", true)]
    [InlineData("http://[::1]:3128", true)]
    [InlineData("http://egress.example.test:3128", false)]
    [InlineData("https://egress.example.test:8443/path", false)]
    [InlineData("https://egress.example.test/?q=x", false)]
    [InlineData("https://user@egress.example.test", false)]
    [InlineData("https://169.254.169.254", false)]
    public void 出口由部署配置_只收HTTPS或回环IP的HTTP(string input, bool allowed)
    {
        var config = Settings([new(ConnectorProxy.Section, input)]);
        if (allowed) Assert.Equal(new Uri(input), ConnectorRegistry.Read(config, false).EgressProxy);
        else
        {
            var error = Assert.Throws<InvalidOperationException>(() => ConnectorRegistry.Read(config, false));
            Assert.DoesNotContain(input, error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("10.0.0.0/8")]
    [InlineData("fd00::/8")]
    [InlineData("internal.example.test")]
    [InlineData("localhost")]
    [InlineData("169.254.169.254")]
    [InlineData("fd00:ec2::254")]
    [InlineData("100.100.100.200")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("::ffff:a9fe:a9fe")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("10.1")]
    [InlineData("0x0a.0.0.1")]
    [InlineData("010.0.0.1")]
    [InlineData("10.0.0.5:443")]
    [InlineData("[fd12::5]")]
    [InlineData("fe80::1%eth0")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("::ffff:a00:5")]
    [InlineData("2002:a00:5::1")]
    public void 放行名单写了网段主机名或云元数据地址启动失败_消息只写路径不回显值(string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Registry(false,
            Entry(0, "example-mcp", Resource, Issuer, ("AllowedInternalAddresses:0", "10.0.0.5"), ("AllowedInternalAddresses:1", value))));
        Assert.Contains("Identity:Connections:Connectors:0:AllowedInternalAddresses:1", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(value, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Example")]
    [InlineData("1mcp")]
    [InlineData("-mcp")]
    [InlineData("mcp_one")]
    [InlineData("mcp.one")]
    [InlineData("admin")]
    [InlineData("a1234567890123456789012345678901234567890")]
    public void 编号要合规_admin保留(string id)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Registry(false, Entry(0, id, Resource, Issuer)));
        Assert.Contains("Identity:Connections:Connectors:0:Id", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 编号重复启动失败()
    {
        Assert.NotNull(Registry(false, Entry(0, "a123456789012345678901234567890123456789", Resource, Issuer)).Find("a123456789012345678901234567890123456789"));
        var error = Assert.Throws<InvalidOperationException>(() => Registry(false, Entry(0, "example-mcp", Resource, Issuer), Entry(1, "example-mcp", "https://other.example.test", Issuer)));
        Assert.Contains("Identity:Connections:Connectors:1:Id", error.Message, StringComparison.Ordinal);
        Assert.Contains("Identity:Connections:Connectors:0:Id", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://mcp.example.test/mcp", false)]
    [InlineData("http://mcp.example.test/mcp", true)]
    [InlineData("http://127.0.0.1:8080/mcp", false)]
    [InlineData("http://localhost:8080/mcp", false)]
    [InlineData("https://mcp.example.test/mcp?tenant=1", true)]
    [InlineData("https://mcp.example.test/mcp#top", true)]
    [InlineData("https://user:pass@mcp.example.test/mcp", true)]
    [InlineData("/mcp", true)]
    [InlineData("mcp.example.test/mcp", true)]
    [InlineData("https://mcp.example.test\\mcp", true)]
    [InlineData("https://mcp.example.test/m cp", true)]
    [InlineData("ftp://mcp.example.test/mcp", true)]
    public void 资源地址与issuer要是HTTPS的绝对地址_不带查询串片段与用户信息(string url, bool allowLoopbackHttp)
    {
        var resource = Assert.Throws<InvalidOperationException>(() => Registry(allowLoopbackHttp, Entry(0, "example-mcp", url, Issuer)));
        Assert.Contains("Identity:Connections:Connectors:0:Resource", resource.Message, StringComparison.Ordinal);
        var issuer = Assert.Throws<InvalidOperationException>(() => Registry(allowLoopbackHttp, Entry(0, "example-mcp", Resource, url)));
        Assert.Contains("Identity:Connections:Connectors:0:Issuer", issuer.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 回环地址上的HTTP只在开发开关打开时收_地址照样要明写()
    {
        var registry = Registry(true, Entry(0, "local", "http://127.0.0.1:8080/mcp", "http://localhost:8081", ("AllowedInternalAddresses:0", "127.0.0.1")));
        Assert.True(registry.AllowLoopbackHttp);
        Assert.Equal("http://127.0.0.1:8080/mcp", registry.All[0].Resource);
        // 主机写成回环的 IP 字面量而没有明写放行：开发开关只放宽 scheme，不放宽地址。
        var error = Assert.Throws<InvalidOperationException>(() => Registry(true, Entry(0, "local", "http://127.0.0.1:8080/mcp", Issuer)));
        Assert.Contains("Identity:Connections:Connectors:0:Resource", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("127.0.0.1", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 端点的scheme规则_生产配置下回环地址上的HTTP也不收()
    {
        var production = Registry(false, Entry(0, "example-mcp", Resource, Issuer));
        var development = Registry(true, Entry(0, "example-mcp", Resource, Issuer));
        Assert.True(production.IsAllowedEndpoint(new Uri("https://auth.example.test/token?x=1")));
        Assert.False(production.IsAllowedEndpoint(new Uri("http://127.0.0.1:8080/token")));
        Assert.False(production.IsAllowedEndpoint(new Uri("http://localhost/token")));
        Assert.True(development.IsAllowedEndpoint(new Uri("http://127.0.0.1:8080/token")));
        Assert.False(development.IsAllowedEndpoint(new Uri("http://auth.example.test/token")));
        Assert.False(development.IsAllowedEndpoint(new Uri("https://user@auth.example.test/token")));
        Assert.False(development.IsAllowedEndpoint(new Uri("https://auth.example.test/token#x")));
    }

    [Theory]
    [InlineData("https://169.254.169.254/mcp", null)]
    [InlineData("https://[fd00:ec2::254]/mcp", null)]
    [InlineData("https://100.100.100.200/mcp", null)]
    [InlineData("https://[::ffff:169.254.169.254]/mcp", null)]
    [InlineData("https://10.0.0.5/mcp", null)]
    [InlineData("https://10.0.0.5/mcp", "10.0.0.6")]
    [InlineData("https://2130706433/mcp", null)]
    [InlineData("https://0x7f.1/mcp", null)]
    public void 主机写成IP字面量时启动就按地址规则核(string url, string? allowed)
    {
        var extra = allowed is null ? Array.Empty<(string, string?)>() : [("AllowedInternalAddresses:0", allowed)];
        var error = Assert.Throws<InvalidOperationException>(() => Registry(false, Entry(0, "example-mcp", url, Issuer, extra)));
        Assert.Contains("Identity:Connections:Connectors:0:Resource", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(new Uri(url).Host.Trim('[', ']'), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 主机是明写放行的内网地址或公网地址时照收()
    {
        Assert.Single(Registry(false, Entry(0, "inner", "https://10.0.0.5/mcp", "https://[fd12::5]/", ("AllowedInternalAddresses:0", "10.0.0.5"), ("AllowedInternalAddresses:1", "fd12::5"))).All);
        Assert.Single(Registry(false, Entry(0, "public", "https://192.0.2.10/mcp", "https://[2001:db8::1]")).All);
    }

    [Theory]
    [InlineData("ClientSecretRef", "plain-secret-value")]
    [InlineData("ClientSecretRef", "secretRef://tenant/connectors/example")]
    [InlineData("ClientSecretRef", "secretRef://platform/../escape")]
    [InlineData("ClientSecretRef", "file:///run/secrets/example")]
    public void 密钥引用要是平台的secretRef_消息不回显(string key, string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Registry(false, Entry(0, "example-mcp", Resource, Issuer, (key, value))));
        Assert.Contains("Identity:Connections:Connectors:0:ClientSecretRef", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(value, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("private_key_jwt", "secretRef://platform/connectors/example")]
    [InlineData("CLIENT_SECRET_BASIC", "secretRef://platform/connectors/example")]
    [InlineData("none", "secretRef://platform/connectors/example")]
    [InlineData("client_secret_basic", null)]
    [InlineData("client_secret_post", null)]
    public void 令牌端点的认证方式要与有没有密钥对得上(string method, string? secret)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Registry(false,
            Entry(0, "example-mcp", Resource, Issuer, ("TokenEndpointAuthMethod", method), ("ClientSecretRef", secret))));
        Assert.Contains("Identity:Connections:Connectors:0:TokenEndpointAuthMethod", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 授权范围要是合规的scope_token_不重复()
    {
        foreach (var bad in new[] { "read write", "read\"", "read\\", "读" })
            Assert.Contains("Identity:Connections:Connectors:0:Scopes:0",
                Assert.Throws<InvalidOperationException>(() => Registry(false, Entry(0, "example-mcp", Resource, Issuer, ("Scopes:0", bad)))).Message, StringComparison.Ordinal);
        Assert.Contains("Identity:Connections:Connectors:0:Scopes:1",
            Assert.Throws<InvalidOperationException>(() => Registry(false, Entry(0, "example-mcp", Resource, Issuer, ("Scopes:0", "read"), ("Scopes:1", "read")))).Message, StringComparison.Ordinal);
        var many = Enumerable.Range(0, 33).Select(i => ("Scopes:" + i, (string?)("s" + i))).ToArray();
        Assert.Throws<InvalidOperationException>(() => Registry(false, Entry(0, "example-mcp", Resource, Issuer, many)));
    }

    [Theory]
    [InlineData("Id")]
    [InlineData("DisplayName")]
    [InlineData("Resource")]
    [InlineData("Issuer")]
    [InlineData("ClientId")]
    public void 必填字段缺了启动失败(string field)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Registry(false, Entry(0, "example-mcp", Resource, Issuer, (field, null))));
        Assert.Contains("Identity:Connections:Connectors:0:" + field, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 写错字段名与写错形状都启动失败()
    {
        // 少了一个 es：不认得的字段一律拒绝，免得以为放行了、其实没有。
        Assert.Contains("AllowedInternalAddress", Assert.Throws<InvalidOperationException>(() =>
            Registry(false, Entry(0, "example-mcp", Resource, Issuer, ("AllowedInternalAddress:0", "10.0.0.5")))).Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => Registry(false, Entry(0, "example-mcp", Resource, Issuer, ("Scopes", "read"))));
        Assert.Throws<InvalidOperationException>(() => Registry(false, Entry(0, "example-mcp", Resource, Issuer, ("AllowedInternalAddresses", "10.0.0.5"))));
        Assert.Throws<InvalidOperationException>(() => Registry(false, Entry(0, "example-mcp", Resource, Issuer, ("Id:0", "x"))));
        Assert.Throws<InvalidOperationException>(() => Registry(false, Entry(0, "example-mcp", Resource, Issuer, ("ClientId", " client-1"))));
        Assert.Throws<InvalidOperationException>(() => Registry(false, Entry(0, "example-mcp", Resource, Issuer, ("ClientSecretRef", "secretRef://dev/connectors/example"))));
        Assert.Throws<InvalidOperationException>(() => Registry(false, Entry(0, "example-mcp", "https://@mcp.example.test/mcp", Issuer)));
        Assert.Throws<InvalidOperationException>(() => Registry(true, Entry(0, "example-mcp", "http://loopback/mcp", Issuer)));
        Assert.Throws<InvalidOperationException>(() => Registry(false, Entry(0, "example-mcp", Resource, Issuer, ("DisplayName", "名字\u0007"))));
        Assert.Throws<InvalidOperationException>(() => ConnectorRegistry.Read(Settings([new(ConnectorRegistry.Section, "example-mcp")]), false));
        Assert.Throws<InvalidOperationException>(() => ConnectorRegistry.Read(Settings([new(ConnectorRegistry.Section + ":first:Id", "example-mcp")]), false));
    }

    [Fact]
    public async Task 宿主启动时读登记_不合规起不来_合规的读得出()
    {
        using var rsa = RSA.Create(2048);
        using var cert = new CertificateRequest("CN=connections-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        IdentityServerOptions Options() => new()
        {
            Issuer = new Uri("https://identity.example.test/"),
            SigningCertificates = [cert],
            EncryptionCertificates = [cert],
            Clients = [new() { Application = new OpenIddictApplicationDescriptor
            { ClientId = "test", ClientType = OpenIddictConstants.ClientTypes.Confidential, ClientSecret = "secret", ConsentType = OpenIddictConstants.ConsentTypes.Implicit }, Resources = ["https://api.example.test"] }]
        };
        IHost Build(Dictionary<string, string?> settings)
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Production" });
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Services.AddKunIdentityServer(Options(), builder.Environment);
            // 登记的核对排在身份服务别的后台服务之前：读不过时，别的后台服务还没起。
            var hosted = builder.Services.Where(descriptor => descriptor.ServiceType == typeof(IHostedService)).Select(descriptor => descriptor.ImplementationType).ToList();
            Assert.True(hosted.IndexOf(typeof(ConnectorRegistryCheck)) is >= 0 and var check && check < hosted.IndexOf(typeof(IdentityBackchannelWorker)));
            return builder.Build();
        }

        using (var broken = Build(Entry(0, "example-mcp", Resource, Issuer, ("AllowedInternalAddresses:0", "10.0.0.0/8"))))
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => broken.StartAsync(Ct));
            Assert.Contains("Identity:Connections:Connectors:0:AllowedInternalAddresses:0", error.Message, StringComparison.Ordinal);
        }
        using (var missingLanding = Build(Entry(0, "example-mcp", Resource, Issuer)))
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => missingLanding.StartAsync(Ct));
            Assert.Contains(ConnectorRegistry.LandingPathKey, error.Message, StringComparison.Ordinal);
        }
        var configured = Entry(0, "example-mcp", Resource, Issuer, ("AllowedInternalAddresses:0", "10.0.0.5"));
        configured[ConnectorRegistry.LandingPathKey] = "/account/connections";
        using var valid = Build(configured);
        var registry = valid.Services.GetRequiredService<ConnectorRegistry>();
        Assert.Equal("example-mcp", Assert.Single(registry.All).Id);
        Assert.Equal("/account/connections", registry.LandingPath);
        Assert.False(registry.AllowLoopbackHttp);
        Assert.Same(registry, valid.Services.GetRequiredService<ConnectorRegistry>());
        Assert.NotNull(valid.Services.GetRequiredService<ConnectorEgress>());
        Assert.NotNull(valid.Services.GetRequiredService<ConnectorMetadataService>());
    }

    [Fact]
    public void 登记了连接器而没配落点启动失败_落点须是不含查询串与片段的站内路径()
    {
        // 没有登记连接器时可以不配落点。
        Assert.Null(ConnectorRegistry.Read(Settings([]), false).LandingPath);
        // 登记了连接器而没配落点：启动失败。
        var missing = Assert.Throws<InvalidOperationException>(() => ConnectorRegistry.Read(Settings(Entry(0, "example-mcp", Resource, Issuer)), false));
        Assert.Contains(ConnectorRegistry.LandingPathKey, missing.Message, StringComparison.Ordinal);
        // 非法落点（站外、双斜杠、反斜杠、查询串、片段、控制字符、对象形状）一律拒绝且不回显值。
        foreach (var bad in new[] { "https://evil.test/cb", "//evil.test/cb", "/ok?a=1", "/ok#frag", "/ok\\bad", "account/connections", "/ok\n" })
        {
            var values = Entry(0, "example-mcp", Resource, Issuer);
            values[ConnectorRegistry.LandingPathKey] = bad;
            var error = Assert.Throws<InvalidOperationException>(() => ConnectorRegistry.Read(Settings(values), false));
            Assert.Contains(ConnectorRegistry.LandingPathKey, error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(bad, error.Message, StringComparison.Ordinal);
        }
        var nested = Entry(0, "example-mcp", Resource, Issuer);
        nested[ConnectorRegistry.LandingPathKey + ":0"] = "/account/connections";
        Assert.Throws<InvalidOperationException>(() => ConnectorRegistry.Read(Settings(nested), false));
    }
}
