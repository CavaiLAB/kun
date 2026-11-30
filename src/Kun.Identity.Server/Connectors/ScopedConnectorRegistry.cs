using Kun.Identity.Abstractions;
using Kun.Runtime;

namespace Kun.Identity.Server;

internal sealed class ScopedConnectorRegistry
{
    private readonly IdentityAccountContext _context;

    internal ScopedConnectorRegistry(IdentityAccountContext context)
    {
        _context = context;
    }

    // 连接器注册在运行时的 Identity.Connectors 注册表（R38），按当前租户上下文的 scope 解析，见 ConnectorFlowService。
    public IIdentityConnectorRegistry Connectors => new TenantConnectorView(this);

    // ---- 可见性 ----

    /// <summary>某租户（null 为全局）scope 下可见的连接器：租户 scope 的同名注册遮蔽全局项，restriction 过滤的与不存在的一样查不到。</summary>
    internal IIdentityConnectorRegistry ConnectorsIn(Guid? tenantId) =>
        (tenantId is { } id ? _context.Plugin.Scoped(new ScopeKey("tenant", id.ToString("D"))) : _context.Plugin).IdentityConnectors();

    // IIdentityService.Connectors：按当前租户上下文解析；Register 落在本组件的全局 scope（连接器组件请用自己的 ctx.IdentityConnectors()）。
    private sealed class TenantConnectorView(ScopedConnectorRegistry owner) : IIdentityConnectorRegistry
    {
        public IDisposable Register(string name, IIdentityConnector connector) => owner._context.Plugin.IdentityConnectors().Register(name, connector);
        public IIdentityConnector? Find(string name) => owner.ConnectorsIn(owner.CurrentTenantOrNull()).Find(name);
        public IReadOnlyList<ConnectorDescriptor> List() => owner.ConnectorsIn(owner.CurrentTenantOrNull()).List();
    }

    private Guid? CurrentTenantOrNull() => _context.Tenant.TenantId is { } id && id != Guid.Empty ? id : null;
}
