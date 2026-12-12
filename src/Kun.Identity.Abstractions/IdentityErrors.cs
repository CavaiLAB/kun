using Kun.Errors;

namespace Kun.Identity.Abstractions;

/// <summary>身份领域的稳定错误码，归属 kun.identity；协议级拒绝复用冻结内置码。</summary>
/// <remarks>登录失败的文案不区分「账号不存在」与「密码错误」，避免被用来枚举账号。</remarks>
public static class IdentityErrors
{
    private const string Owner = "kun.identity";

    /// <summary>账号或密码不正确（含账号不存在、凭据未设置），不泄露具体原因。</summary>
    public static readonly ErrorCode InvalidCredentials = Protocol("INVALID_CREDENTIALS", 401,
        "账号或密码不正确", "账号或密码不正确，请检查后重试。",
        "Invalid credentials", "The account or password is incorrect.");
    /// <summary>错误次数达到阈值，账号被限时锁定或延时；Retry-After 头给出等待秒数。</summary>
    public static readonly ErrorCode AccountLocked = Protocol("ACCOUNT_LOCKED", 423,
        "账号已锁定", "尝试次数过多，账号已被暂时锁定，请稍后重试或联系管理员。",
        "Account locked", "Too many failed attempts; the account is temporarily locked. Retry later or contact an administrator.", retryable: true);
    /// <summary>账号已被停用、锁定或清除；仅在凭据验证通过后返回。</summary>
    public static readonly ErrorCode AccountDisabled = Protocol("ACCOUNT_DISABLED", 403,
        "账号不可用", "该账号已被停用，请联系管理员。",
        "Account unavailable", "The account has been disabled; contact an administrator.");
    /// <summary>选择令牌或改密令牌无效、已过期或已使用。</summary>
    public static readonly ErrorCode LoginTicketInvalid = Protocol("LOGIN_TICKET_INVALID", 401,
        "登录票据无效", "登录票据无效、已过期或已被使用，请重新登录。",
        "Invalid login ticket", "The login ticket is invalid, expired or already used; sign in again.");
    /// <summary>首次改密已完成，但依赖方未能建立登录会话。必须使用新密码重新登录。</summary>
    public static readonly ErrorCode PasswordChangedLoginRequired = Business("PASSWORD_CHANGED_LOGIN_REQUIRED", 409,
        "新密码已保存", "新密码已保存。请使用新密码重新登录。",
        "Password saved", "Your new password has been saved. Sign in again with your new password.");
    /// <summary>目标租户处于待激活、宽限或冻结状态，拒绝新登录。</summary>
    public static readonly ErrorCode TenantNotActive = Protocol("TENANT_NOT_ACTIVE", 403,
        "租户不可登录", "该租户当前状态不允许登录，请联系租户管理员或平台运营。",
        "Tenant not available", "The tenant is not in a state that allows sign-in; contact the tenant administrator or platform operations.");
    /// <summary>凭据正确但没有任何可用的成员身份或平台资格。</summary>
    public static readonly ErrorCode NoAvailableTenant = Protocol("NO_AVAILABLE_TENANT", 403,
        "没有可用身份", "该账号没有可登录的租户成员身份，请联系租户管理员。",
        "No available membership", "The account has no tenant membership it can sign in to; contact the tenant administrator.");
    /// <summary>登录策略要求图形验证码，请求未携带。</summary>
    public static readonly ErrorCode CaptchaRequired = Protocol("CAPTCHA_REQUIRED", 428,
        "需要验证码", "请先完成图形验证码后再提交。",
        "Captcha required", "Solve the captcha before submitting.");
    /// <summary>图形验证码不正确或已过期。</summary>
    public static readonly ErrorCode CaptchaInvalid = Protocol("CAPTCHA_INVALID", 400,
        "验证码不正确", "图形验证码不正确或已过期，请刷新后重试。",
        "Invalid captcha", "The captcha is incorrect or has expired; refresh and retry.");
    /// <summary>账号已登记第二因子，但本实例没有可用的验证实现；登录一律拒绝，不降级为单因子。</summary>
    public static readonly ErrorCode MfaUnavailable = Protocol("MFA_UNAVAILABLE", 503,
        "二次验证不可用", "该账号需要二次验证，当前服务暂不可用，请稍后重试。",
        "Second factor unavailable", "The account requires a second factor, which is currently unavailable; retry later.");
    /// <summary>授权响应的 iss 与依赖方配置的发行方不一致，或要求携带 iss 而缺失（RFC 9207）。</summary>
    public static readonly ErrorCode OidcIssuerMismatch = Protocol("OIDC_ISSUER_MISMATCH", 400,
        "发行方不一致", "登录回调不是来自已配置的身份发行方，已拒绝。",
        "Issuer mismatch", "The sign-in callback did not come from the configured identity provider and was rejected.");
    /// <summary>授权码换取失败，或令牌的签名、发行方、受众、寿命、nonce 与身份声明校验未通过。</summary>
    public static readonly ErrorCode OidcTokenInvalid = Protocol("OIDC_TOKEN_INVALID", 401,
        "登录令牌无效", "未能验证身份发行方签发的令牌，请重新登录。",
        "Sign-in token invalid", "The tokens issued by the identity provider could not be validated; sign in again.");
    /// <summary>当前身份 Provider 不提供该操作，例如依赖方 Provider 上的人员、成员与会话管理。</summary>
    public static readonly ErrorCode OperationUnsupported = Protocol("IDENTITY_OPERATION_UNSUPPORTED", 501,
        "身份操作不受支持", "当前身份组件不提供此操作，请改为调用身份服务。",
        "Identity operation unsupported", "The current identity component does not provide this operation; call the identity service instead.");

