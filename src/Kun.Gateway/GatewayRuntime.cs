using System.Collections.Frozen;
using Yarp.ReverseProxy.Model;

namespace Kun.Gateway;

internal sealed class GatewayRuntime(GatewayConfiguration configuration) : IGatewayService
{
    private int _active;
    private readonly FrozenDictionary<string, GatewayRouteBehavior> _routes =
        configuration.Routes.ToFrozenDictionary(route => route.Id, GatewayRouteBehavior.From, StringComparer.Ordinal);
    internal GatewayConfiguration Configuration { get; } = configuration;
    internal string SerializedConfiguration { get; } = GatewayConfigurationReader.Serialize(configuration);
    public bool IsReady => Volatile.Read(ref _active) == 1;
    public string AudienceFor(string clusterId) => Configuration.Clusters.SingleOrDefault(cluster => cluster.Id == clusterId)?.Id
        ?? throw new InvalidOperationException("目标 cluster 未登记。");
    /// <summary>按路由 id 取声明式路由的行为；不是本网关登记的路由时为 null。</summary>
    internal GatewayRouteBehavior? RouteFor(string routeId) => _routes.GetValueOrDefault(routeId);
    /// <summary>本次请求命中的代理路由的行为；命中的是宿主自己的端点或还没路由时为 null。只认路由匹配的结果，不看请求头。</summary>
    internal GatewayRouteBehavior? RouteFor(HttpContext http) =>
        http.GetEndpoint()?.Metadata.GetMetadata<RouteModel>() is { } route ? RouteFor(route.Config.RouteId) : null;
    internal void Activate()
    {
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0) throw new InvalidOperationException("网关组件已经挂载。");
    }
    internal void Deactivate() => Interlocked.Exchange(ref _active, 0);
}
