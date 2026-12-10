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
    internal bool HasParentId { get; private set; }
}
internal sealed record PositionInputView(Guid OrganizationId, Guid? ParentPositionId, string? Name, string? Code, bool IsResponsible,
    bool IsDefault, Guid[]? MutexPositionIds, int? MaxHolders, Guid[]? PrerequisitePositionIds, int? SortOrder);
internal sealed record OrganizationView(Guid Id, Guid? ParentId, string OrgType, string Code, string Name, string Status, int SortOrder, int Depth,
    Guid? LeaderMembershipId, string? LeaderName);
internal sealed record PositionView(Guid Id, Guid OrganizationId, Guid? ParentPositionId, string Code, string Name, bool IsResponsible,
    bool IsDefault, string Status, Guid[] MutexPositionIds, int? MaxHolders, Guid[] PrerequisitePositionIds);
internal sealed record PositionConstraints(Guid[] MutexPositionIds, int? MaxHolders, Guid[] PrerequisitePositionIds)
{
    internal static readonly PositionConstraints Empty = new([], null, []);
}
internal sealed record SpaceView(string TenantId, string Code, string Name, string Status, int MemberCount, int PendingApprovalCount, DateTimeOffset CreatedAt);

internal sealed partial class OrgConsoleService
{
    private static readonly (string Code, string Name)[] OrgTypes = [("group", "集团"), ("company", "公司"), ("sub", "子公司"), ("dept", "部门")];

    internal async Task<object> SpacesAsync(Guid? callerTenant, CancellationToken ct)
    {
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
        var key = tenant.ToString("D");
        if (await ReadAsync(null, db => db.Set<OrgSpaceRow>().AnyAsync(x => x.TenantId == key, ct), ct).ConfigureAwait(false)) return;
        using var neutral = context.TenantScope(null);
        var existing = await context.Directory.GetByIdAsync(tenant, ct).ConfigureAwait(false) ?? throw Missing();
        await CreateSpaceCoreAsync(existing.Code, existing.Name, existing, null, true, ct).ConfigureAwait(false);
    }

    internal async Task<SpaceView> CreateSpaceAsync(SpaceInput input, string actor, CancellationToken ct)
    {
        var row = await CreateSpaceCoreAsync(Code(input.Code), Required(input.Name), null, actor, false, ct).ConfigureAwait(false);
        return new SpaceView(row.TenantId, row.Code, row.Name, row.Status, 0, 0, row.CreatedAt);
    }

