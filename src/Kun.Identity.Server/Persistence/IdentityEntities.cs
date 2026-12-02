using Kun.Core.Domain;
using Kun.Identity.Abstractions;

namespace Kun.Identity.Server;

// 身份数据库的行类型。Person 及其凭据、标识、会话、审计是全局表（无租户列，RLS 不适用）；
// Membership 与 ExternalIdentity 带 tenant_id，是强制 RLS 的租户表，只能在对应租户上下文中读写。

/// <summary>全局自然人。Id 即令牌的 sub，创建后永不改写；凭据只存 Argon2id 哈希。</summary>
internal sealed class PersonRow : IAuditedObject<string>, IAggregateRoot
{
    public Guid Id { get; set; }
    public string DisplayName { get; set; } = "";
    public string Status { get; set; } = AccountStatuses.Active;
    public bool PlatformAccess { get; set; }
    public bool FirstOperator { get; set; }
    public string? PasswordHash { get; set; }
    public DateTimeOffset? PasswordChangedAt { get; set; }
    public bool MustChangePassword { get; set; }
    public int FailedAttempts { get; set; }
    public DateTimeOffset? LastFailedAt { get; set; }
    public DateTimeOffset? LockoutUntil { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
    // 第二因子登记位（类型、登记时间、密钥引用）；密钥本身只存 secretRef，由认证因子任务（S1-IDP-006）写入。
    public string MfaFactors { get; set; } = "[]";
    // Person 级修订：改密、停用、锁定、标识变更时递增；令牌修订 = Person 修订 + 成员修订，二者只增不减。
    public long IdentityRevision { get; set; }
    // 登录索引：持有 Membership 的租户 ID（规范小写 UUID）。Membership 受租户 RLS 保护，登录前无租户上下文，
    // 靠它逐租户进入作用域读取；只由建立或清除 Membership 的同一事务以原子 SQL 维护，不是授权依据。
    public string[] TenantIds { get; set; } = [];
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public string? UpdatedBy { get; set; }
    private readonly List<IDomainEvent> _events = [];
    public IReadOnlyCollection<IDomainEvent> DomainEvents => _events;
    public void ClearDomainEvents() => _events.Clear();
    internal void Raise(IDomainEvent change) => _events.Add(change);
}

/// <summary>Person 的登录标识。软删除：解绑后保留行但释放唯一性，换绑不改写 Person.Id。</summary>
internal sealed class PersonIdentifierRow : ISoftDelete
{
    public Guid Id { get; set; }
    public Guid PersonId { get; set; }
    public string Kind { get; set; } = "";
    public string Value { get; set; } = "";
    public DateTimeOffset? VerifiedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
}

/// <summary>密码历史：每次设置密码都追加一条哈希（含当前密码），用于「历史哈希不可复用」。</summary>
internal sealed class PasswordHistoryRow
{
    public Guid Id { get; set; }
    public Guid PersonId { get; set; }
    public string Hash { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>租户成员（person × tenant）。租户表：强制 RLS，TenantId 由 Kun 租户拦截器按上下文填写。</summary>
internal sealed class MembershipRow : IMultiTenant, IAuditedObject<string>
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public Guid PersonId { get; set; }
    public string Account { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Status { get; set; } = AccountStatuses.Active;
    public bool IsTenantAdministrator { get; set; }
    public long IdentityRevision { get; set; }
    // 目录删除只作禁用与标记，保留成员、归属和账号事实。
    public bool DirectoryDeleted { get; set; }
    // 身份切换（profile）的预留位，S1 不启用。
    public string? Profile { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public string? UpdatedBy { get; set; }
}

/// <summary>外部身份绑定，唯一键 tenant × connector × subject；软删除。</summary>
internal sealed class ExternalIdentityRow : IMultiTenant, ISoftDelete
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public Guid MembershipId { get; set; }
    public Guid PersonId { get; set; }
    public string ConnectorId { get; set; } = "";
    public string Subject { get; set; } = "";
    public string? UnionId { get; set; }
    public DateTime CreatedAt { get; set; }
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
}

/// <summary>客户端登记镜像：与 OpenIddict 应用同源于宿主可信配置，另记 Kun 的类型、端类型与归属。</summary>
internal sealed class ClientRow
{
    public string ClientId { get; set; } = "";
    public string Type { get; set; } = "";
    public string DeviceType { get; set; } = "pc";
    public string RedirectUris { get; set; } = "[]";
    public string Scopes { get; set; } = "[]";
    public string Resources { get; set; } = "[]";
    public Guid? OwnerPersonId { get; set; }
    // 机器客户端归属的租户（null 为平台服务）；非租户表，列可空。
    public string? TenantId { get; set; }
    public string? PluginId { get; set; }
    public string Status { get; set; } = "active";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// 账号会话（SSO 会话）。Id 即令牌的 sid：内部失效关联字段，日志只记其哈希。吊销先写 RevokedAt（即时生效），旁路处理随后由会话中心完成。
/// 有两种：浏览器的账号会话（登录流水线建立，账号 Cookie 指向它，带密钥的客户端的授权都挂在它上面），以及公开客户端自己的会话
/// （它的授权码换成令牌时建立，只有它自己的授权挂在上面）。后一种带 <see cref="OriginSessionId"/> 与 <see cref="AuthorizationId"/>，前一种两个都为空。
/// </summary>
internal sealed class SessionRow
{
    public Guid Id { get; set; }
    public Guid PersonId { get; set; }
    public Guid? MembershipId { get; set; }
    public string? TenantId { get; set; }
    public string ClientId { get; set; } = "";
    public string DeviceType { get; set; } = "pc";
    public string[] Amr { get; set; } = [];
    public string? Acr { get; set; }
    public long IdentityRevision { get; set; }
    public string? RemoteAddress { get; set; }
    public string? UserAgent { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset AuthenticatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset AbsoluteExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokeReason { get; set; }
    // 谁吊销的：「user:person_id」或「service:组件 id」，事件信封的 actor 由它还原。
    public string? RevokedBy { get; set; }
    // 吊销后的旁路处理（协议授权族、后通道登出、Redis 索引、集成事件）完成的时刻；吊销本身已即时生效，null 表示旁路尚待处理。
    public DateTimeOffset? RevocationProcessedAt { get; set; }
    // 客户端自己的会话才有：批准它的那份浏览器会话（人在那份会话里点了「允许」）。只是来历，不是从属：那份浏览器会话结束，这一份不跟着结束。
    public Guid? OriginSessionId { get; set; }
    // 客户端自己的会话才有：它对应的协议授权记录。授权记录失效（授权码或刷新令牌被重放后整族吊销）而会话还在时，对账据此把会话结束。
    public string? AuthorizationId { get; set; }

    /// <summary>是不是客户端自己的会话。</summary>
    internal bool OwnedByClient => OriginSessionId is not null;
}

/// <summary>登录审计：每次登录请求恰好一条；标识只存类型与掩码，不存凭据、验证码或原始 sid。</summary>
internal sealed class LoginAuditRow
{
    public Guid Id { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public string Stage { get; set; } = "";
    public string Outcome { get; set; } = "";
    public string? Reason { get; set; }
    public Guid? PersonId { get; set; }
    public Guid? MembershipId { get; set; }
    public string? TenantId { get; set; }
    public string? IdentifierKind { get; set; }
    public string? IdentifierMasked { get; set; }
    public string? ClientId { get; set; }
    public string? Method { get; set; }
    public string? RemoteAddress { get; set; }
    public string? UserAgent { get; set; }
    public string? SessionHash { get; set; }
    public string? TraceId { get; set; }
}

/// <summary>一次性登录票据（选择令牌、强制改密令牌、连接器登录令牌）。令牌是随机不透明串，库里只存 SHA-256。</summary>
internal sealed class LoginTicketRow
{
    internal const string ConnectorPurpose = "connector";
    internal const string SelectionPurpose = "selection";
    internal const string PasswordChangePurpose = "password_change";

    public byte[] TokenHash { get; set; } = [];
    public string Purpose { get; set; } = "";
    public Guid PersonId { get; set; }
    public string ClientId { get; set; } = "";
    public string DeviceType { get; set; } = "pc";
    // 登录时指定了租户则只能选择该租户的身份。
    public string? TenantId { get; set; }
    // 选择令牌签发时确认过的可选身份：「m:成员ID:租户ID」或「p」（平台）。兑换时只能在这个集合内选，且逐项重新校验。
    public string[] Choices { get; set; } = [];
    // 切换租户时被替换的当前会话（sid），兑换成功的同一事务内吊销。
    public Guid? FromSessionId { get; set; }
    public string[] Amr { get; set; } = [];
    public string? Acr { get; set; }
    public DateTimeOffset AuthenticatedAt { get; set; }
    // 签发所依据的那次认证时 Person 的身份修订（不含成员修订）。兑换时在 Person 行锁内与当前值比对，不一致即失效；为空的票据不兑换。
    public long? PersonRevision { get; set; }
    // 兑换成功时写进登录审计的原因（如连接器登录的「已绑定」「刚确认绑定」「JIT 建号」）。
    public string? Reason { get; set; }
    public string? RemoteAddress { get; set; }
    public string? UserAgent { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
}

/// <summary>
/// 一次上游连接器登录流程（PRD 7.4.2）。state 只存 SHA-256；流程与发起它的浏览器绑定（库里只存浏览器密钥的 SHA-256，
/// PKCE verifier 由该密钥派生、不入库），所以回调只能在同一浏览器完成。外部断言只留绑定键与掩码后的展示资料。
/// 全局表：回调到达时还没有租户上下文，租户只是流程的属性，绑定写入时才进入该租户的作用域。
/// </summary>
internal sealed class ConnectorFlowRow
{
    /// <summary>登录连接器流程（/connect/callback/{connectorId}）。</summary>
    internal const string LoginPurpose = "login";
    /// <summary>连接器代持授权流程（/connect/grant/callback/{connectorId}）。</summary>
    internal const string ConnectionPurpose = "connection";

    public Guid Id { get; set; }
    public string Purpose { get; set; } = LoginPurpose;
    public byte[] StateHash { get; set; } = [];
    public byte[] BrowserHash { get; set; } = [];
    public string ConnectorId { get; set; } = "";
    // 流程所属租户，发起时必填。本表不是租户表（回调按 state 找流程时租户尚未确定），列可空、不受 RLS，与 sessions / login_tickets 相同。
    public string? TenantId { get; set; }
    public string ClientId { get; set; } = "";
    public string DeviceType { get; set; } = "pc";
    public string? ReturnUrl { get; set; }
    public string Nonce { get; set; } = "";
    // 连接器代持授权用：发起这次连接的账号会话、核对过的发行方、对方是否声明支持 iss，以及请求过的 scope。
    public Guid? SessionId { get; set; }
    public string? ExpectedIssuer { get; set; }
    public bool IssuerParameterSupported { get; set; }
    public string[] RequestedScopes { get; set; } = [];
    // pending → processing → bind | completed | failed；bind → completed | failed | cancelled。
    public string Status { get; set; } = "pending";
    public string? ErrorCode { get; set; }
    // 上游 error_description：不可信数据，去掉控制字符并截断到 200 字后只作技术详情展示。
    public string? ErrorDetail { get; set; }
    public string? ExternalIssuer { get; set; }
    public string? ExternalSubject { get; set; }
    public string? ExternalUnionId { get; set; }
    // 掩码后的展示资料（显示名、掩码邮箱、用户名），JSON；不存原始断言。
    public string? ExternalProfile { get; set; }
    // 确认绑定前登录的已有账号（新鲜一因子认证），以及那次认证时它的身份修订：确认绑定与随后签发会话都以此比对。
    public Guid? PersonId { get; set; }
    public Guid? MembershipId { get; set; }
    public DateTimeOffset? VerifiedAt { get; set; }
    public string[] VerifiedAmr { get; set; } = [];
    public long? PersonRevision { get; set; }
    public string? RemoteAddress { get; set; }
    public string? UserAgent { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? CallbackAt { get; set; }
    public DateTimeOffset? BindingExpiresAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

/// <summary>
/// 公开客户端的一次授权请求等人确认的记录（RFC 8252 §8.6）。一条记录只对应一次授权请求：<see cref="BindingHash"/> 是这次请求的全部参数
/// （客户端、回调地址、PKCE 的 challenge、scope、state 等）连同发起它的账号会话、租户与成员的 SHA-256，换一个参数就是另一条。
/// 页面拿到的流程编号是随机不透明串，库里只存 SHA-256；请求参数的原文不入库。几分钟内有效，授权端点用一次就删掉。
/// 全局表：与 login_tickets 相同，租户只是记录的属性，列可空、不受 RLS。放数据库是为了多副本部署时任一实例都认。
/// </summary>
internal sealed class ConsentRequestRow
{
    internal const string Pending = "pending", Allowed = "allowed", Denied = "denied";

    public byte[] BindingHash { get; set; } = [];
    public byte[] FlowHash { get; set; } = [];
    public string ClientId { get; set; } = "";
    // 这次请求的回调地址（协议库已按登记校验过），只用来在确认页上显示令牌回到哪里。
    public string RedirectUri { get; set; } = "";
    public string Subject { get; set; } = "";
    public Guid SessionId { get; set; }
    public string? TenantId { get; set; }
    public Guid? MembershipId { get; set; }
    // pending → allowed | denied；授权端点读到决定的同时删掉这一行。
    public string Status { get; set; } = Pending;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
}

/// <summary>图形验证码挑战：答案只存加盐哈希，单次有效、短寿命；放数据库是为了多副本部署时任一实例都能校验。</summary>
internal sealed class CaptchaRow
{
    public Guid Id { get; set; }
    public byte[] AnswerHash { get; set; } = [];
    public DateTimeOffset ExpiresAt { get; set; }
}
