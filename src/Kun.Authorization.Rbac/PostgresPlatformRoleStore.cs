using Kun.Authorization.Rbac.Abstractions;
using Kun.Core.MultiTenancy;
using Kun.EntityFrameworkCore;
using Kun.Errors;
using Microsoft.EntityFrameworkCore;

namespace Kun.Authorization.Rbac;

// 平台角色行（tenant_id 为 null）只经专用平台授权登录读写：普通租户凭据在 FORCE RLS 下看不到、也写不进这些行。
// 授予平台超管属 humanOnly 管理操作（PRD 7.5 Agent 契约），本类只供平台运营流程与测试引导，不对 HTTP 直接暴露。
internal sealed class PostgresPlatformRoleStore(IDataService data, ITenantContext tenant, string platformRole)
{
    internal async Task ValidateAsync(CancellationToken ct)
    {
        using var neutral = tenant.BeginScope(null);
        await using var session = await data.OpenAsync<PlatformAuthzDbContext>(ct).ConfigureAwait(false);
        await session.Context.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await AuthzPlatformAccess.ValidateConnectionAsync(session.Context.Database.GetDbConnection(), platformRole, ct).ConfigureAwait(false);
    }

    // 平台超管只授予人类用户；写入必须在无租户上下文的平台运营流程中进行，不能从某个租户的请求里顺手提升。
    internal Task AssignSuperadminAsync(string userId, string actor, CancellationToken ct, DateTimeOffset? validFrom = null, DateTimeOffset? validTo = null)
    {
        Identifier(userId);
        if (validFrom is not null && validTo <= validFrom) throw new ErrorException(new Error(PlatformErrors.InputInvalid));
        return Write(actor, async db =>
        {
            var role = await db.Roles.SingleOrDefaultAsync(row => row.Code == PlatformRoles.Superadmin, ct).ConfigureAwait(false);
            if (role is null) db.Roles.Add(role = new AuthzRoleRow { TenantId = null, Code = PlatformRoles.Superadmin, Builtin = true });
            var existing = await db.RoleAssignments.SingleOrDefaultAsync(row => row.RoleId == role.Id && row.SubjectType == "user" && row.SubjectId == userId, ct).ConfigureAwait(false);
            if (existing is null) db.RoleAssignments.Add(existing = new RoleAssignmentRow { TenantId = null, RoleId = role.Id, SubjectType = "user", SubjectId = userId });
            existing.ValidFrom = validFrom?.ToUniversalTime(); existing.ValidTo = validTo?.ToUniversalTime(); existing.AssignedBy = actor;
        }, ct);
    }

    // 内置平台角色在首次授予时创建，撤销最后一个授予也保留。它同时标记安装已初始化。
    internal async Task<bool> AnySuperadminAsync(CancellationToken ct)
    {
        using var neutral = tenant.BeginScope(null);
        await using var session = await data.OpenAsync<PlatformAuthzDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await AuthzPlatformAccess.ValidateConnectionAsync(db.Database.GetDbConnection(), platformRole, ct).ConfigureAwait(false);
        return await db.Roles.AsNoTracking().AnyAsync(role => role.Code == PlatformRoles.Superadmin, ct).ConfigureAwait(false);
    }

    // 首个平台超管的一次性引导（S1-DEP-011，R150 ③）：与授予同一把平台角色锁、同一个事务里先确认库里没有任何平台超管授予（不论有效期），再授予。
    // 已有任何授予即不改动、返回 false，所以引导入口不能拿来给第二个人提权；之后的授予与撤销仍走平台运营流程。
    internal async Task<bool> AssignFirstSuperadminAsync(Func<CancellationToken, Task<string>> createSubject, string actor, CancellationToken ct)
    {
        var assigned = false;
        await Write(actor, async db =>
        {
            var role = await db.Roles.SingleOrDefaultAsync(row => row.Code == PlatformRoles.Superadmin, ct).ConfigureAwait(false);
            if (role is not null) return;
            var userId = await createSubject(ct).ConfigureAwait(false);
            Identifier(userId);
            db.Roles.Add(role = new AuthzRoleRow { TenantId = null, Code = PlatformRoles.Superadmin, Builtin = true });
            db.RoleAssignments.Add(new RoleAssignmentRow { TenantId = null, RoleId = role.Id, SubjectType = "user", SubjectId = userId, AssignedBy = actor });
            assigned = true;
        }, ct).ConfigureAwait(false);
        return assigned;
    }

    internal async Task<bool> RevokeSuperadminAsync(string userId, string actor, CancellationToken ct)
    {
        Identifier(userId); var removed = false;
        await Write(actor, async db =>
        {
            var assignment = await (from row in db.RoleAssignments
                                    join role in db.Roles on row.RoleId equals role.Id
                                    where role.Code == PlatformRoles.Superadmin && row.SubjectType == "user" && row.SubjectId == userId
                                    select row).SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (assignment is null) return;
            db.RoleAssignments.Remove(assignment); removed = true;
        }, ct).ConfigureAwait(false);
        return removed;
    }

