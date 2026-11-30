using System.IO.Compression;
using System.Text.Json;

namespace Kun.ModelGateway;

/// <summary>公开目录仅作为规格参考。账号可用模型由该供应商的已审核连接单独发现。</summary>
internal sealed class ProviderDirectory(IHttpClientFactory clients) : IDisposable
{
    private readonly object sync = new();
    private readonly CancellationTokenSource lifetime = new();
    private Dictionary<string, JsonElement>? providers;
    private DateTimeOffset nextRefresh;
    private DateTimeOffset? fetchedAt;
    private bool stale = true;
    private Task? updating;

    internal object Read(string provider)
    {
        CatalogRules.Id(provider);
        Dictionary<string, JsonElement> snapshot;
        DateTimeOffset? when;
        bool cached;
        lock (sync)
        {
            if (providers == null)
            {
                using var resource = typeof(ProviderDirectory).Assembly.GetManifestResourceStream("Kun.ModelGateway.provider-catalog.json.gz")!;
                using var gzip = new GZipStream(resource, CompressionMode.Decompress);
                providers = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(gzip)!;
            }
            if (DateTimeOffset.UtcNow >= nextRefresh && (updating == null || updating.IsCompleted))
                updating = RefreshAsync(lifetime.Token);
            snapshot = providers;
            when = fetchedAt;
            cached = stale;
        }
        var known = snapshot.TryGetValue(provider, out var entry) && entry.ValueKind == JsonValueKind.Object;
        JsonElement? models = known && entry.TryGetProperty("models", out var list) && list.ValueKind == JsonValueKind.Object ? list : null;
        return new
        {
            source = "Models.dev",
            fetchedAt = when,
            stale = cached,
            baseUrl = known ? CompatibleBaseUrl(entry) : null,
            models = models?.EnumerateObject().Where(x => CatalogRules.IsRemote(x.Name) && x.Value.ValueKind == JsonValueKind.Object)
                .Select(x => Project(x.Name, x.Value)).ToArray() ?? []
        };
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        try
        {
            using var client = clients.CreateClient("kun-provider-directory");
            var bytes = await client.GetByteArrayAsync(new Uri("https://models.dev/api.json?type=all"), ct).ConfigureAwait(false);
            var current = Parse(bytes);
            if (!current.ContainsKey("openai") || !current.ContainsKey("deepseek")) throw new JsonException();
            lock (sync)
            {
                providers = current;
                fetchedAt = DateTimeOffset.UtcNow;
                nextRefresh = fetchedAt.Value.AddHours(6);
                stale = false;
            }
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            lock (sync)
            {
                nextRefresh = DateTimeOffset.UtcNow.AddMinutes(2);
                stale = true;
            }
        }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private static Dictionary<string, JsonElement> Parse(byte[] data) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(data) ?? throw new JsonException();

    private static string? CompatibleBaseUrl(JsonElement provider)
    {
        if (Get(provider, "npm") is not { ValueKind: JsonValueKind.String } npm ||
            npm.GetString() is not ("@ai-sdk/openai-compatible" or "@ai-sdk/openai" or "@openrouter/ai-sdk-provider") ||
            Get(provider, "api") is not { ValueKind: JsonValueKind.String } api ||
            api.GetString() is not { Length: > 0 and <= 1024 } address ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() ||
            uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return null;
        return uri.AbsoluteUri.TrimEnd('/');
    }

    private static JsonElement? Get(JsonElement obj, string name) => obj.TryGetProperty(name, out var prop) ? prop : null;
    private static object Project(string id, JsonElement model) => new
    {
        id,
        name = Get(model, "name"),
        modalities = Get(model, "modalities"),
        limit = Get(model, "limit"),
        reasoning = Get(model, "reasoning"),
        reasoningOptions = Get(model, "reasoning_options"),
        toolCalling = Get(model, "tool_call"),
        structuredOutput = Get(model, "structured_output"),
        cost = Get(model, "cost"),
        family = Get(model, "family")
    };
}
