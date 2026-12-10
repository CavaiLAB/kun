using Kun.Authorization.Rbac.Abstractions;
using Kun.Core.MultiTenancy;
using Kun.Errors;

namespace Kun.Authorization.Rbac;

internal sealed class PlatformRoleAccess(SuperadminBypassService bypass, PostgresPlatformRoleStore? store, ITenantContext tenant) : IPlatformRoleAccess
{
    public ValueTask<IReadOnlyList<string>> AllowedAsync(AuthorizationSubject subject, IReadOnlyCollection<string> permissions, CancellationToken cancellationToken = default) =>
        bypass.AllowedPlatformAsync(subject, permissions, cancellationToken, includePlatformGrants: true);

    public ValueTask<PermissionDecision> AuthorizeAsync(SuperadminAccess access, CancellationToken cancellationToken = default) =>
        access.TenantId is null
            ? bypass.AuthorizeCoreAsync(access, includePlatformGrants: true, cancellationToken)
            : ValueTask.FromResult(new PermissionDecision(false, "platform_scope_required", []));

    public async Task<IReadOnlyList<PlatformRoleGrant>> ListAsync(AuthorizationSubject actor, CancellationToken cancellationToken = default) =>
        await (await RequireAdminAsync(actor, cancellationToken).ConfigureAwait(false)).ListGrantsAsync(cancellationToken).ConfigureAwait(false);

    public async Task SaveAsync(AuthorizationSubject actor, PlatformRoleGrant role, CancellationToken cancellationToken = default)
    {
        var platform = await RequireAdminAsync(actor, cancellationToken).ConfigureAwait(false);
        if (role.Permissions is null || (await bypass.AllowedPlatformAsync(actor, role.Permissions, cancellationToken).ConfigureAwait(false)).Count !=
            role.Permissions.Distinct(StringComparer.Ordinal).Count())
            throw new ErrorException(new Error(PlatformErrors.InputInvalid) { Pointer = "#/permissions" });
        await platform.SaveGrantAsync(role, actor.Id, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PostgresPlatformRoleStore> RequireAdminAsync(AuthorizationSubject actor, CancellationToken ct)
    {
        if (store is null || tenant.TenantId is not null || actor.TenantId is not null || actor.Kind != "user" ||
            !await store.IsSuperadminAsync(actor.Id, ct).ConfigureAwait(false))
            throw new ErrorException(new Error(PlatformErrors.AuthzDenied));
        return store;
    }
}
