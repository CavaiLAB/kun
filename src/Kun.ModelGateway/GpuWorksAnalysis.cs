using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Kun.ModelGateway;

internal sealed record DownloadModelInput(string Provider, string Repository, string Name, string NodeId);
internal sealed record RegisterModelPathInput(string Name, string SourceId, string NodeId, string Path);
internal sealed record InferenceReceipt(Guid Id, DateTimeOffset At, string UpstreamId, string ServedName, string? RequestId, long? InputTokens, long? OutputTokens);

internal sealed partial class GpuWorksAdapter
{
    internal async Task<object> ModelFilesAsync(long? id, CancellationToken ct)
    {
        if (id is <= 0) throw CatalogRules.Invalid("modelId");
        var path = id is { } key ? "/api/v1/models/" + key.ToString(CultureInfo.InvariantCulture) : "/api/v1/models";
        var result = await ReadAsync(path, ct).ConfigureAwait(false);
        if (id.HasValue) return File(result);
        if (!result.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) throw Unavailable();
        return new { Items = items.EnumerateArray().Select(File).ToArray() };

        static object File(JsonElement model) => new
        {
            Model = Select(model, "id", "source", "source_id", "name", "weight_gib"),
            Nodes = model.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array
                ? nodes.EnumerateArray().Select(row => Select(row, "node_uuid", "node_name", "state", "size_bytes", "progress")).ToArray() : []
        };
    }

    internal async Task<long> DownloadModelAsync(DownloadModelInput input, CancellationToken ct)
    {
        if (input.Provider is not ("huggingface" or "modelscope") || !CatalogRules.IsRemote(input.Repository) ||
            input.Repository.Split('/') is not [var owner, var name] || owner is "." or ".." || name is "." or "..")
            throw CatalogRules.Invalid("repository");

        var node = NodeIdentifier(input.NodeId);
        var label = CatalogRules.Label(input.Name);
        var registered = await ReadAsync("/api/v1/models?q=" + Uri.EscapeDataString(input.Repository), ct).ConfigureAwait(false);
        var existing = registered.GetProperty("items").EnumerateArray().FirstOrDefault(row =>
            Text(row, "source") == input.Provider && string.Equals(Text(row, "source_id"), input.Repository, StringComparison.OrdinalIgnoreCase));
        var model = existing.ValueKind == JsonValueKind.Object ? existing :
            await SendAsync(HttpMethod.Post, "/api/v1/models", JsonSerializer.SerializeToElement(new
            {
                source = input.Provider,
                source_id = input.Repository,
                name = label
            }), ct).ConfigureAwait(false);
        var id = model.GetProperty("id").GetInt64();
        await SendAsync(HttpMethod.Post, FormattableString.Invariant($"/api/v1/models/{id}/download"),
            JsonSerializer.SerializeToElement(new { node_uuid = node }), ct).ConfigureAwait(false);
        return id;
    }

    internal async Task<long> RegisterModelPathAsync(RegisterModelPathInput input, CancellationToken ct)
    {
        if (input.Path is not { Length: > 1 and <= 4096 } path || !path.StartsWith('/') ||
            path.Any(char.IsControl) || path.Split('/').Contains("..", StringComparer.Ordinal))
            throw CatalogRules.Invalid("path");
        var node = NodeIdentifier(input.NodeId);
        var payload = JsonSerializer.SerializeToElement(new { node_uuid = node, path });
        await SendAsync(HttpMethod.Post, "/api/v1/models/local/preview", payload, ct).ConfigureAwait(false);
        var result = await SendAsync(HttpMethod.Post, "/api/v1/models/local", JsonSerializer.SerializeToElement(new
        {
            node_uuid = node,
            path,
            name = CatalogRules.Label(input.Name),
            source_id = CatalogRules.Remote(input.SourceId)
        }), ct).ConfigureAwait(false);
        return result.GetProperty("id").GetInt64();
    }

