using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Microsoft.Extensions.Logging;

namespace Kun.Identity.Server;

/// <summary>核对过的对方元数据（ADR-025 §4.1）：授权、换令牌、刷新与吊销只用这里的端点。</summary>
internal sealed class ConnectorMetadata
{
    /// <summary>授权服务器的 issuer，与登记的逐字节相同；发起连接时记进流程，回调时核对 <c>iss</c>。</summary>
    internal required string Issuer { get; init; }
    /// <summary>授权端点：浏览器去连，身份服务不连；它的主机解析到的地址同样核过。</summary>
    internal required Uri AuthorizationEndpoint { get; init; }
    /// <summary>令牌端点。</summary>
    internal required Uri TokenEndpoint { get; init; }
    /// <summary>吊销端点（RFC 7009）；对方没有就是 null。</summary>
    internal Uri? RevocationEndpoint { get; init; }
    /// <summary>对方声明授权响应带 <c>iss</c>（RFC 9207 的 <c>authorization_response_iss_parameter_supported</c>）。</summary>
    internal bool IssuerParameterSupported { get; init; }
    /// <summary>对方资源元数据的 <c>scopes_supported</c>；登记没写授权范围时照它选（ADR-025 §3.2）。</summary>
    internal ImmutableArray<string> ResourceScopes { get; init; } = [];
    /// <summary>授权服务器元数据的 <c>scopes_supported</c> 里有 <c>offline_access</c>。</summary>
    internal bool OfflineAccessSupported { get; init; }
    /// <summary>令牌端点的客户端认证方式：登记里写的，或者按对方元数据选出来的。</summary>
    internal required string TokenEndpointAuthMethod { get; init; }
    /// <summary>核对的时刻。</summary>
    internal required DateTimeOffset ValidatedAt { get; init; }
}

/// <summary>连接器最近一次核对的结果：列表与管理接口照它显示，列表本身不去对方取元数据。</summary>
internal enum ConnectorAvailability
{
    /// <summary>还没核对过。</summary>
    Unknown,
    /// <summary>最近一次核对通过。</summary>
    Available,
    /// <summary>最近一次核对没通过：现在连不了。</summary>
    Unavailable
}

/// <summary>核对不过的原因类别：只进服务端日志，不进错误体。</summary>
internal static class MetadataReasons
{
    internal const string ResourceMetadataUnavailable = "resource_metadata_unavailable";
    internal const string ResourceMetadataInvalid = "resource_metadata_invalid";
    internal const string ResourceMismatch = "resource_mismatch";
    internal const string IssuerNotListed = "issuer_not_listed";
    internal const string AuthorizationServerMetadataUnavailable = "authorization_server_metadata_unavailable";
    internal const string IssuerMismatch = "issuer_mismatch";
    internal const string PkceUnsupported = "pkce_s256_missing";
    internal const string EndpointInvalid = "endpoint_invalid";
    internal const string EndpointNotHttps = "endpoint_not_https";
    internal const string TokenAuthMethodUnsupported = "token_auth_method_unsupported";
    internal const string MetadataInvalid = "metadata_invalid";
    internal const string UpstreamRedirect = "upstream_redirect";
    internal const string UpstreamStatus = "upstream_status";
    internal const string ValidationTimeout = "validation_timeout";
    internal const string Stopped = "stopped";
}

