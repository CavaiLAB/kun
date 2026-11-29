using System.IO.Compression;
using System.Text.Json;

namespace Kun.ModelGateway;

/// <summary>公开目录仅作为规格参考。账号可用模型由该供应商的已审核连接单独发现。</summary>
internal sealed class ProviderDirectory(IHttpClientFactory clients) : IDisposable
{
    private readonly SemaphoreSlim refresh = new(1, 1);
    private Dictionary<string, JsonElement>? providers;
    private DateTimeOffset nextRefresh;
    private DateTimeOffset? fetchedAt;
    private bool stale;

    internal async Task<object> ReadAsync(string provider, CancellationToken ct)
    {
        CatalogRules.Id(provider);
        await refresh.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (DateTimeOffset.UtcNow >= nextRefresh)
            {
                try
                {
                    using var client = clients.CreateClient("kun-provider-directory");
                    var bytes = await client.GetByteArrayAsync(new Uri("https://models.dev/api.json?type=all"), ct).ConfigureAwait(false);
                    var current = Parse(bytes);
                    if (!current.ContainsKey("openai") || !current.ContainsKey("deepseek")) throw new JsonException();
                    providers = current;
                    fetchedAt = DateTimeOffset.UtcNow;
                    nextRefresh = fetchedAt.Value.AddHours(6);
                    stale = false;
                }
                catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or JsonException)
                {
                    nextRefresh = DateTimeOffset.UtcNow.AddMinutes(2);
                    stale = true;
                }
            }
            if (providers == null)
            {
                using var resource = typeof(ProviderDirectory).Assembly.GetManifestResourceStream("Kun.ModelGateway.provider-catalog.json.gz")!;
                using var gzip = new GZipStream(resource, CompressionMode.Decompress);
                providers = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(gzip)!;
            }
            JsonElement? models = providers.TryGetValue(provider, out var entry) && entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("models", out var list) && list.ValueKind == JsonValueKind.Object ? list : null;
            return new
            {
                source = "Models.dev",
                fetchedAt,
                stale,
                models = models?.EnumerateObject().Where(x => CatalogRules.IsRemote(x.Name) && x.Value.ValueKind == JsonValueKind.Object)
                .Select(x => Project(x.Name, x.Value)).ToArray() ?? []
            };
        }
        finally { refresh.Release(); }
    }

    public void Dispose() => refresh.Dispose();

    private static Dictionary<string, JsonElement> Parse(byte[] data) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(data) ?? throw new JsonException();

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