    internal async Task<object> CardAllocationAsync(string gpu, CancellationToken ct)
    {
        if (gpu.Length is < 1 or > 128 || !gpu.All(x => char.IsAsciiLetterOrDigit(x) || x is '-' or '_')) throw CatalogRules.Invalid("gpu");
        var matches = await ReadAsync("/api/v1/gpus?q=" + Uri.EscapeDataString(gpu), ct).ConfigureAwait(false);
        var row = matches.GetProperty("items").EnumerateArray().FirstOrDefault(x => Text(x, "uuid") == gpu);
        if (row.ValueKind != JsonValueKind.Object) throw CatalogRules.Missing();
        return new
        {
            Accelerator = Select(row, "uuid", "index", "name", "node_name", "allocation_state", "available_bytes", "foreign_bytes", "health_status"),
            Occupants = OptionalRows(row, "occupants", "instance_uuid", "deployment_id", "deployment_name", "state", "limit_bytes"),
            ExternalProcesses = OptionalRows(row, "foreign_processes", "pid", "name", "memory_bytes")
        };
    }

    internal async Task<object> DeploymentPlacementAsync(long id, CancellationToken ct)
    {
        var deployment = await ReadAsync(DeploymentPath(id), ct).ConfigureAwait(false);
        var candidates = await ReadAsync(DeploymentPath(id) + "/candidates?limit=100", ct).ConfigureAwait(false);
        return new
        {
            Status = Select(deployment, "id", "placement_status", "node_names", "placement_strategy", "node_requirement_labels"),
            Candidates = OptionalRows(candidates, "items", "uuid", "name", "node_uuid", "node_name", "status", "reason", "reason_code", "detail")
        };
    }

    internal async Task<object> TraceAsync(InferenceReceipt entry, CancellationToken ct)
    {
        if (entry.RequestId is null) throw CatalogRules.Missing();
        var from = entry.At.AddMinutes(-15).ToUnixTimeMilliseconds();
        var to = Math.Min(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), entry.At.AddMinutes(15).ToUnixTimeMilliseconds());
        var path = FormattableString.Invariant($"/api/v1/monitor/requests/lookup?request_id={Uri.EscapeDataString(entry.RequestId)}&from={from}&to={to}&limit=20");
        var result = await ReadAsync(path, ct).ConfigureAwait(false);
        return new
        {
            Receipt = entry,
            Requests = OptionalRows(result, "requests", "id", "trace_id", "deployment_id", "instance_uuid", "received_ms", "status", "outcome",
                "finish_reason", "end_ms", "ttft_ms", "tpot_ms", "engine_queue_ms", "engine_prefill_ms", "engine_decode_ms",
                "prompt_tokens", "completion_tokens", "cached_tokens", "reasoning_tokens")
        };
    }

    private static JsonElement[] OptionalRows(JsonElement value, string key, params string[] fields) =>
        value.TryGetProperty(key, out var rows) && rows.ValueKind == JsonValueKind.Array
            ? rows.EnumerateArray().Select(row => Select(row, fields)).ToArray() : [];
}

internal sealed partial class ModelCatalog
{
    internal async Task<object> InferenceReceiptsAsync(DateOnly day, string? upstream, CancellationToken ct)
    {
        if (day == DateOnly.MaxValue) throw CatalogRules.Invalid("day");
        if (upstream is not null) CatalogRules.Id(upstream);
        var from = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var to = from.AddDays(1);
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var items = await session.Context.GpuWorksUsage.AsNoTracking()
            .Where(row => row.At >= from && row.At < to && (upstream == null || row.UpstreamId == upstream))
            .OrderByDescending(row => row.At).ThenBy(row => row.Id).Take(200)
            .Select(row => new InferenceReceipt(row.Id, row.At, row.UpstreamId, row.ServedName, row.RequestId, row.InputTokens, row.OutputTokens))
            .ToListAsync(ct).ConfigureAwait(false);
        return new { Items = items };
    }

    internal async Task<object> InferenceTraceAsync(Guid id, CancellationToken ct)
    {
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var row = await session.Context.GpuWorksUsage.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false)
            ?? throw CatalogRules.Missing();
        var adapter = await RequireGpuWorksAsync(row.UpstreamId, ct).ConfigureAwait(false);
        await adapter.CheckVersionAsync(ct).ConfigureAwait(false);
        return await adapter.TraceAsync(new InferenceReceipt(row.Id, row.At, row.UpstreamId, row.ServedName, row.RequestId, row.InputTokens, row.OutputTokens), ct).ConfigureAwait(false);
    }
}
