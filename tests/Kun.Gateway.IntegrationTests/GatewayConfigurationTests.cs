using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Kun.Gateway.DependencyInjection;
using Kun.Gateway.Host;
using Kun.Gateway.Shell;
using Kun.Plugin.Sdk.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Yarp.ReverseProxy.Configuration;

namespace Kun.Gateway.IntegrationTests;

public sealed class GatewayConfigurationTests
{
    [Theory]
    [InlineData("issuer")]
    [InlineData("audience")]
    [InlineData("proxy")]
    [InlineData("cluster")]
    [InlineData("anonymous")]
    [InlineData("duplicate")]
    [InlineData("key")]
    public void 配置不能放宽发行方代理网段路由与密钥边界(string violation)
    {
        var node = JsonNode.Parse(Valid)!.AsObject();
        switch (violation)
        {
            case "issuer": node["identityIssuer"] = "https://user:password@id.kun.test/"; break;
            case "audience": node["identityAudience"] = ""; break;
            case "proxy": node["trustedProxyNetworks"] = new JsonArray("0.0.0.0/0"); break;
            case "cluster": node["routes"]![0]!["cluster"] = "unregistered"; break;
            case "anonymous": node["routes"]![0]!["authorizationPolicy"] = "Anonymous"; break;
            case "duplicate": node["clusters"]!.AsArray().Add(node["clusters"]![0]!.DeepClone()); break;
            case "key": node["signingKeyPath"] = "relative-private.pem"; break;
        }
        using var document = JsonDocument.Parse(node.ToJsonString());
        if (violation == "anonymous") Assert.Throws<JsonException>(() => GatewayHosting.ReadConfiguration(document.RootElement));
        else Assert.Throws<ArgumentException>(() => GatewayHosting.ReadConfiguration(document.RootElement));
    }

    [Fact]
    public void 省略限流配置或只改一个限额时保留其余缺省值()
    {
        using var original = JsonDocument.Parse(Valid);
        Assert.Equal(new GatewayRateLimits(), GatewayHosting.ReadConfiguration(original.RootElement).RateLimits);
        var node = JsonNode.Parse(Valid)!; node["rateLimits"] = new JsonObject { ["tenantPermitLimit"] = 25 };
        using var partial = JsonDocument.Parse(node.ToJsonString());
        Assert.Equal(new GatewayRateLimits { TenantPermitLimit = 25 }, GatewayHosting.ReadConfiguration(partial.RootElement).RateLimits);
    }

    [Fact]
    public void 路由策略必须显式声明且生成的每条Yarp路由保留策略()
    {
        using var document = JsonDocument.Parse(Valid);
        var configuration = GatewayHosting.ReadConfiguration(document.RootElement);
        var route = Assert.Single(configuration.Routes);
        var policies = new[] { "kun-default", "tenant", "user" };
        var services = new ServiceCollection().AddLogging().AddKunGateway(configuration with
        { Routes = policies.Select(policy => route with { Id = policy, RateLimiterPolicy = policy }).ToArray() });
        using var provider = services.BuildServiceProvider();
        var generated = provider.GetRequiredService<IProxyConfigProvider>().GetConfig().Routes;
        Assert.Equal(policies, generated.Select(item => item.RateLimiterPolicy));
        Assert.All(generated, item => Assert.Equal("Default", item.AuthorizationPolicy));
        var empty = new ServiceCollection();
        Assert.Throws<ArgumentException>(() => empty.AddKunGateway(configuration with
        { Routes = [new GatewayRoute("missing", "/missing", "jiangxin-platform") { RateLimiterPolicy = "" }] }));
        Assert.Empty(empty);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("disable")]
    [InlineData("unknown")]
    public void 缺失或未知路由策略在Schema和宿主构建前均失败(string? policy)
    {
        var node = JsonNode.Parse(Valid)!;
        if (policy is null) node["routes"]![0]!.AsObject().Remove("rateLimiterPolicy");
        else node["routes"]![0]!["rateLimiterPolicy"] = policy;
        using var value = JsonDocument.Parse(node.ToJsonString());
        var metadata = GeneratedMetadata.For<GatewayComponent>();
        Assert.False(JsonSchema.FromText(metadata.ConfigSchema!.Value.GetRawText()).Evaluate(value.RootElement).IsValid);
        if (policy is null) Assert.Throws<JsonException>(() => GatewayHosting.ReadConfiguration(value.RootElement));
        else Assert.Throws<ArgumentException>(() => GatewayHosting.ReadConfiguration(value.RootElement));
    }

