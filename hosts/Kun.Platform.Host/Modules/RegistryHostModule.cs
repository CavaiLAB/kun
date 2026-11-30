using Kun.Registry;

namespace Kun.Platform.Host;

internal sealed class RegistryHostModule : IPlatformHostModule
{
    public PlatformComponent Component { get; } = new("qian.registry", "Kun.Registry.RegistryComponent, Kun.Registry", _ => new RegistryComponent(), services =>
    {
        services.AddAppData<RegistryDbContext>(RegistryDbContext.Schema);
        services.Services.AddSingleton(sp => sp.GetRequiredService<PlatformRuntime>().RegistryOptions);
    });

    public void Configure(PlatformHostComposition composition)
    {
        composition.AddEvents(events => events.RegisterRegistryEvents())
            .AddMediator(mediator => mediator.AddKunRegistryEvents());
    }
}
