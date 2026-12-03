using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace Kun.Identity.Server.Tests;

// 登录方式的两份契约（S1-IDP-053）同实际端点与序列化一致：公开的 login-channels.openapi.json 里 login-methods 与企业名称搜索两个 GET，
// 运营的 login-methods-admin.openapi.json 里挂在集成中心运营组下的读写。取值（方式、入口、原因、默认企业域名的状态）与代码里的常量逐项对得上，
// 管理接口的响应按平台宿主的 JSON 选项序列化后符合 Schema、字段逐个对得上，写入示例按同一套选项读得进来并通过校验；各示例符合 Schema。
// 真实响应在 LoginMethodTests（公开接口）与 PlatformIdentityHostTests（管理接口）里按契约校验。
public sealed class LoginMethodContractTests
{
    internal const string PublicContract = "contracts/identity/v1/login-channels.openapi.json";
    internal const string AdminContract = "contracts/identity/v1/login-methods-admin.openapi.json";

    // 与平台宿主（PlatformComposition）给 minimal API 配的选项相同。
    private static readonly JsonSerializerOptions Host = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    private static (string Path, string Method)[] Routes(IEndpointRouteBuilder app, string prefix) =>
        [.. app.DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText!.StartsWith(prefix, StringComparison.Ordinal))
            .SelectMany(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Select(method => (endpoint.RoutePattern.RawText!, method.ToLowerInvariant())))
            .Order()];

    private static string[] Strings(JsonNode? array) => [.. array!.AsArray().Select(item => item?.GetValue<string>() ?? "null")];

    private static string[] Names(JsonNode? schema) => [.. schema!["properties"]!.AsObject().Select(property => property.Key).Order(StringComparer.Ordinal)];

    private static string[] Names(JsonElement instance) => [.. instance.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)];

    // 每个响应与请求体的示例都按对应的 Schema 校验。
    private static int ValidateExamples(DirectoryAgentContract contract)
    {
        var checkedExamples = 0;
        foreach (var (path, method, operation) in contract.Operations())
        {
            var bodies = (operation["responses"]?.AsObject() ?? []).Select(response => contract.Resolve(response.Value!)["content"])
                .Append(operation["requestBody"]?["content"]).OfType<JsonObject>();
            foreach (var media in bodies.SelectMany(content => content.Select(item => item.Value)).OfType<JsonObject>())
                foreach (var (name, example) in media["examples"]?.AsObject() ?? [])
                {
                    var errors = contract.Validate(media["schema"]!, JsonSerializer.SerializeToElement(example!["value"]));
                    Assert.True(errors.Length == 0, method + " " + path + " 的示例 " + name + " 不符合 Schema：" + string.Join("；", errors));
                    checkedExamples++;
                }
        }
        return checkedExamples;
    }

    [Fact]
    public async Task 公开契约的两个GET与身份服务实际映射的一致_参数与上限_方式与入口的取值对得上_示例符合Schema()
    {
        var contract = DirectoryAgentContract.Load(PublicContract);
        await using (var app = WebApplication.CreateSlimBuilder().Build())
        {
            LoginMethodEndpoints.Map(app);
            var routes = Routes(app, "/api/identity/");
            Assert.Equal([("/api/identity/login-methods", "get"), ("/api/identity/sso/enterprises", "get")], routes);
            foreach (var (path, method) in routes) Assert.NotNull(contract.Document["paths"]![path]?[method]);
        }
        var methods = contract.Document["paths"]!["/api/identity/login-methods"]!["get"]!.AsObject();
        var client = Assert.Single(contract.Parameters(methods));
        Assert.Equal(("client_id", "query", false), (client["name"]!.GetValue<string>(), client["in"]!.GetValue<string>(), client["required"]!.GetValue<bool>()));
        var search = contract.Document["paths"]!["/api/identity/sso/enterprises"]!["get"]!.AsObject();
        var keyword = Assert.Single(contract.Parameters(search));
        Assert.Equal(("q", "query", true), (keyword["name"]!.GetValue<string>(), keyword["in"]!.GetValue<string>(), keyword["required"]!.GetValue<bool>()));
        Assert.Equal((LoginMethodService.KeywordMin, LoginMethodService.KeywordMax), (keyword["schema"]!["minLength"]!.GetValue<int>(), keyword["schema"]!["maxLength"]!.GetValue<int>()));
        Assert.Equal(["200", "400", "404", "429", "default"], search["responses"]!.AsObject().Select(item => item.Key).Order(StringComparer.Ordinal));

        var schemas = contract.Document["components"]!["schemas"]!;
        Assert.Equal(LoginMethodIds.All, Strings(schemas["LoginMethodId"]!["enum"]));
        Assert.Equal([LoginSurfaces.Web, LoginSurfaces.Desktop], Strings(schemas["LoginMethods"]!["properties"]!["surface"]!["enum"]));
        Assert.Equal(LoginMethodIds.All.Length, schemas["LoginMethods"]!["properties"]!["methods"]!["maxItems"]!.GetValue<int>());
        Assert.Equal(LoginMethodService.SearchResults, schemas["EnterpriseList"]!["properties"]!["items"]!["maxItems"]!.GetValue<int>());
        // 原来的四个字段照旧必填，新加的入口与方式也总是给出；企业 SSO 的设置与协议链接按情况省略。
        Assert.Equal(["email", "methods", "registration", "sms", "surface", "wechat"], Strings(schemas["LoginMethods"]!["required"]).Order(StringComparer.Ordinal));
        Assert.Equal(["email", "methods", "registration", "sms", "sso", "surface", "terms", "wechat"], Names(schemas["LoginMethods"]));
        Assert.True(ValidateExamples(contract) >= 4);
    }

    [Fact]
    public async Task 管理契约的读写与集成中心运营组里实际映射的一致_权限点相同_序列化逐字段对得上_写入示例读得进来()
    {
        var contract = DirectoryAgentContract.Load(AdminContract);
        await using (var app = WebApplication.CreateSlimBuilder().Build())
        {
            app.MapDeliveryIntegrations(() => throw new InvalidOperationException("契约测试不调端点。"));
            Assert.Equal([.. contract.Operations().Select(operation => (operation.Path, operation.Method)).Order()], Routes(app, "/api/integrations/login-methods"));
        }
        var path = contract.Document["paths"]!["/api/integrations/login-methods"]!;
        Assert.Equal(("qian.identity.server:integration:read", "read"), (path["get"]!["x-qian-permission"]!.GetValue<string>(), path["get"]!["x-qian-side-effect"]!.GetValue<string>()));
        Assert.Equal(("qian.identity.server:integration:write", "write"), (path["put"]!["x-qian-permission"]!.GetValue<string>(), path["put"]!["x-qian-side-effect"]!.GetValue<string>()));
        var schemas = contract.Document["components"]!["schemas"]!;
        Assert.Equal(LoginMethodIds.All, Strings(schemas["LoginMethodId"]!["enum"]));
        Assert.Equal([LoginMethodService.WechatNotConfigured, LoginMethodService.DeliveryNotBound, LoginMethodService.CacheUnavailable, LoginMethodService.NoConnector, "null"],
            Strings(schemas["MethodState"]!["properties"]!["reason"]!["enum"]));
        Assert.Equal([LoginMethodService.DomainNone, LoginMethodService.DomainReady, LoginMethodService.DomainUnavailable, LoginMethodService.DomainNoConnector],
            Strings(schemas["SsoState"]!["properties"]!["defaultDomainStatus"]!["enum"]));

        // 读：实际的视图按平台宿主的选项序列化，符合 Schema，各层字段与 Schema 逐个对得上（缺省值与填满的两种）。
        foreach (var view in new[]
        {
            new LoginMethodService.SettingsView(0, [.. LoginMethodDocument.Default.Methods.Select(item =>
                    new LoginMethodService.MethodView(item.Id, item.Web, item.Desktop, item.Id == LoginMethodIds.Password, item.Id == LoginMethodIds.Password ? null : LoginMethodService.NoConnector))],
                new LoginMethodService.SsoView(null, null, false, LoginMethodService.DomainNone), new TermsSetting()),
            new LoginMethodService.SettingsView(3, [.. LoginMethodDocument.Default.Methods.Select(item => new LoginMethodService.MethodView(item.Id, true, true, true, null))],
                new LoginMethodService.SsoView("demo", ".example.com", true, LoginMethodService.DomainReady), new TermsSetting("https://www.example.com/terms", "https://www.example.com/privacy"))
        })
        {
            var json = JsonSerializer.SerializeToElement(view, Host);
            Assert.Empty(contract.ValidateComponent("LoginMethodSettings", json));
            Assert.Equal(Names(schemas["LoginMethodSettings"]), Names(json));
            Assert.Equal(Names(schemas["MethodState"]), Names(json.GetProperty("methods")[0]));
            Assert.Equal(Names(schemas["SsoState"]), Names(json.GetProperty("sso")));
            Assert.Equal(Names(schemas["TermsSetting"]), Names(json.GetProperty("terms")));
        }

        // 写：示例按平台宿主的选项读进请求体，通过服务端的校验；请求体的字段与 Schema 逐个对得上。
        var example = path["put"]!["requestBody"]!["content"]!["application/json"]!["examples"]!["write"]!["value"]!;
        var input = example.Deserialize<LoginMethodsInput>(Host)!;
        var document = LoginMethodDocument.Normalize(input);
        Assert.Equal(3, input.Revision);
        Assert.True(document.Sso.SearchEnabled);
        Assert.Equal(Names(schemas["LoginMethodSettingsInput"]), Names(JsonSerializer.SerializeToElement(input, Host)));
        Assert.Equal(Names(schemas["MethodSetting"]), Names(JsonSerializer.SerializeToElement(input.Methods![0], Host)));
        Assert.Equal(Names(schemas["SsoSetting"]), Names(JsonSerializer.SerializeToElement(input.Sso, Host)));
        // 少了必填的字段、字段名大小写不对，都读不进来（平台宿主回 400）。
        Assert.Throws<JsonException>(() => JsonNode.Parse("""{"revision":0,"sso":{},"terms":{}}""").Deserialize<LoginMethodsInput>(Host));
        Assert.Throws<JsonException>(() => JsonNode.Parse("""{"Revision":0,"methods":[],"sso":{},"terms":{}}""").Deserialize<LoginMethodsInput>(Host));
        Assert.True(ValidateExamples(contract) >= 3);
    }
}
