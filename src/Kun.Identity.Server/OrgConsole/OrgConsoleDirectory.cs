using System.Text.Json;
using Kun.Identity.Abstractions;
using Kun.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

internal sealed record SpaceInput(string? Code, string? Name);

internal sealed class OrganizationInputView
{
    private Guid? _parentId;
    public Guid? ParentId { get => _parentId; init { _parentId = value; HasParentId = true; } }
    public string? OrgType { get; init; }
    public string? Name { get; init; }
    public string? Code { get; init; }
    public int? SortOrder { get; init; }
    public string? Description { get; init; }
    internal bool HasParentId { get; private set; }
}

internal sealed record PositionInputView(
    Guid OrganizationId,
    Guid? ParentPositionId,
    string? Name,
    string? Code,
    bool IsResponsible,
    bool IsDefault,
    Guid[]? MutexPositionIds = null,
    int? MaxHolders = null,
    Guid[]? PrerequisitePositionIds = null,
    int? SortOrder = null,
    bool? IsCondition = null,
    string[]? ConstraintTypes = null,
    int? MaxPermissions = null,
    string? Description = null);

internal sealed record DutyUserInput(Guid? MembershipId);
internal sealed record GroupSaveInput(string? Name, string? Code = null, int? SortOrder = null, string? Description = null);
internal sealed record GroupMembersInput(Guid[]? MembershipIds);

internal sealed record OrganizationView(
    Guid Id,
    Guid? ParentId,
    string OrgType,
    string Code,
    string Name,
    string FullNamePath,
    string Status,
    int SortOrder,
    int Depth,
    Guid? LeaderMembershipId,
    string? LeaderName,
    Guid? DutyPositionId = null,
    string Description = "");

internal sealed record PositionView(
    Guid Id,
    Guid OrganizationId,
    string OrganizationName,
    Guid? ParentPositionId,
    string Code,
    string Name,
    string FullNamePath,
    bool IsResponsible,
    bool IsDefault,
    string Status,
    Guid[] MutexPositionIds,
    int? MaxHolders,
    Guid[] PrerequisitePositionIds,
    int SortOrder = 0,
    string Description = "",
    bool IsCondition = false,
    string[]? ConstraintTypes = null,
    int? MaxPermissions = null,
    bool IsPrePosition = false,
    bool AllowDuty = false,
    Guid? DutyMembershipId = null,
    string? DutyMemberName = null);

internal sealed record PositionConstraints(
    Guid[] MutexPositionIds,
    int? MaxHolders,
    Guid[] PrerequisitePositionIds,
    bool? IsCondition = null,
    string[]? ConstraintTypes = null,
    int? MaxPermissions = null,
    string? Description = null)
{
    internal static readonly PositionConstraints Empty = new([], null, []);
}

internal sealed record UserGroupView(Guid Id, string Name, string Code, int SortOrder, string Description, int MemberCount);
internal sealed record SpaceView(string TenantId, string Code, string Name, string Status, int MemberCount, int PendingApprovalCount, DateTimeOffset CreatedAt);

internal sealed partial class OrgConsoleService
{
    private static readonly (string Code, string Name)[] OrgTypes =
    [
        ("group", "集团"),
        ("company", "公司"),
        ("sub", "子公司"),
        ("dept", "部门"),
        ("agency", "机构"),
        ("office", "机关"),
        ("unit", "单位")
    ];

    internal async Task<object> SpacesAsync(Guid? callerTenant, CancellationToken ct)
    {
        if (context.Options.SingleEnterprise)
        {
            var bound = await context.BoundEnterpriseAsync(ct).ConfigureAwait(false);
            if (callerTenant.HasValue && callerTenant != bound) throw Missing();
            callerTenant = bound;
        }
        var filter = callerTenant?.ToString("D");
        var spaces = await ReadAsync(null, db => db.Set<OrgSpaceRow>().AsNoTracking().Where(x => filter == null || x.TenantId == filter)
            .OrderBy(x => x.Name).ThenBy(x => x.TenantId).ToArrayAsync(ct), ct).ConfigureAwait(false);
        if (spaces.Length == 0)
        {
            IReadOnlyList<TenantDescriptor> tenants;
            using (context.TenantScope(null))
                tenants = callerTenant is { } id
                    ? (await context.Directory.GetByIdAsync(id, ct).ConfigureAwait(false) is { } tenant ? [tenant] : [])
                    : await context.Directory.ListAsync(null, 0, 500, ct).ConfigureAwait(false);
            if (tenants.Count == 0 && callerTenant is null)
            {
                var profile = await new EnterpriseProfileService(context).ReadAsync(ct).ConfigureAwait(false);
                var document = profile.Document;
                var code = string.IsNullOrWhiteSpace(document.Code) ? "default" : document.Code;
                var name = string.IsNullOrWhiteSpace(document.Name) ? "默认企业组织空间" : document.Name;
                spaces = [await CreateSpaceCoreAsync(code, name, null, null, true, ct).ConfigureAwait(false)];
            }
            else
            {
                var imported = new List<OrgSpaceRow>();
                foreach (var tenant in tenants)
                    imported.Add(await CreateSpaceCoreAsync(tenant.Code, tenant.Name, tenant, null, true, ct).ConfigureAwait(false));
                spaces = [.. imported];
            }
        }

        var views = new List<SpaceView>(spaces.Length);
        foreach (var space in spaces)
        {
            if (!Guid.TryParse(space.TenantId, out var tenantId)) continue;
            views.Add(await ReadAsync(tenantId, async db => new SpaceView(space.TenantId, space.Code, space.Name, space.Status,
                await db.Memberships.CountAsync(x => !x.DirectoryDeleted && x.Status != AccountStatuses.Purged, ct).ConfigureAwait(false),
                await db.Set<OrgJoinApplicationRow>().CountAsync(x => x.TenantId == space.TenantId && x.Status == "pending_approval", ct).ConfigureAwait(false),
                space.CreatedAt), ct).ConfigureAwait(false));
        }
        return new { items = views };
    }

    internal async Task RequireSpaceAsync(Guid tenant, CancellationToken ct)
    {
        if (!await context.AllowsWorkspaceAsync(tenant, ct).ConfigureAwait(false)) throw Missing();
        var key = tenant.ToString("D");
        if (await ReadAsync(null, db => db.Set<OrgSpaceRow>().AnyAsync(x => x.TenantId == key, ct), ct).ConfigureAwait(false)) return;
        using var neutral = context.TenantScope(null);
        var existing = await context.Directory.GetByIdAsync(tenant, ct).ConfigureAwait(false) ?? throw Missing();
        await CreateSpaceCoreAsync(existing.Code, existing.Name, existing, null, true, ct).ConfigureAwait(false);
    }

    internal async Task<SpaceView> CreateSpaceAsync(SpaceInput input, string actor, CancellationToken ct)
    {
        if (context.Options.SingleEnterprise) throw Conflict();
        var row = await CreateSpaceCoreAsync(Code(input.Code), Required(input.Name), null, actor, false, ct).ConfigureAwait(false);
        return new SpaceView(row.TenantId, row.Code, row.Name, row.Status, 0, 0, row.CreatedAt);
    }

