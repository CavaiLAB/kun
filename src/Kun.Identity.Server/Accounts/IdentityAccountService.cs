using Kun.Identity.Abstractions;
using Kun.Runtime;
using Kun.Security;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server;

// 每次挂载拥有独立的运行期服务。公共身份端口委托给账号、连接器与会话组件。
internal sealed class IdentityAccountService : IIdentityService, IDisposable
{
    internal IdentityAccountService(IPluginContext plugin, IdentityServerOptions options, ConnectionSecretAccess? connectionSecrets = null)
    {
        Context = new IdentityAccountContext(plugin, options);
        Sessions = new SessionCenterService(Context);
        Memberships = new MembershipProvisioner(Context);
        var credentials = new AccountCredentials(Context);
        OrgConsole = new OrgConsoleService(Context, credentials);
        Weaver = new WeaverConnectorRuntime(Context, OrgConsole);
        OrgConsole.WeaverRuntime = Weaver;
        Accounts = new AccountService(Context, Sessions, Memberships, credentials);
        Registry = new ScopedConnectorRegistry(Context);
        SignIn = new SignInPipelineService(Context, Sessions, credentials, Accounts, Registry);
        Directory = new DirectoryService(Context, credentials, Accounts);
        ConnectorFlows = new ConnectorFlowService(Context, Memberships, Accounts, Registry, SignIn);
        LoginMethods = new LoginMethodService(Context, SignIn, Registry);
        Enterprise = new EnterpriseProfileService(Context);
        Connections = new ConnectionService(Context, Sessions, plugin.Services.GetRequiredService<ConnectorRegistry>(),
            plugin.Services.GetRequiredService<ConnectorMetadataService>(), connectionSecrets,
            Context.ConnectionRevocationSignal);
    }

    private IdentityAccountContext Context { get; }
    internal OrgConsoleService OrgConsole { get; }
    internal WeaverConnectorRuntime Weaver { get; }
    internal SessionCenterService Sessions { get; }
    internal MembershipProvisioner Memberships { get; }
    internal AccountService Accounts { get; }
    internal ScopedConnectorRegistry Registry { get; }
    internal SignInPipelineService SignIn { get; }
    internal DirectoryService Directory { get; }
    internal ConnectorFlowService ConnectorFlows { get; }
    internal LoginMethodService LoginMethods { get; }
    internal EnterpriseProfileService Enterprise { get; }
    internal SystemSettingsService SystemSettings => Context.SystemSettings;
    internal ClusterObservabilityService ClusterObservability => Context.ClusterObservability;
    internal ConnectionService Connections { get; }

    /// <summary>租户的名称（确认页显示当前所进的工作空间用）；目录里查不到时为 null。</summary>
    internal async Task<string?> TenantNameAsync(Guid tenantId, CancellationToken ct) => (await Context.WorkspaceAsync(tenantId, ct, preferSpaceName: true).ConfigureAwait(false))?.Name;

    internal TimeProvider Clock { get => Context.Clock; set => Context.Clock = value; }
    internal Func<Guid> PersonIds { get => Context.PersonIds; set => Context.PersonIds = value; }
    public Principal? CurrentPrincipal => null;
    public IIdentityConnectorRegistry Connectors => Registry.Connectors;
    public Task<Person?> GetPersonAsync(Guid personId, CancellationToken cancellationToken = default)
        => Accounts.GetPersonAsync(personId, cancellationToken);
    public Task<Membership?> GetMembershipAsync(Guid membershipId, CancellationToken cancellationToken = default)
        => Accounts.GetMembershipAsync(membershipId, cancellationToken);
    public Task<bool> IsWorkspaceAdministratorAsync(Guid personId, CancellationToken cancellationToken = default)
        => OrgConsole.IsAdministratorAsync(Context.RequireTenant(), personId, cancellationToken);
    public Task<IReadOnlyList<Abstractions.Session>> ListSessionsAsync(Guid personId, CancellationToken cancellationToken = default)
        => Sessions.ListSessionsAsync(personId, cancellationToken);
    public Task RevokeSessionsAsync(SessionRevocation request, CancellationToken cancellationToken = default)
        => Sessions.RevokeSessionsAsync(request, cancellationToken);
    public void Dispose()
    {
        Weaver.Dispose();
        Connections.Dispose();
        Sessions.Dispose();
        LoginMethods.Dispose();
    }
}
