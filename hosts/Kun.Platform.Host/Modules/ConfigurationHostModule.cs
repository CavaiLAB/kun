using Kun.Configuration.Platform;

namespace Kun.Platform.Host;

internal sealed class ConfigurationHostModule : IPlatformHostModule
{
    public PlatformComponent Component { get; } = new("qian.config", "Kun.Configuration.Platform.ConfigurationPlugin, Kun.Configuration.Platform", _ => new ConfigurationPlugin());
}
