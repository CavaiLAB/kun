using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Kun.Errors;
using Microsoft.Extensions.Configuration;

namespace Kun.Identity.Server;

internal sealed record McpRunnerStatusView(
    string ConnectorId,
    string State,
    int? Pid,
    string? StartedAt,
    string? LastActiveAt,
    string? LastError);

/// <summary>
/// Kun 与服务器端受控代码包沙箱服务（<c>jx-mcp-runner</c>）的内部通信客户端。
/// 将 <c>npx</c> / <c>uvx</c> 代码包的预热、空闲状态查询及 JSON-RPC 调用转发至非特权隔离进程池。
/// </summary>
internal sealed class McpStdioRunnerClient : IDisposable
{
    internal const string UrlConfigKey = "Identity:Connectors:RunnerUrl";
    internal const string TokenConfigKey = "Identity:Connectors:RunnerToken";
    internal const string TokenFileConfigKey = "Identity:Connectors:RunnerTokenFile";

    private readonly Uri? _baseUri;
    private readonly string? _token;
    private readonly HttpClient _http;

    internal McpStdioRunnerClient(IConfiguration? configuration, HttpMessageHandler? handler = null)
    {
        var rawUrl = configuration?[UrlConfigKey] ?? Environment.GetEnvironmentVariable("JX_MCP_RUNNER_URL");
        var rawToken = configuration?[TokenConfigKey] ?? Environment.GetEnvironmentVariable("JX_MCP_RUNNER_TOKEN");
        var tokenFile = configuration?[TokenFileConfigKey];
        if (string.IsNullOrWhiteSpace(rawToken) && !string.IsNullOrWhiteSpace(tokenFile) && File.Exists(tokenFile))
        {
            rawToken = File.ReadAllText(tokenFile);
        }

        if (!string.IsNullOrWhiteSpace(rawUrl) && Uri.TryCreate(rawUrl.TrimEnd('/') + "/", UriKind.Absolute, out var parsed))
        {
            _baseUri = parsed;
        }
        _token = string.IsNullOrWhiteSpace(rawToken) ? null : rawToken.Trim();
        _http = handler is null
            ? new HttpClient { Timeout = TimeSpan.FromSeconds(45) }
            : new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(45) };
    }

    internal bool IsConfigured => _baseUri is not null && !string.IsNullOrEmpty(_token);

    internal async Task<IReadOnlyDictionary<string, McpRunnerStatusView>> ListStatusesAsync(CancellationToken ct)
    {
        if (!IsConfigured) return new Dictionary<string, McpRunnerStatusView>(StringComparer.Ordinal);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            using var req = CreateRequest(HttpMethod.Get, "v1/runners");
            using var res = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return new Dictionary<string, McpRunnerStatusView>(StringComparer.Ordinal);

            var body = await res.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var map = new Dictionary<string, McpRunnerStatusView>(StringComparer.Ordinal);
            if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    var parsed = ParseStatus(item);
                    if (!string.IsNullOrEmpty(parsed.ConnectorId))
                        map[parsed.ConnectorId] = parsed;
                }
            }
            return map;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new Dictionary<string, McpRunnerStatusView>(StringComparer.Ordinal);
        }
    }

    internal async Task<McpRunnerStatusView?> TryEnsureAsync(
        string connectorId,
        string installKind,
        string deploymentMode,
        StoredMcpConfig config,
        IReadOnlyDictionary<string, string> resolvedEnv,
        CancellationToken ct)
    {
        if (!IsConfigured) return null;
        var payload = BuildSpecObject(installKind, deploymentMode, config, resolvedEnv);
        using var req = CreateRequest(HttpMethod.Post, $"v1/runners/{Uri.EscapeDataString(connectorId)}/ensure");
        req.Content = new StringContent(JsonSerializer.Serialize(payload, OrgConsoleService.Json), Encoding.UTF8, "application/json");
        try
        {
            using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;
            var json = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            return ParseStatus(doc.RootElement);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    internal async Task<(HttpStatusCode Status, byte[] Body)> ForwardRpcAsync(
        string connectorId,
        string installKind,
        string deploymentMode,
        StoredMcpConfig config,
        IReadOnlyDictionary<string, string> resolvedEnv,
        byte[] rpcBody,
        CancellationToken ct)
    {
        if (!IsConfigured)
            throw IdentityAccountContext.Error(PlatformErrors.Unavailable);

        JsonElement rpcElement;
        try
        {
            using var rpcDoc = JsonDocument.Parse(rpcBody);
            rpcElement = rpcDoc.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw IdentityAccountContext.Error(PlatformErrors.InputInvalid);
        }

        var envelope = new
        {
            spec = BuildSpecObject(installKind, deploymentMode, config, resolvedEnv),
            rpc = rpcElement
        };

        using var req = CreateRequest(HttpMethod.Post, $"v1/runners/{Uri.EscapeDataString(connectorId)}/mcp");
        req.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(envelope, OrgConsoleService.Json));
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        HttpResponseMessage res;
        try
        {
            res = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw IdentityAccountContext.Error(PlatformErrors.GatewayTimeout);
        }
        catch (HttpRequestException)
        {
            throw IdentityAccountContext.Error(PlatformErrors.BadGateway);
        }

        using (res)
        {
            var bytes = await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.Accepted)
                return (HttpStatusCode.Accepted, []);
            if ((int)res.StatusCode is >= 200 and < 300)
                return (HttpStatusCode.OK, bytes);
            if (res.StatusCode == HttpStatusCode.BadRequest)
                throw IdentityAccountContext.Error(PlatformErrors.InputInvalid);
            throw IdentityAccountContext.Error(PlatformErrors.BadGateway);
        }
    }

    internal async Task TryRemoveAsync(string connectorId, CancellationToken ct)
    {
        if (!IsConfigured) return;
        try
        {
            using var req = CreateRequest(HttpMethod.Delete, $"v1/runners/{Uri.EscapeDataString(connectorId)}");
            using var _ = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // 沙箱服务离线时忽略清理失败
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePath)
    {
        var req = new HttpRequestMessage(method, new Uri(_baseUri!, relativePath));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }

    private static object BuildSpecObject(
        string installKind,
        string deploymentMode,
        StoredMcpConfig config,
        IReadOnlyDictionary<string, string> resolvedEnv) => new
        {
            command = config.Command ?? installKind,
            args = config.Args ?? [],
            deploymentMode = deploymentMode == "warm" ? "warm" : "on_demand",
            env = resolvedEnv
        };

    private static McpRunnerStatusView ParseStatus(JsonElement el) => new(
        ConnectorId: el.TryGetProperty("connectorId", out var id) ? id.GetString() ?? "" : "",
        State: el.TryGetProperty("state", out var st) ? st.GetString() ?? "sleeping" : "sleeping",
        Pid: el.TryGetProperty("pid", out var pid) && pid.ValueKind == JsonValueKind.Number ? pid.GetInt32() : null,
        StartedAt: el.TryGetProperty("startedAt", out var sa) && sa.ValueKind == JsonValueKind.String ? sa.GetString() : null,
        LastActiveAt: el.TryGetProperty("lastActiveAt", out var la) && la.ValueKind == JsonValueKind.String ? la.GetString() : null,
        LastError: el.TryGetProperty("lastError", out var le) && le.ValueKind == JsonValueKind.String ? le.GetString() : null);

    public void Dispose() => _http.Dispose();
}
