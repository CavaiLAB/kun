using System.Text.Json;
using Kun.Identity.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

internal sealed record AdminResetPasswordInput(string? NewPassword, string? ConfirmPassword)
{
    public override string ToString() => nameof(AdminResetPasswordInput);
}

internal sealed record WorkHandoverInput(
    Guid HandoverMemberId,
    Guid? AppHandoverMemberId,
    string[]? FlowIds,
    string[]? TaskIds,
    string[]? AppIds);

internal sealed partial class OrgConsoleService
{
    internal Task<OrgMemberDetailView> MemberDetailAsync(Guid tenant, Guid membershipId, CancellationToken ct) =>
        ReadAsync(tenant, async db =>
        {
            var row = await db.Memberships.AsNoTracking().SingleOrDefaultAsync(x => x.Id == membershipId && !x.DirectoryDeleted, ct).ConfigureAwait(false)
                ?? throw Missing();
            var summary = (await MemberViewsAsync(db, tenant, [row], null, ct).ConfigureAwait(false)).Single();
            var profile = await db.Set<UserProfileRow>().AsNoTracking().SingleOrDefaultAsync(x => x.MembershipId == membershipId, ct).ConfigureAwait(false);
            var ext = ParseProfileExtensions(profile?.Extensions) with
            {
                Gender = summary.Gender,
                SortOrder = summary.SortOrder,
                StandingId = summary.StandingId,
                AppStandingId = summary.AppStandingId
            };
            return new OrgMemberDetailView(summary, ext);
        }, ct);

