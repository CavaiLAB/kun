using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;

namespace Kun.Identity.Server;

/// <summary>向部署方指定的出口申请 HTTP CONNECT 隧道。出口只收到已核对的数字地址与端口。</summary>
internal sealed class ConnectorProxy : IDisposable
{
    internal const string Section = "Identity:Connections:EgressProxy";
    private readonly Uri _proxy;
    internal SslClientAuthenticationOptions ProxyTls { get; }
    private readonly HttpMessageInvoker _transport;

    internal ConnectorProxy(Uri proxy)
    {
        _proxy = proxy;
        ProxyTls = TlsOptions();
        ProxyTls.TargetHost = proxy.IdnHost;
        ProxyTls.ApplicationProtocols = [SslApplicationProtocol.Http11];
        _transport = new HttpMessageInvoker(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            ActivityHeadersPropagator = null,
            MaxResponseHeadersLength = 8,
            MaxResponseDrainSize = 0,
            ConnectTimeout = ConnectorEgress.ConnectTimeout,
            ConnectCallback = (_, ct) => ConnectToProxyAsync(ct)
        });
    }

    internal static Uri? Read(IConfigurationSection? section)
    {
        if (section is null || !section.Exists()) return null;
        var text = section.Value;
        if (text is null || section.GetChildren().Any() || text.Length > 2048 ||
            text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '\\' or '?' or '#') ||
            !Uri.TryCreate(text, UriKind.Absolute, out var uri) || ConnectorRegistry.HasUserInfo(uri) ||
            !ConnectorRegistry.HasValidHost(uri) || uri.AbsolutePath != "/" || uri.Port is < 1 or > 65535 ||
            !(uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp &&
                IPAddress.TryParse(uri.IdnHost, out var loopback) && IPAddress.IsLoopback(loopback)) ||
            IPAddress.TryParse(uri.IdnHost, out var literal) && ConnectorAddressPolicy.IsCloudMetadata(literal))
            throw new InvalidOperationException(Section + " 要配置为 HTTPS 出口地址或本机回环 IP 的 HTTP 出口地址。");
        return uri;
    }

    internal static SslClientAuthenticationOptions TlsOptions() => new()
    {
        CertificateChainPolicy = new X509ChainPolicy
        {
            DisableCertificateDownloads = true,
            RevocationMode = X509RevocationMode.NoCheck,
            ApplicationPolicy = { new Oid("1.3.6.1.5.5.7.3.1") }
        }
    };

    internal async ValueTask<Stream> OpenTunnelAsync(IPEndPoint destination, CancellationToken ct)
    {
        // ConnectCallback 已为 HTTPS 出口完成第一层 TLS。CONNECT 的 Host 必须是目标 IP；
        // 交给常规 HTTPS 处理器会把这个头误用作出口自身的 SNI。
        using var request = new HttpRequestMessage(HttpMethod.Connect, new UriBuilder(Uri.UriSchemeHttp, _proxy.IdnHost, _proxy.Port).Uri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        request.Headers.Host = destination.ToString();
        var response = await _transport.SendAsync(request, ct).ConfigureAwait(false);
        try
        {
            if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException(HttpRequestError.ProxyTunnelError, "出口未建立连接。");
            // HTTP 栈把 200 CONNECT 的双向流从池中摘下。外层用它与原主机握手，关闭流时释放隧道。
            return await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async ValueTask<Stream> ConnectToProxyAsync(CancellationToken ct)
    {
        IPAddress[] addresses = IPAddress.TryParse(_proxy.IdnHost, out var literal)
            ? [literal] : await Dns.GetHostAddressesAsync(_proxy.IdnHost, ct).ConfigureAwait(false);
        if (addresses.Length == 0 || addresses.Any(ConnectorAddressPolicy.IsCloudMetadata))
            throw new HttpRequestException(HttpRequestError.ProxyTunnelError, "出口地址不可用。");
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        Stream? stream = null;
        try
        {
            await socket.ConnectAsync(addresses, _proxy.Port, ct).ConfigureAwait(false);
            stream = new NetworkStream(socket, ownsSocket: true);
            if (_proxy.Scheme == Uri.UriSchemeHttp) return stream;
            var tls = new SslStream(stream);
            stream = tls;
            await tls.AuthenticateAsClientAsync(ProxyTls, ct).ConfigureAwait(false);
            return tls;
        }
        catch
        {
            stream?.Dispose();
            socket.Dispose();
            throw;
        }
    }

    public void Dispose() => _transport.Dispose();
}
