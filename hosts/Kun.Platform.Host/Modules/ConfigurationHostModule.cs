using Kun.Configuration.Platform;

namespace Kun.Platform.Host;

internal sealed class ConfigurationHostModule : IPlatformHostModule
{
    public PlatformComponent Component { get; } = new("kun.config", "Kun.Configuration.Platform.ConfigurationPlugin, Kun.Configuration.Platform", _ => new ConfigurationPlugin());
}