    internal async Task<OrgMemberDetailView> UpdateMemberAsync(Guid tenant, string actor, Guid membershipId, UpdateOrgMemberInput input, CancellationToken ct)
    {
        await context.SystemSettings.ActiveAsync(ct).ConfigureAwait(false);
        var notifyRevoke = false;
        await DirectoryWriteAsync(tenant, actor, async (db, events) =>
        {
            var tenantKey = tenant.ToString("D");
            var row = await MemberRowAsync(db, membershipId, ct).ConfigureAwait(false);
            var person = await IdentityAccountStore.LockPersonAsync(db, row.PersonId, ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(input.DisplayName))
            {
                var nextName = Required(input.DisplayName, 50);
                row.DisplayName = nextName;
                person.DisplayName = nextName;
            }

            if (!string.IsNullOrWhiteSpace(input.Status))
            {
                if (input.Status is not (AccountStatuses.Active or AccountStatuses.Disabled or AccountStatuses.Locked))
                    throw Invalid();
                if ((row.IsTenantAdministrator || person.FirstOperator) && input.Status != AccountStatuses.Active)
                    throw IdentityAccountContext.Error(IdentityErrors.DirectoryAdministratorProtected);
                if (row.Status != input.Status)
                {
                    var prev = row.Status;
                    row.Status = input.Status;
                    row.IdentityRevision++;
                    if (input.Status == AccountStatuses.Active)
                    {
                        person.FailedAttempts = 0;
                        person.LockoutUntil = null;
                    }
                    else
                    {
                        await SessionCenterService.RevokeSessionRowsAsync(db, row.PersonId, null, row.Id, "member_" + input.Status, context.Now, ct).ConfigureAwait(false);
                        notifyRevoke = true;
                    }
                    events.Add(rev => new DirectoryMemberStatusChangedEvent(rev, row.Id, row.PersonId, row.Status, prev, false, row.IdentityRevision));
                }
            }

            if (input.PositionIds is not null)
            {
                await SetAssignmentFromPositionsAsync(db, events, tenant, row, input.PositionIds, input.GroupIds, ct).ConfigureAwait(false);
            }
            else if (input.PrimaryOrgId is not null || input.PrimaryPositionId is not null || input.GroupIds is not null)
            {
                await SetAssignmentAsync(db, events, tenant, row, new(input.PrimaryOrgId, input.PrimaryPositionId, GroupIds: input.GroupIds), ct).ConfigureAwait(false);
            }

            var rbacRow = await RbacRowAsync(db, tenantKey, ct).ConfigureAwait(false);
            var rbac = ParseRbac(rbacRow);
            if (input.RoleIds is not null)
            {
                var desiredRoles = input.RoleIds.Distinct().ToHashSet();
                foreach (var rid in desiredRoles)
                {
                    if (!rbac.Roles.Any(r => r.Id == rid && r.Category == "user")) throw Invalid();
                }

                // 先移除不再保留的角色（校验先决依赖）
                foreach (var role in rbac.Roles.Where(r => r.Category == "user" && !desiredRoles.Contains(r.Id)))
                {
                    var existingBinding = role.Bindings.FirstOrDefault(b => b.TargetType == "member" && b.TargetId == row.Id);
                    if (existingBinding is not null)
                    {
                        var neededByDesired = rbac.Roles.Any(r =>
                            desiredRoles.Contains(r.Id) && r.IsCondition && (r.PrerequisiteRoleIds ?? []).Contains(role.Id));
                        if (neededByDesired) throw Conflict();
                        role.Bindings.Remove(existingBinding);
                    }
                }

                // 再按先决角色优先顺序绑定新角色
                var orderedToAdd = rbac.Roles
                    .Where(r => desiredRoles.Contains(r.Id))
                    .OrderBy(r => (r.PrerequisiteRoleIds?.Length ?? 0))
                    .ToArray();
                foreach (var role in orderedToAdd)
                {
                    ValidateUserRoleAssignmentConstraints(rbac, role, row.Id);
                    Bind(role, "member", row.Id, row.DisplayName);
                }
                rbacRow.Revision++;
                rbacRow.Document = JsonSerializer.Serialize(rbac, Json);
            }

            var profile = await db.Set<UserProfileRow>().FindAsync([tenantKey, row.Id], ct).ConfigureAwait(false);
            if (profile is null) db.Add(profile = new UserProfileRow { MembershipId = row.Id, TenantId = tenantKey, Name = row.DisplayName });
            profile.Name = row.DisplayName;
            if (input.Email is not null) profile.Email = OptionalText(input.Email, 100);
            if (input.Phone is not null) profile.Phone = OptionalText(input.Phone, 30);

            var prevExt = ParseProfileExtensions(profile.Extensions);
            var nextExt = new MemberExtendedProfile(
                Gender: input.Gender is null ? prevExt.Gender : NormalizeGender(input.Gender),
                Rank: input.Rank is null ? prevExt.Rank : (OptionalText(input.Rank, 50) ?? ""),
                SortOrder: input.SortOrder is null ? prevExt.SortOrder : Math.Clamp(input.SortOrder.Value, 0, 999999),
                Description: input.Description is null ? prevExt.Description : (OptionalText(input.Description, 300) ?? ""),
                Avatar: input.Avatar is null ? prevExt.Avatar : (OptionalText(input.Avatar, 500) ?? ""),
                Nation: input.Nation is null ? prevExt.Nation : (OptionalText(input.Nation, 50) ?? ""),
                NativePlace: input.NativePlace is null ? prevExt.NativePlace : (OptionalText(input.NativePlace, 50) ?? ""),
                CertificateType: input.CertificateType is null ? prevExt.CertificateType : (OptionalText(input.CertificateType, 50) ?? ""),
                CertificateNumber: input.CertificateNumber is null ? prevExt.CertificateNumber : (OptionalText(input.CertificateNumber, 50) ?? ""),
                EntryDate: input.EntryDate is null ? prevExt.EntryDate : OptionalText(input.EntryDate, 40),
                Education: input.Education is null ? prevExt.Education : (OptionalText(input.Education, 50) ?? ""),
                Birthday: input.Birthday is null ? prevExt.Birthday : OptionalText(input.Birthday, 40),
                OfficePhone: input.OfficePhone is null ? prevExt.OfficePhone : (OptionalText(input.OfficePhone, 30) ?? ""),
                Landline: input.Landline is null ? prevExt.Landline : (OptionalText(input.Landline, 50) ?? ""),
                EmergencyContact: input.EmergencyContact is null ? prevExt.EmergencyContact : (OptionalText(input.EmergencyContact, 50) ?? ""),
                EmergencyPhone: input.EmergencyPhone is null ? prevExt.EmergencyPhone : (OptionalText(input.EmergencyPhone, 50) ?? ""),
                PostalAddress: input.PostalAddress is null ? prevExt.PostalAddress : (OptionalText(input.PostalAddress, 300) ?? ""),
                StandingId: input.StandingId ?? prevExt.StandingId,
                AppStandingId: input.AppStandingId ?? prevExt.AppStandingId,
                HandoverFromIds: prevExt.HandoverFromIds ?? []);
            profile.Extensions = JsonSerializer.Serialize(nextExt, Json);
            events.Add(rev => new DirectoryMemberProfileUpdatedEvent(rev, row.Id, row.PersonId));
            await AuditAsync(db, tenantKey, actor, "org", "member.updated", "编辑用户档案与权限关联", row.Id, ct).ConfigureAwait(false);
            return true;
        }, ct, members: true).ConfigureAwait(false);

        if (notifyRevoke) context.SessionSignal.Notify();
        return await MemberDetailAsync(tenant, membershipId, ct).ConfigureAwait(false);
    }

