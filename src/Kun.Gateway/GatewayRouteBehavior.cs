using Microsoft.AspNetCore.Http.Features;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Model;

namespace Kun.Gateway;

/// <summary>
/// 一条声明式路由在网关上的额外行为（S1-GW-006）：只收访问令牌、流式转发、按路由的活动超时。宿主构建时由配置算出，之后不变。
/// </summary>
internal sealed record GatewayRouteBehavior(bool AccessTokenOnly, bool Streaming, TimeSpan? ActivityTimeout)
{
    /// <summary><see cref="GatewayRoute.Credential"/> 唯一的取值：只收 Authorization 头里的访问令牌。</summary>
    internal const string AccessToken = "access-token";

    /// <summary>流式路由活动超时的缺省值，10 分钟。</summary>
    internal static readonly TimeSpan StreamingActivityTimeout = TimeSpan.FromMinutes(10);

    internal static GatewayRouteBehavior From(GatewayRoute route) => new(route.Credential == AccessToken, route.Streaming,
        route.ActivityTimeoutSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null);

    /// <summary>
    /// 本路由要用的活动超时。路由上写了就用它；流式路由没写时取 10 分钟，cluster 上配得更长时沿用 cluster 的；
    /// 返回 <see langword="null"/> 表示沿用 cluster 的（<paramref name="cluster"/> 也是 null 时就是转发组件缺省的 100 秒）。
    /// </summary>
    internal TimeSpan? ActivityTimeoutFor(TimeSpan? cluster) => ActivityTimeout
        ?? (Streaming && (cluster is not { } current || current < StreamingActivityTimeout) ? StreamingActivityTimeout : null);

    /// <summary>
    /// 放在代理管线的最前面（选目标之前）：流式路由关掉响应缓冲；按路由换活动超时，只换本次请求用的 cluster 模型，
    /// 同一 cluster 上别的路由照旧用 cluster 的超时。之后的会话亲和、负载均衡、被动健康检查与转发都读换过的模型。
    /// </summary>
    internal static Task ApplyAsync(HttpContext context, RequestDelegate next, GatewayRuntime runtime)
    {
        if (runtime.RouteFor(context) is { } route && (route.Streaming || route.ActivityTimeout is not null))
        {
            // 宿主若在前面装了压缩一类会攒数据的中间件，关掉缓冲以后它也要逐块写出。
            if (route.Streaming) context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            var proxy = context.GetReverseProxyFeature();
            var cluster = proxy.Cluster;
            var current = cluster.Config.HttpRequest?.ActivityTimeout;
            if (route.ActivityTimeoutFor(current) is { } timeout && timeout != current)
                context.Features.Set<IReverseProxyFeature>(new ReverseProxyFeature
                {
                    Route = proxy.Route,
                    Cluster = new ClusterModel(cluster.Config with
                    {
                        HttpRequest = (cluster.Config.HttpRequest ?? ForwarderRequestConfig.Empty) with { ActivityTimeout = timeout }
                    }, cluster.HttpClient),
                    AllDestinations = proxy.AllDestinations,
                    AvailableDestinations = proxy.AvailableDestinations,
                    ProxiedDestination = proxy.ProxiedDestination
                });
        }
        return next(context);
    }
}
