using System.Collections.Concurrent;
using System.Collections.Immutable;
using Kun.Errors;
using Kun.EventBus;
using Kun.Identity.Abstractions;
using Kun.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Kun.Identity.Server;

// 会话中心。吊销分两段：
//   1. 即时生效：写 sessions.revoked_at（与引起它的操作同事务）。此后账号 Cookie、授权码、refresh 与 userinfo 的校验都读库，立刻拒绝。
//   2. 旁路处理（ProcessRevocationsAsync，后台处理器驱动，多副本用 SKIP LOCKED 分担）：吊销协议授权族与令牌、登记后通道登出投递、
//      清 Redis 索引并写墓碑，最后在会话所属租户的作用域内把集成事件与「已处理」标记写进同一事务。
// 第二段全部幂等，任何一步失败都会在下一轮重试；事件因此每个会话恰好一次，且不受「吊销发生在哪个租户作用域」的限制。
internal sealed partial class SessionCenterService : IAccountSessionValidator, IDisposable
{
    private readonly IdentityAccountContext _context;

    internal SessionCenterService(IdentityAccountContext context)
    {
        _context = context;
    }

    private readonly ConcurrentDictionary<Guid, (int Attempts, long RetryAt)> _deferred = new();

    private readonly SemaphoreSlim _background = new(1, 1);

    private volatile bool _closed;

    /// <summary>租户状态对账的间隔（来自会话策略）。</summary>
    internal TimeSpan ReconcileInterval => _context.AccountOptions.Session.ReconcileInterval;

    // ---- 后台工作的生命周期 ----

    // 后台工作（吊销旁路、租户对账）互斥运行，并在组件卸载时先排空：卸载紧接着会释放 Data 的会话，
    // 还握着会话的后台工作不能悬在半空——并发释放会让正在执行的命令撞上 Npgsql 的「连接忙」，甚至让卸载一直等下去。
    // 关闭之后新来的后台工作直接返回；已有的做完才放行卸载。
    internal async ValueTask CloseAsync()
    {
        _closed = true;
        await _background.WaitAsync().ConfigureAwait(false);
        _background.Release();
    }

    /// <summary>释放后台互斥量；组件卸载时在 <see cref="CloseAsync"/> 排空之后调用。</summary>
    public void Dispose() => _background.Dispose();

    // ---- 吊销的来源 ----

    // 谁在吊销：调用方（管理接口、租户运营）已打开的事件作用域优先，否则以本组件的服务主体。
    private static string RevokedByActor()
    {
        if (EventEnvelopeScope.Current?.Actor is not { } actor) return "service:qian.identity";
        return (actor.Kind switch { EventActorKind.User => "user:", EventActorKind.Agent => "agent:", _ => "service:" }) + actor.Id;
    }

    private static EventActor ActorOf(string? revokedBy)
    {
        var split = revokedBy?.IndexOf(':', StringComparison.Ordinal) ?? -1;
        if (revokedBy is not null && split > 0 && split < revokedBy.Length - 1)
        {
            var id = revokedBy[(split + 1)..];
            switch (revokedBy[..split])
            {
                case "user": return EventActor.User(id);
                case "agent": return EventActor.Agent(id);
                case "service": return EventActor.Service(id);
            }
        }
        return EventActor.Service("qian.identity");
    }

    // 某 Person 当前有效的会话行，按建立时间升序。数据库是事实来源；不限租户的全量读取顺带修复 Redis 索引。
    private async Task<List<SessionRow>> LiveSessionsAsync(Guid personId, Guid? tenantId, CancellationToken ct)
    {
        var now = _context.Now; var tenant = tenantId?.ToString("D");
        List<SessionRow> rows;
        using (_context.TenantScope(null))
        {
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            rows = await session.Context.Sessions.AsNoTracking()
                .Where(s => s.PersonId == personId && s.RevokedAt == null && s.AbsoluteExpiresAt > now && (tenant == null || s.TenantId == tenant))
                .OrderBy(s => s.CreatedAt).ThenBy(s => s.Id).ToListAsync(ct).ConfigureAwait(false);
        }
        if (tenant is null) await _context.SessionIndex.HealAsync(personId, [.. rows.Select(s => (s.Id, s.AbsoluteExpiresAt))], now, ct).ConfigureAwait(false);
        return rows;
    }

