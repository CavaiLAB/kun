namespace Kun.Identity.Server;

/// <summary>账号会话有效性：账号 Cookie 与 refresh 授权前由协议端点调用，宿主自带账号服务时不装配。</summary>
internal interface IAccountSessionValidator
{
    /// <summary>会话、Person、Membership 与租户都仍可登录时返回当前身份修订，否则 null。</summary>
    Task<AccountValidation?> ValidateAsync(Guid sessionId, Guid personId, Guid? membershipId, CancellationToken ct);
}

/// <summary>校验通过时的最新事实，协议端点用它覆盖 Cookie 里的旧修订。</summary>
/// <summary>账号会话仍有效时的事实：当前修订、所属租户与成员，以及该身份的显示名（成员显示名；平台身份取自然人显示名），只进 id_token。</summary>
internal sealed record AccountValidation(long IdentityRevision, Guid? TenantId, Guid? MembershipId, string? DisplayName = null);
