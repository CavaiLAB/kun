using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Microsoft.Extensions.Logging;

namespace Kun.Identity.Server;

/// <summary>出网失败的原因类别：只进服务端日志，不进错误体。</summary>
internal static class EgressReasons
{
    internal const string InternalAddress = "internal_address";
    internal const string CloudMetadata = "cloud_metadata";
    internal const string EndpointNotAllowed = "endpoint_not_allowed";
    internal const string ProxyRequired = "egress_proxy_required";
    internal const string UpstreamFailed = "upstream_failed";
    internal const string ConnectTimeout = "connect_timeout";
    internal const string ResponseTimeout = "response_timeout";
    internal const string ResponseTooLarge = "response_too_large";
    internal const string ResponseEncoded = "response_encoded";
    internal const string ResponseInterrupted = "response_interrupted";
}

/// <summary>
/// 出网失败的原因类别，挂在 <see cref="ErrorException"/> 的内部异常上。消息里没有地址，也没有对方答复的原文：
/// HTTP 栈的异常不往下挂（它的消息可能带主机与端口，或者对方答复里的片段），只留它的类别名作 <paramref name="detail"/>。
/// </summary>
internal sealed class ConnectorEgressFailure(string reason, string? detail = null)
    : Exception("连接器出网失败：" + reason + (detail is null ? "" : "（" + detail + "）"))
{
    internal string Reason { get; } = reason;
}

/// <summary>
/// 连接器的出网组件（ADR-025 D25.13，契约草案第 7.7 节）：身份服务为连接器连对方的每一处——取资源元数据与授权服务器元数据、
/// 换令牌、刷新、吊销与代发——都走它。
/// <list type="bullet">
/// <item>每个连接器一个 <see cref="SocketsHttpHandler"/>，连接池不跨连接器：给 A 核过、靠 A 的放行名单连上的连接，B 的请求用不上，哪怕主机相同。</item>
/// <item>新建连接时在 <see cref="SocketsHttpHandler.ConnectCallback"/> 里自己解析主机、核这一次解析出的每个地址，再只连核过的地址；
/// HTTP 栈不再解析一次，解析与连接之间没有空子可钻（防 DNS 重绑定）。解析出的地址只要有一个不放行，整个请求不连（多条记录或轮换都绕不过）。
/// 复用的连接在建立时已经核过；连接最多用 5 分钟，之后重新解析、重新核。</item>
/// <item>每个连接器单独使用部署方配置的独立出口，通过 CONNECT 请求已经核过的 IP，隧道内按原主机名做 TLS。
/// 只有开发环境显式放行的本机回环可以直连。</item>
/// <item>不跟随重定向（取舍六），不带 Cookie，不发 <c>Accept-Encoding</c>、也不解压；不往外带追踪头；只说 HTTP/1.1，没有 HTTP/2 的连接合并。</item>
/// <item>不放行时抛 <see cref="ErrorException"/>（<see cref="IdentityErrors.ConnectionAddressNotAllowed"/>，502），错误体与日志里都没有地址；
/// 服务端日志只记连接器编号与原因类别。</item>
/// </list>
/// </summary>
internal sealed partial class ConnectorEgress : IDisposable
{
    /// <summary>日志类别。</summary>
    internal const string LogCategory = "Kun.Identity.Server.Connections";
    /// <summary>发往对方的固定 User-Agent。</summary>
    internal const string UserAgent = "Kun-Identity-Connector";
    /// <summary>建连的时限（契约草案第 7.6 节的提议：10 秒），含解析、核对、TCP 与 TLS 握手。</summary>
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    /// <summary>池里的一条连接最多用多久；过了重新解析、重新核。</summary>
    internal static readonly TimeSpan ConnectionLifetime = TimeSpan.FromMinutes(5);

    private readonly ConnectorRegistry _registry;
    private readonly ILogger _logger;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private readonly Func<IPEndPoint, CancellationToken, ValueTask<Stream>> _connect;
    private readonly ConcurrentDictionary<string, Channel> _channels;

    /// <param name="registry">连接器的登记。</param>
    /// <param name="logger">日志；只记连接器编号与原因类别。</param>
    /// <param name="resolve">测试注入点：解析主机名；缺省用系统的 DNS 解析。</param>
    /// <param name="connect">测试注入点：按核过的地址建 TCP 连接；缺省直接连这个地址。</param>
    internal ConnectorEgress(ConnectorRegistry registry, ILogger logger, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? connect = null)
    {
        _registry = registry;
        _logger = logger;
        _resolve = resolve ?? ((host, ct) => Dns.GetHostAddressesAsync(host, ct));
        _connect = connect ?? ConnectSocketAsync;
        _channels = new ConcurrentDictionary<string, Channel>(
            registry.All.Select(connector => new KeyValuePair<string, Channel>(connector.Id, Open(connector))),
            StringComparer.Ordinal);
    }

