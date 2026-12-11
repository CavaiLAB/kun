using System.IO.Compression;
using System.Text.Json;
using Kun.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Kun.ModelGateway;

/// <summary>公开目录仅作为规格参考；支持限时实时拉取、数据库快照持久化与管理员手动刷新。</summary>
internal sealed class ProviderDirectory(IHttpClientFactory clients, IDataService? data = null) : IDisposable
{
    private const string SnapshotKey = "models.dev";
    private static readonly HashSet<string> PresetProviderIds = new(StringComparer.Ordinal)
    {
        "openai", "openrouter", "deepseek", "anthropic", "google", "volcengine",
        "alibaba-cn", "alibaba", "moonshotai-cn", "moonshotai", "zhipuai", "zai",
        "minimax-cn", "minimax", "tencent-tokenhub", "stepfun", "xiaomi",
        "siliconflow-cn", "siliconflow", "xai", "mistral", "groq", "togetherai",
        "fireworks-ai", "nvidia", "ollama-cloud"
    };
    private static readonly string[] ModelFields =
    [
        "name", "modalities", "limit", "reasoning", "reasoning_options",
        "tool_call", "structured_output", "cost", "family"
    ];

    private readonly object sync = new();
    private readonly SemaphoreSlim bootstrapLock = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private Dictionary<string, JsonElement>? providers;
    private bool dbChecked;
    private DateTimeOffset nextRefresh;
    private DateTimeOffset? fetchedAt;
    private bool stale = true;
    private Task? updating;

    internal object Read(string provider) =>
        ReadAsync(provider, forceRefresh: false, CancellationToken.None).GetAwaiter().GetResult();

    internal async Task<object> ReadAsync(string provider, bool forceRefresh, CancellationToken ct)
    {
        CatalogRules.Id(provider);
        await EnsureFreshAsync(forceRefresh, actor: null, ct).ConfigureAwait(false);
        var (snapshot, when, cached) = SnapshotState();
        var known = snapshot.TryGetValue(provider, out var entry) && entry.ValueKind == JsonValueKind.Object;
        JsonElement? models = known && entry.TryGetProperty("models", out var list) && list.ValueKind == JsonValueKind.Object ? list : null;
        return new
        {
            source = "Models.dev",
            fetchedAt = when,
            stale = cached,
            baseUrl = known ? CompatibleBaseUrl(entry) : null,
            models = models?.EnumerateObject()
                .Where(x => CatalogRules.IsRemote(x.Name) && x.Value.ValueKind == JsonValueKind.Object)
                .Select(x => Project(x.Name, x.Value))
                .ToArray() ?? []
        };
    }

    internal async Task<object> ListProvidersAsync(bool forceRefresh, CancellationToken ct)
    {
        await EnsureFreshAsync(forceRefresh, actor: null, ct).ConfigureAwait(false);
        var (snapshot, when, cached) = SnapshotState();
        var list = new List<object>(snapshot.Count);
        var totalModels = 0;
        foreach (var (id, entry) in snapshot.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (!CatalogRules.IsId(id) || entry.ValueKind != JsonValueKind.Object) continue;
            var baseUrl = CompatibleBaseUrl(entry);
            if (baseUrl is null && !PresetProviderIds.Contains(id)) continue;
            var count = entry.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Object
                ? models.EnumerateObject().Count(x => CatalogRules.IsRemote(x.Name) && x.Value.ValueKind == JsonValueKind.Object)
                : 0;
            if (count == 0) continue;
            totalModels += count;
            var name = Get(entry, "name") is { ValueKind: JsonValueKind.String } n && !string.IsNullOrWhiteSpace(n.GetString())
                ? n.GetString()!
                : id;
            var doc = Get(entry, "doc") is { ValueKind: JsonValueKind.String } d && Uri.TryCreate(d.GetString(), UriKind.Absolute, out var docUri) && docUri.Scheme == Uri.UriSchemeHttps
                ? docUri.AbsoluteUri
                : null;
            list.Add(new
            {
                id,
                name,
                baseUrl,
                documentation = doc,
                modelCount = count
            });
        }
        return new
        {
            source = "Models.dev",
            fetchedAt = when,
            stale = cached,
            providerCount = list.Count,
            modelCount = totalModels,
            providers = list
        };
    }

