using System.Globalization;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;

namespace Kun.Gateway.Host;

/// <summary>将部署方为指定下游配置的空闲时间应用到实际转发器。</summary>
internal sealed class GatewayProxyTimeouts : IProxyConfigFilter
{
    private readonly Dictionary<string, TimeSpan> timeouts = new(StringComparer.Ordinal);

    internal GatewayProxyTimeouts(IConfigurationSection clusters)
    {
        foreach (var cluster in clusters.GetChildren())
        {
            if (cluster["ActivityTimeoutSeconds"] is not { } value) continue;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds is < 1 or > 3600)
                throw new InvalidOperationException(cluster.Path + ":ActivityTimeoutSeconds 必须是 1 到 3600 的整数。");
            timeouts.Add(cluster["Id"] ?? throw new InvalidOperationException("转发集群缺少 Id。"), TimeSpan.FromSeconds(seconds));
        }
    }

    public ValueTask<ClusterConfig> ConfigureClusterAsync(ClusterConfig cluster, CancellationToken cancel)
        => ValueTask.FromResult(timeouts.TryGetValue(cluster.ClusterId, out var timeout)
            ? cluster with { HttpRequest = (cluster.HttpRequest ?? new ForwarderRequestConfig()) with { ActivityTimeout = timeout } }
            : cluster);

    public ValueTask<RouteConfig> ConfigureRouteAsync(RouteConfig route, ClusterConfig? cluster, CancellationToken cancel)
        => ValueTask.FromResult(route);
}
