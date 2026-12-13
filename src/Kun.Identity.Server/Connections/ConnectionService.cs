using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Kun.Identity.Server;

/// <summary>
/// 连接器代持授权（ADR-025、S1-IDP-049）的业务服务：
/// 成员连接列表、发起授权（PKCE S256 + state 哈希 + 浏览器绑定 + resource + 限流）、回调换令牌与入库（MCP 2026-07-28 <c>iss</c> 核对）、
/// 读流程结果、本人断开与管理员收回（先吊销刷新令牌再访问令牌、密钥库删除失败退回后台重试）、租户启用状态（乐观并发 + 关掉即收回 D25.12）、
/// 成员连接列表（D25.15）、成员删除连带收回与后台收回处理。
/// </summary>
internal sealed partial class ConnectionService : IDisposable
{
    private const string FlowPending = "pending", FlowProcessing = "processing", FlowCompleted = "completed", FlowFailed = "failed";

    internal static readonly TimeSpan FlowLifetime = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan ProcessingGrace = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);

    private static readonly HashSet<string> AllowedFlowErrorCodes = new(StringComparer.Ordinal)
    {
        IdentityErrors.ConnectionFlowStateInvalid.Code,
        IdentityErrors.ConnectionDenied.Code,
        IdentityErrors.ConnectionNotEnabled.Code,
        IdentityErrors.ConnectionAddressNotAllowed.Code,
        PlatformErrors.Unauthenticated.Code,
        PlatformErrors.BadGateway.Code,
        PlatformErrors.Unavailable.Code,
        PlatformErrors.GatewayTimeout.Code
    };

    private readonly IdentityAccountContext _context;
    private readonly SessionCenterService _sessions;
    private readonly ConnectorRegistry _registry;
    private readonly ConnectorMetadataService _metadata;
    private readonly ConnectionSecretVault _vault;
    private readonly ConnectionOAuthClient _oauth;
    private readonly ConnectionAudit _audit;
    private readonly ConnectionRevocationSignal _signal;

    private readonly ConcurrentDictionary<Guid, Queue<DateTimeOffset>> _beginBuckets = new();
    private readonly SemaphoreSlim _background = new(1, 1);
    private volatile bool _closed;

    /// <summary>同一会话每分钟最多发起连接的次数（契约草案第 5.4 节：缺省 10 次）。</summary>
    internal int MaxBeginsPerMinute { get; set; } = 10;

    internal ConnectionService(IdentityAccountContext context, SessionCenterService sessions, ConnectorRegistry registry, ConnectorMetadataService metadata,
        ConnectionSecretAccess? secretAccess, ConnectionRevocationSignal signal)
    {
        _context = context;
        _sessions = sessions;
        _registry = registry;
        _metadata = metadata;
        _signal = signal;
        _vault = new ConnectionSecretVault(context, secretAccess);
        _oauth = new ConnectionOAuthClient(context.Plugin.Services.GetRequiredService<ConnectorEgress>(), metadata, _vault, () => context.Now,
            context.Plugin.Services.GetRequiredService<ILoggerFactory>().CreateLogger(ConnectorEgress.LogCategory));
        _audit = new ConnectionAudit(context);
        _requests = _meter.CreateCounter<long>("kun.connections.requests");
        _refusals = _meter.CreateCounter<long>("kun.connections.refused");
        _upstreamErrors = _meter.CreateCounter<long>("kun.connections.upstream_errors");
    }

    // ---- 视图 ----

    internal sealed record ConnectorRefView(string Id, string DisplayName);
    internal sealed record MemberConnectionView(ConnectorRefView Connector, string Status, DateTimeOffset? ConnectedAt, IReadOnlyList<string>? Scopes, string? ReauthReason);
    internal sealed record ConnectionStartResult(Guid? Flow, Uri? RedirectUri, DateTimeOffset? ExpiresAt, Error? Error, TimeSpan? RetryAfter);
    internal sealed record ConnectionCallbackResult(Guid? Flow, Error? Error);
    internal sealed record ConnectionFlowView(string Status, ConnectorRefView Connector, Error? Error, string? ReturnUrl);
    internal sealed record TenantConnectorView(ConnectorRefView Connector, bool Enabled, long Revision, string Status, long ConnectedMembers);
    internal sealed record ConnectorEnabledStateView(bool Enabled, long Revision, long Revoking);
    internal sealed record GrantMemberView(Guid MembershipId, string DisplayName);
    internal sealed record AdminGrantView(Guid Id, GrantMemberView Member, string ConnectorId, string Status, DateTimeOffset ConnectedAt);
    internal sealed record AdminGrantListView(IReadOnlyList<AdminGrantView> Items, long Total);

    /// <summary>配置的回调落点；登记了连接器时启动校验已保证非空。</summary>
    internal string? LandingPath => _registry.LandingPath;

    // ---- 后台生命周期 ----

    internal async ValueTask CloseAsync()
    {
        _closed = true;
        await _background.WaitAsync().ConfigureAwait(false);
        _background.Release();
    }

    public void Dispose()
    {
        _context.ConnectionTokens.Clear();
        _meter.Dispose();
        _background.Dispose();
    }

    // ---- 成员视图（账号页与经网关共用） ----

    internal async Task<IReadOnlyList<MemberConnectionView>> ListMemberConnectionsAsync(Guid? tenantId, Guid? membershipId, CancellationToken ct)
    {
        if (tenantId is not { } tenant || membershipId is not { } member || _registry.All.Count == 0) return [];
        HashSet<string> enabled;
        Dictionary<string, ConnectionGrantRow> grants;
        using (_context.TenantScope(tenant))
        {
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            var db = session.Context;
            var enabledIds = await db.TenantConnectorSettings.AsNoTracking()
                .Where(row => row.Enabled)
                .Select(row => row.ConnectorId)
                .ToListAsync(ct).ConfigureAwait(false);
            enabled = new HashSet<string>(enabledIds, StringComparer.Ordinal);
            if (enabled.Count == 0) return [];
            var grantRows = await db.ConnectionGrants.AsNoTracking()
                .Where(row => row.MembershipId == member && row.Status != ConnectionGrantStatuses.Disconnecting)
                .ToListAsync(ct).ConfigureAwait(false);
            grants = grantRows.ToDictionary(row => row.ConnectorId, StringComparer.Ordinal);
        }

        var items = new List<MemberConnectionView>(enabled.Count);
        foreach (var connector in _registry.All)
        {
            if (!enabled.Contains(connector.Id)) continue;
            var reference = new ConnectorRefView(connector.Id, connector.DisplayName);
            if (connector.AuthMode is "none" or "static_credential")
            {
                items.Add(new MemberConnectionView(reference, "connected", null, null, null));
                continue;
            }
            if (grants.TryGetValue(connector.Id, out var grant))
            {
                if (IsRegistrationChanged(grant, connector))
                    items.Add(new MemberConnectionView(reference, ConnectionGrantStatuses.ReauthRequired, grant.ConnectedAt, grant.Scopes, ConnectionReauthReasons.RegistrationChanged));
                else if (grant.Status == ConnectionGrantStatuses.ReauthRequired)
                    items.Add(new MemberConnectionView(reference, ConnectionGrantStatuses.ReauthRequired, grant.ConnectedAt, grant.Scopes, grant.ReauthReason ?? ConnectionReauthReasons.RefreshRejected));
                else
                    items.Add(new MemberConnectionView(reference, "connected", grant.ConnectedAt, grant.Scopes, null));
            }
            else
            {
                var status = _metadata.Availability(connector.Id) == ConnectorAvailability.Unavailable ? "unavailable" : "not_connected";
                items.Add(new MemberConnectionView(reference, status, null, null, null));
            }
        }
        return items;
    }

    // ---- 发起连接 ----

    internal async Task<ConnectionStartResult> BeginConnectionAsync(SessionCenterService.SessionCaller caller, string connectorId, string? returnUrl,
        string browserSecret, Uri callbackUri, LoginContext loginContext, CancellationToken ct)
    {
        if (returnUrl is not null && !IsLocalReturnUrl(returnUrl))
            return new(null, null, null, SignInPipelineService.Field(PlatformErrors.ValueNotAllowed, "#/return_url"), null);
        if (_registry.Find(connectorId) is not { } connector)
            return new(null, null, null, new Error(PlatformErrors.NotFound), null);
        if (connector.AuthMode != "oauth_delegated")
            return new(null, null, null, new Error(PlatformErrors.InputInvalid), null);
        if (caller.TenantId is not { } tenantId || caller.MembershipId is not { } membershipId)
            return new(null, null, null, new Error(IdentityErrors.ConnectionNotEnabled), null);
        if (!await FeatureAsync(CreateOperation, caller.PersonId, tenantId, membershipId, connector.Id, ct).ConfigureAwait(false))
            return new(null, null, null, new Error(IdentityErrors.ConnectionNotEnabled), null);
        var settingRevision = await EnabledRevisionAsync(tenantId, connector.Id, ct).ConfigureAwait(false);
        if (settingRevision is null)
            return new(null, null, null, new Error(IdentityErrors.ConnectionNotEnabled), null);

        var now = _context.Now;
        if (CheckRateLimit(caller.SessionId, now) is { } wait)
            return new(null, null, null, new Error(PlatformErrors.RateLimited), wait);

        ConnectorMetadata metadata;
        try
        {
            metadata = await _metadata.GetAsync(connector, ct).ConfigureAwait(false);
        }
        catch (ErrorException error)
        {
            return new(null, null, null, error.Error, null);
        }

        var scopes = SelectScopes(connector, metadata);
        var flowId = Guid.CreateVersion7(now);
        var state = SignInPipelineService.Base64Url(RandomNumberGenerator.GetBytes(32));
        var expiresAt = now + FlowLifetime;

        using (_context.TenantScope(null))
        {
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            await IdentitySql.ExecuteAsync(session.Context, $"DELETE FROM {IdentitySql.ConnectorFlows} WHERE expires_at < @cutoff", ct, ("cutoff", now - TimeSpan.FromDays(1))).ConfigureAwait(false);
            session.Context.ConnectorFlows.Add(new ConnectorFlowRow
            {
                Id = flowId,
                Purpose = ConnectorFlowRow.ConnectionPurpose,
                StateHash = SHA256.HashData(Encoding.ASCII.GetBytes(state)),
                BrowserHash = HashBrowser(browserSecret),
                ConnectorId = connector.Id,
                TenantId = tenantId.ToString("D"),
                ClientId = connector.ClientId,
                DeviceType = "connection",
                ReturnUrl = returnUrl,
                Nonce = RegistrationStamp(connector, settingRevision.Value, caller.IdentityRevision),
                SessionId = caller.SessionId,
                PersonId = caller.PersonId,
                MembershipId = membershipId,
                ExpectedIssuer = metadata.Issuer,
                IssuerParameterSupported = metadata.IssuerParameterSupported,
                RequestedScopes = [.. scopes],
                Status = FlowPending,
                RemoteAddress = SignInPipelineService.Truncate(loginContext.RemoteAddress, 64),
                UserAgent = SignInPipelineService.Truncate(loginContext.UserAgent, 256),
                CreatedAt = now,
                ExpiresAt = expiresAt
            });
            await session.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        var verifier = PkceVerifier(browserSecret, flowId);
        var challenge = SignInPipelineService.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var query = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = connector.ClientId,
            ["redirect_uri"] = callbackUri.AbsoluteUri,
            ["state"] = state,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["resource"] = connector.Resource
        };
        if (scopes.Length > 0) query["scope"] = string.Join(' ', scopes);
        var redirectUri = new Uri(QueryHelpers.AddQueryString(metadata.AuthorizationEndpoint.AbsoluteUri, query), UriKind.Absolute);
        return new(flowId, redirectUri, expiresAt, null, null);
    }

    // ---- 回调 ----

    internal async Task<ConnectionCallbackResult> CompleteConnectionAsync(string connectorId, IReadOnlyDictionary<string, string> parameters,
        bool malformed, string? browserSecret, AccountSession? cookieSession, Uri callbackUri, CancellationToken ct)
    {
        if (_registry.Find(connectorId) is not { } connector)
            return new(null, new Error(PlatformErrors.NotFound));
        if (malformed || !parameters.TryGetValue("state", out var state) || string.IsNullOrEmpty(state) || state.Length > 256)
            return new(null, new Error(IdentityErrors.ConnectionFlowStateInvalid));

        var stateHash = SignInPipelineService.TicketHash(state);
        if (stateHash is null) return new(null, new Error(IdentityErrors.ConnectionFlowStateInvalid));
        var flow = await LoadConnectionFlowAsync(f => f.StateHash == stateHash, ct).ConfigureAwait(false);
        if (flow is null || flow.ConnectorId != connector.Id || !SameBrowser(flow, browserSecret))
            return new(null, new Error(IdentityErrors.ConnectionFlowStateInvalid));

        var now = _context.Now;
        // 重放与并发的同一回调（同一浏览器）只回到落点，不再换令牌；待处理但已过期的 state 直接回 422 不跳转。
        if (flow.Status != FlowPending) return new(flow.Id, null);
        if (flow.ExpiresAt <= now) return new(null, new Error(IdentityErrors.ConnectionFlowStateInvalid));
        // 一次性 state 已被占用，后续由服务完成。浏览器断连不撤销已发给上游的换码，也不让同一个 state 再换一次。
        using var completion = new CancellationTokenSource(ProcessingGrace + TimeSpan.FromSeconds(30));
        if (!await ClaimConnectionFlowAsync(flow.Id, now, completion.Token).ConfigureAwait(false))
        {
            // 抢占失败：要么并发的同一回调已抢先处理（回到落点），要么恰好在抢占瞬间过期（回 422）。
            var reloaded = await LoadConnectionFlowAsync(f => f.Id == flow.Id, ct).ConfigureAwait(false);
            if (reloaded is { Status: FlowPending } && reloaded.ExpiresAt <= _context.Now)
                return new(null, new Error(IdentityErrors.ConnectionFlowStateInvalid));
            return new(flow.Id, null);
        }

        try
        {
            return await CompleteClaimedAsync(connector, flow, parameters, browserSecret!, cookieSession, callbackUri, completion.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await FailFlowAsync(flow.Id, error is OperationCanceledException ? PlatformErrors.GatewayTimeout : PlatformErrors.Unavailable, cleanup.Token).ConfigureAwait(false);
            return new(flow.Id, null);
        }
    }

    private async Task<ConnectionCallbackResult> CompleteClaimedAsync(ConnectorRegistration connector, ConnectorFlowRow flow, IReadOnlyDictionary<string, string> parameters,
        string browserSecret, AccountSession? cookieSession, Uri callbackUri, CancellationToken ct)
    {
        // 1. 照 MCP 2026-07-28 的表核对 iss，先于 error 检查；不匹配时一概不看 error。
        var hasIss = parameters.TryGetValue("iss", out var iss);
        if (hasIss && !string.Equals(iss, flow.ExpectedIssuer, StringComparison.Ordinal) ||
            !hasIss && flow.IssuerParameterSupported)
        {
            await FailFlowAsync(flow.Id, IdentityErrors.ConnectionFlowStateInvalid, ct).ConfigureAwait(false);
            return new(flow.Id, null);
        }

        // 2. 对方带 error：流程失败 CONNECTION_DENIED，不存 error_description / error_uri。
        if (parameters.ContainsKey("error"))
        {
            await FailFlowAsync(flow.Id, IdentityErrors.ConnectionDenied, ct).ConfigureAwait(false);
            return new(flow.Id, null);
        }

        // 3. 授权码存在且合规。
        if (!parameters.TryGetValue("code", out var code) || string.IsNullOrEmpty(code) || code.Length > 4096 || code.Any(char.IsControl))
        {
            await FailFlowAsync(flow.Id, PlatformErrors.BadGateway, ct).ConfigureAwait(false);
            return new(flow.Id, null);
        }

        // 4. 换令牌前复核账号会话、成员状态与本租户启用状态。
        if (!Guid.TryParseExact(flow.TenantId, "D", out var tenantId) || flow.PersonId is not { } personId || flow.MembershipId is not { } membershipId || flow.SessionId is not { } sessionId ||
            cookieSession is null || cookieSession.SessionId != sessionId || cookieSession.PersonId != personId || cookieSession.TenantId != tenantId || cookieSession.MembershipId != membershipId)
        {
            await FailFlowAsync(flow.Id, PlatformErrors.Unauthenticated, ct).ConfigureAwait(false);
            return new(flow.Id, null);
        }
        var caller = await _sessions.ResolveCallerAsync(cookieSession, ct).ConfigureAwait(false);
        if (caller is null || caller.TenantId != tenantId || caller.MembershipId != membershipId)
        {
            await FailFlowAsync(flow.Id, PlatformErrors.Unauthenticated, ct).ConfigureAwait(false);
            return new(flow.Id, null);
        }
        var settingRevision = await EnabledRevisionAsync(tenantId, connector.Id, ct).ConfigureAwait(false);
        if (settingRevision is null || flow.Nonce != RegistrationStamp(connector, settingRevision.Value, caller.IdentityRevision))
        {
            await FailFlowAsync(flow.Id, IdentityErrors.ConnectionNotEnabled, ct).ConfigureAwait(false);
            return new(flow.Id, null);
        }

        // 5. 取核对过的元数据并换令牌。
        ConnectorMetadata metadata;
        try
        {
            metadata = await _metadata.GetAsync(connector, ct).ConfigureAwait(false);
        }
        catch (ErrorException error)
        {
            await FailFlowAsync(flow.Id, error.Error.Code == IdentityErrors.ConnectionAddressNotAllowed ? IdentityErrors.ConnectionAddressNotAllowed : PlatformErrors.BadGateway, ct).ConfigureAwait(false);
            return new(flow.Id, null);
        }
        if (!string.Equals(metadata.Issuer, flow.ExpectedIssuer, StringComparison.Ordinal))
        {
            await FailFlowAsync(flow.Id, IdentityErrors.ConnectionFlowStateInvalid, ct).ConfigureAwait(false);
            return new(flow.Id, null);
        }

        if (!await FeatureAsync(CreateOperation, personId, tenantId, membershipId, connector.Id, ct).ConfigureAwait(false))
        {
            await FailFlowAsync(flow.Id, IdentityErrors.ConnectionNotEnabled, ct).ConfigureAwait(false);
            return new(flow.Id, null);
        }
        ConnectionTokenExchange exchanged;
        try
        {
            exchanged = await _oauth.ExchangeCodeAsync(connector, metadata, code, PkceVerifier(browserSecret!, flow.Id), callbackUri, flow.RequestedScopes, ct).ConfigureAwait(false);
        }
        catch (ErrorException error)
        {
            var failureCode = error.Error.Code == IdentityErrors.ConnectionAddressNotAllowed ? IdentityErrors.ConnectionAddressNotAllowed
                : error.Error.Code == PlatformErrors.Unavailable ? PlatformErrors.Unavailable
                : PlatformErrors.BadGateway;
            await FailFlowAsync(flow.Id, failureCode, ct).ConfigureAwait(false);
            return new(flow.Id, null);
        }

        return await StoreAuthorizationAsync(flow, cookieSession with { IdentityRevision = caller.IdentityRevision }, tenantId, membershipId, connector, exchanged, ct).ConfigureAwait(false);
    }

    // ---- 读流程结果 ----

    internal async Task<ConnectionFlowView?> GetConnectionFlowAsync(Guid flowId, SessionCenterService.SessionCaller caller, string? browserSecret, CancellationToken ct)
    {
        var flow = await LoadConnectionFlowAsync(f => f.Id == flowId, ct).ConfigureAwait(false);
        if (flow is null || !SameBrowser(flow, browserSecret) || flow.PersonId != caller.PersonId || flow.MembershipId != caller.MembershipId || flow.TenantId != caller.TenantId?.ToString("D"))
            return null;

        var now = _context.Now;
        if (flow.Status == FlowPending && flow.ExpiresAt <= now || flow.Status == FlowProcessing && (flow.CallbackAt ?? flow.ExpiresAt) + ProcessingGrace <= now)
        {
            var errorCode = flow.Status == FlowPending ? IdentityErrors.ConnectionFlowStateInvalid : PlatformErrors.GatewayTimeout;
            await UpdateFlowStatusAsync(flow.Id, flow.Status, FlowFailed, errorCode, ct).ConfigureAwait(false);
            flow = await LoadConnectionFlowAsync(f => f.Id == flowId, ct).ConfigureAwait(false) ?? flow;
        }

        var status = flow.Status switch
        {
            FlowCompleted => "completed",
            FlowFailed => "failed",
            _ => "pending"
        };
        var connector = _registry.Find(flow.ConnectorId);
        var connectorRef = new ConnectorRefView(flow.ConnectorId, connector?.DisplayName ?? flow.ConnectorId);
        Error? error = null;
        if (status == "failed")
        {
            var catalog = _context.Plugin.Services.GetService<ErrorCatalog>();
            var code = flow.ErrorCode is { } raw && AllowedFlowErrorCodes.Contains(raw) && catalog is not null && catalog.TryGet(raw, out var registered)
                ? registered : PlatformErrors.BadGateway;
            error = new Error(code);
        }
        return new ConnectionFlowView(status, connectorRef, error, flow.ReturnUrl);
    }

    // ---- 本人断开与管理员收回 ----

    internal async Task<string> DisconnectAsync(SessionCenterService.SessionCaller caller, string connectorId, CancellationToken ct)
    {
        if (caller.TenantId is not { } tenantId || caller.MembershipId is not { } membershipId)
            throw IdentityAccountContext.Error(PlatformErrors.NotFound);
        var now = _context.Now;
        Guid grantId;
        using (_context.TenantScope(tenantId))
        {
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            var db = session.Context;
            await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await IdentitySql.LockAsync(db, $"conn:{tenantId:D}:{membershipId:D}:{connectorId}", ct).ConfigureAwait(false);
            var candidates = await IdentitySql.QueryAsync(db, $"""
                SELECT id FROM {IdentitySql.ConnectionGrants}
                WHERE membership_id = @member AND person_id = @person AND connector_id = @connector
                  AND (status <> '{ConnectionGrantStatuses.Disconnecting}' OR revoke_reason = '{ConnectionRevokeReasons.Self}')
                ORDER BY (status = '{ConnectionGrantStatuses.Disconnecting}'), connected_at DESC LIMIT 1 FOR UPDATE
                """, reader => reader.GetGuid(0), ct, ("member", membershipId), ("person", caller.PersonId), ("connector", connectorId)).ConfigureAwait(false);
            if (candidates.Count == 0) throw IdentityAccountContext.Error(PlatformErrors.NotFound);
            grantId = candidates.Single();
            var grant = await db.ConnectionGrants.SingleAsync(row => row.Id == grantId, ct).ConfigureAwait(false);
            if (grant.Status != ConnectionGrantStatuses.Disconnecting)
            {
                grant.Status = ConnectionGrantStatuses.Disconnecting;
                grant.RevokeReason = ConnectionRevokeReasons.Self;
                grant.RevokedBy = "user:" + caller.PersonId.ToString("D");
                grant.UpdatedAt = now;
                await session.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            await EnqueueRevocationAsync(db, grantId, tenantId, now, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        _context.ConnectionTokens.Forget(tenantId, grant: grantId);
        return await FinishRevocationAsync(tenantId, grantId, "ui", throwOnSecretDeleteFailure: true, ct).ConfigureAwait(false);
    }

    internal async Task<string> RevokeGrantAsync(Guid tenantId, Guid adminPersonId, Guid grantId, CancellationToken ct)
    {
        var now = _context.Now;
        using (_context.TenantScope(tenantId))
        {
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            var db = session.Context;
            await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var locked = await IdentitySql.QueryAsync(db, $"SELECT id FROM {IdentitySql.ConnectionGrants} WHERE id = @id FOR UPDATE",
                r => r.GetGuid(0), ct, ("id", grantId)).ConfigureAwait(false);
            if (locked.Count == 0) throw IdentityAccountContext.Error(PlatformErrors.NotFound);
            var grant = await db.ConnectionGrants.SingleAsync(row => row.Id == grantId, ct).ConfigureAwait(false);
            if (grant.RevokeReason == ConnectionRevokeReasons.AuthorizationAborted) throw IdentityAccountContext.Error(PlatformErrors.NotFound);
            if (grant.Status != ConnectionGrantStatuses.Disconnecting)
            {
                grant.Status = ConnectionGrantStatuses.Disconnecting;
                grant.RevokeReason = ConnectionRevokeReasons.Admin;
                grant.RevokedBy = "user:" + adminPersonId.ToString("D");
                grant.UpdatedAt = now;
                await session.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            await EnqueueRevocationAsync(db, grantId, tenantId, now, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        _context.ConnectionTokens.Forget(tenantId, grant: grantId);
        return await FinishRevocationAsync(tenantId, grantId, "api", throwOnSecretDeleteFailure: true, ct).ConfigureAwait(false);
    }

    // ---- 管理接口：租户启用状态与成员连接列表 ----

    internal async Task<IReadOnlyList<TenantConnectorView>> ListTenantConnectorsAsync(Guid tenantId, CancellationToken ct)
    {
        if (_registry.All.Count == 0) return [];
        Dictionary<string, TenantConnectorSettingRow> settings;
        Dictionary<string, long> counts;
        using (_context.TenantScope(tenantId))
        {
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            var db = session.Context;
            settings = (await db.TenantConnectorSettings.AsNoTracking().ToListAsync(ct).ConfigureAwait(false))
                .ToDictionary(row => row.ConnectorId, StringComparer.Ordinal);
            var grouped = await db.ConnectionGrants.AsNoTracking()
                .Where(row => row.Status != ConnectionGrantStatuses.Disconnecting)
                .GroupBy(row => row.ConnectorId)
                .Select(group => new { ConnectorId = group.Key, Count = group.LongCount() })
                .ToListAsync(ct).ConfigureAwait(false);
            counts = grouped.ToDictionary(item => item.ConnectorId, item => item.Count, StringComparer.Ordinal);
        }

        var items = new List<TenantConnectorView>(_registry.All.Count);
        foreach (var connector in _registry.All)
        {
            settings.TryGetValue(connector.Id, out var setting);
            var status = _metadata.Availability(connector.Id) == ConnectorAvailability.Unavailable ? "unavailable" : "available";
            items.Add(new TenantConnectorView(
                new ConnectorRefView(connector.Id, connector.DisplayName),
                setting?.Enabled ?? false,
                setting?.Revision ?? 0,
                status,
                counts.GetValueOrDefault(connector.Id)));
        }
        return items;
    }

    internal Task<ConnectorEnabledStateView> SetTenantConnectorEnabledAsync(Guid tenantId, Guid adminPersonId, string connectorId, bool enabled, long expectedRevision, CancellationToken ct) =>
        RetrySerializationAsync(() => SetTenantConnectorEnabledOnceAsync(tenantId, adminPersonId, connectorId, enabled, expectedRevision, ct), ct);

    private async Task<ConnectorEnabledStateView> SetTenantConnectorEnabledOnceAsync(Guid tenantId, Guid adminPersonId, string connectorId, bool enabled, long expectedRevision, CancellationToken ct)
    {
        if (_registry.Find(connectorId) is null) throw IdentityAccountContext.Error(PlatformErrors.NotFound);
        if (expectedRevision < 0)
            throw new ErrorException(new Error(PlatformErrors.InputInvalid) { Errors = [new FieldError(PlatformErrors.OutOfRange, "#/expected_revision")] });

        var now = _context.Now;
        long revisionBefore, revisionAfter, revoking = 0;
        using (_context.TenantScope(tenantId))
        {
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            var db = session.Context;
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);
            await IdentitySql.LockAsync(db, $"conn-setting:{tenantId:D}:{connectorId}", ct).ConfigureAwait(false);
            var row = await db.TenantConnectorSettings.SingleOrDefaultAsync(item => item.ConnectorId == connectorId, ct).ConfigureAwait(false);
            var currentEnabled = row?.Enabled ?? false;
            revisionBefore = row?.Revision ?? 0;
            if (revisionBefore != expectedRevision) throw IdentityAccountContext.Error(PlatformErrors.Conflict);

            if (currentEnabled == enabled)
            {
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return new ConnectorEnabledStateView(currentEnabled, revisionBefore, 0);
            }

            revisionAfter = revisionBefore + 1;
            if (row is null)
            {
                db.TenantConnectorSettings.Add(new TenantConnectorSettingRow
                {
                    Id = Guid.CreateVersion7(now),
                    ConnectorId = connectorId,
                    Enabled = enabled,
                    Revision = revisionAfter,
                    UpdatedAt = now,
                    UpdatedBy = adminPersonId.ToString("D")
                });
            }
            else
            {
                row.Enabled = enabled;
                row.Revision = revisionAfter;
                row.UpdatedAt = now;
                row.UpdatedBy = adminPersonId.ToString("D");
            }
            await session.SaveChangesAsync(ct).ConfigureAwait(false);

            // D25.12：关掉的同一个事务里，本租户成员在这个连接器上的连接全部置为 disconnecting 并排入后台收回队列。
            if (!enabled)
            {
                var ids = await IdentitySql.QueryAsync(db, $"""
                    UPDATE {IdentitySql.ConnectionGrants}
                    SET status = '{ConnectionGrantStatuses.Disconnecting}',
                        revoke_reason = '{ConnectionRevokeReasons.TenantDisabled}',
                        revoked_by = 'service:{ConnectionAudit.ServiceActor}',
                        updated_at = @now
                    WHERE connector_id = @connector AND status <> '{ConnectionGrantStatuses.Disconnecting}'
                    RETURNING id
                    """, r => r.GetGuid(0), ct, ("now", now), ("connector", connectorId)).ConfigureAwait(false);
                foreach (var id in ids) await EnqueueRevocationAsync(db, id, tenantId, now, ct).ConfigureAwait(false);
                revoking = ids.Count;
            }
            await _audit.EnableChangedAsync(tenantId, adminPersonId, connectorId, enabled, revisionBefore, revisionAfter, revoking, ct, transaction.GetDbTransaction()).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        if (!enabled) _context.ConnectionTokens.Forget(tenantId, connector: connectorId);
        if (revoking > 0) _signal.Notify();
        return new ConnectorEnabledStateView(enabled, revisionAfter, revoking);
    }

    internal async Task<AdminGrantListView> ListTenantGrantsAsync(Guid tenantId, string? connectorFilter, int limit, int offset, CancellationToken ct)
    {
        if (connectorFilter is not null && !ConnectorRegistry.IsValidId(connectorFilter))
            throw new ErrorException(SignInPipelineService.Field(PlatformErrors.ValueNotAllowed, "#/connector"));
        if (limit is < 1 or > 200)
            throw new ErrorException(SignInPipelineService.Field(PlatformErrors.OutOfRange, "#/limit"));
        if (offset < 0)
            throw new ErrorException(SignInPipelineService.Field(PlatformErrors.OutOfRange, "#/offset"));

        using (_context.TenantScope(tenantId))
        {
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            var db = session.Context;
            var query = from grant in db.ConnectionGrants.AsNoTracking()
                        join member in db.Memberships.AsNoTracking() on grant.MembershipId equals member.Id
                        where grant.RevokeReason != ConnectionRevokeReasons.AuthorizationAborted && (connectorFilter == null || grant.ConnectorId == connectorFilter)
                        select new { grant, member.DisplayName };
            var total = await query.LongCountAsync(ct).ConfigureAwait(false);
            var page = await query
                .OrderByDescending(row => row.grant.ConnectedAt)
                .ThenByDescending(row => row.grant.Id)
                .Skip(offset)
                .Take(limit)
                .ToListAsync(ct).ConfigureAwait(false);

            var items = new List<AdminGrantView>(page.Count);
            foreach (var row in page)
            {
                var grant = row.grant;
                var connector = _registry.Find(grant.ConnectorId);
                var status = grant.Status == ConnectionGrantStatuses.Disconnecting ? ConnectionGrantStatuses.Disconnecting
                    : grant.Status == ConnectionGrantStatuses.ReauthRequired || (connector is not null && IsRegistrationChanged(grant, connector)) ? ConnectionGrantStatuses.ReauthRequired
                    : "connected";
                items.Add(new AdminGrantView(grant.Id, new GrantMemberView(grant.MembershipId, row.DisplayName), grant.ConnectorId, status, grant.ConnectedAt));
            }
            return new AdminGrantListView(items, total);
        }
    }

    // ---- 成员从目录删除时的连带收回（同事务调用） ----

    internal static async Task<int> MarkMemberGrantsDisconnectingAsync(IdentityDbContext db, Guid tenantId, Guid membershipId, DateTimeOffset now, CancellationToken ct)
    {
        var ids = await IdentitySql.QueryAsync(db, $"""
            UPDATE {IdentitySql.ConnectionGrants}
            SET status = '{ConnectionGrantStatuses.Disconnecting}',
                revoke_reason = '{ConnectionRevokeReasons.MemberRemoved}',
                revoked_by = 'service:{ConnectionAudit.ServiceActor}',
                updated_at = @now
            WHERE membership_id = @member AND status <> '{ConnectionGrantStatuses.Disconnecting}'
            RETURNING id
            """, r => r.GetGuid(0), ct, ("now", now), ("member", membershipId)).ConfigureAwait(false);
        foreach (var id in ids) await EnqueueRevocationAsync(db, id, tenantId, now, ct).ConfigureAwait(false);
        return ids.Count;
    }

    // ---- 后台收回队列处理 ----

    private sealed record PendingRevocationItem(Guid GrantId, Guid TenantId, int Attempts);

    internal async Task<int> ProcessPendingRevocationsAsync(int batchSize, CancellationToken ct)
    {
        if (_closed) return 0;
        await _background.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_closed) return 0;
            _context.ConnectionTokens.Prune(_context.Now);
            await PruneUsageAsync(ct).ConfigureAwait(false);
            var now = _context.Now;
            var lease = now + TimeSpan.FromMinutes(2);
            List<PendingRevocationItem> claimed;
            using (_context.TenantScope(null))
            {
                await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
                await IdentitySql.ExecuteAsync(session.Context, $"DELETE FROM {IdentitySql.ConnectionRevocations} WHERE completed_at < @cutoff", ct, ("cutoff", now.AddDays(-1))).ConfigureAwait(false);
                claimed = await IdentitySql.QueryAsync(session.Context, $"""
                    UPDATE {IdentitySql.ConnectionRevocations}
                    SET next_attempt_at = @lease, attempts = attempts + 1
                    WHERE grant_id IN (
                        SELECT grant_id FROM {IdentitySql.ConnectionRevocations}
                        WHERE completed_at IS NULL AND next_attempt_at <= @now
                        ORDER BY next_attempt_at, created_at
                        LIMIT @batch
                        FOR UPDATE SKIP LOCKED
                    )
                    RETURNING grant_id, owner_tenant_id, attempts
                    """, r => new PendingRevocationItem(r.GetGuid(0), r.GetGuid(1), r.GetInt32(2)),
                    ct, ("lease", lease), ("now", now), ("batch", batchSize)).ConfigureAwait(false);
            }

            var processed = 0;
            foreach (var item in claimed)
            {
                if (_closed || ct.IsCancellationRequested) break;
                try
                {
                    await FinishRevocationAsync(item.TenantId, item.GrantId, "job", throwOnSecretDeleteFailure: true, ct).ConfigureAwait(false);
                    processed++;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    var backoffSeconds = Math.Min(60, 1 << Math.Min(item.Attempts, 6));
                    await DeferRevocationAsync(item.GrantId, _context.Now.AddSeconds(backoffSeconds), ct).ConfigureAwait(false);
                    RevocationRetryScheduled(_context.Logger, error.GetType().Name, item.Attempts);
                }
            }
            return processed;
        }
        finally { _background.Release(); }
    }

    // ---- 网关调用方复核 ----

    internal sealed record GatewayMember(Guid PersonId, Guid TenantId, Guid MembershipId, Guid? SessionId, long? Revision);

    /// <summary>核对网关换签主体对应的数据库实时状态（成员在任、自然人启用、租户可用、会话与身份修订未过期）。</summary>
    internal async Task<GatewayMember?> ResolveGatewayMemberAsync(Guid personId, Guid tenantId, Guid? membershipId, Guid? sessionId, long? identityRevision, CancellationToken ct)
    {
        if (sessionId is { } sid)
        {
            var validation = await _sessions.ValidateAsync(sid, personId, membershipId, ct).ConfigureAwait(false);
            if (validation is null || validation.TenantId != tenantId || validation.MembershipId is not { } validMember) return null;
            if (identityRevision is { } rev && validation.IdentityRevision > rev) return null;
            return new GatewayMember(personId, tenantId, validMember, sessionId, identityRevision);
        }
        var tenant = await _context.Directory.GetByIdAsync(tenantId, ct).ConfigureAwait(false);
        if (tenant is null || tenant.Status is not (Kun.Tenancy.TenantStatus.Active or Kun.Tenancy.TenantStatus.Trial)) return null;
        long personRevision;
        using (_context.TenantScope(null))
        {
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            var person = await session.Context.Persons.AsNoTracking()
                .Where(row => row.Id == personId && row.Status == AccountStatuses.Active)
                .Select(row => new { row.IdentityRevision })
                .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (person is null) return null;
            personRevision = person.IdentityRevision;
        }
        using (_context.TenantScope(tenantId))
        {
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            var member = await session.Context.Memberships.AsNoTracking()
                .Where(row => row.PersonId == personId && (membershipId == null || row.Id == membershipId.Value) &&
                    row.Status == AccountStatuses.Active && !row.DirectoryDeleted)
                .Select(row => new { row.Id, row.IdentityRevision })
                .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (member is null) return null;
            if (identityRevision is { } rev && personRevision + member.IdentityRevision > rev) return null;
            return new GatewayMember(personId, tenantId, member.Id, sessionId, identityRevision);
        }
    }

    internal async Task<bool> IsGatewayPlatformUserActiveAsync(Guid personId, Guid? sessionId, long? identityRevision, CancellationToken ct)
    {
        if (sessionId is { } sid)
        {
            var validation = await _sessions.ValidateAsync(sid, personId, null, ct).ConfigureAwait(false);
            if (validation is null || validation.TenantId is not null) return false;
            if (identityRevision is { } rev && validation.IdentityRevision > rev) return false;
            return true;
        }
        using (_context.TenantScope(null))
        {
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            var person = await session.Context.Persons.AsNoTracking()
                .Where(row => row.Id == personId && row.Status == AccountStatuses.Active && row.PlatformAccess)
                .Select(row => new { row.IdentityRevision })
                .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            return person is not null && (identityRevision is null || person.IdentityRevision <= identityRevision.Value);
        }
    }

    // ---- 核心收回步骤 ----

    private async Task<string> FinishRevocationAsync(Guid tenantId, Guid grantId, string channel, bool throwOnSecretDeleteFailure, CancellationToken ct)
    {
        using var scope = _context.TenantScope(tenantId);
        await using var lease = await _context.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await lease.Context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await IdentitySql.LockAsync(lease.Context, $"conn-finish:{grantId:D}", ct).ConfigureAwait(false);
        var result = await FinishRevocationUnderLeaseAsync(tenantId, grantId, channel, throwOnSecretDeleteFailure, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }

    private async Task<string> FinishRevocationUnderLeaseAsync(Guid tenantId, Guid grantId, string channel, bool throwOnSecretDeleteFailure, CancellationToken ct, ConnectionTokenBundle? issued = null)
    {
        ConnectionGrantRow? grant;
        using (_context.TenantScope(tenantId))
        {
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            grant = await session.Context.ConnectionGrants.AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == grantId && row.Status == ConnectionGrantStatuses.Disconnecting, ct)
                .ConfigureAwait(false);
        }
        if (grant is null)
        {
            using var scope = _context.TenantScope(tenantId);
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            return await session.Context.ConnectionRevocations.AsNoTracking()
                .Where(row => row.GrantId == grantId && row.OwnerTenantId == tenantId && row.CompletedAt != null)
                .Select(row => row.UpstreamResult).SingleOrDefaultAsync(ct).ConfigureAwait(false) ?? UpstreamRevocationResults.Failed;
        }

        // 1. 若尚未记录上游吊销结果，先取令牌并到对方吊销（刷新令牌优先，再访问令牌），再持久化结果以免重试重复打对方。
        var tokenRef = ConnectionSecretVault.BuildTokenRef(tenantId, grant.ConnectorId, grant.MembershipId, grant.Id);
        var referenceMatches = string.Equals(tokenRef, grant.TokenRef, StringComparison.Ordinal);
        var upstreamResult = grant.UpstreamRevocation;
        if (upstreamResult is null)
        {
            var connector = _registry.Find(grant.ConnectorId);
            if (!referenceMatches || connector is null || IsRegistrationChanged(grant, connector))
            {
                upstreamResult = UpstreamRevocationResults.Failed;
            }
            else
            {
                var tokens = issued ?? await _vault.ResolveTokensAsync(tenantId, tokenRef, ct).ConfigureAwait(false);
                upstreamResult = await _oauth.RevokeUpstreamAsync(connector, tokens, ct).ConfigureAwait(false);
            }
            using (_context.TenantScope(tenantId))
            {
                await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
                await IdentitySql.ExecuteAsync(session.Context, $"""
                    UPDATE {IdentitySql.ConnectionGrants} SET upstream_revocation = @res, updated_at = @now
                    WHERE id = @id AND status = '{ConnectionGrantStatuses.Disconnecting}' AND upstream_revocation IS NULL
                    """, ct, ("res", upstreamResult), ("now", _context.Now), ("id", grantId)).ConfigureAwait(false);
            }
        }

        // 2. 删除密钥库中的令牌；删不掉则停在 disconnecting 并交给后台重试（同步接口返回 503 UNAVAILABLE）。
        try
        {
            await _vault.DeleteTokensAsync(tenantId, tokenRef, ct).ConfigureAwait(false);
        }
        catch (ErrorException)
        {
            await DeferRevocationAsync(grantId, _context.Now.AddSeconds(2), ct).ConfigureAwait(false);
            _signal.Notify();
            if (throwOnSecretDeleteFailure) throw;
            return upstreamResult;
        }

        return await RetrySerializationAsync(() => CompleteRevocationAsync(tenantId, grant, upstreamResult, channel, ct), ct).ConfigureAwait(false);
    }

    private async Task<string> CompleteRevocationAsync(Guid tenantId, ConnectionGrantRow grant, string upstreamResult, string channel, CancellationToken ct)
    {
        var grantId = grant.Id;
        _context.ConnectionTokens.Forget(tenantId, grant: grantId);
        using (_context.TenantScope(tenantId))
        {
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            var db = session.Context;
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);
            var removed = await IdentitySql.ExecuteAsync(db, $"""
                DELETE FROM {IdentitySql.ConnectionGrants} WHERE id = @id AND status = '{ConnectionGrantStatuses.Disconnecting}'
                """, ct, ("id", grantId)).ConfigureAwait(false);
            if (removed == 1)
            {
                await WriteDeletionAuditAsync(tenantId, grant, upstreamResult, channel, transaction.GetDbTransaction(), ct).ConfigureAwait(false);
                await IdentitySql.ExecuteAsync(db, $"UPDATE {IdentitySql.ConnectionRevocations} SET completed_at = @now, upstream_result = @result WHERE grant_id = @id AND owner_tenant_id = @tenant",
                    ct, ("id", grantId), ("tenant", tenantId), ("now", _context.Now), ("result", upstreamResult)).ConfigureAwait(false);
            }
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return upstreamResult;
        }

    }

    private async Task WriteDeletionAuditAsync(Guid tenantId, ConnectionGrantRow grant, string upstreamResult, string channel, DbTransaction transaction, CancellationToken ct)
    {
        var reason = grant.RevokeReason ?? ConnectionRevokeReasons.Admin;
        if (reason is ConnectionRevokeReasons.Reconnected or ConnectionRevokeReasons.AuthorizationAborted) return;
        if (reason == ConnectionRevokeReasons.Self)
        {
            await _audit.DisconnectAsync(tenantId, grant.PersonId, grant.MembershipId, grant.ConnectorId, grant.Id, upstreamResult, ct, transaction).ConfigureAwait(false);
            return;
        }
        var (actorType, actorId) = ParseActor(grant.RevokedBy);
        var auditChannel = reason == ConnectionRevokeReasons.Admin ? "api" : channel;
        await _audit.RevokeAsync(tenantId, actorType, actorId, grant.MembershipId, grant.ConnectorId, grant.Id, reason, upstreamResult, auditChannel, ct, transaction).ConfigureAwait(false);
    }

    // ---- 内部辅助 ----

    private static bool IsRegistrationChanged(ConnectionGrantRow grant, ConnectorRegistration connector) =>
        !string.Equals(grant.Issuer, connector.Issuer, StringComparison.Ordinal) ||
        !string.Equals(grant.Resource, connector.Resource, StringComparison.Ordinal) ||
        !string.Equals(grant.ClientId, connector.ClientId, StringComparison.Ordinal);

    private static ImmutableArray<string> SelectScopes(ConnectorRegistration connector, ConnectorMetadata metadata)
    {
        var baseScopes = !connector.Scopes.IsDefaultOrEmpty ? connector.Scopes : metadata.ResourceScopes;
        if (!metadata.OfflineAccessSupported || baseScopes.Contains("offline_access", StringComparer.Ordinal)) return baseScopes;
        return baseScopes.Add("offline_access");
    }

    private static string RegistrationStamp(ConnectorRegistration entry, long revision, long identityRevision) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', entry.Id, entry.Resource, entry.Issuer, entry.ClientId,
            entry.TokenEndpointAuthMethod, entry.ClientSecretRef, revision.ToString(CultureInfo.InvariantCulture), identityRevision.ToString(CultureInfo.InvariantCulture)))));

    private async Task<long?> EnabledRevisionAsync(Guid tenantId, string connectorId, CancellationToken ct)
    {
        using var scope = _context.TenantScope(tenantId);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        return await session.Context.TenantConnectorSettings.AsNoTracking().Where(row => row.ConnectorId == connectorId && row.Enabled)
            .Select(row => (long?)row.Revision).SingleOrDefaultAsync(ct).ConfigureAwait(false);
    }

    private TimeSpan? CheckRateLimit(Guid sessionId, DateTimeOffset now)
    {
        var limit = Math.Max(1, MaxBeginsPerMinute);
        var cutoff = now - RateLimitWindow;
        var queue = _beginBuckets.GetOrAdd(sessionId, _ => new Queue<DateTimeOffset>());
        lock (queue)
        {
            while (queue.Count > 0 && queue.Peek() <= cutoff) queue.Dequeue();
            if (queue.Count >= limit)
            {
                var remaining = queue.Peek() + RateLimitWindow - now;
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.FromSeconds(1);
            }
            queue.Enqueue(now);
        }
        if (_beginBuckets.Count > 4096) PruneRateLimitBuckets(cutoff);
        return null;
    }

    private void PruneRateLimitBuckets(DateTimeOffset cutoff)
    {
        foreach (var (key, queue) in _beginBuckets)
        {
            bool empty;
            lock (queue)
            {
                while (queue.Count > 0 && queue.Peek() <= cutoff) queue.Dequeue();
                empty = queue.Count == 0;
            }
            if (empty) _beginBuckets.TryRemove(key, out _);
        }
    }

    private async Task<ConnectorFlowRow?> LoadConnectionFlowAsync(System.Linq.Expressions.Expression<Func<ConnectorFlowRow, bool>> where, CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        return await session.Context.ConnectorFlows.AsNoTracking()
            .Where(f => f.Purpose == ConnectorFlowRow.ConnectionPurpose)
            .SingleOrDefaultAsync(where, ct).ConfigureAwait(false);
    }

    private async Task<bool> ClaimConnectionFlowAsync(Guid flowId, DateTimeOffset now, CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        return await IdentitySql.ExecuteAsync(session.Context, $"""
            UPDATE {IdentitySql.ConnectorFlows}
            SET status = '{FlowProcessing}', callback_at = @now
            WHERE id = @id AND purpose = '{ConnectorFlowRow.ConnectionPurpose}' AND status = '{FlowPending}' AND expires_at > @now
            """, ct, ("id", flowId), ("now", now)).ConfigureAwait(false) == 1;
    }

    private Task<bool> FailFlowAsync(Guid flowId, ErrorCode code, CancellationToken ct) =>
        UpdateFlowStatusAsync(flowId, FlowProcessing, FlowFailed, code, ct);

    private async Task<bool> UpdateFlowStatusAsync(Guid flowId, string from, string to, ErrorCode? error, CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await session.Context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await IdentitySql.LockAsync(session.Context, $"conn-flow:{flowId:D}", ct).ConfigureAwait(false);
        var changed = await IdentitySql.ExecuteAsync(session.Context, $"""
            UPDATE {IdentitySql.ConnectorFlows}
            SET status = @to, error_code = @error, error_detail = NULL, completed_at = @now
            WHERE id = @id AND purpose = '{ConnectorFlowRow.ConnectionPurpose}' AND status = @from
            """, ct, ("to", to), ("error", error?.Code), ("now", _context.Now), ("id", flowId), ("from", from)).ConfigureAwait(false) == 1;
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return changed;
    }

    private static Task<int> EnqueueRevocationAsync(IdentityDbContext db, Guid grantId, Guid tenantId, DateTimeOffset now, CancellationToken ct) =>
        IdentitySql.ExecuteAsync(db, $"""
            INSERT INTO {IdentitySql.ConnectionRevocations} (grant_id, owner_tenant_id, created_at, next_attempt_at, attempts)
            VALUES (@id, @tenant, @now, @now, 0)
            ON CONFLICT (grant_id) DO UPDATE SET next_attempt_at = LEAST({IdentitySql.ConnectionRevocations}.next_attempt_at, @now)
            """, ct, ("id", grantId), ("tenant", tenantId), ("now", now));

    private async Task DeferRevocationAsync(Guid grantId, DateTimeOffset nextAttempt, CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        await IdentitySql.ExecuteAsync(session.Context, $"""
            UPDATE {IdentitySql.ConnectionRevocations} SET next_attempt_at = @next WHERE grant_id = @id AND completed_at IS NULL
            """, ct, ("next", nextAttempt), ("id", grantId)).ConfigureAwait(false);
    }

    private static async Task<T> RetrySerializationAsync<T>(Func<Task<T>> run, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await run().ConfigureAwait(false); }
            catch (Exception error) when (attempt < 4 && (error is PostgresException pg ? pg : error.InnerException as PostgresException)?.SqlState
                is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10 * (attempt + 1)), ct).ConfigureAwait(false);
            }
        }
    }

    private static (string ActorType, string ActorId) ParseActor(string? revokedBy)
    {
        if (revokedBy is not null && revokedBy.StartsWith("user:", StringComparison.Ordinal) && revokedBy.Length > 5)
            return ("user", revokedBy[5..]);
        if (revokedBy is not null && revokedBy.StartsWith("service:", StringComparison.Ordinal) && revokedBy.Length > 8)
            return ("service", revokedBy[8..]);
        return ("service", ConnectionAudit.ServiceActor);
    }

    private static bool IsLocalReturnUrl(string value) =>
        value.Length is > 0 and <= 2048 && value[0] == '/' && !value.StartsWith("//", StringComparison.Ordinal) && !value.StartsWith("/\\", StringComparison.Ordinal) &&
        !value.Contains('\\', StringComparison.Ordinal) && !value.Contains('#', StringComparison.Ordinal) && !value.Any(char.IsControl) &&
        Uri.TryCreate(value, UriKind.Relative, out _);

    private static byte[] HashBrowser(string secret) => SHA256.HashData(Encoding.ASCII.GetBytes(secret));

    private static bool SameBrowser(ConnectorFlowRow flow, string? secret) =>
        secret is not null && flow.BrowserHash.Length == 32 && CryptographicOperations.FixedTimeEquals(flow.BrowserHash, HashBrowser(secret));

    // PKCE verifier 不入库，由发起浏览器的密钥与流程编号派生（与登录连接器分域，免得跨用途碰撞）。
    private static string PkceVerifier(string browserSecret, Guid flowId) =>
        SignInPipelineService.Base64Url(HMACSHA256.HashData(Encoding.ASCII.GetBytes(browserSecret), Encoding.ASCII.GetBytes("connection-pkce:" + flowId.ToString("D"))));

    [LoggerMessage(EventId = 2406, Level = LogLevel.Warning, Message = "连接收回的后台处理失败，将退避后重试；ErrorType={ErrorType}，已尝试 {Attempts} 次")]
    private static partial void RevocationRetryScheduled(ILogger logger, string errorType, int attempts);
}
