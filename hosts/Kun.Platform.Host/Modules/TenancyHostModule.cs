using Kun.Tenancy;
using Kun.Tenancy.AspNetCore;

namespace Kun.Platform.Host;

internal sealed class TenancyHostModule : IPlatformHostModule
{
    public PlatformComponent Component { get; } = new("qian.tenancy", "Kun.Tenancy.TenancyComponent, Kun.Tenancy", _ => new TenancyComponent(),
        services => services.AddAppData<TenancyDbContext>(TenancyDbContext.Schema));

    public void Configure(PlatformHostComposition composition)
    {
        composition.AddEvents(events => events.RegisterTenancyEvents())
            .AddMediator(mediator => mediator.AddKunTenancyEvents())
            .AddOperations("/api/tenancy", (routes, runtime) => routes.MapKunTenancy(_ => runtime.Global("tenancy")));
    }
}
