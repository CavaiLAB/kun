using Kun.Configuration.Secrets;
using Kun.Lifecycle;

namespace Kun.Platform.Host;

internal sealed class LifecycleHostModule : IPlatformHostModule
{
    public PlatformComponent Component { get; } = new("qian.lifecycle", "Kun.Lifecycle.LifecycleComponent, Kun.Lifecycle", _ => new LifecycleComponent(), services =>
    {
        services.AddAppData<LifecycleDbContext>(LifecycleDbContext.Schema);
        services.Services.AddSingleton(sp => sp.GetRequiredService<PlatformRuntime>().LifecycleOptions);
    });

    public void Configure(PlatformHostComposition composition)
    {
        composition.AddEvents(events => events.RegisterLifecycleEvents())
            .AddMediator(mediator => mediator.AddKunLifecycleEvents())
            .AddSecretPolicy(Component.Plugin, (_, bindings) =>
            {
                bindings.Add(new SecretBinding("secretRef://platform/trust/platform", new KubernetesSecretLocation("qian", "trust-platform", "public-key")));
                return new SecretAccessPolicy("qian.lifecycle", [new("trust/*", "platform")], [new("trust/*", "platform")]);
            });
    }
}