    /// <summary>新密码不符合密码策略，rule 给出违反的规则。</summary>
    public static readonly ErrorCode PasswordPolicyViolation = Business("PASSWORD_POLICY_VIOLATION", 422,
        "密码不符合策略", "新密码不符合密码策略：{rule}。",
        "Password policy violated", "The new password does not satisfy the password policy: {rule}.");
    /// <summary>新密码与当前或最近使用过的密码相同。</summary>
    public static readonly ErrorCode PasswordReused = Business("PASSWORD_REUSED", 422,
        "密码不可复用", "新密码不能与最近使用过的 {count} 个密码相同。",
        "Password reused", "The new password must differ from your last {count} passwords.");
    /// <summary>当前密码不正确。</summary>
    public static readonly ErrorCode CurrentPasswordInvalid = Business("CURRENT_PASSWORD_INVALID", 422,
        "当前密码不正确", "当前密码不正确。",
        "Current password incorrect", "The current password is incorrect.");
    /// <summary>标识（手机、邮箱、用户名）或外部身份已被占用。</summary>
    public static readonly ErrorCode IdentifierInUse = Business("IDENTIFIER_IN_USE", 409,
        "标识已被占用", "该标识已被其他账号绑定。",
        "Identifier in use", "The identifier is already bound to another account.");
    /// <summary>解绑会让账号失去最后一个已验证标识（或全部标识）而无法找回，拒绝。</summary>
    public static readonly ErrorCode LastVerifiedIdentifier = Business("LAST_VERIFIED_IDENTIFIER", 422,
        "不能解绑最后一个已验证标识", "这是账号最后一个已验证的联系方式，解绑后将无法找回账号；请先绑定并验证新的标识。",
        "Last verified identifier", "This is the last verified contact of the account and removing it would make it unrecoverable; bind and verify a new one first.");
    /// <summary>解绑会让账号没有任何可用登录方式。</summary>
    public static readonly ErrorCode LastLoginMethod = Business("LAST_LOGIN_METHOD", 422,
        "不能解绑最后一种登录方式", "这是账号唯一的登录方式，解绑后将无法登录；请先设置密码或绑定其他登录方式。",
        "Last login method", "This is the only way to sign in; set a password or link another login method first.");
    /// <summary>租户内账号名已被占用。</summary>
    public static readonly ErrorCode AccountInUse = Business("ACCOUNT_IN_USE", 409,
        "账号名已被占用", "该租户内账号名已被其他成员使用。",
        "Account name in use", "The account name is already used by another member of this tenant.");
    /// <summary>
    /// 外部登录请求的 state 未知、已过期、已被使用或不属于当前浏览器（连接器流程里上游返回的 nonce 与本次请求不符也归此码）。
    /// 身份服务的连接器回调与依赖方 Kun.Identity.Client 的回调共用此码，依赖方回调缺少授权码同样归此码。
    /// </summary>
    public static readonly ErrorCode ConnectorStateInvalid = Business("AUTH_CONNECTOR_STATE_INVALID", 422,
        "登录请求已失效", "登录请求已失效或被篡改，请重新开始。",
        "Sign-in request invalid", "The sign-in request has expired or been tampered with; start again.");
    /// <summary>上游身份源拒绝或用户在上游取消了登录（回调带 error）；连接器回调与依赖方 Kun.Identity.Client 的回调共用此码，上游的 error 与 error_description 都不作为文案。</summary>
    public static readonly ErrorCode ConnectorDenied = Business("AUTH_CONNECTOR_DENIED", 422,
        "外部登录未完成", "身份源拒绝或取消了本次登录，请返回重试或改用其他方式登录。",
        "External sign-in not completed", "The identity provider denied or cancelled the sign-in; go back and retry or use another method.");
    /// <summary>外部身份在本租户已关联到其他账号（键 tenant × connector × subject）；不透露对方账号。</summary>
    public static readonly ErrorCode BindingConflict = Business("AUTH_BINDING_CONFLICT", 409,
        "外部身份已被关联", "该企业身份已在本租户关联到其他账号。",
        "External identity already linked", "This enterprise identity is already linked to another account in this tenant.");
    /// <summary>确认绑定的票据已过期（自回调起 10 分钟）。</summary>
    public static readonly ErrorCode BindingExpired = Business("AUTH_BINDING_EXPIRED", 422,
        "关联请求已超时", "关联请求已超时，请重新登录。",
        "Linking request expired", "The linking request has expired; sign in again.");

