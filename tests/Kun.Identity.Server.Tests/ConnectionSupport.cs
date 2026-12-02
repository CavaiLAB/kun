using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Kun.Identity.Server.Tests;

// 连接器代持授权（ADR-025）的测试支撑：登记配置的写法、进程内的假服务（回环、端口 0）、数 TCP 连接的陷阱与可编排的解析器。
// 测试不连公网：主机名都在 .test 下（系统解析不出来，解析器替身说了算），示例地址用文档保留段（192.0.2.0/24、198.51.100.0/24、203.0.113.0/24、2001:db8::/32）。
internal static class ConnectionSupport
{
    internal const string Prefix = "Identity:Connections:Connectors:";

    internal static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>一个连接器的配置项；<paramref name="extra"/> 的键相对这一项，值为 null 的去掉这个键。</summary>
    internal static Dictionary<string, string?> Entry(int index, string id, string resource, string issuer, params (string Key, string? Value)[] extra)
    {
        var at = Prefix + index.ToString(CultureInfo.InvariantCulture) + ":";
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [at + "Id"] = id,
            [at + "DisplayName"] = "示例服务",
            [at + "Resource"] = resource,
            [at + "Issuer"] = issuer,
            [at + "ClientId"] = "client-1"
        };
        foreach (var (key, value) in extra)
        {
            if (value is null) values.Remove(at + key);
            else values[at + key] = value;
        }
        return values;
    }

    internal static IConfiguration Settings(IEnumerable<KeyValuePair<string, string?>> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    internal static ConnectorRegistry Registry(bool allowLoopbackHttp, params Dictionary<string, string?>[] entries)
    {
        var values = entries.SelectMany(entry => entry).ToList();
        if (entries.Length > 0 && !values.Any(item => item.Key.Equals(ConnectorRegistry.LandingPathKey, StringComparison.OrdinalIgnoreCase)))
            values.Add(new KeyValuePair<string, string?>(ConnectorRegistry.LandingPathKey, "/account/connections"));
        return ConnectorRegistry.Read(Settings(values), allowLoopbackHttp);
    }

    internal static ConnectorEgress Egress(ConnectorRegistry registry, AccountsHost.CapturedLogs logs, FakeResolver? resolver = null,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? connect = null) =>
        new(registry, logs.CreateLogger(ConnectorEgress.LogCategory), resolver is null ? null : resolver.Resolve, connect);

    /// <summary>出网组件或核对抛的错误：错误码、原因类别与异常本身（ToString 是整条异常链）。</summary>
    internal static async Task<(string Code, string? Reason, Kun.Errors.ErrorException Error)> Failure(Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<Kun.Errors.ErrorException>(action);
        return (error.Error.Code.Code, ConnectorEgress.ReasonOf(error), error);
    }

    /// <summary>直接连到本机的某个端口，不管要连的是哪个地址：用来证明出网组件交给建连的就是核过的那个地址。</summary>
    internal static Func<IPEndPoint, CancellationToken, ValueTask<Stream>> RedirectTo(int port, ConcurrentQueue<IPEndPoint> seen, Func<IPEndPoint, bool>? fail = null) =>
        async (endpoint, ct) =>
        {
            seen.Enqueue(endpoint);
            if (fail?.Invoke(endpoint) == true) throw new SocketException((int)SocketError.ConnectionRefused);
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), ct);
            return new NetworkStream(socket, ownsSocket: true);
        };
}

/// <summary>可编排的解析器：按主机名与第几次解析给答案，记下每个名字被解析了几次；没编排的名字解析不出来。</summary>
internal sealed class FakeResolver
{
    private readonly ConcurrentDictionary<string, Func<int, string[]>> _answers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _calls = new(StringComparer.OrdinalIgnoreCase);

    internal void Map(string host, params string[] addresses) => _answers[host] = _ => addresses;

    /// <summary>按第几次解析（从 1 起）给答案。</summary>
    internal void Map(string host, Func<int, string[]> answer) => _answers[host] = answer;

    internal int Calls(string host) => _calls.GetValueOrDefault(host);

    internal int Total => _calls.Values.Sum();

    internal Task<IPAddress[]> Resolve(string host, CancellationToken ct)
    {
        var call = _calls.AddOrUpdate(host, 1, (_, count) => count + 1);
        return _answers.TryGetValue(host, out var answer)
            ? Task.FromResult(answer(call).Select(IPAddress.Parse).ToArray())
            : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));
    }
}

/// <summary>只数有没有人连上来的 TCP 端口：出网被拒时它一条连接都收不到。</summary>
internal sealed class TcpTrap : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private int _accepted;

    internal TcpTrap()
    {
        _listener.Start();
        _ = AcceptAsync();
    }

    internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    internal int Accepted => Volatile.Read(ref _accepted);

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                using var client = await _listener.AcceptTcpClientAsync();
                Interlocked.Increment(ref _accepted);
            }
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException or InvalidOperationException) { }
    }

    public void Dispose() => _listener.Stop();
}