    private async Task<OrgSpaceRow> CreateSpaceCoreAsync(string code, string name, TenantDescriptor? existing, string? actor, bool seed, CancellationToken ct, bool ensureDefaults = false)
    {
        var stored = await ReadAsync(null, db => db.Set<OrgSpaceRow>().AsNoTracking().SingleOrDefaultAsync(x => x.Code == code, ct), ct).ConfigureAwait(false);
        if (stored is not null && !ensureDefaults) return seed ? stored : throw Conflict();
        if (stored is not null && (!stored.DirectoryBacked || existing?.Id.ToString("D") != stored.TenantId)) throw Conflict();
        var tenantKey = "org" + Hash(code)[..32];
        using var neutral = context.TenantScope(null);
        existing ??= await context.Directory.EnsureOrganizationSpaceAsync(tenantKey, name, actor ?? "kun.identity", ct).ConfigureAwait(false);
        if (context.Options.SingleEnterprise && existing is null) throw Conflict();
        var tenant = existing?.Id ?? Guid.CreateVersion7();
        var tenantId = tenant.ToString("D");
        return await WriteAsync(tenant, async db =>
        {
            var prior = await db.Set<OrgSpaceRow>().SingleOrDefaultAsync(x => x.TenantId == tenantId || x.Code == code, ct).ConfigureAwait(false);
            if (prior is not null && !ensureDefaults) return seed ? prior : throw Conflict();
            if (prior is not null && (!prior.DirectoryBacked || prior.TenantId != tenantId)) throw Conflict();
            await DirectoryEventBatch.LockDirectoryAsync(db, tenant, ct).ConfigureAwait(false);
            var row = prior ?? new OrgSpaceRow
            {
                TenantId = tenantId,
                Code = code,
                Name = name,
                Status = existing?.Status.ToString().ToLowerInvariant() ?? "active",
                DirectoryBacked = existing is not null,
                CreatedAt = context.Now
            };
            if (prior is null) db.Add(row);
            var typeCodes = await db.Set<OrganizationTypeRow>().Select(x => x.Code).ToArrayAsync(ct).ConfigureAwait(false);
            foreach (var type in OrgTypes.Where(t => !typeCodes.Contains(t.Code)))
                db.Add(new OrganizationTypeRow { TenantId = tenantId, Code = type.Code, Name = type.Name });
            var root = await db.Set<OrganizationRow>().SingleOrDefaultAsync(x => x.ParentId == null, ct).ConfigureAwait(false);
            if (root is null)
            {
                root = new OrganizationRow { Id = Guid.CreateVersion7(), TenantId = tenantId, TypeCode = "company", Name = name, Depth = 1 };
                root.Path = NodePath(null, root.Id);
                db.Add(root);
                db.Add(new OrgNodeMetaRow { OrganizationId = root.Id, TenantId = tenantId, Code = "company.root" });
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            var current = await db.Set<PositionRow>().Where(x => x.OrganizationId == root.Id).ToArrayAsync(ct).ConfigureAwait(false);
            PositionRow? dutyPos = current.FirstOrDefault(x => x.IsResponsible);
            if (dutyPos is null)
                dutyPos = SeedPosition(db, root, tenantId, "默认负责人岗", "pos.responsible", true, isDefault: false);
            if (!current.Any(x => x.IsDefault))
            {
                var def = SeedPosition(db, root, tenantId, "默认成员岗", "pos.member", false, isDefault: true);
                dutyPos ??= def;
            }
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (root.ResponsiblePositionId is null && dutyPos is not null)
                root.ResponsiblePositionId = dutyPos.Id;
            if (!await db.Set<OrgRbacConfigRow>().AnyAsync(x => x.TenantId == tenantId, ct).ConfigureAwait(false))
                db.Add(new OrgRbacConfigRow { TenantId = tenantId, Document = JsonSerializer.Serialize(DefaultRbac(), Json) });
            if (actor is not null)
            {
                var audit = await AuditAsync(db, tenantId, actor, "org", "space.created", "创建企业组织空间", tenant, ct).ConfigureAwait(false);
                Notify(db, audit, "org", "企业组织空间已创建", name, "org-directory");
            }
            return row;
        }, ct, actor).ConfigureAwait(false);
    }

    private static PositionRow SeedPosition(IdentityDbContext db, OrganizationRow org, string tenant, string name, string code, bool responsible, bool isDefault)
    {
        var id = Guid.CreateVersion7();
        var row = new PositionRow
        {
            Id = id,
            TenantId = tenant,
            Name = name,
            OrganizationId = org.Id,
            Path = NodePath(null, id),
            Depth = 1,
            IsResponsible = responsible,
            IsDefault = isDefault
        };
        db.Add(row);
        db.Add(new OrgPositionMetaRow { PositionId = id, TenantId = tenant, Code = code, SortOrder = isDefault ? 0 : 10 });
        return row;
    }

    private static string NodePath(string? parent, Guid id) => (parent ?? "/") + id.ToString("D") + "/";

    internal static bool AllowsOrganizationType(string? parent, string? child) => parent switch
    {
        null => child is "group" or "company" or "agency" or "office" or "unit",
        "group" => child is "company" or "sub" or "dept",
        "company" => child is "sub" or "dept",
        "sub" or "dept" or "unit" => child == "dept",
        "agency" => child is "office" or "unit",
        "office" => child == "unit",
        _ => false
    };

    private static string BuildOrgFullPath(OrganizationRow row, Dictionary<Guid, OrganizationRow> allOrgs)
    {
        var names = new List<string> { row.Name };
        var cursor = row.ParentId;
        var guard = 0;
        while (cursor is { } pid && allOrgs.TryGetValue(pid, out var parent) && guard++ < 16)
        {
            names.Add(parent.Name);
            cursor = parent.ParentId;
        }
        names.Reverse();
        return string.Join("/", names);
    }

    internal Task<object> DirectoryAsync(Guid tenant, CancellationToken ct) => ReadAsync<object>(tenant, async db =>
    {
        var key = tenant.ToString("D");
        var nodes = await db.Set<OrganizationRow>().AsNoTracking().OrderBy(x => x.Path).ToArrayAsync(ct).ConfigureAwait(false);
        var positions = await db.Set<PositionRow>().AsNoTracking().OrderByDescending(x => x.IsDefault).ThenBy(x => x.Path).ToArrayAsync(ct).ConfigureAwait(false);
        var nodeMeta = await db.Set<OrgNodeMetaRow>().Where(x => x.TenantId == key).ToDictionaryAsync(x => x.OrganizationId, ct).ConfigureAwait(false);
        var posMeta = await db.Set<OrgPositionMetaRow>().Where(x => x.TenantId == key).ToDictionaryAsync(x => x.PositionId, ct).ConfigureAwait(false);
        var members = await db.Memberships.AsNoTracking().Where(x => !x.DirectoryDeleted).ToDictionaryAsync(x => x.Id, x => x.DisplayName, ct).ConfigureAwait(false);
        var rbac = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([key], ct).ConfigureAwait(false));

        var orgById = nodes.ToDictionary(x => x.Id);
        var orgPaths = nodes.ToDictionary(x => x.Id, x => BuildOrgFullPath(x, orgById));

        var parsedConstraints = posMeta.ToDictionary(
            kv => kv.Key,
            kv => NormalizeConstraints(JsonSerializer.Deserialize<PositionConstraints>(kv.Value.ConstraintsJson, Json)));
        var prePositionIds = parsedConstraints.Values
            .SelectMany(c => c.PrerequisitePositionIds ?? [])
            .ToHashSet();

        var groupsRaw = await db.Set<DirectoryGroupRow>().OrderBy(x => x.Name).Select(x => new
        {
            x.Id,
            x.Name,
            MemberCount = db.Set<MemberRelationRow>().Count(r => r.GroupId == x.Id &&
                db.Memberships.Any(m => m.Id == r.MembershipId && !m.DirectoryDeleted && m.Status != AccountStatuses.Purged))
        }).ToArrayAsync(ct).ConfigureAwait(false);

        var groups = groupsRaw
            .Select(g =>
            {
                var gm = rbac.GroupMetas.GetValueOrDefault(g.Id.ToString("D"));
                return new UserGroupView(g.Id, g.Name, gm?.Code ?? "yhz." + g.Id.ToString("N")[..6], gm?.SortOrder ?? 0, gm?.Description ?? "", g.MemberCount);
            })
            .OrderBy(g => g.SortOrder).ThenBy(g => g.Name)
            .ToArray();

        var orgViews = nodes
            .Select(x => OrgView(x, nodeMeta.GetValueOrDefault(x.Id), orgPaths[x.Id],
                x.ManagerMembershipId is { } id ? members.GetValueOrDefault(id) : null,
                rbac.OrgNotes.GetValueOrDefault(x.Id.ToString("D"), "")))
            .OrderBy(x => x.Depth).ThenBy(x => x.SortOrder).ThenBy(x => x.Name)
            .ToArray();

        var posViews = positions
            .Select(x => PosView(x, posMeta.GetValueOrDefault(x.Id),
                parsedConstraints.GetValueOrDefault(x.Id, PositionConstraints.Empty),
                orgById.GetValueOrDefault(x.OrganizationId)?.Name ?? "",
                orgPaths.GetValueOrDefault(x.OrganizationId, ""),
                prePositionIds.Contains(x.Id),
                x.ResponsibleMembershipId is { } uid ? members.GetValueOrDefault(uid) : null))
            .OrderByDescending(x => x.IsDefault).ThenBy(x => x.SortOrder).ThenBy(x => x.Name)
            .ToArray();

        return new
        {
            organizations = orgViews,
            positions = posViews,
            groups
        };
    }, ct);

