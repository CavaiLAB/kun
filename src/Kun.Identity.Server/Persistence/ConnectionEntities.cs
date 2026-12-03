using Kun.Core.Domain;

namespace Kun.Identity.Server;

/// <summary>连接器授权记录的状态。</summary>
internal static class ConnectionGrantStatuses
{
    /// <summary>已连接（对外接口显示为 <c>connected</c>）。</summary>
    internal const string Active = "active";
    /// <summary>需要重新连接（对外接口显示为 <c>reauth_required</c>）。</summary>
    internal const string ReauthRequired = "reauth_required";
    /// <summary>正在断开或收回：代发与刷新立即拒绝，后台完成吊销与密钥删除后移除。</summary>
    internal const string Disconnecting = "disconnecting";
}

/// <summary>授权记录需要重新连接的原因（与契约 ReauthReason 对齐）。</summary>
internal static class ConnectionReauthReasons
{
    internal const string RefreshRejected = "refresh_rejected";
    internal const string UpstreamUnauthorized = "upstream_unauthorized";
    internal const string RegistrationChanged = "registration_changed";
    internal const string TokenWriteFailed = "token_write_failed";
}

/// <summary>连接被收回或断开的原因（审计与后台清理用）。</summary>
internal static class ConnectionRevokeReasons
{
    internal const string Self = "self";
    internal const string Admin = "admin";
    internal const string TenantDisabled = "tenant_disabled";
    internal const string MemberRemoved = "member_removed";
    internal const string Reconnected = "reconnected";
    internal const string AuthorizationAborted = "authorization_aborted";
}

/// <summary>到对方吊销令牌的结果（与契约 RevocationResult 对齐）。</summary>
internal static class UpstreamRevocationResults
{
    internal const string Revoked = "revoked";
    internal const string Failed = "failed";
    internal const string Unsupported = "unsupported";
}

/// <summary>
/// 成员在一个连接器上的代持授权记录（ADR-025 §4.2）。只存密钥库里的引用，不存令牌明文；
/// 受租户过滤与 PostgreSQL RLS 保护。同一租户、成员与连接器同一时刻至多有一条非 <c>disconnecting</c> 记录；
/// 进入断开或收回的记录由后台按 <see cref="TokenRef"/> 独立完成吊销与密钥删除，不挡成员在重新启用后建立新连接。
/// </summary>
internal sealed class ConnectionGrantRow : IMultiTenant
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public Guid MembershipId { get; set; }
    public Guid PersonId { get; set; }
    public string ConnectorId { get; set; } = "";
    public string Issuer { get; set; } = "";
    public string Resource { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string[] Scopes { get; set; } = [];
    public string TokenRef { get; set; } = "";
    public long TokenVersion { get; set; } = 1;
    public DateTimeOffset? AccessExpiresAt { get; set; }
    public bool HasRefreshToken { get; set; }
    public string Status { get; set; } = ConnectionGrantStatuses.Active;
    public string? ReauthReason { get; set; }
    public string? RevokeReason { get; set; }
    public string? RevokedBy { get; set; }
    public string? UpstreamRevocation { get; set; }
    public DateTimeOffset ConnectedAt { get; set; }
    public DateTimeOffset? LastRefreshedAt { get; set; }
    public DateTimeOffset? RefreshStartedAt { get; set; }
    public DateTimeOffset? RefreshRetryAfter { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public override string ToString() => $"ConnectionGrantRow({Id:D}, {ConnectorId}, {Status})";
}

/// <summary>
/// 后台收回队列（全局表，不启用 RLS，与 <see cref="LogoutDelivery"/> 同做法）：只存待清理授权记录的主键与所属租户，
/// 后台处理器跨租户以 <c>FOR UPDATE SKIP LOCKED</c> 领取后再进入对应租户作用域读写受 RLS 保护的 <see cref="ConnectionGrantRow"/>。
/// 不含任何令牌、引用或个人资料。
/// </summary>
internal sealed class ConnectionRevocationRow
{
    public Guid GrantId { get; set; }
    public Guid OwnerTenantId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? UpstreamResult { get; set; }
}

/// <summary>
/// 连接器在某个租户里的启用状态（D25.2：缺省关闭，带修订号作乐观并发控制）。受租户过滤与 PostgreSQL RLS 保护。
/// </summary>
internal sealed class TenantConnectorSettingRow : IMultiTenant
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public string ConnectorId { get; set; } = "";
    public bool Enabled { get; set; }
    public long Revision { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}
