using System.Security.Cryptography;
using Kun.Identity.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

internal sealed record SubjectAuthorizeInput(
    string[]? MenuIds,
    string[]? ButtonIds,
    string[]? ColumnIds,
    string[]? FormIds,
    string[]? DataSchemeIds,
    string[]? AgentServiceIds,
    string[]? AppCodes = null);

internal sealed record SaveAppRoleGrantInput(
    Guid RoleId,
    bool AppAuthorized,
    string[]? MenuCodes,
    string[]? ButtonCodes,
    string[]? AgentServiceIds = null);

internal sealed record AppPermissionsSnapshotView(
    string AppCode,
    string Subject,
    string Account,
    string DisplayName,
    string? TenantId,
    string? TenantName,
    string? MembershipId,
    long IdentityRevision,
    bool IsAdministrator,
    string[] Menus,
    string[] Buttons);

internal sealed partial class OrgConsoleService
{
    private static readonly string[] AdminScopeTags = ["管理员"];
    private static readonly string[] RoleScopeTags = ["角色"];
    private static readonly string[] PositionScopeTags = ["岗位"];

    internal static string GrantKey(string subjectType, Guid subjectId) =>
        subjectType + ":" + subjectId.ToString("D");

    internal static int CountNonDirectoryMenus(IReadOnlyList<OrgMenuItem> menus, IReadOnlyCollection<string> selectedMenuIds)
    {
        var set = selectedMenuIds.ToHashSet(StringComparer.Ordinal);
        return menus.Count(m => m.Enabled && m.Type != 1 && set.Contains(m.Id));
    }

    private static void SeedStandardActions(OrgRbacDocument doc)
    {
        var builtins = new (string Code, string Name, string Desc, int Order)[]
        {
            ("btn_add", "新增", "打开新建表单或创建数据记录", 1),
            ("btn_edit", "编辑", "修改当前选中数据记录", 2),
            ("btn_detail", "详情", "查看当前记录只读详情", 3),
            ("btn_remove", "删除", "删除单条数据记录", 4),
            ("btn_batchRemove", "批量删除", "批量删除当前勾选的多条记录", 5),
            ("btn_import", "导入", "从模板文件批量导入数据", 6),
            ("btn_export", "导出", "按条件导出数据文件", 7),
            ("btn_download", "下载", "下载附件或模板制品", 8),
            ("btn_approve", "审批", "执行审核批准或驳回操作", 9),
            ("btn_refresh", "刷新", "重新加载当前列表数据", 10)
        };
        foreach (var item in builtins)
        {
            if (doc.Actions.All(a => !string.Equals(a.Code, item.Code, StringComparison.OrdinalIgnoreCase)))
                doc.Actions.Add(new(Guid.CreateVersion7(), item.Name, item.Code, true, item.Desc, item.Order));
        }
    }

