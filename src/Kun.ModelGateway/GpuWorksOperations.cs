using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kun.Errors;

namespace Kun.ModelGateway;

internal sealed record GpuWorksDeployInput(string Name, string ServedName, long ModelId, long TemplateId,
    string TemplateSource, string TemplateSpec, string Engine, string NodeId, int[] GpuIndexes, int Replicas, int? VramLimitMiB = null);
internal sealed record GpuWorksScaleInput(int Replicas);
internal sealed record GpuWorksRetireInput(string Operation);

internal sealed partial class GpuWorksAdapter : IModelDeploymentAdapter
{
    private static readonly JsonSerializerOptions DeploymentPayloadJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    internal async Task<JsonElement> NodesAsync(CancellationToken ct)
    {
        var result = await ReadAsync("/api/v1/nodes", ct).ConfigureAwait(false);
        return Rows(result, "uuid", "name", "state", "scheduling", "last_seen_at", "gpu_count", "runtime_driver",
            "hostname", "gpu_vendor", "gpu_driver", "nvidia_driver", "framework", "framework_version", "labels");
    }

    internal async Task<JsonElement> AcceleratorsAsync(CancellationToken ct)
    {
        var result = await ReadAsync("/api/v1/gpus", ct).ConfigureAwait(false);
        if (!result.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) throw Unavailable();
        var cards = items.EnumerateArray().Select(Accelerator).ToArray();
        return JsonSerializer.SerializeToElement(new { items = cards });
    }

    internal async Task<object> OverviewAsync(CancellationToken ct)
    {
        var nodes = NodesAsync(ct);
        var accelerators = AcceleratorsAsync(ct);
        var deployments = ListDeploymentsAsync(ct);
        await Task.WhenAll(nodes, accelerators, deployments).ConfigureAwait(false);
        return new { Nodes = await nodes, Accelerators = await accelerators, Deployments = await deployments };
    }

    internal async Task<object> MetricsAsync(string? range, CancellationToken ct)
    {
        range ??= "1h";
        if (range is not ("15m" or "1h" or "6h" or "24h" or "168h")) throw CatalogRules.Invalid("range");
        var monitor = ReadAsync("/api/v1/monitor/overview?range=" + range, ct);
        var distribution = ReadAsync("/api/v1/monitor/distributions?range=" + range, ct);
        var running = SeriesAsync("gpuworks_infer_requests_running", "deployment", range, ct);
        var kv = SeriesAsync("gpuworks_infer_kv_hit_rate_instant", "deployment", range, ct);
        var gpuUse = SeriesAsync("gpuworks_gpu_utilization", "gpu", range, ct);
        var gpuMemory = SeriesAsync("gpuworks_gpu_memory_used_bytes", "gpu", range, ct);
        var latency = ReadAsync("/api/v1/monitor/series?metric=gpuworks_infer_ttft_seconds&quantile=0.95&by=deployment&range=" + range, ct);
        await Task.WhenAll(monitor, distribution, running, kv, gpuUse, gpuMemory, latency).ConfigureAwait(false);
        return new
        {
            Monitor = Select(await monitor, "as_of", "stale", "state_counts", "cluster_tokens", "vram_by_node", "signals"),
            Distribution = await distribution,
            Running = await running,
            Kv = await kv,
            GpuUtilization = await gpuUse,
            GpuMemory = await gpuMemory,
            Latency = await latency
        };
    }

    private Task<JsonElement> SeriesAsync(string metric, string by, string range, CancellationToken ct) =>
        ReadAsync($"/api/v1/monitor/series?metric={metric}&by={by}&range={range}", ct);

    internal async Task<object> ModelsAsync(CancellationToken ct)
    {
        var result = await ReadAsync("/api/v1/models", ct).ConfigureAwait(false);
        return Rows(result, "id", "name", "source", "source_id", "weight_gib", "context_length", "input_modalities", "presence");
    }

    internal async Task<object> TemplatesAsync(int page, string? query, CancellationToken ct)
    {
        if (page < 1 || query is { Length: > 100 }) throw CatalogRules.Invalid("page");
        var route = FormattableString.Invariant($"/api/v1/inference-templates?page={page}&page_size=50");
        if (!string.IsNullOrWhiteSpace(query)) route += "&q=" + Uri.EscapeDataString(query);
        var result = await ReadAsync(route, ct).ConfigureAwait(false);
        try
        {
            var items = result.GetProperty("items").EnumerateArray()
                .Select(row => new
                {
                    Id = row.GetProperty("id").GetInt64(),
                    ModelId = Text(row, "model_id"),
                    Label = Text(row, "display_title") ?? Text(row, "model_id"),
                    Specs = row.GetProperty("specs").EnumerateArray()
                        .Select(spec => new { Name = Text(spec, "name"), Source = Text(spec, "source"), Engine = Text(spec, "engine") })
                        .ToArray()
                }).ToArray();
            return new { Items = items, Total = result.GetProperty("total").GetInt32(), Page = page, PageSize = 50 };
        }
        catch (Exception e) when (InvalidResponse(e))
        {
            throw Unavailable();
        }
    }

