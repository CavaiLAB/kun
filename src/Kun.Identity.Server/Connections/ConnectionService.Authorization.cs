using System.Data;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Kun.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Kun.Identity.Server;

internal sealed partial class ConnectionService
{
    private async Task<ConnectionCallbackResult> StoreAuthorizationAsync(ConnectorFlowRow flow, AccountSession caller, Guid tenantId, Guid membershipId,
        ConnectorRegistration connector, ConnectionTokenExchange issued, CancellationToken ct)
    {
        var now = _context.Now;
        var grantId = Guid.CreateVersion7(now);
        var reference = ConnectionSecretVault.BuildTokenRef(tenantId, connector.Id, membershipId, grantId);
        var bundle = new ConnectionTokenBundle(issued.AccessToken, issued.RefreshToken, issued.TokenType, issued.AccessExpiresAt);
        var grant = new ConnectionGrantRow
        {
            Id = grantId,
            PersonId = caller.PersonId,
            MembershipId = membershipId,
            ConnectorId = connector.Id,
            Issuer = connector.Issuer,
            Resource = connector.Resource,
            ClientId = connector.ClientId,
            Scopes = [.. issued.Scopes],
            TokenRef = reference,
            AccessExpiresAt = issued.AccessExpiresAt,
            HasRefreshToken = issued.RefreshToken is not null,
            Status = ConnectionGrantStatuses.Disconnecting,
            RevokeReason = ConnectionRevokeReasons.AuthorizationAborted,
            UpdatedAt = now,
            ConnectedAt = now
        };

        var tokensPersisted = false;
        // 两个事务锁一直持有到发布或回滚：同一成员的重连串行，后台也不能在入库中途清理这个引用。
        try
        {
            using var scope = _context.TenantScope(tenantId);
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            var db = session.Context;
            await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await IdentitySql.LockAsync(db, $"conn:{tenantId:D}:{membershipId:D}:{connector.Id}", ct).ConfigureAwait(false);
            await IdentitySql.LockAsync(db, $"conn-finish:{grantId:D}", ct).ConfigureAwait(false);
            await StageAuthorizationAsync(tenantId, grant, ct).ConfigureAwait(false);
            var stored = await _vault.WriteTokensAsync(tenantId, reference, bundle, ct).ConfigureAwait(false);
            if (!string.Equals(stored.Reference, reference, StringComparison.Ordinal) || stored.Version < 1)
                throw IdentityAccountContext.Error(PlatformErrors.Unavailable);

            tokensPersisted = true;
            await CheckAuthorizationAsync(db, flow, caller, connector, tenantId, membershipId, ct).ConfigureAwait(false);
            await IdentitySql.LockAsync(db, $"conn-flow:{flow.Id:D}", ct).ConfigureAwait(false);
            var owned = await IdentitySql.QueryAsync(db, $"""
                SELECT id FROM {IdentitySql.ConnectorFlows} WHERE id = @id AND purpose = '{ConnectorFlowRow.ConnectionPurpose}' AND status = '{FlowProcessing}'
                  AND callback_at > @cutoff
                """, reader => reader.GetGuid(0), ct, ("id", flow.Id), ("cutoff", _context.Now - ProcessingGrace)).ConfigureAwait(false);
            if (owned.Count == 0) throw IdentityAccountContext.Error(PlatformErrors.GatewayTimeout);
            // 重启后仍可能有一次重连已经撤下旧授权，尚未完成上游吊销。
            var retired = await db.ConnectionGrants.AsNoTracking().Where(row => row.MembershipId == membershipId && row.ConnectorId == connector.Id
                && row.Status == ConnectionGrantStatuses.Disconnecting && row.RevokeReason == ConnectionRevokeReasons.Reconnected)
                .Select(row => row.Id).ToListAsync(ct).ConfigureAwait(false);
            foreach (var id in retired) await FinishRevocationAsync(tenantId, id, "ui", true, ct).ConfigureAwait(false);
            var oldId = await RetirePriorGrantAsync(tenantId, membershipId, connector.Id, caller.PersonId, ct).ConfigureAwait(false);
            if (oldId is { } old)
                await FinishRevocationAsync(tenantId, old, "ui", throwOnSecretDeleteFailure: true, ct).ConfigureAwait(false);

            // 发布、流程结果和审计使用同一个事务。处理超时或回调在此期间被判失败均不能发布。
            if (oldId is not null || retired.Count != 0) await CheckAuthorizationAsync(db, flow, caller, connector, tenantId, membershipId, ct).ConfigureAwait(false);
            await RetrySerializationAsync(async () =>
            {
                await using var publishing = await _context.OpenAsync(ct).ConfigureAwait(false);
                await using var publishTransaction = await publishing.Context.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);
                // 在最终发布事务内取得策略共享锁，与关闭操作建立提交顺序。业务校验的锁仍由外层事务持有。
                if (!await FeatureAsync(CreateOperation, caller.PersonId, tenantId, membershipId, connector.Id, ct,
                    publishTransaction.GetDbTransaction()).ConfigureAwait(false))
                    throw IdentityAccountContext.Error(IdentityErrors.ConnectionNotEnabled);
                var finishedAt = _context.Now;
                var updated = await IdentitySql.ExecuteAsync(publishing.Context, $"""
                    UPDATE {IdentitySql.ConnectorFlows} SET status = '{FlowCompleted}', completed_at = @now
                    WHERE id = @id AND purpose = '{ConnectorFlowRow.ConnectionPurpose}' AND status = '{FlowProcessing}'
                    """, ct, ("id", flow.Id), ("now", finishedAt)).ConfigureAwait(false);
                if (updated != 1) throw IdentityAccountContext.Error(PlatformErrors.GatewayTimeout);
                var activated = await IdentitySql.ExecuteAsync(publishing.Context, $"""
                    UPDATE {IdentitySql.ConnectionGrants} SET status = '{ConnectionGrantStatuses.Active}', revoke_reason = NULL, token_version = @version,
                        connected_at = @now, updated_at = @now
                    WHERE id = @id AND status = '{ConnectionGrantStatuses.Disconnecting}' AND revoke_reason = '{ConnectionRevokeReasons.AuthorizationAborted}'
                    """, ct, ("id", grantId), ("now", finishedAt), ("version", stored.Version)).ConfigureAwait(false);
                if (activated != 1) throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
                await IdentitySql.ExecuteAsync(publishing.Context, $"DELETE FROM {IdentitySql.ConnectionRevocations} WHERE grant_id = @id AND owner_tenant_id = @tenant", ct,
                    ("id", grantId), ("tenant", tenantId)).ConfigureAwait(false);
                await _audit.ConnectAsync(tenantId, caller.PersonId, membershipId, connector.Id, grantId, issued.Scopes, ct, publishTransaction.GetDbTransaction()).ConfigureAwait(false);
                await publishTransaction.CommitAsync(ct).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            var code = error switch
            {
                OperationCanceledException when ct.IsCancellationRequested => PlatformErrors.GatewayTimeout,
                ErrorException failure when AllowedFlowErrorCodes.Contains(failure.Error.Code.Code) => failure.Error.Code,
                _ => PlatformErrors.Unavailable
            };
            await AbortAuthorizationAsync(tenantId, grantId, connector, bundle, tokensPersisted).ConfigureAwait(false);
            await FailFlowAsync(flow.Id, code, CancellationToken.None).ConfigureAwait(false);
            if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
        }
        return new(flow.Id, null);
    }

    private async Task StageAuthorizationAsync(Guid tenantId, ConnectionGrantRow grant, CancellationToken ct)
    {
        // 独立提交清理意图，覆盖密钥写入成功、身份事务尚未提交时进程中断的窗口。
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await session.Context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        session.Context.ConnectionGrants.Add(grant);
        await session.SaveChangesAsync(ct).ConfigureAwait(false);
        await EnqueueRevocationAsync(session.Context, grant.Id, tenantId, _context.Now, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private async Task<Guid?> RetirePriorGrantAsync(Guid tenantId, Guid membershipId, string connectorId, Guid personId, CancellationToken ct)
    {
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var db = session.Context;
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var now = _context.Now;
        var ids = await IdentitySql.QueryAsync(db, $"""
            UPDATE {IdentitySql.ConnectionGrants} SET status = '{ConnectionGrantStatuses.Disconnecting}', revoke_reason = '{ConnectionRevokeReasons.Reconnected}',
                revoked_by = @actor, updated_at = @now
            WHERE membership_id = @member AND connector_id = @connector AND status <> '{ConnectionGrantStatuses.Disconnecting}' RETURNING id
            """, r => r.GetGuid(0), ct, ("member", membershipId), ("connector", connectorId), ("actor", "user:" + personId.ToString("D")), ("now", now)).ConfigureAwait(false);
        if (ids.Count == 0) return null;
        var old = ids.Single();
        await EnqueueRevocationAsync(db, old, tenantId, now, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return old;
    }

    private async Task CheckAuthorizationAsync(IdentityDbContext db, ConnectorFlowRow flow, AccountSession caller, ConnectorRegistration connector,
        Guid tenantId, Guid membershipId, CancellationToken ct)
    {
        await IdentitySql.LockAsync(db, $"conn-setting:{tenantId:D}:{connector.Id}", ct).ConfigureAwait(false);
        var revision = await db.TenantConnectorSettings.AsNoTracking().Where(row => row.Enabled && row.ConnectorId == connector.Id)
            .Select(row => (long?)row.Revision).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (revision is null || flow.Nonce != RegistrationStamp(connector, revision.Value, caller.IdentityRevision))
            throw IdentityAccountContext.Error(IdentityErrors.ConnectionNotEnabled);
        var current = await IdentitySql.QueryAsync(db, $"""
            SELECT p.identity_revision + m.identity_revision FROM {IdentitySql.Persons} p
            JOIN {IdentitySql.Memberships} m ON m.person_id = p.id
            JOIN {IdentitySql.Sessions} s ON s.person_id = p.id AND s.membership_id = m.id AND s.tenant_id = m.tenant_id
            WHERE p.id = @person AND m.id = @member AND m.tenant_id = @tenant AND s.id = @session
              AND p.status = @active AND m.status = @active AND NOT m.directory_deleted AND s.revoked_at IS NULL AND s.absolute_expires_at > @now
            FOR SHARE OF p, m, s
            """, r => r.GetInt64(0), ct, ("person", caller.PersonId), ("member", membershipId), ("tenant", tenantId.ToString("D")),
            ("session", caller.SessionId), ("active", AccountStatuses.Active), ("now", _context.Now)).ConfigureAwait(false);
        var tenant = await _context.Directory.GetByIdAsync(tenantId, ct).ConfigureAwait(false);
        if (current.Count != 1 || current[0] != caller.IdentityRevision || tenant?.Status is not (TenantStatus.Active or TenantStatus.Trial))
            throw IdentityAccountContext.Error(PlatformErrors.Unauthenticated);
    }

    private async Task AbortAuthorizationAsync(Guid tenantId, Guid grantId, ConnectorRegistration connector, ConnectionTokenBundle bundle, bool tokensPersisted)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            using var scope = _context.TenantScope(tenantId);
            await using var session = await _context.OpenAsync(cleanup.Token).ConfigureAwait(false);
            var db = session.Context;
            await using var lease = await db.Database.BeginTransactionAsync(cleanup.Token).ConfigureAwait(false);
            await IdentitySql.LockAsync(db, $"conn-finish:{grantId:D}", cleanup.Token).ConfigureAwait(false);
            var grant = await db.ConnectionGrants.AsNoTracking().SingleOrDefaultAsync(row => row.Id == grantId, cleanup.Token).ConfigureAwait(false);
            if (grant?.RevokeReason == ConnectionRevokeReasons.AuthorizationAborted)
                await FinishRevocationUnderLeaseAsync(tenantId, grantId, "job", true, cleanup.Token, bundle).ConfigureAwait(false);
            // 发布失败释放外层锁后，后台可能先完成收回并删除暂存行。已持久化的令牌由同一个队列负责。
            else if (grant is null && !tokensPersisted)
                await _oauth.RevokeUpstreamAsync(connector, bundle, cleanup.Token).ConfigureAwait(false);
            await lease.CommitAsync(cleanup.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            _signal.Notify();
            if (!tokensPersisted)
            {
                // 只有未能持久化的令牌需要依赖此次内存副本。已入库时失败重试复用回执，避免重复请求上游。
                using var revoke = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                try { await _oauth.RevokeUpstreamAsync(connector, bundle, revoke.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (revoke.IsCancellationRequested) { }
            }
        }
    }
}
