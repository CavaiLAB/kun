using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Kun.Audit;
using Kun.Authorization.Rbac;
using Kun.Authorization.Rbac.Abstractions;
using Kun.Capabilities;
using Kun.Core.MultiTenancy;
using Kun.EntityFrameworkCore;
using Kun.Identity.Abstractions;
using Kun.Runtime;
using Kun.Surfaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    private protected static readonly string[] ExpectedErrors = ["400", "401", "403", "404", "409"];
    private protected static readonly JsonSerializerOptions ContractJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private protected async Task PreparePlatformLogins(LifecyclePlatform platform)
    {
        // 平台审计登录：所有带生命周期的宿主（平台级操作入平台链）；Authz 平台登录只有管理面宿主。
        platform.AuditRole = "ten_audit_" + Guid.NewGuid().ToString("N")[..10]; platform.AuditConnection = await Login(platform.AuditRole);
        if (!platform.Management) return;
        platform.AuthzRole = "ten_auth_" + Guid.NewGuid().ToString("N")[..10]; platform.AuthzConnection = await Login(platform.AuthzRole);
        async Task<string> Login(string role)
        {
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            await Admin($"CREATE ROLE \"{role}\" LOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD '{password}';");
            return new NpgsqlConnectionStringBuilder(postgres.AppConnectionString) { Username = role, Password = password }.ConnectionString;
        }
    }

    private protected static async Task<WebApplication> ManagementHost(RunningApp business, LifecyclePlatform platform, OperationsLog? logs = null, Func<IPluginContext>? context = null,
        string? expectedIssuer = null, string? expectedAudience = null, Action<WebApplication>? configurePipeline = null, IReadOnlyList<PermissionCatalog>? catalogs = null)
    {
        var loader = business.App.Services.GetRequiredService<CrmCommandRuntime>().Loader;
        var permissions = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(RepositoryRoot(), "plugins/qian.tenancy/metadata/permissions.json")));
        var catalog = new PermissionCatalogCompiler(new SurfaceValidator()).FromMetadata("qian.tenancy", "1.0.0", permissions, JsonSerializer.SerializeToElement(Array.Empty<object>()));
        var registryCatalog = new PermissionCatalogCompiler(new SurfaceValidator()).FromMetadata("qian.registry", "1.0.0",
            JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(RepositoryRoot(), "plugins/qian.registry/metadata/permissions.json"))),
            JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(RepositoryRoot(), "plugins/qian.registry/metadata/roles.json"))));
        await loader.UnmountAsync("authz", ScopeKey.Global, Ct); await loader.UnmountAsync("audit", ScopeKey.Global, Ct);
        await loader.MountAsync([
            new PluginDefinition(new PluginEntry("audit", "qian.audit", "1.0.0", ScopeKey.Global, 0, JsonSerializer.SerializeToElement(new { chain = new { platformRole = platform.AuditRole } })), new AuditPlugin(), [AuditDefinition.Key, Kun.Plugin.Sdk.CommandPolicies.AuditKey]),
            new PluginDefinition(new PluginEntry("authz", "qian.authz", "1.0.0", ScopeKey.Global, 0, JsonSerializer.SerializeToElement(new { platformRole = platform.AuthzRole })), new AuthzPlugin([CrmPermissions.Compile(), catalog, registryCatalog, .. catalogs ?? []]), [AuthzDefinition.Key, Kun.Plugin.Sdk.CommandPolicies.AuthorizationKey])], Ct);
        Assert.Equal(PluginState.Ready, loader.GetState("authz", ScopeKey.Global));
        await new PostgresPlatformRoleStore(business.App.Services.GetRequiredService<IDataService>(), business.App.Services.GetRequiredService<ITenantContext>(), platform.AuthzRole).AssignSuperadminAsync("root", "operator", Ct);
        var lifecycle = LifecyclePlatform.Lifecycle(business);
        foreach (var artifact in platform.SystemArtifacts.Values)
        { var revision = await lifecycle.InstallAsync(artifact, "root", Ct); await lifecycle.ActivateAsync(revision.PluginId, revision.Revision, "root", Ct); }
        if (platform.ProvisionCrmByDefault)
        {
            var crm = await lifecycle.InstallAsync(platform.Artifacts["1.0.0"], "root", Ct);
            await lifecycle.ActivateAsync(crm.PluginId, crm.Revision, "root", Ct);
        }
        var app = TenantOperationsHost.Build(() => context?.Invoke() ?? loader.GetContext("tenancy", ScopeKey.Global),
            new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = expectedIssuer ?? Issuer,
                ValidateAudience = true,
                ValidAudience = expectedAudience ?? Audience,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = business.ManagementSigningKey,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                ClockSkew = TimeSpan.Zero
            }, builder =>
            {
                builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
                if (logs is not null) builder.Logging.AddProvider(logs);
            });
        // 仅测试路由：从真实已验签的租户请求读取可见聚合，平台路由不得泄露。
        app.MapGet("/__tests/tenant-openapi", async (HttpContext http) =>
        {
            var user = http.RequestServices.GetRequiredService<ICurrentUser>();
            var scoped = loader.GetContext("tenancy", ScopeKey.Global).Scoped(new ScopeKey("tenant", user.Principal!.TenantId!));
            using var tenant = business.App.Services.GetRequiredService<ITenantContext>().BeginScope(Guid.ParseExact(scoped.Scope.Id!, "D"));
            return Results.Json(await http.RequestServices.GetRequiredService<IHttpContractSource>().GetDocumentAsync(scoped, user, http.RequestAborted));
        }).RequireAuthorization();
        configurePipeline?.Invoke(app);
        await app.StartAsync(Ct); return app;
    }

    private protected sealed class OperationsLog : ILoggerProvider
    {
        internal ConcurrentQueue<IReadOnlyDictionary<string, object?>> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Sink(categoryName, Entries);
        public void Dispose() { }
        private sealed class Sink(string category, ConcurrentQueue<IReadOnlyDictionary<string, object?>> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (category == "Kun.Tenancy.Operations" && eventId.Id == 1001 && state is IEnumerable<KeyValuePair<string, object?>> values)
                    entries.Enqueue(values.ToDictionary(pair => pair.Key, pair => pair.Value));
            }
        }
    }

    // 平台链上的全部记录：分页读到末尾（每页 200）。只读第一页时，链上记录一多，Assert.All 与「没有新增」恒真，Assert.Contains 与条数误报失败（S1-QA-024）。
    // CRM 测试读平台链只用这一个实现；PlatformIdentityHostTests 不在本类之下也要用，所以是 internal（S1-QA-025）。
    internal static async Task<List<AuditChainEntry>> ReadPlatformChain(IPluginContext source)
    {
        var entries = new List<AuditChainEntry>(); long after = 0;
        while (true)
        {
            var page = await source.Audit().ReadPlatformAsync(source, after, 200, cancellationToken: Ct);
            entries.AddRange(page);
            if (page.Count < 200) return entries;
            after = page[^1].Sequence;
        }
    }

    // 当前租户链上的全部记录：分页读到末尾（每页 200），调用方已进入要读的租户上下文。只读第一页时，链上记录一多，
    // 「不含」「全部满足」「先筛再断言」「条数不变」这几类断言看不到第一页之后的记录（S1-QA-027）。CRM 测试里对读回结果做这几类断言的读取都走这里。
    internal static async Task<List<AuditChainEntry>> ReadTenantChain(IAuditReader audit)
    {
        var entries = new List<AuditChainEntry>(); long after = 0;
        while (true)
        {
            var page = await audit.ReadAsync(after, 200, cancellationToken: Ct);
            entries.AddRange(page);
            if (page.Count < 200) return entries;
            after = page[^1].Sequence;
        }
    }
}
