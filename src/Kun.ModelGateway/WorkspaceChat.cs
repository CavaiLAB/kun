using System.Buffers;
using System.Data.Common;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kun.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kun.ModelGateway;

internal static partial class WorkspaceChat
{
    private const int RequestLimit = 4 * 1024 * 1024;
    private const int ResponseLimit = 8 * 1024 * 1024;
    private const int EventLimit = 1024 * 1024;
    private static readonly HashSet<string> RequestFields = new(StringComparer.Ordinal)
    {
        "model", "messages", "stream", "stream_options", "tools", "tool_choice", "parallel_tool_calls",
        "temperature", "top_p", "max_tokens", "max_completion_tokens", "stop", "frequency_penalty",
        "presence_penalty", "reasoning_effort", "response_format", "seed", "n", "logprobs", "top_logprobs", "store"
    };
    private static readonly HashSet<string> EmbeddingFields = new(StringComparer.Ordinal) { "model", "input", "dimensions", "encoding_format" };

    internal static async Task ForwardAsync(HttpContext http, Guid tenant, string actor, ModelCatalog catalog, bool embedding = false)
    {
        var ct = http.RequestAborted;
        if (!http.Request.HasJsonContentType()) throw CatalogRules.Invalid("contentType");
        JsonObject input;
        string logical;
        bool streaming;
        string? rawEffort;
        long fallbackPromptTokens;
        try
        {
            input = await ReadObjectAsync(http.Request.Body, RequestLimit, ct).ConfigureAwait(false);
            if (embedding)
            {
                if (input.Any(x => !EmbeddingFields.Contains(x.Key)) || !EmbeddingInput(input["input"]))
                    throw CatalogRules.Invalid("input");
            }
            else
            {
                if (input.Any(x => !RequestFields.Contains(x.Key)) || input["messages"] is not JsonArray { Count: > 0 } messages ||
                    messages.Any(x => !TextMessage(x))) throw CatalogRules.Invalid("messages");
                if (input["tools"] is { } tools && (tools is not JsonArray definitions ||
                    definitions.Any(x => x is not JsonObject tool || (string?)tool["type"] != "function" || tool["function"] is not JsonObject)))
                    throw CatalogRules.Invalid("tools");
            }
            logical = CatalogRules.Id((string?)input["model"]);
            streaming = (bool?)input["stream"] ?? false;
            rawEffort = (string?)input["reasoning_effort"];
            fallbackPromptTokens = embedding ? 0 : ModelUsageAndQuotas.EstimatePromptTokens(input);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            throw CatalogRules.Invalid("body");
        }
        var (model, route, target) = await catalog.ResolveWorkspaceTargetAsync(tenant, logical, embedding ? "embedding" : "chat", ct).ConfigureAwait(false);
        if (!embedding && !actor.StartsWith("service/", StringComparison.Ordinal))
        {
            await ModelUsageAndQuotas.EnforceBeforeChatAsync(catalog.Data, tenant, actor, rawEffort, ct).ConfigureAwait(false);
        }
        var estimatedInput = ModelCreditCalculation.EstimateTokens(
            embedding ? input["input"]?.ToJsonString() : input["messages"]?.ToJsonString());
        var requestedOutput = ModelCreditCalculation.TokenValue(input["max_completion_tokens"]) ??
            ModelCreditCalculation.TokenValue(input["max_tokens"]) ?? 0;
        CallMeter meter;
        try
        {
            meter = await catalog.BeginMeterAsync(http, tenant, actor, model, estimatedInput, requestedOutput, ct).ConfigureAwait(false);
        }
        catch (ErrorException error) when (error.Error.Pointer is "#/quota/insufficient_quota" or "#/quota/rate_limit_exceeded")
        {
            var exhausted = error.Error.Pointer == "#/quota/insufficient_quota";
            http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            await http.Response.WriteAsJsonAsync(new
            {
                error = new
                {
                    message = exhausted ? "当前模型组的积分额度已用尽。" : "超过每分钟 Token 限额。",
                    type = "rate_limit_error",
                    code = exhausted ? "insufficient_quota" : "rate_limit_exceeded"
                }
            }, ct).ConfigureAwait(false);
            return;
        }
        var sample = new UsageSample();
        GpuWorksUsageReceipt? receipt = null;
        var finished = false;
        var started = Stopwatch.StartNew();
        input["model"] = route.RemoteName;
        bool gpuWorks = target.Binding.Provider == "gpuworks";
        bool includeUsage = true;
        if (gpuWorks && streaming && (input["stream_options"] is null or JsonObject))
        {
            if (input["stream_options"] is not JsonObject options)
            {
                options = [];
                input["stream_options"] = options;
            }
            includeUsage = options["include_usage"] is JsonValue requested &&
                requested.TryGetValue<bool>(out bool include) && include;
            options["include_usage"] = true;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var call = deadline.Token;
        try
        {
            using var client = http.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient("kun-model-chat");
            using var response = await catalog.SendToUpstreamAsync(
                client,
                target,
                () => new HttpRequestMessage(HttpMethod.Post, target.Binding.BaseUrl + (embedding ? "/embeddings" : "/chat/completions")) { Content = JsonContent.Create(input) },
                HttpCompletionOption.ResponseHeadersRead,
                call).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) throw Failure(PlatformErrors.RateLimited);
            if (!response.IsSuccessStatusCode) throw Failure(PlatformErrors.BadGateway);
            receipt = gpuWorks ? new()
            {
                Id = meter.Id,
                At = meter.At,
                UpstreamId = route.UpstreamId,
                ServedName = route.RemoteName,
                RequestId = RequestId(response),
                TenantId = tenant,
                Actor = actor
            } : null;
            await using var body = await response.Content.ReadAsStreamAsync(call).ConfigureAwait(false);
            if (streaming)
            {
                if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new JsonException();
                http.Response.ContentType = "text/event-stream";
                http.Response.Headers["X-Accel-Buffering"] = "no";
                await StreamReplyAsync(body, http.Response, logical, includeUsage, sample, () => FinishAsync(call, charge: true), call).ConfigureAwait(false);
            }
            else
            {
                var reply = await ReadObjectAsync(body, ResponseLimit, call).ConfigureAwait(false);
                var projected = Project(reply, logical, embedding);
                sample.Observe(reply, embedding);
                await FinishAsync(call, charge: true).ConfigureAwait(false);
                await http.Response.WriteAsJsonAsync(projected, call).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or JsonException or FormatException or ArgumentException or OperationCanceledException)
        {
            if (http.Response.HasStarted) { http.Abort(); return; }
            throw Failure(ex is OperationCanceledException ? PlatformErrors.GatewayTimeout : PlatformErrors.BadGateway);
        }
        finally
        {
            if (!finished)
            {
                // 流中断后结算已经交付的部分，未交付则释放预留。
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await FinishAsync(cleanup.Token, sample.Delivered).ConfigureAwait(false); }
                catch (Exception ex) when (ex is DbException or OperationCanceledException or Microsoft.EntityFrameworkCore.DbUpdateException)
                {
                    SettlementPending(http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Kun.ModelGateway.WorkspaceChat"), meter.Id);
                }
            }
        }

        async Task FinishAsync(CancellationToken cancellation, bool charge)
        {
            started.Stop();
            if (receipt is not null)
            {
                receipt.InputTokens = sample.Input;
                receipt.OutputTokens = sample.Output ?? (embedding && sample.Input is not null ? 0 : null);
            }
            await catalog.FinishMeterAsync(meter, sample.Input, sample.Output ?? (embedding && sample.Input is not null ? 0 : null),
                sample.Cached, sample.EstimatedOutput, charge, receipt, cancellation).ConfigureAwait(false);
            if (charge && !embedding && !actor.StartsWith("service/", StringComparison.Ordinal))
            {
                var occurredAt = DateTimeOffset.UtcNow;
                var promptTokens = Math.Max(0, sample.Input ?? fallbackPromptTokens);
                var completionTokens = Math.Max(0, sample.Output ?? sample.EstimatedOutput);
                var cachedTokens = Math.Max(0, sample.Cached);
                var totalTokens = Math.Max(1, promptTokens + completionTokens);
                var effort = ModelUsageAndQuotas.NormalizeEffort(rawEffort, sample.HasReasoning, logical);
                var fast = ModelUsageAndQuotas.IsFastMode(effort, logical);
                var credits = ModelUsageAndQuotas.ComputeCredits(model.Capabilities, promptTokens, completionTokens, cachedTokens, occurredAt);
                await ModelUsageAndQuotas.RecordChatUsageAsync(
                    catalog.Data,
                    new ChatMeteringRecord(
                        tenant,
                        actor,
                        logical,
                        route.UpstreamId,
                        streaming,
                        effort,
                        fast,
                        promptTokens,
                        completionTokens,
                        cachedTokens,
                        totalTokens,
                        credits,
                        Math.Max(1L, started.ElapsedMilliseconds),
                        occurredAt),
                    cancellation).ConfigureAwait(false);
            }
            finished = true;
        }
    }

    private static string? RequestId(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("X-Request-ID", out var values)) return null;
        var first = values.FirstOrDefault();
        return first is { Length: > 0 and <= 128 } && first.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? first : null;
    }

