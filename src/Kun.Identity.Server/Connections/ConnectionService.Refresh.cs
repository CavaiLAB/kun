using System.Data;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Kun.Identity.Server;

internal sealed partial class ConnectionService
{
    private sealed class Bearer(ConnectionGrantRow grant, string token)
    {
        internal ConnectionGrantRow Grant { get; } = grant;
        internal string Token { get; } = token;
    }

    private async Task<ConnectionGrantRow> ActiveGrantAsync(GatewayMember member, ConnectorRegistration connector, CancellationToken ct, Guid? expectedId = null)
    {
        if (await ResolveGatewayMemberAsync(member.PersonId, member.TenantId, member.MembershipId, member.SessionId, member.Revision, ct).ConfigureAwait(false) is null)
            throw IdentityAccountContext.Error(PlatformErrors.Unauthenticated);
        using var scope = _context.TenantScope(member.TenantId);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var db = session.Context;
        var state = await db.TenantConnectorSettings.AsNoTracking().Where(setting => setting.ConnectorId == connector.Id && setting.Enabled)
            .Select(setting => new
            {
                Grant = db.ConnectionGrants.AsNoTracking().FirstOrDefault(grant => grant.ConnectorId == setting.ConnectorId &&
                grant.MembershipId == member.MembershipId && grant.PersonId == member.PersonId && grant.Status != ConnectionGrantStatuses.Disconnecting)
            })
            .SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (state is null) throw IdentityAccountContext.Error(IdentityErrors.ConnectionNotEnabled);
        if (state.Grant is not { } grant || expectedId is not null && grant.Id != expectedId) throw IdentityAccountContext.Error(IdentityErrors.ConnectionRequired);
        if (grant.Status != ConnectionGrantStatuses.Active || IsRegistrationChanged(grant, connector) ||
            grant.TokenRef != ConnectionSecretVault.BuildTokenRef(member.TenantId, connector.Id, member.MembershipId, grant.Id))
            throw IdentityAccountContext.Error(IdentityErrors.ConnectionReauthRequired);
        return grant;
    }

    private async Task<Bearer> BearerAsync(GatewayMember member, ConnectorRegistration connector, CancellationToken ct, ConnectionGrantRow? unauthorized = null)
    {
        var grant = await ActiveGrantAsync(member, connector, ct, unauthorized?.Id).ConfigureAwait(false);
        var forced = unauthorized?.TokenVersion == grant.TokenVersion;
        if (grant.RefreshStartedAt is not null || forced || grant.AccessExpiresAt <= _context.Now.AddMinutes(1))
            grant = await RefreshGrantAsync(member, connector, grant, forced, ct).ConfigureAwait(false);
        var cached = _context.ConnectionTokens.Find(grant, _context.Now, out var generation);
        if (cached is not null) return new(grant, cached);
        var bundle = await _vault.ResolveTokensAsync(member.TenantId, grant.TokenRef, ct, grant.TokenVersion).ConfigureAwait(false);
        if (bundle is null)
        {
            // 另一副本可能刚完成轮换。只在数据库版本确实变化时重新取一次。
            var current = await ActiveGrantAsync(member, connector, ct, grant.Id).ConfigureAwait(false);
            if (current.RefreshStartedAt is not null)
                current = await RefreshGrantAsync(member, connector, current, false, ct).ConfigureAwait(false);
            if (current.TokenVersion == grant.TokenVersion) throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
            grant = current;
            cached = _context.ConnectionTokens.Find(grant, _context.Now, out generation);
            if (cached is not null) return new(grant, cached);
            bundle = await _vault.ResolveTokensAsync(member.TenantId, grant.TokenRef, ct, grant.TokenVersion).ConfigureAwait(false);
            if (bundle is null) throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
        }
        _context.ConnectionTokens.Remember(grant, bundle.AccessToken, bundle.ExpiresAt, _context.Now, generation);
        return new(grant, bundle.AccessToken);
    }

