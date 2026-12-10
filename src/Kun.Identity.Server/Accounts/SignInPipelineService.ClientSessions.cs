using Kun.Errors;
using Kun.Identity.Abstractions;
using Kun.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

/// <summary>
/// 公开客户端的一次授权被人批准时记下的东西，随协议授权记录保存，授权码换成令牌时据此建立客户端自己的会话。
/// </summary>
/// <param name="SessionId">这次授权将要得到的会话标识：批准时就定下，换码时才建会话行；同一个授权码换多少次都指向这一份。</param>
/// <param name="OriginSessionId">人点「允许」时所在的浏览器账号会话。</param>
/// <param name="ApprovedAt">人点「允许」的时刻；这份会话的绝对寿命从它起算。</param>
/// <param name="PersonRevision">批准所依据的 Person 身份修订（不含成员修订），建会话时在 Person 行锁内比对。</param>
internal sealed record ClientSessionGrant(Guid SessionId, Guid OriginSessionId, DateTimeOffset ApprovedAt, long PersonRevision);

// 公开客户端自己的账号会话。公开客户端（桌面端这类装在用户电脑上的程序）经浏览器登录：人在浏览器的账号会话里点「允许」，授权码换成令牌时，
// 流水线在这里给这个客户端建一份它自己的会话——人、成员、租户、认证方式与认证时刻照搬批准时的浏览器会话，此后两份会话各管各的：
// 浏览器里退出、切换工作空间不影响它，它退出也不影响浏览器。带密钥的客户端不走这里，它的授权一直挂在浏览器会话上。
internal sealed partial class SignInPipelineService
{
    /// <summary>登录审计里这一步的阶段名：与认证（authenticate）、确认（consent）分开，一次换码恰好一条。</summary>
    internal const string ClientSessionStage = "client_session";

    /// <summary>
    /// 人点了「允许」、授权端点即将签发授权码时调用：记下批准所依据的 Person 身份修订，定下这次授权将要得到的会话标识。这一步不建会话。
    /// 身份修订在校验浏览器会话之前读取（与切换工作空间相同）：整人吊销与递增修订在同一事务里提交，所以读到修订之后若发生改密、重置之类的变更，
    /// 要么这里的会话校验已不通过，要么换码时修订对不上。浏览器会话已失效时返回 null。
    /// </summary>
    internal async Task<ClientSessionGrant?> ApproveClientSessionAsync(AccountSession origin, DateTimeOffset? approvedAt, CancellationToken ct)
    {
        var revision = await PersonRevisionAsync(origin.PersonId, ct).ConfigureAwait(false);
        if (revision is null || await _sessions.ValidateAsync(origin.SessionId, origin.PersonId, origin.MembershipId, ct).ConfigureAwait(false) is null) return null;
        return new ClientSessionGrant(Guid.NewGuid(), origin.SessionId, approvedAt ?? _context.Now, revision.Value);
    }

