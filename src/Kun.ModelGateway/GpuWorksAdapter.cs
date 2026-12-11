using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kun.Errors;

namespace Kun.ModelGateway;

internal sealed record GpuWorksDeployment(long Id, string Name, string ServedName, string State, int DesiredReplicas, int ReadyReplicas)
{
    public string Health => ReadyReplicas > 0 && ReadyReplicas >= DesiredReplicas ? "healthy" : "degraded";
    public string? ModelName { get; init; }
    public string? Engine { get; init; }
    public string? Image { get; init; }
    public string[]? NodeNames { get; init; }
    public long? GpusPerReplica { get; init; }
    public long? VramLimitBytes { get; init; }
    public string? PlacementStrategy { get; init; }
    public string? CreatedAt { get; init; }
}

internal sealed record GpuWorksUsageRow(string ServedName, long Requests, long InputTokens, long OutputTokens, long NoUsage);
internal sealed record GpuWorksDayUsage(DateTimeOffset From, DateTimeOffset To, IReadOnlyList<GpuWorksUsageRow> Rows);

// 写操作的契约。GPUWorks 管理令牌由平台解析，幂等键留在 Kun 的管理边界。
internal interface IModelDeploymentAdapter
{
    Task<GpuWorksDeployment> DeployAsync(JsonElement request, CancellationToken ct);
    Task<GpuWorksDeployment> ScaleAsync(long deploymentId, int replicas, CancellationToken ct);
    Task RetireAsync(long deploymentId, bool delete, CancellationToken ct);
}