    private static PositionConstraints NormalizeConstraints(PositionConstraints? raw)
    {
        if (raw is null) return PositionConstraints.Empty;
        var mutex = raw.MutexPositionIds ?? [];
        var prereq = raw.PrerequisitePositionIds ?? [];
        var types = (raw.ConstraintTypes ?? []).Distinct().ToList();
        if (mutex.Length > 0 && !types.Contains("mutex")) types.Add("mutex");
        if ((raw.MaxHolders is not null || raw.MaxPermissions is not null) && !types.Contains("cardinality")) types.Add("cardinality");
        if (prereq.Length > 0 && !types.Contains("prerequisite")) types.Add("prerequisite");
        var cond = raw.IsCondition ?? (types.Count > 0);
        if (!cond) return new([], null, [], false, [], null, raw.Description ?? "");
        return new(mutex, raw.MaxHolders, prereq, true, [.. types], raw.MaxPermissions, raw.Description ?? "");
    }

    private static OrganizationView OrgView(OrganizationRow row, OrgNodeMetaRow? meta, string fullPath, string? leader, string description) =>
        new(row.Id, row.ParentId, row.TypeCode, meta?.Code ?? row.Id.ToString("D"), row.Name, fullPath, meta?.Status ?? "active",
            meta?.SortOrder ?? 0, row.Depth, row.ManagerMembershipId, leader, row.ResponsiblePositionId, description);

    private static PositionView PosView(PositionRow row, OrgPositionMetaRow? meta, PositionConstraints rules,
        string orgName, string orgPath, bool isPre, string? dutyMemberName)
    {
        var fullPath = string.IsNullOrEmpty(orgPath) ? row.Name : orgPath + "/" + row.Name;
        return new(
            row.Id,
            row.OrganizationId,
            orgName,
            row.ParentId,
            meta?.Code ?? row.Id.ToString("D"),
            row.Name,
            fullPath,
            row.IsResponsible,
            row.IsDefault,
            "active",
            rules.MutexPositionIds ?? [],
            rules.MaxHolders,
            rules.PrerequisitePositionIds ?? [],
            meta?.SortOrder ?? 0,
            rules.Description ?? "",
            rules.IsCondition ?? false,
            rules.ConstraintTypes ?? [],
            rules.MaxPermissions,
            isPre,
            row.ParentId is null && !row.IsResponsible,
            row.ResponsibleMembershipId,
            dutyMemberName);
    }

    private Task<T> DirectoryWriteAsync<T>(Guid tenant, string? actor, Func<IdentityDbContext, DirectoryEventBatch, Task<T>> write, CancellationToken ct, bool members = false)
    {
        IReadOnlyList<DirectoryChange> changes = [];
        return WriteAsync(tenant, async db =>
        {
            if (members) await IdentitySql.LockAsync(db, "members:" + tenant.ToString("D"), ct).ConfigureAwait(false);
            var directoryLock = await DirectoryEventBatch.LockDirectoryAsync(db, tenant, ct).ConfigureAwait(false);
            var events = new DirectoryEventBatch();
            var result = await write(db, events).ConfigureAwait(false);
            changes = await events.RaiseAsync(db, directoryLock, ct).ConfigureAwait(false);
            return result;
        }, ct, actor, () => DirectoryEventBatch.EnsurePublished(changes));
    }

