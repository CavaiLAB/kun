namespace Kun.Authorization.Rbac.Abstractions;

/// <summary>平台角色在平台范围内的授权与管理端口。</summary>
public interface IPlatformRoleAccess
{
    /// <summary>返回当前主体可用的已登记权限点，供导航使用。</summary>
    ValueTask<IReadOnlyList<string>> AllowedAsync(AuthorizationSubject subject, IReadOnlyCollection<string> permissions, CancellationToken cancellationToken = default);
    /// <summary>判定一次平台操作，放行前记录平台审计。</summary>
    ValueTask<PermissionDecision> AuthorizeAsync(SuperadminAccess access, CancellationToken cancellationToken = default);
    /// <summary>由平台超管读取可配置的平台角色。</summary>
    Task<IReadOnlyList<PlatformRoleGrant>> ListAsync(AuthorizationSubject actor, CancellationToken cancellationToken = default);
    /// <summary>由平台超管替换角色的权限和成员，空成员列表可撤销现有成员。</summary>
    Task SaveAsync(AuthorizationSubject actor, PlatformRoleGrant role, CancellationToken cancellationToken = default);
}

/// <summary>平台角色的权限点与用户主体。</summary>
public sealed record PlatformRoleGrant(string Code, string[] Permissions, string[] Members);