    private sealed class UsageSample
    {
        internal long? Input { get; private set; }
        internal long? Output { get; private set; }
        internal long Cached { get; private set; }
        internal long EstimatedOutput { get; private set; }
        internal bool HasReasoning { get; private set; }
        internal bool Delivered { get; set; }
        internal void Observe(JsonObject reply, bool embedding = false)
        {
            if (reply["usage"] is JsonObject usage)
            {
                Input = ModelCreditCalculation.TokenValue(usage["prompt_tokens"]) ?? ModelCreditCalculation.TokenValue(usage["input_tokens"]) ?? Input;
                Output = ModelCreditCalculation.TokenValue(usage["completion_tokens"]) ?? ModelCreditCalculation.TokenValue(usage["output_tokens"]) ?? Output;
                if (usage["prompt_tokens_details"] is JsonObject details)
                    Cached = ModelCreditCalculation.TokenValue(details["cached_tokens"]) ?? Cached;
                else
                    Cached = ModelCreditCalculation.TokenValue(usage["prompt_cache_hit_tokens"]) ?? ModelCreditCalculation.TokenValue(usage["cache_read_input_tokens"]) ?? Cached;
                if (usage["completion_tokens_details"] is JsonObject cDetails && (ModelCreditCalculation.TokenValue(cDetails["reasoning_tokens"]) ?? 0) > 0)
                    HasReasoning = true;
            }
            if (embedding || reply["choices"] is not JsonArray choices) return;
            foreach (var choice in choices.OfType<JsonObject>())
            {
                var message = choice["delta"] as JsonObject ?? choice["message"] as JsonObject;
                if (message is not null)
                {
                    if ((string?)message["reasoning_content"] is { Length: > 0 }) HasReasoning = true;
                    EstimatedOutput += Estimate(message["content"]) + Estimate(message["reasoning_content"]) + Estimate(message["tool_calls"]);
                }
            }
        }
    }

