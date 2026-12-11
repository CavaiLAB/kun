using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Kun.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Kun.ModelGateway;

internal sealed record VaultEntryInput(
    string Key,
    string? Value = null,
    bool IsSecret = true,
    string? Comment = null,
    bool KeepExisting = false);

internal sealed record VaultItemInput(
    string Id,
    string Name,
    string Category,
    string Environment,
    VaultEntryInput[] Entries,
    int Revision = 0,
    string? FolderPath = "/",
    string? Description = null,
    string? TargetUrl = null,
    string? ProviderPreset = null,
    string[]? Tags = null,
    string? ChangeSummary = null);

internal sealed record VaultRollbackInput(int TargetVersion, int Revision);
internal sealed record VaultRevealInput(string? Key = null);

internal sealed record SaveToVaultInput(
    string? Id = null,
    string? Name = null,
    string? Environment = "production",
    string? FolderPath = "/models");

internal sealed record UpstreamPreviewInput(
    string Provider,
    string BaseUrl,
    string? UpstreamId = null,
    string? ConnectionMode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UpstreamApiKeyInput[]? ApiKeys = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? VaultItemId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CredentialRef = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ManagementBaseUrl = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ManagementToken = null);

internal sealed record StoredVaultEntry(
    string Key,
    bool IsSecret,
    string? PlainValue,
    string? ProtectedValue,
    string MaskedValue,
    string? Comment);

internal sealed record VaultEntryView(
    string Key,
    string? Value,
    string MaskedValue,
    bool IsSecret,
    string? Comment);

internal sealed record VaultUpstreamRefView(string Id, string Label, string Provider, string BaseUrl);

internal sealed record ResolvedVaultKey(string Id, string Name, string Token, string MaskedKey);

internal sealed record ResolvedVaultUpstream(
    string ItemId,
    string Name,
    string Environment,
    int Version,
    string? BaseUrl,
    ResolvedVaultKey[] ApiKeys,
    string? ManagementBaseUrl,
    string? ManagementToken,
    string? ManagementTokenMask);

internal static partial class ConfigVault
{
    internal const string VaultPurpose = "Kun.ModelGateway.ConfigVault.v1";
    internal const int MaxEntries = 64;
    internal const int MaxVersionsRetained = 20;

    private static readonly HashSet<string> ValidCategories = new(StringComparer.Ordinal)
    {
        "model-provider", "mcp-connector", "env-config", "login-credential"
    };

    private static readonly HashSet<string> ValidEnvironments = new(StringComparer.Ordinal)
    {
        "production", "staging", "development", "shared"
    };

    internal static IDataProtector Protector(IDataProtectionProvider provider, string itemId, int version) =>
        provider.CreateProtector(VaultPurpose, itemId, version.ToString(CultureInfo.InvariantCulture));

