using System.Net;
using Yarp.ReverseProxy.Transforms;

namespace Kun.Gateway.Transforms;

/// <summary>
/// 流式路由（S1-GW-006）：下游的响应头一到就发给调用方，不等第一块响应体。转发组件缺省要等到第一块响应体才一起发出响应头，
/// SSE 的流可能很久才有第一个事件，调用方要先拿到状态码与 Content-Type。下游没有回应（连不上、超时）时不动，
/// 网关自己的 502 / 504 照旧由错误中间件写成 ErrorDetail；协议升级（101）也不动。
/// </summary>
internal sealed class StreamingResponseTransform : ResponseTransform
{
    internal static readonly StreamingResponseTransform Instance = new();

    public override async ValueTask ApplyAsync(ResponseTransformContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var response = context.HttpContext.Response;
        if (context.ProxyResponse is not { } proxied || proxied.StatusCode == HttpStatusCode.SwitchingProtocols || response.HasStarted) return;
        await response.StartAsync(context.CancellationToken).ConfigureAwait(false);
        await response.Body.FlushAsync(context.CancellationToken).ConfigureAwait(false);
    }
}