    // 建立新会话时的并发控制，在建会话的同一事务里执行（调用方已锁定 Person 行，所以同一人的并发登录串行，上限不会被击穿）。
    // 先按单端模式踢掉同端的旧会话，再按并发上限踢掉最早建立的会话，给新会话腾出名额；返回被踢的会话数。
    // keep：公开客户端自己的会话建立时，批准它的那份浏览器会话不按单端模式踢（同一次登录的两头）；并发上限照旧把它算在内，轮到它也照踢。
    internal async Task<int> EvictForNewSessionAsync(IdentityDbContext db, Guid personId, string deviceType, DateTimeOffset now, CancellationToken ct, Guid? keep = null)
    {
        var live = await IdentitySql.QueryAsync(db, $"""
            SELECT id, device_type FROM {IdentitySql.Sessions}
            WHERE person_id = @person AND revoked_at IS NULL AND absolute_expires_at > @now ORDER BY created_at, id
            """, r => (Id: r.GetGuid(0), Device: r.GetString(1)), ct, ("person", personId), ("now", now)).ConfigureAwait(false);
        var policy = _context.AccountOptions.Session;
        var dynLogin = (await _context.SystemSettings.ActiveAsync(ct).ConfigureAwait(false))?.LoginPolicy;
        var singleDevice = dynLogin is not null ? dynLogin.SingleLoginMode == "single" : policy.SingleSessionPerDeviceType;
        var maxConcurrent = dynLogin is not null ? Math.Clamp(dynLogin.MaxConcurrentSessions, 1, 1000) : policy.MaxConcurrentSessions;
        var sameDevice = singleDevice ? live.Where(s => s.Device == deviceType && s.Id != keep).Select(s => s.Id).ToArray() : [];
        var kept = live.Where(s => !sameDevice.Contains(s.Id)).Select(s => s.Id).ToList();
        var overflow = Math.Max(0, kept.Count + 1 - maxConcurrent);
        var oldest = kept.Take(overflow).ToArray();
        var evicted = 0;
        if (sameDevice.Length > 0) evicted += await EvictAsync(db, sameDevice, "single_device", now, ct).ConfigureAwait(false);
        if (oldest.Length > 0) evicted += await EvictAsync(db, oldest, "concurrency_limit", now, ct).ConfigureAwait(false);
        return evicted;
    }

    private static Task<int> EvictAsync(IdentityDbContext db, Guid[] sessionIds, string reason, DateTimeOffset now, CancellationToken ct) =>
        IdentitySql.ExecuteAsync(db, $"""
            UPDATE {IdentitySql.Sessions} SET revoked_at = @now, revoke_reason = @reason, revoked_by = @by WHERE id = ANY(@ids) AND revoked_at IS NULL
            """, ct, ("now", now), ("reason", reason), ("by", RevokedByActor()), ("ids", sessionIds));

