using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using Kun.Identity.Abstractions;
using Npgsql;
using StackExchange.Redis;

namespace Kun.Identity.Server;

/// <summary>初始化向导实时连通性探测请求载荷。</summary>
/// <param name="Target">探测目标：<c>postgres</c>、<c>redis</c>、<c>storage</c> 或 <c>k3s</c>。</param>
/// <param name="SetupKey">远程初始化时附带的安装密钥。</param>
/// <param name="Postgres">PostgreSQL 参数。</param>
/// <param name="Redis">Redis 参数。</param>
/// <param name="Storage">对象存储参数。</param>
/// <param name="K3sApiServerUrl">K3s API Server 地址。</param>
public sealed record IdentitySetupProbeInput(
    [property: JsonPropertyName("target")] string? Target,
    [property: JsonPropertyName("setupKey")] string? SetupKey = null,
    [property: JsonPropertyName("postgres")] IdentityBootstrapPostgres? Postgres = null,
    [property: JsonPropertyName("redis")] IdentityBootstrapRedis? Redis = null,
    [property: JsonPropertyName("storage")] IdentityBootstrapObjectStorage? Storage = null,
    [property: JsonPropertyName("k3sApiServerUrl")] string? K3sApiServerUrl = null)
{
    /// <inheritdoc />
    public override string ToString() => $"IdentitySetupProbeInput(target={Target})";
}

/// <summary>初始化向导实时连通性探测结果。</summary>
/// <param name="Ok">连通是否成功。</param>
/// <param name="Target">探测目标。</param>
/// <param name="LatencyMs">探测耗时（毫秒）。</param>
/// <param name="Detail">脱敏后的结果摘要。</param>
public sealed record IdentitySetupProbeResult(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("target")] string Target,
    [property: JsonPropertyName("latencyMs")] long LatencyMs,
    [property: JsonPropertyName("detail")] string Detail);