    internal async Task<object> InstancesAsync(long deployment, CancellationToken ct)
    {
        var raw = await ReadAsync(DeploymentPath(deployment), ct).ConfigureAwait(false);
        return new { Deployment = ParseDeployment(raw), Items = Instances(raw) };
    }

    internal async Task<object> LogsAsync(long deployment, CancellationToken ct)
    {
        var raw = await ReadAsync(DeploymentPath(deployment), ct).ConfigureAwait(false);
        var events = ReadAsync(DeploymentPath(deployment) + "/events?limit=100", ct);
        var ids = Instances(raw).Select(row => NodeIdentifier(Text(row, "uuid"))).Take(64).ToArray();
        if (ids.Length == 0) return new { Events = Rows(await events, "id", "code", "at", "at_ms", "message", "created_at"), Items = Array.Empty<object>() };

        var logs = await ReadAsync("/api/v1/logs/search?limit=100&instances=" + Uri.EscapeDataString(string.Join(',', ids)), ct).ConfigureAwait(false);
        return new
        {
            Events = Rows(await events, "id", "code", "at", "at_ms", "message", "created_at"),
            Items = Rows(logs, "id", "time_ms", "instance", "level", "line")
        };
    }

    internal async Task<GpuWorksDeployment> GetDeploymentAsync(long id, CancellationToken ct) =>
        ParseDeployment(await ReadAsync(DeploymentPath(id), ct).ConfigureAwait(false));

    internal async Task<object> EvaluateAsync(GpuWorksDeployInput input, CancellationToken ct)
    {
        var result = await SendAsync(HttpMethod.Post, "/api/v1/evaluate", DeploymentPayload(input), ct).ConfigureAwait(false);
        return Select(result, "ok", "memory", "gpu_memory", "vram", "placement", "placement_status", "parallelism", "errors", "warnings",
            "model_weight_bytes", "breakdown", "capacity_bytes", "per_gpu_bytes", "weight_bytes", "kv_pool_bytes", "reserve_bytes");
    }

    public async Task<GpuWorksDeployment> DeployAsync(JsonElement request, CancellationToken ct) =>
        ParseDeployment(await SendAsync(HttpMethod.Post, "/api/v1/deployments", request, ct).ConfigureAwait(false));

    public async Task<GpuWorksDeployment> ScaleAsync(long deploymentId, int replicas, CancellationToken ct)
    {
        if (replicas is < 0 or > 1024) throw CatalogRules.Invalid("replicas");
        var path = DeploymentPath(deploymentId);
        var before = await GetDeploymentAsync(deploymentId, ct).ConfigureAwait(false);
        if (replicas == 0)
        {
            if (before.State != "stopped") await RetireAsync(deploymentId, false, ct).ConfigureAwait(false);
        }
        else
        {
            if (before.DesiredReplicas != replicas)
                await SendAsync(HttpMethod.Put, path + "/replicas", JsonSerializer.SerializeToElement(new { replicas }), ct).ConfigureAwait(false);
            if (before.State == "stopped")
                await SendAsync(HttpMethod.Post, path + "/start", null, ct).ConfigureAwait(false);
        }
        return await GetDeploymentAsync(deploymentId, ct).ConfigureAwait(false);
    }

    public async Task RetireAsync(long deploymentId, bool delete, CancellationToken ct)
    {
        var path = DeploymentPath(deploymentId);
        try
        {
            await SendAsync(delete ? HttpMethod.Delete : HttpMethod.Post, delete ? path : path + "/stop", null, ct).ConfigureAwait(false);
        }
        catch (ErrorException e) when (delete && e.Error.Code.Equals(PlatformErrors.NotFound))
        {
            // 与以相同部署编号重试删除的目标状态一致。
        }
    }

    internal async Task SetNodeSchedulingAsync(string node, bool cordon, CancellationToken ct)
    {
        var scheduling = cordon ? "cordoned" : "schedulable";
        await SendAsync(HttpMethod.Put, "/api/v1/nodes/" + NodeIdentifier(node) + "/scheduling",
            JsonSerializer.SerializeToElement(new { scheduling }), ct).ConfigureAwait(false);
    }

