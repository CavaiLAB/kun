using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

internal sealed record OrgRoleInput(
    string? Code,
    string? Name,
    string? Category,
    string? DataScope = "self",
    string[]? MenuIds = null,
    string[]? ActionCodes = null,
    string? Description = null,
    int? SortOrder = null,
    bool IsCondition = false,
    string[]? ConstraintTypes = null,
    Guid[]? MutexRoleIds = null,
    int? MaxUsers = null,
    int? MaxPermissions = null,
    Guid[]? PrerequisiteRoleIds = null);

internal sealed record OrgBindingInput(string? TargetType, Guid TargetId, string? TargetName = null);
internal sealed record OrgBatchBindingInput(string? TargetType, Guid[]? TargetIds);
internal sealed record OrgBatchBindingRemoveInput(Guid[]? BindingIds, Guid[]? TargetIds = null, string? TargetType = null);

internal sealed record OrgIdentityInput(
    string? Code,
    string? Name,
    string? Description,
    Guid[]? RoleIds = null,
    Guid[]? PositionIds = null,
    int? SortOrder = null);

internal sealed record OrgIdentityObjectsInput(string? ObjectType, Guid[]? Ids);

internal sealed record OrgBinding(Guid Id, string TargetType, Guid TargetId, string TargetName);

internal sealed record OrgRole(
    Guid Id,
    string Code,
    string Name,
    string Category,
    bool IsSystem,
    string DataScope,
    string[] MenuIds,
    string[] ActionCodes,
    List<OrgBinding> Bindings,
    string Description = "",
    int SortOrder = 0,
    bool IsCondition = false,
    string[]? ConstraintTypes = null,
    Guid[]? MutexRoleIds = null,
    int? MaxUsers = null,
    int? MaxPermissions = null,
    Guid[]? PrerequisiteRoleIds = null,
    bool IsPreRole = false);

internal sealed record OrgIdentity(
    Guid Id,
    string Code,
    string Name,
    string Description,
    Guid[] RoleIds,
    Guid[] PositionIds,
    int SortOrder = 0,
    bool IsSystem = false,
    Guid[]? LockedRoleIds = null);

internal sealed record GroupMetaRecord(string Code, int SortOrder, string Description);

internal sealed record OrgActionItem(Guid Id, string Name, string Code, bool IsSystem, string Description, int SortOrder = 0);
internal sealed record OrgActionInput(string? Name, string? Code, string? Description, int? SortOrder = null);

internal sealed record OrgMenuButton(Guid Id, string Name, string Code, int SortOrder, bool Enabled, bool IsMain, string Description);
internal sealed record OrgMenuButtonInput(string? Name, string? Code, int? SortOrder, bool? Enabled, string? Description);

internal sealed record OrgMenuField(
    Guid Id,
    string Name,
    string Code,
    string BindTable,
    int FieldRule,
    string? ChildTableKey,
    string FieldType,
    int SortOrder,
    bool Enabled,
    bool IsMain,
    string Description);

internal sealed record OrgMenuFieldInput(
    string? Name,
    string? Code,
    string? BindTable,
    int? FieldRule,
    string? ChildTableKey,
    string? FieldType,
    int? SortOrder,
    bool? Enabled,
    string? Description);

internal sealed record OrgDataConditionRow(string Field, string FieldName, string FieldType, string Symbol, string ValueType, string? Value);
internal sealed record OrgDataConditionGroup(string Logic, OrgDataConditionRow[] Conditions);

internal sealed record OrgMenuDataScheme(
    Guid Id,
    string Code,
    string Name,
    bool AllData,
    string MatchLogic,
    OrgDataConditionGroup[] Groups,
    string ConditionText,
    bool IsMain);

internal sealed record OrgMenuDataSchemeInput(
    string? Code,
    string? Name,
    bool? AllData,
    string? MatchLogic,
    OrgDataConditionGroup[]? Groups);

internal sealed record OrgMenuItem(
    string Id,
    string? ParentId,
    string SystemScope,
    string AppCode,
    string AppName,
    string Category,
    string Name,
    string Code,
    string Icon,
    string IconColor,
    int Type,
    string UrlAddress,
    string PageAddress,
    string LinkTarget,
    string? ModuleRef,
    int SortOrder,
    bool Enabled,
    bool Hidden,
    bool IsMain,
    string Description,
    List<OrgMenuButton> Buttons,
    List<OrgMenuField> Columns,
    List<OrgMenuField> Forms,
    List<OrgMenuDataScheme> DataSchemes);

internal sealed record OrgMenuInput(
    string? ParentId,
    string? SystemScope,
    string? AppCode,
    string? AppName,
    string? Category,
    string? Name,
    string? Code,
    string? Icon,
    string? IconColor,
    int Type,
    string? UrlAddress,
    string? PageAddress,
    string? LinkTarget,
    string? ModuleRef,
    int? SortOrder,
    bool? Enabled,
    bool? Hidden,
    string? Description);

internal sealed record OrgApplication(
    string Code,
    string Name,
    string Kind,
    string Icon,
    string? OidcClientId,
    string? EntryUrl,
    string AccessPolicy,
    bool Enabled,
    bool IsBuiltin,
    bool OperatorControlled,
    int SortOrder,
    string Description,
    string[]? Tags = null,
    bool Pinned = false,
    string? DeliveryMode = null,
    string? OpenMode = null,
    string? RemoteEntry = null);

internal sealed record OrgApplicationInput(
    string? Code,
    string? Name,
    string? Kind,
    string? Icon,
    string? OidcClientId,
    string? EntryUrl,
    string? AccessPolicy,
    bool? Enabled,
    int? SortOrder,
    string? Description,
    string[]? Tags = null,
    bool? Pinned = null,
    string? DeliveryMode = null,
    string? OpenMode = null,
    string? RemoteEntry = null);

internal sealed record OrgGrantSet(
    string[] MenuIds,
    string[] ButtonIds,
    string[] ColumnIds,
    string[] FormIds,
    string[] DataSchemeIds,
    string[] AgentServiceIds,
    string[]? AppCodes = null)
{
    internal static readonly OrgGrantSet Empty = new([], [], [], [], [], [], []);
}

