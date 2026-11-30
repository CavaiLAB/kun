using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Json.Schema;
using Kun.Audit;
using Kun.Authorization.Rbac;
using Kun.Capabilities;
using Kun.Core.MultiTenancy;
using Kun.EntityFrameworkCore;
using Kun.Plugin.Sdk;
using Kun.Registry;
using Kun.Runtime;
using Kun.Surfaces;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Platform.AcceptanceTests;

public sealed partial class CatalogContractTests(PostgresFixture postgres) : CrmHostFixture(postgres), IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task 目录别名与真实调用共享授权_生成条目满足冻结契约_无权限与缺scope均无能力()
    {
        await using var host = await Start(capabilities: true);
        using var anonymous = await host.Client.GetAsync("/api/capabilities", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var response = await CatalogRequest(host, A, "/api/capabilities");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var catalog = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("private", catalog.GetProperty("cacheScope").GetString());
        Assert.True(catalog.GetProperty("ttlMs").GetInt32() > 0);
        Assert.True(response.Headers.CacheControl!.Private);
        var items = catalog.GetProperty("items").EnumerateArray().ToArray(); Assert.Equal(3, items.Length);
        var schema = JsonSchema.FromText(File.ReadAllText(Path.Combine(RepositoryRoot(), "contracts/v0/capability-entry.schema.json")));
        foreach (var entry in items)
        {
            var check = schema.Evaluate(entry, new EvaluationOptions { OutputFormat = OutputFormat.List });
            Assert.True(check.IsValid, JsonSerializer.Serialize(check));
            Assert.False(entry.TryGetProperty("binding", out _)); Assert.False(entry.TryGetProperty("config", out _));
        }
        var created = Assert.Single(items, item => item.GetProperty("id").GetString() == CreateId);
        Assert.True(created.GetProperty("inputSchema").GetProperty("properties").GetProperty("name").GetProperty("sensitive").GetBoolean());
        using var alias = await CatalogRequest(host, A, "/api/kernel/capabilities");
        Assert.True(alias.Headers.Contains("Deprecation"));
        Assert.True(JsonElement.DeepEquals(catalog, await alias.Content.ReadFromJsonAsync<JsonElement>(Ct)));
        using var denied = await CatalogRequest(host, B, "/api/capabilities");
        var deniedCatalog = await denied.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.DoesNotContain(deniedCatalog.GetProperty("items").EnumerateArray(), item => item.GetProperty("id").GetString() == CreateId);
        using var missingScope = await CatalogRequest(host, A, "/api/capabilities", "crm.read");
        var scopeCatalog = await missingScope.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.DoesNotContain(scopeCatalog.GetProperty("items").EnumerateArray(), item => item.GetProperty("id").GetString() == CreateId);
        using var filtered = await CatalogRequest(host, A, "/api/capabilities?kind=command&q=create");
        Assert.Single((await filtered.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items").EnumerateArray());
        using var invoked = await Invoke(host, A);
        Assert.True(invoked.StatusCode == HttpStatusCode.OK, host.FailureEvidence + await invoked.Content.ReadAsStringAsync(Ct));
        var customer = (await invoked.Content.ReadFromJsonAsync<CustomerItem>(Ct))!;
        Assert.Equal(A, customer.TenantId);
        using (host.App.Services.GetRequiredService<ITenantContext>().BeginScope(Guid.ParseExact(A, "D")))
        {
            await using var session = await host.App.Services.GetRequiredService<IDataService>().OpenAsync<CrmDbContext>(Ct);
            Assert.Equal(customer.Id, Assert.Single(await session.Context.Customers.ToListAsync(Ct)).Id);
            Assert.Single(await session.Context.OutboxMessages.ToListAsync(Ct));
            Assert.Equal(new AuditChainVerification(true, 1, null, null), await host.App.Services.GetRequiredService<CrmCommandRuntime>().Source().Audit().VerifyAsync(Ct));
        }
        using var forbidden = await Invoke(host, B); Assert.Equal(HttpStatusCode.NotFound, forbidden.StatusCode);
    }

    [Fact]
    public async Task 真实权限与租户restrict在目录提示执行三处一致_屏蔽后无写入_卸载不残留()
    {
        await using var host = await Start(capabilities: true);
        using var initial = await CatalogRequest(host, A, "/api/acceptance/prompt");
        Assert.Contains(CreateId, await initial.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        using var unauthorized = await CatalogRequest(host, B, "/api/acceptance/prompt");
        Assert.DoesNotContain(CreateId, await unauthorized.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        var loader = host.App.Services.GetRequiredService<CrmCommandRuntime>().Loader;
        using (loader.GetContext("data", ScopeKey.Global).Restrict(new ScopeKey("tenant", A), registration => registration.Key != CapabilityBindingRegistration.Key))
        {
            await AssertAbsent(host, A);
            using var other = await CatalogRequest(host, B, "/api/capabilities");
            Assert.NotEmpty((await other.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items").EnumerateArray());
        }
        using var restored = await CatalogRequest(host, A, "/api/capabilities");
        Assert.Equal(3, (await restored.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items").GetArrayLength());
        await loader.UnmountAsync("crm", ScopeKey.Global, Ct);
        await AssertAbsent(host, A);
        using var scope = host.App.Services.GetRequiredService<ITenantContext>().BeginScope(Guid.ParseExact(A, "D"));
        await using var session = await host.App.Services.GetRequiredService<IDataService>().OpenAsync<CrmDbContext>(Ct);
        Assert.Empty(await session.Context.Customers.ToListAsync(Ct)); Assert.Empty(await session.Context.OutboxMessages.ToListAsync(Ct));
    }

    [Fact]
    public async Task 真库scope禁用_撤权_租户冻结即时在三处拒绝且恢复后可见()
    {
        await using var host = await Start(capabilities: true);
        var tenant = host.App.Services.GetRequiredService<ITenantContext>();
        var data = host.App.Services.GetRequiredService<IDataService>();
        var patches = new PostgresPatchRepository(data, tenant, new SurfaceValidator());
        using (tenant.BeginScope(Guid.ParseExact(A, "D")))
            await patches.PutAsync(new ScopeKey("tenant", A), "crm", JsonSerializer.SerializeToElement(new { id = "crm", disabled = true }), 0, "acceptance", Ct);
        await AssertAbsent(host, A);
        using var other = await CatalogRequest(host, B, "/api/capabilities");
        Assert.NotEmpty((await other.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items").EnumerateArray());
        using (tenant.BeginScope(Guid.ParseExact(A, "D"))) await patches.RemoveAsync(new ScopeKey("tenant", A), "crm", 1, "acceptance", Ct);
        using (tenant.BeginScope(Guid.ParseExact(A, "D")))
        {
            await using var session = await data.OpenAsync<AuthzDbContext>(Ct);
            await session.Context.RoleAssignments.Where(row => row.SubjectType == "service" && row.SubjectId == Writer).ExecuteDeleteAsync(Ct);
        }
        await AssertAbsent(host, A);
        using (tenant.BeginScope(Guid.ParseExact(A, "D"))) await new PostgresTenantRoleStore(data, tenant).AssignAsync("tenant.owner", "service", Writer, "acceptance", Ct);
        await Admin($"UPDATE plugin_qian_tenancy.tenants SET status = 'suspended' WHERE id = '{A}'::uuid;");
        await AssertAbsent(host, A);
        await Admin($"UPDATE plugin_qian_tenancy.tenants SET status = 'active' WHERE id = '{A}'::uuid;");
        using var restored = await CatalogRequest(host, A, "/api/capabilities");
        Assert.Equal(3, (await restored.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items").GetArrayLength());
        using (tenant.BeginScope(Guid.ParseExact(A, "D")))
        {
            await using var session = await data.OpenAsync<CrmDbContext>(Ct);
            Assert.Empty(await session.Context.Customers.ToListAsync(Ct)); Assert.Empty(await session.Context.OutboxMessages.ToListAsync(Ct));
        }
    }

    [Fact]
    public async Task 认证OpenAPI只包含可调用绑定_请求响应Schema对应真实执行_隐藏后移除()
    {
        await using var host = await Start(capabilities: true);
        using var anonymous = await host.Client.GetAsync("/api/capabilities/openapi.json", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var response = await CatalogRequest(host, A, "/api/capabilities/openapi.json");
        Assert.True(response.StatusCode == HttpStatusCode.OK, host.FailureEvidence);
        var api = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("3.1.1", api.GetProperty("openapi").GetString());
        using var alias = await CatalogRequest(host, A, "/api/kernel/capabilities/openapi.json");
        Assert.True(alias.Headers.Contains("Deprecation"));
        Assert.True(JsonElement.DeepEquals(api, await alias.Content.ReadFromJsonAsync<JsonElement>(Ct)));
        var parsed = Microsoft.OpenApi.OpenApiDocument.Parse(api.GetRawText(), "json");
        Assert.NotNull(parsed.Document); Assert.Empty(parsed.Diagnostic!.Errors);
        var paths = api.GetProperty("paths"); Assert.Equal(13, paths.EnumerateObject().Count());
        Assert.True(paths.GetProperty("/api/capabilities/navigation").TryGetProperty("get", out _));
        Assert.True(paths.GetProperty("/api/capabilities/shell").TryGetProperty("get", out _));
        Assert.True(paths.GetProperty("/api/customers").TryGetProperty("post", out _));
        Assert.True(paths.GetProperty("/api/customers").TryGetProperty("get", out _));
        Assert.True(paths.GetProperty("/api/customers/{id}").TryGetProperty("get", out _));
        var businessSchemas = ReferencedBusinessSchemas(api);
        Assert.NotEmpty(businessSchemas);
        var operation = paths.GetProperty("/api/capabilities/" + CreateId + "/invoke").GetProperty("post");
        Assert.Equal(CreateId, operation.GetProperty("x-qian-capability").GetString());
        var reference = operation.GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString()!;
        var input = api.GetProperty("components").GetProperty("schemas").GetProperty(reference.Split('/')[^1]);
        using var accepted = await Invoke(host, A);
        Assert.True(accepted.StatusCode == HttpStatusCode.OK, host.FailureEvidence);
        var actualRequest = JsonSerializer.SerializeToElement(new CreateCustomerCommand(Guid.CreateVersion7(), "schema proof"), CrmCommandJson.Default.CreateCustomerCommand);
        Assert.True(JsonSchema.FromText(input.GetRawText()).Evaluate(actualRequest).IsValid);
        var outputReference = operation.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString()!;
        var output = api.GetProperty("components").GetProperty("schemas").GetProperty(outputReference.Split('/')[^1]);
        Assert.True(JsonSchema.FromText(output.GetRawText()).Evaluate(await accepted.Content.ReadFromJsonAsync<JsonElement>(Ct)).IsValid);
        using var denied = await CatalogRequest(host, B, "/api/capabilities/openapi.json");
        var deniedDocument = await denied.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.False(deniedDocument.GetProperty("paths").TryGetProperty("/api/capabilities/" + CreateId + "/invoke", out _));
        Assert.False(deniedDocument.GetProperty("paths").GetProperty("/api/customers").TryGetProperty("post", out _));
        Assert.True(deniedDocument.GetProperty("paths").GetProperty("/api/customers").TryGetProperty("get", out _));
        var runtime = host.App.Services.GetRequiredService<CrmCommandRuntime>().Loader;
        using (runtime.GetContext("data", ScopeKey.Global).Restrict(new ScopeKey("tenant", A), registration => registration.Key != CapabilityBindingRegistration.Key))
        {
            using var hidden = await CatalogRequest(host, A, "/api/capabilities/openapi.json");
            var empty = await hidden.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.DoesNotContain(empty.GetProperty("paths").EnumerateObject(), item => item.Name.StartsWith("/api/customers", StringComparison.Ordinal) || item.Name.Contains("/qian.sample.crm/", StringComparison.Ordinal));
            foreach (var schemaName in businessSchemas) Assert.False(empty.GetProperty("components").GetProperty("schemas").TryGetProperty(schemaName, out _));
            using var directRest = await host.Get(A, "/api/customers"); Assert.Equal(HttpStatusCode.NotFound, directRest.StatusCode);
        }
        await runtime.UnmountAsync("crm", ScopeKey.Global, Ct);
        using var unmounted = await CatalogRequest(host, A, "/api/capabilities/openapi.json");
        Assert.DoesNotContain((await unmounted.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("paths").EnumerateObject(), item => item.Name.StartsWith("/api/customers", StringComparison.Ordinal) || item.Name.Contains("/qian.sample.crm/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 真实契约检查先于业务Apply_不兼容组件挂载失败且兼容修订能实际执行()
    {
        await using var host = await Start(capabilities: true);
        var runtime = host.App.Services.GetRequiredService<CrmCommandRuntime>().Loader;
        var repository = runtime.GetContext("capabilities", ScopeKey.Global).Contracts();
        Assert.Equal(2, repository.GetContracts("qian.sample.crm", "0.9.0").Count);
        Assert.Equal(2, repository.GetContracts("qian.sample.crm", "1.0.0").Count);
        Assert.Equal(2, repository.GetContracts("qian.sample.crm", "1.1.0").Count);
        var entry = runtime.DumpConfig().Single(item => item.Id == "crm");
        await runtime.UnmountAsync("crm", ScopeKey.Global, Ct);
        await runtime.MountAsync([new PluginDefinition(entry with { Version = "1.1.0" },
            OpenApiContractPlugin.FromRepository(new CrmPlugin(), repository, "qian.sample.crm", "0.9.0", "1.1.0", "qian.sample.crm.api/v1"),
            [CrmDefinition.Key])], Ct);
        Assert.Equal(PluginState.Failed, runtime.GetState("crm", ScopeKey.Global));
        var failure = Assert.IsType<Kun.Errors.ErrorException>(runtime.GetFailure("crm", ScopeKey.Global));
        Assert.Equal("PRECONDITION_FAILED", failure.Error.Code.Code);
        await AssertAbsent(host, A);
        await runtime.UnmountAsync("crm", ScopeKey.Global, Ct);
        await runtime.MountAsync([new PluginDefinition(entry,
            OpenApiContractPlugin.FromRepository(new CrmPlugin(), repository, "qian.sample.crm", "0.9.0", "1.0.0", "qian.sample.crm.api/v1"),
            [CrmDefinition.Key])], Ct);
        Assert.True(runtime.GetState("crm", ScopeKey.Global) == PluginState.Ready, runtime.GetFailure("crm", ScopeKey.Global)?.ToString());
        using var created = await Invoke(host, A);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
    }

    [Fact]
    public async Task 输入Schema不合格的能力在登记阶段被拒绝_组件挂载失败_目录与执行入口都没有该能力_修复后恢复()
    {
        await using var host = await Start(capabilities: true);
        var runtime = host.App.Services.GetRequiredService<CrmCommandRuntime>().Loader;
        var entry = runtime.DumpConfig().Single(item => item.Id == "crm");
        await runtime.UnmountAsync("crm", ScopeKey.Global, Ct);
        await runtime.MountAsync([new PluginDefinition(entry, new TenantFieldProbePlugin(new CrmPlugin()), [CrmDefinition.Key])], Ct);
        // 平台宿主登记了契约检查：ProvideCapability 生成条目时即拒绝，异常带组件、能力短名、条目内位置与原因码。
        Assert.Equal(PluginState.Failed, runtime.GetState("crm", ScopeKey.Global));
        var failure = Assert.IsType<CapabilityContractException>(runtime.GetFailure("crm", ScopeKey.Global));
        Assert.Equal(("qian.sample.crm", "customer.tenant-probe", TenantProbeQuery.Id + "#/inputSchema/properties/tenantId", "tenant-field"),
            (failure.ComponentId, failure.Name, failure.Location, failure.Rule));
        Assert.Equal("INPUT_INVALID", failure.Data["reasonCode"]);
        // 组件 Apply 失败，已登记的能力随作用域一起撤销；目录、提示与执行入口都没有该能力，执行入口是 404 而不是 500。
        Assert.DoesNotContain(runtime.GetContext("capabilities", ScopeKey.Global).Scoped(new ScopeKey("tenant", A)).List(CapabilityBindingRegistration.Key),
            item => item.Name == TenantProbeQuery.Id);
        await AssertAbsent(host, A);
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/capabilities/" + TenantProbeQuery.Id + "/invoke") { Content = new StringContent("""{"tenantId":"x","take":1}""", Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.Token(A, "crm.read crm.write"));
        using (var probe = await host.Send(request)) Assert.Equal(HttpStatusCode.NotFound, probe.StatusCode);
        await runtime.UnmountAsync("crm", ScopeKey.Global, Ct);
        await runtime.MountAsync([new PluginDefinition(entry, new CrmPlugin(), [CrmDefinition.Key])], Ct);
        Assert.True(runtime.GetState("crm", ScopeKey.Global) == PluginState.Ready, runtime.GetFailure("crm", ScopeKey.Global)?.ToString());
        using var created = await Invoke(host, A);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
    }

    [Fact]
    public async Task 完整HTTP制品独立于调用者权限_原生路由删除在挂载前被拒绝()
    {
        await using var host = await Start(capabilities: true);
        using var limited = await CatalogRequest(host, B, "/api/capabilities/openapi.json");
        Assert.False((await limited.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("paths").GetProperty("/api/customers").TryGetProperty("post", out _));
        var runtime = host.App.Services.GetRequiredService<CrmCommandRuntime>().Loader;
        var repository = runtime.GetContext("capabilities", ScopeKey.Global).Contracts();
        var baseline = repository.Find("qian.sample.crm", "0.9.0", "qian.sample.crm.http/v1"); Assert.NotNull(baseline);
        using var full = JsonDocument.Parse(baseline.ReadContent());
        Assert.True(full.RootElement.GetProperty("paths").GetProperty("/api/customers").TryGetProperty("post", out _));
        Assert.True((await repository.CheckOpenApiAsync("qian.sample.crm", "0.9.0", "1.0.0", "qian.sample.crm.http/v1", Ct)).IsCompatible);
        Assert.False((await repository.CheckOpenApiAsync("qian.sample.crm", "0.9.0", "1.1.0", "qian.sample.crm.http/v1", Ct)).IsCompatible);
        var entry = runtime.DumpConfig().Single(item => item.Id == "crm");
        await runtime.UnmountAsync("crm", ScopeKey.Global, Ct);
        await runtime.MountAsync([new PluginDefinition(entry with { Version = "1.1.0" },
            OpenApiContractPlugin.FromRepository(new CrmPlugin(), repository, "qian.sample.crm", "0.9.0", "1.1.0", "qian.sample.crm.http/v1"), [CrmDefinition.Key])], Ct);
        Assert.Equal(PluginState.Failed, runtime.GetState("crm", ScopeKey.Global));
        using var rejected = await host.Post(A, new CreateCustomerCommand(Guid.CreateVersion7(), "must not exist"));
        Assert.Equal(HttpStatusCode.NotFound, rejected.StatusCode);
    }
}