    [Theory]
    [InlineData("ipPermitLimit", "0")]
    [InlineData("tenantPermitLimit", "-1")]
    [InlineData("userPermitLimit", "1000001")]
    [InlineData("windowSeconds", "0")]
    [InlineData("windowSeconds", "86401")]
    [InlineData("keyPrefix", "\"bad prefix\"")]
    public void 限额与命名空间在Schema和宿主中均校验(string name, string raw)
    {
        var node = JsonNode.Parse(Valid)!; node["rateLimits"] = new JsonObject { [name] = JsonNode.Parse(raw) };
        using var value = JsonDocument.Parse(node.ToJsonString());
        var metadata = GeneratedMetadata.For<GatewayComponent>();
        Assert.False(JsonSchema.FromText(metadata.ConfigSchema!.Value.GetRawText()).Evaluate(value.RootElement).IsValid);
        Assert.Throws<ArgumentException>(() => GatewayHosting.ReadConfiguration(value.RootElement));
    }

    [Theory]
    [InlineData("credential", "\"session\"")]
    [InlineData("credential", "\"Access-Token\"")]
    [InlineData("credential", "\"\"")]
    [InlineData("activityTimeoutSeconds", "0")]
    [InlineData("activityTimeoutSeconds", "3601")]
    public void 路由的凭据与活动超时在Schema和宿主中均校验(string name, string raw)
    {
        var node = JsonNode.Parse(Valid)!; node["routes"]![0]![name] = JsonNode.Parse(raw);
        using var value = JsonDocument.Parse(node.ToJsonString());
        var metadata = GeneratedMetadata.For<GatewayComponent>();
        Assert.False(JsonSchema.FromText(metadata.ConfigSchema!.Value.GetRawText()).Evaluate(value.RootElement).IsValid);
        Assert.Throws<ArgumentException>(() => GatewayHosting.ReadConfiguration(value.RootElement));
    }

