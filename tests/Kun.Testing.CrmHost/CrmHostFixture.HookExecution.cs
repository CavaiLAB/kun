using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Kun.Core.MultiTenancy;
using Kun.Runtime;
using Kun.Surfaces;
using Kun.Surfaces.Abstractions;
using Kun.Surfaces.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    private protected static readonly string[] HookProvides = ["Crm"];
    private protected static readonly string[] HookTargets = ["qian.sample.crm/seedCustomer", "qian.sample.crm/listCustomers"];
}

public abstract partial class CrmHostFixture
{
    // hooks 文档在新旧快照中都存在：每次轮询都严格 Inject，热替换期间出现 NOT_FOUND 即是缺陷，直接失败而不重试。
    // 五秒内未生效时报出最后读取的声明与监视状态，不用取消异常掩盖原因。
    private protected static async Task WaitForHooks(IPluginContext source, Func<JsonElement, bool> applied)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            var group = source.Inject<SurfaceDocument>(SurfaceKeys.Hooks, "qian.sample.crm/hooks").Data.GetProperty("hooks").GetProperty("tenant/provisioned")[0];
            if (applied(group)) return;
            if (elapsed.Elapsed > TimeSpan.FromSeconds(5))
                Assert.Fail($"hooks 更新五秒内未生效；最后读取：{group.GetRawText()}；监视状态：{source.Inject<ISurfaceReloadDiagnosticSource>(SurfaceRuntimeDiagnostics.Key, "qian.sample.crm").Read().GetRawText()}");
            await Task.Delay(20, Ct);
        }
    }
    private protected static void MapHookEntry(WebApplication app)
    {
        app.MapKunSurfaceDiagnostics(http =>
            http.RequestServices.GetRequiredService<CrmCommandRuntime>().Loader.GetContext("data", ScopeKey.Global)
                .Scoped(new ScopeKey("tenant", Assert.IsType<Guid>(http.RequestServices.GetRequiredService<ITenantContext>().TenantId).ToString("D"))), "crm-data-writer");
        // 仅验证已有真实生产方上下文的事件桥接；这不是租户开户/开通 API 的替代实现。
        app.MapPost("/api/acceptance/tenant-provisioned", async (CreateCustomerCommand input, HttpContext http, CrmCommandRuntime runtime, ITenantContext tenant) =>
        {
            var tenantId = Assert.IsType<Guid>(tenant.TenantId).ToString("D");
            var source = runtime.Loader.GetContext("tenancy", ScopeKey.Global).Scoped(new ScopeKey("tenant", tenantId));
            var result = await source.DispatchAsync(SurfaceHookEvents.TenantProvisioned,
                new HookNotification(source, tenantId, JsonSerializer.SerializeToElement(input, CrmCommandJson.Default.CreateCustomerCommand), http.RequestAborted), http.RequestAborted);
            return Results.Json(result);
        }).RequireAuthorization();
    }
    private protected static async Task AttachHooks(WebApplication app)
    {
        var runtime = app.Services.GetRequiredService<CrmCommandRuntime>().Loader;
        var entry = runtime.DumpConfig().Single(item => item.Id == "crm");
        var directory = Directory.CreateTempSubdirectory("qian-live-hooks-");
        ((IApplicationBuilder)app).Properties["qian.tests.hooks"] = directory.FullName;
        app.Lifetime.ApplicationStopped.Register(() => directory.Delete(true));
        var snapshot = HookSnapshot("seedCustomer", directory.FullName);
        var bridge = new HookBridgePlugin(new CrmPlugin(), snapshot);
        var watching = new HotReloadSurfacePlugin(directory.FullName, new SurfaceValidator(),
            new SurfaceValidationOptions { Profile = "minimal", ExecutionPlane = "server", Capabilities = HookTargets }, bridge);
        await runtime.UnmountAsync("crm", ScopeKey.Global, Ct);
        await runtime.MountAsync([new PluginDefinition(entry, watching, [CrmDefinition.Key, .. watching.SurfaceProvides])], Ct);
        Assert.True(runtime.GetState("crm", ScopeKey.Global) == PluginState.Ready, runtime.GetFailure("crm", ScopeKey.Global)?.ToString());
    }
    private protected static SurfaceValidationResult HookSnapshot(string handler, string? existingDirectory = null)
    {
        var directory = existingDirectory is null ? Directory.CreateTempSubdirectory("qian-hook-proof-") : new DirectoryInfo(existingDirectory);
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, ".qian-plugin")); Directory.CreateDirectory(Path.Combine(directory.FullName, "hooks"));
            var manifest = new
            {
                id = "qian.sample.crm",
                version = "1.0.0",
                description = "真实事件到实际客户命令的桥接验收组件。",
                author = new { name = "Qian" },
                license = "Apache-2.0",
                @interface = new { displayName = "客户", category = "testing" },
                inject = new CrmPlugin().Inject.Select(key => key.Name),
                provides = HookProvides,
                runtime = new { form = "module", entry = typeof(CrmPlugin).FullName + ", " + typeof(CrmPlugin).Assembly.GetName().Name },
                policy = new { tier = "official", sandbox = "none", authentication = "ON_INSTALL" },
                scopes = CatalogScopes
            };
            File.WriteAllText(Path.Combine(directory.FullName, ".qian-plugin/plugin.json"), JsonSerializer.Serialize(manifest));
            File.WriteAllText(Path.Combine(directory.FullName, "hooks/hooks.json"), JsonSerializer.Serialize(new { hooks = new Dictionary<string, object> { ["tenant/provisioned"] = new[] { new { hooks = new[] { new { type = "plugin", plugin = "qian.sample.crm", handler } } } } } }));
            var validation = new SurfaceValidator().ValidateComponent(directory.FullName, new SurfaceValidationOptions { Profile = "minimal", ExecutionPlane = "server", Capabilities = handler == "seedCustomer" ? HookTargets : ["qian.sample.crm/missing"] });
            Assert.True(validation.IsValid, JsonSerializer.Serialize(validation.Diagnostics)); return validation;
        }
        finally { if (existingDirectory is null) directory.Delete(true); }
    }
    private protected static Task<HttpResponseMessage> HookPost(RunningApp host, string tenant, CreateCustomerCommand input)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/acceptance/tenant-provisioned") { Content = JsonContent.Create(input) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.Token(tenant, "crm.read crm.write")); return host.Send(request);
    }
}