    internal async Task<OrganizationView> SaveOrganizationAsync(Guid tenant, string actor, Guid? id, OrganizationInputView input, CancellationToken ct)
    {
        var settings = await context.SystemSettings.ActiveAsync(ct).ConfigureAwait(false);
        var maxOrgDepth = Math.Clamp(settings?.Basic.OrgLevel ?? 9, 1, 9);
        var defaultPosName = string.IsNullOrWhiteSpace(settings?.Basic.DefaultPositionName) ? "默认岗位" : settings!.Basic.DefaultPositionName.Trim();

        return await DirectoryWriteAsync(tenant, actor, async (db, events) =>
        {
            var name = Required(input.Name, 50);
            var type = input.OrgType ?? "";
            if (!OrgTypes.Any(t => t.Code == type)) throw Invalid();
            var tenantId = tenant.ToString("D");
            var orgs = db.Set<OrganizationRow>();
            var row = id is { } existing ? await orgs.SingleOrDefaultAsync(x => x.Id == existing, ct).ConfigureAwait(false) ?? throw Missing() :
                new OrganizationRow { Id = Guid.CreateVersion7(), TenantId = tenantId };

            var existingMeta = id is null ? null : await db.Set<OrgNodeMetaRow>().SingleOrDefaultAsync(x => x.OrganizationId == row.Id && x.TenantId == tenantId, ct).ConfigureAwait(false);
            string code;
            if (existingMeta is not null && !string.IsNullOrWhiteSpace(existingMeta.Code))
            {
                if (!string.IsNullOrWhiteSpace(input.Code) && !string.Equals(Code(input.Code), existingMeta.Code, StringComparison.OrdinalIgnoreCase))
                    throw Invalid();
                code = existingMeta.Code;
            }
            else
            {
                code = string.IsNullOrWhiteSpace(input.Code) ? AutoCode("zz") : Code(input.Code);
            }
            if (await db.Set<OrgNodeMetaRow>().AnyAsync(x => x.TenantId == tenantId && x.Code == code && x.OrganizationId != row.Id, ct).ConfigureAwait(false))
                throw Conflict();

            var requestedParent = input.HasParentId ? input.ParentId : row.ParentId;
            var parent = requestedParent is { } parentId ? await orgs.SingleOrDefaultAsync(x => x.Id == parentId, ct).ConfigureAwait(false) ?? throw Invalid() : null;
            if (!AllowsOrganizationType(parent?.TypeCode, type) || id is not null && parent?.Path.StartsWith(row.Path, StringComparison.Ordinal) == true) throw Invalid();
            if (parent is null && await orgs.AnyAsync(x => x.ParentId == null && x.Id != row.Id, ct).ConfigureAwait(false)) throw Conflict();
            if (await orgs.AnyAsync(x => x.ParentId == requestedParent && x.Name == name && x.Id != row.Id, ct).ConfigureAwait(false))
                throw Conflict();
            if (!await db.Set<OrganizationTypeRow>().AnyAsync(x => x.Code == type, ct).ConfigureAwait(false))
                db.Add(new OrganizationTypeRow { TenantId = tenantId, Code = type, Name = OrgTypes.Single(x => x.Code == type).Name });

            var descendants = id is null ? [] : await orgs.Where(x => x.Id != row.Id && x.Path.StartsWith(row.Path)).ToArrayAsync(ct).ConfigureAwait(false);
            if (descendants.Any(x => x.ParentId == row.Id && !AllowsOrganizationType(type, x.TypeCode))) throw Invalid();

            var oldPath = row.Path;
            var oldParent = row.ParentId;
            var path = NodePath(parent?.Path, row.Id);
            var depth = (parent?.Depth ?? 0) + 1;
            var shift = depth - row.Depth;
            if (depth > maxOrgDepth || descendants.Any(x => x.Depth + shift > maxOrgDepth)) throw Invalid();
            foreach (var child in descendants) { child.Path = path + child.Path[oldPath.Length..]; child.Depth += shift; }

            row.Name = name; row.TypeCode = type; row.ParentId = parent?.Id; row.Path = path; row.Depth = depth;
            PositionRow? createdDefaultPos = null;
            if (id is null)
            {
                db.Add(row);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                createdDefaultPos = SeedPosition(db, row, tenantId, defaultPosName, AutoCode("gw"), responsible: true, isDefault: true);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                row.ResponsiblePositionId = createdDefaultPos.Id;
                events.Add(rev => new DirectoryOrganizationCreatedEvent(rev, row.Id, row.ParentId, type, path, depth, null, createdDefaultPos.Id));
                events.Add(rev => new DirectoryPositionCreatedEvent(rev, createdDefaultPos.Id, row.Id, null, createdDefaultPos.Path, 1, true, true, null));
            }
            else
            {
                if (oldParent != row.ParentId)
                    events.Add(rev => new DirectoryOrganizationMovedEvent(rev, row.Id, row.ParentId, oldParent, path, oldPath, depth));
                events.Add(rev => new DirectoryOrganizationUpdatedEvent(rev, row.Id, row.ParentId, type, path, depth, row.ManagerMembershipId, row.ResponsiblePositionId));
            }

            var meta = existingMeta;
            if (meta is null) db.Add(meta = new OrgNodeMetaRow { OrganizationId = row.Id, TenantId = tenantId });
            meta.Code = code;
            meta.SortOrder = input.SortOrder ?? meta.SortOrder;

            var rbacRow = await RbacRowAsync(db, tenantId, ct).ConfigureAwait(false);
            var rbac = ParseRbac(rbacRow);
            var desc = input.Description is null
                ? rbac.OrgNotes.GetValueOrDefault(row.Id.ToString("D"), "")
                : (OptionalText(input.Description, 500) ?? "");
            if (string.IsNullOrEmpty(desc)) rbac.OrgNotes.Remove(row.Id.ToString("D"));
            else rbac.OrgNotes[row.Id.ToString("D")] = desc;
            if (id is not null && oldParent != row.ParentId)
                await PruneCascadingGrantsAsync(db, rbac, ct).ConfigureAwait(false);
            rbacRow.Revision++;
            rbacRow.Document = JsonSerializer.Serialize(rbac, Json);

            await AuditAsync(db, tenantId, actor, "org", id is null ? "org.created" : "org.updated", "保存组织节点", row.Id, ct).ConfigureAwait(false);
            var allOrgs = await orgs.AsNoTracking().Where(x => x.Id != row.Id).ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
            allOrgs[row.Id] = row;
            var leader = row.ManagerMembershipId is { } leaderId ? await db.Memberships.Where(x => x.Id == leaderId).Select(x => x.DisplayName).SingleOrDefaultAsync(ct).ConfigureAwait(false) : null;
            return OrgView(row, meta, BuildOrgFullPath(row, allOrgs), leader, desc);
        }, ct).ConfigureAwait(false);
    }

    internal Task<bool> DeleteOrganizationAsync(Guid tenant, string actor, Guid id, CancellationToken ct) =>
        DirectoryWriteAsync(tenant, actor, async (db, events) =>
        {
            var key = tenant.ToString("D");
            var row = await db.Set<OrganizationRow>().SingleOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false) ?? throw Missing();
            var orgPositions = await db.Set<PositionRow>().Where(x => x.OrganizationId == id).ToArrayAsync(ct).ConfigureAwait(false);
            var orgPosIds = orgPositions.Select(p => p.Id).ToArray();
            if (await db.Set<OrganizationRow>().AnyAsync(x => x.ParentId == id, ct).ConfigureAwait(false) ||
                orgPositions.Any(x => !x.IsDefault) ||
                await db.Set<MemberRelationRow>().AnyAsync(x => x.OrganizationId == id || (x.PositionId != null && orgPosIds.Contains(x.PositionId.Value)), ct).ConfigureAwait(false) ||
                await HasPendingTargetAsync(db, key, id, null, ct).ConfigureAwait(false))
                throw Conflict();

            if (row.ResponsiblePositionId is not null)
            {
                row.ResponsiblePositionId = null;
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            foreach (var defPos in orgPositions)
            {
                var pMeta = await db.Set<OrgPositionMetaRow>().SingleOrDefaultAsync(x => x.PositionId == defPos.Id && x.TenantId == key, ct).ConfigureAwait(false);
                if (pMeta is not null) db.Remove(pMeta);
                db.Remove(defPos);
                events.Add(rev => new DirectoryPositionDeletedEvent(rev, defPos.Id, id, defPos.ParentId, defPos.Path));
            }
            if (orgPositions.Length > 0)
                await db.SaveChangesAsync(ct).ConfigureAwait(false);

            db.Remove(row);
            var meta = await db.Set<OrgNodeMetaRow>().SingleOrDefaultAsync(x => x.OrganizationId == id && x.TenantId == key, ct).ConfigureAwait(false);
            if (meta is not null) db.Remove(meta);

            var rbacRow = await RbacRowAsync(db, key, ct).ConfigureAwait(false);
            var rbac = ParseRbac(rbacRow);
            rbac.OrgNotes.Remove(id.ToString("D"));
            rbac.Grants.Remove(GrantKey("org", id));
            foreach (var defPos in orgPositions) rbac.Grants.Remove(GrantKey("position", defPos.Id));
            foreach (var role in rbac.Roles) role.Bindings.RemoveAll(b => b.TargetType == "org" && b.TargetId == id);
            foreach (var pg in rbac.PermissionGroups) pg.Members.RemoveAll(m => m.TargetType == "org" && m.TargetId == id);
            rbacRow.Revision++;
            rbacRow.Document = JsonSerializer.Serialize(rbac, Json);

            events.Add(rev => new DirectoryOrganizationDeletedEvent(rev, id, row.ParentId, row.Path));
            await AuditAsync(db, key, actor, "org", "org.deleted", "删除组织节点", id, ct).ConfigureAwait(false);
            return true;
        }, ct);