    internal static JsonElement DeploymentPayload(GpuWorksDeployInput input)
    {
        if (input.ModelId <= 0 || input.TemplateId <= 0 || input.Replicas is < 1 or > 1024 ||
            input.TemplateSource is not ("user" or "upstream") || input.Engine is not ("vllm" or "sglang" or "callable") ||
            input.GpuIndexes is not { Length: > 0 and <= 16 } || input.GpuIndexes.Any(index => index < 0) ||
            input.GpuIndexes.Distinct().Count() != input.GpuIndexes.Length) throw CatalogRules.Invalid("deployment");
        if (input.VramLimitMiB is <= 0) throw CatalogRules.Invalid("vramLimitMiB");
        return JsonSerializer.SerializeToElement(new
        {
            name = CatalogRules.Label(input.Name),
            served_name = CatalogRules.Remote(input.ServedName),
            model_id = input.ModelId,
            template_id = input.TemplateId,
            template_spec_source = input.TemplateSource,
            template_spec_name = CatalogRules.Remote(input.TemplateSpec),
            engine = input.Engine,
            node_uuid = NodeIdentifier(input.NodeId),
            placement_mode = "manual",
            placement = new { gpus = input.GpuIndexes, tp = input.GpuIndexes.Length, pp = 1 },
            replicas = input.Replicas,
            vram_limit_gib = input.VramLimitMiB / 1024m,
            partition_backend = input.VramLimitMiB.HasValue ? "nvidia-dgpu" : null
        }, DeploymentPayloadJson);
    }

    private static JsonElement[] Instances(JsonElement raw) =>
        raw.TryGetProperty("instances", out var rows) && rows.ValueKind == JsonValueKind.Array
            ? rows.EnumerateArray().Select(row => JsonSerializer.SerializeToElement(new
            {
                // Existing fields retain their upstream spellings.
                node_uuid = Text(row, "node_uuid"),
                uuid = Text(row, "uuid"),
                state = Text(row, "state"),
                gpu_indexes = OptionalValue(row, "gpu_indexes"),
                replica = OptionalValue(row, "replica"),
                node_name = Text(row, "node_name") ?? NestedText(row, "model_progress", "node_name"),
                container_id = Text(row, "container_id"),
                vram_limit_bytes = OptionalNumber(row, "vram_limit_bytes") ?? OptionalNumber(row, "limit_bytes"),
                started_at = Text(row, "started_at"),
                restart_count = OptionalNumber(row, "restart_count")
            })).ToArray()
            : [];

    private static JsonElement Accelerator(JsonElement row) =>
        JsonSerializer.SerializeToElement(new
        {
            uuid = Text(row, "uuid"),
            index = OptionalNumber(row, "index"),
            name = Text(row, "name"),
            node_uuid = Text(row, "node_uuid"),
            node_name = Text(row, "node_name"),
            vendor = Text(row, "vendor"),
            schedulable = OptionalValue(row, "schedulable"),
            available_bytes = OptionalNumber(row, "available_bytes"),
            allocated_bytes = OptionalNumber(row, "allocated_bytes"),
            foreign_bytes = OptionalNumber(row, "foreign_bytes"),
            memory_total_bytes = OptionalNumber(row, "memory_total_bytes"),
            health_status = Text(row, "health_status"),
            allocation_state = Text(row, "allocation_state"),
            memoryTotalBytes = OptionalNumber(row, "memory_total_bytes"),
            allocatedBytes = OptionalNumber(row, "allocated_bytes"),
            availableBytes = OptionalNumber(row, "available_bytes"),
            foreignBytes = OptionalNumber(row, "foreign_bytes"),
            allocationState = Text(row, "allocation_state"),
            healthStatus = Text(row, "health_status"),
            power_limit_watts = OptionalValue(row, "power_limit_watts"),
            load = row.TryGetProperty("load", out var load) && load.ValueKind == JsonValueKind.Object
                ? Select(load, "utilization_pct", "memory_used_bytes", "temperature_c", "power_watts", "power_limit_watts", "updated_at")
                : (JsonElement?)null
        });

    private static JsonElement? OptionalValue(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) ? value : null;

    private static long? OptionalNumber(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var result) && result >= 0 ? result : null;

    private static string? NestedText(JsonElement row, string parent, string name) =>
        row.TryGetProperty(parent, out var value) && value.ValueKind == JsonValueKind.Object ? Text(value, name) : null;

    private static string[]? StringArray(JsonElement row, string name) =>
        row.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => value.GetString()!).ToArray()
            : null;

    private static JsonElement Rows(JsonElement raw, params string[] fields)
    {
        if (raw.ValueKind != JsonValueKind.Object || !raw.TryGetProperty("items", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw Unavailable();
        return JsonSerializer.SerializeToElement(new { items = rows.EnumerateArray().Select(row => Select(row, fields)) });
    }

    private static JsonElement Select(JsonElement row, params string[] fields)
    {
        if (row.ValueKind != JsonValueKind.Object) throw Unavailable();
        var result = new Dictionary<string, JsonElement?>(StringComparer.Ordinal);
        foreach (var key in fields)
            result.Add(key, OptionalValue(row, key));
        return JsonSerializer.SerializeToElement(result);
    }

    private static string? Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static string NodeIdentifier(string? value) =>
        Guid.TryParseExact(value, "N", out _) || Guid.TryParseExact(value, "D", out _) ? value! : throw CatalogRules.Invalid("nodeId");

    private static string DeploymentPath(long id) => id > 0
        ? "/api/v1/deployments/" + id.ToString(CultureInfo.InvariantCulture)
        : throw CatalogRules.Invalid("deploymentId");
}