/// <summary>首次初始化阶段的基础设施实时连通性探测器（带链路本地与云元数据网段 SSRF 防护）。</summary>
public static class IdentitySetupProber
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(4);

    /// <summary>对指定基础设施目标执行一次受控的短超时连通性探测。</summary>
    public static async Task<IdentitySetupProbeResult?> ProbeAsync(IdentitySetupProbeInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Target is not ("postgres" or "redis" or "storage" or "k3s"))
            return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(ProbeTimeout);
        var sw = Stopwatch.StartNew();
        try
        {
            return input.Target switch
            {
                "postgres" => await ProbePostgresAsync(input.Postgres, sw, cts.Token).ConfigureAwait(false),
                "redis" => await ProbeRedisAsync(input.Redis, sw, cts.Token).ConfigureAwait(false),
                "storage" => await ProbeStorageAsync(input.Storage, sw, cts.Token).ConfigureAwait(false),
                "k3s" => await ProbeK3sAsync(input.K3sApiServerUrl, sw, cts.Token).ConfigureAwait(false),
                _ => null
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new IdentitySetupProbeResult(false, input.Target, sw.ElapsedMilliseconds, "连接探测超时（4 秒）");
        }
    }

    /// <summary>根据引导配置构造 PostgreSQL 连接字符串。</summary>
    public static string BuildPostgresConnectionString(IdentityBootstrapPostgres pg, bool pooling = true)
    {
        ArgumentNullException.ThrowIfNull(pg);
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = pg.Host.Trim(),
            Port = pg.Port,
            Database = pg.Database.Trim(),
            Username = pg.Username.Trim(),
            Password = pg.Password ?? string.Empty,
            Pooling = pooling,
            Timeout = 5,
            SslMode = pg.SslMode switch
            {
                "disable" => SslMode.Disable,
                "require" => SslMode.Require,
                _ => SslMode.Prefer
            }
        };
        return builder.ConnectionString;
    }

    /// <summary>根据引导配置构造 StackExchange.Redis 连接串。</summary>
    public static string BuildRedisConnectionString(IdentityBootstrapRedis redis)
    {
        ArgumentNullException.ThrowIfNull(redis);
        var options = new ConfigurationOptions
        {
            AbortOnConnectFail = false,
            ConnectTimeout = 4000,
            SyncTimeout = 4000,
            Ssl = redis.UseTls == true
        };
        options.EndPoints.Add(redis.Host.Trim(), redis.Port);
        if (!string.IsNullOrEmpty(redis.Password))
            options.Password = redis.Password;
        if (redis.Database is >= 0)
            options.DefaultDatabase = redis.Database;
        return options.ToString();
    }

    private static async Task<IdentitySetupProbeResult> ProbePostgresAsync(
        IdentityBootstrapPostgres? pg,
        Stopwatch sw,
        CancellationToken ct)
    {
        if (pg is null || string.IsNullOrWhiteSpace(pg.Host) || pg.Port is < 1 or > 65535 ||
            string.IsNullOrWhiteSpace(pg.Database) || string.IsNullOrWhiteSpace(pg.Username))
        {
            return new IdentitySetupProbeResult(false, "postgres", 0, "PostgreSQL 连接参数不完整");
        }
        if (await IsRestrictedHostAsync(pg.Host.Trim(), ct).ConfigureAwait(false))
            return Restricted("postgres");

        try
        {
            await using var connection = new NpgsqlConnection(BuildPostgresConnectionString(pg, pooling: false));
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var command = new NpgsqlCommand("SELECT version()", connection);
            _ = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return new IdentitySetupProbeResult(true, "postgres", sw.ElapsedMilliseconds, $"PostgreSQL {connection.PostgreSqlVersion}");
        }
        catch (Exception ex) when (ex is NpgsqlException or SocketException or InvalidOperationException or TimeoutException)
        {
            return new IdentitySetupProbeResult(false, "postgres", sw.ElapsedMilliseconds, SanitizeError(ex));
        }
    }

    private static async Task<IdentitySetupProbeResult> ProbeRedisAsync(
        IdentityBootstrapRedis? redis,
        Stopwatch sw,
        CancellationToken ct)
    {
        if (redis is null || string.IsNullOrWhiteSpace(redis.Host) || redis.Port is < 1 or > 65535)
            return new IdentitySetupProbeResult(false, "redis", 0, "Redis 连接参数不完整");
        if (await IsRestrictedHostAsync(redis.Host.Trim(), ct).ConfigureAwait(false))
            return Restricted("redis");

        try
        {
            var options = ConfigurationOptions.Parse(BuildRedisConnectionString(redis));
            options.AbortOnConnectFail = true;
            await using var mux = await ConnectionMultiplexer.ConnectAsync(options).WaitAsync(ct).ConfigureAwait(false);
            var ping = await mux.GetDatabase().PingAsync().WaitAsync(ct).ConfigureAwait(false);
            return new IdentitySetupProbeResult(true, "redis", sw.ElapsedMilliseconds, $"PING {Math.Max(1, (long)ping.TotalMilliseconds)} ms");
        }
        catch (Exception ex) when (ex is RedisConnectionException or RedisException or SocketException or TimeoutException)
        {
            return new IdentitySetupProbeResult(false, "redis", sw.ElapsedMilliseconds, SanitizeError(ex));
        }
    }

    private static async Task<IdentitySetupProbeResult> ProbeStorageAsync(
        IdentityBootstrapObjectStorage? storage,
        Stopwatch sw,
        CancellationToken ct)
    {
        if (storage is null ||
            !Uri.TryCreate(storage.EndpointUrl.Trim(), UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme is not ("http" or "https") ||
            string.IsNullOrWhiteSpace(storage.Bucket))
        {
            return new IdentitySetupProbeResult(false, "storage", 0, "对象存储端点或存储桶参数不完整");
        }
        if (await IsRestrictedHostAsync(endpoint.Host, ct).ConfigureAwait(false))
            return Restricted("storage");

        var probeUri = storage.ForcePathStyle
            ? new Uri(endpoint, "/" + Uri.EscapeDataString(storage.Bucket.Trim()))
            : endpoint;

        return await ProbeHttpEndpointAsync("storage", probeUri, sw, ct).ConfigureAwait(false);
    }

    private static async Task<IdentitySetupProbeResult> ProbeK3sAsync(
        string? rawUrl,
        Stopwatch sw,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) ||
            !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme is not ("http" or "https"))
        {
            return new IdentitySetupProbeResult(false, "k3s", 0, "K3s API Server 地址无效");
        }
        if (await IsRestrictedHostAsync(endpoint.Host, ct).ConfigureAwait(false))
            return Restricted("k3s");

        var probeUri = new Uri(endpoint.GetLeftPart(UriPartial.Authority) + "/livez");
        return await ProbeHttpEndpointAsync("k3s", probeUri, sw, ct).ConfigureAwait(false);
    }

    private static async Task<IdentitySetupProbeResult> ProbeHttpEndpointAsync(
        string target,
        Uri uri,
        Stopwatch sw,
        CancellationToken ct)
    {
        try
        {
            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = ProbeTimeout
            };
            using var client = new HttpClient(handler) { Timeout = ProbeTimeout };
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            var ok = code is >= 200 and < 500;
            return new IdentitySetupProbeResult(ok, target, sw.ElapsedMilliseconds, $"HTTP {code}");
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or IOException)
        {
            return new IdentitySetupProbeResult(false, target, sw.ElapsedMilliseconds, SanitizeError(ex));
        }
    }

    private static IdentitySetupProbeResult Restricted(string target) =>
        new(false, target, 0, "目标地址属于受限链路本地或云元数据网段，已拒绝探测");

    private static async Task<bool> IsRestrictedHostAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal))
            return IsRestrictedAddress(literal);
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            return addresses.Length == 0 || addresses.Any(IsRestrictedAddress);
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static bool IsRestrictedAddress(IPAddress address)
    {
        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if (IPAddress.IsLoopback(normalized))
            return false;
        if (normalized.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = normalized.GetAddressBytes();
            // 169.254.0.0/16 云元数据与链路本地网段，以及 0.0.0.0/8 未指定网段。
            return (bytes[0] == 169 && bytes[1] == 254) || bytes[0] == 0;
        }
        if (normalized.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return normalized.IsIPv6LinkLocal || normalized.Equals(IPAddress.IPv6Any) || normalized.Equals(IPAddress.IPv6None);
        }
        return true;
    }

    private static string SanitizeError(Exception error)
    {
        var text = error.GetBaseException().Message;
        if (string.IsNullOrWhiteSpace(text)) return error.GetType().Name;
        var firstLine = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0].Trim();
        return firstLine.Length <= 160 ? firstLine : firstLine[..160];
    }
}