    private async Task<ConnectionGrantRow> RefreshGrantAsync(GatewayMember member, ConnectorRegistration connector, ConnectionGrantRow previous, bool forced, CancellationToken ct)
    {
        using var scope = _context.TenantScope(member.TenantId);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await session.Context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await LockRefreshAsync(session.Context, previous.Id, ct).ConfigureAwait(false);
        var grant = await ActiveGrantAsync(member, connector, ct, previous.Id).ConfigureAwait(false);
        if (grant.RefreshStartedAt is not null)
        {
            // 持锁仍见标记说明前一副本在轮换中终止，已交给对方的刷新令牌不能再试。
            await RefreshFailureAsync(member, grant, ConnectionReauthReasons.TokenWriteFailed, "token_write_failed").ConfigureAwait(false);
            throw IdentityAccountContext.Error(IdentityErrors.ConnectionReauthRequired);
        }
        if (grant.TokenVersion != previous.TokenVersion || !forced && (grant.AccessExpiresAt is null || grant.AccessExpiresAt > _context.Now.AddMinutes(1))) return grant;
        if (grant.RefreshRetryAfter > _context.Now) throw IdentityAccountContext.Error(PlatformErrors.BadGateway);
        if (!grant.HasRefreshToken)
        {
            await RefreshFailureAsync(member, grant, forced ? ConnectionReauthReasons.UpstreamUnauthorized : ConnectionReauthReasons.RefreshRejected, "oauth_error", "invalid_token").ConfigureAwait(false);
            throw IdentityAccountContext.Error(IdentityErrors.ConnectionReauthRequired);
        }
        string refresh;
        try
        {
            var old = await _vault.ResolveTokensAsync(member.TenantId, grant.TokenRef, ct, grant.TokenVersion).ConfigureAwait(false);
            refresh = old?.RefreshToken ?? throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
        }
        catch (ErrorException error) when (error.Error.Code == PlatformErrors.Unavailable)
        {
            await _audit.RefreshFailedAsync(member.TenantId, member.MembershipId, connector.Id, grant.Id, "upstream_unavailable", null, ct).ConfigureAwait(false);
            throw;
        }
        using var processing = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        ConnectionTokenExchange result;
        try { result = await _oauth.RefreshAsync(connector, refresh, grant.Scopes, MarkRefreshAsync, processing.Token).ConfigureAwait(false); }
        catch (ErrorException error) when (error.Error.Code == PlatformErrors.Unauthenticated || error.Error.Code == IdentityErrors.ConnectionNotEnabled ||
            error.Error.Code == IdentityErrors.ConnectionRequired || error.Error.Code == IdentityErrors.ConnectionReauthRequired)
        { throw; }
        catch (OperationCanceledException canceled) when (ct.IsCancellationRequested && canceled.CancellationToken == ct) { throw; }
        catch (ConnectionOAuthClient.RefreshOutcomeUnknown)
        {
            await RefreshFailureAsync(member, grant, ConnectionReauthReasons.TokenWriteFailed, "upstream_unavailable").ConfigureAwait(false);
            throw IdentityAccountContext.Error(IdentityErrors.ConnectionReauthRequired);
        }
        catch (ConnectionOAuthClient.RefreshRejected error)
        {
            await RefreshFailureAsync(member, grant, ConnectionReauthReasons.RefreshRejected, "oauth_error", error.OAuthError).ConfigureAwait(false);
            throw IdentityAccountContext.Error(IdentityErrors.ConnectionReauthRequired);
        }
        catch (ErrorException error) when (error.Error.Code == IdentityErrors.ConnectionAddressNotAllowed)
        {
            await RefreshFailureAsync(member, grant, null, "address_not_allowed").ConfigureAwait(false);
            throw;
        }
        catch (Exception error) when (error is ErrorException or OperationCanceledException)
        {
            await RefreshFailureAsync(member, grant, null, "upstream_unavailable").ConfigureAwait(false);
            if (error is ErrorException { Error.Code: var code } && code == PlatformErrors.Unavailable) throw;
            throw IdentityAccountContext.Error(PlatformErrors.BadGateway);
        }
        var bundle = new ConnectionTokenBundle(result.AccessToken, result.RefreshToken ?? refresh, result.TokenType, result.AccessExpiresAt);
        long version;
        try { version = await _vault.RotateTokensAsync(member.TenantId, grant.TokenRef, bundle, grant.TokenVersion, processing.Token).ConfigureAwait(false); }
        catch (Exception)
        {
            try { await RefreshFailureAsync(member, grant, ConnectionReauthReasons.TokenWriteFailed, "token_write_failed").ConfigureAwait(false); }
            finally
            {
                await _oauth.CompensateRefreshAsync(connector, bundle).ConfigureAwait(false);
            }
            throw IdentityAccountContext.Error(IdentityErrors.ConnectionReauthRequired);
        }
        _context.ConnectionTokens.Forget(member.TenantId, grant: grant.Id);
        await using (var publish = await _context.OpenAsync(processing.Token).ConfigureAwait(false))
        {
            var updated = await IdentitySql.ExecuteAsync(publish.Context, $"""
                UPDATE {IdentitySql.ConnectionGrants} SET token_version=@next, access_expires_at=@expires, scopes=@scopes,
                  last_refreshed_at=@now, updated_at=@now, refresh_started_at=NULL, refresh_retry_after=NULL
                WHERE id=@id AND status='active' AND token_version=@before AND refresh_started_at IS NOT NULL
                """, processing.Token, ("id", grant.Id), ("before", grant.TokenVersion), ("next", version), ("expires", result.AccessExpiresAt),
                ("scopes", result.Scopes.ToArray()), ("now", _context.Now)).ConfigureAwait(false);
            if (updated != 1) throw IdentityAccountContext.Error(IdentityErrors.ConnectionRequired);
        }
        return await ActiveGrantAsync(member, connector, ct, grant.Id).ConfigureAwait(false);

        async Task MarkRefreshAsync(CancellationToken stage)
        {
            ct.ThrowIfCancellationRequested();
            await using var mark = await _context.OpenAsync(stage).ConfigureAwait(false);
            var db = mark.Context;
            await using var tx = await db.Database.BeginTransactionAsync(stage).ConfigureAwait(false);
            // 重连持有连接器设置的咨询锁并等旧授权清理。这里只锁开关行，与停用事务同序。
            var enabled = await IdentitySql.QueryAsync(db,
                $"SELECT revision FROM {IdentitySql.TenantConnectorSettings} WHERE connector_id=@connector AND enabled FOR SHARE",
                reader => reader.GetInt64(0), stage, ("connector", connector.Id)).ConfigureAwait(false);
            if (enabled.Count != 1) throw IdentityAccountContext.Error(IdentityErrors.ConnectionNotEnabled);
            var current = await IdentitySql.QueryAsync(db, $"""
                SELECT p.identity_revision + m.identity_revision FROM {IdentitySql.Persons} p
                JOIN {IdentitySql.Memberships} m ON m.person_id=p.id
                JOIN {IdentitySql.Sessions} s ON s.person_id=p.id AND s.membership_id=m.id AND s.tenant_id=m.tenant_id
                WHERE p.id=@person AND m.id=@member AND m.tenant_id=@tenant AND s.id=@session
                  AND p.status=@active AND m.status=@active AND NOT m.directory_deleted AND s.revoked_at IS NULL AND s.absolute_expires_at>@now
                FOR SHARE OF p,m,s
                """, reader => reader.GetInt64(0), stage, ("person", member.PersonId), ("member", member.MembershipId),
                ("tenant", member.TenantId.ToString("D")), ("session", member.SessionId), ("active", AccountStatuses.Active), ("now", _context.Now)).ConfigureAwait(false);
            var tenant = await _context.Directory.GetByIdAsync(member.TenantId, stage).ConfigureAwait(false);
            if (current.Count != 1 || member.Revision is { } rev && current[0] > rev || tenant?.Status is not (Kun.Tenancy.TenantStatus.Active or Kun.Tenancy.TenantStatus.Trial))
                throw IdentityAccountContext.Error(PlatformErrors.Unauthenticated);
            var affected = await IdentitySql.ExecuteAsync(db, $"""
                UPDATE {IdentitySql.ConnectionGrants} SET refresh_started_at=@now WHERE id=@id AND status='active' AND token_version=@version
                AND refresh_started_at IS NULL AND EXISTS (SELECT FROM {IdentitySql.TenantConnectorSettings} WHERE connector_id=@connector AND enabled)
                """, stage, ("id", grant.Id), ("now", _context.Now), ("version", grant.TokenVersion), ("connector", connector.Id)).ConfigureAwait(false);
            if (affected != 1) throw IdentityAccountContext.Error(IdentityErrors.ConnectionRequired);
            ct.ThrowIfCancellationRequested();
            await tx.CommitAsync(stage).ConfigureAwait(false);
        }
    }

