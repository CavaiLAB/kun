using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace Kun.Identity.Server.Tests;

// 连接器代持授权的两份 HTTP 契约（S1-IDP-051，ADR-025）：contracts/identity/v1/connections-account.openapi.json（账号页用的）与
// connections-gateway.openapi.json（经网关的，含代发）。接口还没有实现（S1-IDP-049、S1-IDP-050），这里只核对契约本身：路径与方法照契约草案，
// 示例符合 Schema，错误响应一律是 ErrorDetail、点到的错误码都已登记，两份共用的定义相同，代发只认访问令牌，D25.12 至 D25.14 落到契约上的三处。
// 实现以后由实现任务补上「契约登记的路径与实际端点一致」。
public sealed partial class ConnectionContractTests
{
    internal const string AccountPath = "contracts/identity/v1/connections-account.openapi.json";
    internal const string GatewayPath = "contracts/identity/v1/connections-gateway.openapi.json";

    private static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex PathParameter();

    [GeneratedRegex("^(identity|connections)(\\.[a-z][a-zA-Z]*)+$")]
    private static partial Regex OperationId();

    // 描述里像错误码的词：大写字母开头、带下划线的整词（单词码如 CONFLICT 另按目录认）。
    [GeneratedRegex("(?<![A-Za-z0-9_])[A-Z][A-Z0-9]*(?:_[A-Z0-9]+)*(?![A-Za-z0-9_])")]
    private static partial Regex CodeLike();

    private static readonly (string Path, string Method, string Id, string SideEffect)[] AccountOperations =
    [
        ("/api/identity/connections", "get", "identity.connections.list", "read"),
        ("/api/identity/connections/{connectorId}/begin", "post", "identity.connections.begin", "write"),
        ("/connect/grant/callback/{connectorId}", "get", "identity.connections.callback", "write"),
        ("/api/identity/connection-flows/{flow}", "get", "identity.connectionFlows.get", "read"),
        ("/api/identity/connections/{connectorId}:disconnect", "post", "identity.connections.disconnect", "write"),
        ("/api/identity/connections/usage", "get", "identity.connections.usage", "read"),
    ];

    private static readonly (string Path, string Method, string Id, string SideEffect)[] GatewayOperations =
    [
        ("/api/connections", "get", "connections.list", "read"),
        ("/api/connections/admin/connectors", "get", "connections.admin.connectors.list", "read"),
        ("/api/connections/admin/connectors/{connectorId}", "put", "connections.admin.connectors.set", "write"),
        ("/api/connections/admin/grants", "get", "connections.admin.grants.list", "read"),
        ("/api/connections/admin/grants/{grantId}:revoke", "post", "connections.admin.grants.revoke", "write"),
        ("/api/connections/admin/usage", "get", "connections.admin.usage", "read"),
        ("/api/connections/{connectorId}/mcp", "post", "connections.mcp.post", "write"),
        ("/api/connections/{connectorId}/mcp", "get", "connections.mcp.get", "read"),
        ("/api/connections/{connectorId}/mcp", "delete", "connections.mcp.delete", "write"),
    ];

    private static readonly string[] Shared = ["ConnectorId", "ConnectorRef", "ReauthReason", "Connection", "ConnectionList", "RevocationResult", "UsageDay", "UsageReport"];

    private static readonly string[] UsageParameters = ["from", "to", "connector"];

    private static (string Path, string Method)[] Sorted(IEnumerable<(string Path, string Method)> items) =>
        [.. items.OrderBy(item => item.Path, StringComparer.Ordinal).ThenBy(item => item.Method, StringComparer.Ordinal)];

    private static IEnumerable<(DirectoryAgentContract Contract, string Path, string Method, JsonObject Operation)> Each(params DirectoryAgentContract[] contracts) =>
        contracts.SelectMany(contract => contract.Operations().Select(operation => (contract, operation.Path, operation.Method, operation.Operation)));

