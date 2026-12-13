using Kun.Errors;
using Kun.EventBus;
using Kun.Runtime;
using Kun.Security;

namespace Kun.Identity.Abstractions;

/// <summary>稳定跨进程事件 ID；首个发布版本之后，破坏性载荷改动必须升版本，不能原地改名。</summary>
public static class IdentityEventIds
{
    /// <summary>登录成功。</summary>
    public const string Login = "identity.login.v1";
    /// <summary>退出登录。</summary>
    public const string Logout = "identity.logout.v1";
    /// <summary>密码已更新。</summary>
    public const string PasswordChanged = "identity.password_changed.v1";
    /// <summary>账号已锁定。</summary>
    public const string Locked = "identity.locked.v1";
    /// <summary>会话已吊销。</summary>
    public const string SessionRevoked = "identity.session_revoked.v1";
    /// <summary>全部 S1 身份事件。</summary>
    public static IReadOnlyList<string> All { get; } = Array.AsReadOnly(new[] { Login, Logout, PasswordChanged, Locked, SessionRevoked });
}
/// <summary>
/// 身份集成事件共用字段；日志只输出事件类型，不输出会话或凭据。
/// event_id、occurred_at 与 tenant_id 只在 Kun.EventBus 写入端生成的信封上，载荷不重复（S1-DEC-020）。
/// </summary>
public abstract record IdentityIntegrationEvent(Guid PersonId, long IdentityRevision)
{
    /// <inheritdoc />
    public sealed override string ToString() => "IdentityIntegrationEvent(redacted)";
}
/// <summary>登录成功载荷，不含 access/refresh token 或认证答案。</summary>
[IntegrationEventId(IdentityEventIds.Login)]
public sealed record IdentityLoginEvent(Guid PersonId, long IdentityRevision,
    Guid SessionId, string ClientId, IReadOnlyList<string> Amr, Guid? MembershipId = null)
    : IdentityIntegrationEvent(PersonId, IdentityRevision);
/// <summary>退出登录载荷。</summary>
[IntegrationEventId(IdentityEventIds.Logout)]
public sealed record IdentityLogoutEvent(Guid PersonId, long IdentityRevision,
    Guid SessionId, string Reason, Guid? MembershipId = null)
    : IdentityIntegrationEvent(PersonId, IdentityRevision);
/// <summary>密码变更只通知身份修订，不发送密码或哈希。</summary>
[IntegrationEventId(IdentityEventIds.PasswordChanged)]
public sealed record IdentityPasswordChangedEvent(Guid PersonId, long IdentityRevision)
    : IdentityIntegrationEvent(PersonId, IdentityRevision);
/// <summary>账号锁定，不发送失败的认证材料。</summary>
[IntegrationEventId(IdentityEventIds.Locked)]
public sealed record IdentityLockedEvent(Guid PersonId, long IdentityRevision,
    string Reason, DateTimeOffset? LockedUntil = null)
    : IdentityIntegrationEvent(PersonId, IdentityRevision);
/// <summary>会话吊销供网关、缓存与实时通道消费。</summary>
[IntegrationEventId(IdentityEventIds.SessionRevoked)]
public sealed record IdentitySessionRevokedEvent(Guid PersonId, long IdentityRevision,
    Guid SessionId, string Reason, Guid? MembershipId = null)
    : IdentityIntegrationEvent(PersonId, IdentityRevision);

