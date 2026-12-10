using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

internal sealed record OrgRoleInput(string? Code, string? Name, string? Category, string? DataScope, string[]? MenuIds, string[]? ActionCodes, string? Description = null);
internal sealed record OrgBindingInput(string? TargetType, Guid TargetId, string? TargetName);
internal sealed record OrgIdentityInput(string? Code, string? Name, string? Description, Guid[]? RoleIds, Guid[]? PositionIds);
internal sealed record OrgBinding(Guid Id, string TargetType, Guid TargetId, string TargetName);
internal sealed record OrgRole(Guid Id, string Code, string Name, string Category, bool IsSystem, string DataScope,
    string[] MenuIds, string[] ActionCodes, List<OrgBinding> Bindings, string Description = "");
internal sealed record OrgIdentity(Guid Id, string Code, string Name, string Description, Guid[] RoleIds, Guid[] PositionIds);
internal sealed record OrgRbacDocument(List<OrgRole> Roles, List<OrgIdentity> Identities);
internal sealed record AgentServiceInput(string? Name, string? Code, string? AgentName, string? Description);
internal sealed record AgentServiceView(string Id, string Name, string Code, string AgentName, string Type, string Description, DateTimeOffset UpdatedAt);

internal sealed partial class OrgConsoleService
{
    private static OrgRbacDocument DefaultRbac() => new(
    [
        new(Guid.CreateVersion7(), "role.space_admin", "企业空间管理员", "user", true, "all",
            ["home", "agent-services", "models", "org-directory", "invitations", "roles-permissions", "audit-notify"],
            ["org.create", "org.edit", "member.invite", "member.approve", "role.assign", "audit.export"], [],
            "管理当前企业空间的组织架构、成员邀请审批与权限策略"),
        new(Guid.CreateVersion7(), "role.space_member", "标准工作区成员", "user", true, "self", ["home", "agent-services"], [], [],
            "访问已授权的企业工作区与智能体服务"),
        new(Guid.CreateVersion7(), "role.org_collaborator", "部门协同权限", "org", true, "dept_and_sub",
            ["home", "agent-services", "models"], [], [], "授予当前组织及下级部门成员跨团队智能体与模型协同访问权限"),
        new(Guid.CreateVersion7(), "role.org_auditor", "组织数据审阅", "org", true, "dept",
            ["home", "audit-notify"], ["audit.export"], [], "授予当前组织节点成员审阅本部门运行与审计记录权限"),
        new(Guid.CreateVersion7(), "role.pos_supervisor", "岗位主管权限", "position", true, "dept_and_sub",
            ["home", "agent-services", "org-directory", "invitations"], ["member.invite", "member.approve"], [],
            "授予当前岗位节点成员发起部门邀请与入组审批附加权限"),
        new(Guid.CreateVersion7(), "role.pos_operator", "岗位作业权限", "position", true, "self",
            ["home", "agent-services"], [], [], "授予当前岗位节点标准工艺与智能体作业附加权限")
    ], []);

    private static OrgRbacDocument UpgradeStarterRoles(OrgRbacDocument doc)
    {
        if (doc.Roles.Count == 2 && doc.Roles.All(r => r.IsSystem && r.Category == "user"))
        {
            foreach (var starter in DefaultRbac().Roles.Where(r => r.Category is "org" or "position"))
                if (doc.Roles.All(r => r.Code != starter.Code))
                    doc.Roles.Add(starter);
        }
        for (var i = 0; i < doc.Roles.Count; i++)
        {
            var r = doc.Roles[i];
            if (string.IsNullOrEmpty(r.Description))
            {
                var fallback = r.Code switch
                {
                    "role.space_admin" => "管理当前企业空间的组织架构、成员邀请审批与权限策略",
                    "role.space_member" => "访问已授权的企业工作区与智能体服务",
                    _ => ""
                };
                doc.Roles[i] = r with { Description = fallback };
            }
        }
        return doc;
    }

    private static OrgRbacDocument ParseRbac(OrgRbacConfigRow? row) =>
        row is null ? new([], []) : UpgradeStarterRoles(JsonSerializer.Deserialize<OrgRbacDocument>(row.Document, Json) ?? new([], []));

    private static async Task<OrgRbacConfigRow> RbacRowAsync(IdentityDbContext db, string tenant, CancellationToken ct)
    {
        var row = await db.Set<OrgRbacConfigRow>().FindAsync([tenant], ct).ConfigureAwait(false);
        if (row is not null) return row;
        row = new OrgRbacConfigRow { TenantId = tenant, Document = JsonSerializer.Serialize(DefaultRbac(), Json) };
        db.Add(row);
        return row;
    }