    internal async Task<object> RefreshCatalogAsync(string? actor, CancellationToken ct)
    {
        await EnsureFreshAsync(forceRefresh: true, actor, ct).ConfigureAwait(false);
        var (snapshot, when, cached) = SnapshotState();
        var modelCount = snapshot.Values.Sum(entry =>
            entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("models", out var m) && m.ValueKind == JsonValueKind.Object
                ? m.EnumerateObject().Count(x => CatalogRules.IsRemote(x.Name))
                : 0);
        return new
        {
            source = "Models.dev",
            fetchedAt = when,
            stale = cached,
            refreshed = !cached,
            providerCount = snapshot.Count,
            modelCount
        };
    }

    private (Dictionary<string, JsonElement> Snapshot, DateTimeOffset? FetchedAt, bool Stale) SnapshotState()
    {
        lock (sync)
        {
            EnsureBundledLocked();
            return (providers!, fetchedAt, stale);
        }
    }

    private void EnsureBundledLocked()
    {
        if (providers != null) return;
        using var resource = typeof(ProviderDirectory).Assembly.GetManifestResourceStream("Kun.ModelGateway.provider-catalog.json.gz")!;
        using var gzip = new GZipStream(resource, CompressionMode.Decompress);
        providers = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(gzip)!;
    }

