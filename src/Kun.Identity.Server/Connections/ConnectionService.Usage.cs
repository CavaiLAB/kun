using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json.Serialization;
using Kun.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

internal sealed partial class ConnectionService
{
    private const int UsageRetentionDays = 180;
    private int _lastUsagePrune = -1;
    private readonly Meter _meter = new("Kun.Identity.Connections");
    private readonly Counter<long> _requests;
    private readonly Counter<long> _refusals;
    private readonly Counter<long> _upstreamErrors;
    private enum BrokerOutcome { Forwarded, Refused, UpstreamError }
    private DateOnly Today => DateOnly.FromDateTime(_context.Now.UtcDateTime);

    internal sealed record UsageItem([property: JsonPropertyName("connector_id")] string ConnectorId, DateOnly Date,
        long Requests, long Refused, [property: JsonPropertyName("upstream_errors")] long UpstreamErrors);
    internal sealed record UsageReport(DateOnly From, DateOnly To, IReadOnlyList<UsageItem> Items);

    internal async Task<UsageReport> UsageAsync(Guid? tenantId, Guid? memberId, IQueryCollection query, bool administrator, CancellationToken ct)
    {
        var today = Today;
        var to = Date("to") ?? today;
        var from = Date("from") ?? DateOnly.FromDayNumber(Math.Max(0, to.DayNumber - 29));
        if (to.DayNumber < from.DayNumber || to.DayNumber - from.DayNumber >= 90) throw IdentityAccountContext.Error(PlatformErrors.InputInvalid);
        var connector = administrator ? Single("connector") : null;
        if (connector is not null && !ConnectorRegistry.IsValidId(connector)) throw IdentityAccountContext.Error(PlatformErrors.InputInvalid);
        if (tenantId is null || !administrator && memberId is null) return new(from, to, []);
        var retained = DateOnly.FromDayNumber(Math.Max(0, today.DayNumber - UsageRetentionDays + 1));
        using var scope = _context.TenantScope(tenantId);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var tenantText = tenantId.Value.ToString("D");
        var rows = session.Context.ConnectionUsage.AsNoTracking().Where(row => row.TenantId == tenantText && row.Date >= retained && row.Date >= from && row.Date <= to);
        if (!administrator) rows = rows.Where(row => row.MembershipId == memberId);
        if (connector is not null) rows = rows.Where(row => row.ConnectorId == connector);
        var items = await rows.GroupBy(row => new { row.Date, row.ConnectorId }).OrderBy(group => group.Key.Date).ThenBy(group => group.Key.ConnectorId)
            .Select(group => new UsageItem(group.Key.ConnectorId, group.Key.Date, group.Sum(row => row.Requests),
                group.Sum(row => row.Refused), group.Sum(row => row.UpstreamErrors))).ToListAsync(ct).ConfigureAwait(false);
        return new(from, to, items);

        string? Single(string name)
        {
            if (!query.TryGetValue(name, out var values)) return null;
            if (values.Count != 1 || string.IsNullOrEmpty(values[0])) throw IdentityAccountContext.Error(PlatformErrors.InputInvalid);
            return values[0];
        }
        DateOnly? Date(string name) => Single(name) is not { } value ? null :
            DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? parsed : throw IdentityAccountContext.Error(PlatformErrors.InputInvalid);
    }

    private async Task CountAsync(GatewayMember member, string connector, DateOnly day, BrokerOutcome outcome)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var scope = _context.TenantScope(member.TenantId);
        await using var session = await _context.OpenAsync(deadline.Token).ConfigureAwait(false);
        await IdentitySql.ExecuteAsync(session.Context, $"""
            WITH retention AS (INSERT INTO {IdentitySql.ConnectionUsageDays} (date, owner_tenant_id) VALUES (@day, @tenant)
              ON CONFLICT DO NOTHING)
            INSERT INTO {IdentitySql.ConnectionUsage} AS u (tenant_id,membership_id,connector_id,date,requests,refused,upstream_errors)
              VALUES (@tenantText,@member,@connector,@day,1,@refused,@errors)
              ON CONFLICT (tenant_id,membership_id,connector_id,date) DO UPDATE SET
              requests=u.requests+1, refused=u.refused+excluded.refused, upstream_errors=u.upstream_errors+excluded.upstream_errors
            """, deadline.Token, ("day", day), ("tenant", member.TenantId), ("tenantText", member.TenantId.ToString("D")), ("member", member.MembershipId),
            ("connector", connector), ("refused", outcome == BrokerOutcome.Refused ? 1 : 0), ("errors", outcome == BrokerOutcome.UpstreamError ? 1 : 0)).ConfigureAwait(false);
        var tag = new KeyValuePair<string, object?>("connector", connector);
        _requests.Add(1, tag);
        if (outcome == BrokerOutcome.Refused) _refusals.Add(1, tag);
        if (outcome == BrokerOutcome.UpstreamError) _upstreamErrors.Add(1, tag);
    }

    // 现有后台周期在实例互斥锁内调用。每批 64 个租户日，可分批重试；租户停用也能清掉旧计数。
    internal async Task PruneUsageAsync(CancellationToken ct)
    {
        var today = Today;
        if (_lastUsagePrune == today.DayNumber) return;
        var cutoff = DateOnly.FromDayNumber(Math.Max(0, today.DayNumber - UsageRetentionDays + 1));
        List<ConnectionUsageDay> expired;
        using (_context.TenantScope(null))
        {
            await using var index = await _context.OpenAsync(ct).ConfigureAwait(false);
            expired = await index.Context.ConnectionUsageDays.AsNoTracking().Where(row => row.Date < cutoff).OrderBy(row => row.Date)
                .ThenBy(row => row.OwnerTenantId).Take(64).ToListAsync(ct).ConfigureAwait(false);
        }
        foreach (var day in expired)
        {
            using var scope = _context.TenantScope(day.OwnerTenantId);
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            await IdentitySql.ExecuteAsync(session.Context, $"""
                WITH removed AS (DELETE FROM {IdentitySql.ConnectionUsage} WHERE date=@day AND tenant_id=@tenantText),
                  slots AS (DELETE FROM {IdentitySql.ConnectionSlots} WHERE tenant_id=@tenantText AND expires_at <= now())
                DELETE FROM {IdentitySql.ConnectionUsageDays} WHERE date=@day AND owner_tenant_id=@tenant
                """, ct, ("day", day.Date), ("tenant", day.OwnerTenantId), ("tenantText", day.OwnerTenantId.ToString("D"))).ConfigureAwait(false);
        }
        if (expired.Count < 64) _lastUsagePrune = today.DayNumber;
    }
}