    /// <summary>
    /// 授权码换成令牌时建立客户端自己的会话；成功返回 true，此后令牌端点照常校验这份会话。所有写入（会话、被挤下线的旧会话、审计、登录事件）
    /// 在同一事务、会话所属租户的作用域内完成。顺序与登录流水线一致：先锁 Person，行锁内核对账号状态、比对批准时依据的身份修订，
    /// 再锁住并重读批准它的浏览器会话（换码以前它被吊销或过期了就拒绝），核对成员与租户，最后按并发上限与单端模式腾名额。
    /// 同一个授权码并发换码或重试时会话已经建好：直接返回 true，不再建、不再记审计与事件。失败留一条审计，不留会话。
    /// </summary>
    internal async Task<bool> EstablishClientSessionAsync(ClientSessionGrant grant, Guid personId, Guid? membershipId, IdentityClientRegistration client, string authorizationId,
        LoginContext context, CancellationToken ct)
    {
        var clientId = client.Application.ClientId!;
        var subject = new AuditSubject(ClientSessionStage, clientId, null, null, null, context);
        var now = _context.Now;
        // 先不加锁读一次浏览器会话，只为知道在哪个租户的作用域里做事（会话的租户与成员建立以后不变）；有效性在行锁里重读。
        SessionRow? origin;
        using (_context.TenantScope(null))
        {
            await using var peek = await _context.OpenAsync(ct).ConfigureAwait(false);
            origin = await peek.Context.Sessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == grant.OriginSessionId && s.PersonId == personId, ct).ConfigureAwait(false);
        }
        // 批准它的只能是浏览器的账号会话：客户端自己的会话不能再批准出别的会话。
        if (origin is null || origin.MembershipId != membershipId || origin.OwnedByClient)
        {
            await WriteAuditAsync(NewAudit(subject, "failure", "session_invalid", now, personId), ct).ConfigureAwait(false);
            return false;
        }
        Guid? tenantId = Guid.TryParseExact(origin.TenantId, "D", out var parsed) ? parsed : null;
        string? refused = null;
        try
        {
            using var scope = _context.TenantScope(tenantId); using var actor = IdentityAccountContext.OpenOrigin(personId);
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            var db = session.Context;
            await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            // 先锁 Person：从这里到提交，这个人的凭据与身份修订不会再变，同一个授权码的并发换码、全部下线也都排在这把锁后面。
            var person = await IdentityAccountStore.LockPersonAsync(db, personId, ct).ConfigureAwait(false);
            var existing = await db.Sessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == grant.SessionId, ct).ConfigureAwait(false);
            if (existing is not null)
            {
                if (existing.PersonId == personId && existing.OriginSessionId == grant.OriginSessionId && existing.AuthorizationId == authorizationId && existing.ClientId == clientId &&
                    existing.RevokedAt is null && existing.AbsoluteExpiresAt > now) return true;
                refused = "session_invalid";
                throw IdentityAccountContext.Error(IdentityErrors.LoginTicketInvalid);
            }
            if (person.Status != AccountStatuses.Active) throw IdentityAccountContext.Error(IdentityErrors.AccountDisabled);
            // 批准所依据的身份修订已经变了（点「允许」之后改过密码、被重置或认领、换过标识等）：这次批准不作数，要重新登录。
            if (person.IdentityRevision != grant.PersonRevision) { refused = "identity_changed"; throw IdentityAccountContext.Error(IdentityErrors.LoginTicketInvalid); }
            // 锁住批准它的浏览器会话再确认它仍有效：只吊销这一份的操作要么已经提交（这里读不到，拒绝），要么排在本事务后面（那时这份会话已经独立）。
            var live = await IdentitySql.QueryAsync(db, $"""
                SELECT id FROM {IdentitySql.Sessions} WHERE id = @id AND person_id = @person AND revoked_at IS NULL AND absolute_expires_at > @now FOR UPDATE
                """, r => r.GetGuid(0), ct, ("id", grant.OriginSessionId), ("person", personId), ("now", now)).ConfigureAwait(false);
            if (live.Count != 1) { refused = "session_invalid"; throw IdentityAccountContext.Error(IdentityErrors.LoginTicketInvalid); }
            MembershipRow? member = null;
            if (origin.MembershipId is { } originMembership)
            {
                member = await db.Memberships.AsNoTracking().SingleOrDefaultAsync(m => m.Id == originMembership && m.PersonId == person.Id, ct).ConfigureAwait(false);
                if (member is null || member.Status != AccountStatuses.Active) throw IdentityAccountContext.Error(IdentityErrors.NoAvailableTenant);
                var tenant = tenantId is { } id ? await _context.WorkspaceAsync(id, ct).ConfigureAwait(false) : null;
                if (tenant is null || tenant.Status is not (TenantStatus.Active or TenantStatus.Trial)) throw IdentityAccountContext.Error(IdentityErrors.TenantNotActive);
            }
            else if (!person.PlatformAccess) throw IdentityAccountContext.Error(IdentityErrors.NoAvailableTenant);
            // 身份修订取此刻的：Person 修订与成员修订之和，与登录流水线建会话时相同。
            var revision = person.IdentityRevision + (member?.IdentityRevision ?? 0);
            // 绝对寿命从人点「允许」的时刻起算，不是从浏览器最初认证的时刻；认证时刻（令牌里的 auth_time）仍是浏览器那次认证的。
            var activeSettings = await _context.SystemSettings.ActiveAsync(ct).ConfigureAwait(false);
            var clientLifetime = activeSettings is { LoginPolicy: { SessionTimeoutMinutes: > 0 } dynSession }
                ? TimeSpan.FromMinutes(dynSession.SessionTimeoutMinutes)
                : _context.AccountOptions.Session.AbsoluteLifetime;
            var expires = grant.ApprovedAt + clientLifetime;
            if (expires <= now) { refused = "session_invalid"; throw IdentityAccountContext.Error(IdentityErrors.LoginTicketInvalid); }
            db.Sessions.Add(new SessionRow
            {
                Id = grant.SessionId,
                PersonId = person.Id,
                MembershipId = member?.Id,
                TenantId = origin.TenantId,
                ClientId = clientId,
                DeviceType = client.DeviceType,
                Amr = [.. origin.Amr],
                Acr = origin.Acr,
                IdentityRevision = revision,
                RemoteAddress = Truncate(context.RemoteAddress, 64),
                UserAgent = Truncate(context.UserAgent, 256),
                CreatedAt = now,
                AuthenticatedAt = origin.AuthenticatedAt,
                LastSeenAt = now,
                AbsoluteExpiresAt = expires,
                OriginSessionId = grant.OriginSessionId,
                AuthorizationId = authorizationId
            });
            person.LastLoginAt = now;
            // 并发上限与单端模式照登录流水线的规则算，这份会话占一个名额。单端模式不挤批准它的那份浏览器会话（同一次登录的两头，端类型相同也并存）；
            // 并发上限照旧挤最早建立的，挤到的若正是那份浏览器会话也照挤：这份会话已经建成，不依赖它。
            var evicted = await _sessions.EvictForNewSessionAsync(db, person.Id, client.DeviceType, now, ct, grant.OriginSessionId).ConfigureAwait(false);
            db.LoginAudits.Add(NewAudit(subject, "success", null, now, person.Id, member?.Id, tenantId, grant.SessionId));
            await IdentityAccountStore.SaveAsync(session, person, new IdentityLoginEvent(person.Id, revision, grant.SessionId, clientId, [.. origin.Amr], member?.Id), ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            // 提交之后才登记索引并唤醒旁路处理（被挤下线的会话）；索引不可用不影响登录。
            await _context.SessionIndex.TrackAsync(person.Id, grant.SessionId, expires, ct).ConfigureAwait(false);
            if (evicted > 0) _context.SessionSignal.Notify();
            return true;
        }
        catch (ErrorException failure)
        {
            var code = failure.Error.Code;
            var reason = refused ?? (code == IdentityErrors.TenantNotActive ? "tenant_not_active" : code == IdentityErrors.AccountDisabled ? "account_disabled" :
                code == IdentityErrors.NoAvailableTenant ? "no_membership" : "session_invalid");
            await WriteAuditAsync(NewAudit(subject, "failure", reason, _context.Now, personId, tenantId: tenantId), ct).ConfigureAwait(false);
            return false;
        }
    }
}