/// <summary>进程内的假服务：Kestrel 监听 127.0.0.1 的随机端口，请求交给可替换的处理函数，记下每个请求的方法、路径、Host 与头。</summary>
internal sealed class FakeUpstream : IAsyncDisposable
{
    private WebApplication? _app;

    internal sealed record Seen(string Method, string Path, string Host, string ConnectionId, IReadOnlyDictionary<string, string> Headers);

    internal int Port { get; private set; }

    internal string Origin { get; private set; } = "";

    internal ConcurrentQueue<Seen> Requests { get; } = new();

    internal ConcurrentQueue<string?> ServerNames { get; } = new();

    internal Func<HttpContext, Task> Handle { get; set; } = http =>
    {
        http.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    };

    internal int Count(string path) => Requests.Count(seen => seen.Path == path);

    internal static async Task<FakeUpstream> StartAsync(X509Certificate2? certificate = null, IPAddress? listenAddress = null)
    {
        var upstream = new FakeUpstream();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(listenAddress ?? IPAddress.Loopback, 0, listener =>
        {
            if (certificate is not null)
            {
                listener.UseHttps(https => https.ServerCertificateSelector = (_, host) =>
                {
                    upstream.ServerNames.Enqueue(host);
                    return certificate;
                });
            }
        }));
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.Run(async http =>
        {
            upstream.Requests.Enqueue(new Seen(http.Request.Method, http.Request.Path + http.Request.QueryString, http.Request.Host.Value ?? "", http.Connection.Id,
                http.Request.Headers.ToDictionary(header => header.Key, header => header.Value.ToString(), StringComparer.OrdinalIgnoreCase)));
            await upstream.Handle(http);
        });
        await app.StartAsync(ConnectionSupport.Ct);
        upstream._app = app;
        upstream.Origin = app.Urls.Single();
        upstream.Port = new Uri(upstream.Origin).Port;
        return upstream;
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }
}

/// <summary>本机测试出口。只接到构造时给定的一个回环服务。</summary>
internal sealed class TestConnectorProxy : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly IPEndPoint _server;
    private readonly X509Certificate2? _certificate;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _run;
    internal ConcurrentQueue<IPEndPoint> Targets { get; } = new();
    internal ConcurrentQueue<IPEndPoint> Attempts { get; } = new();
    internal bool Deny { get; init; }
    internal ConcurrentQueue<string> ServerNames { get; } = new();
    internal Uri Address => _certificate is null ? new("http://" + _listener.LocalEndpoint)
        : new UriBuilder("https", "localhost", ((IPEndPoint)_listener.LocalEndpoint).Port).Uri;

    internal TestConnectorProxy(IPEndPoint server, X509Certificate2? certificate = null)
    {
        _server = server;
        _certificate = certificate;
        _listener = new TcpListener(server.Address, 0);
        _listener.Start();
        _run = RunAsync();
    }

    private async Task RunAsync()
    {
        var clients = new List<Task>();
        try
        {
            while (!_stop.IsCancellationRequested)
                clients.Add(ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        await Task.WhenAll(clients);
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var connection = client;
        var ct = _stop.Token;
        using var tls = _certificate is null ? null : new SslStream(connection.GetStream());
        Stream stream = tls is null ? connection.GetStream() : tls;
        try
        {
            if (tls is not null)
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, ct);
                ServerNames.Enqueue(tls.TargetHostName);
            }
            using var reader = new StreamReader(stream, System.Text.Encoding.ASCII, false, 1024, leaveOpen: true);
            var line = (await reader.ReadLineAsync(ct))?.Split(' ');
            if (line is not ["CONNECT", var authority, "HTTP/1.1"] || !IPEndPoint.TryParse(authority, out var destination) ||
                !IPAddress.IsLoopback(destination.Address) || destination.Port != _server.Port) return;
            while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }
            Attempts.Enqueue(destination);
            if (Deny)
            {
                await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
                return;
            }
            if (!destination.Equals(_server))
            {
                await stream.WriteAsync("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
                return;
            }
            Targets.Enqueue(destination);
            using var service = new TcpClient(_server.AddressFamily);
            await service.ConnectAsync(_server, ct);
            await stream.WriteAsync("HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray(), ct);
            var peer = service.GetStream();
            using var copy = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var outbound = stream.CopyToAsync(peer, copy.Token);
            var inbound = peer.CopyToAsync(stream, copy.Token);
            await Task.WhenAny(outbound, inbound);
            await copy.CancelAsync();
            try { await Task.WhenAll(outbound, inbound); } catch (OperationCanceledException) { }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or System.Security.Authentication.AuthenticationException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _run;
        _stop.Dispose();
    }
}