    private static long Estimate(JsonNode? node) =>
        ModelCreditCalculation.EstimateTokens(node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node?.ToJsonString());

    [LoggerMessage(Level = LogLevel.Warning, Message = "Request {MeterId} did not settle during cleanup.")]
    private static partial void SettlementPending(ILogger logger, Guid meterId);

    private static bool EmbeddingInput(JsonNode? value) =>
        value is JsonValue scalar && scalar.TryGetValue<string>(out _) ||
        value is JsonArray { Count: > 0 } list &&
            (list.All(item => item is JsonValue text && text.TryGetValue<string>(out _)) ||
             list.All(item => ModelCreditCalculation.TokenValue(item) is not null) ||
             list.All(item => item is JsonArray { Count: > 0 } tokens && tokens.All(token => ModelCreditCalculation.TokenValue(token) is not null)));

    // 当前入口接文字和函数调用。多模态地址要通过附件策略接入。
    private static bool TextMessage(JsonNode? item) => item is JsonObject message && message["role"] is JsonValue &&
        message["content"] switch
        {
            null => message["tool_calls"] is JsonArray,
            JsonValue v => v.TryGetValue<string>(out _),
            JsonArray parts => parts.All(p => p is JsonObject obj && (
                ((string?)obj["type"] == "text" && obj["text"] is JsonValue t && t.TryGetValue<string>(out _)) ||
                ((string?)obj["type"] == "image_url" && obj["image_url"] is JsonObject img && (string?)img["url"] is { Length: > 0 and <= 3 * 1024 * 1024 } url && url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)))),
            _ => false
        };

    private static async Task<JsonObject> ReadObjectAsync(Stream stream, int limit, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var block = new byte[16384];
        int size;
        while ((size = await stream.ReadAsync(block, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + size > limit) throw new JsonException();
            buffer.Write(block, 0, size);
        }
        return JsonNode.Parse(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)) as JsonObject ?? throw new JsonException();
    }

    private static JsonObject Project(JsonObject reply, string logical, bool embedding = false)
    {
        var resultKey = embedding ? "data" : "choices";
        if (reply[resultKey] is not JsonArray || reply.ContainsKey("error")) throw new JsonException();
        var result = new JsonObject { ["model"] = logical };
        foreach (var key in new[] { "id", "object", "created", resultKey, "usage" })
            if (reply.TryGetPropertyValue(key, out var value)) result[key] = value?.DeepClone();
        return result;
    }

    private static async Task StreamReplyAsync(Stream body, HttpResponse response, string logical, bool includeUsage,
        UsageSample usage, Func<Task> complete, CancellationToken ct)
    {
        var reader = PipeReader.Create(body);
        var data = new StringBuilder();
        try
        {
            while (true)
            {
                var item = await reader.ReadAsync(ct).ConfigureAwait(false);
                var bytes = item.Buffer;
                while (bytes.PositionOf((byte)'\n') is { } newline)
                {
                    var line = bytes.Slice(0, newline);
                    if (line.Length > EventLimit) throw new JsonException();
                    var text = Encoding.UTF8.GetString(line.ToArray()).TrimEnd('\r');
                    bytes = bytes.Slice(bytes.GetPosition(1, newline));
                    if (text.StartsWith("data:", StringComparison.Ordinal))
                    {
                        if (data.Length + text.Length > EventLimit) throw new JsonException();
                        if (data.Length != 0) data.Append('\n');
                        data.Append(text.AsSpan(5).TrimStart(' '));
                    }
                    else if (text.Length == 0 && data.Length != 0)
                    {
                        var payload = data.ToString();
                        data.Clear();
                        var done = payload == "[DONE]";
                        if (done)
                        {
                            await complete().ConfigureAwait(false);
                        }
                        else
                        {
                            var frame = JsonNode.Parse(payload) as JsonObject ?? throw new JsonException();
                            usage.Observe(frame);
                            if (!includeUsage && frame.Remove("usage") && frame["choices"] is JsonArray { Count: 0 }) continue;
                            payload = Project(frame, logical).ToJsonString();
                        }
                        await response.WriteAsync("data: " + payload + "\n\n", ct).ConfigureAwait(false);
                        if (!done) usage.Delivered = true;
                        await response.Body.FlushAsync(ct).ConfigureAwait(false);
                        if (done) return;
                    }
                }
                if (bytes.Length > EventLimit || item.IsCompleted) throw new JsonException();
                reader.AdvanceTo(bytes.Start, bytes.End);
            }
        }
        finally { await reader.CompleteAsync().ConfigureAwait(false); }
    }

    private static ErrorException Failure(ErrorCode code) => new(new Error(code));
}