    internal async Task<OrgRbacDocument> RbacAsync(Guid tenant, CancellationToken ct)
    {
        var key = tenant.ToString("D");
        var row = await ReadAsync(null, db => db.Set<OrgRbacConfigRow>().AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == key, ct), ct).ConfigureAwait(false);
        return ParseRbac(row ?? await WriteAsync(null, db => RbacRowAsync(db, key, ct), ct).ConfigureAwait(false));
    }

    private Task<T> EditRbacAsync<T>(Guid tenant, string actor, string action, Func<IdentityDbContext, OrgRbacDocument, Task<T>> edit, CancellationToken ct) =>
        WriteAsync(tenant, async db =>
        {
            var key = tenant.ToString("D");
            var row = await RbacRowAsync(db, key, ct).ConfigureAwait(false);
            var doc = ParseRbac(row);
            var result = await edit(db, doc).ConfigureAwait(false);
            row.Revision++;
            row.Document = JsonSerializer.Serialize(doc, Json);
            await AuditAsync(db, key, actor, "rbac", action, "修改组织空间权限配置", null, ct).ConfigureAwait(false);
            return result;
        }, ct, actor);

    internal Task<OrgRole> SaveRoleAsync(Guid tenant, string actor, Guid? id, OrgRoleInput input, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, id is null ? "role.created" : "role.updated", (_, doc) =>
        {
            var code = Code(input.Code);
            var old = id is null ? null : doc.Roles.SingleOrDefault(r => r.Id == id) ?? throw Missing();
            if (old is { IsSystem: true } && old.Code != code) throw Invalid();
            if (doc.Roles.Any(r => r.Code == code && r.Id != id)) throw Conflict();
            if (input.Category is not ("user" or "org" or "position") ||
                input.DataScope is not ("all" or "company" or "dept_and_sub" or "dept" or "self")) throw Invalid();
            var description = input.Description is null ? (old?.Description ?? "") : (OptionalText(input.Description, 500) ?? "");
            var role = new OrgRole(old?.Id ?? Guid.CreateVersion7(), code, Required(input.Name), input.Category, old?.IsSystem ?? false,
                input.DataScope, Codes(input.MenuIds), Codes(input.ActionCodes), old?.Bindings ?? [], description);
            if (old is null) doc.Roles.Add(role);
            else doc.Roles[doc.Roles.IndexOf(old)] = role;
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
                await db.Set<OrgInvitationRow>().AnyAsync(x => x.TenantId == key && x.RoleId == id && x.Status == "active" && x.ExpiresAt > now, ct).ConfigureAwait(false) ||
                await db.Set<OrgJoinApplicationRow>().AnyAsync(x => x.TenantId == key && x.RoleId == id && x.Status == "pending_approval", ct).ConfigureAwait(false)) throw Conflict();
            return doc.Roles.Remove(role);
        }, ct);

    internal Task<OrgBinding> SaveBindingAsync(Guid tenant, string actor, Guid roleId, OrgBindingInput input, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, "binding.created", async (db, doc) =>
        {
            var role = doc.Roles.SingleOrDefault(r => r.Id == roleId) ?? throw Missing();
            var targetName = input.TargetType switch
            {
                "member" => await db.Memberships.Where(x => x.Id == input.TargetId && !x.DirectoryDeleted).Select(x => x.DisplayName).SingleOrDefaultAsync(ct).ConfigureAwait(false),
                "org" => await db.Set<OrganizationRow>().Where(x => x.Id == input.TargetId).Select(x => x.Name).SingleOrDefaultAsync(ct).ConfigureAwait(false),
                "position" => await db.Set<PositionRow>().Where(x => x.Id == input.TargetId).Select(x => x.Name).SingleOrDefaultAsync(ct).ConfigureAwait(false),
                _ => throw Invalid()
            };
            if (targetName is null) throw Invalid();
            return Bind(role, input.TargetType!, input.TargetId, targetName);
        }, ct);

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
        Bind(role, "member", member.Id, member.DisplayName);
        config.Revision++;
        config.Document = JsonSerializer.Serialize(doc, Json);
    }

    internal Task<bool> DeleteBindingAsync(Guid tenant, string actor, Guid roleId, Guid id, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, "binding.deleted", (_, doc) =>
        {
            var role = doc.Roles.SingleOrDefault(r => r.Id == roleId) ?? throw Missing();
            return Task.FromResult(role.Bindings.Remove(role.Bindings.SingleOrDefault(x => x.Id == id) ?? throw Missing()));
        }, ct);

    internal Task<OrgIdentity> SaveIdentityAsync(Guid tenant, string actor, Guid? id, OrgIdentityInput input, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, id is null ? "identity.created" : "identity.updated", async (db, doc) =>
        {
            var old = id is null ? null : doc.Identities.SingleOrDefault(x => x.Id == id) ?? throw Missing();
            var code = Code(input.Code);
            if (doc.Identities.Any(x => x.Code == code && x.Id != id)) throw Conflict();
            var roles = input.RoleIds?.Distinct().ToArray() ?? [];
            var positions = input.PositionIds?.Distinct().ToArray() ?? [];
            if (roles.Length > 100 || positions.Length > 100 || roles.Any(role => !doc.Roles.Any(x => x.Id == role)) ||
                await db.Set<PositionRow>().CountAsync(x => positions.Contains(x.Id), ct).ConfigureAwait(false) != positions.Length) throw Invalid();
            var row = new OrgIdentity(id ?? Guid.CreateVersion7(), code, Required(input.Name), OptionalText(input.Description, 2000) ?? "", roles, positions);
            if (old is null) doc.Identities.Add(row);
            else doc.Identities[doc.Identities.IndexOf(old)] = row;
            return row;
        }, ct);

    internal Task<bool> DeleteIdentityAsync(Guid tenant, string actor, Guid id, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, "identity.deleted", (_, doc) =>
            Task.FromResult(doc.Identities.Remove(doc.Identities.SingleOrDefault(x => x.Id == id) ?? throw Missing())), ct);

    private static string[] Codes(string[]? values) => values is null ? [] :
        values.Length <= 200 ? [.. values.Select(Code).Distinct(StringComparer.Ordinal)] : throw Invalid();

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
