using Kun.Core.MultiTenancy;
using Kun.Runtime;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    // 第 02 步的宿主开户器（Kun ITenantProvisioner）：武装后第一次被调用时撤下 audit，之后无操作；用来在超管旁路放行之后、第 03 步之前拿掉审计。
    private protected sealed class AuditWithdrawal : ITenantProvisioner
    {
        private PluginLoader? _loader; private int _withdrawals;
        internal int Withdrawals => Volatile.Read(ref _withdrawals);
        internal void Arm(PluginLoader loader) => _loader = loader;
        public async Task ProvisionAsync(TenantInfo tenant, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _loader, null) is not { } loader) return;
            await loader.UnmountAsync("audit", ScopeKey.Global, cancellationToken);
            Interlocked.Increment(ref _withdrawals);
        }
        public Task DeprovisionAsync(Guid tenantId, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