    // 旁路判定时调用方可能处在目标租户的上下文中；读取平台行须临时退到无租户上下文，退出后恢复原上下文。
    internal async Task<bool> IsSuperadminAsync(string userId, CancellationToken ct)
    {
        Identifier(userId); var now = DateTimeOffset.UtcNow;
        using var neutral = tenant.BeginScope(null);
        await using var session = await data.OpenAsync<PlatformAuthzDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await AuthzPlatformAccess.ValidateConnectionAsync(db.Database.GetDbConnection(), platformRole, ct).ConfigureAwait(false);
        return await (from assignment in db.RoleAssignments.AsNoTracking()
                      join role in db.Roles.AsNoTracking() on assignment.RoleId equals role.Id
                      where role.Code == PlatformRoles.Superadmin && assignment.SubjectType == "user" && assignment.SubjectId == userId &&
                          (assignment.ValidFrom == null || assignment.ValidFrom <= now) && (assignment.ValidTo == null || assignment.ValidTo > now)
                      select assignment.Id).AnyAsync(ct).ConfigureAwait(false);
    }

    internal async Task<AuthzRoleRow[]> AssignedRolesAsync(string subject, CancellationToken ct)
    {
        Identifier(subject);
        await using var session = await data.OpenAsync<PlatformAuthzDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await AuthzPlatformAccess.ValidateConnectionAsync(db.Database.GetDbConnection(), platformRole, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        return await (from assignment in db.RoleAssignments.AsNoTracking()
                      join role in db.Roles.AsNoTracking() on assignment.RoleId equals role.Id
                      where assignment.SubjectType == "user" && assignment.SubjectId == subject &&
                            role.Code != PlatformRoles.Superadmin &&
                            (assignment.ValidFrom == null || assignment.ValidFrom <= now) &&
                            (assignment.ValidTo == null || assignment.ValidTo > now)
                      orderby role.Code
                      select role).ToArrayAsync(ct).ConfigureAwait(false);
    }

    internal async Task<IReadOnlyList<PlatformRoleGrant>> ListGrantsAsync(CancellationToken ct)
    {
        await using var session = await data.OpenAsync<PlatformAuthzDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await AuthzPlatformAccess.ValidateConnectionAsync(db.Database.GetDbConnection(), platformRole, ct).ConfigureAwait(false);
        var roles = await db.Roles.AsNoTracking().Where(row => !row.Builtin).OrderBy(row => row.Code).ToArrayAsync(ct).ConfigureAwait(false);
        var members = await db.RoleAssignments.AsNoTracking().Where(row => row.SubjectType == "user")
            .Select(row => new { row.RoleId, row.SubjectId }).ToArrayAsync(ct).ConfigureAwait(false);
        var byRole = members.ToLookup(row => row.RoleId, row => row.SubjectId);
        return roles.Select(row => new PlatformRoleGrant(row.Code, row.PlatformPermissions,
            byRole[row.Id].Order(StringComparer.Ordinal).ToArray())).ToArray();
    }

    internal Task SaveGrantAsync(PlatformRoleGrant grant, string actor, CancellationToken ct)
    {
        if (grant.Code is not { Length: > 9 and <= 128 } code || !code.StartsWith("platform.", StringComparison.Ordinal) ||
            code.Any(c => !(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '-' or '_')) ||
            code == PlatformRoles.Superadmin || grant.Permissions is not { Length: <= 256 } ||
            grant.Permissions.Any(permission => !PermissionCode.IsValid(permission)) || grant.Members is not { Length: <= 256 })
            throw new ErrorException(new Error(PlatformErrors.InputInvalid));
        foreach (var member in grant.Members) Identifier(member);

        return Write(actor, async db =>
        {
            var role = await db.Roles.SingleOrDefaultAsync(row => row.Code == code, ct).ConfigureAwait(false);
            if (role?.Builtin == true) throw new ErrorException(new Error(PlatformErrors.AuthzDenied));
            if (role is null) db.Roles.Add(role = new AuthzRoleRow { Code = code });
            role.PlatformPermissions = grant.Permissions.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var current = await db.RoleAssignments.Where(row => row.RoleId == role.Id && row.SubjectType == "user")
                .ToDictionaryAsync(row => row.SubjectId, StringComparer.Ordinal, ct).ConfigureAwait(false);
            var desired = grant.Members.ToHashSet(StringComparer.Ordinal);
            db.RoleAssignments.RemoveRange(current.Where(row => !desired.Contains(row.Key)).Select(row => row.Value));
            foreach (var member in desired.Where(member => !current.ContainsKey(member)))
            {
                db.RoleAssignments.Add(new RoleAssignmentRow
                {
                    RoleId = role.Id,
                    SubjectType = "user",
                    SubjectId = member,
                    AssignedBy = actor
                });
            }
        }, ct);
    }

    private async Task Write(string actor, Func<PlatformAuthzDbContext, Task> update, CancellationToken ct)
    {
        Identifier(actor);
        if (tenant.TenantId is not null) throw new ErrorException(new Error(PlatformErrors.AuthzDenied));
        await using var session = await data.OpenAsync<PlatformAuthzDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await AuthzPlatformAccess.ValidateConnectionAsync(db.Database.GetDbConnection(), platformRole, ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"authz-platform-roles"}, 0))", ct).ConfigureAwait(false);
        await update(db).ConfigureAwait(false);
        if (tenant.TenantId is not null) throw new ErrorException(new Error(PlatformErrors.AuthzDenied));
        await session.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static void Identifier(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 200 || value.Any(char.IsControl)) throw new ErrorException(new Error(PlatformErrors.InputInvalid));
    }
}