/// <summary>
/// 核对连接器对方的元数据（ADR-025 §4.1，依据 MCP 2026-07-28 的授权一节）。全程走出网组件，每一次连接都照 D25.13 核地址。
/// <list type="number">
/// <item>资源元数据（RFC 9728）：先发一个不带令牌的 MCP 请求，取 401 质询里的 <c>resource_metadata</c>；没有就依次取路径插入式与根上的众所周知地址。
/// <c>resource</c> 要与登记的逐字节相同（取舍六，RFC 9728 §3.3）。</item>
/// <item>登记的 <c>Issuer</c> 要在 <c>authorization_servers</c> 里；照 MCP 的顺序取授权服务器元数据（RFC 8414 或 OIDC 发现），
/// <c>issuer</c> 要与登记的逐字节相同（RFC 8414 §3.3）。</item>
/// <item><c>code_challenge_methods_supported</c> 里要有 <c>S256</c>；授权、令牌、吊销端点都要合 HTTPS 规则（回环地址上的 HTTP 照 AllowLoopbackHttp）。</item>
/// <item>记下 <c>authorization_response_iss_parameter_supported</c> 与有没有吊销端点。</item>
/// <item>授权、令牌、吊销端点的主机照 D25.13 核：解析、核对，不连（授权端点由浏览器去连）。</item>
/// </list>
/// 结果缓存：通过的缓存一小时（提议），过期以后在下一次要用时重取；没通过的缓存 30 秒，期间不再去对方取（防有人反复发起把出网打满）。
/// 同一个连接器同一时间只核一次，别的调用等它的结果；核对有自己的时限，不随某个调用方断开而中止。
/// 没通过时抛 502：地址不放行是 <see cref="IdentityErrors.ConnectionAddressNotAllowed"/>，其余是 <see cref="PlatformErrors.BadGateway"/>；
/// 原因类别只进服务端日志（连接器编号与原因），不带地址，也不带对方答复的原文。
/// </summary>
internal sealed partial class ConnectorMetadataService : IDisposable
{
    /// <summary>核对通过的缓存时长（ADR-025 §4.1 的提议：一小时）。</summary>
    internal static readonly TimeSpan SuccessLifetime = TimeSpan.FromHours(1);
    /// <summary>核对没通过的缓存时长：这段时间里再要用，直接回同一个错误，不去对方取。</summary>
    internal static readonly TimeSpan FailureLifetime = TimeSpan.FromSeconds(30);
    /// <summary>一份元数据的大小上限。</summary>
    internal const int MaxDocumentBytes = 64 * 1024;

    private static readonly JsonDocumentOptions Json = new() { MaxDepth = 32, AllowDuplicateProperties = false };

    // 不带令牌的 MCP 请求：一条 initialize。要认人的服务在认证这一层就回 401，不看体；不认人的服务照常处理，体对它无害。
    private static readonly byte[] ProbeBody =
        "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-11-25\",\"capabilities\":{},\"clientInfo\":{\"name\":\"kun-identity\",\"version\":\"1\"}}}"u8.ToArray();

    private readonly ConnectorRegistry _registry;
    private readonly ConnectorEgress _egress;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<Entry>> _running = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopping = new();
    private int _disposed;

    internal ConnectorMetadataService(ConnectorRegistry registry, ConnectorEgress egress, ILogger logger, TimeProvider clock)
    {
        _registry = registry;
        _egress = egress;
        _logger = logger;
        _clock = clock;
    }

    /// <summary>每一次取元数据（响应体读完为止）的时限。</summary>
    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>一次核对的全程时限。</summary>
    internal TimeSpan ValidationTimeout { get; init; } = TimeSpan.FromSeconds(30);

    private sealed record Entry(ConnectorMetadata? Metadata, ErrorCode? Failure, DateTimeOffset Until);

    private sealed class MetadataRejected(string reason) : Exception("连接器的元数据没有核对过：" + reason)
    {
        internal string Reason { get; } = reason;
    }