    /// <summary>租户不可用（冻结、到期、移除）：吊销该租户的全部登录会话。</summary>
    internal async Task<int> RevokeTenantSessionsAsync(Guid tenantId, string reason, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 32) throw IdentityAccountContext.Error(PlatformErrors.InputInvalid);
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var revoked = await IdentitySql.ExecuteAsync(session.Context, $"""
            UPDATE {IdentitySql.Sessions} SET revoked_at = @now, revoke_reason = @reason, revoked_by = @by WHERE tenant_id = @tenant AND revoked_at IS NULL
            """, ct, ("now", _context.Now), ("reason", reason), ("by", RevokedByActor()), ("tenant", tenantId.ToString("D"))).ConfigureAwait(false);
        if (revoked > 0) _context.SessionSignal.Notify();
        return revoked;
    }

    /// <summary>
    /// 核对仍有有效会话的租户在目录里的状态：不是 Active / Trial（含目录里已不存在）的租户，其会话全部吊销。
    /// 这是 <c>tenant.suspended.v1</c> / <c>tenant.expired.v1</c> 订阅之外的兜底——事件丢失、延迟或消费端尚未接线时，
    /// 租户冻结或到期后的会话仍会在一个对账间隔（≤ 30 秒）内失效。
    /// </summary>
    internal async Task<int> ReconcileTenantsAsync(CancellationToken ct)
    {
        if (_closed) return 0;
        await _background.WaitAsync(ct).ConfigureAwait(false);
        try { return _closed ? 0 : await ReconcileCoreAsync(ct).ConfigureAwait(false); }
        finally { _background.Release(); }
    }

    // 换码刚建好会话到协议库把令牌记进库之间有一小段时间；对账不碰建立不到这么久的客户端会话。
    private static readonly TimeSpan ClientSessionGrace = TimeSpan.FromMinutes(1);

    // 客户端自己的会话只有它自己那一份授权挂在上面。授权码或刷新令牌被重放时，协议库把这次授权名下的令牌整族吊销（这条路不经过会话中心），
    // 会话还在，却已经没有任何令牌可用：把它结束（原因 grant_revoked），不在会话列表里留一条用不了的会话。判据是授权记录已不是 valid，
    // 或者它名下的访问、刷新令牌均已失效。身份令牌只能说明曾经登录过。会话先被吊销的不在此列（旁路会去吊销授权）；
    // 浏览器会话不带授权记录，也不在此列。
    // 刷新时协议库先把旧刷新令牌记成 redeemed、再写新令牌，两步不在一个事务里：刚兑换过的令牌也算数，免得恰在这两步之间对账时
    // （名下更早的令牌记录已被清理的话）把正在刷新的会话当成没有令牌。
    private async Task<int> ReconcileClientSessionsAsync(CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var now = _context.Now;
        var orphans = await IdentitySql.QueryAsync(session.Context, $"""
            SELECT s.id, s.person_id FROM {IdentitySql.Sessions} s
            WHERE s.authorization_id IS NOT NULL AND s.revoked_at IS NULL AND s.created_at < @settled
              AND (NOT EXISTS (SELECT 1 FROM {IdentitySql.Authorizations} a WHERE a.id = s.authorization_id AND a.status = 'valid')
                OR NOT EXISTS (SELECT 1 FROM {IdentitySql.Tokens} t WHERE t.authorization_id = s.authorization_id
                    AND ((t.type IN (@access, @refresh) AND t.status = 'valid' AND (t.expiration_date IS NULL OR t.expiration_date > @now))
                      OR (t.type IN (@code, @refresh) AND t.status = 'redeemed' AND t.redemption_date > @settled))))
            """, r => (Id: r.GetGuid(0), Person: r.GetGuid(1)), ct, ("settled", now - ClientSessionGrace), ("now", now),
            ("access", TokenTypeIdentifiers.AccessToken), ("refresh", TokenTypeIdentifiers.RefreshToken), ("code", TokenTypeIdentifiers.Private.AuthorizationCode)).ConfigureAwait(false);
        var revoked = 0;
        foreach (var orphan in orphans)
            revoked += await RevokeSessionRowsAsync(session.Context, orphan.Person, orphan.Id, null, "grant_revoked", _context.Now, ct).ConfigureAwait(false);
        if (revoked > 0) _context.SessionSignal.Notify();
        return revoked;
    }

    private async Task<int> ReconcileCoreAsync(CancellationToken ct)
    {
        var now = _context.Now;
        var revoked = await ReconcileClientSessionsAsync(ct).ConfigureAwait(false);
        List<string> tenants;
        using (_context.TenantScope(null))
        {
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            tenants = await IdentitySql.QueryAsync(session.Context, $"""
                SELECT DISTINCT tenant_id FROM {IdentitySql.Sessions} WHERE revoked_at IS NULL AND tenant_id IS NOT NULL AND absolute_expires_at > @now
                """, r => r.GetString(0), ct, ("now", now)).ConfigureAwait(false);
        }
        foreach (var raw in tenants)
        {
            if (!Guid.TryParseExact(raw, "D", out var tenantId)) continue;
            var tenant = await _context.WorkspaceAsync(tenantId, ct).ConfigureAwait(false);
            if (tenant is { Status: TenantStatus.Active or TenantStatus.Trial }) continue;
            revoked += await RevokeTenantSessionsAsync(tenantId, tenant is null ? "tenant_missing" : "tenant_" + tenant.Status.ToString().ToLowerInvariant(), ct).ConfigureAwait(false);
        }
        return revoked;
    }

    // ---- 旁路处理 ----

    private sealed record PendingRevocation(Guid Id, Guid PersonId, Guid? MembershipId, Guid? TenantId, string Reason, string? RevokedBy, DateTimeOffset ExpiresAt);

    /// <summary>处理待处理的吊销旁路，最多 <paramref name="max"/> 个会话；返回本次处理完成的数量。多副本安全。</summary>
    internal async Task<int> ProcessRevocationsAsync(int max, CancellationToken ct)
    {
        if (_closed) return 0;
        await _background.WaitAsync(ct).ConfigureAwait(false);
        try { return _closed ? 0 : await ProcessCoreAsync(max, ct).ConfigureAwait(false); }
        finally { _background.Release(); }
    }

    private async Task<int> ProcessCoreAsync(int max, CancellationToken ct)
    {
        var tick = Environment.TickCount64;
        var skipped = _deferred.Count(item => item.Value.RetryAt > tick);
        List<PendingRevocation> candidates;
        using (_context.TenantScope(null))
        {
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            candidates = await IdentitySql.QueryAsync(session.Context, $"""
                SELECT id, person_id, membership_id, tenant_id, revoke_reason, revoked_by, absolute_expires_at FROM {IdentitySql.Sessions}
                WHERE revoked_at IS NOT NULL AND revocation_processed_at IS NULL ORDER BY revoked_at, id LIMIT @max
                """, r => new PendingRevocation(r.GetGuid(0), r.GetGuid(1), r.IsDBNull(2) ? null : r.GetGuid(2),
                    r.IsDBNull(3) ? null : Guid.ParseExact(r.GetString(3), "D"), r.IsDBNull(4) ? "revoked" : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
                    r.GetFieldValue<DateTimeOffset>(6)), ct, ("max", max + skipped)).ConfigureAwait(false);
        }
        var done = 0;
        foreach (var item in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (_deferred.TryGetValue(item.Id, out var deferred) && deferred.RetryAt > tick) continue;
            if (done >= max) break;
            try
            {
                if (await ProcessOneAsync(item, ct).ConfigureAwait(false)) done++;
                _deferred.TryRemove(item.Id, out _);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // 吊销早已生效，旁路稍后重试；失败的会话按指数退避让路，不挡住后面的会话，也不刷屏。
                var attempts = _deferred.TryGetValue(item.Id, out var previous) ? previous.Attempts + 1 : 1;
                _deferred[item.Id] = (attempts, Environment.TickCount64 + Math.Min(60, 1L << Math.Min(attempts, 6)) * 1000);
                RevocationDeferred(_context.Logger, error.GetType().Name, attempts);
            }
        }
        return done;
    }

    private async Task<bool> ProcessOneAsync(PendingRevocation item, CancellationToken ct)
    {
        // 幂等的外部收尾先做：协议授权族、令牌与后通道登出投递；Redis 索引与墓碑。
        await using (var scope = _context.Plugin.Services.CreateAsyncScope())
            await IdentityProtocolSessions.RevokeAsync(scope.ServiceProvider, _context.Options, item.PersonId.ToString("D"), item.Id.ToString("D"), ct).ConfigureAwait(false);
        await _context.SessionIndex.ForgetAsync(item.PersonId, [(item.Id, item.ExpiresAt)], _context.Now, ct).ConfigureAwait(false);

        // 事件与完成标记同事务，并在会话所属租户的作用域内入队；平台会话（无租户）在无租户作用域内入队。
        using var scopeTenant = _context.TenantScope(item.TenantId); using var origin = EventEnvelopeScope.Begin(new EventOrigin("qian.identity", ActorOf(item.RevokedBy)));
        await using var data = await _context.OpenAsync(ct).ConfigureAwait(false);
        var db = data.Context;
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var claimed = await IdentitySql.QueryAsync(db, $"SELECT id FROM {IdentitySql.Sessions} WHERE id = @id AND revocation_processed_at IS NULL FOR UPDATE SKIP LOCKED",
            r => r.GetGuid(0), ct, ("id", item.Id)).ConfigureAwait(false);
        if (claimed.Count == 0) return false;
        var person = await db.Persons.SingleAsync(p => p.Id == item.PersonId, ct).ConfigureAwait(false);
        // 事件里的修订与令牌一致：Person 修订 + 成员修订。
        var revision = person.IdentityRevision;
        if (item.MembershipId is { } membershipId)
            revision += await db.Memberships.AsNoTracking().Where(m => m.Id == membershipId).Select(m => m.IdentityRevision).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        await IdentitySql.ExecuteAsync(db, $"UPDATE {IdentitySql.Sessions} SET revocation_processed_at = @now WHERE id = @id", ct, ("now", _context.Now), ("id", item.Id)).ConfigureAwait(false);
        IdentityIntegrationEvent change = item.Reason == "logout"
            ? new IdentityLogoutEvent(person.Id, revision, item.Id, item.Reason, item.MembershipId)
            : new IdentitySessionRevokedEvent(person.Id, revision, item.Id, item.Reason, item.MembershipId);
        await IdentityAccountStore.SaveAsync(data, person, change, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    [LoggerMessage(EventId = 2102, Level = LogLevel.Warning, Message = "会话吊销的旁路处理失败，将退避后重试；ErrorType={ErrorType}，已失败 {Attempts} 次")]
    private static partial void RevocationDeferred(ILogger logger, string errorType, int attempts);

    // ---- 修订 ----

    public async ValueTask<long> BumpIdentityRevisionAsync(Guid personId, string reason, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 64) throw IdentifierRules.Invalid("#/reason");
        var tenantId = _context.RequireTenant();
        using var scope = _context.TenantScope(tenantId);
        await using var session = await _context.OpenAsync(cancellationToken).ConfigureAwait(false);
        var db = session.Context;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // 行级安全把这条 UPDATE 限在当前租户：同一 Person 在别的租户的成员身份不受影响。
        var member = await IdentitySql.QueryAsync(db, $"""
            UPDATE {IdentitySql.Memberships} SET identity_revision = identity_revision + 1, updated_at = now()
            WHERE person_id = @person AND status <> 'purged' RETURNING identity_revision
            """, r => r.GetInt64(0), cancellationToken, ("person", personId)).ConfigureAwait(false);
        if (member.Count != 1) throw IdentityAccountContext.Error(PlatformErrors.NotFound);
        var revision = await db.Persons.AsNoTracking().Where(p => p.Id == personId).Select(p => p.IdentityRevision).SingleAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return revision + member[0];
    }

    // ---- 管理面 ----

    /// <summary>已校验的调用者：谁、在哪个身份下、有什么管理资格。平台资格只在平台身份的会话下生效，租户身份下不继承。</summary>
    internal sealed record SessionCaller(Guid PersonId, Guid SessionId, Guid? TenantId, Guid? MembershipId, bool Platform, bool TenantAdministrator, long IdentityRevision);

    // Kind：browser 是浏览器的账号会话，client 是公开客户端自己的会话。
    internal sealed record SessionView(Guid Id, Guid PersonId, Guid? MembershipId, Guid? TenantId, string ClientId, string DeviceType, string? RemoteAddress, string? UserAgent,
        DateTimeOffset CreatedAt, DateTimeOffset LastSeenAt, DateTimeOffset ExpiresAt, string Kind);

    internal sealed record OnlineUserView(Guid PersonId, string DisplayName, Guid? TenantId, int Sessions, IReadOnlyList<string> DeviceTypes, DateTimeOffset LastSeenAt);

    private static SessionView ToView(SessionRow s) =>
        new(s.Id, s.PersonId, s.MembershipId, Guid.TryParseExact(s.TenantId, "D", out var tenant) ? tenant : null, s.ClientId, s.DeviceType, s.RemoteAddress, s.UserAgent,
            s.CreatedAt, s.LastSeenAt, s.AbsoluteExpiresAt, s.OwnedByClient ? "client" : "browser");

    /// <summary>按会话与自然人标识读取当前仍然有效的账号会话快照，供带密钥的网关发起无退出租户切换时使用。</summary>
    internal async Task<AccountSession?> FindActiveAccountSessionAsync(Guid sessionId, Guid personId, CancellationToken ct)
    {
        var now = _context.Now;
        SessionRow? row;
        using (_context.TenantScope(null))
        {
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            row = await session.Context.Sessions.AsNoTracking()
                .SingleOrDefaultAsync(s => s.Id == sessionId && s.PersonId == personId && s.RevokedAt == null && s.AbsoluteExpiresAt > now, ct)
                .ConfigureAwait(false);
        }
        if (row is null) return null;
        Guid? tenantId = null;
        if (row.TenantId is not null)
        {
            if (!Guid.TryParseExact(row.TenantId, "D", out var parsed)) return null;
            tenantId = parsed;
        }
        return new AccountSession(row.PersonId, tenantId, row.MembershipId, row.Id, row.IdentityRevision, row.Amr, row.Acr,
            row.AuthenticatedAt, row.AbsoluteExpiresAt, row.ClientId, row.DeviceType);
    }

    /// <summary>把账号 Cookie 里的会话解析成调用者；会话已失效、账号 / 成员 / 租户不可用时返回 null。</summary>
    internal async Task<SessionCaller?> ResolveCallerAsync(AccountSession current, CancellationToken ct)
    {
        var validation = await ValidateAsync(current.SessionId, current.PersonId, current.MembershipId, ct).ConfigureAwait(false);
        if (validation is null) return null;
        var platform = false; var administrator = false;
        if (validation.TenantId is null)
        {
            using var neutral = _context.TenantScope(null);
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            platform = await session.Context.Persons.AsNoTracking().AnyAsync(p => p.Id == current.PersonId && p.PlatformAccess, ct).ConfigureAwait(false);
        }
        else if (validation.MembershipId is { } membershipId)
        {
            using var scope = _context.TenantScope(validation.TenantId);
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            administrator = await session.Context.Memberships.AsNoTracking().AnyAsync(m => m.Id == membershipId && m.IsTenantAdministrator, ct).ConfigureAwait(false);
        }
        return new SessionCaller(current.PersonId, current.SessionId, validation.TenantId, validation.MembershipId, platform, administrator, validation.IdentityRevision);
    }

    /// <summary>某 Person 的有效会话视图；<paramref name="tenantId"/> 非空时只含该租户内的会话（租户管理员的视角）。</summary>
    internal async Task<IReadOnlyList<SessionView>> ListViewsAsync(Guid personId, Guid? tenantId, CancellationToken ct) =>
        [.. (await LiveSessionsAsync(personId, tenantId, ct).ConfigureAwait(false)).Select(ToView)];

    internal async Task<SessionView?> FindViewAsync(Guid sessionId, CancellationToken ct)
    {
        var now = _context.Now;
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var row = await session.Context.Sessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId && s.RevokedAt == null && s.AbsoluteExpiresAt > now, ct).ConfigureAwait(false);
        return row is null ? null : ToView(row);
    }

    /// <summary>管理侧吊销：指定会话或某 Person 的全部会话（可限定在一个租户内）。actor 写进事件信封。返回吊销的会话数。</summary>
    internal async Task<int> RevokeForAsync(Guid actorPersonId, Guid personId, Guid? sessionId, Guid? tenantId, string reason, CancellationToken ct)
    {
        using var origin = EventEnvelopeScope.Begin(new EventOrigin("qian.identity", EventActor.User(actorPersonId.ToString("D"))));
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var revoked = await RevokeSerializedAsync(session.Context, personId, sessionId, reason, tenantId, ct).ConfigureAwait(false);
        if (revoked > 0) _context.SessionSignal.Notify();
        return revoked;
    }

    // 不限定某一个会话的吊销（全部下线）先锁 Person 再动会话，与建立会话同一加锁顺序：正在建立的会话（切换工作空间换出来的、公开客户端换码时建的）
    // 要么先提交、随后被这次吊销看到，要么排在后面、发现它依据的那份会话已被吊销而放弃，不会漏下一份。只吊销某一个会话时不加这把锁。
    private async Task<int> RevokeSerializedAsync(IdentityDbContext db, Guid personId, Guid? sessionId, string reason, Guid? tenantId, CancellationToken ct)
    {
        if (sessionId is not null) return await RevokeSessionRowsAsync(db, personId, sessionId, null, reason, _context.Now, ct, tenantId).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await IdentitySql.QueryAsync(db, $"SELECT id FROM {IdentitySql.Persons} WHERE id = @id FOR UPDATE", r => r.GetGuid(0), ct, ("id", personId)).ConfigureAwait(false);
        var revoked = await RevokeSessionRowsAsync(db, personId, null, null, reason, _context.Now, ct, tenantId).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return revoked;
    }

    /// <summary>
    /// 公开客户端吊销了自己的刷新令牌（退出登录）：结束它自己那份会话，原因 logout，行为主体是本人。只认「这个客户端自己的会话」——
    /// 会话是别的客户端的、或者是浏览器的账号会话（升级前签出的令牌还挂在它上面），一律不动。返回是否结束了会话。
    /// </summary>
    internal async Task<bool> EndClientSessionAsync(Guid personId, Guid sessionId, string clientId, CancellationToken ct)
    {
        using var origin = EventEnvelopeScope.Begin(new EventOrigin("qian.identity", EventActor.User(personId.ToString("D"))));
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var own = await session.Context.Sessions.AsNoTracking()
            .AnyAsync(s => s.Id == sessionId && s.PersonId == personId && s.ClientId == clientId && s.OriginSessionId != null && s.RevokedAt == null, ct).ConfigureAwait(false);
        if (!own) return false;
        var revoked = await RevokeSessionRowsAsync(session.Context, personId, sessionId, null, "logout", _context.Now, ct).ConfigureAwait(false);
        if (revoked > 0) _context.SessionSignal.Notify();
        return revoked > 0;
    }

    /// <summary>在线用户：窗口内有活动的有效会话，按 Person × 租户聚合。<paramref name="tenantId"/> 为空时是平台视角（含平台身份会话）。</summary>
    internal async Task<IReadOnlyList<OnlineUserView>> OnlineUsersAsync(Guid? tenantId, int limit, int offset, CancellationToken ct)
    {
        var now = _context.Now;
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        return await IdentitySql.QueryAsync(session.Context, $"""
            SELECT p.id, p.display_name, s.tenant_id, count(*)::int, array_agg(DISTINCT s.device_type ORDER BY s.device_type), max(s.last_seen_at)
            FROM {IdentitySql.Sessions} s JOIN {IdentitySql.Persons} p ON p.id = s.person_id
            WHERE s.revoked_at IS NULL AND s.absolute_expires_at > @now AND s.last_seen_at >= @since AND (@tenant::text IS NULL OR s.tenant_id = @tenant)
            GROUP BY p.id, p.display_name, s.tenant_id
            ORDER BY max(s.last_seen_at) DESC, p.id, s.tenant_id
            LIMIT @limit OFFSET @offset
            """, r => new OnlineUserView(r.GetGuid(0), r.GetString(1), r.IsDBNull(2) ? null : Guid.ParseExact(r.GetString(2), "D"), r.GetInt32(3),
                r.GetFieldValue<string[]>(4), r.GetFieldValue<DateTimeOffset>(5)), ct,
            ("now", now), ("since", now - _context.AccountOptions.Session.OnlineWindow), ("tenant", tenantId?.ToString("D")), ("limit", limit), ("offset", offset)).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Abstractions.Session>> ListSessionsAsync(Guid personId, CancellationToken cancellationToken = default)
    {
        var rows = await LiveSessionsAsync(personId, null, cancellationToken).ConfigureAwait(false);
        return rows.Select(s => new Abstractions.Session(s.Id, s.PersonId, s.MembershipId, s.ClientId, s.DeviceType, s.AbsoluteExpiresAt, s.IdentityRevision)).ToArray();
    }

    // 吊销即时生效（写 revoked_at）：此后账号 Cookie、授权码与 refresh 的校验都读库，立刻拒绝。
    // 协议授权族、后通道登出、Redis 索引与集成事件是旁路，由会话中心的后台处理器随后完成，见 ProcessRevocationsAsync。
    public async Task RevokeSessionsAsync(SessionRevocation request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 32) throw IdentityAccountContext.Error(PlatformErrors.InputInvalid);
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(cancellationToken).ConfigureAwait(false);
        var revoked = await RevokeSerializedAsync(session.Context, request.PersonId, request.SessionId, request.Reason, null, cancellationToken).ConfigureAwait(false);
        if (revoked > 0) _context.SessionSignal.Notify();
    }

    // 吊销会话。整人吊销（不限会话、成员与租户：改密、重置、认领、停用、全部登出）时，该自然人未用完的登录票据（改密、选择、连接器）
    // 一并作废，已用账号密码确认、还没点确认的绑定流程一并取消：此前登录拿到的票据与确认不能再改密、建立会话或落下绑定。返回吊销的会话数。
    internal static async Task<int> RevokeSessionRowsAsync(IdentityDbContext db, Guid personId, Guid? sessionId, Guid? membershipId, string reason, DateTimeOffset now, CancellationToken ct, Guid? tenantId = null)
    {
        var revoked = await IdentitySql.ExecuteAsync(db, $"""
            UPDATE {IdentitySql.Sessions} SET revoked_at = @now, revoke_reason = @reason, revoked_by = @by
            WHERE person_id = @person AND revoked_at IS NULL AND (@sid::uuid IS NULL OR id = @sid) AND (@membership::uuid IS NULL OR membership_id = @membership)
              AND (@tenant::text IS NULL OR tenant_id = @tenant)
            """, ct, ("now", now), ("reason", reason), ("by", RevokedByActor()), ("person", personId), ("sid", sessionId), ("membership", membershipId), ("tenant", tenantId?.ToString("D"))).ConfigureAwait(false);
        if (sessionId is null && membershipId is null && tenantId is null)
        {
            await IdentitySql.ExecuteAsync(db, $"UPDATE {IdentitySql.Tickets} SET consumed_at = @now WHERE person_id = @person AND consumed_at IS NULL", ct,
                ("now", now), ("person", personId)).ConfigureAwait(false);
            await IdentitySql.ExecuteAsync(db, $"UPDATE {IdentitySql.ConnectorFlows} SET status = 'cancelled', completed_at = @now WHERE person_id = @person AND status = 'bind'", ct,
                ("now", now), ("person", personId)).ConfigureAwait(false);
        }
        return revoked;
    }

    // ---- 会话有效性（IAccountSessionValidator） ----

    // 最近活动时间的写入粒度：窗口内的重复校验不再写库（在线用户判定以它为准，粒度远小于在线窗口）。
    private static readonly TimeSpan SeenGranularity = TimeSpan.FromMinutes(1);

    public async Task<AccountValidation?> ValidateAsync(Guid sessionId, Guid personId, Guid? membershipId, CancellationToken ct)
    {
        // Redis 里的吊销墓碑只在数据库已提交吊销之后才写，命中即失效，省一次库查询；没有墓碑不说明有效，仍以数据库为准。
        if (await _context.SessionIndex.IsRevokedAsync(sessionId, ct).ConfigureAwait(false)) return null;
        var now = _context.Now;
        SessionRow? stored; PersonRow? person;
        {
            using var neutral = _context.TenantScope(null);
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            stored = await session.Context.Sessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId && s.PersonId == personId && s.RevokedAt == null && s.AbsoluteExpiresAt > now, ct).ConfigureAwait(false);
            person = stored is null ? null : await session.Context.Persons.AsNoTracking().SingleOrDefaultAsync(p => p.Id == personId, ct).ConfigureAwait(false);
            if (stored is not null && person is { Status: AccountStatuses.Active } && stored.LastSeenAt < now - SeenGranularity)
                await IdentitySql.ExecuteAsync(session.Context, $"UPDATE {IdentitySql.Sessions} SET last_seen_at = @now WHERE id = @id AND last_seen_at < @threshold", ct,
                    ("now", now), ("id", sessionId), ("threshold", now - SeenGranularity)).ConfigureAwait(false);
        }
        if (stored is null || person is not { Status: AccountStatuses.Active } || stored.MembershipId != membershipId) return null;
        if (stored.MembershipId is not { } storedMembership)
            return person.PlatformAccess ? new AccountValidation(person.IdentityRevision, null, null, person.DisplayName) : null;
        if (!Guid.TryParseExact(stored.TenantId, "D", out var tenantId)) return null;
        using var scope = _context.TenantScope(tenantId);
        await using var tenantSession = await _context.OpenAsync(ct).ConfigureAwait(false);
        var member = await tenantSession.Context.Memberships.AsNoTracking().SingleOrDefaultAsync(m => m.Id == storedMembership && m.PersonId == personId && m.Status == AccountStatuses.Active, ct).ConfigureAwait(false);
        if (member is null) return null;
        var tenant = await _context.WorkspaceAsync(tenantId, ct).ConfigureAwait(false);
        return tenant is { Status: TenantStatus.Active or TenantStatus.Trial } ? new AccountValidation(person.IdentityRevision + member.IdentityRevision, tenantId, member.Id, member.DisplayName) : null;
    }
}