    // 路径级与操作级的参数都算上（代发的路径参数写在路径级）。
    private static JsonObject[] ParametersOf(DirectoryAgentContract contract, string path, JsonObject operation) =>
        [.. (contract.Document["paths"]![path]!["parameters"]?.AsArray() ?? []).Select(parameter => contract.Resolve(parameter!).AsObject()), .. contract.Parameters(operation)];

    [Fact]
    public void 两份连接契约是OpenAPI3_1_路径方法照草案_operationId唯一_每个操作有摘要说明与副作用标记()
    {
        var account = DirectoryAgentContract.Load(AccountPath);
        var gateway = DirectoryAgentContract.Load(GatewayPath);
        foreach (var contract in new[] { account, gateway })
        {
            Assert.Equal("3.1.0", contract.Document["openapi"]!.GetValue<string>());
            Assert.True(contract.Document["info"]!["description"]!.GetValue<string>().Length > 100);
        }
        // 账号页用的六个、经网关的九个（代发三个方法），不多不少。
        foreach (var (contract, expected) in new[] { (account, AccountOperations), (gateway, GatewayOperations) })
        {
            Assert.Equal(Sorted(expected.Select(item => (item.Path, item.Method))), Sorted(contract.Operations().Select(item => (item.Path, item.Method))));
            foreach (var (path, method, id, sideEffect) in expected)
            {
                var operation = contract.Document["paths"]![path]![method]!.AsObject();
                Assert.Equal(id, operation["operationId"]!.GetValue<string>());
                Assert.Equal(sideEffect, operation["x-qian-side-effect"]!.GetValue<string>());
            }
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (contract, path, method, operation) in Each(account, gateway))
        {
            var id = operation["operationId"]!.GetValue<string>();
            Assert.True(OperationId().IsMatch(id) && ids.Add(id), path + " " + method + " 的 operationId 格式不对或重复：" + id);
            Assert.False(string.IsNullOrWhiteSpace(operation["summary"]?.GetValue<string>()), path + " " + method + " 缺 summary");
            Assert.True((operation["description"]?.GetValue<string>() ?? "").Length >= 40, path + " " + method + " 的 description 太短");
            // 路径参数与路径模板一一对应且必填；每个参数都有描述，写了示例的示例符合参数 Schema；租户只取自会话或内部令牌，没有租户参数。
            var parameters = ParametersOf(contract, path, operation);
            Assert.Equal(PathParameter().Matches(path).Select(match => match.Groups[1].Value).Order(StringComparer.Ordinal),
                parameters.Where(parameter => parameter["in"]!.GetValue<string>() == "path").Select(parameter => parameter["name"]!.GetValue<string>()).Order(StringComparer.Ordinal));
            foreach (var parameter in parameters)
            {
                var name = parameter["name"]!.GetValue<string>();
                Assert.DoesNotContain("tenant", name, StringComparison.OrdinalIgnoreCase);
                if (parameter["in"]!.GetValue<string>() == "path") Assert.True(parameter["required"]!.GetValue<bool>(), path + " 的路径参数 " + name + " 必须 required");
                Assert.False(string.IsNullOrWhiteSpace(parameter["description"]?.GetValue<string>()), path + " 的参数 " + name + " 缺描述");
                if (parameter["example"] is { } sample)
                    Assert.True(contract.Validate(parameter["schema"]!, JsonSerializer.SerializeToElement(sample)) is [], path + " 的参数 " + name + " 的示例不符合 Schema");
            }
            // 请求体没有租户字段。
            if (operation["requestBody"]?["content"]?["application/json"]?["schema"] is { } body)
                Assert.DoesNotContain(PropertyNames(contract, body), name => name.Contains("tenant", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void 示例都符合Schema_反例被拒_ErrorDetail示例与错误码目录的文案一致()
    {
        var catalog = ErrorCatalog.CreateDefault();
        using var registration = IdentityErrors.Register(catalog);
        var account = DirectoryAgentContract.Load(AccountPath);
        var gateway = DirectoryAgentContract.Load(GatewayPath);
        var checkedExamples = 0;
        foreach (var (contract, path, method, operation) in Each(account, gateway))
        {
            // 请求示例。
            if (operation["requestBody"]?["content"]?["application/json"] is { } request && request["schema"] is { } requestSchema)
            {
                var samples = request["examples"]!.AsObject();
                Assert.NotEmpty(samples);
                foreach (var (name, sample) in samples)
                {
                    Assert.True(contract.Validate(requestSchema, JsonSerializer.SerializeToElement(sample!["value"])) is [], path + " 的请求示例 " + name + " 不符合 Schema");
                    var extra = JsonNode.Parse(sample["value"]!.ToJsonString())!.AsObject(); extra["unexpected"] = 1;
                    Assert.NotEmpty(contract.Validate(requestSchema, JsonSerializer.SerializeToElement(extra)));
                    checkedExamples++;
                }
            }
            foreach (var (status, node) in operation["responses"]!.AsObject())
            {
                var response = contract.Resolve(node!);
                foreach (var (mediaType, media) in response["content"]?.AsObject() ?? new JsonObject())
                {
                    if (media!["examples"] is not JsonObject samples) continue;
                    var schema = media["schema"]!;
                    foreach (var (name, sample) in samples)
                    {
                        var where = path + " " + method + " " + status + " 的示例 " + name;
                        Assert.False(string.IsNullOrWhiteSpace(sample!["summary"]?.GetValue<string>()), where + " 缺摘要");
                        var value = JsonSerializer.SerializeToElement(sample["value"]);
                        Assert.True(contract.Validate(schema, value) is [], where + " 不符合 Schema：" + string.Join(" | ", contract.Validate(schema, value)));
                        // 反证校验不是空转：根对象多一个字段、少一个必填字段都被拒。
                        var extra = JsonNode.Parse(value.GetRawText())!.AsObject(); extra["unexpected"] = 1;
                        Assert.NotEmpty(contract.Validate(schema, JsonSerializer.SerializeToElement(extra)));
                        if (mediaType == "application/json" && contract.Resolve(schema)["required"] is JsonArray required && required.Count > 0)
                        {
                            var missing = JsonNode.Parse(value.GetRawText())!.AsObject(); missing.Remove(required[0]!.GetValue<string>());
                            Assert.NotEmpty(contract.Validate(schema, JsonSerializer.SerializeToElement(missing)));
                        }
                        foreach (var detail in ErrorDetails(sample["value"]!)) AssertCatalogText(catalog, detail, where);
                        checkedExamples++;
                    }
                }
            }
        }
        Assert.True(checkedExamples >= 40, "示例数：" + checkedExamples);
        // 两份契约里的 ErrorDetail 示例覆盖了全部七个新错误码。
        var mentioned = Each(account, gateway).SelectMany(item => item.Operation["responses"]!.AsObject().Select(response => item.Contract.Resolve(response.Value!)))
            .SelectMany(response => response["content"]?.AsObject() ?? new JsonObject()).SelectMany(media => media.Value!["examples"]?.AsObject() ?? new JsonObject())
            .SelectMany(sample => ErrorDetails(sample.Value!["value"]!)).Select(detail => detail["code"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        Assert.All(ConnectionCodes, code => Assert.Contains(code.Code, mentioned));
    }

    [Fact]
    public void 错误响应都是ErrorDetail_描述里点到的错误码都已登记且有一个与状态码对得上()
    {
        var catalog = ErrorCatalog.CreateDefault();
        using var registration = IdentityErrors.Register(catalog);
        var account = DirectoryAgentContract.Load(AccountPath);
        var gateway = DirectoryAgentContract.Load(GatewayPath);
        foreach (var (contract, path, method, operation) in Each(account, gateway))
        {
            var statuses = operation["responses"]!.AsObject().Select(response => response.Key).ToArray();
            // 除了回调都有 401：账号页用的认账号会话，经网关的认网关的会话或访问令牌。回调时会话已结束，是流程失败（UNAUTHENTICATED），照样 302 到落点。
            if (path != "/connect/grant/callback/{connectorId}") Assert.Contains("401", statuses);
            foreach (var (status, node) in operation["responses"]!.AsObject())
            {
                var response = contract.Resolve(node!);
                var description = response["description"]!.GetValue<string>();
                if (status is "default" || status[0] is '2' or '3')
                {
                    // 成功与转回的答复不是 ErrorDetail；代发的 default 是对方的答复，不描述内容。
                    Assert.Null(response["content"]?["application/problem+json"]);
                    continue;
                }
                var media = Assert.Single(response["content"]!.AsObject());
                Assert.Equal("application/problem+json", media.Key);
                Assert.Equal(DirectoryAgentContract.ErrorDetailId, media.Value!["schema"]!["$ref"]!.GetValue<string>());
                var codes = CodeLike().Matches(description).Select(match => match.Value).Where(word => word.Contains('_', StringComparison.Ordinal) || catalog.TryGet(word, out _)).Distinct().ToArray();
                foreach (var code in codes) Assert.True(catalog.TryGet(code, out _), path + " " + method + " " + status + " 的描述里有没登记的错误码 " + code);
                Assert.Contains(codes, code => catalog.TryGet(code, out var known) && known.Status?.ToString(CultureInfo.InvariantCulture) == status);
            }
        }
    }

    [Fact]
    public void 两份契约共用的定义逐字相同_代发只认访问令牌_管理接口写了权限点_不出现令牌与引用()
    {
        var account = DirectoryAgentContract.Load(AccountPath);
        var gateway = DirectoryAgentContract.Load(GatewayPath);
        foreach (var name in Shared)
            Assert.True(JsonNode.DeepEquals(account.Document["components"]!["schemas"]![name], gateway.Document["components"]!["schemas"]![name]), "两份契约的 " + name + " 不一样");
        foreach (var name in new[] { "ConnectorId", "From", "To" })
            Assert.True(JsonNode.DeepEquals(account.Document["components"]!["parameters"]![name], gateway.Document["components"]!["parameters"]![name]), "两份契约的参数 " + name + " 不一样");

        // 认人：代发只认这个人的访问令牌；查询与管理接口认访问令牌或网关的登录会话。账号页用的认身份服务的账号 Cookie，写在说明里。
        var schemes = gateway.Document["components"]!["securitySchemes"]!;
        Assert.Equal(("http", "bearer"), (schemes["bearerAuth"]!["type"]!.GetValue<string>(), schemes["bearerAuth"]!["scheme"]!.GetValue<string>()));
        Assert.Equal(("apiKey", "cookie", "qian.sid"), (schemes["gatewaySession"]!["type"]!.GetValue<string>(), schemes["gatewaySession"]!["in"]!.GetValue<string>(),
            schemes["gatewaySession"]!["name"]!.GetValue<string>()));
        foreach (var (path, method, operation) in gateway.Operations())
        {
            var security = operation["security"]!.AsArray().Select(item => string.Join(",", item!.AsObject().Select(scheme => scheme.Key))).Order(StringComparer.Ordinal).ToArray();
            string[] schemesExpected = path.EndsWith("/mcp", StringComparison.Ordinal) ? ["bearerAuth"] : ["bearerAuth", "gatewaySession"];
            Assert.Equal(schemesExpected, security);
            // 权限点：管理接口读用 connection:read、写用 connection:manage；本人的查询与代发不写权限点。
            var permission = operation["x-qian-permission"]?.GetValue<string>();
            var expected = !path.StartsWith("/api/connections/admin/", StringComparison.Ordinal) ? null
                : method == "get" ? "qian.identity.server:connection:read" : "qian.identity.server:connection:manage";
            Assert.True(expected == permission, path + " " + method + " 的权限点不对：" + permission);
        }
        Assert.All(account.Operations(), operation => Assert.Null(operation.Operation["security"]));

        // 代发只写路径、方法、认人与 Kun 自己的错误：消息体不给 Schema，对方的答复（default）不描述内容。
        foreach (var method in new[] { "post", "get", "delete" })
        {
            var operation = gateway.Document["paths"]!["/api/connections/{connectorId}/mcp"]![method]!;
            Assert.Null(operation["responses"]!["default"]!["content"]);
            Assert.DoesNotContain(operation["responses"]!.AsObject(), response => response.Key[0] == '2');
        }
        var body = gateway.Document["paths"]!["/api/connections/{connectorId}/mcp"]!["post"]!["requestBody"]!["content"]!.AsObject();
        Assert.Equal("application/json", Assert.Single(body).Key);
        Assert.Empty(body["application/json"]!.AsObject());
        Assert.Contains("405 METHOD_NOT_ALLOWED", gateway.Document["paths"]!["/api/connections/{connectorId}/mcp"]!["description"]!.GetValue<string>(), StringComparison.Ordinal);

        // 第三方令牌与它在密钥库里的引用不出现在任何请求与响应里（ADR-025 取舍一）。
        foreach (var contract in new[] { account, gateway })
            Assert.DoesNotContain(contract.Document["components"]!["schemas"]!.AsObject().SelectMany(schema => PropertyNames(contract, schema.Value!)),
                name => name.Contains("token", StringComparison.OrdinalIgnoreCase) || name.Contains("secret", StringComparison.OrdinalIgnoreCase) || name.EndsWith("_ref", StringComparison.Ordinal));
    }

    [Fact]
    public void D25_12至D25_14落到契约上的三处_关掉即收回_地址不放行_计数按三种人分开()
    {
        var account = DirectoryAgentContract.Load(AccountPath);
        var gateway = DirectoryAgentContract.Load(GatewayPath);
        string Description(DirectoryAgentContract contract, string path, string method) => contract.Document["paths"]![path]![method]!["description"]!.GetValue<string>();
        string ResponseText(DirectoryAgentContract contract, string path, string method, string status) =>
            contract.Resolve(contract.Document["paths"]![path]![method]!["responses"]![status]!)["description"]!.GetValue<string>();

        // D25.12：关掉的答复带 revoking；收回进行中的连接是 disconnecting；每条收回记审计，原因 tenant_disabled。
        const string Toggle = "/api/connections/admin/connectors/{connectorId}";
        var state = gateway.Resolve(gateway.ResponseSchema(gateway.Document["paths"]![Toggle]!["put"]!.AsObject(), "200")!);
        Assert.Contains("revoking", state["required"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal(("integer", 0), (state["properties"]!["revoking"]!["type"]!.GetValue<string>(), state["properties"]!["revoking"]!["minimum"]!.GetValue<int>()));
        var answers = gateway.Document["paths"]![Toggle]!["put"]!["responses"]!["200"]!["content"]!["application/json"]!["examples"]!;
        Assert.Equal((0, 12), (answers["enabled"]!["value"]!["revoking"]!.GetValue<int>(), answers["disabled"]!["value"]!["revoking"]!.GetValue<int>()));
        Assert.Contains("disconnecting", gateway.Document["components"]!["schemas"]!["Grant"]!["properties"]!["status"]!["enum"]!.AsArray().Select(item => item!.GetValue<string>()));
        foreach (var word in new[] { "D25.12", "revoking", "tenant_disabled", "disconnecting" })
            Assert.Contains(word, Description(gateway, Toggle, "put"), StringComparison.Ordinal);

        // D25.13：地址不放行的错误码是协议类 502、不可重试，出现在发起、回调、读结果与代发里；断开与收回遇到时不去吊销、本地照删、结果是 failed。
        Assert.Equal((ErrorKind.Protocol, 502, false), (IdentityErrors.ConnectionAddressNotAllowed.Kind, IdentityErrors.ConnectionAddressNotAllowed.Status, IdentityErrors.ConnectionAddressNotAllowed.Retryable));
        const string Code = "CONNECTION_ADDRESS_NOT_ALLOWED";
        Assert.Contains(Code, ResponseText(account, "/api/identity/connections/{connectorId}/begin", "post", "502"), StringComparison.Ordinal);
        Assert.Contains(Code, Description(account, "/connect/grant/callback/{connectorId}", "get"), StringComparison.Ordinal);
        Assert.Contains(Code, account.Document["components"]!["schemas"]!["FlowError"]!["allOf"]![1]!["properties"]!["code"]!["enum"]!.AsArray().Select(item => item!.GetValue<string>()));
        foreach (var method in new[] { "post", "get", "delete" })
            Assert.Contains(Code, ResponseText(gateway, "/api/connections/{connectorId}/mcp", method, "502"), StringComparison.Ordinal);
        foreach (var text in new[] { Description(account, "/api/identity/connections/{connectorId}:disconnect", "post"), Description(gateway, "/api/connections/admin/grants/{grantId}:revoke", "post") })
            Assert.True(text.Contains("D25.13", StringComparison.Ordinal) && text.Contains("不去吊销", StringComparison.Ordinal) && text.Contains("failed", StringComparison.Ordinal), text);

        // D25.14：计数的查询只有两个，账号页的回本人的、经网关的回本租户按连接器的合计；两边的每一行都没有成员这一维。
        var usage = Sorted(Each(account, gateway).Where(item => item.Path.EndsWith("/usage", StringComparison.Ordinal)).Select(item => (item.Path, item.Method)));
        Assert.Equal([("/api/connections/admin/usage", "get"), ("/api/identity/connections/usage", "get")], usage);
        Assert.Equal(["connector_id", "date", "refused", "requests", "upstream_errors"],
            gateway.Document["components"]!["schemas"]!["UsageDay"]!["properties"]!.AsObject().Select(property => property.Key).Order(StringComparer.Ordinal));
        foreach (var (contract, path) in new[] { (account, "/api/identity/connections/usage"), (gateway, "/api/connections/admin/usage") })
        {
            var operation = contract.Document["paths"]![path]!["get"]!.AsObject();
            Assert.DoesNotContain(PropertyNames(contract, contract.ResponseSchema(operation, "200")!), name => name.Contains("member", StringComparison.Ordinal) || name.Contains("person", StringComparison.Ordinal));
            Assert.All(ParametersOf(contract, path, operation), parameter => Assert.Contains(parameter["name"]!.GetValue<string>(), UsageParameters));
            Assert.Contains("D25.14", Description(contract, path, "get"), StringComparison.Ordinal);
        }
        // 平台运营这一步不看：两份契约的路径都不在网关缺省路由表里运营受众（qian-operations）的路由下，经网关的都落在平台受众的路由上。
        using var routes = JsonDocument.Parse(File.ReadAllText(Path.Combine(DirectoryAgentContract.Root, "hosts/Kun.Gateway.Host/appsettings.json")));
        var table = routes.RootElement.GetProperty("Gateway").GetProperty("Routes").EnumerateArray()
            .Select(route => (Prefix: route.GetProperty("Path").GetString()!.Replace("{**rest}", "", StringComparison.Ordinal), Cluster: route.GetProperty("Cluster").GetString()!))
            .OrderByDescending(route => route.Prefix.Length).ToArray();
        Assert.Contains(table, route => route.Cluster == "qian-operations");
        foreach (var (_, path, method, _) in Each(account, gateway))
        {
            if (!path.StartsWith("/api/", StringComparison.Ordinal)) continue;
            var matched = table.First(route => path.StartsWith(route.Prefix, StringComparison.OrdinalIgnoreCase));
            Assert.True(matched.Cluster == "qian-platform", method + " " + path + " 落到了 " + matched.Cluster);
        }
    }

    [GeneratedRegex(@"\{(\w+)(:[^}]+)?\}")]
    private static partial Regex RouteParameter();

    [Fact]
    public async Task S1_IDP_049实际映射的端点与两份契约的路径方法权限点及清单角色一致()
    {
        var account = DirectoryAgentContract.Load(AccountPath);
        var gateway = DirectoryAgentContract.Load(GatewayPath);

        // 账号页一组（除 S1-IDP-050 的 /usage 外的 5 个端点）。
        var accountApp = WebApplication.CreateSlimBuilder().Build();
        await using (accountApp)
        {
            IdentityConnectionEndpoints.Map(accountApp);
            var actualAccount = Sorted(((IEndpointRouteBuilder)accountApp).DataSources
                .SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
                .SelectMany(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods
                    .Select(method => (RouteParameter().Replace(endpoint.RoutePattern.RawText!, "{$1}"), method.ToLowerInvariant()))));
            var expectedAccount = Sorted(account.Operations()
                .Where(op => !op.Path.EndsWith("/usage", StringComparison.Ordinal))
                .Select(op => (op.Path, op.Method)));
            Assert.Equal(expectedAccount, actualAccount);
        }

        // 经网关一组（除 S1-IDP-050 的 /usage 与 /mcp 外的 5 个端点），连同权限点逐一核对。
        var recordedPermissions = new List<(string Route, string Permission)>();
        var gatewayApp = WebApplication.CreateSlimBuilder().Build();
        await using (gatewayApp)
        {
            gatewayApp.MapKunConnections((route, permission) => route.WithMetadata(new RecordedPermission(permission)));
            var endpoints = ((IEndpointRouteBuilder)gatewayApp).DataSources
                .SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().ToArray();
            var actualGateway = Sorted(endpoints
                .SelectMany(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods
                    .Select(method => (RouteParameter().Replace(endpoint.RoutePattern.RawText!, "{$1}"), method.ToLowerInvariant()))));
            var expectedGateway = Sorted(gateway.Operations()
                .Where(op => !op.Path.EndsWith("/usage", StringComparison.Ordinal) && !op.Path.EndsWith("/mcp", StringComparison.Ordinal))
                .Select(op => (op.Path, op.Method)));
            Assert.Equal(expectedGateway, actualGateway);

            foreach (var endpoint in endpoints)
            {
                var path = RouteParameter().Replace(endpoint.RoutePattern.RawText!, "{$1}");
                var method = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Single().ToLowerInvariant();
                var expectedPermission = gateway.Document["paths"]![path]![method]!["x-qian-permission"]?.GetValue<string>();
                var actualPermission = endpoint.Metadata.GetMetadata<RecordedPermission>()?.Permission;
                Assert.Equal(expectedPermission, actualPermission);
                if (actualPermission is not null) recordedPermissions.Add((path, actualPermission));
            }
            Assert.Equal(4, recordedPermissions.Count);
        }

        // 清单与角色授予：connection:read（low）与 connection:manage（high）在清单里声明，并授给 tenant.owner 与 tenant.admin。
        using var permissionsDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(DirectoryAgentContract.Root, "plugins/qian.identity.server/metadata/permissions.json")));
        var connPerms = permissionsDoc.RootElement.EnumerateArray()
            .Where(item => item.GetProperty("resource").GetString() == "connection")
            .ToDictionary(item => item.GetProperty("actions")[0].GetString()!, item => item.GetProperty("risk").GetProperty(item.GetProperty("actions")[0].GetString()!).GetString()!);
        Assert.Equal("low", connPerms["read"]);
        Assert.Equal("high", connPerms["manage"]);

        using var rolesDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(DirectoryAgentContract.Root, "plugins/qian.identity.server/metadata/roles.json")));
        var roles = rolesDoc.RootElement.EnumerateArray().ToDictionary(
            item => item.GetProperty("role").GetString()!,
            item => item.GetProperty("grant").EnumerateArray().Select(g => g.GetString()!).ToHashSet(StringComparer.Ordinal));
        foreach (var role in new[] { "tenant.owner", "tenant.admin" })
        {
            Assert.Contains(ConnectionGatewayEndpoints.ReadPermission, roles[role]);
            Assert.Contains(ConnectionGatewayEndpoints.ManagePermission, roles[role]);
        }
    }

    private sealed record RecordedPermission(string Permission);

    internal static readonly ErrorCode[] ConnectionCodes =
    [
        IdentityErrors.ConnectionNotEnabled, IdentityErrors.ConnectionRequired, IdentityErrors.ConnectionReauthRequired, IdentityErrors.ConnectionScopeInsufficient,
        IdentityErrors.ConnectionFlowStateInvalid, IdentityErrors.ConnectionDenied, IdentityErrors.ConnectionAddressNotAllowed
    ];

    // 示例里的 ErrorDetail：问题类型、标题、状态、文案都要与错误码目录渲染的一致（中文），字段错误的码同样要已登记。
    private static void AssertCatalogText(ErrorCatalog catalog, JsonObject detail, string where)
    {
        var code = detail["code"]!.GetValue<string>();
        Assert.True(catalog.TryGet(code, out var known), where + " 用了没登记的错误码 " + code);
        Assert.Equal(known!.Type, detail["type"]!.GetValue<string>());
        Assert.Equal(known.Status, detail["status"]!.GetValue<int>());
        Assert.Equal(known.GetTitle(Chinese), detail["title"]!.GetValue<string>());
        Assert.Equal(known.FormatMessage(Chinese), detail["message"]!.GetValue<string>());
        if (detail["detail"] is { } text) Assert.Equal(known.FormatMessage(Chinese), text.GetValue<string>());
        foreach (var field in detail["errors"]?.AsArray() ?? [])
        {
            Assert.True(catalog.TryGet(field!["code"]!.GetValue<string>(), out var fieldCode) && fieldCode.Kind == ErrorKind.Field, where + " 的字段错误码没登记");
            Assert.Equal(fieldCode!.FormatMessage(Chinese), field["message"]!.GetValue<string>());
        }
    }

    // 示例值本身是 ErrorDetail（problem+json 的示例），或里面带一个（读连接结果的 error）。
    private static IEnumerable<JsonObject> ErrorDetails(JsonNode value)
    {
        if (value is not JsonObject item) yield break;
        if (item["type"] is JsonValue && item["trace_id"] is JsonValue) yield return item;
        if (item["error"] is JsonObject nested) yield return nested;
    }

    // Schema 里出现的全部属性名，跟着本文档内的引用展开（外部的 ErrorDetail 不展开）。
    private static HashSet<string> PropertyNames(DirectoryAgentContract contract, JsonNode schema)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject item when item["$ref"]?.GetValue<string>() is { } reference:
                    if (reference.StartsWith("#/", StringComparison.Ordinal) && seen.Add(reference)) Walk(contract.Resolve(item));
                    break;
                case JsonObject item:
                    if (item["properties"] is JsonObject properties)
                        foreach (var (name, property) in properties) { names.Add(name); Walk(property); }
                    foreach (var keyword in new[] { "items", "not", "if", "then", "else" }) Walk(item[keyword]);
                    foreach (var keyword in new[] { "allOf", "anyOf", "oneOf" })
                        foreach (var element in item[keyword]?.AsArray() ?? []) Walk(element);
                    break;
            }
        }
        Walk(schema);
        return names;
    }
}
