using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Kun.ModelGateway;

internal sealed record GpuWorksCandidateSource(long DeploymentId, string ServedName, string Health);
internal sealed record ModelLocalUsageRow(string Id, long Requests, long InputTokens, long OutputTokens, decimal? Credits);

internal sealed partial class ModelCatalog
{
    internal async Task<object> InferenceConnectionsAsync(CancellationToken ct)
    {
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var rows = await session.Context.Upstreams.AsNoTracking().Where(row => row.Provider == "gpuworks")
            .OrderBy(x => x.Id).ToListAsync(ct).ConfigureAwait(false);
        var vaultIds = rows.Where(x => x.VaultItemId is not null).Select(x => x.VaultItemId!).Distinct(StringComparer.Ordinal).ToArray();
        var vaults = vaultIds.Length == 0
            ? new Dictionary<string, VaultItemRow>(StringComparer.Ordinal)
            : await session.Context.VaultItems.AsNoTracking().Where(x => vaultIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, StringComparer.Ordinal, ct).ConfigureAwait(false);
        return rows.Where(row => GpuWorks(row, row.VaultItemId is null ? null : vaults.GetValueOrDefault(row.VaultItemId)) is not null).Select(row => new { row.Id, row.Label }).ToArray();
    }

    internal async Task<object> InferenceUsageAsync(string groupBy, DateOnly day, CancellationToken ct)
    {
        if (groupBy is not ("workspace" or "member" or "model") || day == DateOnly.MaxValue) throw CatalogRules.Invalid("groupBy");
        var from = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var to = from.AddDays(1);
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        var settled = await db.MeterEvents.AsNoTracking().Where(row => row.At >= from && row.At < to)
            .GroupBy(row => groupBy == "workspace" ? row.TenantId.ToString() : groupBy == "member" ? row.Actor : row.ModelName)
            .Select(group => new ModelLocalUsageRow(group.Key, group.LongCount(),
                group.Sum(row => row.InputTokens), group.Sum(row => row.OutputTokens), group.Sum(row => row.Credits)))
            .ToArrayAsync(ct).ConfigureAwait(false);
        var historical = await db.GpuWorksUsage.AsNoTracking()
            .Where(row => row.At >= from && row.At < to && !db.MeterEvents.Any(entry => entry.Id == row.Id))
            .GroupBy(row => groupBy == "workspace" ? row.TenantId.ToString() : groupBy == "member" ? row.Actor : row.ServedName)
            .Select(group => new ModelLocalUsageRow(group.Key, group.LongCount(),
                group.Sum(row => row.InputTokens ?? 0), group.Sum(row => row.OutputTokens ?? 0), null))
            .ToArrayAsync(ct).ConfigureAwait(false);
        var rows = settled.Concat(historical).GroupBy(row => row.Id, StringComparer.Ordinal)
            .Select(group => new ModelLocalUsageRow(group.Key, group.Sum(row => row.Requests),
                group.Sum(row => row.InputTokens), group.Sum(row => row.OutputTokens),
                group.Any(row => row.Credits.HasValue) ? group.Sum(row => row.Credits) : null))
            .OrderByDescending(row => row.InputTokens + row.OutputTokens).ToArray();
        return new { Day = day, GroupBy = groupBy, Items = rows };
    }

    internal async Task<string> WriteInferenceAsync<T>(string actor, Guid key, string id, string action, T input,
        Func<GpuWorksAdapter, Upstream, CancellationToken, Task<string>> command, CancellationToken ct)
    {
        CatalogRules.Id(id);
        var digest = Digest(new { action, id, input });
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        // GPUWorks 写操作和目录发布共用同一个上游锁。先核对重放，再产生外部副作用。
        var operationLock = "model-gateway:gpuworks:" + actor + ":" + key.ToString("D");
        var upstreamLock = "model-gateway:gpuworks:upstream:" + id;
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({operationLock}, 0))", ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({upstreamLock}, 0))", ct).ConfigureAwait(false);
        var existing = await db.Changes.FindAsync([actor, key], ct).ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.Digest != digest) throw CatalogRules.Conflict("idempotencyKey");
            return existing.Resource;
        }

        var row = await db.Upstreams.FindAsync([id], ct).ConfigureAwait(false) ?? throw CatalogRules.Missing();
        var vaultRow = row.VaultItemId is null ? null : await db.VaultItems.AsNoTracking().SingleOrDefaultAsync(x => x.Id == row.VaultItemId, ct).ConfigureAwait(false);
        var adapter = GpuWorks(row, vaultRow) ?? throw CatalogRules.Conflict("managementBinding");
        await adapter.CheckVersionAsync(ct).ConfigureAwait(false);
        var resource = await command(adapter, row, ct).ConfigureAwait(false);
        db.Changes.Add(new CatalogChange { Actor = actor, Key = key, Action = action, Resource = resource, Digest = digest, At = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return resource;
    }

    internal static void PublishDeployment(Upstream row, GpuWorksDeployment deployment)
    {
        if (deployment.ReadyReplicas == 0) throw CatalogRules.Conflict("deploying");
        var sources = ReadSources(row);
        var updated = sources.Where(source => source.ServedName != deployment.ServedName)
            .Append(new GpuWorksCandidateSource(deployment.Id, deployment.ServedName, deployment.Health)).ToArray();
        row.DeploymentSourcesJson = JsonSerializer.Serialize(updated, JsonSerializerOptions.Web);
        row.CandidateModels = CatalogRules.Candidates(row.CandidateModels.Append(deployment.ServedName).Distinct(StringComparer.Ordinal).ToArray());
        row.Revision++;
    }

    private static GpuWorksCandidateSource[] ReadSources(Upstream row) =>
        row.DeploymentSourcesJson is null ? [] : JsonSerializer.Deserialize<GpuWorksCandidateSource[]>(row.DeploymentSourcesJson, JsonSerializerOptions.Web) ?? [];

    private async Task<GpuWorksCandidateSource[]> ReadDeploymentSourcesAsync(Upstream row, CancellationToken ct, VaultItemRow? vaultRow = null)
    {
        var sources = ReadSources(row);
        if (sources.Length == 0) return sources;
        if (GpuWorks(row, vaultRow) is { } adapter)
        {
            try
            {
                var status = (await adapter.ListDeploymentsAsync(ct).ConfigureAwait(false)).ToDictionary(x => x.Id);
                return sources.Select(source => source with
                {
                    Health = status.TryGetValue(source.DeploymentId, out var deployment) && deployment.ServedName == source.ServedName
                        ? deployment.Health : "degraded"
                }).ToArray();
            }
            catch (Kun.Errors.ErrorException) when (!ct.IsCancellationRequested)
            {
                // 保留目录和配置。读不到推理服务时，展示调用方可以确认的最后一种状态。
            }
        }
        return sources.Select(source => source with { Health = "unknown" }).ToArray();
    }
}
