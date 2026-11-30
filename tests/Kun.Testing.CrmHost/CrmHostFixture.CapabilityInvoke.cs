using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Kun.Audit;
using Kun.Authorization;
using Kun.Capabilities;
using Kun.Core.MultiTenancy;
using Kun.EntityFrameworkCore;
using Kun.Plugin.Sdk;
using Kun.Runtime;
using Kun.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    private protected const string ListId = "qian.sample.crm/customer.list";
    private protected const string GetId = "qian.sample.crm/customer.get";
    private protected const string AgentId = "crm-agent-preview";
    private protected const string Deprecation = "@1791331200";
    private protected static readonly Lazy<(JsonSchema Catalog, JsonSchema Error)> ContractSchemas = new(LoadContractSchemas);

    // 登记次序前提（S1-KUN-017）：给定数据上下文先于 AddKunSecurity 登记，框架当前主体端口仍解析为 JwtCurrentUser 而不是匿名兜底。
    private protected static void AssertDataComponentsFirst(RunningApp host, IServiceCollection services, Type context)
    {
        var registrations = services.ToList();
        var data = registrations.FindIndex(service => service.ServiceType == context);
        var security = registrations.FindIndex(service => service.ServiceType == typeof(Kun.Core.Security.ICurrentUser) && service.ImplementationType == typeof(Kun.Security.Security.JwtCurrentUser));
        Assert.True(data >= 0 && data < security, $"{context.Name} 应先于 AddKunSecurity 登记（{data} / {security}）。");
        using var scope = host.App.Services.CreateScope();
        Assert.IsType<Kun.Security.Security.JwtCurrentUser>(scope.ServiceProvider.GetRequiredService<Kun.Core.Security.ICurrentUser>());
    }
}

public abstract partial class CrmHostFixture
{
    private protected static void AssertEntry(JsonElement entry, string kind, string sideEffect, bool idempotent, string scope)
    {
        Assert.Equal(kind, entry.GetProperty("kind").GetString());
        Assert.Equal(sideEffect, entry.GetProperty("sideEffect").GetString());
        Assert.Equal("allow", entry.GetProperty("policyHint").GetString());
        Assert.Equal(idempotent, entry.GetProperty("idempotent").GetBoolean());
        Assert.Equal([scope], entry.GetProperty("requiredScopes").EnumerateArray().Select(item => item.GetString()!));
        // 三个 CRM 能力的响应都含客户名称（个人信息）。
        Assert.Equal("pii", entry.GetProperty("dataClassification").GetString());
        Assert.Equal("low", entry.GetProperty("costTier").GetString());
        Assert.True(entry.GetProperty("agent").GetProperty("expose").GetBoolean());
        Assert.False(entry.GetProperty("agent").GetProperty("requiresConfirmation").GetBoolean());
    }

    private protected static async Task<long> BusinessCount(RunningApp host, string? tenant)
    {
        // 独立连接池，会话变量不会回到应用的连接池。
        var probe = new NpgsqlConnectionStringBuilder(host.BusinessConnection) { ApplicationName = "qian-rls-probe", Pooling = false }.ConnectionString;
        await using var connection = new NpgsqlConnection(probe); await connection.OpenAsync(Ct);
        if (tenant is not null)
        {
            await using var set = new NpgsqlCommand("SELECT set_config('app.current_tenant_id', @tenant, false)", connection);
            set.Parameters.AddWithValue("tenant", tenant); await set.ExecuteScalarAsync(Ct);
        }
        await using var count = new NpgsqlCommand($"SELECT count(*) FROM {CapabilitiesDbContext.Schema}.invoke_receipts", connection);
        return (long)(await count.ExecuteScalarAsync(Ct))!;
    }