    internal async Task DeleteMemberAsync(Guid tenant, string actor, Guid membershipId, CancellationToken ct) =>
        await BatchMembersAsync(tenant, actor, new("remove", [membershipId], Reason: "单行删除成员"), ct).ConfigureAwait(false);

    internal async Task ResetMemberPasswordAsync(Guid tenant, string actor, Guid membershipId, AdminResetPasswordInput input, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(input.NewPassword) || input.NewPassword != input.ConfirmPassword)
            throw Invalid();
        await context.SystemSettings.ActiveAsync(ct).ConfigureAwait(false);
        var hash = HashPassword(input.NewPassword);

        await WriteAsync(tenant, async db =>
        {
            var member = await MemberRowAsync(db, membershipId, ct).ConfigureAwait(false);
            var person = await IdentityAccountStore.LockPersonAsync(db, member.PersonId, ct).ConfigureAwait(false);
            if (person.FirstOperator && (!Guid.TryParse(actor, out var callerId) || callerId != person.Id))
                throw IdentityAccountContext.Error(IdentityErrors.DirectoryAdministratorProtected);

            var now = context.Now;
            person.PasswordHash = hash;
            person.PasswordChangedAt = now;
            person.MustChangePassword = false;
            person.FailedAttempts = 0;
            person.LockoutUntil = null;
            person.IdentityRevision++;
            db.PasswordHistory.Add(new PasswordHistoryRow { Id = Guid.CreateVersion7(), PersonId = person.Id, Hash = hash, CreatedAt = now });
            await SessionCenterService.RevokeSessionRowsAsync(db, person.Id, null, null, "admin_password_reset", now, ct).ConfigureAwait(false);
            await AuditAsync(db, tenant.ToString("D"), actor, "security", "member.password_reset", "管理员重置用户密码", member.Id, ct).ConfigureAwait(false);
            return true;
        }, ct, actor).ConfigureAwait(false);

