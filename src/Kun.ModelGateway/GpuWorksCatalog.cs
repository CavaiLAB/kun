using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Kun.ModelGateway;

internal sealed class GpuWorksUsageReceipt
{
    public Guid Id { get; set; }
    public DateTimeOffset At { get; set; }
    public string UpstreamId { get; set; } = "";
    public string ServedName { get; set; } = "";
    public string? RequestId { get; set; }
    public Guid TenantId { get; set; }
    public string Actor { get; set; } = "";
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
}

internal sealed record GpuWorksUsageComparison(string ServedName, GpuWorksUsageRow Kun, GpuWorksUsageRow GpuWorks);
internal sealed record OnlineGpuWorksManagement(string BaseUrl, string ProtectedToken, string MaskedToken);

internal sealed partial class ModelCatalog
{
    private const string ManagementTokenPurpose = "Kun.ModelGateway.GpuWorksManagementToken.v1";

    private static OnlineGpuWorksManagement? ReadOnlineManagement(Upstream row) =>
        row.ManagementJson is null ? null : JsonSerializer.Deserialize<OnlineGpuWorksManagement>(row.ManagementJson, JsonSerializerOptions.Web);

    private static void ConfigureOnlineManagement(Upstream row, UpstreamInput input, IDataProtectionProvider protection)
    {
        if (input.Provider != "gpuworks")
        {
            if (input.ManagementBaseUrl is not null || input.ManagementToken is not null)
                throw CatalogRules.Invalid("managementBaseUrl");
            row.ManagementJson = null;
            return;
        }

        if (input.ManagementBaseUrl == "")
        {
            if (!string.IsNullOrEmpty(input.ManagementToken)) throw CatalogRules.Invalid("managementToken");
            row.ManagementJson = null;
            return;
        }

        var existing = ReadOnlineManagement(row);
        var address = input.ManagementBaseUrl ?? existing?.BaseUrl;
        var token = input.ManagementToken;
        if (address is null && string.IsNullOrEmpty(token)) return;
        var binding = CatalogRules.Binding("gpuworks", address, null, "managementBaseUrl");
        if (row.ConnectionMode != "internal" && !binding.BaseUrl.StartsWith("https://", StringComparison.Ordinal))
            throw CatalogRules.Invalid("managementBaseUrl");
        if (string.IsNullOrEmpty(token))
        {
            if (existing?.BaseUrl != binding.BaseUrl) throw CatalogRules.Invalid("managementToken");
            return;
        }
        if (!ValidManagementToken(token)) throw CatalogRules.Invalid("managementToken");

        var protector = protection.CreateProtector(ManagementTokenPurpose, row.Id, binding.BaseUrl);
        var stored = new OnlineGpuWorksManagement(binding.BaseUrl, protector.Protect(token), CatalogRules.MaskApiKey(token));
        row.ManagementJson = JsonSerializer.Serialize(stored, JsonSerializerOptions.Web);
    }

