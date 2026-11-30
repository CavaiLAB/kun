using Kun.Authorization.AspNetCore;
using Kun.Authorization.Rbac;
using Kun.Authorization.Rbac.Abstractions;

namespace Kun.Platform.Host;

internal sealed class AuthzHostModule : IPlatformHostModule
{
    public PlatformComponent Component { get; } = new("qian.authz", "Kun.Authorization.Rbac.AuthzComponent, Kun.Authorization.Rbac", activation => new AuthzPlugin(activation.Permissions), services =>
    {
        services.AddAppData<AuthzDbContext>(AuthzDbContext.Schema);
        // 配置了平台授权登录（platformRole）才有平台超管旁路与平台控制台的只读判定；登录凭据只在这里绑定。
        if (services.ConfigString("platformRole") is not null) services.AddData<PlatformAuthzDbContext>(AuthzDbContext.Schema, "PlatformAuthz");
    });

    public void Configure(PlatformHostComposition composition)
    {
        composition.AddEvents(events => events.RegisterAuthzEvents())
            .AddMediator(mediator => mediator.AddKunAuthzEvents())
            .MapEndpoints((routes, _) => routes.MapKunAuthz(http => PlatformHost.Scoped(http, "authz")));
    }
}
