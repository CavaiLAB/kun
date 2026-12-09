using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace Kun.Identity.Server.Tests;

// 带密钥的客户端结束账号会话的 HTTP 契约（S1-IDP-046）：contracts/identity/v1/session-end.openapi.json 登记的操作、表单字段、长度上限、
// 响应与发现文档的元数据名，同实际端点（IdentityClientSessionEnd）一致；示例符合 Schema。真实请求与响应在 ClientSessionEndTests 里验。
public sealed class ClientSessionEndContractTests
{
    internal const string ContractPath = "contracts/identity/v1/session-end.openapi.json";

    [Fact]
    public async Task 结束会话契约与实际端点一致_表单字段与长度上限对得上_错误都是ErrorDetail_示例符合Schema()
    {
        var contract = DirectoryAgentContract.Load(ContractPath);
        Assert.Equal("3.1.0", contract.Document["openapi"]!.GetValue<string>());
        // 契约只登记这一个操作，路径与方法就是身份服务实际映射的那一个（只有 POST）。
        var (path, method, operation) = Assert.Single(contract.Operations());
        Assert.Equal((IdentityClientSessionEnd.Path, "post"), (path, method));
        var builder = WebApplication.CreateSlimBuilder();
        await using (var app = builder.Build())
        {
            IdentityClientSessionEnd.Map(app);
            var endpoint = Assert.Single(
                ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>(),
                e => e.RoutePattern.RawText == IdentityClientSessionEnd.Path);
            Assert.Equal(IdentityClientSessionEnd.Path, endpoint.RoutePattern.RawText);
            Assert.Equal(["POST"], endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods);
        }
        Assert.Equal("identity.sessionEnd", operation["operationId"]!.GetValue<string>());
        Assert.Equal("write", operation["x-qian-side-effect"]!.GetValue<string>());
        // 发现文档里公布端点地址的元数据名。
        Assert.Equal(IdentityClientSessionEnd.Metadata, operation["x-qian-discovery-metadata"]!.GetValue<string>());

        // 请求是表单：必填只有 sub 与 sid；客户端凭据可以放在表单里，长度上限与服务端一致。
        var body = operation["requestBody"]!;
        Assert.True(body["required"]!.GetValue<bool>());
        var content = Assert.Single(body["content"]!.AsObject());
        Assert.Equal("application/x-www-form-urlencoded", content.Key);
        var schema = contract.Resolve(content.Value!["schema"]!);
        Assert.Equal(["sid", "sub"], schema["required"]!.AsArray().Select(item => item!.GetValue<string>()).Order(StringComparer.Ordinal));
        var properties = schema["properties"]!.AsObject();
        Assert.Equal(["client_id", "client_secret", "sid", "sub"], properties.Select(property => property.Key).Order(StringComparer.Ordinal));
        foreach (var (name, property) in properties)
        {
            Assert.Equal(1, property!["minLength"]!.GetValue<int>());
            Assert.Equal(name == "client_secret" ? IdentityClientSessionEnd.MaxSecretLength : IdentityClientSessionEnd.MaxValueLength, property["maxLength"]!.GetValue<int>());
        }
        Assert.True(properties["client_secret"]!["writeOnly"]!.GetValue<bool>());
        // 两种客户端认证方式：Basic 请求头，或者不带请求头、凭据在表单里。
        Assert.Equal("basic", contract.Document["components"]!["securitySchemes"]!["clientSecretBasic"]!["scheme"]!.GetValue<string>());
        Assert.Equal(2, operation["security"]!.AsArray().Count);

        // 响应：成功没有响应体；错误一律是 ErrorDetail。
        Assert.Equal(["204", "400", "401", "403", "404", "415"], operation["responses"]!.AsObject().Select(item => item.Key).Order(StringComparer.Ordinal));
        Assert.Null(operation["responses"]!["204"]!["content"]);
        foreach (var (_, problem) in operation["responses"]!.AsObject().Where(item => item.Key != "204"))
            Assert.Equal(DirectoryAgentContract.ErrorDetailId, problem!["content"]!["application/problem+json"]!["schema"]!["$ref"]!.GetValue<string>());

        // 示例符合 Schema，且没有把真的密钥写进契约。
        var examples = content.Value["examples"]!.AsObject();
        Assert.Equal(2, examples.Count);
        foreach (var (name, sample) in examples)
            Assert.True(contract.Validate(schema, JsonSerializer.SerializeToElement(sample!["value"])).Length == 0, "请求示例 " + name + " 不符合 Schema");
        Assert.StartsWith("<", examples["post"]!["value"]!["client_secret"]!.GetValue<string>(), StringComparison.Ordinal);
    }
}
