using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kun.Core.MultiTenancy;
using Kun.Errors;
using Kun.EventBus;
using Kun.Lifecycle;
using Kun.Registry;
using Kun.Runtime;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Platform.AcceptanceTests;

// S1-RT-005 验收 1、2、4、5 的端到端部分：参考应用 qian.sample.crm 不挂全局，只由 qian.lifecycle 经真实 HTTP 宿主装进租户 scope。
// 平台宿主 = Data + Tenancy + Authz + Audit + Registry + Capabilities（契约准入）+ Config（信任根经 K8s Secret 挂载）+ Lifecycle；
// 业务请求经 SDK 插件端点门禁与 CRM 命令处理器，管理面诊断经 GET /api/lifecycle/diagnostics。网关与外壳两处拦截归 S1-ENT-002。
public sealed partial class LifecycleProfileTests(PostgresFixture postgres) : CrmHostFixture(postgres), IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task 参考应用在A和B分别开通并挂载_各一条成功的开通记录_重复开通无副作用_卸载后五秒内拦截恢复且不改安装状态()
    {
        using var platform = new LifecyclePlatform();
        await using var host = await Start(lifecycle: platform);
        using (var before = await host.Get(A, "/api/customers")) Assert.Equal(HttpStatusCode.NotFound, before.StatusCode);
        var lifecycle = LifecyclePlatform.Lifecycle(host);
        using (EventEnvelopeScope.Begin(Operator))
        {
            Assert.Equal(1, (await lifecycle.InstallAsync(platform.Artifacts["1.0.0"], "operator", Ct)).Revision);
            Assert.Equal(PluginRevisionStates.Active, (await lifecycle.ActivateAsync("qian.sample.crm", 1, "operator", Ct)).State);
            foreach (var tenant in new[] { A, B })
            {
                // 未授权的租户不能开通；授权后开通执行一次 tenant-provision 钩子，开通不挂载。
                await AssertCode(LifecycleErrors.NotEntitled, () => lifecycle.ProvisionAsync(tenant, "qian.sample.crm", "operator", Ct).AsTask());
                await lifecycle.EntitleAsync(tenant, "qian.sample.crm", "operator", Ct);
                Assert.Equal((TenantInstallStates.Installed, "1.0.0"), Pick(await lifecycle.ProvisionAsync(tenant, "qian.sample.crm", "operator", Ct)));
                using (var unmounted = await host.Get(tenant, "/api/customers")) Assert.Equal(HttpStatusCode.NotFound, unmounted.StatusCode);
                var mounted = await lifecycle.MountAsync(new ScopeKey("tenant", tenant), Entry("1.0.0"), "operator", Ct);
                Assert.Equal((MountStates.Ready, 1, (string?)null), (mounted.State, mounted.Revision, mounted.ReasonCode));
            }
        }
        foreach (var tenant in new[] { A, B })
        {
            var page = await WithinFiveSeconds(host, tenant, HttpStatusCode.OK);
            // 开通钩子种下的示例客户以幂等键为主键：每个租户一条，两租户互不可见。
            var seeded = Assert.Single(page!.Items);
            Assert.Equal((CrmPlugin.SampleCustomer, LifecycleController.IdempotencyKey(tenant, "qian.sample.crm", LifecycleHooks.TenantProvision, "1.0.0")), (seeded.Name, seeded.Id));
            var run = Assert.Single(await lifecycle.GetRunsAsync(tenant, "qian.sample.crm", Ct));
            Assert.Equal((LifecycleHooks.TenantProvision, LifecycleRunStates.Succeeded, 1, "1.0.0", (string?)null), (run.Hook, run.Status, run.Attempts, run.ToVersion, run.FromVersion));
        }
        Assert.Equal("{\"seeded\": true}", await Text($"SELECT result::text FROM plugin_qian_lifecycle.lifecycle_runs WHERE tenant_id = '{A}'"));

        // 对 A 重复开通：直接返回，不认领执行记录、不调钩子、不写任何行。
        var installBefore = await InstallRow(A);
        using (EventEnvelopeScope.Begin(Operator))
            Assert.Equal((TenantInstallStates.Installed, "1.0.0"), Pick(await lifecycle.ProvisionAsync(A, "qian.sample.crm", "operator", Ct)));
        Assert.Equal(installBefore, await InstallRow(A));
        var repeated = Assert.Single(await lifecycle.GetRunsAsync(A, "qian.sample.crm", Ct));
        Assert.Equal((1, LifecycleRunStates.Succeeded), (repeated.Attempts, repeated.Status));
        Assert.Single((await (await host.Get(A, "/api/customers")).Content.ReadFromJsonAsync<CustomerPage>(Ct))!.Items);

        // 验收 4（Lifecycle 层）：卸载写墓碑并随事务发 unmounted 事件，5 秒内 SDK 拦截恢复；安装记录不变，B 不受影响，再次挂载数据仍在。
        using (EventEnvelopeScope.Begin(Operator))
            Assert.Equal((MountStates.Unmounted, 2), Pick(await lifecycle.UnmountAsync(new ScopeKey("tenant", A), "crm", "operator", Ct)));
        await WithinFiveSeconds(host, A, HttpStatusCode.NotFound);
        using (var other = await host.Get(B, "/api/customers")) Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Equal(installBefore, await InstallRow(A));
        Assert.Equal("True", await Text($"SELECT is_deleted FROM plugin_qian_registry.scope_patches WHERE tenant_id = '{A}' AND entry_id = 'crm'"));
        Assert.Equal([RegistryEvents.ScopeMounted, RegistryEvents.ScopeUnmounted], await EventTypes("plugin_qian_registry", A));
        using (EventEnvelopeScope.Begin(Operator))
            Assert.Equal(MountStates.Ready, (await lifecycle.MountAsync(new ScopeKey("tenant", A), Entry("1.0.0"), "operator", Ct)).State);
        Assert.Single((await WithinFiveSeconds(host, A, HttpStatusCode.OK))!.Items);
    }

    [Fact]
    public async Task 发布修订n加1并激活_A升级B保持n_A回切到n后请求由n处理且升级期间写入的数据可读()
    {
        using var platform = new LifecyclePlatform();
        await using var host = await Start(lifecycle: platform);
        var lifecycle = LifecyclePlatform.Lifecycle(host);
        await ProvisionAndMount(platform, host, A, B);

        using (EventEnvelopeScope.Begin(Operator))
        {
            Assert.Equal(2, (await lifecycle.InstallAsync(platform.Artifacts["1.0.1"], "operator", Ct)).Revision);
            Assert.Equal(PluginRevisionStates.Active, (await lifecycle.ActivateAsync("qian.sample.crm", 2, "operator", Ct)).State);
            Assert.Equal(PluginRevisionStates.Installed, (await lifecycle.GetRevisionsAsync("qian.sample.crm", Ct))[0].State);
            Assert.Equal((TenantInstallStates.Installed, "1.0.1"), Pick(await lifecycle.UpgradeAsync(A, "qian.sample.crm", "1.0.0", "1.0.1", "operator", Ct)));
        }
        // A 的条目改写为 n+1 并合入：A 的请求由 1.0.1 的组件处理（菜单来自 1.0.1 的 ui/manifest.json），B 仍是 1.0.0。
        Assert.Equal("1.0.1", await ServingVersion(host, A));
        Assert.Equal("1.0.0", await ServingVersion(host, B));
        Assert.Equal("租户专属客户", Assert.Single(await Menus(host, A), item => item.Route == "/customers").Title);
        Assert.Equal("客户", Assert.Single(await Menus(host, B), item => item.Route == "/customers").Title);
        Assert.Equal((TenantInstallStates.Installed, "1.0.0"), Pick((await lifecycle.GetInstallAsync(B, "qian.sample.crm", Ct))!));
        var upgrade = Assert.Single(await lifecycle.GetRunsAsync(A, "qian.sample.crm", Ct), run => run.Hook == LifecycleHooks.TenantUpgrade);
        Assert.Equal(("1.0.0", "1.0.1", LifecycleRunStates.Succeeded), (upgrade.FromVersion, upgrade.ToVersion, upgrade.Status));
        Assert.DoesNotContain(await lifecycle.GetRunsAsync(B, "qian.sample.crm", Ct), run => run.Hook == LifecycleHooks.TenantUpgrade);

        // n+1 下写入的客户，回切到 n 后仍由 n 读出（表结构前向兼容）。
        using (var created = await host.Post(A, new CreateCustomerCommand(Guid.CreateVersion7(), "升级期间的客户")))
            Assert.True(created.StatusCode == HttpStatusCode.Created, host.FailureEvidence + await created.Content.ReadAsStringAsync(Ct));
        using (EventEnvelopeScope.Begin(Operator))
            Assert.Equal((TenantInstallStates.Installed, "1.0.0"), Pick(await lifecycle.UpgradeAsync(A, "qian.sample.crm", "1.0.1", "1.0.0", "operator", Ct)));
        Assert.Equal("1.0.0", await ServingVersion(host, A));
        Assert.Equal("客户", Assert.Single(await Menus(host, A), item => item.Route == "/customers").Title);
        var page = (await (await host.Get(A, "/api/customers")).Content.ReadFromJsonAsync<CustomerPage>(Ct))!;
        Assert.Equal(["升级期间的客户", CrmPlugin.SampleCustomer], page.Items.Select(item => item.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("qian.sample.crm@1.0.0", await Text($"SELECT plugin || '@' || plugin_version FROM plugin_qian_registry.scope_patches WHERE tenant_id = '{A}' AND entry_id = 'crm'"));

        // 平台级回切：Active 回到修订 1；已开通租户不受影响。两类事件各随状态写入同一事务进入 Outbox。
        using (EventEnvelopeScope.Begin(Operator))
            Assert.Equal(PluginRevisionStates.Active, (await lifecycle.RollbackAsync("qian.sample.crm", 1, "operator", Ct)).State);
        Assert.Equal([LifecycleEvents.PluginActivated, LifecycleEvents.PluginActivated, LifecycleEvents.PluginActivated], await EventTypes("plugin_qian_lifecycle", null));
        Assert.Equal([LifecycleEvents.TenantPluginUpgraded, LifecycleEvents.TenantPluginUpgraded], await EventTypes("plugin_qian_lifecycle", A));
        Assert.Empty(await EventTypes("plugin_qian_lifecycle", B));
        Assert.Equal("qian.sample.crm|1.0.1|1.0.0|platform-operator", await Text("SELECT concat_ws('|', payload::jsonb #>> '{payload,pluginId}', payload::jsonb #>> '{payload,fromVersion}', " +
            $"payload::jsonb #>> '{{payload,toVersion}}', payload::jsonb #>> '{{actor,id}}') FROM plugin_qian_lifecycle.outbox_messages WHERE tenant_id = '{A}' ORDER BY occurred_at DESC LIMIT 1"));
    }

    [Fact]
    public async Task 破坏性契约的挂载为Failed_条目撤回且原因进入诊断端点_Reconciler同样拦截_升级失败留在原版本()
    {
        using var platform = new LifecyclePlatform();
        await using var host = await Start(lifecycle: platform);
        var lifecycle = LifecyclePlatform.Lifecycle(host);
        var scopeA = new ScopeKey("tenant", A);
        using (EventEnvelopeScope.Begin(Operator))
        {
            Assert.Equal(1, (await lifecycle.InstallAsync(platform.Artifacts["1.0.0"], "operator", Ct)).Revision);
            // 1.1.0 删除了全部 HTTP 路径：安装只验签与静态校验，契约兼容性在挂载时由平台契约准入判定（R76）。
            Assert.Equal(2, (await lifecycle.InstallAsync(platform.Artifacts["1.1.0"], "operator", Ct)).Revision);
            Assert.Equal(PluginRevisionStates.Active, (await lifecycle.ActivateAsync("qian.sample.crm", 2, "operator", Ct)).State);
            await lifecycle.EntitleAsync(A, "qian.sample.crm", "operator", Ct);
            Assert.Equal((TenantInstallStates.Installed, "1.1.0"), Pick(await lifecycle.ProvisionAsync(A, "qian.sample.crm", "operator", Ct)));
            var failed = await lifecycle.MountAsync(scopeA, Entry("1.1.0"), "operator", Ct);
            Assert.Equal((MountStates.Failed, PlatformErrors.PreconditionFailed.Code, 1), (failed.State, failed.ReasonCode, failed.Revision));
        }
        // 撤回：本 scope 没有残留条目，业务表面仍是 404；诊断端点给出条目、组件修订与原因码。
        await WithinFiveSeconds(host, A, HttpStatusCode.NotFound);
        Assert.Equal("True", await Text($"SELECT is_deleted FROM plugin_qian_registry.scope_patches WHERE tenant_id = '{A}' AND entry_id = 'crm'"));
        var recorded = Assert.Single(await Diagnostics(host, A));
        Assert.Equal(("tenant:" + A, "crm", "qian.sample.crm@1.1.0", 1, PlatformErrors.PreconditionFailed.Code),
            (recorded.Scope, recorded.EntryId, recorded.Plugin, recorded.Revision, recorded.ReasonCode));
        // 没有诊断权限（B 的调用者只是使用者）或跨租户：与不存在同为 404。
        using (var denied = await DiagnosticsRequest(host, B, null)) Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        using (var crossTenant = await DiagnosticsRequest(host, A, "tenant:" + B)) Assert.Equal(HttpStatusCode.NotFound, crossTenant.StatusCode);

        // Registry scope Reconciler 同一包装：绕过 Lifecycle 直接写入的破坏性条目同样装配失败，scope 收紧，诊断给出当前失败。
        var tenant = host.App.Services.GetRequiredService<ITenantContext>();
        var registry = host.App.Services.GetRequiredService<CrmCommandRuntime>().Loader.GetContext("registry", ScopeKey.Global).Registry();
        using (tenant.BeginScope(Guid.ParseExact(A, "D")))
        using (EventEnvelopeScope.Begin(Operator))
            await registry.MountAsync(scopeA, JsonSerializer.SerializeToElement(new { id = "crm-direct", plugin = "qian.sample.crm@1.1.0", config = new { } }), 0, "operator", Ct);
        var current = await Diagnostics(host, A);
        Assert.Contains(current, item => item is { EntryId: "crm-direct", Plugin: "qian.sample.crm@1.1.0", ReasonCode: "PRECONDITION_FAILED" });
        Assert.Contains(current, item => item.EntryId == "crm");
        using (EventEnvelopeScope.Begin(Operator))
            Assert.Equal(MountStates.Unmounted, (await lifecycle.UnmountAsync(scopeA, "crm-direct", "operator", Ct)).State);

        // 平台回切到修订 1，A 回到 1.0.0 后挂载成功：同一条目的旧诊断随之清除。
        using (EventEnvelopeScope.Begin(Operator))
        {
            await lifecycle.RollbackAsync("qian.sample.crm", 1, "operator", Ct);
            Assert.Equal((TenantInstallStates.Installed, "1.0.0"), Pick(await lifecycle.UpgradeAsync(A, "qian.sample.crm", "1.1.0", "1.0.0", "operator", Ct)));
            Assert.Equal(MountStates.Ready, (await lifecycle.MountAsync(scopeA, Entry("1.0.0"), "operator", Ct)).State);
        }
        Assert.Single((await WithinFiveSeconds(host, A, HttpStatusCode.OK))!.Items);
        Assert.Empty(await Diagnostics(host, A));

        // 升级路径：改写到 1.1.0 后装配失败，条目整体改回 1.0.0，租户留在原版本、请求不中断，原因进入诊断。
        var chain = await TenantChain(host, A);
        using (EventEnvelopeScope.Begin(Operator))
        {
            var error = await Assert.ThrowsAsync<ErrorException>(() => lifecycle.UpgradeAsync(A, "qian.sample.crm", "1.0.0", "1.1.0", "operator", Ct).AsTask());
            Assert.Equal((LifecycleErrors.MountFailed.Code, "crm", PlatformErrors.PreconditionFailed.Code), (error.Error.Code.Code, error.Error.Args["entryId"], error.Error.Args["reasonCode"]));
        }
        // 挂载失败的升级回到 Installed(from) 不入链（ADR-009「业务失败即无审计」，S1-RT-038）：A 的链与失败之前一条不差，生命周期条目只有开通与那次成功的改版。
        Assert.Equal(chain, await TenantChain(host, A));
        Assert.Equal([LifecycleController.ProvisionAuditCapability, LifecycleController.UpgradeAuditCapability], chain.Where(id => id.StartsWith("qian.lifecycle/", StringComparison.Ordinal)));
        Assert.Equal((TenantInstallStates.Installed, "1.0.0"), Pick((await lifecycle.GetInstallAsync(A, "qian.sample.crm", Ct))!));
        Assert.Equal("1.0.0", await ServingVersion(host, A));
        using (var serving = await host.Get(A, "/api/customers")) Assert.Equal(HttpStatusCode.OK, serving.StatusCode);
        Assert.Equal(("crm", "qian.sample.crm@1.1.0", "PRECONDITION_FAILED"), Single(await Diagnostics(host, A)));
        // 只有 1.1.0 → 1.0.0 那次成功的改版发了 upgraded 事件；失败的升级不发。
        Assert.Equal([LifecycleEvents.TenantPluginUpgraded], await EventTypes("plugin_qian_lifecycle", A));
        static (string?, string?, string) Single(IReadOnlyList<LifecycleDiagnosticView> items) { var item = Assert.Single(items); return (item.EntryId, item.Plugin, item.ReasonCode); }
    }
}