    private sealed record Channel(ConnectorRegistration Connector, SocketsHttpHandler Handler, HttpMessageInvoker Invoker, ConnectorProxy? Proxy);

    private Channel Open(ConnectorRegistration connector)
    {
        var proxy = _registry.EgressProxy is { } endpoint ? new ConnectorProxy(endpoint) : null;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = ConnectTimeout,
            PooledConnectionLifetime = ConnectionLifetime,
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            MaxResponseHeadersLength = 32,
            MaxResponseDrainSize = 0,
            SslOptions = ConnectorProxy.TlsOptions(),
            // 不往对方带 traceparent / tracestate：缺省的传播器会把进程里的追踪上下文写进出站请求。
            ActivityHeadersPropagator = null,
            ConnectCallback = (context, ct) => ConnectAsync(connector, proxy, context, ct)
        };
        return new Channel(connector, handler, new HttpMessageInvoker(handler, disposeHandler: true), proxy);
    }

    private Channel EnsureChannel(ConnectorRegistration connector)
    {
        if (!ReferenceEquals(_registry.Find(connector.Id), connector))
            throw new InvalidOperationException("连接器不在这份登记里。");
        if (_channels.TryGetValue(connector.Id, out var current) && ReferenceEquals(current.Connector, connector))
            return current;
        var created = Open(connector);
        while (true)
        {
            if (_channels.TryGetValue(connector.Id, out var existing))
            {
                if (ReferenceEquals(existing.Connector, connector))
                {
                    created.Invoker.Dispose();
                    return existing;
                }
                if (_channels.TryUpdate(connector.Id, created, existing))
                {
                    existing.Invoker.Dispose();
                    return created;
                }
            }
            else if (_channels.TryAdd(connector.Id, created))
            {
                return created;
            }
        }
    }

    /// <summary>测试用：这个连接器的连接池。</summary>
    internal SocketsHttpHandler HandlerOf(string connectorId) =>
        (_registry.Find(connectorId) is { } active ? EnsureChannel(active) : _channels[connectorId]).Handler;
    internal ConnectorProxy? ProxyOf(string connectorId) =>
        (_registry.Find(connectorId) is { } active ? EnsureChannel(active) : _channels[connectorId]).Proxy;

    /// <summary>
    /// 经这个连接器的连接池发请求，响应头到了就返回（响应体由调用方读，流式的代发也用它）。请求地址要合 <see cref="ConnectorRegistry.IsAllowedEndpoint"/>；
    /// 只说 HTTP/1.1；User-Agent 换成固定的。
    /// </summary>
    /// <exception cref="ErrorException">
    /// 地址不放行：<see cref="IdentityErrors.ConnectionAddressNotAllowed"/>；地址的 scheme 或形状不合规、连不上、TLS 失败、对方答复不合规：<see cref="PlatformErrors.BadGateway"/>；
    /// 建连超时：<see cref="PlatformErrors.GatewayTimeout"/>。原因类别在内部异常 <see cref="ConnectorEgressFailure"/> 上。
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> 取消了（调用方自己的时限或调用方断开）。</exception>
    internal async Task<HttpResponseMessage> SendAsync(ConnectorRegistration connector, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connector); ArgumentNullException.ThrowIfNull(request);
        var channel = EnsureChannel(connector);
        if (request.RequestUri is not { } uri || !_registry.IsAllowedEndpoint(uri)) throw Fail(PlatformErrors.BadGateway, EgressReasons.EndpointNotAllowed);
        request.Version = HttpVersion.Version11;
        request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        // Host 始终取请求地址本身，不允许调用方借自定义 Host 头改写 HTTP Host 或 TLS SNI。
        request.Headers.Host = null;
        request.Headers.UserAgent.Clear();
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        try
        {
            return await channel.Invoker.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException error) when (Refusal(error) is { } refused)
        {
            throw Fail(refused.Reason == EgressReasons.ProxyRequired ? PlatformErrors.BadGateway : IdentityErrors.ConnectionAddressNotAllowed, refused.Reason);
        }
        catch (HttpRequestException error)
        {
            // 只留类别名（解析、连接、TLS、协议错误……），原异常不挂。
            throw Fail(PlatformErrors.BadGateway, EgressReasons.UpstreamFailed, detail: error.HttpRequestError.ToString());
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // SocketsHttpHandler 的建连时限到了：调用方的令牌没取消；同样不挂 HTTP 栈异常。
            throw Fail(PlatformErrors.GatewayTimeout, EgressReasons.ConnectTimeout);
        }
        catch (OperationCanceledException)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    /// <summary>
    /// 发请求并把响应体整段读进来，适合元数据、换令牌、刷新、吊销这类小响应：<paramref name="timeout"/> 管从发出到响应体读完的全程，
    /// 响应体至多 <paramref name="maxBytes"/> 字节（声明的长度超了直接不读），带了 <c>Content-Encoding</c> 的不认（不解压，防解压炸弹）。
    /// 任何状态码都照常返回，由调用方判断。
    /// </summary>
    /// <exception cref="ErrorException">同 <see cref="SendAsync"/>；另有超时（<see cref="PlatformErrors.GatewayTimeout"/>）与响应体不合规（<see cref="PlatformErrors.BadGateway"/>）。</exception>
    internal async Task<EgressReply> FetchAsync(ConnectorRegistration connector, HttpRequestMessage request, int maxBytes, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        // 已完整缓冲的响应也可能直接归还连接。限量读取始终使用一次性连接。
        request.Headers.ConnectionClose = true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            using var response = await SendAsync(connector, request, deadline.Token).ConfigureAwait(false);
            var body = await ReadBodyAsync(response, maxBytes, deadline.Token).ConfigureAwait(false);
            return new EgressReply(response.StatusCode, response.Content.Headers.ContentType?.MediaType, body);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Fail(PlatformErrors.GatewayTimeout, EgressReasons.ResponseTimeout);
        }
        catch (OperationCanceledException)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    /// <summary>
    /// 只解析、核对，不连接：授权端点由浏览器去连，身份服务不连它，核对登记时同样看它的主机解析到哪里（ADR-025 §4.1 第 5 条）。
    /// </summary>
    /// <exception cref="ErrorException">地址不放行：<see cref="IdentityErrors.ConnectionAddressNotAllowed"/>；解析不出或主机名不合规：<see cref="PlatformErrors.BadGateway"/>。</exception>
    internal async Task CheckHostAsync(ConnectorRegistration connector, Uri uri, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connector); ArgumentNullException.ThrowIfNull(uri);
        _ = EnsureChannel(connector);
        if (!_registry.IsAllowedEndpoint(uri)) throw Fail(PlatformErrors.BadGateway, EgressReasons.EndpointNotAllowed);
        try
        {
            await ResolveCheckedAsync(connector, uri.IdnHost, uri.Scheme == Uri.UriSchemeHttp, cancellationToken).ConfigureAwait(false);
        }
        catch (AddressRefusedException refused)
        {
            throw Fail(IdentityErrors.ConnectionAddressNotAllowed, refused.Reason);
        }
        catch (SocketException error)
        {
            throw Fail(PlatformErrors.BadGateway, EgressReasons.UpstreamFailed, detail: error.SocketErrorCode.ToString());
        }
        catch (Exception error) when (error is ArgumentException or UriFormatException)
        {
            throw Fail(PlatformErrors.BadGateway, EgressReasons.EndpointNotAllowed);
        }
    }

    /// <summary>原因类别：出网组件抛的 <see cref="ErrorException"/> 带着它，别处来的返回 null。</summary>
    internal static string? ReasonOf(Exception error) => (error.InnerException as ConnectorEgressFailure)?.Reason;

    /// <summary>读响应体：至多 <paramref name="maxBytes"/> 字节，带 <c>Content-Encoding</c> 的不认，读到一半断了按对方出错。</summary>
    internal static async Task<byte[]> ReadBodyAsync(HttpResponseMessage response, int maxBytes, CancellationToken cancellationToken)
    {
        var encodings = response.Content.Headers.ContentEncoding;
        if (encodings.Count > 0 && encodings.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw Fail(PlatformErrors.BadGateway, EgressReasons.ResponseEncoded);
        if (response.Content.Headers.ContentLength > maxBytes) throw Fail(PlatformErrors.BadGateway, EgressReasons.ResponseTooLarge);
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > maxBytes) throw Fail(PlatformErrors.BadGateway, EgressReasons.ResponseTooLarge);
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }
        catch (Exception error) when (error is IOException or HttpRequestException)
        {
            // 取消或超时中止套接字读取时，部分平台会抛 IOException 而非 OperationCanceledException：先按取消抛出。
            cancellationToken.ThrowIfCancellationRequested();
            var detail = error switch
            {
                HttpRequestException http => http.HttpRequestError.ToString(),
                HttpIOException http => http.HttpRequestError.ToString(),
                _ => nameof(IOException)
            };
            throw Fail(PlatformErrors.BadGateway, EgressReasons.ResponseInterrupted, detail: detail);
        }
    }

    // ConnectCallback：SocketsHttpHandler 要新建连接时调它（关掉了代理，所以 DnsEndPoint 就是请求的主机，不是代理）。
    // 这一次解析出的地址全部核过才连；连的就是核过的地址对象，HTTP 栈不再解析。TLS 由 HTTP 栈在这条连接上按请求的主机名做 SNI 与证书校验。
    private async ValueTask<Stream> ConnectAsync(ConnectorRegistration connector, ConnectorProxy? proxy, SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        var plaintext = context.InitialRequestMessage.RequestUri!.Scheme == Uri.UriSchemeHttp;
        var addresses = await ResolveCheckedAsync(connector, endpoint.Host, plaintext, ct).ConfigureAwait(false);
        if (proxy is null && (!_registry.AllowLoopbackHttp || !addresses.All(IPAddress.IsLoopback)))
            throw new AddressRefusedException(EgressReasons.ProxyRequired);
        SocketException? failure = null;
        foreach (var address in addresses)
        {
            try
            {
                var target = new IPEndPoint(address, endpoint.Port);
                return proxy is null
                    ? await _connect(target, ct).ConfigureAwait(false)
                    : await proxy.OpenTunnelAsync(target, ct).ConfigureAwait(false);
            }
            catch (SocketException error) when (proxy is null) { failure = error; }
        }
        throw failure ?? new SocketException((int)SocketError.HostNotFound);
    }

    // 解析并核对：IP 字面量直接核（Uri 已经把十进制、八进制、十六进制与缩写的 IPv4 写法规范成点分四段），主机名经解析器。
    // 只要有一个地址不放行就整体拒绝；放行时按解析的顺序返回，IPv4 映射的 IPv6 换成 IPv4 去连（同一个目的地）。
    private async Task<IPAddress[]> ResolveCheckedAsync(ConnectorRegistration connector, string host, bool plaintext, CancellationToken ct)
    {
        var literal = host.Length > 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;
        IPAddress[] addresses = IPAddress.TryParse(literal, out var ip) ? [ip] : await _resolve(host, ct).ConfigureAwait(false);
        if (addresses.Length == 0) throw new SocketException((int)SocketError.HostNotFound);
        foreach (var address in addresses)
        {
            var verdict = connector.Addresses.Judge(address);
            if (verdict == AddressVerdict.Allowed && (!plaintext || IPAddress.IsLoopback(address))) continue;
            var reason = verdict == AddressVerdict.CloudMetadata ? EgressReasons.CloudMetadata : EgressReasons.InternalAddress;
            AddressRefused(_logger, connector.Id, reason);
            throw new AddressRefusedException(reason);
        }
        return [.. addresses.Select(address => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).Distinct()];
    }

    private static async ValueTask<Stream> ConnectSocketAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static AddressRefusedException? Refusal(Exception error)
    {
        for (var current = error.InnerException; current is not null; current = current.InnerException)
            if (current is AddressRefusedException refused) return refused;
        return null;
    }

    private static ErrorException Fail(ErrorCode code, string reason, string? detail = null) =>
        new(new Error(code), new ConnectorEgressFailure(reason, detail));

    // 地址不放行：ConnectCallback 里抛，HTTP 栈把它包进 HttpRequestException，SendAsync 再拆出来换成错误码。消息里没有地址。
    private sealed class AddressRefusedException(string reason) : Exception("连接器的地址不被允许。")
    {
        internal string Reason { get; } = reason;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var channel in _channels.Values)
        {
            channel.Invoker.Dispose();
            channel.Proxy?.Dispose();
        }
    }

    [LoggerMessage(EventId = 2401, Level = LogLevel.Warning, Message = "连接器 {ConnectorId} 的出网被地址规则拒绝，没有连接；Reason={Reason}")]
    private static partial void AddressRefused(ILogger logger, string connectorId, string reason);
}

/// <summary><see cref="ConnectorEgress.FetchAsync"/> 读回来的答复：状态码、媒体类型与响应体。</summary>
internal sealed record EgressReply(HttpStatusCode Status, string? MediaType, byte[] Body);