    internal static StoredVaultEntry[] ParseEntries(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? []
            : JsonSerializer.Deserialize<StoredVaultEntry[]>(json, JsonSerializerOptions.Web) ?? [];

    internal static string ReferenceUri(string environment, string id) => $"vault://{environment}/{id}";

    internal static async Task<object> ListAsync(IDataService data, CancellationToken ct)
    {
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        var items = await db.VaultItems.AsNoTracking()
            .OrderByDescending(x => x.UpdatedAt)
            .ThenBy(x => x.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        var upstreams = await db.Upstreams.AsNoTracking()
            .Where(x => x.VaultItemId != null)
            .Select(x => new { x.VaultItemId, x.Id, x.Label, x.Provider, x.BaseUrl })
            .ToListAsync(ct).ConfigureAwait(false);

        var refsByVault = upstreams
            .GroupBy(x => x.VaultItemId!, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.Select(u => new VaultUpstreamRefView(u.Id, u.Label, u.Provider, u.BaseUrl)).OrderBy(u => u.Id, StringComparer.Ordinal).ToArray(),
                StringComparer.Ordinal);

        var views = items.Select(row => ProjectItem(row, refsByVault.GetValueOrDefault(row.Id, []))).ToArray();
        var byCategory = ValidCategories.ToDictionary(
            c => c,
            c => items.Count(x => x.Category == c),
            StringComparer.Ordinal);
        var byEnvironment = ValidEnvironments.ToDictionary(
            e => e,
            e => items.Count(x => x.Environment == e),
            StringComparer.Ordinal);

        return new
        {
            items = views,
            summary = new
            {
                total = items.Count,
                byCategory,
                byEnvironment,
                linkedUpstreams = upstreams.Count
            }
        };
    }

    internal static async Task<object> ListUpstreamOptionsAsync(IDataService data, IDataProtectionProvider protection, CancellationToken ct)
    {
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var items = await session.Context.VaultItems.AsNoTracking()
            .OrderByDescending(x => x.Category == "model-provider")
            .ThenBy(x => x.Name)
            .ThenBy(x => x.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        var options = new List<object>(items.Count);
        foreach (var row in items)
        {
            var resolved = TryResolveForUpstream(row, protection);
            var entries = ParseEntries(row.EntriesJson);
            var baseUrl = resolved?.BaseUrl ?? entries.FirstOrDefault(e => !e.IsSecret && IsBaseUrlKey(e.Key))?.PlainValue ?? row.TargetUrl;
            var maskedKeys = resolved?.ApiKeys.Select(k => new UpstreamApiKeyView(k.Id, k.Name, k.MaskedKey)).ToArray()
                ?? entries.Where(e => e.IsSecret && !string.Equals(e.Key, "MANAGEMENT_TOKEN", StringComparison.OrdinalIgnoreCase))
                    .Select(e => new UpstreamApiKeyView(e.Key.ToLowerInvariant(), string.IsNullOrWhiteSpace(e.Comment) ? e.Key : e.Comment!, e.MaskedValue))
                    .ToArray();
            options.Add(new
            {
                row.Id,
                row.Name,
                row.Category,
                row.Environment,
                row.FolderPath,
                row.ProviderPreset,
                BaseUrl = baseUrl,
                ReferenceUri = ReferenceUri(row.Environment, row.Id),
                row.CurrentVersion,
                ApiKeys = maskedKeys,
                ManagementBaseUrl = resolved?.ManagementBaseUrl ?? entries.FirstOrDefault(e => !e.IsSecret && string.Equals(e.Key, "MANAGEMENT_BASE_URL", StringComparison.OrdinalIgnoreCase))?.PlainValue,
                ManagementTokenMask = resolved?.ManagementTokenMask ?? entries.FirstOrDefault(e => e.IsSecret && string.Equals(e.Key, "MANAGEMENT_TOKEN", StringComparison.OrdinalIgnoreCase))?.MaskedValue
            });
        }
        return options;
    }

    internal static async Task<object> ListVersionsAsync(IDataService data, string id, CancellationToken ct)
    {
        var key = CatalogRules.Id(id);
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        var item = await db.VaultItems.AsNoTracking().SingleOrDefaultAsync(x => x.Id == key, ct).ConfigureAwait(false)
            ?? throw CatalogRules.Missing();
        var versions = await db.VaultVersions.AsNoTracking()
            .Where(x => x.ItemId == key)
            .OrderByDescending(x => x.Version)
            .ToListAsync(ct).ConfigureAwait(false);

        return new
        {
            itemId = item.Id,
            currentVersion = item.CurrentVersion,
            revision = item.Revision,
            versions = versions.Select(v =>
            {
                var entries = ParseEntries(v.EntriesJson);
                return new
                {
                    v.Version,
                    v.Summary,
                    v.ChangedKeys,
                    entryCount = entries.Length,
                    secretCount = entries.Count(e => e.IsSecret),
                    keys = entries.Select(e => new { e.Key, e.IsSecret, e.MaskedValue }).ToArray(),
                    v.CreatedAt,
                    v.CreatedBy
                };
            }).ToArray()
        };
    }

    internal static async Task SaveItemAsync(
        ModelCatalogDbContext db,
        string? routeId,
        VaultItemInput input,
        string actor,
        IDataProtectionProvider protection,
        CancellationToken ct)
    {
        var id = CatalogRules.Id(input.Id);
        if (routeId is not null && routeId != id) throw CatalogRules.Invalid("id");
        var name = CatalogRules.Label(input.Name);
        if (!ValidCategories.Contains(input.Category)) throw CatalogRules.Invalid("category");
        if (!ValidEnvironments.Contains(input.Environment)) throw CatalogRules.Invalid("environment");
        var folder = NormalizeFolder(input.FolderPath);
        var description = NormalizeOptionalText(input.Description, 500, "description") ?? "";
        var targetUrl = NormalizeOptionalText(input.TargetUrl, 1024, "targetUrl");
        var preset = string.IsNullOrWhiteSpace(input.ProviderPreset) ? null : CatalogRules.Id(input.ProviderPreset.Trim());
        var tags = NormalizeTags(input.Tags);
        if (input.Entries is not { Length: > 0 and <= MaxEntries }) throw CatalogRules.Invalid("entries");

        var existing = await db.VaultItems.FindAsync([id], ct).ConfigureAwait(false);
        var isUpdate = routeId is not null;
        if (isUpdate && existing is null) throw CatalogRules.Missing();
        if (input.Revision != (existing?.Revision ?? 0) || isUpdate != (existing is not null))
            throw CatalogRules.Conflict("revision");

        var now = DateTimeOffset.UtcNow;
        var existingEntries = existing is null ? [] : ParseEntries(existing.EntriesJson);
        var existingByKey = existingEntries.ToDictionary(x => x.Key, StringComparer.Ordinal);
        var oldProtector = existing is null ? null : Protector(protection, id, existing.CurrentVersion);

        var resolvedInputs = new List<(string Key, bool IsSecret, string RawValue, string? Comment, bool ValueChanged)>(input.Entries.Length);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var anySecretChanged = false;

        foreach (var entry in input.Entries)
        {
            if (entry is null) throw CatalogRules.Invalid("entries");
            var key = ValidateEntryKey(entry.Key);
            if (!seenKeys.Add(key)) throw CatalogRules.Invalid("entries");
            var comment = NormalizeOptionalText(entry.Comment, 200, "entries");
            existingByKey.TryGetValue(key, out var prev);

            string raw;
            bool valueChanged;
            if (entry.IsSecret)
            {
                var incoming = entry.Value;
                if (string.IsNullOrEmpty(incoming) || entry.KeepExisting)
                {
                    if (prev is null || !prev.IsSecret || string.IsNullOrEmpty(prev.ProtectedValue) || oldProtector is null)
                        throw CatalogRules.Invalid("entries");
                    try
                    {
                        raw = oldProtector.Unprotect(prev.ProtectedValue);
                    }
                    catch (CryptographicException)
                    {
                        throw CatalogRules.Invalid("entries");
                    }
                    valueChanged = false;
                }
                else
                {
                    ValidateEntryValue(incoming, requireNonEmpty: true);
                    raw = incoming;
                    var prevRaw = TryUnprotect(prev, oldProtector);
                    valueChanged = prevRaw is null || !string.Equals(prevRaw, raw, StringComparison.Ordinal);
                    if (valueChanged) anySecretChanged = true;
                }
            }
            else
            {
                raw = entry.Value ?? "";
                ValidateEntryValue(raw, requireNonEmpty: false);
                valueChanged = prev is null || prev.IsSecret || !string.Equals(prev.PlainValue ?? "", raw, StringComparison.Ordinal);
            }

            resolvedInputs.Add((key, entry.IsSecret, raw, comment, valueChanged));
        }

        var removedKeys = existingEntries.Where(e => !seenKeys.Contains(e.Key)).Select(e => e.Key).ToArray();
        if (removedKeys.Any(k => existingByKey[k].IsSecret)) anySecretChanged = true;

        var changedKeys = resolvedInputs.Where(x => x.ValueChanged).Select(x => x.Key)
            .Concat(removedKeys)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var entriesChanged = existing is null || changedKeys.Length > 0 ||
            !existingEntries.Select(e => (e.Key, e.IsSecret, e.Comment)).SequenceEqual(resolvedInputs.Select(r => (r.Key, r.IsSecret, r.Comment)));

        var nextVersion = existing is null ? 1 : (entriesChanged ? existing.CurrentVersion + 1 : existing.CurrentVersion);
        var nextProtector = Protector(protection, id, nextVersion);
        var storedEntries = entriesChanged
            ? resolvedInputs.Select(r => r.IsSecret
                ? new StoredVaultEntry(r.Key, true, null, nextProtector.Protect(r.RawValue), CatalogRules.MaskApiKey(r.RawValue), r.Comment)
                : new StoredVaultEntry(r.Key, false, r.RawValue, null, r.RawValue, r.Comment)).ToArray()
            : existingEntries;
        var entriesJson = entriesChanged ? JsonSerializer.Serialize(storedEntries, JsonSerializerOptions.Web) : existing!.EntriesJson;

        if (existing is null)
        {
            existing = new VaultItemRow
            {
                Id = id,
                CreatedAt = now,
                LastRotatedAt = resolvedInputs.Any(x => x.IsSecret) ? now : null
            };
            db.VaultItems.Add(existing);
        }
        else if (anySecretChanged)
        {
            existing.LastRotatedAt = now;
        }

        existing.Name = name;
        existing.Category = input.Category;
        existing.Environment = input.Environment;
        existing.FolderPath = folder;
        existing.Description = description;
        existing.TargetUrl = targetUrl;
        existing.ProviderPreset = preset;
        existing.Tags = tags;
        existing.EntriesJson = entriesJson;
        existing.CurrentVersion = nextVersion;
        existing.UpdatedAt = now;
        existing.UpdatedBy = actor;
        existing.Revision++;

        if (entriesChanged)
        {
            var summary = NormalizeOptionalText(input.ChangeSummary, 200, "changeSummary")
                ?? (nextVersion == 1
                    ? "初始创建配置项"
                    : anySecretChanged
                        ? "轮换或更新密钥配置"
                        : "更新配置字段");
            db.VaultVersions.Add(new VaultVersionRow
            {
                ItemId = id,
                Version = nextVersion,
                EntriesJson = entriesJson,
                Summary = summary,
                ChangedKeys = changedKeys.Length > 0 ? changedKeys : resolvedInputs.Select(x => x.Key).ToArray(),
                CreatedAt = now,
                CreatedBy = actor
            });
            await PruneOldVersionsAsync(db, id, nextVersion, ct).ConfigureAwait(false);
        }
    }

    internal static async Task RollbackAsync(
        ModelCatalogDbContext db,
        string id,
        VaultRollbackInput input,
        string actor,
        IDataProtectionProvider protection,
        CancellationToken ct)
    {
        var key = CatalogRules.Id(id);
        var item = await db.VaultItems.FindAsync([key], ct).ConfigureAwait(false) ?? throw CatalogRules.Missing();
        if (input.Revision != item.Revision) throw CatalogRules.Conflict("revision");
        if (input.TargetVersion < 1 || input.TargetVersion >= item.CurrentVersion)
            throw CatalogRules.Invalid("targetVersion");

        var snapshot = await db.VaultVersions.FindAsync([key, input.TargetVersion], ct).ConfigureAwait(false)
            ?? throw CatalogRules.Missing();
        var historicalEntries = ParseEntries(snapshot.EntriesJson);
        var oldProtector = Protector(protection, key, input.TargetVersion);
        var nextVersion = item.CurrentVersion + 1;
        var nextProtector = Protector(protection, key, nextVersion);

        var rewrapped = new List<StoredVaultEntry>(historicalEntries.Length);
        foreach (var entry in historicalEntries)
        {
            if (entry.IsSecret)
            {
                if (string.IsNullOrEmpty(entry.ProtectedValue)) throw CatalogRules.Invalid("targetVersion");
                var raw = oldProtector.Unprotect(entry.ProtectedValue);
                rewrapped.Add(entry with { PlainValue = null, ProtectedValue = nextProtector.Protect(raw), MaskedValue = CatalogRules.MaskApiKey(raw) });
            }
            else
            {
                rewrapped.Add(entry);
            }
        }

        var now = DateTimeOffset.UtcNow;
        var json = JsonSerializer.Serialize(rewrapped, JsonSerializerOptions.Web);
        item.EntriesJson = json;
        item.CurrentVersion = nextVersion;
        item.UpdatedAt = now;
        item.UpdatedBy = actor;
        if (rewrapped.Any(e => e.IsSecret)) item.LastRotatedAt = now;
        item.Revision++;

        db.VaultVersions.Add(new VaultVersionRow
        {
            ItemId = key,
            Version = nextVersion,
            EntriesJson = json,
            Summary = $"回滚至版本 v{input.TargetVersion}",
            ChangedKeys = rewrapped.Select(e => e.Key).ToArray(),
            CreatedAt = now,
            CreatedBy = actor
        });
        await PruneOldVersionsAsync(db, key, nextVersion, ct).ConfigureAwait(false);
    }

    internal static async Task DeleteItemAsync(ModelCatalogDbContext db, string id, RevisionInput input, CancellationToken ct)
    {
        var key = CatalogRules.Id(id);
        var item = await db.VaultItems.FindAsync([key], ct).ConfigureAwait(false) ?? throw CatalogRules.Missing();
        if (input.Revision != item.Revision) throw CatalogRules.Conflict("revision");
        if (await db.Upstreams.AnyAsync(x => x.VaultItemId == key, ct).ConfigureAwait(false))
            throw CatalogRules.Conflict("inUse");
        db.VaultItems.Remove(item);
    }

    internal static async Task<object> RevealAsync(
        ModelCatalogDbContext db,
        string id,
        string? requestedKey,
        IDataProtectionProvider protection,
        CancellationToken ct)
    {
        var key = CatalogRules.Id(id);
        var item = await db.VaultItems.AsNoTracking().SingleOrDefaultAsync(x => x.Id == key, ct).ConfigureAwait(false)
            ?? throw CatalogRules.Missing();
        var entries = ParseEntries(item.EntriesJson);
        var protector = Protector(protection, item.Id, item.CurrentVersion);
        var filterKey = string.IsNullOrWhiteSpace(requestedKey) ? null : ValidateEntryKey(requestedKey);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            if (filterKey is not null && !string.Equals(entry.Key, filterKey, StringComparison.Ordinal)) continue;
            if (entry.IsSecret)
            {
                if (string.IsNullOrEmpty(entry.ProtectedValue)) continue;
                values[entry.Key] = protector.Unprotect(entry.ProtectedValue);
            }
            else
            {
                values[entry.Key] = entry.PlainValue ?? "";
            }
        }

        if (filterKey is not null && values.Count == 0) throw CatalogRules.Missing();
        return new
        {
            id = item.Id,
            version = item.CurrentVersion,
            revealedAt = DateTimeOffset.UtcNow,
            values
        };
    }

    internal static async Task<string> UpsertFromUpstreamAsync(
        ModelCatalogDbContext db,
        string upstreamId,
        UpstreamInput upstreamInput,
        ModelUpstreamBinding binding,
        SaveToVaultInput save,
        string actor,
        IDataProtectionProvider protection,
        CancellationToken ct)
    {
        var vaultId = !string.IsNullOrWhiteSpace(save.Id) ? CatalogRules.Id(save.Id.Trim()) : CatalogRules.Id(upstreamId + "-vault");
        var env = string.IsNullOrWhiteSpace(save.Environment) ? "production" : save.Environment.Trim();
        var folder = string.IsNullOrWhiteSpace(save.FolderPath) ? "/models" : save.FolderPath;
        var existing = await db.VaultItems.FindAsync([vaultId], ct).ConfigureAwait(false);
        var name = !string.IsNullOrWhiteSpace(save.Name) ? save.Name.Trim() : (CatalogRules.Label(upstreamInput.Label) + " 凭据");

        var entries = new List<VaultEntryInput>
        {
            new("BASE_URL", binding.BaseUrl, IsSecret: false, Comment: "供应商接口地址")
        };

        if (upstreamInput.ApiKeys is { Length: > 0 })
        {
            var idx = 0;
            foreach (var k in upstreamInput.ApiKeys)
            {
                if (k is null) continue;
                var raw = k.ApiKey?.Trim();
                if (string.IsNullOrEmpty(raw)) continue;
                idx++;
                var entryKey = idx == 1 ? "API_KEY" : $"API_KEY_{idx}";
                var comment = string.IsNullOrWhiteSpace(k.Name) ? $"密钥 {idx}" : k.Name.Trim();
                entries.Add(new VaultEntryInput(entryKey, raw, IsSecret: true, Comment: comment));
            }
        }

        if (binding.Provider == "gpuworks" && !string.IsNullOrWhiteSpace(upstreamInput.ManagementBaseUrl))
        {
            entries.Add(new VaultEntryInput("MANAGEMENT_BASE_URL", upstreamInput.ManagementBaseUrl.Trim(), IsSecret: false, Comment: "GPUWorks 管理地址"));
            if (!string.IsNullOrWhiteSpace(upstreamInput.ManagementToken))
            {
                entries.Add(new VaultEntryInput("MANAGEMENT_TOKEN", upstreamInput.ManagementToken.Trim(), IsSecret: true, Comment: "GPUWorks 平台令牌"));
            }
        }

        var vaultInput = new VaultItemInput(
            Id: vaultId,
            Name: name,
            Category: "model-provider",
            Environment: env,
            Entries: [.. entries],
            Revision: existing?.Revision ?? 0,
            FolderPath: folder,
            Description: $"由模型服务供应商「{upstreamInput.Label}」（{upstreamId}）同步保存",
            TargetUrl: binding.BaseUrl,
            ProviderPreset: upstreamInput.CatalogId,
            Tags: ["model-gateway", binding.Provider],
            ChangeSummary: existing is null ? $"从供应商 {upstreamId} 创建" : $"从供应商 {upstreamId} 同步更新");

        await SaveItemAsync(db, existing is null ? null : vaultId, vaultInput, actor, protection, ct).ConfigureAwait(false);
        return vaultId;
    }

    internal static ResolvedVaultUpstream? TryResolveForUpstream(VaultItemRow? row, IDataProtectionProvider protection)
    {
        if (row is null) return null;
        var entries = ParseEntries(row.EntriesJson);
        var protector = Protector(protection, row.Id, row.CurrentVersion);
        string? baseUrl = null;
        string? mgmtUrl = null;
        string? mgmtToken = null;
        string? mgmtMask = null;
        var preferredKeys = new List<ResolvedVaultKey>();
        var fallbackSecretKeys = new List<ResolvedVaultKey>();

        foreach (var entry in entries)
        {
            string? val;
            if (entry.IsSecret)
            {
                if (string.IsNullOrEmpty(entry.ProtectedValue)) continue;
                try
                {
                    val = protector.Unprotect(entry.ProtectedValue);
                }
                catch (CryptographicException)
                {
                    continue;
                }
            }
            else
            {
                val = entry.PlainValue;
            }

            if (string.IsNullOrWhiteSpace(val)) continue;
            var trimmed = val.Trim();

            if (string.Equals(entry.Key, "MANAGEMENT_BASE_URL", StringComparison.OrdinalIgnoreCase))
            {
                mgmtUrl = trimmed;
                continue;
            }
            if (string.Equals(entry.Key, "MANAGEMENT_TOKEN", StringComparison.OrdinalIgnoreCase))
            {
                mgmtToken = trimmed;
                mgmtMask = CatalogRules.MaskApiKey(trimmed);
                continue;
            }
            if (!entry.IsSecret && baseUrl is null && IsBaseUrlKey(entry.Key))
            {
                baseUrl = trimmed;
                continue;
            }

            var displayName = string.IsNullOrWhiteSpace(entry.Comment) ? entry.Key : entry.Comment!;
            var keyRecord = new ResolvedVaultKey(entry.Key.ToLowerInvariant(), displayName, trimmed, CatalogRules.MaskApiKey(trimmed));
            if (IsApiKeyName(entry.Key))
            {
                preferredKeys.Add(keyRecord);
            }
            else if (entry.IsSecret)
            {
                fallbackSecretKeys.Add(keyRecord);
            }
        }

        baseUrl ??= row.TargetUrl;
        var keys = preferredKeys.Count > 0 ? preferredKeys.ToArray() : fallbackSecretKeys.ToArray();
        return new ResolvedVaultUpstream(
            row.Id,
            row.Name,
            row.Environment,
            row.CurrentVersion,
            baseUrl,
            keys,
            mgmtUrl,
            mgmtToken,
            mgmtMask);
    }

    private static bool IsBaseUrlKey(string key) =>
        key.Equals("BASE_URL", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("OPENAI_BASE_URL", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("API_BASE_URL", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("ENDPOINT", StringComparison.OrdinalIgnoreCase);

    private static bool IsApiKeyName(string key) =>
        key.Equals("API_KEY", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("API_KEY_", StringComparison.OrdinalIgnoreCase) ||
        key.EndsWith("_API_KEY", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("BEARER_TOKEN", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("ACCESS_TOKEN", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("TOKEN", StringComparison.OrdinalIgnoreCase);

    private static object ProjectItem(VaultItemRow row, VaultUpstreamRefView[] referencedBy)
    {
        var entries = ParseEntries(row.EntriesJson);
        return new
        {
            row.Id,
            row.Name,
            row.Category,
            row.Environment,
            row.FolderPath,
            row.Description,
            row.TargetUrl,
            row.ProviderPreset,
            row.Tags,
            ReferenceUri = ReferenceUri(row.Environment, row.Id),
            row.CurrentVersion,
            row.Revision,
            row.CreatedAt,
            row.UpdatedAt,
            row.UpdatedBy,
            row.LastRotatedAt,
            SecretCount = entries.Count(e => e.IsSecret),
            ConfigCount = entries.Count(e => !e.IsSecret),
            Entries = entries.Select(e => new VaultEntryView(
                e.Key,
                e.IsSecret ? null : e.PlainValue,
                e.MaskedValue,
                e.IsSecret,
                e.Comment)).ToArray(),
            ReferencedBy = referencedBy
        };
    }

    private static async Task PruneOldVersionsAsync(ModelCatalogDbContext db, string itemId, int latestVersion, CancellationToken ct)
    {
        var cutoff = latestVersion - MaxVersionsRetained;
        if (cutoff < 1) return;
        var stale = await db.VaultVersions
            .Where(x => x.ItemId == itemId && x.Version <= cutoff)
            .ToListAsync(ct).ConfigureAwait(false);
        if (stale.Count > 0) db.VaultVersions.RemoveRange(stale);
    }

    private static string? TryUnprotect(StoredVaultEntry? entry, IDataProtector? protector)
    {
        if (entry is null || !entry.IsSecret || string.IsNullOrEmpty(entry.ProtectedValue) || protector is null)
            return null;
        try
        {
            return protector.Unprotect(entry.ProtectedValue);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static string ValidateEntryKey(string? raw)
    {
        var trimmed = raw?.Trim();
        if (string.IsNullOrEmpty(trimmed) || !EntryKeyRegex().IsMatch(trimmed))
            throw CatalogRules.Invalid("entries");
        return trimmed;
    }

    private static void ValidateEntryValue(string value, bool requireNonEmpty)
    {
        if ((requireNonEmpty && string.IsNullOrWhiteSpace(value)) || value.Length > 16384 || value.Contains('\0', StringComparison.Ordinal))
            throw CatalogRules.Invalid("entries");
    }

    private static string NormalizeFolder(string? raw)
    {
        var trimmed = string.IsNullOrWhiteSpace(raw) ? "/" : raw.Trim();
        if (!trimmed.StartsWith('/')) trimmed = "/" + trimmed;
        if (trimmed.Length > 1) trimmed = trimmed.TrimEnd('/');
        if (trimmed.Length > 128 || !FolderPathRegex().IsMatch(trimmed))
            throw CatalogRules.Invalid("folderPath");
        return trimmed;
    }

    private static string? NormalizeOptionalText(string? raw, int maxLength, string field)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.Length > maxLength || trimmed.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            throw CatalogRules.Invalid(field);
        return trimmed;
    }

    private static string[] NormalizeTags(string[]? tags)
    {
        if (tags is null or { Length: 0 }) return [];
        if (tags.Length > 16) throw CatalogRules.Invalid("tags");
        var result = new List<string>(tags.Length);
        foreach (var t in tags)
        {
            var trimmed = t?.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;
            if (trimmed.Length > 32 || trimmed.Any(char.IsControl)) throw CatalogRules.Invalid("tags");
            if (!result.Contains(trimmed, StringComparer.Ordinal)) result.Add(trimmed);
        }
        return [.. result];
    }

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_.-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex EntryKeyRegex();

    [GeneratedRegex(@"\A/(?:[A-Za-z0-9._-]+(?:/[A-Za-z0-9._-]+)*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex FolderPathRegex();
}