    private protected async Task<List<object[]>> AdminRows(string sql)
    {
        await using var connection = new NpgsqlConnection(postgres.ConnectionString); await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection); await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<object[]>();
        while (await reader.ReadAsync(Ct)) { var row = new object[reader.FieldCount]; reader.GetValues(row); rows.Add(row); }
        return rows;
    }

    // audit 为业务 / 命令审计条目数；decisions 为链上允许出现的决策日志（actorType, actorId, result），每条决策日志都必须匹配其中一项。
    private protected static async Task AssertWrites(RunningApp host, string tenantId, int customers, int audit, (string Kind, string Id, string Result)[]? decisions = null)
    {
        using (host.App.Services.GetRequiredService<ITenantContext>().BeginScope(Guid.ParseExact(tenantId, "D")))
        {
            await using var session = await host.App.Services.GetRequiredService<IDataService>().OpenAsync<CrmDbContext>(Ct);
            Assert.Equal(customers, await session.Context.Customers.CountAsync(Ct));
            Assert.Equal(customers, await session.Context.OutboxMessages.CountAsync(Ct));
            var trail = host.App.Services.GetRequiredService<CrmCommandRuntime>().Source().Audit();
            var records = (await trail.ReadAsync(0, 100, cancellationToken: Ct)).Select(entry => entry.Record).ToArray();
            var logged = records.Where(record => record.CapabilityId == Kun.Authorization.Rbac.Abstractions.AuthzEnforcement.DecisionCapabilityId).ToArray();
            Assert.Equal(audit, records.Length - logged.Length);
            Assert.All(logged, record => Assert.Contains((record.ActorType, record.ActorId, record.Result), decisions ?? []));
            if (decisions is null) Assert.Empty(logged);
            Assert.Equal(new AuditChainVerification(true, records.Length, null, null), await trail.VerifyAsync(Ct));
        }
    }

    private protected static async Task AssertAgentNotFound(RunningApp host, string id)
    {
        using var hidden = await AgentRequest(host, HttpMethod.Post, "/api/capabilities/" + id + "/invoke", "{\"skip\":0,\"take\":10}");
        using var unknown = await AgentRequest(host, HttpMethod.Post, "/api/capabilities/qian.sample.crm/customer.unknown/invoke", "{\"skip\":0,\"take\":10}");
        await ErrorDetail(hidden, HttpStatusCode.NotFound, "NOT_FOUND");
        Assert.True(JsonNode.DeepEquals(Normalize(await hidden.Content.ReadAsStringAsync(Ct)), Normalize(await unknown.Content.ReadAsStringAsync(Ct))), id);
    }

    private protected static Task<HttpResponseMessage> AgentRequest(RunningApp host, HttpMethod method, string path, string? body = null, string kind = "agent", object? actor = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.Token(A, "crm.read crm.write", AgentId, kind, actor));
        return host.Send(request);
    }

    private protected static Task<HttpResponseMessage> InvokeRaw(RunningApp host, string tenant, string id, string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/capabilities/" + id + "/invoke") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.Token(tenant, "crm.read crm.write"));
        return host.Send(request);
    }

    private protected static Principal DirectPrincipal(DelegationActor? actor, long? identityRevision = null) => new()
    {
        Issuer = Issuer,
        Audience = [Audience],
        Subject = Writer,
        Kind = PrincipalKind.Service,
        TenantId = A,
        Roles = [],
        Scope = "crm.read crm.write",
        SessionId = Guid.CreateVersion7().ToString(),
        TokenId = Guid.CreateVersion7().ToString(),
        IssuedAt = 1,
        NotBefore = 1,
        ExpiresAt = long.MaxValue,
        Actor = actor,
        IdentityRevision = identityRevision
    };

    // 不经 HTTP 的已验证主体快照：直接交给 CapabilityService，观察端口自身的判定。
    private protected sealed class DirectUser(Principal principal) : Kun.Identity.Abstractions.ICurrentUser
    {
        public Principal? Principal { get; } = principal;
        public string? UserId => Principal?.Subject;
        public IReadOnlyList<string> Roles => Principal?.Roles ?? [];
        public bool IsAuthenticated => true;
    }

    private protected static Task<HttpResponseMessage> InvokeProbe(RunningApp host, string id, string body, Guid key) => InvokeProbe(host, id, body, key.ToString());

    private protected static Task<HttpResponseMessage> InvokeProbe(RunningApp host, string id, string body, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/capabilities/" + id + "/invoke") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.Token(A, "crm.read crm.write"));
        Assert.True(request.Headers.TryAddWithoutValidation("Idempotency-Key", key));
        return host.Send(request);
    }

    // 回执探针的输入与 customer.create 同形；每次生成新的业务幂等键。
    private protected static string ProbeInput(string name) => JsonSerializer.Serialize(new CreateCustomerCommand(Guid.CreateVersion7(), name), JsonSerializerOptions.Web);

    private protected static Task<HttpResponseMessage> InvokeKeyed(RunningApp host, string tenant, CreateCustomerCommand command, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/capabilities/" + CreateId + "/invoke") { Content = JsonContent.Create(command) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.Token(tenant, "crm.read crm.write"));
        Assert.True(request.Headers.TryAddWithoutValidation("Idempotency-Key", key));
        return host.Send(request);
    }

    private protected static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)); return document.RootElement.Clone();
    }

    // 错误体：problem+json、符合冻结的 error-detail Schema 与 contracts/v0 第 3.5 节的语义规则。
    private protected static async Task<JsonElement> ErrorDetail(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == status, text);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(text); var body = document.RootElement.Clone();
        AssertValid(ContractSchemas.Value.Error, body);
        Assert.Equal(code, body.GetProperty("code").GetString());
        Assert.Equal((int)status, body.GetProperty("status").GetInt32());
        Assert.EndsWith("/" + code, body.GetProperty("type").GetString(), StringComparison.Ordinal);
        if (body.TryGetProperty("errors", out var errors)) Assert.Equal(errors[0].GetProperty("pointer").GetString(), body.GetProperty("pointer").GetString());
        return body;
    }

    private protected static (string Code, string Pointer)[] Fields(JsonElement error) => error.GetProperty("errors").EnumerateArray()
        .Select(item => (item.GetProperty("code").GetString()!, item.GetProperty("pointer").GetString()!)).ToArray();

    private protected static void AssertValid(JsonSchema schema, JsonElement instance)
    {
        var result = schema.Evaluate(instance, new EvaluationOptions { OutputFormat = OutputFormat.List });
        Assert.True(result.IsValid, JsonSerializer.Serialize(result));
    }

    private protected static (JsonSchema, JsonSchema) LoadContractSchemas()
    {
        var options = new BuildOptions { SchemaRegistry = new SchemaRegistry() };
        string Read(string name) => File.ReadAllText(Path.Combine(RepositoryRoot(), "contracts/v0", name + ".schema.json"));
        JsonSchema.FromText(Read("capability-entry"), options);
        return (JsonSchema.FromText(Read("capability-catalog"), options), JsonSchema.FromText(Read("error-detail"), options));
    }

    // 测试宿主把 Agent 主体的 RBAC 求值换成同 ID 服务主体，模拟后续阶段开放 Agent 授权；默认关闭，关闭时与生产判定相同。
    private protected static void PreviewAgentAuthorization(WebApplicationBuilder builder) =>
        builder.Host.ConfigureContainer<IServiceCollection>((_, services) =>
        {
            var original = services.Last(item => item.ServiceType == typeof(IPermissionChecker) && !item.IsKeyedService);
            var factory = original.ImplementationFactory ?? throw new InvalidOperationException("授权端口应由工厂登记。");
            services.AddSingleton(sp => new AgentAuthorizationPreview((IPermissionChecker)factory(sp)));
            services.AddSingleton<IPermissionChecker>(sp => sp.GetRequiredService<AgentAuthorizationPreview>());
        });

    internal sealed class AgentAuthorizationPreview(IPermissionChecker inner) : IPermissionChecker
    {
        private int _enabled;
        internal bool Enabled { get => Volatile.Read(ref _enabled) == 1; set => Volatile.Write(ref _enabled, value ? 1 : 0); }
        public ValueTask<PermissionDecision> CheckAsync(PermissionRequest request, CancellationToken cancellationToken = default) => inner.CheckAsync(Map(request), cancellationToken);
        public ValueTask<IReadOnlyList<PermissionDecision>> BatchCheckAsync(IReadOnlyList<PermissionRequest> requests, CancellationToken cancellationToken = default) =>
            inner.BatchCheckAsync(requests.Select(Map).ToArray(), cancellationToken);
        public ValueTask<IReadOnlyList<string>> ListAllowedActionsAsync(AuthorizationSubject subject, string resourceType, string? resourceId = null, CancellationToken cancellationToken = default) =>
            inner.ListAllowedActionsAsync(Map(subject), resourceType, resourceId, cancellationToken);
        public ValueTask<IReadOnlyList<string>> ListPermissionsAsync(AuthorizationSubject subject, CancellationToken cancellationToken = default) => inner.ListPermissionsAsync(Map(subject), cancellationToken);
        public ValueTask<PermissionDecision> ExplainAsync(PermissionRequest request, CancellationToken cancellationToken = default) => inner.ExplainAsync(Map(request), cancellationToken);
        private PermissionRequest Map(PermissionRequest request) => request with { Subject = Map(request.Subject) };
        private AuthorizationSubject Map(AuthorizationSubject subject) => Enabled && subject.Kind == "agent" ? subject with { Kind = "service" } : subject;
    }

    // 只在 humanOnlyProbe 宿主里随 crm 条目登记的人工专用能力（agent.expose = false）；CRM 的三个能力都对 Agent 开放，需要它才能观察过滤。
    internal sealed class HumanOnlyProbe : IExecutableCapability
    {
        internal const string Id = "qian.sample.crm/customer.review";
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);
        public CapabilityContract Contract { get; } = new("qian.sample.crm",
            """{"name":"customer.review","description":"人工复核当前租户的客户列表；只开放给人和服务主体，不派生为模型可见工具。","sideEffect":"read","policyHint":"allow","idempotent":false,"async":"none","requiredScopes":["crm.read"],"requiredSecrets":[],"dataClassification":"internal","costTier":"low","contractVersion":"crm-v1","audit":false,"agent":{"expose":false,"requiresConfirmation":false},"binding":{"kind":"command","id":"qian.sample.crm/customer.review"},"requiredPermission":"qian.sample.crm:customer:read"}""",
            CrmCommandJson.Default.ListCustomersQuery, CrmCommandJson.Default.CustomerPage);
        public ValueTask<JsonElement> InvokeAsync(IPluginContext caller, JsonElement input, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return ValueTask.FromResult(JsonSerializer.SerializeToElement(new CustomerPage(0, []), CrmCommandJson.Default.CustomerPage));
        }
    }

    // 回执策略的探针：写类能力（输入同 customer.create，含 idempotencyKey），数据分级与响应体大小可配，记录实际执行次数。
    internal sealed class ReceiptProbe(string name, string classification, int nameLength) : IExecutableCapability
    {
        private int _calls;
        internal string Id => Contract.Id;
        internal int Calls => Volatile.Read(ref _calls);
        public CapabilityContract Contract { get; } = new("qian.sample.crm",
            "{\"name\":\"" + name + "\",\"description\":\"导出当前租户的客户资料；用于验证幂等回执按数据分级与大小决定是否保存响应体。\",\"sideEffect\":\"write\"," +
            "\"policyHint\":\"allow\",\"idempotent\":true,\"async\":\"none\",\"requiredScopes\":[\"crm.write\"],\"requiredSecrets\":[],\"dataClassification\":\"" + classification + "\"," +
            "\"costTier\":\"low\",\"contractVersion\":\"crm-v1\",\"audit\":false,\"agent\":{\"expose\":false,\"requiresConfirmation\":false}," +
            "\"binding\":{\"kind\":\"command\",\"id\":\"qian.sample.crm/" + name + "\"},\"requiredPermission\":\"qian.sample.crm:customer:write\"}",
            CrmCommandJson.Default.CreateCustomerCommand, CrmCommandJson.Default.CustomerItem);
        public ValueTask<JsonElement> InvokeAsync(IPluginContext caller, JsonElement input, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return ValueTask.FromResult(JsonSerializer.SerializeToElement(new CustomerItem(Guid.CreateVersion7(), caller.Scope.Id, new string('x', nameLength)), CrmCommandJson.Default.CustomerItem));
        }
    }

    private protected sealed class ProbePlugin(IKunPlugin inner, IReadOnlyList<IExecutableCapability> probes) : IKunPlugin
    {
        public IReadOnlyList<ServiceKey> Inject => inner.Inject;
        public async ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct)
        {
            await inner.ApplyAsync(ctx, config, ct);
            foreach (var probe in probes) ctx.Provide<IExecutableCapability>(CapabilityBindingRegistration.Key, probe.Contract.Id, probe);
        }
    }
}