/// <summary>统一登录流水线输入；临时证明不进入日志或事件。</summary>
/// <remarks>密码、短信、TOTP 用 <c>FactorId</c> + <c>Identifier</c> + <c>Proof</c>；连接器登录用 <c>ConnectorId</c>，主体由 Provider 校验断言后解析。</remarks>
public sealed record LoginInput(string ClientId, Guid? TenantId, string? ConnectorId, string? FactorId, AuthenticationProof? Proof)
{
    /// <summary>账号标识：手机、邮箱或用户名；不是凭据，但审计与日志只记录掩码。</summary>
    public string? Identifier { get; init; }
    /// <summary>显式选择独立平台密码登录。只表达意图，不授予平台资格，不能与租户选择并用。</summary>
    public bool PlatformLogin { get; init; }
    /// <summary>图形验证码应答；登录策略要求验证码时必填。</summary>
    public CaptchaAnswer? Captcha { get; init; }
    /// <inheritdoc />
    public override string ToString() => "LoginInput(redacted)";
}
/// <summary>图形验证码的应答：挑战 ID 与用户输入。</summary>
public sealed record CaptchaAnswer(string ChallengeId, string Answer)
{
    /// <inheritdoc />
    public override string ToString() => "CaptchaAnswer(redacted)";
}
/// <summary>
/// 登录流水线结果。Succeeded 表示已建立账号会话（<see cref="SignInStatus.Authenticated"/>）；
/// 需要选择租户或修改初始密码时 Succeeded 为 false，Status 与 Ticket 指明下一步。
/// 访问令牌由协议端点据账号会话签发，Principal 在此不填。
/// </summary>
public sealed record SignInResult(bool Succeeded, Principal? Principal, Error? Error)
{
    /// <summary>流水线下一步。</summary>
    public SignInStatus Status { get; init; } = Succeeded ? SignInStatus.Authenticated : SignInStatus.Failed;
    /// <summary>Authenticated 时的账号会话。</summary>
    public AccountSession? Session { get; init; }
    /// <summary>SelectionRequired 或 PasswordChangeRequired 时的一次性票据。</summary>
    public LoginTicket? Ticket { get; init; }
    /// <summary>SelectionRequired 或 PendingApproval 时显示的身份与审批中工作区。</summary>
    public IReadOnlyList<TenantChoice> Choices { get; init; } = [];
    /// <summary>被锁定或延时拒绝时，建议等待多久后重试；宿主据此写 Retry-After 头。</summary>
    public TimeSpan? RetryAfter { get; init; }
    /// <summary>失败结果。</summary>
    public static SignInResult Failure(Error error, TimeSpan? retryAfter = null) =>
        new(false, null, error ?? throw new ArgumentNullException(nameof(error))) { RetryAfter = retryAfter };
    /// <summary>已建立会话。</summary>
    public static SignInResult Authenticated(AccountSession session) => new(true, null, null) { Session = session ?? throw new ArgumentNullException(nameof(session)) };
    /// <summary>需要选择租户。</summary>
    public static SignInResult SelectionRequired(LoginTicket ticket, IReadOnlyList<TenantChoice> choices) =>
        new(false, null, null) { Status = SignInStatus.SelectionRequired, Ticket = ticket ?? throw new ArgumentNullException(nameof(ticket)), Choices = choices ?? throw new ArgumentNullException(nameof(choices)) };
    /// <summary>需要先修改初始密码。</summary>
    public static SignInResult PasswordChangeRequired(LoginTicket ticket) =>
        new(false, null, null) { Status = SignInStatus.PasswordChangeRequired, Ticket = ticket ?? throw new ArgumentNullException(nameof(ticket)) };
    /// <inheritdoc />
    public override string ToString() => "SignInResult(redacted)";
}
/// <summary>成员失效通知。</summary>
public sealed record MembershipChanged(Guid MembershipId, Guid TenantId, long IdentityRevision);
/// <summary>进程内扩展事件，与上述 Outbox 事件分别建模。</summary>
public static class IdentityRuntimeEvents
{
    /// <summary>登录风控/step-up 包裹点。</summary>
    [KunEvent(Mode = DispatchMode.Waterfall)]
    public static readonly KunEvent<LoginInput, SignInResult> SigningIn = KunEvent.Define<LoginInput, SignInResult>("identity/signing-in", DispatchMode.Waterfall);
    /// <summary>登录完成。</summary>
    [KunEvent(Mode = DispatchMode.Emit)]
    public static readonly KunEvent<Principal, object?> SignedIn = KunEvent.Define<Principal, object?>("identity/signed-in", DispatchMode.Emit);
    /// <summary>退出完成。</summary>
    [KunEvent(Mode = DispatchMode.Emit)]
    public static readonly KunEvent<SessionRevocation, object?> SignedOut = KunEvent.Define<SessionRevocation, object?>("identity/signed-out", DispatchMode.Emit);
    /// <summary>成员停用后的并行清理。</summary>
    [KunEvent(Mode = DispatchMode.Parallel)]
    public static readonly KunEvent<MembershipChanged, IReadOnlyList<object?>> MemberDisabled = KunEvent.Define<MembershipChanged, IReadOnlyList<object?>>("identity/member-disabled", DispatchMode.Parallel);
}
/// <summary>框架事件目录注册；只登记元数据，不启动 broker 或后台发布器。</summary>
public static class IdentityEventRegistration
{
    /// <summary>
    /// 显式传入源生成 JsonTypeInfo，避免 Attribute 反射或序列化回退。组织目录是身份组件的子模块（R1），
    /// <see cref="DirectoryEventIds"/> 的目录事件随同一入口登记，宿主不需要另配。
    /// </summary>
    public static IEventTypeRegistrar RegisterIdentityEvents(this IEventTypeRegistrar registrar)
    {
        ArgumentNullException.ThrowIfNull(registrar);
        registrar.Register(IdentityEventIds.Login, IdentityJson.Context.IdentityLoginEvent);
        registrar.Register(IdentityEventIds.Logout, IdentityJson.Context.IdentityLogoutEvent);
        registrar.Register(IdentityEventIds.PasswordChanged, IdentityJson.Context.IdentityPasswordChangedEvent);
        registrar.Register(IdentityEventIds.Locked, IdentityJson.Context.IdentityLockedEvent);
        registrar.Register(IdentityEventIds.SessionRevoked, IdentityJson.Context.IdentitySessionRevokedEvent);
        registrar.Register(DirectoryEventIds.OrganizationCreated, IdentityJson.Context.DirectoryOrganizationCreatedEvent);
        registrar.Register(DirectoryEventIds.OrganizationUpdated, IdentityJson.Context.DirectoryOrganizationUpdatedEvent);
        registrar.Register(DirectoryEventIds.OrganizationMoved, IdentityJson.Context.DirectoryOrganizationMovedEvent);
        registrar.Register(DirectoryEventIds.OrganizationDeleted, IdentityJson.Context.DirectoryOrganizationDeletedEvent);
        registrar.Register(DirectoryEventIds.PositionCreated, IdentityJson.Context.DirectoryPositionCreatedEvent);
        registrar.Register(DirectoryEventIds.PositionUpdated, IdentityJson.Context.DirectoryPositionUpdatedEvent);
        registrar.Register(DirectoryEventIds.PositionMoved, IdentityJson.Context.DirectoryPositionMovedEvent);
        registrar.Register(DirectoryEventIds.PositionDeleted, IdentityJson.Context.DirectoryPositionDeletedEvent);
        registrar.Register(DirectoryEventIds.MemberCreated, IdentityJson.Context.DirectoryMemberCreatedEvent);
        registrar.Register(DirectoryEventIds.MemberRelationsChanged, IdentityJson.Context.DirectoryMemberRelationsChangedEvent);
        registrar.Register(DirectoryEventIds.MemberStatusChanged, IdentityJson.Context.DirectoryMemberStatusChangedEvent);
        return registrar.Register(DirectoryEventIds.MemberProfileUpdated, IdentityJson.Context.DirectoryMemberProfileUpdatedEvent);
    }
}