    private async Task<OrgSpaceRow> CreateSpaceCoreAsync(string code, string name, TenantDescriptor? existing, string? actor, bool seed, CancellationToken ct)
    {
        var stored = await ReadAsync(null, db => db.Set<OrgSpaceRow>().AsNoTracking().SingleOrDefaultAsync(x => x.Code == code, ct), ct).ConfigureAwait(false);
        if (stored is not null) return seed ? stored : throw Conflict();
        var tenantKey = "org" + Hash(code)[..32];
        using var neutral = context.TenantScope(null);
        existing ??= await context.Directory.EnsureOrganizationSpaceAsync(tenantKey, name, actor ?? "qian.identity", ct).ConfigureAwait(false);
        var tenant = existing?.Id ?? Guid.CreateVersion7();
        var tenantId = tenant.ToString("D");
        return await WriteAsync(tenant, async db =>
        {
            var prior = await db.Set<OrgSpaceRow>().SingleOrDefaultAsync(x => x.TenantId == tenantId || x.Code == code, ct).ConfigureAwait(false);
            if (prior is not null) return seed ? prior : throw Conflict();
            await DirectoryEventBatch.LockDirectoryAsync(db, tenant, ct).ConfigureAwait(false);
            var row = new OrgSpaceRow
            {
                TenantId = tenantId,
                Code = code,
                Name = name,
                Status = existing?.Status.ToString().ToLowerInvariant() ?? "active",
                DirectoryBacked = existing is not null,
                CreatedAt = context.Now
            };
            db.Add(row);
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
            }
            var current = await db.Set<PositionRow>().Where(x => x.OrganizationId == root.Id).ToArrayAsync(ct).ConfigureAwait(false);
            if (!current.Any(x => x.IsResponsible))
                SeedPosition(db, root, tenantId, "默认负责人岗", "pos.responsible", true);
            if (!current.Any(x => x.IsDefault))
                SeedPosition(db, root, tenantId, "默认成员岗", "pos.member", false);
            db.Add(new OrgRbacConfigRow { TenantId = tenantId, Document = JsonSerializer.Serialize(DefaultRbac(), Json) });
            if (actor is not null)
            {
                var audit = await AuditAsync(db, tenantId, actor, "org", "space.created", "创建企业组织空间", tenant, ct).ConfigureAwait(false);
                Notify(db, audit, "org", "企业组织空间已创建", name, "org-directory");
            }
            return row;
        }, ct, actor).ConfigureAwait(false);
    }

    private static void SeedPosition(IdentityDbContext db, OrganizationRow root, string tenant, string name, string code, bool responsible)
    {
        var id = Guid.CreateVersion7();
        db.Add(new PositionRow
        {
            Id = id,
            TenantId = tenant,
            Name = name,
            OrganizationId = root.Id,
            Path = NodePath(null, id),
            Depth = 1,
            IsResponsible = responsible,
            IsDefault = !responsible
        });
        db.Add(new OrgPositionMetaRow { PositionId = id, TenantId = tenant, Code = code });
    }

    private static string NodePath(string? parent, Guid id) => (parent ?? "/") + id.ToString("D") + "/";

    internal static bool AllowsOrganizationType(string? parent, string? child) => parent switch
    {
        null => child is "group" or "company",
        "group" => child is "company" or "sub" or "dept",
        "company" => child is "sub" or "dept",
        "sub" or "dept" => child == "dept",
        _ => false
    };

    internal Task<object> DirectoryAsync(Guid tenant, CancellationToken ct) => ReadAsync<object>(tenant, async db =>
    {
        var key = tenant.ToString("D");
        var nodes = await db.Set<OrganizationRow>().AsNoTracking().OrderBy(x => x.Path).ToArrayAsync(ct).ConfigureAwait(false);
        var positions = await db.Set<PositionRow>().AsNoTracking().OrderBy(x => x.Path).ToArrayAsync(ct).ConfigureAwait(false);
        var nodeMeta = await db.Set<OrgNodeMetaRow>().Where(x => x.TenantId == key).ToDictionaryAsync(x => x.OrganizationId, ct).ConfigureAwait(false);
        var posMeta = await db.Set<OrgPositionMetaRow>().Where(x => x.TenantId == key).ToDictionaryAsync(x => x.PositionId, ct).ConfigureAwait(false);
        var leaders = await db.Memberships.AsNoTracking().Where(x => !x.DirectoryDeleted).ToDictionaryAsync(x => x.Id, x => x.DisplayName, ct).ConfigureAwait(false);
        var groups = await db.Set<DirectoryGroupRow>().OrderBy(x => x.Name).Select(x => new
        {
            x.Id,
            x.Name,
            memberCount = db.Set<MemberRelationRow>().Count(r => r.GroupId == x.Id &&
                db.Memberships.Any(m => m.Id == r.MembershipId && !m.DirectoryDeleted && m.Status != AccountStatuses.Purged))
        }).ToArrayAsync(ct).ConfigureAwait(false);
        return new
        {
            organizations = nodes.Select(x => OrgView(x, nodeMeta.GetValueOrDefault(x.Id), x.ManagerMembershipId is { } id ? leaders.GetValueOrDefault(id) : null)),
            positions = positions.Select(x => PosView(x, posMeta.GetValueOrDefault(x.Id))),
            groups
        };
    }, ct);

    private static OrganizationView OrgView(OrganizationRow row, OrgNodeMetaRow? meta, string? leader) =>
        new(row.Id, row.ParentId, row.TypeCode, meta?.Code ?? row.Id.ToString("D"), row.Name, meta?.Status ?? "active",
            meta?.SortOrder ?? 0, row.Depth, row.ManagerMembershipId, leader);

    private static PositionView PosView(PositionRow row, OrgPositionMetaRow? meta)
    {
        var rules = meta is null ? PositionConstraints.Empty : JsonSerializer.Deserialize<PositionConstraints>(meta.ConstraintsJson, Json) ?? PositionConstraints.Empty;
        return new(row.Id, row.OrganizationId, row.ParentId, meta?.Code ?? row.Id.ToString("D"), row.Name, row.IsResponsible, row.IsDefault,
            "active", rules.MutexPositionIds ?? [], rules.MaxHolders, rules.PrerequisitePositionIds ?? []);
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

    internal Task<OrganizationView> SaveOrganizationAsync(Guid tenant, string actor, Guid? id, OrganizationInputView input, CancellationToken ct) =>
        DirectoryWriteAsync(tenant, actor, async (db, events) =>
        {
            var name = Required(input.Name);
            var code = Code(input.Code);
            var type = input.OrgType ?? "";
            var tenantId = tenant.ToString("D");
            var orgs = db.Set<OrganizationRow>();
            var row = id is { } existing ? await orgs.SingleOrDefaultAsync(x => x.Id == existing, ct).ConfigureAwait(false) ?? throw Missing() :
                new OrganizationRow { Id = Guid.CreateVersion7(), TenantId = tenantId };
            var requestedParent = input.HasParentId ? input.ParentId : row.ParentId;
            var parent = requestedParent is { } parentId ? await orgs.SingleOrDefaultAsync(x => x.Id == parentId, ct).ConfigureAwait(false) ?? throw Invalid() : null;
            if (!AllowsOrganizationType(parent?.TypeCode, type) || id is not null && parent?.Path.StartsWith(row.Path, StringComparison.Ordinal) == true) throw Invalid();
            if (parent is null && await orgs.AnyAsync(x => x.ParentId == null && x.Id != row.Id, ct).ConfigureAwait(false)) throw Conflict();
            if (!await db.Set<OrganizationTypeRow>().AnyAsync(x => x.Code == type, ct).ConfigureAwait(false))
                db.Add(new OrganizationTypeRow { TenantId = tenantId, Code = type, Name = OrgTypes.Single(x => x.Code == type).Name });
            var descendants = id is null ? [] : await orgs.Where(x => x.Id != row.Id && x.Path.StartsWith(row.Path)).ToArrayAsync(ct).ConfigureAwait(false);
            if (descendants.Any(x => x.ParentId == row.Id && !AllowsOrganizationType(type, x.TypeCode))) throw Invalid();
            var oldPath = row.Path;
            var oldParent = row.ParentId;
            var path = NodePath(parent?.Path, row.Id);
            var depth = (parent?.Depth ?? 0) + 1;
            var shift = depth - row.Depth;
            if (depth > 9 || descendants.Any(x => x.Depth + shift > 9)) throw Invalid();
            foreach (var child in descendants) { child.Path = path + child.Path[oldPath.Length..]; child.Depth += shift; }
            row.Name = name; row.TypeCode = type; row.ParentId = parent?.Id; row.Path = path; row.Depth = depth;
            if (id is null)
            {
                db.Add(row);
                events.Add(rev => new DirectoryOrganizationCreatedEvent(rev, row.Id, row.ParentId, type, path, depth, null, null));
            }
            else
            {
                if (oldParent != row.ParentId)
                    events.Add(rev => new DirectoryOrganizationMovedEvent(rev, row.Id, row.ParentId, oldParent, path, oldPath, depth));
                events.Add(rev => new DirectoryOrganizationUpdatedEvent(rev, row.Id, row.ParentId, type, path, depth, row.ManagerMembershipId, row.ResponsiblePositionId));
            }
            var meta = await db.Set<OrgNodeMetaRow>().SingleOrDefaultAsync(x => x.OrganizationId == row.Id && x.TenantId == tenantId, ct).ConfigureAwait(false);
            if (meta is null) db.Add(meta = new OrgNodeMetaRow { OrganizationId = row.Id, TenantId = tenantId });
            meta.Code = code; meta.SortOrder = input.SortOrder ?? meta.SortOrder;
            await AuditAsync(db, tenantId, actor, "org", id is null ? "org.created" : "org.updated", "保存组织节点", row.Id, ct).ConfigureAwait(false);
            var leader = row.ManagerMembershipId is { } leaderId ? await db.Memberships.Where(x => x.Id == leaderId).Select(x => x.DisplayName).SingleOrDefaultAsync(ct).ConfigureAwait(false) : null;
            return OrgView(row, meta, leader);
        }, ct);

    internal Task<bool> DeleteOrganizationAsync(Guid tenant, string actor, Guid id, CancellationToken ct) =>
        DirectoryWriteAsync(tenant, actor, async (db, events) =>
        {
            var key = tenant.ToString("D");
            var row = await db.Set<OrganizationRow>().SingleOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false) ?? throw Missing();
            if (await db.Set<OrganizationRow>().AnyAsync(x => x.ParentId == id, ct).ConfigureAwait(false) ||
                await db.Set<PositionRow>().AnyAsync(x => x.OrganizationId == id, ct).ConfigureAwait(false) ||
                await db.Set<MemberRelationRow>().AnyAsync(x => x.OrganizationId == id, ct).ConfigureAwait(false) ||
                await HasPendingTargetAsync(db, key, id, null, ct).ConfigureAwait(false)) throw Conflict();
            db.Remove(row);
            var meta = await db.Set<OrgNodeMetaRow>().SingleOrDefaultAsync(x => x.OrganizationId == id && x.TenantId == key, ct).ConfigureAwait(false);
            if (meta is not null) db.Remove(meta);
            events.Add(rev => new DirectoryOrganizationDeletedEvent(rev, id, row.ParentId, row.Path));
            await AuditAsync(db, key, actor, "org", "org.deleted", "删除组织节点", id, ct).ConfigureAwait(false);
            return true;
        }, ct);

    internal Task<PositionView> SavePositionAsync(Guid tenant, string actor, Guid? id, PositionInputView input, CancellationToken ct) =>
        DirectoryWriteAsync(tenant, actor, async (db, events) =>
        {
            var tenantId = tenant.ToString("D");
            var name = Required(input.Name);
            var code = Code(input.Code);
            if (!await db.Set<OrganizationRow>().AnyAsync(x => x.Id == input.OrganizationId, ct).ConfigureAwait(false)) throw Invalid();
            var positions = db.Set<PositionRow>();
            var row = id is { } existing ? await positions.SingleOrDefaultAsync(x => x.Id == existing, ct).ConfigureAwait(false) ?? throw Missing() :
                new PositionRow { Id = Guid.CreateVersion7(), TenantId = tenantId };
            var parent = input.ParentPositionId is { } pid ? await positions.SingleOrDefaultAsync(x => x.Id == pid, ct).ConfigureAwait(false) ?? throw Invalid() : null;
            if (id is not null && parent?.Path.StartsWith(row.Path, StringComparison.Ordinal) == true) throw Invalid();
            if (input.IsDefault && await positions.AnyAsync(x => x.OrganizationId == input.OrganizationId && x.IsDefault && x.Id != row.Id, ct).ConfigureAwait(false)) throw Conflict();
            var mutex = input.MutexPositionIds?.Distinct().ToArray() ?? [];
            var prerequisites = input.PrerequisitePositionIds?.Distinct().ToArray() ?? [];
            var references = mutex.Union(prerequisites).ToArray();
            if (input.MaxHolders <= 0 || references.Length > 100 || references.Contains(row.Id) || mutex.Intersect(prerequisites).Any() ||
                await positions.CountAsync(x => references.Contains(x.Id), ct).ConfigureAwait(false) != references.Length) throw Invalid();
            if (id is not null && row.OrganizationId != input.OrganizationId &&
                (await db.Set<MemberRelationRow>().AnyAsync(x => x.PositionId == id, ct).ConfigureAwait(false) ||
                    await HasPendingTargetAsync(db, tenantId, null, row.Id, ct).ConfigureAwait(false))) throw Conflict();
            var descendants = id is null ? [] : await positions.Where(x => x.Id != row.Id && x.Path.StartsWith(row.Path)).ToArrayAsync(ct).ConfigureAwait(false);
            var oldPath = row.Path;
            var oldParent = row.ParentId;
            var path = NodePath(parent?.Path, row.Id);
            var depth = (parent?.Depth ?? 0) + 1;
            var shift = depth - row.Depth;
            foreach (var child in descendants) { child.Path = path + child.Path[oldPath.Length..]; child.Depth += shift; }
            if (input.IsResponsible)
            {
                foreach (var sibling in await positions.Where(x => x.OrganizationId == input.OrganizationId && x.IsResponsible && x.Id != row.Id).ToArrayAsync(ct).ConfigureAwait(false))
                {
                    sibling.IsResponsible = false;
                    events.Add(rev => new DirectoryPositionUpdatedEvent(rev, sibling.Id, sibling.OrganizationId, sibling.ParentId, sibling.Path, sibling.Depth, sibling.IsDefault, false, null));
                }
            }
            row.Name = name; row.OrganizationId = input.OrganizationId; row.ParentId = parent?.Id;
            row.Path = path; row.Depth = depth; row.IsDefault = input.IsDefault; row.IsResponsible = input.IsResponsible;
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
            var meta = await db.Set<OrgPositionMetaRow>().SingleOrDefaultAsync(x => x.PositionId == row.Id && x.TenantId == tenantId, ct).ConfigureAwait(false);
            if (meta is null) db.Add(meta = new OrgPositionMetaRow { PositionId = row.Id, TenantId = tenantId });
            meta.Code = code; meta.SortOrder = input.SortOrder ?? meta.SortOrder;
            meta.ConstraintsJson = JsonSerializer.Serialize(new PositionConstraints(mutex, input.MaxHolders, prerequisites), Json);
            await AuditAsync(db, tenantId, actor, "org", id is null ? "position.created" : "position.updated", "保存岗位", row.Id, ct).ConfigureAwait(false);
            return PosView(row, meta);
        }, ct);

    internal Task<bool> DeletePositionAsync(Guid tenant, string actor, Guid id, CancellationToken ct) =>
        DirectoryWriteAsync(tenant, actor, async (db, events) =>
        {
            var key = tenant.ToString("D");
            var row = await db.Set<PositionRow>().SingleOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false) ?? throw Missing();
            if (await db.Set<PositionRow>().AnyAsync(x => x.ParentId == id, ct).ConfigureAwait(false) ||
                await db.Set<OrganizationRow>().AnyAsync(x => x.ResponsiblePositionId == id, ct).ConfigureAwait(false) ||
                await db.Set<MemberRelationRow>().AnyAsync(x => x.PositionId == id, ct).ConfigureAwait(false) ||
                await HasPendingTargetAsync(db, key, null, id, ct).ConfigureAwait(false)) throw Conflict();
            var metas = await db.Set<OrgPositionMetaRow>().Where(x => x.TenantId == key).ToArrayAsync(ct).ConfigureAwait(false);
            foreach (var meta in metas)
            {
                if (meta.PositionId == id) { db.Remove(meta); continue; }
                var rules = JsonSerializer.Deserialize<PositionConstraints>(meta.ConstraintsJson, Json) ?? PositionConstraints.Empty;
                if (rules.MutexPositionIds?.Contains(id) == true || rules.PrerequisitePositionIds?.Contains(id) == true) throw Conflict();
            }
            db.Remove(row);
            events.Add(rev => new DirectoryPositionDeletedEvent(rev, id, row.OrganizationId, row.ParentId, row.Path));
            await AuditAsync(db, key, actor, "org", "position.deleted", "删除岗位", id, ct).ConfigureAwait(false);
            return true;
        }, ct);

    internal Task<object> EditGroupAsync(Guid tenant, string actor, Guid? id, string? name, CancellationToken ct) =>
        DirectoryWriteAsync<object>(tenant, actor, async (db, events) =>
        {
            var key = tenant.ToString("D");
            DirectoryGroupRow row;
            if (id is { } groupId)
            {
                row = await db.Set<DirectoryGroupRow>().SingleOrDefaultAsync(x => x.Id == groupId, ct).ConfigureAwait(false) ?? throw Missing();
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
            }
            else
            {
                row = new DirectoryGroupRow { Id = Guid.CreateVersion7(), TenantId = key, Name = Required(name) };
                db.Add(row);
            }
            await AuditAsync(db, key, actor, "org", id is null ? "group.created" : "group.deleted", id is null ? "创建用户组" : "删除用户组", row.Id, ct).ConfigureAwait(false);
            return new { row.Id, row.Name, memberCount = 0 };
        }, ct);

    private async Task<bool> HasPendingTargetAsync(IdentityDbContext db, string tenant, Guid? org, Guid? position, CancellationToken ct)
    {
        var now = context.Now;
        return await db.Set<OrgInvitationRow>().AnyAsync(x => x.TenantId == tenant && x.Status == "active" && x.ExpiresAt > now &&
            (org != null && x.OrganizationId == org || position != null && x.PositionId == position), ct).ConfigureAwait(false) ||
            await db.Set<OrgJoinApplicationRow>().AnyAsync(x => x.TenantId == tenant && x.Status == "pending_approval" &&
            (org != null && x.OrganizationId == org || position != null && x.PositionId == position), ct).ConfigureAwait(false);
    }
}
