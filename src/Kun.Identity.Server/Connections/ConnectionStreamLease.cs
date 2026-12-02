using Kun.Errors;

namespace Kun.Identity.Server;

// 每个成员 8 个槽位由 PostgreSQL 跨副本分配。长流只占一个槽位，不占数据库连接。
internal sealed class ConnectionStreamLease : IAsyncDisposable
{
    private readonly IdentityAccountContext _context;
    private readonly ConnectionService.GatewayMember _member;
    private readonly int _slot;
    private readonly Guid _lease;
    private readonly CancellationTokenSource _stop;
    private readonly Task _renewal;
    private bool _released;

    private ConnectionStreamLease(IdentityAccountContext context, ConnectionService.GatewayMember member, int slot, Guid lease, CancellationToken ct)
    {
        _context = context; _member = member; _slot = slot; _lease = lease;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _renewal = RenewAsync();
    }
    internal CancellationToken Token => _stop.Token;

    internal static async Task<ConnectionStreamLease> OpenAsync(IdentityAccountContext context, ConnectionService.GatewayMember member, CancellationToken ct)
    {
        using var tenant = context.TenantScope(member.TenantId);
        await using var session = await context.OpenAsync(ct).ConfigureAwait(false);
        var db = session.Context;
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await IdentitySql.LockAsync(db, $"conn-slots:{member.TenantId:D}:{member.MembershipId:D}", ct).ConfigureAwait(false);
        var lease = Guid.NewGuid();
        var slots = await IdentitySql.QueryAsync(db, $"""
            INSERT INTO {IdentitySql.ConnectionSlots} AS existing (tenant_id,membership_id,slot,lease_id,expires_at)
            SELECT @tenant,@member,s,@lease,clock_timestamp()+interval '90 seconds' FROM generate_series(0,7) s
              WHERE NOT EXISTS (SELECT FROM {IdentitySql.ConnectionSlots} t WHERE t.tenant_id=@tenant AND t.membership_id=@member
                                AND t.slot=s AND t.expires_at>clock_timestamp()) LIMIT 1
            ON CONFLICT (tenant_id,membership_id,slot) DO UPDATE SET lease_id=excluded.lease_id, expires_at=excluded.expires_at
              WHERE existing.expires_at<=clock_timestamp() RETURNING slot
            """, reader => reader.GetInt32(0), ct, ("tenant", member.TenantId.ToString("D")), ("member", member.MembershipId), ("lease", lease)).ConfigureAwait(false);
        if (slots.Count == 0) throw IdentityAccountContext.Error(PlatformErrors.RateLimited);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new(context, member, slots[0], lease, ct);
    }

    private async Task RenewAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(25));
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                if (await ChangeAsync(true, deadline.Token).ConfigureAwait(false) != 1) break;
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
        catch (Exception) { }
        await _stop.CancelAsync().ConfigureAwait(false);
    }

    private async Task<int> ChangeAsync(bool renew, CancellationToken ct)
    {
        using var scope = _context.TenantScope(_member.TenantId);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        const string key = " WHERE tenant_id=@tenant AND membership_id=@member AND slot=@slot AND lease_id=@lease";
        var sql = renew ? $"UPDATE {IdentitySql.ConnectionSlots} SET expires_at=clock_timestamp()+interval '90 seconds'{key} AND expires_at>clock_timestamp()" :
            $"DELETE FROM {IdentitySql.ConnectionSlots}{key}";
        return await IdentitySql.ExecuteAsync(session.Context, sql, ct, ("tenant", _member.TenantId.ToString("D")), ("member", _member.MembershipId),
            ("slot", _slot), ("lease", _lease)).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_released) return;
        _released = true;
        await _stop.CancelAsync().ConfigureAwait(false);
        await _renewal.ConfigureAwait(false);
        _stop.Dispose();
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await ChangeAsync(false, cleanup.Token).ConfigureAwait(false); }
        catch (Exception) { } // 存储临时不可达时，数据库时钟上的租约自行到期。
    }
}