    internal async Task<PositionView> SavePositionAsync(Guid tenant, string actor, Guid? id, PositionInputView input, CancellationToken ct)
    {
        var settings = await context.SystemSettings.ActiveAsync(ct).ConfigureAwait(false);
        var maxPosDepth = Math.Clamp(settings?.Basic.PositionLevel ?? 9, 1, 20);

        return await DirectoryWriteAsync(tenant, actor, async (db, events) =>
        {
            var tenantId = tenant.ToString("D");
            var name = Required(input.Name, 50);
            var org = await db.Set<OrganizationRow>().SingleOrDefaultAsync(x => x.Id == input.OrganizationId, ct).ConfigureAwait(false) ?? throw Invalid();
            var positions = db.Set<PositionRow>();
            var row = id is { } existing ? await positions.SingleOrDefaultAsync(x => x.Id == existing, ct).ConfigureAwait(false) ?? throw Missing() :
                new PositionRow { Id = Guid.CreateVersion7(), TenantId = tenantId };

            var existingMeta = id is null ? null : await db.Set<OrgPositionMetaRow>().SingleOrDefaultAsync(x => x.PositionId == row.Id && x.TenantId == tenantId, ct).ConfigureAwait(false);
            var code = string.IsNullOrWhiteSpace(input.Code)
                ? (existingMeta?.Code ?? AutoCode("gw"))
                : Code(input.Code);
            if (await db.Set<OrgPositionMetaRow>().AnyAsync(x => x.TenantId == tenantId && x.Code == code && x.PositionId != row.Id, ct).ConfigureAwait(false))
                throw Conflict();

            if (await positions.AnyAsync(x => x.OrganizationId == input.OrganizationId && x.Name == name && x.Id != row.Id, ct).ConfigureAwait(false))
                throw Conflict();

            var parent = input.ParentPositionId is { } pid
                ? await positions.SingleOrDefaultAsync(x => x.Id == pid && x.OrganizationId == input.OrganizationId, ct).ConfigureAwait(false) ?? throw Invalid()
                : null;
            if (parent?.IsDefault == true) throw Invalid();
            if (id is not null && parent?.Path.StartsWith(row.Path, StringComparison.Ordinal) == true) throw Invalid();
            if (input.IsDefault && await positions.AnyAsync(x => x.OrganizationId == input.OrganizationId && x.IsDefault && x.Id != row.Id, ct).ConfigureAwait(false))
                throw Conflict();

            var rawMutex = input.MutexPositionIds?.Distinct().ToArray() ?? [];
            var rawPrereq = input.PrerequisitePositionIds?.Distinct().ToArray() ?? [];
            var requestedTypes = (input.ConstraintTypes ?? []).Where(x => x is "mutex" or "cardinality" or "prerequisite").Distinct().ToList();
            if (input.ConstraintTypes is null)
            {
                if (rawMutex.Length > 0) requestedTypes.Add("mutex");
                if (input.MaxHolders is not null || input.MaxPermissions is not null) requestedTypes.Add("cardinality");
                if (rawPrereq.Length > 0) requestedTypes.Add("prerequisite");
            }
            var isCondition = input.IsCondition ?? (requestedTypes.Count > 0);
            var mutex = isCondition && requestedTypes.Contains("mutex") ? rawMutex : [];
            var maxHolders = isCondition && requestedTypes.Contains("cardinality") ? input.MaxHolders : null;
            var maxPermissions = isCondition && requestedTypes.Contains("cardinality") ? input.MaxPermissions : null;
            var prerequisites = isCondition && requestedTypes.Contains("prerequisite") ? rawPrereq : [];
            var references = mutex.Union(prerequisites).ToArray();

            if (maxHolders <= 0 || maxPermissions <= 0 || references.Length > 100 || references.Contains(row.Id) || mutex.Intersect(prerequisites).Any() ||
                await positions.CountAsync(x => references.Contains(x.Id), ct).ConfigureAwait(false) != references.Length)
                throw Invalid();

            var allMetas = await db.Set<OrgPositionMetaRow>().Where(x => x.TenantId == tenantId).ToDictionaryAsync(x => x.PositionId, ct).ConfigureAwait(false);
            var isReferencedAsPre = allMetas.Values.Any(m =>
                m.PositionId != row.Id &&
                (NormalizeConstraints(JsonSerializer.Deserialize<PositionConstraints>(m.ConstraintsJson, Json)).PrerequisitePositionIds ?? []).Contains(row.Id));
            if (isReferencedAsPre && prerequisites.Length > 0) throw Conflict();
            foreach (var reqId in prerequisites)
            {
                if (allMetas.TryGetValue(reqId, out var reqMeta))
                {
                    var reqRules = NormalizeConstraints(JsonSerializer.Deserialize<PositionConstraints>(reqMeta.ConstraintsJson, Json));
                    if (reqRules.PrerequisitePositionIds is { Length: > 0 }) throw Conflict();
                }
            }

            var rbacRow = await RbacRowAsync(db, tenantId, ct).ConfigureAwait(false);
            var rbac = ParseRbac(rbacRow);

            if (id is not null)
            {
                var currentHolders = await db.Set<MemberRelationRow>()
                    .Where(x => x.PositionId == row.Id && db.Memberships.Any(m => m.Id == x.MembershipId && !m.DirectoryDeleted))
                    .Select(x => x.MembershipId)
                    .Distinct()
                    .ToArrayAsync(ct).ConfigureAwait(false);

                if (maxHolders is { } mLimit && currentHolders.Length > mLimit) throw Conflict();
                if (maxPermissions is { } pLimit)
                {
                    var posGrant = rbac.Grants.GetValueOrDefault(GrantKey("position", row.Id)) ?? OrgGrantSet.Empty;
                    if (CountNonDirectoryMenus(rbac.Menus, posGrant.MenuIds) > pLimit) throw Conflict();
                }
                if (mutex.Length > 0 && currentHolders.Length > 0)
                {
                    var conflict = await db.Set<MemberRelationRow>().AnyAsync(x =>
                        currentHolders.Contains(x.MembershipId) && x.PositionId != null && mutex.Contains(x.PositionId.Value), ct).ConfigureAwait(false);
                    if (conflict) throw Conflict();
                }
                if (prerequisites.Length > 0 && currentHolders.Length > 0)
                {
                    foreach (var holderId in currentHolders)
                    {
                        var heldPos = await db.Set<MemberRelationRow>()
                            .Where(x => x.MembershipId == holderId && x.PositionId != null)
                            .Select(x => x.PositionId!.Value)
                            .ToArrayAsync(ct).ConfigureAwait(false);
                        if (prerequisites.Except(heldPos).Any()) throw Conflict();
                    }
                }
            }

            // 支持跨组织迁移岗位：同步迁移子岗位组织归属与在岗成员的组织关联
            var descendants = id is null ? [] : await positions.Where(x => x.Id != row.Id && x.Path.StartsWith(row.Path)).ToArrayAsync(ct).ConfigureAwait(false);
            var oldOrgId = row.OrganizationId;
            if (id is not null && oldOrgId != input.OrganizationId)
            {
                if (await HasPendingTargetAsync(db, tenantId, null, row.Id, ct).ConfigureAwait(false)) throw Conflict();
                var oldOrg = await db.Set<OrganizationRow>().SingleOrDefaultAsync(x => x.Id == oldOrgId, ct).ConfigureAwait(false);
                if (oldOrg?.ResponsiblePositionId == row.Id) oldOrg.ResponsiblePositionId = null;
                foreach (var descPos in descendants) descPos.OrganizationId = input.OrganizationId;

                var movedPosIds = descendants.Select(d => d.Id).Append(row.Id).ToArray();
                var holderMembers = await db.Set<MemberRelationRow>()
                    .Where(r => r.PositionId != null && movedPosIds.Contains(r.PositionId.Value))
                    .Select(r => r.MembershipId)
                    .Distinct()
                    .ToArrayAsync(ct).ConfigureAwait(false);
                foreach (var mid in holderMembers)
                {
                    if (!await db.Set<MemberRelationRow>().AnyAsync(r => r.MembershipId == mid && r.OrganizationId == input.OrganizationId, ct).ConfigureAwait(false))
                    {
                        db.Add(new MemberRelationRow
                        {
                            Id = Guid.CreateVersion7(),
                            TenantId = tenantId,
                            MembershipId = mid,
                            TargetType = "organization",
                            IsPrimary = false,
                            OrganizationId = input.OrganizationId
                        });
                    }
                }
            }

            var oldPath = row.Path;
            var oldParent = row.ParentId;
            var path = NodePath(parent?.Path, row.Id);
            var depth = (parent?.Depth ?? 0) + 1;
            var shift = depth - row.Depth;
            if (depth > maxPosDepth || descendants.Any(x => x.Depth + shift > maxPosDepth)) throw Invalid();
            foreach (var child in descendants) { child.Path = path + child.Path[oldPath.Length..]; child.Depth += shift; }

            var effectiveResponsible = input.IsResponsible && parent is null;
            if (effectiveResponsible)
            {
                foreach (var sibling in await positions.Where(x => x.OrganizationId == input.OrganizationId && x.IsResponsible && x.Id != row.Id).ToArrayAsync(ct).ConfigureAwait(false))
                {
                    sibling.IsResponsible = false;
                    events.Add(rev => new DirectoryPositionUpdatedEvent(rev, sibling.Id, sibling.OrganizationId, sibling.ParentId, sibling.Path, sibling.Depth, sibling.IsDefault, false, sibling.ResponsibleMembershipId));
                }
                org.ResponsiblePositionId = row.Id;
            }
            else if (org.ResponsiblePositionId == row.Id && !effectiveResponsible)
            {
                org.ResponsiblePositionId = null;
            }

            row.Name = name;
            row.OrganizationId = input.OrganizationId;
            row.ParentId = parent?.Id;
            row.Path = path;
            row.Depth = depth;
            row.IsDefault = input.IsDefault;
            row.IsResponsible = effectiveResponsible;

            if (id is null)
            {
                db.Add(row);
                events.Add(rev => new DirectoryPositionCreatedEvent(rev, row.Id, row.OrganizationId, row.ParentId, path, depth, row.IsDefault, row.IsResponsible, null));
            }
            else
            {
                if (oldParent != row.ParentId)
                    events.Add(rev => new DirectoryPositionMovedEvent(rev, row.Id, row.OrganizationId, row.ParentId, oldParent, path, oldPath, depth));
                events.Add(rev => new DirectoryPositionUpdatedEvent(rev, row.Id, row.OrganizationId, row.ParentId, path, depth, row.IsDefault, row.IsResponsible, row.ResponsibleMembershipId));
            }

            var meta = existingMeta;
            var oldConstraints = meta is null
                ? PositionConstraints.Empty
                : NormalizeConstraints(JsonSerializer.Deserialize<PositionConstraints>(meta.ConstraintsJson, Json));
            if (meta is null) db.Add(meta = new OrgPositionMetaRow { PositionId = row.Id, TenantId = tenantId });
            meta.Code = code;
            meta.SortOrder = input.SortOrder ?? meta.SortOrder;

            var description = input.Description is null
                ? (oldConstraints.Description ?? "")
                : (OptionalText(input.Description, 500) ?? "");
            var nextConstraints = new PositionConstraints(
                mutex,
                maxHolders,
                prerequisites,
                isCondition,
                isCondition ? [.. requestedTypes] : [],
                maxPermissions,
                description);
            meta.ConstraintsJson = JsonSerializer.Serialize(nextConstraints, Json);

            // 双向自动同步互斥岗位关系
            var oldMutex = oldConstraints.MutexPositionIds ?? [];
            foreach (var removedId in oldMutex.Except(mutex))
            {
                if (allMetas.TryGetValue(removedId, out var otherMeta))
                {
                    var otherRules = NormalizeConstraints(JsonSerializer.Deserialize<PositionConstraints>(otherMeta.ConstraintsJson, Json));
                    var nextOtherMutex = (otherRules.MutexPositionIds ?? []).Where(x => x != row.Id).ToArray();
                    var nextOtherTypes = nextOtherMutex.Length == 0
                        ? (otherRules.ConstraintTypes ?? []).Where(t => t != "mutex").ToArray()
                        : (otherRules.ConstraintTypes ?? []);
                    otherMeta.ConstraintsJson = JsonSerializer.Serialize(otherRules with
                    {
                        MutexPositionIds = nextOtherMutex,
                        ConstraintTypes = nextOtherTypes,
                        IsCondition = nextOtherTypes.Length > 0
                    }, Json);
                }
            }
            foreach (var addedId in mutex)
            {
                if (!allMetas.TryGetValue(addedId, out var otherMeta))
                {
                    db.Add(otherMeta = new OrgPositionMetaRow { PositionId = addedId, TenantId = tenantId, Code = AutoCode("gw") });
                    allMetas[addedId] = otherMeta;
                }
                var otherRules = NormalizeConstraints(JsonSerializer.Deserialize<PositionConstraints>(otherMeta.ConstraintsJson, Json));
                var nextOtherMutex = (otherRules.MutexPositionIds ?? []).Append(row.Id).Distinct().ToArray();
                var nextOtherTypes = (otherRules.ConstraintTypes ?? []).Append("mutex").Distinct().ToArray();
                otherMeta.ConstraintsJson = JsonSerializer.Serialize(otherRules with
                {
                    IsCondition = true,
                    ConstraintTypes = nextOtherTypes,
                    MutexPositionIds = nextOtherMutex
                }, Json);
            }

            if (id is not null && (oldParent != row.ParentId || oldOrgId != row.OrganizationId))
            {
                await PruneCascadingGrantsAsync(db, rbac, ct).ConfigureAwait(false);
                rbacRow.Revision++;
                rbacRow.Document = JsonSerializer.Serialize(rbac, Json);
            }

            await AuditAsync(db, tenantId, actor, "org", id is null ? "position.created" : "position.updated", "保存岗位", row.Id, ct).ConfigureAwait(false);
            var allOrgs = await db.Set<OrganizationRow>().AsNoTracking().ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
            var dutyMemberName = row.ResponsibleMembershipId is { } uid
                ? await db.Memberships.Where(m => m.Id == uid).Select(m => m.DisplayName).SingleOrDefaultAsync(ct).ConfigureAwait(false)
                : null;
            return PosView(row, meta, nextConstraints, org.Name, BuildOrgFullPath(org, allOrgs), isReferencedAsPre, dutyMemberName);
        }, ct).ConfigureAwait(false);
    }