internal sealed partial class GpuWorksAdapter(
    IHttpClientFactory clients,
    ModelUpstreamBinding management,
    Func<HttpRequestMessage, ModelUpstreamBinding, CancellationToken, Task> authorize)
{
    private const int PageSize = 100;

    internal async Task CheckVersionAsync(CancellationToken ct)
    {
        var health = await ReadAsync("/healthz", ct, authenticated: false).ConfigureAwait(false);
        if (!health.TryGetProperty("version", out var value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not { } version || !version.StartsWith("v26.12.", StringComparison.Ordinal))
            throw Unavailable();
    }

    internal async Task<IReadOnlyList<GpuWorksDeployment>> ListDeploymentsAsync(CancellationToken ct)
    {
        await CheckVersionAsync(ct).ConfigureAwait(false);
        var deployments = new Dictionary<long, GpuWorksDeployment>();
        for (var page = 1; ; page++)
        {
            var result = await ReadAsync(FormattableString.Invariant($"/api/v1/deployments?page={page}&page_size={PageSize}"), ct).ConfigureAwait(false);
            try
            {
                var rows = result.GetProperty("items");
                var total = result.GetProperty("total").GetInt32();
                if (total < 0 || rows.GetArrayLength() > PageSize)
                    throw new JsonException();
                foreach (var row in rows.EnumerateArray())
                {
                    var deployment = ParseDeployment(row);
                    deployments[deployment.Id] = deployment;
                }
                // 支持最后一页加载期间出现的删除。持续变化时限制请求数。
                if (rows.GetArrayLength() < PageSize || page * PageSize >= total) break;
                if (page >= 100) throw new JsonException();
            }
            catch (Exception e) when (InvalidResponse(e))
            {
                throw Unavailable();
            }
        }
        return deployments.Values.ToArray();
    }

    internal async Task<GpuWorksDayUsage> ReadUsageAsync(DateOnly day, IReadOnlySet<string> keyPrefixes, CancellationToken ct)
    {
        await CheckVersionAsync(ct).ConfigureAwait(false);
        var retention = await ReadAsync("/api/v1/data-retention", ct).ConfigureAwait(false);
        try
        {
            var timezone = retention.GetProperty("value").GetProperty("time_zone").GetString();
            if (string.IsNullOrEmpty(timezone))
                timezone = retention.GetProperty("server_time_zone").GetString();
            var zone = TimeZoneInfo.FindSystemTimeZoneById(timezone ?? throw new JsonException());
            var from = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), zone));
            var to = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(day.AddDays(1).ToDateTime(TimeOnly.MinValue), zone));
            var now = DateTimeOffset.UtcNow;
            if (from > now)
                throw CatalogRules.Invalid("day");

            var range = FormattableString.Invariant($"from={from.ToUnixTimeMilliseconds()}&to={Math.Min(to.ToUnixTimeMilliseconds() - 1, now.ToUnixTimeMilliseconds())}");
            var result = await ReadAsync($"/api/v1/analytics/usage?{range}&granularity=day&source=api", ct).ConfigureAwait(false);
            var rows = result.GetProperty("rows").EnumerateArray()
                .Where(x => x.GetProperty("api_key_prefix").GetString() is { } prefix && keyPrefixes.Contains(prefix))
                .Select(x => new
                {
                    Name = x.GetProperty("served_name").GetString(),
                    Usage = x
                })
                .Where(x => CatalogRules.IsRemote(x.Name))
                .GroupBy(x => x.Name!, StringComparer.Ordinal)
                .Select(x => new GpuWorksUsageRow(x.Key,
                    x.Sum(row => Number(row.Usage, "requests")),
                    x.Sum(row => Number(row.Usage, "prompt_tokens")),
                    x.Sum(row => Number(row.Usage, "completion_tokens")),
                    x.Sum(row => Number(row.Usage, "no_usage"))))
                .ToArray();
            return new GpuWorksDayUsage(from, to, rows);
        }
        catch (Exception e) when (InvalidResponse(e) || e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            throw Unavailable();
        }
    }

    private static long Number(JsonElement value, string field) =>
        value.GetProperty(field).GetInt64() is >= 0 and var number ? number : throw new JsonException();

    internal static GpuWorksDeployment ParseDeployment(JsonElement row)
    {
        var route = row.GetProperty("served_name").GetString();
        if (!CatalogRules.IsRemote(route)) throw new JsonException();
        var id = row.GetProperty("id").GetInt64();
        var name = row.GetProperty("name").GetString();
        var state = row.GetProperty("state").GetString();
        var replicas = row.GetProperty("replicas").GetInt32();
        var ready = row.GetProperty("ready_replicas").GetInt32();
        if (id <= 0 || name is null || state is null || replicas < 0 || ready < 0) throw new JsonException();
        if (state == "stopped") replicas = 0;
        return new GpuWorksDeployment(id, name, route!, state, replicas, ready)
        {
            ModelName = Text(row, "model_name"),
            Engine = Text(row, "engine"),
            Image = Text(row, "image"),
            NodeNames = StringArray(row, "node_names"),
            GpusPerReplica = OptionalNumber(row, "gpus_per_replica"),
            VramLimitBytes = OptionalNumber(row, "vram_limit_bytes"),
            PlacementStrategy = Text(row, "placement_strategy"),
            CreatedAt = Text(row, "created_at")
        };
    }

    internal Task<JsonElement> ReadAsync(string path, CancellationToken ct, bool authenticated = true) =>
        SendAsync(HttpMethod.Get, path, null, ct, authenticated);

    internal async Task<JsonElement> SendAsync(HttpMethod method, string path, JsonElement? payload, CancellationToken ct, bool authenticated = true)
    {
        try
        {
            using var client = clients.CreateClient("kun-gpuworks-management");
            using var request = new HttpRequestMessage(method, management.BaseUrl + path);
            if (payload is { } json) request.Content = JsonContent.Create(json);
            if (authenticated) await authorize(request, management, ct).ConfigureAwait(false);
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw CatalogRules.Missing();
            if (response.StatusCode == HttpStatusCode.Conflict && method != HttpMethod.Get)
                throw CatalogRules.Conflict("deployment");
            if (response.StatusCode == HttpStatusCode.BadRequest && method != HttpMethod.Get)
                throw CatalogRules.Invalid("deployment");
            if (!response.IsSuccessStatusCode)
                throw Unavailable();
            if (response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0)
                return default;
            return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ErrorException(new Error(PlatformErrors.GatewayTimeout));
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or FormatException)
        {
            throw Unavailable();
        }
    }

    internal static bool InvalidResponse(Exception e) =>
        e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException;

    internal static ErrorException Unavailable() => new(new Error(PlatformErrors.BadGateway));
}
