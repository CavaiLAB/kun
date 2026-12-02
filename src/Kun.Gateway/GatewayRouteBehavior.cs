using Microsoft.AspNetCore.Authentication;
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

    // 入站凭据检查（UseKunGateway 里认证之前那一步）认出本次请求命中只收访问令牌的路由、清掉了会话主体时留的记号。
    // 键是私有对象：别的代码拿不到它，请求也带不进来，不会和别处的字符串键撞上。
    private static readonly object AccessTokenChecked = new();

    private static readonly Action<ILogger, string, Exception?> LogUnchecked = LoggerMessage.Define<string>(LogLevel.Error,
        new EventId(70, "AccessTokenRouteUnchecked"),
        "只收访问令牌的路由 {RouteId} 的请求没有经过网关的入站凭据检查，按 401 拒绝、不转发。这是宿主的中间件顺序不对：要先调 UseRouting，再调 UseKunGateway。");

    internal static GatewayRouteBehavior From(GatewayRoute route) => new(route.Credential == AccessToken, route.Streaming,
        route.ActivityTimeoutSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null);

    /// <summary>入站凭据检查认出本次请求命中只收访问令牌的路由时调用，留下记号；代理管线凭它确认会话 Cookie 没有参与认证。</summary>
    internal static void MarkAccessTokenChecked(HttpContext context) => context.Items[AccessTokenChecked] = AccessTokenChecked;

    /// <summary>入站凭据检查认出的不是只收访问令牌的路由时调用，去掉可能留着的记号。</summary>
    internal static void ClearAccessTokenChecked(HttpContext context) => context.Items.Remove(AccessTokenChecked);

    /// <summary>
    /// 本路由要用的活动超时。路由上写了就用它；流式路由没写时取 10 分钟，cluster 上配得更长时沿用 cluster 的；
    /// 返回 <see langword="null"/> 表示沿用 cluster 的（<paramref name="cluster"/> 也是 null 时就是转发组件缺省的 100 秒）。
    /// </summary>
    internal TimeSpan? ActivityTimeoutFor(TimeSpan? cluster) => ActivityTimeout
        ?? (Streaming && (cluster is not { } current || current < StreamingActivityTimeout) ? StreamingActivityTimeout : null);

    /// <summary>
    /// 放在代理管线的最前面（一定在路由之后、选目标之前）。只收访问令牌的路由，请求上没有入站凭据检查留的记号就按 401 拒绝、不转发：
    /// 宿主把 UseRouting 放在 UseKunGateway 之后时，那一步认不出路由，会话 Cookie 可能已经认出了人。
    /// 流式路由关掉响应缓冲；按路由换活动超时，只换本次请求用的 cluster 模型，同一 cluster 上别的路由照旧用 cluster 的超时。
    /// 之后的会话亲和、负载均衡、被动健康检查与转发都读换过的模型。
    /// </summary>
    internal static Task ApplyAsync(HttpContext context, RequestDelegate next, GatewayRuntime runtime, ILogger logger)
    {
        if (runtime.RouteFor(context) is not { } route) return next(context);
        if (route.AccessTokenOnly && !context.Items.ContainsKey(AccessTokenChecked))
        {
            // 日志只记配置里的路由 id，不记请求头。按访问令牌的方案质询：401 带 WWW-Authenticate: Bearer，响应体由错误中间件写成 ErrorDetail。
            LogUnchecked(logger, context.GetReverseProxyFeature().Route.Config.RouteId, null);
            return context.ChallengeAsync(GatewayHosting.ExternalScheme);
        }
        if (route.Streaming || route.ActivityTimeout is not null)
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