internal sealed record PermissionGroupTarget(string TargetType, Guid TargetId, string TargetName);

internal sealed record OrgPermissionGroup(
    Guid Id,
    string Name,
    string Code,
    int SortOrder,
    string Description,
    DateTimeOffset CreatedAt,
    List<PermissionGroupTarget> Members);

internal sealed record OrgPermissionGroupInput(string? Name, string? Code, int? SortOrder, string? Description);
internal sealed record OrgPermissionGroupTargetsInput(PermissionGroupTarget[]? Targets);

internal sealed record OrgWorkHandoverRecord(
    Guid Id,
    Guid FromMembershipId,
    string FromName,
    Guid ToMembershipId,
    string ToName,
    Guid? AppToMembershipId,
    string? AppToName,
    string[] FlowIds,
    string[] TaskIds,
    string[] AppIds,
    DateTimeOffset CreatedAt);

internal sealed record GlobalInvitationSettingsRecord(
    bool Enabled = true,
    bool AllowAllMembers = false,
    string NonAdminScope = "own_dept",
    Guid[]? SpecifiedOrgIds = null,
    int NonAdminExpiresDays = 3,
    bool NonAdminRequireApproval = true);

internal sealed record DepartmentInvitationSettingsRecord(
    Guid OrganizationId,
    bool Enabled = true,
    int ExpiresDays = 42,
    bool RequireApproval = true,
    Guid? ActiveInvitationId = null,
    string? InviteCode = null,
    DateTimeOffset? UpdatedAt = null);

internal sealed class OrgRbacDocument
{
    public List<OrgApplication> Applications { get; set; } = [];
    public List<OrgRole> Roles { get; set; } = [];
    public List<OrgIdentity> Identities { get; set; } = [];
    public Dictionary<string, string> OrgNotes { get; set; } = [];
    public Dictionary<string, GroupMetaRecord> GroupMetas { get; set; } = [];
    public List<OrgActionItem> Actions { get; set; } = [];
    public List<OrgMenuItem> Menus { get; set; } = [];
    public Dictionary<string, OrgGrantSet> Grants { get; set; } = [];
    public List<OrgPermissionGroup> PermissionGroups { get; set; } = [];
    public List<OrgWorkHandoverRecord> Handovers { get; set; } = [];
    public GlobalInvitationSettingsRecord? GlobalInvitation { get; set; }
    public Dictionary<string, DepartmentInvitationSettingsRecord> DepartmentInvitations { get; set; } = [];
}

internal sealed record AgentServiceInput(string? Name, string? Code, string? AgentName, string? Description);
internal sealed record AgentServiceView(string Id, string Name, string Code, string AgentName, string Type, string Description, DateTimeOffset UpdatedAt);

