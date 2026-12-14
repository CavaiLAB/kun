using System.Text.Json;
using Kun.Errors;
using Kun.Registry;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Lifecycle.Tests;

public sealed partial class PermissionApprovalTests
{
    private static FeatureDelivery Manifest()
    {
        object Component(string version, bool required, bool extra, bool optional = true)
        {
            var features = new Dictionary<string, object>(StringComparer.Ordinal);
            if (optional)
                features.Add("link", new { meaning = "link-account", required, @default = true, configurableBy = required ? Array.Empty<string>() : TenantScope, capabilities = Array.Empty<string>() });
            if (extra)
                features.Add("inspect", new { meaning = "inspect-account", required = false, @default = true, configurableBy = TenantScope, capabilities = Array.Empty<string>() });
            return new
            {
                pluginId = Plugin,
                version,
                provider = "kun.identity.server",
                providerVersion = "1.0.0",
                preinstalled = false,
                features,
                allowed = features.Keys.ToArray(),
                operations = new { }
            };
        }
        return FeatureDelivery.Parse("release-1", JsonSerializer.SerializeToUtf8Bytes(new
        {
            deployment = "release-1",
            components = new[] { Component("1.0.0", false, false), Component("1.1.0", false, true),
                Component("2.0.0", true, true), Component("2.1.0", false, true), Component("2.2.0", false, false, false) }
        }), [("kun.identity.server", "1.0.0")]);
    }

    [Fact]
    public async Task 首次开通同事务记录基线_保留配置重装不自动批准后来新增项()
    {
        await using var host = await Start(new Permissions(("approver", TenantA)), services: services => services.AddSingleton<IFeatureDelivery>(Manifest()));
        using var scope = host.Tenant.BeginScope(Guid.Parse(TenantA));
        var api = host.Lifecycle;
        await Install(host, "1.0.0", Policy(null, null));
        await api.EntitleAsync(TenantA, Plugin, "operator", Ct);
        await api.ProvisionAsync(TenantA, Plugin, "operator", Ct);
        var baseline = await api.GetFeatureApprovalAsync(TenantA, Plugin, "1.0.0", "link", Ct);
        Assert.NotNull(baseline);
        Assert.True(baseline.Approved);
        Assert.Equal("provision", baseline.DecidedVia);
        await api.UninstallAsync(TenantA, Plugin, "operator", Ct);
        await Install(host, "1.1.0", Policy(null, null));
        await api.ProvisionAsync(TenantA, Plugin, "operator", Ct);
        Assert.Null(await api.GetFeatureApprovalAsync(TenantA, Plugin, "1.1.0", "inspect", Ct));
        Assert.Equal(baseline, await api.GetFeatureApprovalAsync(TenantA, Plugin, "1.1.0", "link", Ct));
    }

    [Fact]
    public async Task 功能项审批与反向权限隔离_新增可选默认不授权_必选性变化阻断_拒绝与待定不跨越()
    {
        var delivery = Manifest();
        await using var host = await Start(new Permissions(("approver", TenantA)), services: services => services.AddSingleton<IFeatureDelivery>(delivery));
        var approver = new TestUser("approver", TenantA);
        var api = host.Lifecycle;
        using var scope = host.Tenant.BeginScope(Guid.Parse(TenantA));
        Task<FeatureApproval> Choose(string version, bool? allowed, long sequence, string feature = "link") =>
            api.DecideFeatureAsync(TenantA, Plugin, version, new(feature, allowed, "审批记录", sequence), approver, Ct).AsTask();
        Task<FeatureApproval?> Read(string version, string feature = "link") =>
            api.GetFeatureApprovalAsync(TenantA, Plugin, version, feature, Ct).AsTask();
        await Install(host, "1.0.0", Policy(FullPermissions, FullEgress));
        await api.EntitleAsync(TenantA, Plugin, "operator", Ct);
        await AssertCode(PlatformErrors.NotFound, () => api.DecideFeatureAsync(TenantB, Plugin, "1.0.0", new("link", true, "非法", 0), approver, Ct).AsTask());
        var first = await Choose("1.0.0", true, 0);
        Assert.Equal(first.Sequence, (await Choose("1.0.0", true, 1)).Sequence);
        await AssertCode(PlatformErrors.Conflict, () => Choose("1.0.0", false, 0));
        Assert.Null(await api.GetApprovedPermissionsAsync(TenantA, Plugin, "1.0.0", Ct));
        await AssertCode(LifecycleErrors.PermissionsUnapproved, () => api.ProvisionAsync(TenantA, Plugin, "operator", Ct).AsTask());
        await api.ApprovePermissionsAsync(TenantA, Plugin, "1.0.0", FullGrants(), approver, Ct);
        Assert.True((await Read("1.0.0"))!.Approved);
        await api.ProvisionAsync(TenantA, Plugin, "operator", Ct);
        await Install(host, "1.1.0", Policy(null, null));
        await api.UpgradeAsync(TenantA, Plugin, "1.0.0", "1.1.0", "operator", Ct);
        Assert.True((await Read("1.1.0"))!.Approved);
        Assert.Null(await Read("1.1.0", "inspect"));
        var deny = await Choose("1.1.0", false, 1);
        Assert.False(deny.Approved);
        Assert.True((await Read("1.0.0"))!.Approved);
        await Install(host, "2.0.0", Policy(null, null));
        Assert.Null((await Read("2.0.0"))!.Approved);
        await AssertCode(LifecycleErrors.PermissionsUnapproved, () => api.UpgradeAsync(TenantA, Plugin, "1.1.0", "2.0.0", "operator", Ct).AsTask());
        Assert.Equal("1.1.0", (await api.GetInstallAsync(TenantA, Plugin, Ct))!.Version);
        var required = await Choose("2.0.0", true, deny.Sequence);
        Assert.Equal("1.1.0", required.SourceVersion);
        Assert.NotNull(required.SourceRevision);
        await api.UpgradeAsync(TenantA, Plugin, "1.1.0", "2.0.0", "operator", Ct);
        await Install(host, "2.1.0", Policy(null, null));
        await AssertCode(LifecycleErrors.PermissionsUnapproved, () => api.UpgradeAsync(TenantA, Plugin, "2.0.0", "2.1.0", "operator", Ct).AsTask());
        var pending = await Choose("2.1.0", null, required.Sequence);
        Assert.Null((await Read("2.1.0"))!.Approved);
        await Choose("2.1.0", true, pending.Sequence);
        await api.UpgradeAsync(TenantA, Plugin, "2.0.0", "2.1.0", "operator", Ct);
        await Install(host, "2.2.0", Policy(null, null));
        await api.UpgradeAsync(TenantA, Plugin, "2.1.0", "2.2.0", "operator", Ct);
        await AssertCode(PlatformErrors.NotFound, () => Read("2.2.0"));
        Assert.True((await Read("2.1.0"))!.Approved);
        Assert.NotNull(await api.GetApprovedPermissionsAsync(TenantA, Plugin, "1.0.0", Ct));
        Assert.Equal("1", await LifecycleHost.ScalarAsync(postgres,
            "SELECT count(*)::text FROM pg_class WHERE relname='feature_approvals' AND relrowsecurity AND relforcerowsecurity", Ct));
    }
}