    private async Task EnsureDbBaselineAsync(CancellationToken ct)
    {
        if (dbChecked || data is null) return;
        await bootstrapLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (dbChecked) return;
            try
            {
                await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
                var saved = await session.Context.ProviderDirectorySnapshots.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.SourceKey == SnapshotKey, ct).ConfigureAwait(false);
                if (saved is { CompressedPayload.Length: > 0 })
                {
                    using var ms = new MemoryStream(saved.CompressedPayload, writable: false);
                    using var gzip = new GZipStream(ms, CompressionMode.Decompress);
                    var restored = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(gzip);
                    if (restored is not null && restored.ContainsKey("openai") && restored.ContainsKey("deepseek"))
                    {
                        lock (sync)
                        {
                            if (fetchedAt is null || saved.FetchedAt > fetchedAt.Value)
                            {
                                providers = restored;
                                fetchedAt = saved.FetchedAt;
                                var fresh = (DateTimeOffset.UtcNow - saved.FetchedAt) < TimeSpan.FromHours(6);
                                stale = !fresh;
                                nextRefresh = fresh ? saved.FetchedAt.AddHours(6) : DateTimeOffset.UtcNow;
                            }
                        }
                    }
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // 数据库尚未迁移或不可达时回退随包目录快照。
            }
            finally
            {
                dbChecked = true;
            }
        }
        finally
        {
            bootstrapLock.Release();
        }
    }

    private async Task EnsureFreshAsync(bool forceRefresh, string? actor, CancellationToken ct)
    {
        await EnsureDbBaselineAsync(ct).ConfigureAwait(false);
        Task? waitTask = null;
        lock (sync)
        {
            EnsureBundledLocked();
            var due = forceRefresh || DateTimeOffset.UtcNow >= nextRefresh;
            if (due)
            {
                if (updating == null || updating.IsCompleted)
                {
                    updating = RefreshAsync(actor, lifetime.Token);
                }
                waitTask = updating;
            }
        }

        if (waitTask is not null)
        {
            var timeout = forceRefresh ? TimeSpan.FromSeconds(15) : TimeSpan.FromSeconds(4);
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delayTask = Task.Delay(timeout, delayCts.Token);
            var completed = await Task.WhenAny(waitTask, delayTask).ConfigureAwait(false);
            if (completed == waitTask)
            {
                await delayCts.CancelAsync().ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
        }
    }

    private async Task RefreshAsync(string? actor, CancellationToken ct)
    {
        try
        {
            using var client = clients.CreateClient("kun-provider-directory");
            var bytes = await client.GetByteArrayAsync(new Uri("https://models.dev/api.json?type=all"), ct).ConfigureAwait(false);
            var (slimmed, compressed, modelCount) = SlimAndCompress(bytes);
            if (!slimmed.ContainsKey("openai") || !slimmed.ContainsKey("deepseek")) throw new JsonException();
            var now = DateTimeOffset.UtcNow;
            lock (sync)
            {
                providers = slimmed;
                fetchedAt = now;
                nextRefresh = now.AddHours(6);
                stale = false;
            }
            if (data is not null)
            {
                await PersistSnapshotAsync(compressed, slimmed.Count, modelCount, now, actor, ct).ConfigureAwait(false);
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

    private async Task PersistSnapshotAsync(byte[] compressed, int providerCount, int modelCount, DateTimeOffset now, string? actor, CancellationToken ct)
    {
        try
        {
            await using var session = await data!.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
            var db = session.Context;
            var existing = await db.ProviderDirectorySnapshots.FindAsync([SnapshotKey], ct).ConfigureAwait(false);
            if (existing is null)
            {
                db.ProviderDirectorySnapshots.Add(new ProviderDirectorySnapshotRow
                {
                    SourceKey = SnapshotKey,
                    CompressedPayload = compressed,
                    ProviderCount = providerCount,
                    ModelCount = modelCount,
                    FetchedAt = now,
                    UpdatedBy = actor
                });
            }
            else
            {
                existing.CompressedPayload = compressed;
                existing.ProviderCount = providerCount;
                existing.ModelCount = modelCount;
                existing.FetchedAt = now;
                existing.UpdatedBy = actor ?? existing.UpdatedBy;
            }
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // 快照缓存写入失败不影响内存最新目录响应。
        }
    }

    private static (Dictionary<string, JsonElement> Slimmed, byte[] Compressed, int ModelCount) SlimAndCompress(byte[] rawData)
    {
        using var doc = JsonDocument.Parse(rawData);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
        using var buffer = new MemoryStream();
        var modelCount = 0;
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!CatalogRules.IsId(prop.Name) || prop.Value.ValueKind != JsonValueKind.Object) continue;
                var isPreset = PresetProviderIds.Contains(prop.Name);
                if (!isPreset && CompatibleBaseUrl(prop.Value) is null) continue;
                if (!prop.Value.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Object) continue;

                var hasModel = false;
                foreach (var m in models.EnumerateObject())
                {
                    if (CatalogRules.IsRemote(m.Name) && m.Value.ValueKind == JsonValueKind.Object)
                    {
                        hasModel = true;
                        break;
                    }
                }
                if (!hasModel) continue;

                writer.WritePropertyName(prop.Name);
                writer.WriteStartObject();
                foreach (var field in new[] { "name", "npm", "api", "doc" })
                {
                    if (prop.Value.TryGetProperty(field, out var val) && val.ValueKind != JsonValueKind.Null)
                    {
                        writer.WritePropertyName(field);
                        val.WriteTo(writer);
                    }
                }
                writer.WritePropertyName("models");
                writer.WriteStartObject();
                foreach (var m in models.EnumerateObject())
                {
                    if (!CatalogRules.IsRemote(m.Name) || m.Value.ValueKind != JsonValueKind.Object) continue;
                    modelCount++;
                    writer.WritePropertyName(m.Name);
                    writer.WriteStartObject();
                    foreach (var mf in ModelFields)
                    {
                        if (m.Value.TryGetProperty(mf, out var mv) && mv.ValueKind != JsonValueKind.Null)
                        {
                            writer.WritePropertyName(mf);
                            mv.WriteTo(writer);
                        }
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }

        var slimBytes = buffer.ToArray();
        var parsed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(slimBytes) ?? throw new JsonException();
        using var compressedStream = new MemoryStream();
        using (var gzip = new GZipStream(compressedStream, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(slimBytes, 0, slimBytes.Length);
        }
        return (parsed, compressedStream.ToArray(), modelCount);
    }

    public void Dispose()
    {
        lifetime.Cancel();
        lifetime.Dispose();
        bootstrapLock.Dispose();
    }

    internal static string? CompatibleBaseUrl(JsonElement provider)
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
