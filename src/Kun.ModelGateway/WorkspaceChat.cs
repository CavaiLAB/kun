using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kun.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.ModelGateway;

internal static class WorkspaceChat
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

    internal static async Task ForwardAsync(HttpContext http, Guid tenant, string actor, ModelCatalog catalog)
    {
        var ct = http.RequestAborted;
        if (!http.Request.HasJsonContentType()) throw CatalogRules.Invalid("contentType");
        JsonObject input;
        string logical;
        bool streaming;
        try
        {
            input = await ReadObjectAsync(http.Request.Body, RequestLimit, ct).ConfigureAwait(false);
            if (input.Any(x => !RequestFields.Contains(x.Key)) || input["messages"] is not JsonArray { Count: > 0 } messages ||
                messages.Any(x => !TextMessage(x))) throw CatalogRules.Invalid("messages");
            if (input["tools"] is { } tools && (tools is not JsonArray definitions ||
                definitions.Any(x => x is not JsonObject tool || (string?)tool["type"] != "function" || tool["function"] is not JsonObject)))
                throw CatalogRules.Invalid("tools");
            logical = CatalogRules.Id((string?)input["model"]);
            streaming = (bool?)input["stream"] ?? false;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            throw CatalogRules.Invalid("body");
        }
        var (route, target) = await catalog.ResolveChatTargetAsync(tenant, logical, ct).ConfigureAwait(false);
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
                () => new HttpRequestMessage(HttpMethod.Post, target.Binding.BaseUrl + "/chat/completions") { Content = JsonContent.Create(input) },
                HttpCompletionOption.ResponseHeadersRead,
                call).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) throw Failure(PlatformErrors.RateLimited);
            if (!response.IsSuccessStatusCode) throw Failure(PlatformErrors.BadGateway);
            GpuWorksUsageReceipt? receipt = gpuWorks ? new()
            {
                Id = Guid.CreateVersion7(),
                At = DateTimeOffset.UtcNow,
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
                await StreamReplyAsync(body, http.Response, logical, includeUsage, receipt, async () =>
                {
                    if (receipt is not null) await catalog.RecordGpuWorksUsageAsync(receipt, call).ConfigureAwait(false);
                }, call).ConfigureAwait(false);
            }
            else
            {
                var reply = await ReadObjectAsync(body, ResponseLimit, call).ConfigureAwait(false);
                var projected = Project(reply, logical);
                if (receipt is not null)
                {
                    ReadUsage(receipt, reply);
                    await catalog.RecordGpuWorksUsageAsync(receipt, call).ConfigureAwait(false);
                }
                await http.Response.WriteAsJsonAsync(projected, call).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or JsonException or FormatException or ArgumentException or OperationCanceledException)
        {
            if (http.Response.HasStarted) { http.Abort(); return; }
            throw Failure(ex is OperationCanceledException ? PlatformErrors.GatewayTimeout : PlatformErrors.BadGateway);
        }
    }

    private static string? RequestId(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("X-Request-ID", out var values)) return null;
        var first = values.FirstOrDefault();
        return first is { Length: > 0 and <= 128 } && first.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? first : null;
    }

    private static void ReadUsage(GpuWorksUsageReceipt receipt, JsonObject reply)
    {
        if (reply["usage"] is not JsonObject usage) return;
        receipt.InputTokens = Tokens("prompt_tokens") ?? receipt.InputTokens;
        receipt.OutputTokens = Tokens("completion_tokens") ?? receipt.OutputTokens;

        long? Tokens(string name) => usage[name] is JsonValue value &&
            value.TryGetValue<long>(out var count) && count >= 0 ? count : null;
    }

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

    private static JsonObject Project(JsonObject reply, string logical)
    {
        if (reply["choices"] is not JsonArray || reply.ContainsKey("error")) throw new JsonException();
        var result = new JsonObject { ["model"] = logical };
        foreach (var key in new[] { "id", "object", "created", "choices", "usage" })
            if (reply.TryGetPropertyValue(key, out var value)) result[key] = value?.DeepClone();
        return result;
    }

    private static async Task StreamReplyAsync(Stream body, HttpResponse response, string logical, bool includeUsage,
        GpuWorksUsageReceipt? receipt, Func<Task> complete, CancellationToken ct)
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
                            if (receipt is not null) ReadUsage(receipt, frame);
                            if (!includeUsage && frame.Remove("usage") && frame["choices"] is JsonArray { Count: 0 }) continue;
                            payload = Project(frame, logical).ToJsonString();
                        }
                        await response.WriteAsync("data: " + payload + "\n\n", ct).ConfigureAwait(false);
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