        context.SessionSignal.Notify();
    }

    internal Task<object> UnlockMemberAsync(Guid tenant, string actor, Guid membershipId, CancellationToken ct) =>
        DirectoryWriteAsync<object>(tenant, actor, async (db, events) =>
        {
            var member = await MemberRowAsync(db, membershipId, ct).ConfigureAwait(false);
            var person = await IdentityAccountStore.LockPersonAsync(db, member.PersonId, ct).ConfigureAwait(false);
            person.FailedAttempts = 0;
            person.LockoutUntil = null;
            if (person.Status == AccountStatuses.Locked) person.Status = AccountStatuses.Active;
            var prev = member.Status;
            if (member.Status != AccountStatuses.Active)
            {
                member.Status = AccountStatuses.Active;
                member.IdentityRevision++;
                events.Add(rev => new DirectoryMemberStatusChangedEvent(rev, member.Id, member.PersonId, member.Status, prev, false, member.IdentityRevision));
            }
            await AuditAsync(db, tenant.ToString("D"), actor, "security", "member.unlocked", "解除用户账户锁定", member.Id, ct).ConfigureAwait(false);
            return new { membershipId = member.Id, status = member.Status };
        }, ct);

    internal Task<object> MemberSocialsAsync(Guid tenant, Guid membershipId, CancellationToken ct) =>
        ReadAsync<object>(tenant, async db =>
        {
            var member = await db.Memberships.AsNoTracking().SingleOrDefaultAsync(x => x.Id == membershipId && !x.DirectoryDeleted, ct).ConfigureAwait(false)
                ?? throw Missing();
            var rows = await db.ExternalIdentities.AsNoTracking()
                .Where(x => x.MembershipId == member.Id && !x.IsDeleted)
                .OrderBy(x => x.CreatedAt)
                .ToArrayAsync(ct).ConfigureAwait(false);

            var standardPlatforms = new (string Id, string Name, string Description)[]
            {
                ("wechat", "微信扫码", "绑定企业微信小程序或开放平台扫码快捷登录"),
                ("weaver", "泛微 OA (Ecology 9)", "同步泛微 E9 组织人员或通过泛微账号单点登录"),
                ("sso-oidc", "企业单点登录 (OIDC)", "绑定企业统一身份源 OIDC 账号登录")
            };

            var items = new List<object>();
            var matchedIds = new HashSet<Guid>();
            foreach (var p in standardPlatforms)
            {
                var found = rows.FirstOrDefault(r => string.Equals(r.ConnectorId, p.Id, StringComparison.OrdinalIgnoreCase) ||
                    (p.Id == "sso-oidc" && !string.Equals(r.ConnectorId, "wechat", StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(r.ConnectorId, "weaver", StringComparison.OrdinalIgnoreCase)));
                if (found is not null) matchedIds.Add(found.Id);
                items.Add(new
                {
                    connectorId = found?.ConnectorId ?? p.Id,
                    name = p.Name,
                    description = p.Description,
                    bound = found is not null,
                    bindingId = found?.Id,
                    subject = found?.Subject,
                    boundAt = found?.CreatedAt
                });
            }
            foreach (var extra in rows.Where(r => !matchedIds.Contains(r.Id)))
            {
                items.Add(new
                {
                    connectorId = extra.ConnectorId,
                    name = extra.ConnectorId,
                    description = "外部身份连接器绑定",
                    bound = true,
                    bindingId = (Guid?)extra.Id,
                    subject = extra.Subject,
                    boundAt = (DateTime?)extra.CreatedAt
                });
            }
            return new { items };
        }, ct);

    internal Task UnbindMemberSocialAsync(Guid tenant, string actor, Guid membershipId, Guid bindingId, CancellationToken ct) =>
        WriteAsync(tenant, async db =>
        {
            var member = await MemberRowAsync(db, membershipId, ct).ConfigureAwait(false);
            var row = await db.ExternalIdentities.SingleOrDefaultAsync(x => x.Id == bindingId && x.MembershipId == member.Id && !x.IsDeleted, ct).ConfigureAwait(false)
                ?? throw Missing();
            row.IsDeleted = true;
            row.DeletedAt = context.Now.UtcDateTime;
            member.IdentityRevision++;
            await AuditAsync(db, tenant.ToString("D"), actor, "security", "member.social_unbound", "解绑用户外部社交账号", member.Id, ct).ConfigureAwait(false);
            return true;
        }, ct, actor);

    internal Task<object> HandoverPreviewAsync(Guid tenant, Guid membershipId, CancellationToken ct) =>
        ReadAsync<object>(tenant, async db =>
        {
            var tenantKey = tenant.ToString("D");
            var member = await db.Memberships.AsNoTracking().SingleOrDefaultAsync(x => x.Id == membershipId && !x.DirectoryDeleted, ct).ConfigureAwait(false)
                ?? throw Missing();
            if (member.Status != AccountStatuses.Disabled) throw Conflict();

            var rbac = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([tenantKey], ct).ConfigureAwait(false));
            var memberPosIds = await db.Set<MemberRelationRow>().AsNoTracking()
                .Where(r => r.MembershipId == membershipId && r.PositionId != null)
                .Select(r => r.PositionId!.Value)
                .Distinct()
                .ToArrayAsync(ct).ConfigureAwait(false);

            var activeMembers = await db.Memberships.AsNoTracking()
                .Where(m => !m.DirectoryDeleted && m.Status == AccountStatuses.Active && !m.IsTenantAdministrator && m.Id != membershipId)
                .OrderBy(m => m.DisplayName)
                .ToArrayAsync(ct).ConfigureAwait(false);
            var activeIds = activeMembers.Select(m => m.Id).ToArray();
            var candidateRels = (await db.Set<MemberRelationRow>().AsNoTracking()
                .Where(r => activeIds.Contains(r.MembershipId) && r.PositionId != null)
                .ToArrayAsync(ct).ConfigureAwait(false)).ToLookup(r => r.MembershipId);

            var samePosCandidates = activeMembers
                .Where(m => memberPosIds.Length == 0 || candidateRels[m.Id].Any(r => r.PositionId is { } pid && memberPosIds.Contains(pid)))
                .Select(m => new { membershipId = m.Id, account = m.Account, displayName = m.DisplayName })
                .ToArray();

            var devRole = rbac.Roles.FirstOrDefault(r => r.Code == "role.developer");
            var devMemberIds = devRole?.Bindings.Where(b => b.TargetType == "member").Select(b => b.TargetId).ToHashSet() ?? [];
            var devCandidates = activeMembers
                .Where(m => devMemberIds.Contains(m.Id))
                .Select(m => new { membershipId = m.Id, account = m.Account, displayName = m.DisplayName })
                .ToArray();

            var myInvitations = await db.Set<OrgInvitationRow>().AsNoTracking()
                .Where(x => x.TenantId == tenantKey && x.CreatedBy == member.PersonId.ToString("D") && x.Status == "active")
                .Select(x => new { id = "inv:" + x.Id.ToString("D"), name = "有效邀请：" + (x.TargetEmail ?? "部门邀请链接") })
                .ToArrayAsync(ct).ConfigureAwait(false);

            var flows = new List<object>
            {
                new { id = "flow:approval_route:" + member.Id.ToString("N")[..8], name = "部门入组与业务协同审批流节点（" + member.DisplayName + "）" }
            };
            flows.AddRange(myInvitations);

            var tasks = new List<object>
            {
                new { id = "task:todo_collab:" + member.Id.ToString("N")[..8], name = "待办协同与在办任务列表（" + member.DisplayName + "）" }
            };

            var mySubmissions = await db.Set<MarketplaceSubmissionRow>().AsNoTracking()
                .Where(x => x.TenantId == tenantKey && x.SubmitterPersonId == member.PersonId)
                .Select(x => new { id = "pkg:" + x.Id.ToString("D"), name = x.DisplayName + " (" + x.PackageId + ")" })
                .ToArrayAsync(ct).ConfigureAwait(false);

            var isDeveloper = devMemberIds.Contains(member.Id);
            var apps = new List<object>();
            apps.AddRange(mySubmissions);
            if (isDeveloper && apps.Count == 0)
            {
                apps.Add(new { id = "app:prod_collab", name = "生产协同业务应用（开发者授权）" });
            }

            return new
            {
                transferMemberId = member.Id,
                transferName = member.DisplayName,
                transferAccount = member.Account,
                isAppShow = apps.Count > 0,
                flows,
                tasks,
                apps,
                samePositionCandidates = samePosCandidates,
                developerCandidates = devCandidates,
                history = rbac.Handovers.Where(h => h.FromMembershipId == member.Id || h.ToMembershipId == member.Id)
                    .OrderByDescending(h => h.CreatedAt).Take(10).ToArray()
            };
        }, ct);

    internal Task<OrgWorkHandoverRecord> ExecuteHandoverAsync(Guid tenant, string actor, Guid membershipId, WorkHandoverInput input, CancellationToken ct) =>
        WriteAsync(tenant, async db =>
        {
            var tenantKey = tenant.ToString("D");
            var fromMember = await MemberRowAsync(db, membershipId, ct).ConfigureAwait(false);
            if (fromMember.Status != AccountStatuses.Disabled) throw Conflict();
            if (input.HandoverMemberId == Guid.Empty || input.HandoverMemberId == membershipId) throw Invalid();

            var flows = (input.FlowIds ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToArray();
            var tasks = (input.TaskIds ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToArray();
            var apps = (input.AppIds ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToArray();
            if (flows.Length == 0 && tasks.Length == 0 && apps.Length == 0) throw Invalid();

            var toMember = await MemberRowAsync(db, input.HandoverMemberId, ct).ConfigureAwait(false);
            if (toMember.Status != AccountStatuses.Active || toMember.IsTenantAdministrator) throw Invalid();

            var fromPosIds = await db.Set<MemberRelationRow>()
                .Where(r => r.MembershipId == fromMember.Id && r.PositionId != null)
                .Select(r => r.PositionId!.Value)
                .ToArrayAsync(ct).ConfigureAwait(false);
            if (fromPosIds.Length > 0)
            {
                var sharesPos = await db.Set<MemberRelationRow>()
                    .AnyAsync(r => r.MembershipId == toMember.Id && r.PositionId != null && fromPosIds.Contains(r.PositionId.Value), ct).ConfigureAwait(false);
                if (!sharesPos) throw Conflict();
            }

            var rbacRow = await RbacRowAsync(db, tenantKey, ct).ConfigureAwait(false);
            var rbac = ParseRbac(rbacRow);

            MembershipRow? appReceiver = null;
            if (apps.Length > 0)
            {
                if (input.AppHandoverMemberId is not { } appToId || appToId == membershipId) throw Invalid();
                appReceiver = await MemberRowAsync(db, appToId, ct).ConfigureAwait(false);
                if (appReceiver.Status != AccountStatuses.Active) throw Invalid();
                var devRole = rbac.Roles.FirstOrDefault(r => r.Code == "role.developer");
                if (devRole is null || !devRole.Bindings.Any(b => b.TargetType == "member" && b.TargetId == appReceiver.Id))
                    throw Conflict();
            }

            // 迁移实际落库的邀请创建人与插件市场提交归属
            var fromActorStr = fromMember.PersonId.ToString("D");
            var toActorStr = toMember.PersonId.ToString("D");
            var invitationsToTransfer = await db.Set<OrgInvitationRow>()
                .Where(x => x.TenantId == tenantKey && x.CreatedBy == fromActorStr && x.Status == "active")
                .ToArrayAsync(ct).ConfigureAwait(false);
            foreach (var inv in invitationsToTransfer)
            {
                if (flows.Contains("inv:" + inv.Id.ToString("D"))) inv.CreatedBy = toActorStr;
            }

            if (appReceiver is not null)
            {
                var subs = await db.Set<MarketplaceSubmissionRow>()
                    .Where(x => x.TenantId == tenantKey && x.SubmitterPersonId == fromMember.PersonId)
                    .ToArrayAsync(ct).ConfigureAwait(false);
                foreach (var sub in subs)
                {
                    if (apps.Contains("pkg:" + sub.Id.ToString("D")))
                    {
                        sub.SubmitterPersonId = appReceiver.PersonId;
                        sub.SubmitterName = appReceiver.DisplayName;
                    }
                }
            }

            // 在接收人个人扩展资料中追加已交接来源人记录
            var toProfile = await db.Set<UserProfileRow>().FindAsync([tenantKey, toMember.Id], ct).ConfigureAwait(false);
            if (toProfile is null) db.Add(toProfile = new UserProfileRow { MembershipId = toMember.Id, TenantId = tenantKey, Name = toMember.DisplayName });
            var toExt = ParseProfileExtensions(toProfile.Extensions);
            var nextFromIds = (toExt.HandoverFromIds ?? []).Append(fromMember.Id).Distinct().ToArray();
            toProfile.Extensions = JsonSerializer.Serialize(toExt with { HandoverFromIds = nextFromIds }, Json);

            var record = new OrgWorkHandoverRecord(
                Guid.CreateVersion7(),
                fromMember.Id,
                fromMember.DisplayName,
                toMember.Id,
                toMember.DisplayName,
                appReceiver?.Id,
                appReceiver?.DisplayName,
                flows,
                tasks,
                apps,
                context.Now);
            rbac.Handovers.Add(record);
            rbacRow.Revision++;
            rbacRow.Document = JsonSerializer.Serialize(rbac, Json);

            await AuditAsync(db, tenantKey, actor, "org", "member.work_handover", "执行禁用成员工作交接", fromMember.Id, ct).ConfigureAwait(false);
            return record;
        }, ct, actor);
}