    /// <summary>目录子树仍有成员，不能删除。</summary>
    public static readonly ErrorCode DirectoryHasMembers = Business("DIRECTORY_HAS_MEMBERS", 409,
        "目录子树仍有成员，不能删除", "目录子树仍有成员，不能删除。", "The directory subtree still has members.", "The directory subtree still has members.");
    /// <summary>目录层级超过上限。</summary>
    public static readonly ErrorCode DirectoryDepthExceeded = Business("DIRECTORY_DEPTH_EXCEEDED", 422,
        "目录层级超过上限", "目录层级超过上限。", "Directory depth exceeds the limit.", "Directory depth exceeds the limit.");
    /// <summary>目录移动会形成循环。</summary>
    public static readonly ErrorCode DirectoryCycle = Business("DIRECTORY_CYCLE", 422,
        "目录移动会形成循环", "目录移动会形成循环。", "The directory move would form a cycle.", "The directory move would form a cycle.");
    /// <summary>目录操作不能停用或删除租户管理员。</summary>
    public static readonly ErrorCode DirectoryAdministratorProtected = Business("DIRECTORY_ADMINISTRATOR_PROTECTED", 409,
        "目录操作不能停用或删除租户管理员", "目录操作不能停用或删除租户管理员。", "Directory operations cannot disable or delete tenant administrators.", "Directory operations cannot disable or delete tenant administrators.");
    /// <summary>不允许该成员状态迁移。</summary>
    public static readonly ErrorCode DirectoryTransitionInvalid = Business("DIRECTORY_TRANSITION_INVALID", 409,
        "不允许该成员状态迁移", "不允许该成员状态迁移。", "The member state transition is not allowed.", "The member state transition is not allowed.");

    // 连接器代持授权（ADR-025，契约在 contracts/identity/v1/connections-*.openapi.json）：前六个是业务码，最后一个是协议码。
    // 名字与登录连接器的 AUTH_CONNECTOR_* 分开，审计与日志里不把登录和连接混在一起。