    internal Task<object> SetDutyPositionAsync(Guid tenant, string actor, Guid positionId, CancellationToken ct) =>
        DirectoryWriteAsync<object>(tenant, actor, async (db, events) =>
        {
            var tenantId = tenant.ToString("D");
            var row = await db.Set<PositionRow>().SingleOrDefaultAsync(x => x.Id == positionId, ct).ConfigureAwait(false) ?? throw Missing();
            if (row.ParentId is not null) throw Invalid();
            var org = await db.Set<OrganizationRow>().SingleAsync(x => x.Id == row.OrganizationId, ct).ConfigureAwait(false);
            foreach (var sibling in await db.Set<PositionRow>().Where(x => x.OrganizationId == row.OrganizationId && x.IsResponsible && x.Id != row.Id).ToArrayAsync(ct).ConfigureAwait(false))
            {
                sibling.IsResponsible = false;
                events.Add(rev => new DirectoryPositionUpdatedEvent(rev, sibling.Id, sibling.OrganizationId, sibling.ParentId, sibling.Path, sibling.Depth, sibling.IsDefault, false, sibling.ResponsibleMembershipId));
            }
            row.IsResponsible = true;
            org.ResponsiblePositionId = row.Id;
            events.Add(rev => new DirectoryPositionUpdatedEvent(rev, row.Id, row.OrganizationId, row.ParentId, row.Path, row.Depth, row.IsDefault, true, row.ResponsibleMembershipId));
            events.Add(rev => new DirectoryOrganizationUpdatedEvent(rev, org.Id, org.ParentId, org.TypeCode, org.Path, org.Depth, org.ManagerMembershipId, row.Id));
            await AuditAsync(db, tenantId, actor, "org", "position.duty_set", "设置组织责任岗位", row.Id, ct).ConfigureAwait(false);
            return new { positionId = row.Id, organizationId = org.Id, isResponsible = true };
        }, ct);