internal sealed partial class OrgConsoleService
{
    private static string AutoCode(string prefix) =>
        prefix.ToLowerInvariant() + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3));

    private static string FlexibleCode(string? value, string autoPrefix) =>
        string.IsNullOrWhiteSpace(value) ? AutoCode(autoPrefix) : Code(value);

    private static readonly string[] LegacyMemberStarterMenus = ["home", "agent-services", "dir-workbench", "dir-intelligence"];
    private static readonly string[] DshClientDefaultMenus = ["dsh-dir-workspace", "dsh-chat", "dsh-agents", "dsh-mcp-tools"];
    private static readonly string[] DshClientDefaultActions = ["dsh.session.create", "dsh.file.upload", "dsh.agent.invoke", "dsh.tool.execute"];

    private static OrgRbacDocument DefaultRbac()
    {
        var doc = new OrgRbacDocument
        {
            Roles =
            [
                new(Guid.CreateVersion7(), "role.space_admin", "管理员", "user", true, "all",
                    ["home", "app-center", "agent-services", "models", "mcp-services", "plugins", "org-directory", "users", "roles", "identities", "permissions", "permission-groups", "actions", "menus", "system-params", "system-strategy", "auth-apps", "integrations", "audit-notify", .. DshClientDefaultMenus],
                    ["org.create", "org.edit", "member.invite", "member.approve", "role.assign", "audit.export", .. DshClientDefaultActions], [],
                    "管理当前企业空间的组织架构、成员邀请审批、应用中心与权限策略", 1),
                new(Guid.CreateVersion7(), "role.developer", "开发者", "user", true, "dept_and_sub",
                    ["home", "app-center", "agent-services", "models", "mcp-services", "plugins", "menus", .. DshClientDefaultMenus],
                    [.. DshClientDefaultActions], [],
                    "负责企业智能体服务、连接器、插件应用及多应用菜单资源开发配置", 2),
                new(Guid.CreateVersion7(), "role.space_member", "使用者", "user", true, "self",
                    [.. DshClientDefaultMenus], [.. DshClientDefaultActions], [],
                    "默认仅授予 DSH 客户端工作区与智能体服务使用权限，无平台管理后台访问权限", 3),
                new(Guid.CreateVersion7(), "role.org_collaborator", "部门协同权限", "org", true, "dept_and_sub",
                    [.. DshClientDefaultMenus], [.. DshClientDefaultActions], [],
                    "授予当前组织及下级部门成员跨团队智能体与模型协同访问权限", 10),
                new(Guid.CreateVersion7(), "role.org_auditor", "组织数据审阅", "org", true, "dept",
                    ["home", "audit-notify"], ["audit.export"], [],
                    "授予当前组织节点成员审阅本部门运行与审计记录权限", 11),
                new(Guid.CreateVersion7(), "role.pos_supervisor", "岗位主管权限", "position", true, "dept_and_sub",
                    ["home", "org-directory", "users", .. DshClientDefaultMenus], ["member.invite", "member.approve", .. DshClientDefaultActions], [],
                    "授予当前岗位节点成员发起部门邀请与入组审批附加权限", 20),
                new(Guid.CreateVersion7(), "role.pos_operator", "岗位作业权限", "position", true, "self",
                    [.. DshClientDefaultMenus], ["dsh.session.create", "dsh.agent.invoke"], [],
                    "授予当前岗位节点 DSH 客户端标准工艺与智能体作业附加权限", 21)
            ]
        };
        return UpgradeDocument(doc);
    }

    private static OrgRbacDocument UpgradeDocument(OrgRbacDocument doc)
    {
        doc.Applications ??= [];
        doc.Roles ??= [];
        doc.Identities ??= [];
        doc.OrgNotes ??= [];
        doc.GroupMetas ??= [];
        doc.Actions ??= [];
        doc.Menus ??= [];
        doc.Grants ??= [];
        doc.PermissionGroups ??= [];
        doc.Handovers ??= [];

        var starterRoles = new (string Code, string Name, string Category, string Scope, string[] Menus, string[] Actions, string Desc, int Order)[]
        {
            ("role.space_admin", "管理员", "user", "all",
                ["home", "app-center", "agent-services", "models", "mcp-services", "plugins", "org-directory", "users", "roles", "identities", "permissions", "permission-groups", "actions", "menus", "system-params", "system-strategy", "auth-apps", "integrations", "audit-notify", .. DshClientDefaultMenus],
                ["org.create", "org.edit", "member.invite", "member.approve", "role.assign", "audit.export", .. DshClientDefaultActions],
                "管理当前企业空间的组织架构、成员邀请审批、应用中心与权限策略", 1),
            ("role.developer", "开发者", "user", "dept_and_sub",
                ["home", "app-center", "agent-services", "models", "mcp-services", "plugins", "menus", .. DshClientDefaultMenus],
                [.. DshClientDefaultActions],
                "负责企业智能体服务、连接器、插件应用及多应用菜单资源开发配置", 2),
            ("role.space_member", "使用者", "user", "self",
                [.. DshClientDefaultMenus], [.. DshClientDefaultActions],
                "默认仅授予 DSH 客户端工作区与智能体服务使用权限，无平台管理后台访问权限", 3),
            ("role.org_collaborator", "部门协同权限", "org", "dept_and_sub",
                [.. DshClientDefaultMenus], [.. DshClientDefaultActions],
                "授予当前组织及下级部门成员跨团队智能体与模型协同访问权限", 10),
            ("role.org_auditor", "组织数据审阅", "org", "dept",
                ["home", "audit-notify"], ["audit.export"],
                "授予当前组织节点成员审阅本部门运行与审计记录权限", 11),
            ("role.pos_supervisor", "岗位主管权限", "position", "dept_and_sub",
                ["home", "org-directory", "users", .. DshClientDefaultMenus], ["member.invite", "member.approve", .. DshClientDefaultActions],
                "授予当前岗位节点成员发起部门邀请与入组审批附加权限", 20),
            ("role.pos_operator", "岗位作业权限", "position", "self",
                [.. DshClientDefaultMenus], ["dsh.session.create", "dsh.agent.invoke"],
                "授予当前岗位节点 DSH 客户端标准工艺与智能体作业附加权限", 21)
        };

        foreach (var sr in starterRoles)
        {
            if (doc.Roles.All(r => r.Code != sr.Code))
            {
                doc.Roles.Add(new(Guid.CreateVersion7(), sr.Code, sr.Name, sr.Category, true, sr.Scope,
                    sr.Menus, sr.Actions, [], sr.Desc, sr.Order));
            }
        }

        var preRoleIds = doc.Roles
            .Where(r => r.IsCondition && r.PrerequisiteRoleIds is { Length: > 0 })
            .SelectMany(r => r.PrerequisiteRoleIds!)
            .ToHashSet();

        for (var i = 0; i < doc.Roles.Count; i++)
        {
            var r = doc.Roles[i];
            var desc = string.IsNullOrEmpty(r.Description)
                ? starterRoles.FirstOrDefault(s => s.Code == r.Code).Desc ?? ""
                : r.Description;
            doc.Roles[i] = r with
            {
                Description = desc,
                ConstraintTypes = r.ConstraintTypes ?? [],
                MutexRoleIds = r.MutexRoleIds ?? [],
                PrerequisiteRoleIds = r.PrerequisiteRoleIds ?? [],
                IsPreRole = preRoleIds.Contains(r.Id)
            };
        }

        var starterIdentities = new (string Code, string Name, string RoleCode, string Desc, int Order)[]
        {
            ("standing.admin", "管理员", "role.space_admin", "系统预置管理员身份，默认聚合空间管理角色权限", 1),
            ("standing.developer", "开发者", "role.developer", "系统预置开发者身份，默认聚合智能体与应用开发角色权限", 2),
            ("standing.user", "使用者", "role.space_member", "系统预置标准成员身份，默认聚合日常工作区使用角色权限", 3)
        };

        foreach (var si in starterIdentities)
        {
            var matchedRole = doc.Roles.FirstOrDefault(r => r.Code == si.RoleCode);
            var locked = matchedRole is null ? Array.Empty<Guid>() : [matchedRole.Id];
            var existing = doc.Identities.FirstOrDefault(x => x.Code == si.Code);
            if (existing is null)
            {
                doc.Identities.Add(new(Guid.CreateVersion7(), si.Code, si.Name, si.Desc, locked, [], si.Order, true, locked));
            }
            else if (existing.IsSystem)
            {
                var idx = doc.Identities.IndexOf(existing);
                var mergedRoles = existing.RoleIds.Union(locked).ToArray();
                doc.Identities[idx] = existing with { RoleIds = mergedRoles, LockedRoleIds = locked };
            }
        }

        if (doc.Actions.Count == 0) SeedStandardActions(doc);
        if (doc.Menus.Count == 0) SeedStandardMenus(doc);
        EnsureBuiltinConsoleMenus(doc);
        EnsureDshClientMenus(doc);
        EnsureOtaMarketMenus(doc);
        EnsureClusterObservabilityMenus(doc);
        EnsureStandardApplications(doc);

        var menuById = doc.Menus.ToDictionary(m => m.Id, StringComparer.Ordinal);
        string[] DeriveAppCodes(IEnumerable<string> mids) =>
            mids.Select(id => menuById.GetValueOrDefault(id)?.AppCode)
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

        // 将旧版未定制的普通成员角色（仅含旧 home / agent-services）平滑迁移为仅授予 DSH 客户端权限
        for (var i = 0; i < doc.Roles.Count; i++)
        {
            var r = doc.Roles[i];
            if (r.IsSystem && r.Code is "role.space_member" or "role.pos_operator" or "role.org_collaborator" &&
                r.MenuIds.Length > 0 && r.MenuIds.All(m => LegacyMemberStarterMenus.Contains(m, StringComparer.Ordinal)))
            {
                var nextActions = r.Code == "role.pos_operator" ? new[] { "dsh.session.create", "dsh.agent.invoke" } : DshClientDefaultActions;
                doc.Roles[i] = r with
                {
                    MenuIds = [.. DshClientDefaultMenus],
                    ActionCodes = nextActions,
                    Description = r.Code == "role.space_member"
                        ? "默认仅授予 DSH 客户端工作区与智能体服务使用权限，无平台管理后台访问权限"
                        : r.Description
                };
                doc.Grants.Remove(GrantKey("role", r.Id));
            }
            else if (r.IsSystem && r.Code == "role.space_admin" && !r.MenuIds.Contains("app-center", StringComparer.Ordinal))
            {
                var updatedMenus = r.MenuIds.Concat(["app-center", .. DshClientDefaultMenus]).Distinct(StringComparer.Ordinal).ToArray();
                doc.Roles[i] = r with { MenuIds = updatedMenus };
                if (doc.Grants.TryGetValue(GrantKey("role", r.Id), out var adminGrant))
                {
                    var resolved = ResolveSeedMenuIds(doc.Menus, updatedMenus);
                    doc.Grants[GrantKey("role", r.Id)] = adminGrant with
                    {
                        MenuIds = adminGrant.MenuIds.Union(resolved, StringComparer.Ordinal).ToArray(),
                        AppCodes = (adminGrant.AppCodes ?? []).Union(["mainSystem", "dsh_client"], StringComparer.OrdinalIgnoreCase).ToArray()
                    };
                }
            }
        }

        foreach (var role in doc.Roles)
        {
            var key = GrantKey("role", role.Id);
            if (!doc.Grants.ContainsKey(key) && role.MenuIds.Length > 0)
            {
                var btnIds = doc.Menus
                    .Where(m => role.MenuIds.Contains(m.Id) || role.MenuIds.Contains(m.Code))
                    .SelectMany(m => m.Buttons)
                    .Where(b => role.IsSystem && role.Code == "role.space_admin" || role.ActionCodes.Contains(b.Code))
                    .Select(b => b.Id.ToString("D"))
                    .Distinct()
                    .ToArray();
                var resolvedMenuIds = ResolveSeedMenuIds(doc.Menus, role.MenuIds);
                var appCodes = DeriveAppCodes(resolvedMenuIds);
                doc.Grants[key] = new OrgGrantSet(resolvedMenuIds, btnIds, [], [], [],
                    role.Code is "role.space_admin" or "role.developer" or "role.space_member" ? ["mainWorkspace", "createProcessForm"] : [],
                    appCodes);
            }
        }

        foreach (var key in doc.Grants.Keys.ToArray())
        {
            var g = doc.Grants[key];
            if (g.AppCodes is null)
            {
                doc.Grants[key] = g with { AppCodes = DeriveAppCodes(g.MenuIds ?? []) };
            }
        }

        return doc;
    }

    private static string[] ResolveSeedMenuIds(List<OrgMenuItem> menus, string[] codesOrIds)
    {
        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in codesOrIds)
        {
            var match = menus.FirstOrDefault(m => m.Id == item || m.Code == item);
            if (match is null) continue;
            selected.Add(match.Id);
            var parentId = match.ParentId;
            while (!string.IsNullOrEmpty(parentId))
            {
                selected.Add(parentId);
                parentId = menus.FirstOrDefault(m => m.Id == parentId)?.ParentId;
            }
        }
        return [.. selected];
    }

    private static OrgRbacDocument ParseRbac(OrgRbacConfigRow? row) =>
        row is null
            ? DefaultRbac()
            : UpgradeDocument(JsonSerializer.Deserialize<OrgRbacDocument>(row.Document, Json) ?? new OrgRbacDocument());

    private static async Task<OrgRbacConfigRow> RbacRowAsync(IdentityDbContext db, string tenant, CancellationToken ct)
    {
        var row = await db.Set<OrgRbacConfigRow>().FindAsync([tenant], ct).ConfigureAwait(false);
        if (row is not null) return row;
        row = new OrgRbacConfigRow { TenantId = tenant, Document = JsonSerializer.Serialize(DefaultRbac(), Json) };
        db.Add(row);
        return row;
    }

    internal async Task<object> RbacAsync(Guid tenant, CancellationToken ct)
    {
        var key = tenant.ToString("D");
        var row = await ReadAsync(null, db => db.Set<OrgRbacConfigRow>().AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == key, ct), ct).ConfigureAwait(false);
        var doc = ParseRbac(row ?? await WriteAsync(null, db => RbacRowAsync(db, key, ct), ct).ConfigureAwait(false));
        return new
        {
            applications = doc.Applications.OrderBy(x => x.SortOrder).ThenBy(x => x.Code).ToArray(),
            roles = doc.Roles.OrderBy(x => x.SortOrder).ThenBy(x => x.Name).ToArray(),
            identities = doc.Identities.OrderByDescending(x => x.IsSystem).ThenBy(x => x.SortOrder).ThenBy(x => x.Name).ToArray(),
            actions = doc.Actions.OrderByDescending(x => x.IsSystem).ThenBy(x => x.SortOrder).ThenBy(x => x.Code).ToArray(),
            permissionGroups = doc.PermissionGroups.OrderBy(x => x.SortOrder).ThenByDescending(x => x.CreatedAt).ToArray()
        };
    }

    private Task<T> EditRbacAsync<T>(Guid tenant, string actor, string action, Func<IdentityDbContext, OrgRbacDocument, Task<T>> edit, CancellationToken ct) =>
        WriteAsync(tenant, async db =>
        {
            var key = tenant.ToString("D");
            var row = await RbacRowAsync(db, key, ct).ConfigureAwait(false);
            var doc = ParseRbac(row);
            var result = await edit(db, doc).ConfigureAwait(false);
            UpgradeDocument(doc);
            row.Revision++;
            row.Document = JsonSerializer.Serialize(doc, Json);
            await AuditAsync(db, key, actor, "rbac", action, "修改组织空间权限配置", null, ct).ConfigureAwait(false);
            return result;
        }, ct, actor);

    internal Task<OrgRole> SaveRoleAsync(Guid tenant, string actor, Guid? id, OrgRoleInput input, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, id is null ? "role.created" : "role.updated", (_, doc) =>
        {
            var old = id is null ? null : doc.Roles.SingleOrDefault(r => r.Id == id) ?? throw Missing();
            if (input.Category is not ("user" or "org" or "position")) throw Invalid();
            var scope = string.IsNullOrWhiteSpace(input.DataScope) ? (old?.DataScope ?? "self") : input.DataScope;
            if (scope is not ("all" or "company" or "dept_and_sub" or "dept" or "self")) throw Invalid();

            var autoPrefix = input.Category switch
            {
                "org" => "zzjs",
                "position" => "gwjs",
                _ => "yhjs"
            };
            var code = old is { IsSystem: true } ? old.Code : FlexibleCode(input.Code, autoPrefix);
            if (old is { IsSystem: true } && !string.IsNullOrWhiteSpace(input.Code) && old.Code != Code(input.Code))
                throw Invalid();
            if (doc.Roles.Any(r => r.Code == code && r.Id != id)) throw Conflict();

            var roleId = old?.Id ?? Guid.CreateVersion7();
            var isUserRole = input.Category == "user";
            var isCondition = isUserRole && input.IsCondition;
            var constraintTypes = isCondition
                ? (input.ConstraintTypes ?? []).Where(x => x is "mutex" or "cardinality" or "prerequisite").Distinct().ToArray()
                : [];
            var mutex = isCondition && constraintTypes.Contains("mutex")
                ? (input.MutexRoleIds ?? []).Distinct().ToArray()
                : [];
            var maxUsers = isCondition && constraintTypes.Contains("cardinality") ? input.MaxUsers : null;
            var maxPerms = isCondition && constraintTypes.Contains("cardinality") ? input.MaxPermissions : null;
            var prereq = isCondition && constraintTypes.Contains("prerequisite")
                ? (input.PrerequisiteRoleIds ?? []).Distinct().ToArray()
                : [];

            if (isCondition)
            {
                if (constraintTypes.Contains("cardinality") && (maxUsers is <= 0 || maxPerms is <= 0)) throw Invalid();
                if (mutex.Contains(roleId) || prereq.Contains(roleId) || mutex.Intersect(prereq).Any()) throw Invalid();
                if (mutex.Any(mid => !doc.Roles.Any(r => r.Id == mid && r.Category == "user")) ||
                    prereq.Any(pid => !doc.Roles.Any(r => r.Id == pid && r.Category == "user"))) throw Invalid();

                var isReferencedAsPre = doc.Roles.Any(r => r.Id != roleId && r.IsCondition && (r.PrerequisiteRoleIds ?? []).Contains(roleId));
                if (isReferencedAsPre && prereq.Length > 0) throw Conflict();
                if (prereq.Any(pid => doc.Roles.First(r => r.Id == pid) is { IsCondition: true, PrerequisiteRoleIds.Length: > 0 }))
                    throw Conflict();

                if (old is not null)
                {
                    var boundMemberIds = old.Bindings.Where(b => b.TargetType == "member").Select(b => b.TargetId).ToHashSet();
                    if (maxUsers is { } limit && boundMemberIds.Count > limit) throw Conflict();
                    if (maxPerms is { } pLimit)
                    {
                        var currentGrant = doc.Grants.GetValueOrDefault(GrantKey("role", roleId)) ?? OrgGrantSet.Empty;
                        var leafMenuCount = CountNonDirectoryMenus(doc.Menus, currentGrant.MenuIds);
                        if (leafMenuCount > pLimit) throw Conflict();
                    }
                    foreach (var mid in mutex)
                    {
                        var other = doc.Roles.First(r => r.Id == mid);
                        if (other.Bindings.Any(b => b.TargetType == "member" && boundMemberIds.Contains(b.TargetId)))
                            throw Conflict();
                    }
                    foreach (var pid in prereq)
                    {
                        var preRole = doc.Roles.First(r => r.Id == pid);
                        var preMembers = preRole.Bindings.Where(b => b.TargetType == "member").Select(b => b.TargetId).ToHashSet();
                        if (boundMemberIds.Any(m => !preMembers.Contains(m)))
                            throw Conflict();
                    }
                }
            }

            // 双向自动同步用户角色互斥关系
            var oldMutex = old?.MutexRoleIds ?? [];
            foreach (var removedId in oldMutex.Except(mutex))
            {
                var otherIdx = doc.Roles.FindIndex(r => r.Id == removedId);
                if (otherIdx >= 0)
                {
                    var other = doc.Roles[otherIdx];
                    var nextMutex = (other.MutexRoleIds ?? []).Where(x => x != roleId).ToArray();
                    var nextTypes = nextMutex.Length == 0
                        ? (other.ConstraintTypes ?? []).Where(t => t != "mutex").ToArray()
                        : (other.ConstraintTypes ?? []);
                    doc.Roles[otherIdx] = other with
                    {
                        MutexRoleIds = nextMutex,
                        ConstraintTypes = nextTypes,
                        IsCondition = nextTypes.Length > 0
                    };
                }
            }
            foreach (var addedId in mutex)
            {
                var otherIdx = doc.Roles.FindIndex(r => r.Id == addedId);
                if (otherIdx >= 0)
                {
                    var other = doc.Roles[otherIdx];
                    var nextMutex = (other.MutexRoleIds ?? []).Append(roleId).Distinct().ToArray();
                    var nextTypes = (other.ConstraintTypes ?? []).Append("mutex").Distinct().ToArray();
                    doc.Roles[otherIdx] = other with
                    {
                        IsCondition = true,
                        ConstraintTypes = nextTypes,
                        MutexRoleIds = nextMutex
                    };
                }
            }

            var description = input.Description is null ? (old?.Description ?? "") : (OptionalText(input.Description, 500) ?? "");
            var menuIds = input.MenuIds is null ? (old?.MenuIds ?? []) : Codes(input.MenuIds);
            var actionCodes = input.ActionCodes is null ? (old?.ActionCodes ?? []) : Codes(input.ActionCodes);
            var sortOrder = input.SortOrder ?? old?.SortOrder ?? 0;

            var role = new OrgRole(
                roleId,
                code,
                old is { IsSystem: true } && input.MenuIds is not null && string.IsNullOrWhiteSpace(input.Name) ? old.Name : Required(input.Name ?? old?.Name),
                old?.Category ?? input.Category,
                old?.IsSystem ?? false,
                scope,
                menuIds,
                actionCodes,
                old?.Bindings ?? [],
                description,
                sortOrder,
                isCondition,
                constraintTypes,
                mutex,
                maxUsers,
                maxPerms,
                prereq,
                doc.Roles.Any(r => r.Id != roleId && r.IsCondition && (r.PrerequisiteRoleIds ?? []).Contains(roleId)));

            if (old is null) doc.Roles.Add(role);
            else doc.Roles[doc.Roles.IndexOf(old)] = role;

            if (input.MenuIds is not null)
            {
                var key = GrantKey("role", role.Id);
                var prevGrant = doc.Grants.GetValueOrDefault(key) ?? OrgGrantSet.Empty;
                var resolvedMenus = ResolveSeedMenuIds(doc.Menus, menuIds);
                var btnIds = doc.Menus
                    .Where(m => resolvedMenus.Contains(m.Id))
                    .SelectMany(m => m.Buttons)
                    .Where(b => actionCodes.Contains(b.Code) || prevGrant.ButtonIds.Contains(b.Id.ToString("D")))
                    .Select(b => b.Id.ToString("D"))
                    .Distinct()
                    .ToArray();
                doc.Grants[key] = prevGrant with { MenuIds = resolvedMenus, ButtonIds = btnIds };
            }

            return Task.FromResult(role);
        }, ct);

    internal Task<bool> DeleteRoleAsync(Guid tenant, string actor, Guid id, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, "role.deleted", async (db, doc) =>
        {
            var role = doc.Roles.SingleOrDefault(x => x.Id == id) ?? throw Missing();
            if (role.IsSystem) throw Invalid();
            var key = tenant.ToString("D");
            var now = context.Now;
            if (doc.Identities.Any(x => x.RoleIds.Contains(id)) ||
                doc.Roles.Any(x => x.Id != id && (x.PrerequisiteRoleIds ?? []).Contains(id)) ||
                await db.Set<OrgInvitationRow>().AnyAsync(x => x.TenantId == key && x.RoleId == id && x.Status == "active" && x.ExpiresAt > now, ct).ConfigureAwait(false) ||
                await db.Set<OrgJoinApplicationRow>().AnyAsync(x => x.TenantId == key && x.RoleId == id && x.Status == "pending_approval", ct).ConfigureAwait(false))
                throw Conflict();

            // 同步清理双向互斥角色引用与权限集合引用
            for (var i = 0; i < doc.Roles.Count; i++)
            {
                var other = doc.Roles[i];
                if (other.Id != id && (other.MutexRoleIds ?? []).Contains(id))
                {
                    var nextMutex = other.MutexRoleIds!.Where(x => x != id).ToArray();
                    var nextTypes = nextMutex.Length == 0
                        ? (other.ConstraintTypes ?? []).Where(t => t != "mutex").ToArray()
                        : (other.ConstraintTypes ?? []);
                    doc.Roles[i] = other with { MutexRoleIds = nextMutex, ConstraintTypes = nextTypes, IsCondition = nextTypes.Length > 0 };
                }
            }
            doc.Grants.Remove(GrantKey("role", id));
            foreach (var pg in doc.PermissionGroups)
                pg.Members.RemoveAll(m => m.TargetType == "role" && m.TargetId == id);
            return doc.Roles.Remove(role);
        }, ct);

    internal Task<OrgBinding> SaveBindingAsync(Guid tenant, string actor, Guid roleId, OrgBindingInput input, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, "binding.created", async (db, doc) =>
        {
            var role = doc.Roles.SingleOrDefault(r => r.Id == roleId) ?? throw Missing();
            return await AddSingleRoleBindingAsync(db, doc, role, input.TargetType, input.TargetId, ct).ConfigureAwait(false);
        }, ct);

    internal Task<object> SaveBindingsBatchAsync(Guid tenant, string actor, Guid roleId, OrgBatchBindingInput input, CancellationToken ct) =>
        EditRbacAsync<object>(tenant, actor, "binding.batch_created", async (db, doc) =>
        {
            var role = doc.Roles.SingleOrDefault(r => r.Id == roleId) ?? throw Missing();
            var ids = (input.TargetIds ?? []).Distinct().ToArray();
            if (ids.Length is 0 or > 200) throw Invalid();
            var added = new List<OrgBinding>();
            foreach (var targetId in ids)
                added.Add(await AddSingleRoleBindingAsync(db, doc, role, input.TargetType, targetId, ct).ConfigureAwait(false));
            return new { items = added };
        }, ct);

    private static async Task<OrgBinding> AddSingleRoleBindingAsync(IdentityDbContext db, OrgRbacDocument doc, OrgRole role, string? targetType, Guid targetId, CancellationToken ct)
    {
        string? targetName;
        if (targetType == "member")
        {
            var member = await db.Memberships.AsNoTracking().SingleOrDefaultAsync(x => x.Id == targetId && !x.DirectoryDeleted, ct).ConfigureAwait(false);
            if (member is null) throw Invalid();
            var person = await db.Persons.AsNoTracking().SingleOrDefaultAsync(x => x.Id == member.PersonId, ct).ConfigureAwait(false);
            if (person?.FirstOperator == true && role.Code != "role.space_admin") throw Conflict();
            ValidateUserRoleAssignmentConstraints(doc, role, targetId);
            targetName = member.DisplayName;
        }
        else if (targetType == "org")
        {
            targetName = await db.Set<OrganizationRow>().Where(x => x.Id == targetId).Select(x => x.Name).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        }
        else if (targetType == "position")
        {
            targetName = await db.Set<PositionRow>().Where(x => x.Id == targetId).Select(x => x.Name).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        }
        else throw Invalid();

        if (targetName is null) throw Invalid();
        return Bind(role, targetType!, targetId, targetName);
    }

    private static void ValidateUserRoleAssignmentConstraints(OrgRbacDocument doc, OrgRole role, Guid memberId)
    {
        if (role.Bindings.Any(x => x.TargetType == "member" && x.TargetId == memberId)) return;
        if (role.Category != "user") return;
        var memberRoleIds = doc.Roles
            .Where(r => r.Category == "user" && r.Bindings.Any(b => b.TargetType == "member" && b.TargetId == memberId))
            .Select(r => r.Id)
            .ToHashSet();

        if (role.IsCondition)
        {
            var types = role.ConstraintTypes ?? [];
            if (types.Contains("mutex") && (role.MutexRoleIds ?? []).Any(memberRoleIds.Contains))
                throw Conflict();
            if (types.Contains("cardinality") && role.MaxUsers is { } max &&
                role.Bindings.Count(b => b.TargetType == "member") >= max)
                throw Conflict();
            if (types.Contains("prerequisite") && (role.PrerequisiteRoleIds ?? []).Any(pid => !memberRoleIds.Contains(pid)))
                throw Conflict();
        }

        // 反向校验已有角色是否与新角色互斥
        foreach (var heldId in memberRoleIds)
        {
            var held = doc.Roles.FirstOrDefault(r => r.Id == heldId);
            if (held is { IsCondition: true } && (held.MutexRoleIds ?? []).Contains(role.Id))
                throw Conflict();
        }
    }

    private static OrgBinding Bind(OrgRole role, string type, Guid target, string name)
    {
        var existing = role.Bindings.SingleOrDefault(x => x.TargetType == type && x.TargetId == target);
        if (existing is not null) return existing;
        var row = new OrgBinding(Guid.CreateVersion7(), type, target, name);
        role.Bindings.Add(row);
        return row;
    }

    private static async Task BindMemberRoleAsync(IdentityDbContext db, string tenant, MembershipRow member, Guid? roleId, CancellationToken ct)
    {
        var config = await RbacRowAsync(db, tenant, ct).ConfigureAwait(false);
        var doc = ParseRbac(config);
        var role = roleId is { } assigned
            ? doc.Roles.SingleOrDefault(x => x.Id == assigned) ?? throw Invalid()
            : doc.Roles.SingleOrDefault(x => x.Code == "role.space_member");
        if (role is null) return;
        ValidateUserRoleAssignmentConstraints(doc, role, member.Id);
        Bind(role, "member", member.Id, member.DisplayName);
        config.Revision++;
        config.Document = JsonSerializer.Serialize(doc, Json);
    }

    internal Task<bool> DeleteBindingAsync(Guid tenant, string actor, Guid roleId, Guid id, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, "binding.deleted", async (db, doc) =>
        {
            var role = doc.Roles.SingleOrDefault(r => r.Id == roleId) ?? throw Missing();
            var binding = role.Bindings.SingleOrDefault(x => x.Id == id) ?? throw Missing();
            RemoveRoleBindingChecked(doc, role, binding);
            if (binding.TargetType is "org" or "position")
                await PruneCascadingGrantsAsync(db, doc, ct).ConfigureAwait(false);
            return true;
        }, ct);

    internal Task<object> DeleteBindingsBatchAsync(Guid tenant, string actor, Guid roleId, OrgBatchBindingRemoveInput input, CancellationToken ct) =>
        EditRbacAsync<object>(tenant, actor, "binding.batch_deleted", async (db, doc) =>
        {
            var role = doc.Roles.SingleOrDefault(r => r.Id == roleId) ?? throw Missing();
            var bindingIds = (input.BindingIds ?? []).ToHashSet();
            var targetIds = (input.TargetIds ?? []).ToHashSet();
            var matches = role.Bindings.Where(b =>
                bindingIds.Contains(b.Id) ||
                (targetIds.Contains(b.TargetId) && (string.IsNullOrEmpty(input.TargetType) || b.TargetType == input.TargetType)))
                .ToArray();
            var needPrune = false;
            foreach (var match in matches)
            {
                RemoveRoleBindingChecked(doc, role, match);
                if (match.TargetType is "org" or "position") needPrune = true;
            }
            if (needPrune) await PruneCascadingGrantsAsync(db, doc, ct).ConfigureAwait(false);
            return new { removed = matches.Length };
        }, ct);

    private static void RemoveRoleBindingChecked(OrgRbacDocument doc, OrgRole role, OrgBinding binding)
    {
        if (binding.TargetType == "member")
        {
            // 如果该角色是用户已持有其他角色的先决条件，禁止直接移除先决角色
            var dependentHeld = doc.Roles.Any(r =>
                r.Id != role.Id &&
                r.IsCondition &&
                (r.PrerequisiteRoleIds ?? []).Contains(role.Id) &&
                r.Bindings.Any(b => b.TargetType == "member" && b.TargetId == binding.TargetId));
            if (dependentHeld) throw Conflict();
        }
        role.Bindings.Remove(binding);
    }

    internal Task<OrgIdentity> SaveIdentityAsync(Guid tenant, string actor, Guid? id, OrgIdentityInput input, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, id is null ? "identity.created" : "identity.updated", async (db, doc) =>
        {
            var old = id is null ? null : doc.Identities.SingleOrDefault(x => x.Id == id) ?? throw Missing();
            if (old is { IsSystem: true }) throw Invalid();
            var code = FlexibleCode(input.Code, "sf");
            var name = Required(input.Name);
            if (doc.Identities.Any(x => (x.Code == code || x.Name == name) && x.Id != id)) throw Conflict();
            var roles = input.RoleIds is null ? (old?.RoleIds ?? []) : input.RoleIds.Distinct().ToArray();
            var positions = input.PositionIds is null ? (old?.PositionIds ?? []) : input.PositionIds.Distinct().ToArray();
            if (roles.Length > 100 || positions.Length > 100 || roles.Any(role => !doc.Roles.Any(x => x.Id == role)) ||
                await db.Set<PositionRow>().CountAsync(x => positions.Contains(x.Id), ct).ConfigureAwait(false) != positions.Length)
                throw Invalid();
            var row = new OrgIdentity(
                id ?? Guid.CreateVersion7(),
                code,
                name,
                OptionalText(input.Description, 2000) ?? "",
                roles,
                positions,
                input.SortOrder ?? old?.SortOrder ?? 0,
                false,
                []);
            if (old is null) doc.Identities.Add(row);
            else doc.Identities[doc.Identities.IndexOf(old)] = row;
            return row;
        }, ct);

    internal Task<OrgIdentity> ModifyIdentityObjectsAsync(Guid tenant, string actor, Guid id, OrgIdentityObjectsInput input, bool remove, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, remove ? "identity.objects_removed" : "identity.objects_added", async (db, doc) =>
        {
            var old = doc.Identities.SingleOrDefault(x => x.Id == id) ?? throw Missing();
            var ids = (input.Ids ?? []).Distinct().ToArray();
            if (ids.Length is 0 or > 100 || input.ObjectType is not ("role" or "position")) throw Invalid();

            var locked = (old.LockedRoleIds ?? []).ToHashSet();
            Guid[] nextRoles = old.RoleIds;
            Guid[] nextPositions = old.PositionIds;

            if (input.ObjectType == "role")
            {
                if (!remove && ids.Any(rid => !doc.Roles.Any(r => r.Id == rid && r.Category == "user")))
                    throw Invalid();
                if (remove && ids.Any(locked.Contains))
                    throw Conflict();
                nextRoles = remove
                    ? old.RoleIds.Where(r => !ids.Contains(r) || locked.Contains(r)).ToArray()
                    : old.RoleIds.Concat(ids).Distinct().ToArray();
            }
            else
            {
                if (!remove && await db.Set<PositionRow>().CountAsync(x => ids.Contains(x.Id), ct).ConfigureAwait(false) != ids.Length)
                    throw Invalid();
                nextPositions = remove
                    ? old.PositionIds.Where(p => !ids.Contains(p)).ToArray()
                    : old.PositionIds.Concat(ids).Distinct().ToArray();
            }

            var updated = old with { RoleIds = nextRoles, PositionIds = nextPositions };
            doc.Identities[doc.Identities.IndexOf(old)] = updated;
            return updated;
        }, ct);

    internal Task<bool> DeleteIdentityAsync(Guid tenant, string actor, Guid id, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, "identity.deleted", (_, doc) =>
        {
            var existing = doc.Identities.SingleOrDefault(x => x.Id == id) ?? throw Missing();
            if (existing.IsSystem) throw Invalid();
            return Task.FromResult(doc.Identities.Remove(existing));
        }, ct);

    private static string[] Codes(string[]? values) => values is null ? [] :
        values.Length <= 500 ? [.. values.Select(Code).Distinct(StringComparer.Ordinal)] : throw Invalid();

    private static string? OptionalText(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var value = text.Trim();
        return value.Length <= max && !value.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) ? value : throw Invalid();
    }

    private List<AgentServiceView> BuiltinServices() =>
    [
        Builtin("mainWorkspace", "匠心全局咨询助手"),
        Builtin("createProcessForm", "工艺规程智能建表"),
        Builtin("extractSpecField", "质量标准字段提取"),
        Builtin("createDispatchFlow", "产线异常处理流程编排")
    ];

    private AgentServiceView Builtin(string code, string name) => new(code, name, code, code, "builtin", name, context.Now);

    private async Task<AgentServicesConfigRow> AgentRowAsync(IdentityDbContext db, CancellationToken ct)
    {
        var row = await db.Set<AgentServicesConfigRow>().FindAsync([1], ct).ConfigureAwait(false);
        if (row is not null) return row;
        row = new AgentServicesConfigRow { Document = JsonSerializer.Serialize(BuiltinServices(), Json) };
        db.Add(row);
        return row;
    }

    private static List<AgentServiceView> AgentServices(AgentServicesConfigRow row) => JsonSerializer.Deserialize<List<AgentServiceView>>(row.Document, Json) ?? [];

    internal async Task<object> AgentServicesAsync(CancellationToken ct)
    {
        var row = await ReadAsync(null, db => db.Set<AgentServicesConfigRow>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct), ct).ConfigureAwait(false);
        return new { items = AgentServices(row ?? await WriteAsync(null, db => AgentRowAsync(db, ct), ct).ConfigureAwait(false)) };
    }

    internal Task<AgentServiceView> EditAgentAsync(Guid? tenant, string actor, string? id, AgentServiceInput? input, CancellationToken ct) =>
        WriteAsync(null, async db =>
        {
            var row = await AgentRowAsync(db, ct).ConfigureAwait(false);
            var items = AgentServices(row);
            var old = id is null ? null : items.SingleOrDefault(x => x.Id == id) ?? throw Missing();
            AgentServiceView service;
            if (input is null)
            {
                if (old is null || old.Type == "builtin") throw Invalid();
                items.Remove(old);
                service = old;
            }
            else
            {
                var code = Required(input.Code, 64);
                _ = Code(code);
                if (items.Any(x => x.Id != id && string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase))) throw Conflict();
                service = new(id ?? Guid.CreateVersion7().ToString("D"), Required(input.Name), code, Required(input.AgentName),
                    old?.Type ?? "custom", OptionalText(input.Description, 4000) ?? "", context.Now);
                if (old is null) items.Add(service);
                else items[items.IndexOf(old)] = service;
            }
            row.Revision++;
            row.Document = JsonSerializer.Serialize(items, Json);
            await AuditAsync(db, tenant?.ToString("D"), actor, "agent_service",
                input is null ? "agent_service.deleted" : id is null ? "agent_service.created" : "agent_service.updated", "修改智能体服务目录", null, ct).ConfigureAwait(false);
            return service;
        }, ct, actor);
}
