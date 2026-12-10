using System.Text;
using System.Text.Json;
using Kun.Identity.Abstractions;
using Kun.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

internal sealed record NewOrgMember(string? Identifier, string? DisplayName, string? InitialPassword, Guid? OrganizationId, Guid? PositionId, Guid[]? GroupIds)
{
    public override string ToString() => nameof(NewOrgMember);
}

internal sealed record SecondaryOrgRelation(Guid OrganizationId, Guid? PositionId);
internal sealed record OrgAssignment(Guid? PrimaryOrgId, Guid? PrimaryPositionId, bool? IsLeader = null, Guid[]? GroupIds = null, SecondaryOrgRelation[]? SecondaryRelations = null);
internal sealed record OrgMemberBatch(string? Action, Guid[]? MembershipIds, Guid? OrganizationId, Guid? PositionId, string? Reason);
internal sealed record OrgMemberView(Guid MembershipId, Guid PersonId, string Account, string? Email, string? Phone, string DisplayName, string Status,
    bool IsLeader, Guid? PrimaryOrgId, string? PrimaryOrgName, Guid? PrimaryPositionId, string? PrimaryPositionName,
    string[] SecondaryOrgNames, Guid[] GroupIds, string[] RoleNames, DateTime CreatedAt);

internal sealed partial class OrgConsoleService
{
    internal Task<object> MembersAsync(Guid tenant, Guid? orgId, Guid? positionId, Guid? groupId, bool descendants, string? status,
        string? q, int offset, int limit, CancellationToken ct) => ReadAsync<object>(tenant, async db =>
    {
        var query = db.Memberships.AsNoTracking().Where(x => !x.DirectoryDeleted && x.Status != AccountStatuses.Purged);
        var relations = db.Set<MemberRelationRow>();
        var orgs = db.Set<OrganizationRow>();
        if (orgId is { } org)
        {
            if (descendants)
            {
                var path = await orgs.Where(x => x.Id == org).Select(x => x.Path).SingleOrDefaultAsync(ct).ConfigureAwait(false) ?? throw Missing();
                query = query.Where(m => relations.Any(r => r.MembershipId == m.Id && orgs.Any(o => o.Id == r.OrganizationId && o.Path.StartsWith(path))));
            }
            else query = query.Where(x => relations.Any(r => r.MembershipId == x.Id && r.OrganizationId == org));
        }
        if (positionId is { } position) query = query.Where(x => relations.Any(r => r.MembershipId == x.Id && r.PositionId == position));
        if (groupId is { } group) query = query.Where(x => relations.Any(r => r.MembershipId == x.Id && r.GroupId == group));
        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(x => x.Status == status);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var match = SearchPattern(q);
            query = query.Where(x => EF.Functions.ILike(x.Account, match, "\\") || EF.Functions.ILike(x.DisplayName, match, "\\") ||
                db.Identifiers.Any(i => i.PersonId == x.PersonId && (i.Kind == "email" || i.Kind == "phone") && EF.Functions.ILike(i.Value, match, "\\")));
        }
        var total = await query.CountAsync(ct).ConfigureAwait(false);
        var rows = await query.OrderBy(x => x.DisplayName).ThenBy(x => x.Id).Skip(Math.Max(0, offset))
            .Take(Math.Clamp(limit, 1, 200)).ToArrayAsync(ct).ConfigureAwait(false);
        return new { total, items = await MemberViewsAsync(db, tenant, rows, ct).ConfigureAwait(false) };
    }, ct);

    private static MemberRelation AsRelation(MemberRelationRow row) => new(row.TargetType, row.OrganizationId ?? row.PositionId ?? row.GroupId!.Value, row.IsPrimary);

    private static async Task<OrgMemberView[]> MemberViewsAsync(IdentityDbContext db, Guid tenant, MembershipRow[] rows, CancellationToken ct)
    {
        var ids = rows.Select(x => x.Id).ToArray();
        var people = rows.Select(x => x.PersonId).ToArray();
        var relations = (await db.Set<MemberRelationRow>().AsNoTracking().Where(x => ids.Contains(x.MembershipId)).ToArrayAsync(ct).ConfigureAwait(false)).ToLookup(x => x.MembershipId);
        var orgIds = relations.SelectMany(x => x).Where(x => x.OrganizationId != null).Select(x => x.OrganizationId!.Value).Distinct().ToArray();
        var posIds = relations.SelectMany(x => x).Where(x => x.PositionId != null).Select(x => x.PositionId!.Value).Distinct().ToArray();
        var orgs = await db.Set<OrganizationRow>().AsNoTracking().Where(x => orgIds.Contains(x.Id) || x.ManagerMembershipId != null && ids.Contains(x.ManagerMembershipId.Value))
            .ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
        var positions = await db.Set<PositionRow>().AsNoTracking().Where(x => posIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, ct).ConfigureAwait(false);
        var identifiers = (await db.Identifiers.AsNoTracking().Where(x => people.Contains(x.PersonId) && !x.IsDeleted && (x.Kind == "email" || x.Kind == "phone"))
            .OrderByDescending(x => x.VerifiedAt != null).ThenBy(x => x.Id).ToArrayAsync(ct).ConfigureAwait(false)).ToLookup(x => x.PersonId);
        var profiles = await db.Set<UserProfileRow>().AsNoTracking().Where(x => ids.Contains(x.MembershipId)).ToDictionaryAsync(x => x.MembershipId, ct).ConfigureAwait(false);
        var rbac = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([tenant.ToString("D")], ct).ConfigureAwait(false));
        return [.. rows.Select(row =>
        {
            var memberRelations = relations[row.Id].ToArray();
            var org = memberRelations.SingleOrDefault(x => x.IsPrimary && x.OrganizationId != null)?.OrganizationId;
            var position = memberRelations.SingleOrDefault(x => x.IsPrimary && x.PositionId != null)?.PositionId;
            var profile = profiles.GetValueOrDefault(row.Id);
            return new OrgMemberView(row.Id, row.PersonId, row.Account,
                identifiers[row.PersonId].FirstOrDefault(x => x.Kind == "email")?.Value ?? profile?.Email,
                identifiers[row.PersonId].FirstOrDefault(x => x.Kind == "phone")?.Value ?? profile?.Phone,
                row.DisplayName, row.Status, orgs.Values.Any(x => x.ManagerMembershipId == row.Id), org,
                org is { } oid ? orgs.GetValueOrDefault(oid)?.Name : null, position, position is { } pid ? positions.GetValueOrDefault(pid) : null,
                [.. memberRelations.Where(x => !x.IsPrimary && x.OrganizationId != null).Select(x => orgs[x.OrganizationId!.Value].Name)],
                [.. memberRelations.Where(x => x.GroupId != null).Select(x => x.GroupId!.Value)],
                [.. rbac.Roles.Where(r => RoleApplies(r, row.Id, memberRelations) || r.Code == "role.space_admin" && row.IsTenantAdministrator).Select(x => x.Name)], row.CreatedAt);
        })];
    }

    private static bool RoleApplies(OrgRole role, Guid memberId, IReadOnlyList<MemberRelationRow> relations) =>
        role.Bindings.Any(b => b.TargetType switch
        {
            "member" => b.TargetId == memberId,
            "org" => relations.Any(r => r.OrganizationId == b.TargetId),
            "position" => relations.Any(r => r.PositionId == b.TargetId),
            _ => false
        });

    internal async Task<OrgMemberView> CreateMemberAsync(Guid tenant, string actor, NewOrgMember input, CancellationToken ct)
    {
        var name = Required(input.DisplayName);
        var identifier = IdentifierRules.Classify(input.Identifier, context.AccountOptions.DefaultPhoneCountryCode)
            ?? throw Invalid();
        if (identifier.Kind is not (IdentifierKind.Email or IdentifierKind.Username)) throw Invalid();
        var kind = IdentifierRules.KindName(identifier.Kind);
        var settings = await context.SystemSettings.ActiveAsync(ct).ConfigureAwait(false);
        var password = input.InitialPassword is { } initial ? HashPassword(initial) : null;
        var id = await DirectoryWriteAsync(tenant, actor, async (db, events) =>
        {
            var existing = await db.Identifiers.AsNoTracking().SingleOrDefaultAsync(x => x.Kind == kind && x.Value == identifier.Value && !x.IsDeleted, ct).ConfigureAwait(false);
            PersonRow person;
            if (existing is not null)
            {
                if (existing.VerifiedAt is null) throw Conflict();
                person = await IdentityAccountStore.LockPersonAsync(db, existing.PersonId, ct).ConfigureAwait(false);
            }
            else person = NewPerson(db, name, kind, identifier.Value, password, kind == "username", password is not null &&
                (settings?.PasswordPolicy.ForceChangeInitialPassword ?? true));
            if (person.PlatformAccess || person.Status != AccountStatuses.Active) throw Conflict();
            if (await db.Memberships.AnyAsync(x => x.PersonId == person.Id, ct).ConfigureAwait(false)) throw Conflict();
            var member = await ProvisionMemberAsync(db, events, tenant, person, name, kind == "email" ? identifier.Value : null, ct).ConfigureAwait(false);
            await SetAssignmentAsync(db, events, tenant, member, new(input.OrganizationId, input.PositionId, GroupIds: input.GroupIds), ct).ConfigureAwait(false);
            await BindMemberRoleAsync(db, tenant.ToString("D"), member, null, ct).ConfigureAwait(false);
            var audit = await AuditAsync(db, tenant.ToString("D"), actor, "org", "member.created", "添加组织成员", member.Id, ct).ConfigureAwait(false);
            Notify(db, audit, "org", "组织成员已添加", name, "org-directory");
            return member.Id;
        }, ct, members: true).ConfigureAwait(false);
        return await MemberAsync(tenant, id, ct).ConfigureAwait(false);
    }

    private Task<OrgMemberView> MemberAsync(Guid tenant, Guid id, CancellationToken ct) => ReadAsync(tenant, async db =>
    {
        var row = await db.Memberships.AsNoTracking().SingleAsync(x => x.Id == id, ct).ConfigureAwait(false);
        return (await MemberViewsAsync(db, tenant, [row], ct).ConfigureAwait(false)).Single();
    }, ct);

    private string HashPassword(string password)
    {
        if (password.Length > 1024) throw Invalid();
        using var proof = new AuthenticationProof(Encoding.UTF8.GetBytes(password));
        using var secret = PasswordSecret.From(proof);
        credentials.CheckPassword(secret);
        return context.Hasher.Hash(secret.Bytes);
    }

    private PersonRow NewPerson(IdentityDbContext db, string name, string kind, string value, string? password, bool verified, bool mustChange)
    {
        var now = context.Now;
        var row = new PersonRow
        {
            Id = context.PersonIds(),
            DisplayName = name,
            PasswordHash = password,
            PasswordChangedAt = password is null ? null : now,
            MustChangePassword = mustChange
        };
        db.Persons.Add(row);
        db.Identifiers.Add(new PersonIdentifierRow { Id = Guid.CreateVersion7(), PersonId = row.Id, Kind = kind, Value = value, VerifiedAt = verified ? now : null });
        if (password is not null) db.PasswordHistory.Add(new PasswordHistoryRow { Id = Guid.CreateVersion7(), PersonId = row.Id, Hash = password, CreatedAt = now });
        return row;
    }

    private async Task<MembershipRow> ProvisionMemberAsync(IdentityDbContext db, DirectoryEventBatch events, Guid tenant, PersonRow person, string displayName,
        string? email, CancellationToken ct)
    {
        var key = tenant.ToString("D");
        await IdentitySql.QueryAsync(db, $"SELECT id FROM {IdentitySql.Memberships} WHERE person_id = @person FOR UPDATE",
            x => x.GetGuid(0), ct, ("person", person.Id)).ConfigureAwait(false);
        var row = await db.Memberships.SingleOrDefaultAsync(x => x.PersonId == person.Id, ct).ConfigureAwait(false);
        if (row is null)
        {
            if (context.Plugin.TryInject<ITenantQuota>(TenantSettings.QuotaKey) is { } quota)
                await quota.EnsureCanAddUserAsync(await IdentityAccountStore.CountMembersAsync(db, ct).ConfigureAwait(false), TenantMemberKind.Member, ct).ConfigureAwait(false);
            row = new MembershipRow { Id = Guid.CreateVersion7(), TenantId = key, PersonId = person.Id, DisplayName = displayName, Account = "m" + person.Id.ToString("N") };
            db.Memberships.Add(row);
            events.Add(revision => new DirectoryMemberCreatedEvent(revision, row.Id, row.PersonId, row.Status, row.IdentityRevision));
        }
        else
        {
            if (row.DirectoryDeleted || row.Status == AccountStatuses.Purged) throw Conflict();
            var previous = row.Status;
            if (previous != AccountStatuses.Active)
            {
                row.Status = AccountStatuses.Active;
                row.IdentityRevision++;
                events.Add(revision => new DirectoryMemberStatusChangedEvent(revision, row.Id, row.PersonId, row.Status, previous, false, row.IdentityRevision));
            }
        }
        if (!person.TenantIds.Contains(key, StringComparer.Ordinal)) person.TenantIds = [.. person.TenantIds, key];
        var profile = await db.Set<UserProfileRow>().FindAsync([key, row.Id], ct).ConfigureAwait(false);
        if (profile is null) db.Add(profile = new UserProfileRow { MembershipId = row.Id, TenantId = key, Name = displayName });
        profile.Email ??= email;
        events.Add(revision => new DirectoryMemberProfileUpdatedEvent(revision, row.Id, row.PersonId));
        return row;
    }

    internal async Task<OrgMemberView> AssignMemberAsync(Guid tenant, string actor, Guid memberId, OrgAssignment input, CancellationToken ct)
    {
        await DirectoryWriteAsync(tenant, actor, async (db, events) =>
        {
            var row = await MemberRowAsync(db, memberId, ct).ConfigureAwait(false);
            await SetAssignmentAsync(db, events, tenant, row, input, ct).ConfigureAwait(false);
            await AuditAsync(db, tenant.ToString("D"), actor, "org", "member.assignment_updated", "调整成员归属", row.Id, ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
        return await MemberAsync(tenant, memberId, ct).ConfigureAwait(false);
    }

    private static async Task<MembershipRow> MemberRowAsync(IdentityDbContext db, Guid id, CancellationToken ct)
    {
        await IdentitySql.QueryAsync(db, $"SELECT id FROM {IdentitySql.Memberships} WHERE id = @id FOR UPDATE",
            x => x.GetGuid(0), ct, ("id", id)).ConfigureAwait(false);
        return await db.Memberships.SingleOrDefaultAsync(x => x.Id == id && !x.DirectoryDeleted && x.Status != AccountStatuses.Purged, ct).ConfigureAwait(false) ?? throw Missing();
    }

    private static async Task<(OrganizationRow? Org, PositionRow? Position)> AssignmentTargetAsync(IdentityDbContext db, Guid? orgId, Guid? posId, CancellationToken ct)
    {
        var position = posId is { } p ? await db.Set<PositionRow>().SingleOrDefaultAsync(x => x.Id == p, ct).ConfigureAwait(false) ?? throw Invalid() : null;
        var org = (orgId ?? position?.OrganizationId) is { } o
            ? await db.Set<OrganizationRow>().SingleOrDefaultAsync(x => x.Id == o, ct).ConfigureAwait(false) ?? throw Invalid() : null;
        if (position is not null && position.OrganizationId != org?.Id) throw Invalid();
        return (org, position);
    }

    private static async Task SetAssignmentAsync(IdentityDbContext db, DirectoryEventBatch events, Guid tenant, MembershipRow member, OrgAssignment input, CancellationToken ct)
    {
        if (input.GroupIds?.Length > 100 || input.SecondaryRelations?.Length > 49) throw Invalid();
        var tenantId = tenant.ToString("D");
        var previous = await db.Set<MemberRelationRow>().Where(x => x.MembershipId == member.Id).ToArrayAsync(ct).ConfigureAwait(false);
        var prior = previous.Select(AsRelation).ToArray();
        var (organization, position) = await AssignmentTargetAsync(db, input.PrimaryOrgId, input.PrimaryPositionId, ct).ConfigureAwait(false);
        var relations = new List<MemberRelation>();
        if (organization is not null) relations.Add(new("organization", organization.Id, true));
        if (position is not null) relations.Add(new("position", position.Id, true));
        if (input.SecondaryRelations is null)
            relations.AddRange(prior.Where(x => !x.IsPrimary && x.TargetType is "organization" or "position"));
        else
            foreach (var secondary in input.SecondaryRelations)
            {
                var (_, secondaryPosition) = await AssignmentTargetAsync(db, secondary.OrganizationId, secondary.PositionId, ct).ConfigureAwait(false);
                relations.Add(new("organization", secondary.OrganizationId, false));
                if (secondaryPosition is not null) relations.Add(new("position", secondaryPosition.Id, false));
            }
        var groups = input.GroupIds?.Distinct().ToArray() ?? prior.Where(x => x.TargetType == "group").Select(x => x.TargetId).ToArray();
        if (input.GroupIds is not null && await db.Set<DirectoryGroupRow>().CountAsync(x => groups.Contains(x.Id), ct).ConfigureAwait(false) != groups.Length) throw Invalid();
        relations.AddRange(groups.Select(x => new MemberRelation("group", x, false)));
        var desired = relations.DistinctBy(x => (x.TargetType, x.TargetId)).ToArray();
        if (desired.Length > 100) throw Invalid();
        await ValidatePositionRulesAsync(db, tenantId, member.Id, desired, ct).ConfigureAwait(false);
        if (!prior.ToHashSet().SetEquals(desired))
        {
            // 先删旧归属的差异，避免新旧主归属同时匹配唯一索引。
            var remove = previous.Where(x => !desired.Contains(AsRelation(x))).Select(x => x.Id).ToArray();
            if (remove.Length > 0) await db.Set<MemberRelationRow>().Where(x => remove.Contains(x.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            foreach (var relation in desired.Except(prior))
                db.Add(new MemberRelationRow
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    MembershipId = member.Id,
                    TargetType = relation.TargetType,
                    IsPrimary = relation.IsPrimary,
                    OrganizationId = relation.TargetType == "organization" ? relation.TargetId : null,
                    PositionId = relation.TargetType == "position" ? relation.TargetId : null,
                    GroupId = relation.TargetType == "group" ? relation.TargetId : null
                });
            member.IdentityRevision++;
            events.Add(revision => new DirectoryMemberRelationsChangedEvent(revision, member.Id, member.PersonId, member.IdentityRevision, desired, prior));
        }
        if (input.IsLeader == true && organization is null) throw Invalid();
        var led = await db.Set<OrganizationRow>().Where(x => x.ManagerMembershipId == member.Id).ToArrayAsync(ct).ConfigureAwait(false);
        var oldPrimary = prior.SingleOrDefault(x => x.IsPrimary && x.TargetType == "organization")?.TargetId;
        foreach (var old in led.Where(x => input.IsLeader == false || x.Id == oldPrimary && x.Id != organization?.Id))
            SetLeader(events, old, null);
        if (input.IsLeader == true && organization!.ManagerMembershipId != member.Id) SetLeader(events, organization, member.Id);
    }

    private static void SetLeader(DirectoryEventBatch events, OrganizationRow row, Guid? manager)
    {
        row.ManagerMembershipId = manager;
        events.Add(revision => new DirectoryOrganizationUpdatedEvent(revision, row.Id, row.ParentId, row.TypeCode, row.Path, row.Depth, manager, row.ResponsiblePositionId));
    }

    private static async Task ValidatePositionRulesAsync(IdentityDbContext db, string tenant, Guid member, MemberRelation[] desired, CancellationToken ct)
    {
        var positions = desired.Where(x => x.TargetType == "position").Select(x => x.TargetId).ToArray();
        if (positions.Length == 0) return;
        var meta = await db.Set<OrgPositionMetaRow>().Where(x => x.TenantId == tenant && positions.Contains(x.PositionId)).ToArrayAsync(ct).ConfigureAwait(false);
        foreach (var rule in meta)
        {
            var limits = JsonSerializer.Deserialize<PositionConstraints>(rule.ConstraintsJson, Json) ?? PositionConstraints.Empty;
            if ((limits.MutexPositionIds ?? []).Intersect(positions).Any() ||
                (limits.PrerequisitePositionIds ?? []).Except(positions).Any()) throw Conflict();
            if (limits.MaxHolders is { } max && await db.Set<MemberRelationRow>().CountAsync(x => x.PositionId == rule.PositionId &&
                x.MembershipId != member && db.Memberships.Any(m => m.Id == x.MembershipId && !m.DirectoryDeleted), ct).ConfigureAwait(false) >= max) throw Conflict();
        }
    }

    internal async Task<object> BatchMembersAsync(Guid tenant, string actor, OrgMemberBatch input, CancellationToken ct)
    {
        if (input.MembershipIds is not { Length: > 0 and <= 100 } ||
            input.Action is not ("enable" or "disable" or "lock" or "unlock" or "remove" or "assign_position" or "bind_node" or "unbind_node")) throw Invalid();
        if (input.Action == "assign_position" && input.PositionId is null) throw Invalid();
        if (input.Action == "bind_node" && input.OrganizationId is null && input.PositionId is null) throw Invalid();
        if (input.Action == "unbind_node" && input.OrganizationId is null && input.PositionId is null) throw Invalid();
        var ids = input.MembershipIds.Distinct().Order().ToArray();
        var result = await DirectoryWriteAsync(tenant, actor, async (db, events) =>
        {
            var affected = 0;
            foreach (var id in ids)
            {
                var row = await MemberRowAsync(db, id, ct).ConfigureAwait(false);
                if (input.Action == "assign_position")
                {
                    await SetAssignmentAsync(db, events, tenant, row, new(input.OrganizationId, input.PositionId), ct).ConfigureAwait(false);
                    // 让同一批次后续成员的限额校验看到这次归属。
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                    affected++;
                    continue;
                }
                if (input.Action == "bind_node")
                {
                    if (await BindMemberToNodeAsync(db, events, tenant, row, input.OrganizationId, input.PositionId, ct).ConfigureAwait(false))
                    {
                        await db.SaveChangesAsync(ct).ConfigureAwait(false);
                        affected++;
                    }
                    continue;
                }
                if (input.Action == "unbind_node")
                {
                    if (await UnbindMemberFromNodeAsync(db, events, row, input.OrganizationId, input.PositionId, ct).ConfigureAwait(false))
                    {
                        await db.SaveChangesAsync(ct).ConfigureAwait(false);
                        affected++;
                    }
                    continue;
                }
                var next = input.Action switch
                {
                    "enable" or "unlock" => AccountStatuses.Active,
                    "lock" => AccountStatuses.Locked,
                    _ => AccountStatuses.Disabled
                };
                if (row.IsTenantAdministrator && next != AccountStatuses.Active) throw IdentityAccountContext.Error(IdentityErrors.DirectoryAdministratorProtected);
                if (row.Status == next && input.Action != "remove") continue;
                var prior = row.Status;
                row.Status = next;
                row.DirectoryDeleted = input.Action == "remove";
                row.IdentityRevision++;
                if (next != AccountStatuses.Active)
                    await SessionCenterService.RevokeSessionRowsAsync(db, row.PersonId, null, row.Id, "member_" + next, context.Now, ct).ConfigureAwait(false);
                if (row.DirectoryDeleted)
                    await ConnectionService.MarkMemberGrantsDisconnectingAsync(db, tenant, row.Id, context.Now, ct).ConfigureAwait(false);
                events.Add(revision => new DirectoryMemberStatusChangedEvent(revision, row.Id, row.PersonId, row.Status, prior, row.DirectoryDeleted, row.IdentityRevision));
                affected++;
            }
            await AuditAsync(db, tenant.ToString("D"), actor, "org", "member." + input.Action, "批量处理组织成员", null, ct).ConfigureAwait(false);
            return new { affected };
        }, ct).ConfigureAwait(false);
        if (input.Action is "disable" or "lock" or "remove") context.SessionSignal.Notify();
        if (input.Action == "remove")
        {
            foreach (var id in ids) context.ConnectionTokens.Forget(tenant, member: id);
            context.ConnectionRevocationSignal.Notify();
        }
        return result;
    }

    private static async Task<bool> BindMemberToNodeAsync(IdentityDbContext db, DirectoryEventBatch events, Guid tenant, MembershipRow member,
        Guid? orgId, Guid? posId, CancellationToken ct)
    {
        var (organization, position) = await AssignmentTargetAsync(db, orgId, posId, ct).ConfigureAwait(false);
        if (organization is null) throw Invalid();
        var tenantId = tenant.ToString("D");
        var previous = await db.Set<MemberRelationRow>().Where(x => x.MembershipId == member.Id).ToArrayAsync(ct).ConfigureAwait(false);
        var prior = previous.Select(AsRelation).ToArray();
        var primaryOrg = previous.SingleOrDefault(x => x.IsPrimary && x.OrganizationId != null)?.OrganizationId;
        var primaryPos = previous.SingleOrDefault(x => x.IsPrimary && x.PositionId != null)?.PositionId;
        if (primaryOrg is null || (primaryOrg == organization.Id && primaryPos is null))
        {
            await SetAssignmentAsync(db, events, tenant, member, new(organization.Id, position?.Id ?? primaryPos), ct).ConfigureAwait(false);
            return true;
        }
        var additions = new List<MemberRelation>();
        if (previous.All(x => x.OrganizationId != organization.Id))
            additions.Add(new("organization", organization.Id, false));
        if (position is not null && previous.All(x => x.PositionId != position.Id))
            additions.Add(new("position", position.Id, false));
        if (additions.Count == 0) return false;
        var desired = prior.Concat(additions).DistinctBy(x => (x.TargetType, x.TargetId)).ToArray();
        if (desired.Length > 100) throw Invalid();
        await ValidatePositionRulesAsync(db, tenantId, member.Id, desired, ct).ConfigureAwait(false);
        foreach (var relation in additions)
            db.Add(new MemberRelationRow
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                MembershipId = member.Id,
                TargetType = relation.TargetType,
                IsPrimary = false,
                OrganizationId = relation.TargetType == "organization" ? relation.TargetId : null,
                PositionId = relation.TargetType == "position" ? relation.TargetId : null
            });
        member.IdentityRevision++;
        events.Add(revision => new DirectoryMemberRelationsChangedEvent(revision, member.Id, member.PersonId, member.IdentityRevision, desired, prior));
        return true;
    }

    private static async Task<bool> UnbindMemberFromNodeAsync(IdentityDbContext db, DirectoryEventBatch events, MembershipRow member,
        Guid? orgId, Guid? posId, CancellationToken ct)
    {
        var previous = await db.Set<MemberRelationRow>().Where(x => x.MembershipId == member.Id).ToArrayAsync(ct).ConfigureAwait(false);
        var prior = previous.Select(AsRelation).ToArray();
        MemberRelationRow[] removed;
        if (posId is { } targetPos)
        {
            removed = [.. previous.Where(x => x.PositionId == targetPos)];
        }
        else if (orgId is { } targetOrg)
        {
            var orgPositions = await db.Set<PositionRow>().Where(x => x.OrganizationId == targetOrg).Select(x => x.Id).ToArrayAsync(ct).ConfigureAwait(false);
            removed = [.. previous.Where(x => x.OrganizationId == targetOrg || x.PositionId is { } pid && orgPositions.Contains(pid))];
            var ledOrg = await db.Set<OrganizationRow>().SingleOrDefaultAsync(x => x.Id == targetOrg && x.ManagerMembershipId == member.Id, ct).ConfigureAwait(false);
            if (ledOrg is not null) SetLeader(events, ledOrg, null);
        }
        else throw Invalid();
        if (removed.Length == 0) return false;
        var removeIds = removed.Select(x => x.Id).ToArray();
        await db.Set<MemberRelationRow>().Where(x => removeIds.Contains(x.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        var desired = previous.Where(x => !removeIds.Contains(x.Id)).Select(AsRelation).ToArray();
        member.IdentityRevision++;
        events.Add(revision => new DirectoryMemberRelationsChangedEvent(revision, member.Id, member.PersonId, member.IdentityRevision, desired, prior));
        return true;
    }
}