    internal Task<object> ActionsAsync(Guid tenant, string? q, string? type, int offset, int limit, CancellationToken ct) =>
        ReadAsync<object>(tenant, async db =>
        {
            var doc = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([tenant.ToString("D")], ct).ConfigureAwait(false));
            IEnumerable<OrgActionItem> items = doc.Actions
                .OrderByDescending(x => x.IsSystem)
                .ThenBy(x => x.SortOrder)
                .ThenBy(x => x.Code);

            if (type == "system") items = items.Where(x => x.IsSystem);
            else if (type == "custom") items = items.Where(x => !x.IsSystem);

            if (!string.IsNullOrWhiteSpace(q))
            {
                var kw = q.Trim();
                items = items.Where(x =>
                    x.Name.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    x.Code.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    x.Description.Contains(kw, StringComparison.OrdinalIgnoreCase));
            }

            var all = items.ToArray();
            return new
            {
                total = all.Length,
                items = all.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 200)).ToArray()
            };
        }, ct);

    internal Task<OrgActionItem> SaveActionAsync(Guid tenant, string actor, Guid? id, OrgActionInput input, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, id is null ? "action.created" : "action.updated", (_, doc) =>
        {
            var old = id is null ? null : doc.Actions.SingleOrDefault(x => x.Id == id) ?? throw Missing();
            if (old is { IsSystem: true }) throw Invalid();
            var name = Required(input.Name, 50);
            var code = Code(input.Code);
            if (doc.Actions.Any(x => x.Id != id && string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase)))
                throw Conflict();

            var item = new OrgActionItem(
                old?.Id ?? Guid.CreateVersion7(),
                name,
                code,
                false,
                OptionalText(input.Description, 500) ?? "",
                input.SortOrder ?? old?.SortOrder ?? 100);

            if (old is null) doc.Actions.Add(item);
            else doc.Actions[doc.Actions.IndexOf(old)] = item;
            return Task.FromResult(item);
        }, ct);

    internal Task<bool> DeleteActionAsync(Guid tenant, string actor, Guid id, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, "action.deleted", (_, doc) =>
        {
            var old = doc.Actions.SingleOrDefault(x => x.Id == id) ?? throw Missing();
            if (old.IsSystem) throw Invalid();
            return Task.FromResult(doc.Actions.Remove(old));
        }, ct);

    private async Task<OrgGrantSet> FullUniverseAsync(IdentityDbContext db, OrgRbacDocument doc, CancellationToken ct)
    {
        var enabledApps = doc.Applications.Where(a => a.Enabled).Select(a => a.Code).ToArray();
        var enabledMenus = doc.Menus.Where(m => m.Enabled).ToArray();
        var menuIds = enabledMenus.Select(m => m.Id).ToArray();
        var buttonIds = enabledMenus.SelectMany(m => m.Buttons).Where(b => b.Enabled).Select(b => b.Id.ToString("D")).ToArray();
        var columnIds = enabledMenus.SelectMany(m => m.Columns).Where(c => c.Enabled).Select(c => c.Id.ToString("D")).ToArray();
        var formIds = enabledMenus.SelectMany(m => m.Forms).Where(f => f.Enabled).Select(f => f.Id.ToString("D")).ToArray();
        var schemeIds = enabledMenus.SelectMany(m => m.DataSchemes).Select(s => s.Id.ToString("D")).ToArray();
        var agentRow = await db.Set<AgentServicesConfigRow>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct).ConfigureAwait(false);
        var agents = agentRow is null ? BuiltinServices() : AgentServices(agentRow);
        return new OrgGrantSet(menuIds, buttonIds, columnIds, formIds, schemeIds, agents.Select(a => a.Id).ToArray(), enabledApps);
    }

    private static OrgGrantSet UnionGrants(IEnumerable<OrgGrantSet> sets)
    {
        var menus = new HashSet<string>(StringComparer.Ordinal);
        var buttons = new HashSet<string>(StringComparer.Ordinal);
        var columns = new HashSet<string>(StringComparer.Ordinal);
        var forms = new HashSet<string>(StringComparer.Ordinal);
        var schemes = new HashSet<string>(StringComparer.Ordinal);
        var agents = new HashSet<string>(StringComparer.Ordinal);
        var apps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in sets)
        {
            menus.UnionWith(s.MenuIds ?? []);
            buttons.UnionWith(s.ButtonIds ?? []);
            columns.UnionWith(s.ColumnIds ?? []);
            forms.UnionWith(s.FormIds ?? []);
            schemes.UnionWith(s.DataSchemeIds ?? []);
            agents.UnionWith(s.AgentServiceIds ?? []);
            apps.UnionWith(s.AppCodes ?? []);
        }
        return new([.. menus], [.. buttons], [.. columns], [.. forms], [.. schemes], [.. agents], [.. apps]);
    }

    private static OrgGrantSet IntersectGrants(OrgGrantSet target, OrgGrantSet ceiling) =>
        new(
            (target.MenuIds ?? []).Intersect(ceiling.MenuIds, StringComparer.Ordinal).ToArray(),
            (target.ButtonIds ?? []).Intersect(ceiling.ButtonIds, StringComparer.Ordinal).ToArray(),
            (target.ColumnIds ?? []).Intersect(ceiling.ColumnIds, StringComparer.Ordinal).ToArray(),
            (target.FormIds ?? []).Intersect(ceiling.FormIds, StringComparer.Ordinal).ToArray(),
            (target.DataSchemeIds ?? []).Intersect(ceiling.DataSchemeIds, StringComparer.Ordinal).ToArray(),
            (target.AgentServiceIds ?? []).Intersect(ceiling.AgentServiceIds, StringComparer.Ordinal).ToArray(),
            ceiling.AppCodes is null
                ? (target.AppCodes ?? [])
                : (target.AppCodes ?? []).Intersect(ceiling.AppCodes, StringComparer.OrdinalIgnoreCase).ToArray());

    private static OrgGrantSet NormalizeGrantHierarchy(OrgRbacDocument doc, OrgGrantSet raw)
    {
        var menuById = doc.Menus.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var selectedMenus = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in raw.MenuIds ?? [])
        {
            if (!menuById.TryGetValue(id, out var m) || !m.Enabled) continue;
            selectedMenus.Add(m.Id);
            var cursor = m.ParentId;
            while (!string.IsNullOrEmpty(cursor) && menuById.TryGetValue(cursor, out var parent))
            {
                selectedMenus.Add(parent.Id);
                cursor = parent.ParentId;
            }
        }

        var validButtons = new HashSet<string>(StringComparer.Ordinal);
        var validColumns = new HashSet<string>(StringComparer.Ordinal);
        var validForms = new HashSet<string>(StringComparer.Ordinal);
        var validSchemes = new HashSet<string>(StringComparer.Ordinal);
        var derivedApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mid in selectedMenus)
        {
            var m = menuById[mid];
            if (!string.IsNullOrWhiteSpace(m.AppCode)) derivedApps.Add(m.AppCode);
            foreach (var b in m.Buttons.Where(x => x.Enabled)) validButtons.Add(b.Id.ToString("D"));
            foreach (var c in m.Columns.Where(x => x.Enabled)) validColumns.Add(c.Id.ToString("D"));
            foreach (var f in m.Forms.Where(x => x.Enabled)) validForms.Add(f.Id.ToString("D"));
            foreach (var s in m.DataSchemes) validSchemes.Add(s.Id.ToString("D"));
        }

        var validApps = doc.Applications.Select(a => a.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        validApps.Add("mainSystem");
        validApps.Add("dsh_client");
        var normalizedApps = (raw.AppCodes ?? [])
            .Where(validApps.Contains)
            .Union(derivedApps, StringComparer.OrdinalIgnoreCase)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new OrgGrantSet(
            [.. selectedMenus],
            (raw.ButtonIds ?? []).Where(validButtons.Contains).Distinct(StringComparer.Ordinal).ToArray(),
            (raw.ColumnIds ?? []).Where(validColumns.Contains).Distinct(StringComparer.Ordinal).ToArray(),
            (raw.FormIds ?? []).Where(validForms.Contains).Distinct(StringComparer.Ordinal).ToArray(),
            (raw.DataSchemeIds ?? []).Where(validSchemes.Contains).Distinct(StringComparer.Ordinal).ToArray(),
            (raw.AgentServiceIds ?? []).Distinct(StringComparer.Ordinal).ToArray(),
            normalizedApps);
    }

    private static OrgGrantSet EffectiveOrgAvailable(
        Guid orgId,
        IReadOnlyDictionary<Guid, OrganizationRow> orgsById,
        OrgRbacDocument doc,
        OrgGrantSet universe)
    {
        if (!orgsById.TryGetValue(orgId, out var org)) return universe;
        var key = GrantKey("org", orgId);
        var boundOrgRoles = doc.Roles
            .Where(r => r.Category == "org" && r.Bindings.Any(b => b.TargetType == "org" && b.TargetId == orgId))
            .Select(r => doc.Grants.GetValueOrDefault(GrantKey("role", r.Id)) ?? OrgGrantSet.Empty)
            .ToArray();

        if (doc.Grants.TryGetValue(key, out var explicitOrgGrant))
            return UnionGrants([explicitOrgGrant, .. boundOrgRoles]);

        // 未显式限制过的组织节点：沿父级天花板继承（根组织默认全集），确保首次打开子级即可直接授权，一旦上级显式配置立即生效收敛
        if (org.ParentId is { } pid)
            return UnionGrants([EffectiveOrgAvailable(pid, orgsById, doc, universe), .. boundOrgRoles]);

        return universe;
    }

    private static OrgGrantSet EffectivePosAvailable(
        Guid posId,
        IReadOnlyDictionary<Guid, PositionRow> posById,
        IReadOnlyDictionary<Guid, OrganizationRow> orgsById,
        OrgRbacDocument doc,
        OrgGrantSet universe)
    {
        if (!posById.TryGetValue(posId, out var pos)) return universe;
        var key = GrantKey("position", posId);
        var boundPosRoles = doc.Roles
            .Where(r => r.Category == "position" && r.Bindings.Any(b => b.TargetType == "position" && b.TargetId == posId))
            .Select(r => doc.Grants.GetValueOrDefault(GrantKey("role", r.Id)) ?? OrgGrantSet.Empty)
            .ToArray();

        if (doc.Grants.TryGetValue(key, out var explicitPosGrant))
            return UnionGrants([explicitPosGrant, .. boundPosRoles]);

        if (pos.ParentId is { } parentPosId)
            return UnionGrants([EffectivePosAvailable(parentPosId, posById, orgsById, doc, universe), .. boundPosRoles]);

        return UnionGrants([EffectiveOrgAvailable(pos.OrganizationId, orgsById, doc, universe), .. boundPosRoles]);
    }

    private async Task<OrgGrantSet> ComputeSubjectCeilingAsync(
        IdentityDbContext db,
        OrgRbacDocument doc,
        string subjectType,
        Guid subjectId,
        CancellationToken ct)
    {
        var universe = await FullUniverseAsync(db, doc, ct).ConfigureAwait(false);
        if (subjectType is "role" or "permissionGroup") return universe;

        var orgs = await db.Set<OrganizationRow>().AsNoTracking().ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
        if (subjectType == "org")
        {
            if (!orgs.TryGetValue(subjectId, out var org)) throw Missing();
            return org.ParentId is { } parentOrgId
                ? IntersectGrants(EffectiveOrgAvailable(parentOrgId, orgs, doc, universe), universe)
                : universe;
        }

        if (subjectType == "position")
        {
            var positions = await db.Set<PositionRow>().AsNoTracking().ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
            if (!positions.TryGetValue(subjectId, out var pos)) throw Missing();
            var rawCeiling = pos.ParentId is { } parentPosId
                ? EffectivePosAvailable(parentPosId, positions, orgs, doc, universe)
                : EffectiveOrgAvailable(pos.OrganizationId, orgs, doc, universe);
            return IntersectGrants(rawCeiling, universe);
        }

        throw Invalid();
    }

    private async Task PruneCascadingGrantsAsync(IdentityDbContext db, OrgRbacDocument doc, CancellationToken ct)
    {
        var universe = await FullUniverseAsync(db, doc, ct).ConfigureAwait(false);
        var orgs = await db.Set<OrganizationRow>().AsNoTracking().OrderBy(x => x.Depth).ToArrayAsync(ct).ConfigureAwait(false);
        var orgById = orgs.ToDictionary(x => x.Id);

        foreach (var org in orgs.Where(o => o.ParentId is not null))
        {
            var key = GrantKey("org", org.Id);
            if (!doc.Grants.TryGetValue(key, out var current)) continue;
            var ceiling = EffectiveOrgAvailable(org.ParentId!.Value, orgById, doc, universe);
            doc.Grants[key] = NormalizeGrantHierarchy(doc, IntersectGrants(current, ceiling));
        }

        var positions = await db.Set<PositionRow>().AsNoTracking().OrderBy(x => x.Depth).ToArrayAsync(ct).ConfigureAwait(false);
        var posById = positions.ToDictionary(x => x.Id);
        foreach (var pos in positions)
        {
            var key = GrantKey("position", pos.Id);
            if (!doc.Grants.TryGetValue(key, out var current)) continue;
            var ceiling = pos.ParentId is { } parentPosId
                ? EffectivePosAvailable(parentPosId, posById, orgById, doc, universe)
                : EffectiveOrgAvailable(pos.OrganizationId, orgById, doc, universe);
            doc.Grants[key] = NormalizeGrantHierarchy(doc, IntersectGrants(current, ceiling));
        }
    }

    internal Task<object> GetSubjectAuthorizeAsync(Guid tenant, string subjectType, Guid subjectId, CancellationToken ct) =>
        ReadAsync<object>(tenant, async db =>
        {
            if (subjectType is not ("org" or "position" or "role" or "permissionGroup")) throw Invalid();
            var tenantKey = tenant.ToString("D");
            var doc = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([tenantKey], ct).ConfigureAwait(false));
            await EnsureSubjectExistsAsync(db, doc, subjectType, subjectId, ct).ConfigureAwait(false);

            var ceiling = await ComputeSubjectCeilingAsync(db, doc, subjectType, subjectId, ct).ConfigureAwait(false);
            var current = doc.Grants.GetValueOrDefault(GrantKey(subjectType, subjectId)) ?? OrgGrantSet.Empty;
            var maxPermissions = await SubjectMaxPermissionsAsync(db, doc, tenantKey, subjectType, subjectId, ct).ConfigureAwait(false);
            var agentRow = await db.Set<AgentServicesConfigRow>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct).ConfigureAwait(false);
            var agents = agentRow is null ? BuiltinServices() : AgentServices(agentRow);

            return new
            {
                subjectType,
                subjectId,
                grant = current,
                ceiling,
                maxPermissions,
                applications = doc.Applications.OrderBy(a => a.SortOrder).ThenBy(a => a.Code, StringComparer.Ordinal).ToArray(),
                menus = doc.Menus.Where(m => m.Enabled).OrderBy(m => m.SortOrder).ThenBy(m => m.Name).ToArray(),
                agentServices = agents
            };
        }, ct);

    internal Task<object> SaveSubjectAuthorizeAsync(Guid tenant, string actor, string subjectType, Guid subjectId, SubjectAuthorizeInput input, CancellationToken ct) =>
        EditRbacAsync<object>(tenant, actor, "authorize.saved", async (db, doc) =>
        {
            if (subjectType is not ("org" or "position" or "role" or "permissionGroup")) throw Invalid();
            var tenantKey = tenant.ToString("D");
            await EnsureSubjectExistsAsync(db, doc, subjectType, subjectId, ct).ConfigureAwait(false);

            var ceiling = await ComputeSubjectCeilingAsync(db, doc, subjectType, subjectId, ct).ConfigureAwait(false);
            var requested = new OrgGrantSet(
                input.MenuIds ?? [],
                input.ButtonIds ?? [],
                input.ColumnIds ?? [],
                input.FormIds ?? [],
                input.DataSchemeIds ?? [],
                input.AgentServiceIds ?? [],
                input.AppCodes);

            var normalized = NormalizeGrantHierarchy(doc, IntersectGrants(NormalizeGrantHierarchy(doc, requested), ceiling));
            var maxPermissions = await SubjectMaxPermissionsAsync(db, doc, tenantKey, subjectType, subjectId, ct).ConfigureAwait(false);
            var truncated = false;

            if (maxPermissions is { } cap)
            {
                var nonDirSelected = doc.Menus
                    .Where(m => m.Enabled && m.Type != 1 && normalized.MenuIds.Contains(m.Id))
                    .OrderBy(m => m.SortOrder)
                    .Select(m => m.Id)
                    .ToArray();
                if (nonDirSelected.Length > cap)
                {
                    truncated = true;
                    var allowedNonDir = nonDirSelected.Take(cap).ToHashSet(StringComparer.Ordinal);
                    var dirIds = doc.Menus.Where(m => m.Type == 1 && normalized.MenuIds.Contains(m.Id)).Select(m => m.Id);
                    var cappedMenus = allowedNonDir.Concat(dirIds).ToArray();
                    normalized = NormalizeGrantHierarchy(doc, normalized with { MenuIds = cappedMenus });
                }
            }

            doc.Grants[GrantKey(subjectType, subjectId)] = normalized;

            // 同步旧 Role.MenuIds / ActionCodes 兼容投影
            if (subjectType == "role")
            {
                var rIdx = doc.Roles.FindIndex(r => r.Id == subjectId);
                if (rIdx >= 0)
                {
                    var role = doc.Roles[rIdx];
                    var buttonCodeSet = doc.Menus
                        .SelectMany(m => m.Buttons)
                        .Where(b => normalized.ButtonIds.Contains(b.Id.ToString("D")))
                        .Select(b => b.Code)
                        .Distinct(StringComparer.Ordinal)
                        .ToArray();
                    doc.Roles[rIdx] = role with { MenuIds = normalized.MenuIds, ActionCodes = buttonCodeSet };
                }
            }

            if (subjectType is "org" or "position" ||
                (subjectType == "role" && doc.Roles.FirstOrDefault(r => r.Id == subjectId)?.Category is "org" or "position"))
            {
                await PruneCascadingGrantsAsync(db, doc, ct).ConfigureAwait(false);
            }

            if (subjectType == "permissionGroup")
            {
                var group = doc.PermissionGroups.FirstOrDefault(g => g.Id == subjectId);
                if (group is { Members.Count: > 0 })
                    await ApplyPermissionGroupGrantsToTargetsAsync(db, doc, normalized, group.Members, ct).ConfigureAwait(false);
            }

            return new
            {
                subjectType,
                subjectId,
                grant = normalized,
                truncated,
                maxPermissions,
                message = truncated ? $"部分保存成功，超出权限基数上限（{maxPermissions}）的菜单已被自动截断。" : "权限配置已保存。"
            };
        }, ct);

    private static async Task EnsureSubjectExistsAsync(IdentityDbContext db, OrgRbacDocument doc, string subjectType, Guid subjectId, CancellationToken ct)
    {
        var ok = subjectType switch
        {
            "org" => await db.Set<OrganizationRow>().AnyAsync(x => x.Id == subjectId, ct).ConfigureAwait(false),
            "position" => await db.Set<PositionRow>().AnyAsync(x => x.Id == subjectId, ct).ConfigureAwait(false),
            "role" => doc.Roles.Any(x => x.Id == subjectId),
            "permissionGroup" => doc.PermissionGroups.Any(x => x.Id == subjectId),
            _ => false
        };
        if (!ok) throw Missing();
    }

    private static async Task<int?> SubjectMaxPermissionsAsync(IdentityDbContext db, OrgRbacDocument doc, string tenantKey, string subjectType, Guid subjectId, CancellationToken ct)
    {
        if (subjectType == "role")
        {
            var role = doc.Roles.FirstOrDefault(r => r.Id == subjectId);
            return role is { Category: "user", IsCondition: true } && (role.ConstraintTypes ?? []).Contains("cardinality")
                ? role.MaxPermissions
                : null;
        }
        if (subjectType == "position")
        {
            var meta = await db.Set<OrgPositionMetaRow>().AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantKey && x.PositionId == subjectId, ct).ConfigureAwait(false);
            if (meta is null) return null;
            var rules = NormalizeConstraints(System.Text.Json.JsonSerializer.Deserialize<PositionConstraints>(meta.ConstraintsJson, Json));
            return rules.IsCondition == true && (rules.ConstraintTypes ?? []).Contains("cardinality") ? rules.MaxPermissions : null;
        }
        return null;
    }

    // ─────────────── 模块 6：权限集合 ───────────────

    internal Task<object> PermissionGroupsAsync(Guid tenant, string? q, CancellationToken ct) =>
        ReadAsync<object>(tenant, async db =>
        {
            var doc = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([tenant.ToString("D")], ct).ConfigureAwait(false));
            IEnumerable<OrgPermissionGroup> list = doc.PermissionGroups.OrderBy(x => x.SortOrder).ThenByDescending(x => x.CreatedAt);
            if (!string.IsNullOrWhiteSpace(q))
            {
                var kw = q.Trim();
                list = list.Where(x =>
                    x.Name.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    x.Code.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    x.Description.Contains(kw, StringComparison.OrdinalIgnoreCase));
            }
            return new { items = list.ToArray() };
        }, ct);

    internal Task<OrgPermissionGroup> SavePermissionGroupAsync(Guid tenant, string actor, Guid? id, OrgPermissionGroupInput input, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, id is null ? "permission_group.created" : "permission_group.updated", (_, doc) =>
        {
            var old = id is null ? null : doc.PermissionGroups.SingleOrDefault(x => x.Id == id) ?? throw Missing();
            var name = Required(input.Name, 50);
            var code = FlexibleCode(input.Code, "qxjh");
            if (doc.PermissionGroups.Any(x => x.Id != id && (x.Name == name || string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase))))
                throw Conflict();

            var item = new OrgPermissionGroup(
                old?.Id ?? Guid.CreateVersion7(),
                name,
                code,
                Math.Clamp(input.SortOrder ?? old?.SortOrder ?? 0, 0, 999999),
                OptionalText(input.Description, 500) ?? "",
                old?.CreatedAt ?? context.Now,
                old?.Members ?? []);

            if (old is null) doc.PermissionGroups.Add(item);
            else doc.PermissionGroups[doc.PermissionGroups.IndexOf(old)] = item;
            return Task.FromResult(item);
        }, ct);

    internal Task<bool> DeletePermissionGroupAsync(Guid tenant, string actor, Guid id, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, "permission_group.deleted", (_, doc) =>
        {
            var old = doc.PermissionGroups.SingleOrDefault(x => x.Id == id) ?? throw Missing();
            doc.Grants.Remove(GrantKey("permissionGroup", id));
            return Task.FromResult(doc.PermissionGroups.Remove(old));
        }, ct);

    internal Task<OrgPermissionGroup> CopyPermissionGroupAsync(Guid tenant, string actor, Guid id, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, "permission_group.copied", (_, doc) =>
        {
            var source = doc.PermissionGroups.SingleOrDefault(x => x.Id == id) ?? throw Missing();
            var suffix = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3))[..5];
            var newId = Guid.CreateVersion7();
            var copyName = (source.Name.Length > 40 ? source.Name[..40] : source.Name) + ".副本" + suffix;
            var copyCode = (source.Code.Length > 54 ? source.Code[..54] : source.Code) + "." + suffix;
            var clone = new OrgPermissionGroup(newId, copyName, copyCode, source.SortOrder, source.Description, context.Now, []);
            doc.PermissionGroups.Add(clone);
            if (doc.Grants.TryGetValue(GrantKey("permissionGroup", id), out var grant))
                doc.Grants[GrantKey("permissionGroup", newId)] = grant;
            return Task.FromResult(clone);
        }, ct);

    internal Task<OrgPermissionGroup> AuthorizePermissionGroupTargetsAsync(Guid tenant, string actor, Guid id, OrgPermissionGroupTargetsInput input, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, "permission_group.targets_authorized", async (db, doc) =>
        {
            var group = doc.PermissionGroups.SingleOrDefault(x => x.Id == id) ?? throw Missing();
            var rawTargets = (input.Targets ?? []).DistinctBy(t => (t.TargetType, t.TargetId)).ToArray();
            if (rawTargets.Length == 0) throw Invalid();

            var orgs = await db.Set<OrganizationRow>().AsNoTracking().ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
            var positions = await db.Set<PositionRow>().AsNoTracking().ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);

            var resolved = new List<PermissionGroupTarget>(rawTargets.Length);
            foreach (var t in rawTargets)
            {
                var name = t.TargetType switch
                {
                    "org" => orgs.GetValueOrDefault(t.TargetId)?.Name,
                    "position" => positions.GetValueOrDefault(t.TargetId)?.Name,
                    "role" => doc.Roles.FirstOrDefault(r => r.Id == t.TargetId)?.Name,
                    _ => null
                };
                if (name is null) throw Invalid();
                resolved.Add(new PermissionGroupTarget(t.TargetType, t.TargetId, name));
            }

            var updated = group with { Members = resolved };
            doc.PermissionGroups[doc.PermissionGroups.IndexOf(group)] = updated;

            var groupGrant = doc.Grants.GetValueOrDefault(GrantKey("permissionGroup", id)) ?? OrgGrantSet.Empty;
            await ApplyPermissionGroupGrantsToTargetsAsync(db, doc, groupGrant, resolved, ct).ConfigureAwait(false);
            return updated;
        }, ct);

    private static async Task ApplyPermissionGroupGrantsToTargetsAsync(
        IdentityDbContext db,
        OrgRbacDocument doc,
        OrgGrantSet groupGrant,
        IReadOnlyList<PermissionGroupTarget> targets,
        CancellationToken ct)
    {
        var normalized = NormalizeGrantHierarchy(doc, groupGrant);
        if (normalized.MenuIds.Length == 0 && normalized.AgentServiceIds.Length == 0) return;

        var orgs = await db.Set<OrganizationRow>().AsNoTracking().ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
        var positions = await db.Set<PositionRow>().AsNoTracking().ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);

        void MergeInto(string type, Guid targetId)
        {
            var key = GrantKey(type, targetId);
            var existing = doc.Grants.GetValueOrDefault(key) ?? OrgGrantSet.Empty;
            var merged = NormalizeGrantHierarchy(doc, UnionGrants([existing, normalized]));
            doc.Grants[key] = merged;
            if (type == "role")
            {
                var rIdx = doc.Roles.FindIndex(r => r.Id == targetId);
                if (rIdx >= 0)
                {
                    var role = doc.Roles[rIdx];
                    var btnCodes = doc.Menus
                        .SelectMany(m => m.Buttons)
                        .Where(b => merged.ButtonIds.Contains(b.Id.ToString("D")))
                        .Select(b => b.Code)
                        .Distinct(StringComparer.Ordinal)
                        .ToArray();
                    doc.Roles[rIdx] = role with { MenuIds = merged.MenuIds, ActionCodes = btnCodes };
                }
            }
        }

        void BackfillOrgAncestors(Guid orgId)
        {
            var cursor = (Guid?)orgId;
            var guard = 0;
            while (cursor is { } oid && orgs.TryGetValue(oid, out var org) && guard++ < 20)
            {
                // 若祖先组织已经配置过权限上限，或是本次直接授权目标，将集合权限追加补齐
                if (oid == orgId || doc.Grants.ContainsKey(GrantKey("org", oid)))
                    MergeInto("org", oid);
                cursor = org.ParentId;
            }
        }

        foreach (var target in targets)
        {
            if (target.TargetType == "role")
            {
                MergeInto("role", target.TargetId);
            }
            else if (target.TargetType == "org")
            {
                BackfillOrgAncestors(target.TargetId);
            }
            else if (target.TargetType == "position" && positions.TryGetValue(target.TargetId, out var pos))
            {
                MergeInto("position", pos.Id);
                var pCursor = pos.ParentId;
                var guard = 0;
                while (pCursor is { } pid && positions.TryGetValue(pid, out var parentPos) && guard++ < 20)
                {
                    if (doc.Grants.ContainsKey(GrantKey("position", pid)))
                        MergeInto("position", pid);
                    pCursor = parentPos.ParentId;
                }
                BackfillOrgAncestors(pos.OrganizationId);
            }
        }
    }

    // ─────────────── 运行时权限交并集计算与用户权限透视（查看权限） ───────────────

    internal async Task<object> MemberPermissionsAsync(Guid tenant, Guid membershipId, string? scopeType, Guid? scopeId, CancellationToken ct)
    {
        var settings = await context.SystemSettings.ActiveAsync(ct).ConfigureAwait(false);
        var standingEnabled = settings?.Basic.StandingSwitch ?? true;

        return await ReadAsync<object>(tenant, async db =>
        {
            var tenantKey = tenant.ToString("D");
            var member = await db.Memberships.AsNoTracking().SingleOrDefaultAsync(x => x.Id == membershipId && !x.DirectoryDeleted, ct).ConfigureAwait(false)
                ?? throw Missing();
            var person = await db.Persons.AsNoTracking().SingleOrDefaultAsync(x => x.Id == member.PersonId, ct).ConfigureAwait(false);
            var isAdmin = member.IsTenantAdministrator || person?.FirstOperator == true;

            var doc = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([tenantKey], ct).ConfigureAwait(false));
            var universe = await FullUniverseAsync(db, doc, ct).ConfigureAwait(false);
            var agentRow = await db.Set<AgentServicesConfigRow>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct).ConfigureAwait(false);
            var agents = agentRow is null ? BuiltinServices() : AgentServices(agentRow);

            if (isAdmin)
            {
                return new
                {
                    membershipId = member.Id,
                    displayName = member.DisplayName,
                    isAdministrator = true,
                    standingEnabled,
                    scopes = new object[]
                    {
                        new { id = "all", scopeType = "all", label = "全部权限（管理员全量放行）", tags = AdminScopeTags, children = Array.Empty<object>() }
                    },
                    effective = universe,
                    menus = doc.Menus.Where(m => m.Enabled).OrderBy(m => m.SortOrder).ToArray(),
                    agentServices = agents,
                    dataScopePlans = doc.Menus.Where(m => m.Enabled && m.DataSchemes.Count > 0).Select(m => new
                    {
                        menuId = m.Id,
                        menuName = m.Name,
                        allData = true,
                        expression = "全部数据（空间管理员无行级过滤限制）"
                    }).ToArray()
                };
            }

            var relations = await db.Set<MemberRelationRow>().AsNoTracking().Where(r => r.MembershipId == member.Id).ToArrayAsync(ct).ConfigureAwait(false);
            var allOrgs = await db.Set<OrganizationRow>().AsNoTracking().ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
            var orgPaths = allOrgs.Values.ToDictionary(x => x.Id, x => BuildOrgFullPath(x, allOrgs));
            var allPositions = await db.Set<PositionRow>().AsNoTracking().ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);

            var heldPositionIds = relations
                .Where(r => r.PositionId != null && allPositions.ContainsKey(r.PositionId.Value))
                .Select(r => r.PositionId!.Value)
                .Distinct()
                .ToArray();

            var directUserRoles = doc.Roles
                .Where(r => r.Category == "user" && r.Bindings.Any(b => b.TargetType == "member" && b.TargetId == member.Id))
                .ToArray();
            var heldUserRoleIds = directUserRoles.Select(r => r.Id).ToHashSet();
            var heldPosSet = heldPositionIds.ToHashSet();

            var profile = await db.Set<UserProfileRow>().AsNoTracking().SingleOrDefaultAsync(x => x.MembershipId == member.Id, ct).ConfigureAwait(false);
            var ext = ParseProfileExtensions(profile?.Extensions);
            var defaultStandingId = doc.Identities.FirstOrDefault(x => x.Code == "standing.user")?.Id;
            var pcStanding = ext.StandingId ?? defaultStandingId;
            var appStanding = ext.AppStandingId ?? defaultStandingId;

            // 构建左侧查看范围树
            var scopes = new List<object>
            {
                new { id = "all", scopeType = "all", scopeId = (Guid?)null, label = "全部权限", tags = Array.Empty<string>(), children = Array.Empty<object>() }
            };

            var userIdentities = doc.Identities
                .Where(idn => idn.RoleIds.Any(heldUserRoleIds.Contains) || idn.PositionIds.Any(heldPosSet.Contains))
                .ToArray();

            if (standingEnabled && userIdentities.Length > 0)
            {
                var idChildren = userIdentities.Select(idn =>
                {
                    var tags = new List<string>();
                    if (pcStanding == idn.Id) tags.Add("PC");
                    if (appStanding == idn.Id) tags.Add("APP");
                    var leafNodes = new List<object>();
                    foreach (var rid in idn.RoleIds.Where(heldUserRoleIds.Contains))
                    {
                        var r = doc.Roles.First(x => x.Id == rid);
                        leafNodes.Add(new { id = "role:" + r.Id.ToString("D"), scopeType = "role", scopeId = (Guid?)r.Id, label = r.Name, tags = RoleScopeTags, children = Array.Empty<object>() });
                    }
                    foreach (var pid in idn.PositionIds.Where(heldPosSet.Contains))
                    {
                        var p = allPositions[pid];
                        var full = orgPaths.GetValueOrDefault(p.OrganizationId, "") + "/" + p.Name;
                        leafNodes.Add(new { id = "position:" + p.Id.ToString("D"), scopeType = "position", scopeId = (Guid?)p.Id, label = full.TrimStart('/'), tags = PositionScopeTags, children = Array.Empty<object>() });
                    }
                    return (object)new
                    {
                        id = "identity:" + idn.Id.ToString("D"),
                        scopeType = "identity",
                        scopeId = (Guid?)idn.Id,
                        label = idn.Name,
                        tags = tags.ToArray(),
                        children = leafNodes.ToArray()
                    };
                }).ToArray();

                scopes.Add(new { id = "group:identities", scopeType = "group", scopeId = (Guid?)null, label = "所属身份", tags = Array.Empty<string>(), children = idChildren });
            }
            else
            {
                if (heldPositionIds.Length > 0)
                {
                    var posNodes = heldPositionIds.Select(pid =>
                    {
                        var p = allPositions[pid];
                        var full = orgPaths.GetValueOrDefault(p.OrganizationId, "") + "/" + p.Name;
                        return (object)new { id = "position:" + p.Id.ToString("D"), scopeType = "position", scopeId = (Guid?)p.Id, label = full.TrimStart('/'), tags = Array.Empty<string>(), children = Array.Empty<object>() };
                    }).ToArray();
                    scopes.Add(new { id = "group:positions", scopeType = "group", scopeId = (Guid?)null, label = "所属岗位", tags = Array.Empty<string>(), children = posNodes });
                }
                if (directUserRoles.Length > 0)
                {
                    var roleNodes = directUserRoles.Select(r =>
                        (object)new { id = "role:" + r.Id.ToString("D"), scopeType = "role", scopeId = (Guid?)r.Id, label = r.Name, tags = Array.Empty<string>(), children = Array.Empty<object>() }).ToArray();
                    scopes.Add(new { id = "group:roles", scopeType = "group", scopeId = (Guid?)null, label = "所属角色", tags = Array.Empty<string>(), children = roleNodes });
                }
            }

            // 第一步：计算本次查询的有效权限主体集合 PermissionSubjects（组织自身与组织角色不直接进入）
            var effectiveSubjects = new List<(string Type, Guid Id, string Label)>();

            void AddEffectivePositionsAndRoles(IEnumerable<Guid> posIds, IEnumerable<Guid> userRoleIds)
            {
                var pSet = posIds.Distinct().ToArray();
                foreach (var pid in pSet)
                {
                    if (allPositions.TryGetValue(pid, out var p))
                        effectiveSubjects.Add(("position", pid, p.Name));
                    foreach (var posRole in doc.Roles.Where(r => r.Category == "position" && r.Bindings.Any(b => b.TargetType == "position" && b.TargetId == pid)))
                        effectiveSubjects.Add(("role", posRole.Id, posRole.Name));
                }
                foreach (var rid in userRoleIds.Distinct())
                {
                    var r = doc.Roles.FirstOrDefault(x => x.Id == rid);
                    if (r is not null) effectiveSubjects.Add(("role", rid, r.Name));
                }
            }

            if (scopeType == "position" && scopeId is { } targetPosId && heldPosSet.Contains(targetPosId))
            {
                AddEffectivePositionsAndRoles([targetPosId], []);
            }
            else if (scopeType == "role" && scopeId is { } targetRoleId)
            {
                var r = doc.Roles.FirstOrDefault(x => x.Id == targetRoleId);
                if (r is not null) effectiveSubjects.Add(("role", r.Id, r.Name));
            }
            else if (scopeType == "identity" && scopeId is { } targetIdnId)
            {
                var idn = doc.Identities.FirstOrDefault(x => x.Id == targetIdnId);
                if (idn is not null)
                    AddEffectivePositionsAndRoles(heldPositionIds.Intersect(idn.PositionIds), heldUserRoleIds.Intersect(idn.RoleIds));
            }
            else
            {
                // scopeType == "all"：若开启身份管理且当前激活 PC 身份有交集则收敛至激活身份，否则取全集
                var activeIdn = standingEnabled && pcStanding is { } sid
                    ? userIdentities.FirstOrDefault(x => x.Id == sid) ?? userIdentities.FirstOrDefault()
                    : null;
                if (activeIdn is not null)
                    AddEffectivePositionsAndRoles(heldPositionIds.Intersect(activeIdn.PositionIds), heldUserRoleIds.Intersect(activeIdn.RoleIds));
                else
                    AddEffectivePositionsAndRoles(heldPositionIds, heldUserRoleIds);
            }

            var distinctSubjects = effectiveSubjects.DistinctBy(s => (s.Type, s.Id)).ToArray();

            // 第二步：功能与字段权限取并集（UNION）
            var subjectGrants = distinctSubjects
                .Select(s => (Subject: s, Grant: doc.Grants.GetValueOrDefault(GrantKey(s.Type, s.Id)) ?? OrgGrantSet.Empty))
                .ToArray();
            var effectiveUnion = NormalizeGrantHierarchy(doc, UnionGrants(subjectGrants.Select(x => x.Grant)));

            // 第三步：行级数据权限方案 —— 同主体内 AND（交集），跨主体间 OR（并集），任一全部数据放开
            var dataPlans = new List<object>();
            foreach (var menu in doc.Menus.Where(m => m.Enabled && effectiveUnion.MenuIds.Contains(m.Id) && m.DataSchemes.Count > 0))
            {
                var menuSchemes = menu.DataSchemes.ToDictionary(s => s.Id.ToString("D"), StringComparer.Ordinal);
                var hasAllData = false;
                var branches = new List<string>();
                foreach (var (subj, grant) in subjectGrants)
                {
                    var hitSchemes = (grant.DataSchemeIds ?? [])
                        .Where(menuSchemes.ContainsKey)
                        .Select(id => menuSchemes[id])
                        .ToArray();
                    if (hitSchemes.Length == 0) continue;
                    if (hitSchemes.Any(s => s.AllData))
                    {
                        hasAllData = true;
                        break;
                    }
                    var andBranch = string.Join(" 且 ", hitSchemes.Select(s => $"[{s.Name}: {s.ConditionText}]"));
                    branches.Add($"({subj.Label}: {andBranch})");
                }
                var expr = hasAllData
                    ? "全部数据（不附加行级过滤条件）"
                    : branches.Count > 0
                        ? string.Join(" 或 ", branches)
                        : "未获授任何数据权限方案（零数据可见）";
                dataPlans.Add(new { menuId = menu.Id, menuName = menu.Name, allData = hasAllData, expression = expr });
            }

            return new
            {
                membershipId = member.Id,
                displayName = member.DisplayName,
                isAdministrator = false,
                standingEnabled,
                scopes,
                effective = effectiveUnion,
                menus = doc.Menus.Where(m => m.Enabled).OrderBy(m => m.SortOrder).ToArray(),
                agentServices = agents,
                dataScopePlans = dataPlans
            };
        }, ct).ConfigureAwait(false);
    }

    // ─────────────── 控制台访问门禁、OIDC 应用空间开通校验与外部应用权限快照 ───────────────

    private async Task<(bool IsSpaceAdmin, OrgGrantSet Effective)> ComputeMemberConvergedGrantAsync(
        IdentityDbContext db,
        OrgRbacDocument doc,
        MembershipRow member,
        PersonRow person,
        MemberRelationRow[] relations,
        bool standingEnabled,
        CancellationToken ct)
    {
        var adminRole = doc.Roles.SingleOrDefault(x => x.IsSystem && x.Code == "role.space_admin");
        var isSpaceAdmin = member.IsTenantAdministrator ||
                           person.FirstOperator ||
                           (adminRole?.Bindings.Count > 0 && RoleApplies(adminRole, member.Id, relations));
        if (isSpaceAdmin)
        {
            return (true, await FullUniverseAsync(db, doc, ct).ConfigureAwait(false));
        }

        var allPositions = await db.Set<PositionRow>().AsNoTracking().ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
        var heldPositionIds = relations
            .Where(r => r.PositionId != null && allPositions.ContainsKey(r.PositionId.Value))
            .Select(r => r.PositionId!.Value)
            .Distinct()
            .ToArray();

        var directUserRoles = doc.Roles
            .Where(r => r.Category == "user" && r.Bindings.Any(b => b.TargetType == "member" && b.TargetId == member.Id))
            .ToArray();
        var heldUserRoleIds = directUserRoles.Select(r => r.Id).ToHashSet();
        var heldPosSet = heldPositionIds.ToHashSet();

        // 若该成员尚未显式绑定任何用户角色，默认视为持有预置「使用者」角色（仅 DSH 客户端权限）
        if (heldUserRoleIds.Count == 0 && doc.Roles.FirstOrDefault(r => r.IsSystem && r.Code == "role.space_member") is { } fallbackMemberRole)
        {
            heldUserRoleIds.Add(fallbackMemberRole.Id);
        }

        var profile = await db.Set<UserProfileRow>().AsNoTracking().SingleOrDefaultAsync(x => x.MembershipId == member.Id, ct).ConfigureAwait(false);
        var ext = ParseProfileExtensions(profile?.Extensions);
        var defaultStandingId = doc.Identities.FirstOrDefault(x => x.Code == "standing.user")?.Id;
        var pcStanding = ext.StandingId ?? defaultStandingId;

        var userIdentities = doc.Identities
            .Where(idn => idn.RoleIds.Any(heldUserRoleIds.Contains) || idn.PositionIds.Any(heldPosSet.Contains))
            .ToArray();

        var effectiveSubjects = new List<(string Type, Guid Id)>();
        void AddSubjects(IEnumerable<Guid> posIds, IEnumerable<Guid> roleIds)
        {
            foreach (var pid in posIds.Distinct())
            {
                if (allPositions.ContainsKey(pid)) effectiveSubjects.Add(("position", pid));
                foreach (var posRole in doc.Roles.Where(r => r.Category == "position" && r.Bindings.Any(b => b.TargetType == "position" && b.TargetId == pid)))
                    effectiveSubjects.Add(("role", posRole.Id));
            }
            foreach (var rid in roleIds.Distinct())
            {
                if (doc.Roles.Any(x => x.Id == rid)) effectiveSubjects.Add(("role", rid));
            }
        }

        var activeIdn = standingEnabled && pcStanding is { } sid
            ? userIdentities.FirstOrDefault(x => x.Id == sid) ?? userIdentities.FirstOrDefault()
            : null;
        if (activeIdn is not null)
            AddSubjects(heldPositionIds.Intersect(activeIdn.PositionIds), heldUserRoleIds.Intersect(activeIdn.RoleIds));
        else
            AddSubjects(heldPositionIds, heldUserRoleIds);

        var grants = effectiveSubjects
            .Distinct()
            .Select(s => doc.Grants.GetValueOrDefault(GrantKey(s.Type, s.Id)) ?? OrgGrantSet.Empty)
            .ToArray();

        return (false, NormalizeGrantHierarchy(doc, UnionGrants(grants)));
    }

    internal async Task<bool> HasConsoleAccessAsync(Guid tenant, Guid personId, CancellationToken ct)
    {
        if (!await WorkspaceIsActiveAsync(tenant, ct).ConfigureAwait(false)) return false;
        var settings = await context.SystemSettings.ActiveAsync(ct).ConfigureAwait(false);
        var standingEnabled = settings?.Basic.StandingSwitch ?? true;

        return await ReadAsync(tenant, async db =>
        {
            var pair = await (from row in db.Memberships.AsNoTracking()
                              join account in db.Persons.AsNoTracking() on row.PersonId equals account.Id
                              where row.PersonId == personId && row.Status == AccountStatuses.Active && !row.DirectoryDeleted &&
                                    account.Status == AccountStatuses.Active
                              select new { Member = row, Person = account }).SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (pair is null) return false;
            if (pair.Member.IsTenantAdministrator || pair.Person.FirstOperator) return true;

            var doc = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([tenant.ToString("D")], ct).ConfigureAwait(false));
            var relations = await db.Set<MemberRelationRow>().AsNoTracking().Where(r => r.MembershipId == pair.Member.Id).ToArrayAsync(ct).ConfigureAwait(false);
            var (isSpaceAdmin, effective) = await ComputeMemberConvergedGrantAsync(db, doc, pair.Member, pair.Person, relations, standingEnabled, ct).ConfigureAwait(false);
            if (isSpaceAdmin) return true;

            return doc.Menus.Any(m => m.Enabled && m.SystemScope == "system" && m.Type != 1 && effective.MenuIds.Contains(m.Id)) ||
                   (effective.AppCodes ?? []).Contains("mainSystem", StringComparer.OrdinalIgnoreCase);
        }, ct).ConfigureAwait(false);
    }

    internal async Task<object> EvaluateConsoleAccessAsync(Guid tenant, Guid personId, CancellationToken ct)
    {
        var workspace = await context.WorkspaceAsync(tenant, ct, preferSpaceName: true).ConfigureAwait(false);
        if (workspace is not { Status: Kun.Tenancy.TenantStatus.Active or Kun.Tenancy.TenantStatus.Trial })
        {
            return new { allowed = false, isPlatform = false, isAdministrator = false, workspaceName = workspace?.Name, consoleMenuIds = Array.Empty<string>(), authorizedApps = Array.Empty<object>() };
        }
        var settings = await context.SystemSettings.ActiveAsync(ct).ConfigureAwait(false);
        var standingEnabled = settings?.Basic.StandingSwitch ?? true;

        return await ReadAsync<object>(tenant, async db =>
        {
            var pair = await (from row in db.Memberships.AsNoTracking()
                              join account in db.Persons.AsNoTracking() on row.PersonId equals account.Id
                              where row.PersonId == personId && row.Status == AccountStatuses.Active && !row.DirectoryDeleted &&
                                    account.Status == AccountStatuses.Active
                              select new { Member = row, Person = account }).SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (pair is null)
            {
                return new { allowed = false, isPlatform = false, isAdministrator = false, workspaceName = workspace.Name, consoleMenuIds = Array.Empty<string>(), authorizedApps = Array.Empty<object>() };
            }

            var doc = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([tenant.ToString("D")], ct).ConfigureAwait(false));
            var relations = await db.Set<MemberRelationRow>().AsNoTracking().Where(r => r.MembershipId == pair.Member.Id).ToArrayAsync(ct).ConfigureAwait(false);
            var (isSpaceAdmin, effective) = await ComputeMemberConvergedGrantAsync(db, doc, pair.Member, pair.Person, relations, standingEnabled, ct).ConfigureAwait(false);

            var consoleMenuIds = doc.Menus
                .Where(m => m.Enabled && m.SystemScope == "system" && m.Type != 1 && (isSpaceAdmin || effective.MenuIds.Contains(m.Id)))
                .Select(m => m.Code)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            var hasConsoleMenus = isSpaceAdmin || consoleMenuIds.Length > 0 || (effective.AppCodes ?? []).Contains("mainSystem", StringComparer.OrdinalIgnoreCase);

            var authorizedApps = doc.Applications
                .Where(a => a.Enabled && !string.Equals(a.Code, "mainSystem", StringComparison.OrdinalIgnoreCase))
                .Where(a =>
                {
                    if (isSpaceAdmin || a.AccessPolicy == "all_members_default") return true;
                    if ((effective.AppCodes ?? []).Contains(a.Code, StringComparer.OrdinalIgnoreCase)) return true;
                    return doc.Menus.Any(m => m.Enabled && m.Type != 1 && string.Equals(m.AppCode, a.Code, StringComparison.OrdinalIgnoreCase) && effective.MenuIds.Contains(m.Id));
                })
                .OrderByDescending(a => a.Pinned)
                .ThenBy(a => a.SortOrder)
                .Select(a =>
                {
                    var deliveryMode = EffectiveDeliveryMode(a);
                    var openMode = EffectiveOpenMode(a);
                    var appMenus = doc.Menus
                        .Where(m => m.Enabled && string.Equals(m.AppCode, a.Code, StringComparison.OrdinalIgnoreCase) && !string.Equals(m.Category, "App", StringComparison.OrdinalIgnoreCase))
                        .Where(m => isSpaceAdmin || a.AccessPolicy == "all_members_default" || effective.MenuIds.Contains(m.Id))
                        .OrderBy(m => m.SortOrder)
                        .ToArray();
                    var menuViews = appMenus.Select(m => new
                    {
                        id = m.Id,
                        parentId = m.ParentId,
                        code = m.Code,
                        name = m.Name,
                        icon = m.Icon,
                        type = m.Type,
                        urlAddress = m.UrlAddress,
                        sortOrder = m.SortOrder,
                        hidden = m.Hidden
                    }).ToArray();
                    var buttonCodes = isSpaceAdmin || a.AccessPolicy == "all_members_default"
                        ? appMenus.SelectMany(m => m.Buttons).Where(b => b.Enabled).Select(b => b.Code).Distinct(StringComparer.Ordinal).ToArray()
                        : appMenus.SelectMany(m => m.Buttons).Where(b => b.Enabled && effective.ButtonIds.Contains(b.Id.ToString("D"))).Select(b => b.Code).Distinct(StringComparer.Ordinal).ToArray();
                    return new
                    {
                        code = a.Code,
                        name = a.Name,
                        kind = a.Kind,
                        icon = a.Icon,
                        entryUrl = a.EntryUrl,
                        description = a.Description,
                        deliveryMode,
                        openMode,
                        remoteEntry = a.RemoteEntry,
                        menus = menuViews,
                        buttons = buttonCodes
                    };
                })
                .ToArray();

            var hasPluginApps = authorizedApps.Any(a => a.deliveryMode is "builtin_plugin" or "remote_plugin");
            var allowed = hasConsoleMenus || hasPluginApps;

            return new
            {
                allowed,
                hasConsoleMenus,
                isPlatform = false,
                isAdministrator = isSpaceAdmin,
                singleEnterprise = context.Options.SingleEnterprise,
                subject = personId.ToString("D"),
                tenantId = tenant.ToString("D"),
                membershipId = pair.Member.Id.ToString("D"),
                identityRevision = pair.Member.IdentityRevision + pair.Person.IdentityRevision,
                ttlMs = 3000,
                workspaceName = workspace.Name,
                consoleMenuIds,
                authorizedApps
            };
        }, ct).ConfigureAwait(false);
    }

    internal Task<object> EvaluatePlatformConsoleAccessAsync(bool allow, string subject, long identityRevision, string? requestedTenant, CancellationToken ct)
    {
        if (!allow)
        {
            return Task.FromResult<object>(new
            {
                allowed = false,
                hasConsoleMenus = false,
                isPlatform = true,
                isAdministrator = false,
                workspaceName = "平台管理",
                consoleMenuIds = Array.Empty<string>(),
                authorizedApps = Array.Empty<object>()
            });
        }

        return ReadAsync<object>(null, async db =>
        {
            OrgRbacConfigRow? row = null;
            if (context.Options.SingleEnterprise)
            {
                var bound = await context.BoundEnterpriseAsync(ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(requestedTenant) && (!Guid.TryParse(requestedTenant, out var target) || bound != target))
                    throw IdentityAccountContext.Error(Kun.Errors.PlatformErrors.AuthzDenied);
                requestedTenant = bound.ToString("D");
            }
            if (!string.IsNullOrWhiteSpace(requestedTenant) && Guid.TryParse(requestedTenant.Trim(), out var parsedTid))
            {
                row = await db.Set<OrgRbacConfigRow>().FindAsync([parsedTid.ToString("D")], ct).ConfigureAwait(false);
            }
            if (!context.Options.SingleEnterprise) row ??= await db.Set<OrgRbacConfigRow>().AsNoTracking().OrderBy(r => r.TenantId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            var doc = ParseRbac(row);

            var authorizedApps = doc.Applications
                .Where(a => a.Enabled && !string.Equals(a.Code, "mainSystem", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(a => a.Pinned)
                .ThenBy(a => a.SortOrder)
                .Select(a =>
                {
                    var deliveryMode = EffectiveDeliveryMode(a);
                    var openMode = EffectiveOpenMode(a);
                    var appMenus = doc.Menus
                        .Where(m => m.Enabled && string.Equals(m.AppCode, a.Code, StringComparison.OrdinalIgnoreCase) && !string.Equals(m.Category, "App", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(m => m.SortOrder)
                        .ToArray();
                    return new
                    {
                        code = a.Code,
                        name = a.Name,
                        kind = a.Kind,
                        icon = a.Icon,
                        entryUrl = a.EntryUrl,
                        description = a.Description,
                        deliveryMode,
                        openMode,
                        remoteEntry = a.RemoteEntry,
                        menus = appMenus.Select(m => new
                        {
                            id = m.Id,
                            parentId = m.ParentId,
                            code = m.Code,
                            name = m.Name,
                            icon = m.Icon,
                            type = m.Type,
                            urlAddress = m.UrlAddress,
                            sortOrder = m.SortOrder,
                            hidden = m.Hidden
                        }).ToArray(),
                        buttons = appMenus.SelectMany(m => m.Buttons).Where(b => b.Enabled).Select(b => b.Code).Distinct(StringComparer.Ordinal).ToArray()
                    };
                })
                .ToArray();

            return new
            {
                allowed = true,
                hasConsoleMenus = true,
                isPlatform = true,
                isAdministrator = true,
                subject,
                identityRevision,
                tenantId = (string?)null,
                membershipId = (string?)null,
                singleEnterprise = context.Options.SingleEnterprise,
                ttlMs = 3000,
                workspaceName = "平台管理",
                consoleMenuIds = Array.Empty<string>(),
                authorizedApps
            };
        }, ct);
    }

    internal async Task<bool> IsOidcClientAllowedForTenantAsync(Guid tenant, string? clientId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(clientId) ||
            string.Equals(clientId, "jiangxin-gateway", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(clientId, "jiangxin-desktop", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (!await WorkspaceIsActiveAsync(tenant, ct).ConfigureAwait(false)) return false;

        return await ReadAsync(tenant, async db =>
        {
            var doc = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([tenant.ToString("D")], ct).ConfigureAwait(false));
            var bound = doc.Applications.Where(a => !string.IsNullOrWhiteSpace(a.OidcClientId) &&
                string.Equals(a.OidcClientId, clientId, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (bound.Length == 0) return true;
            return bound.Any(a => a.Enabled);
        }, ct).ConfigureAwait(false);
    }

    internal async Task<(AppPermissionsSnapshotView? Snapshot, string? ErrorKind)> GetAppPermissionsSnapshotAsync(
        string? rawAppCode,
        Guid personId,
        Guid? tenantId,
        Guid? membershipId,
        string? sessionDisplayName,
        long identityRevision,
        CancellationToken ct)
    {
        string appCode;
        try { appCode = Code(rawAppCode); }
        catch { return (null, "not_found"); }

        if (tenantId is null)
        {
            return await ReadAsync<(AppPermissionsSnapshotView?, string?)>(null, async db =>
            {
                var person = await db.Persons.AsNoTracking().SingleOrDefaultAsync(
                    p => p.Id == personId && p.Status == AccountStatuses.Active, ct).ConfigureAwait(false);
                if (person is null) return (null, "unauthenticated");
                if (!person.PlatformAccess) return (null, "app_access_denied");

                var identifiers = await db.Set<PersonIdentifierRow>().AsNoTracking()
                    .Where(i => i.PersonId == personId && !i.IsDeleted)
                    .ToArrayAsync(ct).ConfigureAwait(false);
                var account = identifiers
                    .OrderBy(i => i.Kind == "username" ? 0 : i.Kind == "email" ? 1 : 2)
                    .Select(i => i.Value)
                    .FirstOrDefault() ?? (string.IsNullOrWhiteSpace(person.DisplayName) ? personId.ToString("D") : person.DisplayName);

                var templateDoc = DefaultRbac();
                var app = templateDoc.Applications.FirstOrDefault(a => string.Equals(a.Code, appCode, StringComparison.OrdinalIgnoreCase));
                if (context.Options.SingleEnterprise)
                {
                    var bound = await context.BoundEnterpriseAsync(ct).ConfigureAwait(false);
                    templateDoc = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([bound.ToString("D")], ct).ConfigureAwait(false));
                    app = templateDoc.Applications.FirstOrDefault(a => string.Equals(a.Code, appCode, StringComparison.OrdinalIgnoreCase));
                    if (app is { Enabled: false }) return (null, "app_not_enabled");
                }
                else if (app is null)
                {
                    var anyRows = await db.Set<OrgRbacConfigRow>().AsNoTracking().Take(20).ToArrayAsync(ct).ConfigureAwait(false);
                    foreach (var row in anyRows)
                    {
                        var candidate = ParseRbac(row);
                        var found = candidate.Applications.FirstOrDefault(a => string.Equals(a.Code, appCode, StringComparison.OrdinalIgnoreCase));
                        if (found is not null) { templateDoc = candidate; app = found; break; }
                    }
                }
                if (app is null) return (null, "not_found");

                var appMenus = templateDoc.Menus
                    .Where(m => m.Enabled && string.Equals(m.AppCode, app.Code, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(m => m.SortOrder)
                    .ToArray();
                var menuCodes = appMenus.Where(m => m.Type != 1).Select(m => m.Code).Distinct(StringComparer.Ordinal).ToArray();
                var buttonCodes = appMenus.SelectMany(m => m.Buttons).Where(b => b.Enabled).Select(b => b.Code).Distinct(StringComparer.Ordinal).ToArray();

                return (new AppPermissionsSnapshotView(
                    app.Code,
                    personId.ToString("D"),
                    account,
                    string.IsNullOrWhiteSpace(sessionDisplayName) ? person.DisplayName : sessionDisplayName,
                    null,
                    null,
                    null,
                    identityRevision,
                    true,
                    menuCodes,
                    buttonCodes), null);
            }, ct).ConfigureAwait(false);
        }

        var tid = tenantId.Value;
        var workspace = await context.WorkspaceAsync(tid, ct, preferSpaceName: true).ConfigureAwait(false);
        if (workspace is not { Status: Kun.Tenancy.TenantStatus.Active or Kun.Tenancy.TenantStatus.Trial })
        {
            return (null, "app_not_enabled");
        }

        var settings = await context.SystemSettings.ActiveAsync(ct).ConfigureAwait(false);
        var standingEnabled = settings?.Basic.StandingSwitch ?? true;

        return await ReadAsync<(AppPermissionsSnapshotView?, string?)>(tid, async db =>
        {
            var doc = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([tid.ToString("D")], ct).ConfigureAwait(false));
            var app = doc.Applications.FirstOrDefault(a => string.Equals(a.Code, appCode, StringComparison.OrdinalIgnoreCase));
            if (app is null) return (null, "not_found");
            if (!app.Enabled) return (null, "app_not_enabled");

            var pair = await (from row in db.Memberships.AsNoTracking()
                              join account in db.Persons.AsNoTracking() on row.PersonId equals account.Id
                              where row.PersonId == personId &&
                                    (membershipId == null || row.Id == membershipId.Value) &&
                                    row.Status == AccountStatuses.Active && !row.DirectoryDeleted &&
                                    account.Status == AccountStatuses.Active
                              select new { Member = row, Person = account }).SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (pair is null) return (null, "unauthenticated");

            var relations = await db.Set<MemberRelationRow>().AsNoTracking().Where(r => r.MembershipId == pair.Member.Id).ToArrayAsync(ct).ConfigureAwait(false);
            var (isSpaceAdmin, effective) = await ComputeMemberConvergedGrantAsync(db, doc, pair.Member, pair.Person, relations, standingEnabled, ct).ConfigureAwait(false);

            var appMenus = doc.Menus
                .Where(m => m.Enabled && string.Equals(m.AppCode, app.Code, StringComparison.OrdinalIgnoreCase))
                .OrderBy(m => m.SortOrder)
                .ToArray();

            string[] menuCodes;
            string[] buttonCodes;
            if (isSpaceAdmin)
            {
                menuCodes = appMenus.Where(m => m.Type != 1).Select(m => m.Code).Distinct(StringComparer.Ordinal).ToArray();
                buttonCodes = appMenus.SelectMany(m => m.Buttons).Where(b => b.Enabled).Select(b => b.Code).Distinct(StringComparer.Ordinal).ToArray();
            }
            else
            {
                var matchedMenus = appMenus.Where(m => effective.MenuIds.Contains(m.Id)).ToArray();
                menuCodes = matchedMenus.Where(m => m.Type != 1).Select(m => m.Code).Distinct(StringComparer.Ordinal).ToArray();
                var hasAppGrant = (effective.AppCodes ?? []).Contains(app.Code, StringComparer.OrdinalIgnoreCase) ||
                                  (app.AccessPolicy == "all_members_default" && menuCodes.Length > 0);
                if (!hasAppGrant && menuCodes.Length == 0)
                {
                    return (null, "app_access_denied");
                }
                buttonCodes = matchedMenus
                    .SelectMany(m => m.Buttons)
                    .Where(b => b.Enabled && effective.ButtonIds.Contains(b.Id.ToString("D")))
                    .Select(b => b.Code)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
            }

            return (new AppPermissionsSnapshotView(
                app.Code,
                personId.ToString("D"),
                string.IsNullOrWhiteSpace(pair.Member.Account) ? pair.Member.DisplayName : pair.Member.Account,
                string.IsNullOrWhiteSpace(sessionDisplayName) ? pair.Member.DisplayName : sessionDisplayName,
                tid.ToString("D"),
                workspace.Name,
                pair.Member.Id.ToString("D"),
                identityRevision,
                isSpaceAdmin,
                menuCodes,
                buttonCodes), null);
        }, ct).ConfigureAwait(false);
    }

    internal Task<object> AppGrantsAsync(Guid tenant, string rawAppCode, CancellationToken ct) =>
        ReadAsync<object>(tenant, async db =>
        {
            var appCode = Code(rawAppCode);
            if (string.Equals(appCode, "mainSystem", StringComparison.OrdinalIgnoreCase)) throw Invalid();

            var doc = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([tenant.ToString("D")], ct).ConfigureAwait(false));
            var app = doc.Applications.FirstOrDefault(a => string.Equals(a.Code, appCode, StringComparison.OrdinalIgnoreCase))
                ?? throw Missing();

            return await BuildAppGrantsMatrixAsync(db, doc, app, ct).ConfigureAwait(false);
        }, ct);

    internal Task<object> SaveAppRoleGrantAsync(Guid tenant, string actor, string rawAppCode, SaveAppRoleGrantInput input, CancellationToken ct) =>
        EditRbacAsync<object>(tenant, actor, "app_grant.saved", async (db, doc) =>
        {
            var appCode = Code(rawAppCode);
            if (string.Equals(appCode, "mainSystem", StringComparison.OrdinalIgnoreCase)) throw Invalid();

            var app = doc.Applications.FirstOrDefault(a => string.Equals(a.Code, appCode, StringComparison.OrdinalIgnoreCase))
                ?? throw Missing();
            var rIdx = doc.Roles.FindIndex(r => r.Id == input.RoleId);
            if (rIdx < 0) throw Missing();
            var role = doc.Roles[rIdx];
            if (role.IsSystem && role.Code == "role.space_admin" && !input.AppAuthorized)
                throw Invalid();

            var allThisAppMenus = doc.Menus
                .Where(m => string.Equals(m.AppCode, app.Code, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var thisAppMenuIds = allThisAppMenus.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            var thisAppButtonIds = allThisAppMenus.SelectMany(m => m.Buttons).Select(b => b.Id.ToString("D")).ToHashSet(StringComparer.Ordinal);

            var existing = doc.Grants.GetValueOrDefault(GrantKey("role", role.Id)) ?? OrgGrantSet.Empty;
            var otherMenuIds = (existing.MenuIds ?? []).Where(id => !thisAppMenuIds.Contains(id)).ToArray();
            var otherButtonIds = (existing.ButtonIds ?? []).Where(id => !thisAppButtonIds.Contains(id)).ToArray();
            var otherAppCodes = (existing.AppCodes ?? [])
                .Where(c => !string.Equals(c, app.Code, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            string[] nextMenuIds;
            string[] nextButtonIds;
            string[] nextAppCodes;

            if (input.AppAuthorized)
            {
                var reqMenus = (input.MenuCodes ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var selectedMenus = allThisAppMenus
                    .Where(m => m.Enabled && m.Type != 1 && (reqMenus.Contains(m.Code) || reqMenus.Contains(m.Id)))
                    .ToArray();
                var reqButtons = (input.ButtonCodes ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var selectedButtonIds = selectedMenus
                    .SelectMany(m => m.Buttons)
                    .Where(b => b.Enabled && (reqButtons.Contains(b.Code) || reqButtons.Contains(b.Id.ToString("D"))))
                    .Select(b => b.Id.ToString("D"))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();

                nextMenuIds = otherMenuIds.Concat(selectedMenus.Select(m => m.Id)).Distinct(StringComparer.Ordinal).ToArray();
                nextButtonIds = otherButtonIds.Concat(selectedButtonIds).Distinct(StringComparer.Ordinal).ToArray();
                nextAppCodes = otherAppCodes.Append(app.Code).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            }
            else
            {
                nextMenuIds = otherMenuIds;
                nextButtonIds = otherButtonIds;
                nextAppCodes = otherAppCodes;
            }

            var nextAgentIds = input.AgentServiceIds is not null && string.Equals(app.Code, "intelligence_center", StringComparison.OrdinalIgnoreCase)
                ? input.AgentServiceIds.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToArray()
                : (existing.AgentServiceIds ?? []);

            var ceiling = await ComputeSubjectCeilingAsync(db, doc, "role", role.Id, ct).ConfigureAwait(false);
            var rawMerged = new OrgGrantSet(
                nextMenuIds,
                nextButtonIds,
                existing.ColumnIds ?? [],
                existing.FormIds ?? [],
                existing.DataSchemeIds ?? [],
                nextAgentIds,
                nextAppCodes);

            var normalized = NormalizeGrantHierarchy(doc, IntersectGrants(NormalizeGrantHierarchy(doc, rawMerged), ceiling));
            if (input.AppAuthorized && !(normalized.AppCodes ?? []).Contains(app.Code, StringComparer.OrdinalIgnoreCase))
            {
                normalized = normalized with
                {
                    AppCodes = (normalized.AppCodes ?? []).Append(app.Code).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                };
            }

            doc.Grants[GrantKey("role", role.Id)] = normalized;

            var buttonCodeSet = doc.Menus
                .SelectMany(m => m.Buttons)
                .Where(b => normalized.ButtonIds.Contains(b.Id.ToString("D"), StringComparer.Ordinal))
                .Select(b => b.Code)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            doc.Roles[rIdx] = role with { MenuIds = normalized.MenuIds, ActionCodes = buttonCodeSet };

            if (role.Category is "org" or "position")
            {
                await PruneCascadingGrantsAsync(db, doc, ct).ConfigureAwait(false);
            }

            return await BuildAppGrantsMatrixAsync(db, doc, app, ct).ConfigureAwait(false);
        }, ct);

    private async Task<object> BuildAppGrantsMatrixAsync(
        IdentityDbContext db,
        OrgRbacDocument doc,
        OrgApplication app,
        CancellationToken ct)
    {
        var appMenus = doc.Menus
            .Where(m => m.Enabled && m.Type != 1 && string.Equals(m.AppCode, app.Code, StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.SortOrder)
            .ThenBy(m => m.Name)
            .ToArray();

        IReadOnlyList<AgentServiceView>? agentServices = null;
        if (string.Equals(app.Code, "intelligence_center", StringComparison.OrdinalIgnoreCase))
        {
            var agentRow = await db.Set<AgentServicesConfigRow>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct).ConfigureAwait(false);
            agentServices = agentRow is null ? BuiltinServices() : AgentServices(agentRow);
        }

        var allMenuCodes = appMenus.Select(m => m.Code).Distinct(StringComparer.Ordinal).ToArray();
        var allButtonCodes = appMenus.SelectMany(m => m.Buttons).Where(b => b.Enabled).Select(b => b.Code).Distinct(StringComparer.Ordinal).ToArray();
        var allAgentIds = agentServices?.Select(a => a.Id).ToArray();

        var roles = doc.Roles
            .OrderBy(r => r.SortOrder)
            .ThenBy(r => r.Name)
            .Select(role =>
            {
                if (role.IsSystem && role.Code == "role.space_admin")
                {
                    return new
                    {
                        roleId = role.Id.ToString("D"),
                        roleCode = role.Code,
                        roleName = role.Name,
                        category = role.Category,
                        isSystem = role.IsSystem,
                        appAuthorized = true,
                        menuCodes = allMenuCodes,
                        buttonCodes = allButtonCodes,
                        agentServiceIds = allAgentIds
                    };
                }

                var grant = doc.Grants.GetValueOrDefault(GrantKey("role", role.Id)) ?? OrgGrantSet.Empty;
                var matchedMenus = appMenus.Where(m => grant.MenuIds.Contains(m.Id, StringComparer.Ordinal)).ToArray();
                var menuCodes = matchedMenus.Select(m => m.Code).Distinct(StringComparer.Ordinal).ToArray();
                var buttonCodes = matchedMenus
                    .SelectMany(m => m.Buttons)
                    .Where(b => b.Enabled && grant.ButtonIds.Contains(b.Id.ToString("D"), StringComparer.Ordinal))
                    .Select(b => b.Code)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                var appAuthorized = (grant.AppCodes ?? []).Contains(app.Code, StringComparer.OrdinalIgnoreCase) || menuCodes.Length > 0;

                return new
                {
                    roleId = role.Id.ToString("D"),
                    roleCode = role.Code,
                    roleName = role.Name,
                    category = role.Category,
                    isSystem = role.IsSystem,
                    appAuthorized,
                    menuCodes,
                    buttonCodes,
                    agentServiceIds = agentServices is null ? null : (grant.AgentServiceIds ?? [])
                };
            })
            .ToArray();

        return new
        {
            appCode = app.Code,
            appName = app.Name,
            menus = appMenus.Select(m => new
            {
                id = m.Id,
                code = m.Code,
                name = m.Name,
                buttons = m.Buttons.Where(b => b.Enabled).OrderBy(b => b.SortOrder).Select(b => new
                {
                    id = b.Id.ToString("D"),
                    code = b.Code,
                    name = b.Name
                }).ToArray()
            }).ToArray(),
            agentServices,
            roles
        };
    }
}