    internal Task<object> SetPositionDutyUserAsync(Guid tenant, string actor, Guid positionId, DutyUserInput input, CancellationToken ct) =>
        DirectoryWriteAsync<object>(tenant, actor, async (db, events) =>
        {
            var tenantId = tenant.ToString("D");
            var row = await db.Set<PositionRow>().SingleOrDefaultAsync(x => x.Id == positionId, ct).ConfigureAwait(false) ?? throw Missing();
            if (input.MembershipId is { } mid)
            {
                var holds = await db.Set<MemberRelationRow>().AnyAsync(r => r.MembershipId == mid && r.PositionId == positionId, ct).ConfigureAwait(false);
                if (!holds) throw Invalid();
                row.ResponsibleMembershipId = mid;
                var org = await db.Set<OrganizationRow>().SingleAsync(x => x.Id == row.OrganizationId, ct).ConfigureAwait(false);
                if (row.IsResponsible) SetLeader(events, org, mid);
            }
            else
            {
                var prev = row.ResponsibleMembershipId;
                row.ResponsibleMembershipId = null;
                if (row.IsResponsible && prev is not null)
                {
                    var org = await db.Set<OrganizationRow>().SingleAsync(x => x.Id == row.OrganizationId, ct).ConfigureAwait(false);
                    if (org.ManagerMembershipId == prev) SetLeader(events, org, null);
                }
            }
            events.Add(rev => new DirectoryPositionUpdatedEvent(rev, row.Id, row.OrganizationId, row.ParentId, row.Path, row.Depth, row.IsDefault, row.IsResponsible, row.ResponsibleMembershipId));
            await AuditAsync(db, tenantId, actor, "org", "position.duty_user_set", "设置岗位责任人", row.Id, ct).ConfigureAwait(false);
            return new { positionId = row.Id, dutyMembershipId = row.ResponsibleMembershipId };
        }, ct);

