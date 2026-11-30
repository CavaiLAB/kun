using System.Text;
using Kun.Core.MultiTenancy;
using Kun.Identity.Abstractions;
using Kun.Security;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    // 先以真实密码进入生产 SignInPipeline；这里只把认证结果接入测试宿主的 ICurrentUser，未从请求体生成身份。
    private protected static async Task<DirectoryCurrentUser> DirectoryUser(RunningApp host, string phone, string tenant)
    {
        using var proof = new AuthenticationProof(Encoding.UTF8.GetBytes(IdentityPassword));
        var login = await host.Identity.SignIn.SignInAsync(new LoginInput("web", Guid.Parse(tenant), null, null, proof) { Identifier = phone }, new LoginContext(null, null), Ct);
        Assert.True(login.Succeeded, login.Error?.Code.Code); var session = login.Session!; var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return new DirectoryCurrentUser(host.App.Services.GetRequiredService<ITenantContext>(), new Principal
        {
            Issuer = host.Identity.Issuer,
            Audience = [IdentityResource],
            Subject = session.PersonId.ToString("D"),
            Kind = PrincipalKind.User,
            TenantId = session.TenantId!.Value.ToString("D"),
            MembershipId = session.MembershipId!.Value.ToString("D"),
            IdentityRevision = session.IdentityRevision,
            Roles = [],
            Scope = "qian.api",
            SessionId = session.SessionId.ToString("D"),
            TokenId = Guid.NewGuid().ToString("D"),
            IssuedAt = now,
            NotBefore = now,
            ExpiresAt = now + 60
        });
    }
    private protected sealed class DirectoryCurrentUser(ITenantContext tenant, Principal principal) : ICurrentUser
    {
        internal Principal Snapshot { get; set; } = principal;
        public Principal Principal => Snapshot;
        public bool IsAuthenticated => tenant.TenantId?.ToString("D") == Snapshot.TenantId;
        public string UserId => Snapshot.Subject;
        public IReadOnlyList<string> Roles => Snapshot.Roles;
    }
    private protected sealed class DirectoryInvocationServices(IServiceProvider services, ICurrentUser user) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(ICurrentUser) ? user : services.GetService(serviceType);
    }
}