    [Theory]
    [InlineData("Streaming", "yes")]
    [InlineData("Streaming", "")]
    [InlineData("ActivityTimeoutSeconds", "ten")]
    [InlineData("ActivityTimeoutSeconds", "-1")]
    [InlineData("ActivityTimeoutSeconds", "1.5")]
    public void 宿主读路由表时流式与活动超时转不了类型就拒绝启动(string key, string raw)
    {
        var routes = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Routes:0:Id"] = "mcp",
            ["Routes:0:Path"] = "/mcp",
            ["Routes:0:Cluster"] = "c",
            ["Routes:0:RateLimiterPolicy"] = "user",
            ["Routes:0:" + key] = raw
        }).Build().GetSection("Routes");
        var error = Assert.Throws<InvalidOperationException>(() => GatewayRouteTable.Read(routes));
        Assert.Contains("Routes:0:" + key, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 流式路由的活动超时缺省十分钟_不受cluster与转发组件缺省的约束_写了就只用路由上的()
    {
        var stream = GatewayRouteBehavior.From(new GatewayRoute("mcp", "/mcp", "c") { RateLimiterPolicy = "user", Streaming = true });
        // cluster 没配（转发组件缺省 100 秒）或配得更短：取 10 分钟；cluster 配得更长：沿用 cluster 的（返回 null）。
        Assert.Equal(TimeSpan.FromMinutes(10), stream.ActivityTimeoutFor(null));
        Assert.Equal(TimeSpan.FromMinutes(10), stream.ActivityTimeoutFor(TimeSpan.FromSeconds(100)));
        Assert.Null(stream.ActivityTimeoutFor(TimeSpan.FromSeconds(610)));
        var plain = GatewayRouteBehavior.From(new GatewayRoute("api", "/api", "c") { RateLimiterPolicy = "user" });
        Assert.Null(plain.ActivityTimeoutFor(null));
        Assert.Null(plain.ActivityTimeoutFor(TimeSpan.FromSeconds(1)));
        foreach (var route in new[] { stream, plain })
        {
            var configured = route with { ActivityTimeout = TimeSpan.FromSeconds(42) };
            Assert.Equal(TimeSpan.FromSeconds(42), configured.ActivityTimeoutFor(null));
            Assert.Equal(TimeSpan.FromSeconds(42), configured.ActivityTimeoutFor(TimeSpan.FromSeconds(3600)));
        }
    }

    [Fact]
    public void 交付的路由表在兜底路由之前有连接器的两条_代发那条只收访问令牌且是流式_整张表过得了严格读取()
    {
        var routes = GatewayConnectionRouteTests.Delivered();
        var ids = routes.Select(route => route.Id).ToList();
        var platform = ids.IndexOf("platform");
        Assert.InRange(ids.IndexOf("connections-mcp"), 0, platform - 1);
        Assert.InRange(ids.IndexOf("connections"), 0, platform - 1);
        Assert.Equal(new GatewayRoute("connections-mcp", "/api/connections/{connectorId}/mcp", "jiangxin-platform")
        { RateLimiterPolicy = "user", Credential = "access-token", Streaming = true }, routes.Single(route => route.Id == "connections-mcp"));
        Assert.Equal(new GatewayRoute("connections", "/api/connections/{**rest}", "jiangxin-platform") { RateLimiterPolicy = "user" },
            routes.Single(route => route.Id == "connections"));
        Assert.InRange(ids.IndexOf("integration-notifications-stream"), 0, ids.IndexOf("integration-admin") - 1);
        Assert.Equal(new GatewayRoute("integration-notifications-stream", "/api/integrations/notifications/stream", "jiangxin-operations")
        { RateLimiterPolicy = "user", Streaming = true }, routes.Single(route => route.Id == "integration-notifications-stream"));
        // 别的路由都没有用新属性：两种凭据都收，活动超时沿用 cluster 的。
        Assert.All(routes.Where(route => route.Id is not ("connections-mcp" or "integration-notifications-stream")), route => Assert.True(route is { Credential: null, Streaming: false, ActivityTimeoutSeconds: null }, route.Id));
        // 宿主把配置写成组件配置再严格读一遍（Program.cs 的做法），组件 Schema 也收这张表。
        var configuration = new GatewayConfiguration("https://id.kun.test/", "https://api.kun.test", "https://gateway.kun.test/s2s", "/tmp/private.pem", "/tmp/public.pem",
            [], routes, [new("jiangxin-platform", "http://platform:8080/"), new("jiangxin-operations", "http://platform:8080/")]);
        using var json = JsonSerializer.SerializeToDocument(configuration, JsonSerializerOptions.Web);
        Assert.Equal(routes, GatewayHosting.ReadConfiguration(json.RootElement).Routes);
        Assert.True(JsonSchema.FromText(GeneratedMetadata.For<GatewayComponent>().ConfigSchema!.Value.GetRawText()).Evaluate(json.RootElement).IsValid);
        // 没写新属性的路由，写成组件配置时与原来一样，不多出键。
        var platformJson = json.RootElement.GetProperty("routes").EnumerateArray().Single(route => route.GetProperty("id").GetString() == "platform");
        string[] keys = ["id", "path", "cluster", "rateLimiterPolicy"];
        Assert.Equal(keys, platformJson.EnumerateObject().Select(property => property.Name));
    }

    [Fact]
    public void 配置拒绝重复成员并保留单一受众和空信任列表()
    {
        using var value = JsonDocument.Parse(Valid);
        var configuration = GatewayHosting.ReadConfiguration(value.RootElement);
        Assert.Empty(configuration.TrustedProxyNetworks); Assert.Equal("jiangxin-platform", Assert.Single(configuration.Clusters).Id);
        using var duplicate = JsonDocument.Parse(Valid.Replace("\"issuer\":", "\"issuer\":\"https://wrong.kun.test\",\"issuer\":", StringComparison.Ordinal));
        Assert.Throws<ArgumentException>(() => GatewayHosting.ReadConfiguration(duplicate.RootElement));
    }

    [Fact]
    public void 输出目录只有Kun网关的程序集_没有它作为宿主的配置与启动文件()
    {
        // Kun.Gateway 经 Kun.Gateway 项目引用进来（S1-KUN-020）。它是类库，独立宿主在仓库根的 hosts/Kun.Gateway.Standalone：
        // 输出目录里只有它的程序集，没有宿主的配置与启动文件。这里留作回归检查，防它退回可执行项目。
        var output = AppContext.BaseDirectory;
        Assert.True(File.Exists(Path.Combine(output, "Kun.Gateway.dll")));
        string[] hostFiles = ["appsettings.json", "Kun.Gateway", "Kun.Gateway.exe", "Kun.Gateway.deps.json", "Kun.Gateway.runtimeconfig.json", "Kun.Gateway.staticwebassets.endpoints.json"];
        Assert.All(hostFiles, name => Assert.False(File.Exists(Path.Combine(output, name)), $"输出目录里有 Kun.Gateway 的宿主文件：{name}"));
    }

    private const string Valid = """
    {"identityIssuer":"https://id.kun.test/","identityAudience":"https://api.kun.test","issuer":"https://gateway.kun.test/s2s",
     "signingKeyPath":"/tmp/private.pem","publicKeyPath":"/tmp/public.pem","trustedProxyNetworks":[],
     "routes":[{"id":"platform","path":"/api/{**rest}","cluster":"jiangxin-platform","rateLimiterPolicy":"tenant"}],"clusters":[{"id":"jiangxin-platform","address":"http://platform:8080/"}]}
    """;
}