    private static async Task LockRefreshAsync(IdentityDbContext db, Guid grantId, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromSeconds(10));
        try { await IdentitySql.LockAsync(db, $"conn-finish:{grantId:D}", wait.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw IdentityAccountContext.Error(PlatformErrors.GatewayTimeout); }
    }

    private async Task<bool> RejectBearerAsync(GatewayMember member, ConnectionGrantRow rejected, CancellationToken ct)
    {
        using var scope = _context.TenantScope(member.TenantId);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await session.Context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await LockRefreshAsync(session.Context, rejected.Id, ct).ConfigureAwait(false);
        return await RefreshFailureAsync(member, rejected, ConnectionReauthReasons.UpstreamUnauthorized, "oauth_error", "invalid_token").ConfigureAwait(false);
    }

    private async Task<bool> RefreshFailureAsync(GatewayMember caller, ConnectionGrantRow grant, string? reauth, string cause, string? oauth = null)
    {
        _context.ConnectionTokens.Forget(caller.TenantId, grant: grant.Id);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await RetrySerializationAsync(async () =>
        {
            using var scope = _context.TenantScope(caller.TenantId);
            await using var session = await _context.OpenAsync(deadline.Token).ConfigureAwait(false);
            await using var tx = await session.Context.Database.BeginTransactionAsync(IsolationLevel.Serializable, deadline.Token).ConfigureAwait(false);
            var updated = await IdentitySql.ExecuteAsync(session.Context, $"""
                UPDATE {IdentitySql.ConnectionGrants} SET status=@status, reauth_reason=@reason, refresh_started_at=NULL,
                    refresh_retry_after=@retry, updated_at=@now WHERE id=@id AND token_version=@version AND status='active'
                """, deadline.Token, ("status", reauth is null ? ConnectionGrantStatuses.Active : ConnectionGrantStatuses.ReauthRequired),
                ("reason", reauth), ("retry", reauth is null ? _context.Now.AddSeconds(30) : (DateTimeOffset?)null), ("now", _context.Now),
                ("id", grant.Id), ("version", grant.TokenVersion)).ConfigureAwait(false);
            if (updated == 1)
                await _audit.RefreshFailedAsync(caller.TenantId, caller.MembershipId, grant.ConnectorId, grant.Id, cause, oauth, deadline.Token, tx.GetDbTransaction()).ConfigureAwait(false);
            await tx.CommitAsync(deadline.Token).ConfigureAwait(false);
            return updated == 1;
        }, deadline.Token).ConfigureAwait(false);
    }
}