    /// <summary>本租户没有启用这个连接器，或调用方是平台身份（没有租户）；发起连接与代发都回此码。</summary>
    public static readonly ErrorCode ConnectionNotEnabled = Business("CONNECTION_NOT_ENABLED", 409,
        "连接器未启用", "这个连接器在本租户没有启用，请联系本租户的管理员。",
        "Connector not enabled", "This connector is not enabled for the tenant; contact the tenant administrator.");
    /// <summary>代发时本人还没有连接这个连接器。</summary>
    public static readonly ErrorCode ConnectionRequired = Business("CONNECTION_REQUIRED", 409,
        "需要先连接", "还没有连接这个连接器，请先到账号页连接。",
        "Connection required", "This connector is not connected yet; connect it on the account page first.");
    /// <summary>连接已失效（刷新被对方拒绝、对方刷新后仍不认令牌、刷新以后写不回密钥库，或平台改了登记），要重新连接。</summary>
    public static readonly ErrorCode ConnectionReauthRequired = Business("CONNECTION_REAUTH_REQUIRED", 409,
        "需要重新连接", "这个连接已失效，请到账号页重新连接。",
        "Reconnection required", "This connection is no longer valid; reconnect it on the account page.");
    /// <summary>对方答复授权范围不够（403 且质询里是 insufficient_scope）；平台改了登记的授权范围以后，成员重新连接。</summary>
    public static readonly ErrorCode ConnectionScopeInsufficient = Business("CONNECTION_SCOPE_INSUFFICIENT", 409,
        "授权范围不够", "对方认为这次授权的范围不够，请联系平台调整连接器的授权范围以后重新连接。",
        "Insufficient scope", "The service reports that the granted scope is insufficient; ask the platform to adjust the connector scopes, then reconnect.");
    /// <summary>连接回调的 state 未知、过期、已用、属于别的连接器或不是发起它的浏览器，或者 iss 对不上；不换令牌。</summary>
    public static readonly ErrorCode ConnectionFlowStateInvalid = Business("CONNECTION_FLOW_STATE_INVALID", 422,
        "连接请求已失效", "连接请求已失效或被篡改，请重新发起。",
        "Connection request invalid", "The connection request has expired or been tampered with; start again.");
    /// <summary>成员在对方取消了授权，或对方拒绝（回调带 error）；对方的 error_description 不作为文案。</summary>
    public static readonly ErrorCode ConnectionDenied = Business("CONNECTION_DENIED", 422,
        "连接未完成", "对方拒绝或取消了这次授权，请返回重试。",
        "Connection not completed", "The service denied or cancelled the authorization; go back and retry.");
    /// <summary>
    /// 连接器的地址（资源地址、授权服务器或它的端点）解析到没有放行的内网地址，或云元数据地址（ADR-025 D25.13）；没有发起连接。
    /// 调用方改不了，错误体里不写是哪个地址。
    /// </summary>
    public static readonly ErrorCode ConnectionAddressNotAllowed = Protocol("CONNECTION_ADDRESS_NOT_ALLOWED", 502,
        "连接器地址不被允许", "连接器的地址不在允许连接的范围内，请联系平台核对连接器的登记。",
        "Connector address not allowed", "The connector address is outside the allowed range; ask the platform to check the connector registration.");

    /// <summary>可登记和导出的完整错误词汇。</summary>
    public static IReadOnlyList<ErrorCode> All { get; } = Array.AsReadOnly(new[]
    {
        InvalidCredentials, AccountLocked, AccountDisabled, LoginTicketInvalid, PasswordChangedLoginRequired, TenantNotActive, NoAvailableTenant, CaptchaRequired, CaptchaInvalid, MfaUnavailable,
        OidcIssuerMismatch, OidcTokenInvalid, OperationUnsupported,
        PasswordPolicyViolation, PasswordReused, CurrentPasswordInvalid, IdentifierInUse, LastVerifiedIdentifier, LastLoginMethod, AccountInUse,
        ConnectorStateInvalid, ConnectorDenied, BindingConflict, BindingExpired,
        DirectoryHasMembers, DirectoryDepthExceeded, DirectoryCycle, DirectoryAdministratorProtected, DirectoryTransitionInvalid,
        ConnectionNotEnabled, ConnectionRequired, ConnectionReauthRequired, ConnectionScopeInsufficient, ConnectionFlowStateInvalid, ConnectionDenied,
        ConnectionAddressNotAllowed
    });

    /// <summary>成组登记本组件错误码；失败撤销已登记项，返回可交给 ctx.Effect 的幂等释放句柄。</summary>
    public static IDisposable Register(ErrorCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var registrations = new List<IDisposable>();
        try
        {
            foreach (var code in All) registrations.Add(catalog.Register(code));
            return new Registration(registrations);
        }
        catch
        {
            foreach (var registration in registrations.AsEnumerable().Reverse()) registration.Dispose();
            throw;
        }
    }

    private static ErrorCode Protocol(string code, int status, string titleZh, string messageZh, string titleEn, string messageEn, bool retryable = false) =>
        ErrorCode.Protocol(code, status, Owner,
            new Dictionary<string, string> { ["zh-CN"] = titleZh, ["en"] = titleEn },
            new Dictionary<string, string> { ["zh-CN"] = messageZh, ["en"] = messageEn }, retryable);

    private static ErrorCode Business(string code, int status, string titleZh, string messageZh, string titleEn, string messageEn) =>
        ErrorCode.Business(code, status, Owner,
            new Dictionary<string, string> { ["zh-CN"] = titleZh, ["en"] = titleEn },
            new Dictionary<string, string> { ["zh-CN"] = messageZh, ["en"] = messageEn });

    private sealed class Registration(List<IDisposable> entries) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            foreach (var entry in entries.AsEnumerable().Reverse()) entry.Dispose();
        }
    }
}
