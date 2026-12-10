using System.Net.Http.Headers;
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

internal sealed partial class ModelCatalog
{
    private GpuWorksAdapter? GpuWorks(Upstream row)
    {
        if (row.Provider != "gpuworks" || management is null || !management.TryGetValue(row.Id, out var endpoint) ||
            !approved.TryGetValue(row.Id, out var inference) || inference != new ModelUpstreamBinding(row.Provider, row.BaseUrl, row.CredentialRef))
            return null;
        return new GpuWorksAdapter(clients, endpoint, AuthorizeManagementAsync);
    }

    internal async Task<GpuWorksAdapter> RequireGpuWorksAsync(string id, CancellationToken ct)
    {
        CatalogRules.Id(id);
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var row = await session.Context.Upstreams.FindAsync([id], ct).ConfigureAwait(false) ?? throw CatalogRules.Missing();
        return GpuWorks(row) ?? throw CatalogRules.Conflict("managementBinding");
    }

    private async Task AuthorizeManagementAsync(HttpRequestMessage request, ModelUpstreamBinding binding, CancellationToken ct)
    {
        var credential = await ReadUpstreamTokenAsync(binding.CredentialRef!, ct).ConfigureAwait(false);
        if (!credential.StartsWith("gwp_", StringComparison.Ordinal) || credential.Length <= 4)
            throw GpuWorksAdapter.Unavailable();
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
        var adapter = await RequireGpuWorksAsync(id, ct).ConfigureAwait(false);
        var credential = await ReadUpstreamTokenAsync(approved[id].CredentialRef!, ct).ConfigureAwait(false);
        if (credential.Length < 12 || credential.StartsWith("gwp_", StringComparison.Ordinal))
            throw GpuWorksAdapter.Unavailable();
        var usage = await adapter.ReadUsageAsync(day, credential[..12], ct).ConfigureAwait(false);
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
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
}