    /// <summary>
    /// 取核对过的元数据：缓存没过期就用缓存，过期了或没核过就现在核。发起连接等要用到端点的地方调它。
    /// </summary>
    /// <exception cref="ErrorException">核对没通过：<see cref="IdentityErrors.ConnectionAddressNotAllowed"/> 或 <see cref="PlatformErrors.BadGateway"/>，都是 502。</exception>
    internal async Task<ConnectorMetadata> GetAsync(ConnectorRegistration connector, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connector);
        if (!ReferenceEquals(_registry.Find(connector.Id), connector))
            throw new InvalidOperationException("连接器不在这份登记里。");
        if (!_entries.TryGetValue(connector.Id, out var entry) || _clock.GetUtcNow() >= entry.Until)
            entry = await Refresh(connector).WaitAsync(cancellationToken).ConfigureAwait(false);
        return entry.Metadata ?? throw new ErrorException(new Error(entry.Failure!));
    }

    /// <summary>最近一次核对的结果，不去对方取；还没核过是 <see cref="ConnectorAvailability.Unknown"/>。</summary>
    internal ConnectorAvailability Availability(string connectorId) =>
        !_entries.TryGetValue(connectorId, out var entry) ? ConnectorAvailability.Unknown
        : entry.Metadata is null ? ConnectorAvailability.Unavailable : ConnectorAvailability.Available;

    private Task<Entry> Refresh(ConnectorRegistration connector)
    {
        lock (_running)
        {
            if (_entries.TryGetValue(connector.Id, out var fresh) && _clock.GetUtcNow() < fresh.Until) return Task.FromResult(fresh);
            if (_running.TryGetValue(connector.Id, out var running)) return running;
            var task = RunAsync(connector);
            _running[connector.Id] = task;
            return task;
        }
    }

    private async Task<Entry> RunAsync(ConnectorRegistration connector)
    {
        // 先让出：登记进 _running 的那段持着锁，核对本身不在锁里跑；收尾要的锁也因此一定在登记之后才拿得到。
        await Task.Yield();
        try
        {
            var entry = await ValidateAsync(connector).ConfigureAwait(false);
            _entries[connector.Id] = entry;
            return entry;
        }
        finally
        {
            lock (_running) _running.Remove(connector.Id);
        }
    }

    private async Task<Entry> ValidateAsync(ConnectorRegistration connector)
    {
        string reason;
        var failure = PlatformErrors.BadGateway;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            deadline.CancelAfter(ValidationTimeout);
            var metadata = await DiscoverAsync(connector, deadline.Token).ConfigureAwait(false);
            Validated(_logger, connector.Id);
            return new Entry(metadata, null, metadata.ValidatedAt + SuccessLifetime);
        }
        catch (MetadataRejected rejected) { reason = rejected.Reason; }
        catch (ErrorException error)
        {
            reason = ConnectorEgress.ReasonOf(error) ?? EgressReasons.UpstreamFailed;
            if (error.Error.Code == IdentityErrors.ConnectionAddressNotAllowed) failure = IdentityErrors.ConnectionAddressNotAllowed;
        }
        catch (OperationCanceledException) { reason = _stopping.IsCancellationRequested ? MetadataReasons.Stopped : MetadataReasons.ValidationTimeout; }
        catch (ObjectDisposedException) { reason = MetadataReasons.Stopped; }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException) { reason = EgressReasons.UpstreamFailed; }
        NotValidated(_logger, connector.Id, reason);
        return new Entry(null, failure, _clock.GetUtcNow() + FailureLifetime);
    }

    private async Task<ConnectorMetadata> DiscoverAsync(ConnectorRegistration connector, CancellationToken ct)
    {
        ImmutableArray<string> resourceScopes;
        using (var resource = await ResourceMetadataAsync(connector, ct).ConfigureAwait(false))
        {
            var document = resource.RootElement;
            if (Text(document, "resource") != connector.Resource) throw new MetadataRejected(MetadataReasons.ResourceMismatch);
            if (Strings(document, "authorization_servers") is not { } servers || !servers.Contains(connector.Issuer, StringComparer.Ordinal))
                throw new MetadataRejected(MetadataReasons.IssuerNotListed);
            var scopes = Strings(document, "scopes_supported") ?? [];
            if (!scopes.All(ConnectorRegistry.IsScopeToken)) throw new MetadataRejected(MetadataReasons.MetadataInvalid);
            resourceScopes = [.. scopes.Distinct(StringComparer.Ordinal)];
        }

        using var server = await FirstDocumentAsync(connector, WellKnownAuthorizationServer(connector.IssuerUri),
            MetadataReasons.AuthorizationServerMetadataUnavailable, ct).ConfigureAwait(false);
        var metadata = server.RootElement;
        if (Text(metadata, "issuer") != connector.Issuer) throw new MetadataRejected(MetadataReasons.IssuerMismatch);
        if (Strings(metadata, "code_challenge_methods_supported") is not { } methods || !methods.Contains("S256", StringComparer.Ordinal))
            throw new MetadataRejected(MetadataReasons.PkceUnsupported);
        var authorization = Endpoint(metadata, "authorization_endpoint", required: true)!;
        var token = Endpoint(metadata, "token_endpoint", required: true)!;
        var revocation = Endpoint(metadata, "revocation_endpoint", required: false);
        var issuerParameter = Flag(metadata, "authorization_response_iss_parameter_supported");
        var method = AuthMethod(connector, Strings(metadata, "token_endpoint_auth_methods_supported"));
        var offline = Strings(metadata, "scopes_supported")?.Contains("offline_access", StringComparer.Ordinal) == true;

        // 端点的主机照 D25.13 核：令牌端点与吊销端点以后由身份服务去连（建连时出网组件还会按那一次的解析再核），授权端点由浏览器去连。
        await _egress.CheckHostAsync(connector, authorization, ct).ConfigureAwait(false);
        await _egress.CheckHostAsync(connector, token, ct).ConfigureAwait(false);
        if (revocation is not null) await _egress.CheckHostAsync(connector, revocation, ct).ConfigureAwait(false);

        return new ConnectorMetadata
        {
            Issuer = connector.Issuer,
            AuthorizationEndpoint = authorization,
            TokenEndpoint = token,
            RevocationEndpoint = revocation,
            IssuerParameterSupported = issuerParameter,
            ResourceScopes = resourceScopes,
            OfflineAccessSupported = offline,
            TokenEndpointAuthMethod = method,
            ValidatedAt = _clock.GetUtcNow()
        };
    }

    private async Task<JsonDocument> ResourceMetadataAsync(ConnectorRegistration connector, CancellationToken ct)
    {
        var location = await ChallengeAsync(connector, ct).ConfigureAwait(false);
        return await FirstDocumentAsync(connector, location is not null ? [location] : WellKnownResource(connector.ResourceUri),
            MetadataReasons.ResourceMetadataUnavailable, ct).ConfigureAwait(false);
    }

    // 不带令牌的 MCP 请求：只看状态码与质询头，不读响应体（不认人的服务可能回一条长流）。不是 401、或质询里没有 resource_metadata，退回众所周知地址。
    // resource_metadata 是对方给的地址，同样要合 HTTPS 规则，取它时照样经出网组件核地址。
    private async Task<Uri?> ChallengeAsync(ConnectorRegistration connector, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, connector.ResourceUri) { Content = new ByteArrayContent(ProbeBody) };
        request.Headers.ConnectionClose = true;
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        HttpResponseMessage response;
        try
        {
            response = await _egress.SendAsync(connector, request, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MetadataRejected(EgressReasons.ResponseTimeout);
        }
        using (response)
        {
            if (response.StatusCode != HttpStatusCode.Unauthorized) return null;
            string? value = null;
            foreach (var challenge in response.Headers.WwwAuthenticate)
            {
                if (!challenge.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)) continue;
                if ((value = AuthParameter(challenge.Parameter, "resource_metadata")) is not null) break;
            }
            if (value is null) return null;
            if (value.Length > 2048 || value.Any(character => char.IsControl(character) || char.IsWhiteSpace(character) || character is '\\' or '#') ||
                !Uri.TryCreate(value, UriKind.Absolute, out var uri) || !_registry.IsAllowedEndpoint(uri))
                throw new MetadataRejected(MetadataReasons.ResourceMetadataInvalid);
            return uri;
        }
    }

    // 依次取候选地址：4xx 换下一个；3xx（不跟随重定向）、5xx 与 200 以外的 2xx 直接算没通过；200 而体不是 JSON 对象（比如单页应用的兜底页）换下一个。
    // 第一份 JSON 对象就是要核的那份，核不过不再往下找。JSON 里同名字段重复出现按不合规处理，免得两份解析各取一个。
    private async Task<JsonDocument> FirstDocumentAsync(ConnectorRegistration connector, IReadOnlyList<Uri> candidates, string missing, CancellationToken ct)
    {
        foreach (var candidate in candidates)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, candidate);
            request.Headers.Accept.ParseAdd("application/json");
            var reply = await _egress.FetchAsync(connector, request, MaxDocumentBytes, RequestTimeout, ct).ConfigureAwait(false);
            var status = (int)reply.Status;
            if (status is >= 300 and < 400) throw new MetadataRejected(MetadataReasons.UpstreamRedirect);
            if (status is >= 400 and < 500) continue;
            if (reply.Status != HttpStatusCode.OK) throw new MetadataRejected(MetadataReasons.UpstreamStatus);
            if (Parse(reply.Body) is { } document) return document;
        }
        throw new MetadataRejected(missing);
    }

    private static JsonDocument? Parse(byte[] body)
    {
        try
        {
            // JsonDocument 按需解码。先在这个边界验证字符串，避免稍后读取字段时漏出解码异常。
            var reader = new Utf8JsonReader(body, new JsonReaderOptions { MaxDepth = Json.MaxDepth });
            while (reader.Read())
                if (reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName) _ = reader.GetString();
            var document = JsonDocument.Parse(body, Json);
            if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
            document.Dispose();
        }
        catch (JsonException) { }
        catch (InvalidOperationException) { throw new MetadataRejected(MetadataReasons.MetadataInvalid); }
        return null;
    }

    /// <summary>RFC 9728 §3.1 的众所周知地址：有路径时先取路径插入式，再取根上的（MCP 2026-07-28 的顺序）。</summary>
    internal static Uri[] WellKnownResource(Uri resource)
    {
        var origin = resource.GetLeftPart(UriPartial.Authority);
        var root = new Uri(origin + "/.well-known/oauth-protected-resource");
        var path = resource.AbsolutePath;
        return path is "" or "/" ? [root] : [new Uri(origin + "/.well-known/oauth-protected-resource" + path), root];
    }

    /// <summary>
    /// 授权服务器元数据的众所周知地址，按 MCP 2026-07-28 的顺序：issuer 带路径时依次是 RFC 8414 的路径插入式、OIDC 发现的路径插入式、OIDC 发现的路径追加式；
    /// 不带路径时是 RFC 8414 与 OIDC 发现的两个根地址。路径结尾的斜杠先去掉（RFC 8414 §3.1）。
    /// </summary>
    internal static Uri[] WellKnownAuthorizationServer(Uri issuer)
    {
        var origin = issuer.GetLeftPart(UriPartial.Authority);
        var path = issuer.AbsolutePath.TrimEnd('/');
        return path.Length == 0
            ? [new Uri(origin + "/.well-known/oauth-authorization-server"), new Uri(origin + "/.well-known/openid-configuration")]
            : [new Uri(origin + "/.well-known/oauth-authorization-server" + path), new Uri(origin + "/.well-known/openid-configuration" + path),
                new Uri(origin + path + "/.well-known/openid-configuration")];
    }

    /// <summary>从质询的参数里取一个 auth-param（RFC 9110 §11.2：token = token / quoted-string，逗号分隔），名字不分大小写；没有或写法不对返回 null。</summary>
    internal static string? AuthParameter(string? parameters, string name)
    {
        if (string.IsNullOrEmpty(parameters)) return null;
        var i = 0;
        while (i < parameters.Length)
        {
            while (i < parameters.Length && parameters[i] is ' ' or '\t' or ',') i++;
            if (i == parameters.Length) break;
            var start = i;
            while (i < parameters.Length && IsTokenCharacter(parameters[i])) i++;
            if (i == start) return null;
            var key = parameters[start..i];
            while (i < parameters.Length && parameters[i] is ' ' or '\t') i++;
            if (i == parameters.Length || parameters[i] != '=') return null;
            i++;
            while (i < parameters.Length && parameters[i] is ' ' or '\t') i++;
            string value;
            if (i < parameters.Length && parameters[i] == '"')
            {
                var builder = new StringBuilder();
                for (i++; i < parameters.Length && parameters[i] != '"'; i++)
                {
                    if (parameters[i] == '\\' && i + 1 < parameters.Length) i++;
                    builder.Append(parameters[i]);
                }
                if (i == parameters.Length) return null;
                i++;
                value = builder.ToString();
            }
            else
            {
                var valueStart = i;
                while (i < parameters.Length && IsTokenCharacter(parameters[i])) i++;
                value = parameters[valueStart..i];
            }
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase)) return value;
        }
        return null;
    }

    private static bool IsTokenCharacter(char character) =>
        char.IsAsciiLetterOrDigit(character) || character is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';

    private Uri? Endpoint(JsonElement metadata, string name, bool required)
    {
        if (!metadata.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null && !required)
            return required ? throw new MetadataRejected(MetadataReasons.EndpointInvalid) : null;
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= 2048 } text ||
            text.Any(character => char.IsControl(character) || char.IsWhiteSpace(character) || character is '\\' or '#') ||
            !Uri.TryCreate(text, UriKind.Absolute, out var uri) || ConnectorRegistry.HasUserInfo(uri) || !ConnectorRegistry.HasValidHost(uri))
            throw new MetadataRejected(MetadataReasons.EndpointInvalid);
        return _registry.IsAllowedEndpoint(uri) ? uri : throw new MetadataRejected(MetadataReasons.EndpointNotHttps);
    }

    private static string? Text(JsonElement metadata, string name) =>
        metadata.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string[]? Strings(JsonElement metadata, string name)
    {
        if (!metadata.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 256) throw new MetadataRejected(MetadataReasons.MetadataInvalid);
        var items = new List<string>(value.GetArrayLength());
        foreach (var item in value.EnumerateArray())
            items.Add(item.ValueKind == JsonValueKind.String ? item.GetString()! : throw new MetadataRejected(MetadataReasons.MetadataInvalid));
        return [.. items];
    }

    private static bool Flag(JsonElement metadata, string name) => metadata.TryGetProperty(name, out var value) && value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw new MetadataRejected(MetadataReasons.MetadataInvalid)
    };

    // 令牌端点的客户端认证：登记里写了就用它，对方元数据列了方式而不含它算没通过；没写时，公开客户端是 none（对方明确列了方式时也要含 none），
    // 带密钥的优先 client_secret_basic、其次 client_secret_post（对方没列时按 RFC 8414 的缺省 client_secret_basic）。
    private static string AuthMethod(ConnectorRegistration connector, string[]? supported)
    {
        if (connector.TokenEndpointAuthMethod is { } configured)
            return supported is null || supported.Contains(configured, StringComparer.Ordinal) ? configured : throw new MetadataRejected(MetadataReasons.TokenAuthMethodUnsupported);
        if (connector.ClientSecretRef is null)
            return supported is null || supported.Contains("none", StringComparer.Ordinal) ? "none" : throw new MetadataRejected(MetadataReasons.TokenAuthMethodUnsupported);
        var available = supported ?? ["client_secret_basic"];
        if (available.Contains("client_secret_basic", StringComparer.Ordinal)) return "client_secret_basic";
        if (available.Contains("client_secret_post", StringComparer.Ordinal)) return "client_secret_post";
        throw new MetadataRejected(MetadataReasons.TokenAuthMethodUnsupported);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stopping.Cancel();
        _stopping.Dispose();
    }

    [LoggerMessage(EventId = 2402, Level = LogLevel.Information, Message = "连接器 {ConnectorId} 的登记核对通过，元数据缓存一小时")]
    private static partial void Validated(ILogger logger, string connectorId);

    [LoggerMessage(EventId = 2403, Level = LogLevel.Warning, Message = "连接器 {ConnectorId} 的登记没有核对过，现在连不了；Reason={Reason}")]
    private static partial void NotValidated(ILogger logger, string connectorId, string reason);
}