    private static bool ValidManagementToken(string value) =>
        value.Length is > 4 and <= 4096 && value.StartsWith("gwp_", StringComparison.Ordinal) &&
        !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));

    private GpuWorksAdapter? GpuWorks(Upstream row, VaultItemRow? vaultRow = null)
    {
        if (row.Provider != "gpuworks" || !IsReviewed(row)) return null;
        if (ReadOnlineManagement(row) is { } online)
        {
            var protector = Protection.CreateProtector(ManagementTokenPurpose, row.Id, online.BaseUrl);
            return new GpuWorksAdapter(clients, new ModelUpstreamBinding("gpuworks", online.BaseUrl, null),
                (request, _, _) =>
                {
                    try { SetManagementToken(request, protector.Unprotect(online.ProtectedToken)); }
                    catch (CryptographicException) { throw GpuWorksAdapter.Unavailable(); }
                    return Task.CompletedTask;
                });
        }
        if (vaultRow is not null && ConfigVault.TryResolveForUpstream(vaultRow, Protection) is { ManagementBaseUrl.Length: > 0, ManagementToken.Length: > 0 } vaultMgmt)
        {
            var endpointBinding = CatalogRules.Binding("gpuworks", vaultMgmt.ManagementBaseUrl, null, "managementBaseUrl");
            if (row.ConnectionMode == "internal" || endpointBinding.BaseUrl.StartsWith("https://", StringComparison.Ordinal))
            {
                return new GpuWorksAdapter(clients, endpointBinding, (request, _, _) =>
                {
                    SetManagementToken(request, vaultMgmt.ManagementToken);
                    return Task.CompletedTask;
                });
            }
        }
        return management is not null && management.TryGetValue(row.Id, out var endpoint) &&
            approved.TryGetValue(row.Id, out var inference) && inference == new ModelUpstreamBinding(row.Provider, row.BaseUrl, row.CredentialRef)
            ? new GpuWorksAdapter(clients, endpoint, AuthorizeManagementAsync)
            : null;
    }

    internal async Task<GpuWorksAdapter> RequireGpuWorksAsync(string id, CancellationToken ct)
    {
        CatalogRules.Id(id);
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var row = await session.Context.Upstreams.FindAsync([id], ct).ConfigureAwait(false) ?? throw CatalogRules.Missing();
        var vaultRow = row.VaultItemId is null ? null : await session.Context.VaultItems.AsNoTracking().SingleOrDefaultAsync(x => x.Id == row.VaultItemId, ct).ConfigureAwait(false);
        return GpuWorks(row, vaultRow) ?? throw CatalogRules.Conflict("managementBinding");
    }

    private async Task AuthorizeManagementAsync(HttpRequestMessage request, ModelUpstreamBinding binding, CancellationToken ct)
    {
        var credential = await ReadUpstreamTokenAsync(binding.CredentialRef!, ct).ConfigureAwait(false);
        SetManagementToken(request, credential);
    }

    private static void SetManagementToken(HttpRequestMessage request, string credential)
    {
        if (!ValidManagementToken(credential)) throw GpuWorksAdapter.Unavailable();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
    }

    internal async Task RecordGpuWorksUsageAsync(GpuWorksUsageReceipt usage, CancellationToken ct)
    {
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        session.Context.GpuWorksUsage.Add(usage);
        await session.Context.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    internal async Task<object> ReconcileGpuWorksUsageAsync(string id, DateOnly day, CancellationToken ct)
    {
        if (day == DateOnly.MaxValue) throw CatalogRules.Invalid("day");
        CatalogRules.Id(id);
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var upstream = await session.Context.Upstreams.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, ct).ConfigureAwait(false)
            ?? throw CatalogRules.Missing();
        var adapter = GpuWorks(upstream) ?? throw CatalogRules.Conflict("managementBinding");
        var prefixes = await InferenceKeyPrefixesAsync(upstream, ct).ConfigureAwait(false);
        var usage = await adapter.ReadUsageAsync(day, prefixes, ct).ConfigureAwait(false);
        var local = await session.Context.GpuWorksUsage.AsNoTracking()
            .Where(x => x.UpstreamId == id && x.At >= usage.From && x.At < usage.To)
            .GroupBy(x => x.ServedName)
            .Select(rows => new GpuWorksUsageRow(rows.Key, rows.LongCount(),
                rows.Sum(x => x.InputTokens ?? 0), rows.Sum(x => x.OutputTokens ?? 0),
                rows.LongCount(x => x.InputTokens == null || x.OutputTokens == null)))
            .ToDictionaryAsync(x => x.ServedName, StringComparer.Ordinal, ct).ConfigureAwait(false);
        var remote = usage.Rows.ToDictionary(x => x.ServedName, StringComparer.Ordinal);
        var rows = local.Keys.Union(remote.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(name => new GpuWorksUsageComparison(name,
                local.GetValueOrDefault(name) ?? new GpuWorksUsageRow(name, 0, 0, 0, 0),
                remote.GetValueOrDefault(name) ?? new GpuWorksUsageRow(name, 0, 0, 0, 0)));
        return new { Day = day, usage.From, usage.To, Rows = rows.ToArray() };
    }

    private async Task<IReadOnlySet<string>> InferenceKeyPrefixesAsync(Upstream row, CancellationToken ct)
    {
        var keys = ParseKeys(row.ApiKeysJson);
        if (keys.Length == 0)
        {
            if (row.CredentialRef is null) throw CatalogRules.Conflict("apiKeys");
            return new HashSet<string>(StringComparer.Ordinal) { Prefix(await ReadUpstreamTokenAsync(row.CredentialRef, ct).ConfigureAwait(false)) };
        }

        var protector = Protection.CreateProtector(CatalogRules.ApiKeyPurpose, row.Id);
        try
        {
            return keys.Select(key => Prefix(protector.Unprotect(key.ProtectedKey))).ToHashSet(StringComparer.Ordinal);
        }
        catch (CryptographicException) { throw GpuWorksAdapter.Unavailable(); }

        static string Prefix(string credential) =>
            credential.Length >= 12 && !credential.StartsWith("gwp_", StringComparison.Ordinal)
                ? credential[..12] : throw GpuWorksAdapter.Unavailable();
    }
}