    internal Task<bool> DeletePositionAsync(Guid tenant, string actor, Guid id, CancellationToken ct) =>
        DirectoryWriteAsync(tenant, actor, async (db, events) =>
        {
            var key = tenant.ToString("D");
            var row = await db.Set<PositionRow>().SingleOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false) ?? throw Missing();
            if (row.IsDefault ||
                await db.Set<PositionRow>().AnyAsync(x => x.ParentId == id, ct).ConfigureAwait(false) ||
                await db.Set<MemberRelationRow>().AnyAsync(x => x.PositionId == id, ct).ConfigureAwait(false) ||
                await HasPendingTargetAsync(db, key, null, id, ct).ConfigureAwait(false))
                throw Conflict();

            var metas = await db.Set<OrgPositionMetaRow>().Where(x => x.TenantId == key).ToArrayAsync(ct).ConfigureAwait(false);
            foreach (var meta in metas)
            {
                if (meta.PositionId == id) { db.Remove(meta); continue; }
                var rules = NormalizeConstraints(JsonSerializer.Deserialize<PositionConstraints>(meta.ConstraintsJson, Json));
                if (rules.PrerequisitePositionIds?.Contains(id) == true) throw Conflict();
                if (rules.MutexPositionIds?.Contains(id) == true)
                {
                    var nextMutex = rules.MutexPositionIds.Where(x => x != id).ToArray();
                    var nextTypes = nextMutex.Length == 0
                        ? (rules.ConstraintTypes ?? []).Where(t => t != "mutex").ToArray()
                        : (rules.ConstraintTypes ?? []);
                    meta.ConstraintsJson = JsonSerializer.Serialize(rules with
                    {
                        MutexPositionIds = nextMutex,
                        ConstraintTypes = nextTypes,
                        IsCondition = nextTypes.Length > 0
                    }, Json);
                }
            }

            var org = await db.Set<OrganizationRow>().SingleOrDefaultAsync(x => x.Id == row.OrganizationId, ct).ConfigureAwait(false);
            if (org?.ResponsiblePositionId == id)
            {
                org.ResponsiblePositionId = null;
                events.Add(rev => new DirectoryOrganizationUpdatedEvent(rev, org.Id, org.ParentId, org.TypeCode, org.Path, org.Depth, org.ManagerMembershipId, null));
            }

            var rbacRow = await RbacRowAsync(db, key, ct).ConfigureAwait(false);
            var rbac = ParseRbac(rbacRow);
            rbac.Grants.Remove(GrantKey("position", id));
            foreach (var role in rbac.Roles) role.Bindings.RemoveAll(b => b.TargetType == "position" && b.TargetId == id);
            foreach (var pg in rbac.PermissionGroups) pg.Members.RemoveAll(m => m.TargetType == "position" && m.TargetId == id);
            for (var i = 0; i < rbac.Identities.Count; i++)
            {
                if (rbac.Identities[i].PositionIds.Contains(id))
                    rbac.Identities[i] = rbac.Identities[i] with { PositionIds = rbac.Identities[i].PositionIds.Where(p => p != id).ToArray() };
            }
            rbacRow.Revision++;
            rbacRow.Document = JsonSerializer.Serialize(rbac, Json);

            db.Remove(row);
            events.Add(rev => new DirectoryPositionDeletedEvent(rev, id, row.OrganizationId, row.ParentId, row.Path));
            await AuditAsync(db, key, actor, "org", "position.deleted", "删除岗位", id, ct).ConfigureAwait(false);
            return true;
        }, ct);

    internal Task<UserGroupView> SaveGroupAsync(Guid tenant, string actor, Guid? id, GroupSaveInput input, CancellationToken ct) =>
        DirectoryWriteAsync(tenant, actor, async (db, _) =>
        {
            var key = tenant.ToString("D");
            var name = Required(input.Name, 50);
            if (await db.Set<DirectoryGroupRow>().AnyAsync(x => x.Name == name && x.Id != id, ct).ConfigureAwait(false))
                throw Conflict();

            DirectoryGroupRow row;
            if (id is { } groupId)
            {
                row = await db.Set<DirectoryGroupRow>().SingleOrDefaultAsync(x => x.Id == groupId, ct).ConfigureAwait(false) ?? throw Missing();
                row.Name = name;
            }
            else
            {
                row = new DirectoryGroupRow { Id = Guid.CreateVersion7(), TenantId = key, Name = name };
                db.Add(row);
            }

            var rbacRow = await RbacRowAsync(db, key, ct).ConfigureAwait(false);
            var rbac = ParseRbac(rbacRow);
            var existingMeta = rbac.GroupMetas.GetValueOrDefault(row.Id.ToString("D"));
            var code = string.IsNullOrWhiteSpace(input.Code)
                ? (existingMeta?.Code ?? AutoCode("yhz"))
                : Code(input.Code);
            if (rbac.GroupMetas.Any(kv => kv.Key != row.Id.ToString("D") && string.Equals(kv.Value.Code, code, StringComparison.OrdinalIgnoreCase)))
                throw Conflict();

            var meta = new GroupMetaRecord(code, input.SortOrder ?? existingMeta?.SortOrder ?? 0, OptionalText(input.Description, 500) ?? existingMeta?.Description ?? "");
            rbac.GroupMetas[row.Id.ToString("D")] = meta;
            rbacRow.Revision++;
            rbacRow.Document = JsonSerializer.Serialize(rbac, Json);

            await AuditAsync(db, key, actor, "org", id is null ? "group.created" : "group.updated", id is null ? "创建用户组" : "编辑用户组", row.Id, ct).ConfigureAwait(false);
            var count = id is null ? 0 : await db.Set<MemberRelationRow>().CountAsync(r => r.GroupId == row.Id &&
                db.Memberships.Any(m => m.Id == r.MembershipId && !m.DirectoryDeleted && m.Status != AccountStatuses.Purged), ct).ConfigureAwait(false);
            return new UserGroupView(row.Id, row.Name, meta.Code, meta.SortOrder, meta.Description, count);
        }, ct);

    internal Task<bool> DeleteGroupAsync(Guid tenant, string actor, Guid groupId, CancellationToken ct) =>
        DirectoryWriteAsync(tenant, actor, async (db, events) =>
        {
            var key = tenant.ToString("D");
            var row = await db.Set<DirectoryGroupRow>().SingleOrDefaultAsync(x => x.Id == groupId, ct).ConfigureAwait(false) ?? throw Missing();
            var ids = await db.Set<MemberRelationRow>().Where(x => x.GroupId == groupId).Select(x => x.MembershipId).OrderBy(x => x).ToArrayAsync(ct).ConfigureAwait(false);
            foreach (var memberId in ids)
            {
                var member = await db.Memberships.SingleAsync(x => x.Id == memberId, ct).ConfigureAwait(false);
                var relations = await db.Set<MemberRelationRow>().Where(x => x.MembershipId == memberId).ToArrayAsync(ct).ConfigureAwait(false);
                db.RemoveRange(relations.Where(x => x.GroupId == groupId));
                member.IdentityRevision++;
                var prior = relations.Select(AsRelation).ToArray();
                var current = relations.Where(x => x.GroupId != groupId).Select(AsRelation).ToArray();
                events.Add(rev => new DirectoryMemberRelationsChangedEvent(rev, member.Id, member.PersonId, member.IdentityRevision, current, prior));
            }
            db.Remove(row);

            var rbacRow = await RbacRowAsync(db, key, ct).ConfigureAwait(false);
            var rbac = ParseRbac(rbacRow);
            if (rbac.GroupMetas.Remove(groupId.ToString("D")))
            {
                rbacRow.Revision++;
                rbacRow.Document = JsonSerializer.Serialize(rbac, Json);
            }

            await AuditAsync(db, key, actor, "org", "group.deleted", "删除用户组", row.Id, ct).ConfigureAwait(false);
            return true;
        }, ct);

    internal Task<object> ModifyGroupMembersAsync(Guid tenant, string actor, Guid groupId, GroupMembersInput input, bool remove, CancellationToken ct) =>
        DirectoryWriteAsync<object>(tenant, actor, async (db, events) =>
        {
            var key = tenant.ToString("D");
            if (!await db.Set<DirectoryGroupRow>().AnyAsync(x => x.Id == groupId, ct).ConfigureAwait(false))
                throw Missing();
            var ids = (input.MembershipIds ?? []).Distinct().Order().ToArray();
            if (ids.Length is 0 or > 200) throw Invalid();

            var affected = 0;
            foreach (var memberId in ids)
            {
                var member = await MemberRowAsync(db, memberId, ct).ConfigureAwait(false);
                var relations = await db.Set<MemberRelationRow>().Where(x => x.MembershipId == memberId).ToArrayAsync(ct).ConfigureAwait(false);
                var existing = relations.FirstOrDefault(x => x.GroupId == groupId);
                if (remove)
                {
                    if (existing is null) continue;
                    db.Remove(existing);
                    member.IdentityRevision++;
                    var prior = relations.Select(AsRelation).ToArray();
                    var current = relations.Where(x => x.Id != existing.Id).Select(AsRelation).ToArray();
                    events.Add(rev => new DirectoryMemberRelationsChangedEvent(rev, member.Id, member.PersonId, member.IdentityRevision, current, prior));
                    affected++;
                }
                else
                {
                    if (existing is not null) continue;
                    var prior = relations.Select(AsRelation).ToArray();
                    var added = new MemberRelation("group", groupId, false);
                    db.Add(new MemberRelationRow
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = key,
                        MembershipId = member.Id,
                        TargetType = "group",
                        IsPrimary = false,
                        GroupId = groupId
                    });
                    member.IdentityRevision++;
                    events.Add(rev => new DirectoryMemberRelationsChangedEvent(rev, member.Id, member.PersonId, member.IdentityRevision, [.. prior, added], prior));
                    affected++;
                }
            }
            await AuditAsync(db, key, actor, "org", remove ? "group.members_removed" : "group.members_added", remove ? "移出用户组成员" : "添加用户组成员", groupId, ct).ConfigureAwait(false);
            return new { affected };
        }, ct, members: true);

    private async Task<bool> HasPendingTargetAsync(IdentityDbContext db, string tenant, Guid? org, Guid? position, CancellationToken ct)
    {
        var now = context.Now;
        return await db.Set<OrgInvitationRow>().AnyAsync(x => x.TenantId == tenant && x.Status == "active" && x.ExpiresAt > now &&
            (org != null && x.OrganizationId == org || position != null && x.PositionId == position), ct).ConfigureAwait(false) ||
            await db.Set<OrgJoinApplicationRow>().AnyAsync(x => x.TenantId == tenant && x.Status == "pending_approval" &&
            (org != null && x.OrganizationId == org || position != null && x.PositionId == position), ct).ConfigureAwait(false);
    }
}
