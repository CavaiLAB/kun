using Kun.Identity.Abstractions;
using Kun.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

// 全局部署锚点，企业内事实仍由带 RLS 的 Membership、组织与岗位记录持有。
internal sealed class EnterpriseBindingRow
{
    public int Id { get; init; } = 1;
    public Guid EnterpriseId { get; init; }
    public Guid OperatorId { get; init; }
    public Guid MembershipId { get; init; }
    public int Step { get; set; }
}

internal sealed partial class OrgConsoleService
{
    // 平台角色锁包围首次引导。独立咨询锁也覆盖存量升级、跨副本续做。
    // 子步骤使用各自的受限会话提交，锁的事务不持有业务行锁。
    internal async Task<Guid?> BindEnterpriseAsync(Guid? firstOperator, CancellationToken ct, Action<int>? afterStep = null)
    {
        if (!context.Options.SingleEnterprise) return null;
        using var neutral = context.TenantScope(null);
        await using var mutex = await context.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await mutex.Context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await IdentitySql.LockAsync(mutex.Context, "deployment:enterprise", ct).ConfigureAwait(false);
        var binding = await mutex.Context.Set<EnterpriseBindingRow>().AsNoTracking().SingleOrDefaultAsync(ct).ConfigureAwait(false);
        var expected = context.Options.DefaultEnterpriseId;
        if (binding is not null)
        {
            if (expected.HasValue && binding.EnterpriseId != expected || firstOperator.HasValue && binding.OperatorId != firstOperator)
                throw Conflict();
            // 已完成后不再补管理员标志、不复活删除的成员、不改动后续的人事调整。
            if (binding.Step == 3)
            {
                if (await context.Directory.GetByIdAsync(binding.EnterpriseId, ct).ConfigureAwait(false) is null) throw Conflict();
                return binding.EnterpriseId;
            }
        }
        var actor = firstOperator ?? binding?.OperatorId ?? await mutex.Context.Persons.AsNoTracking()
            .Where(p => p.FirstOperator).Select(p => (Guid?)p.Id).SingleOrDefaultAsync(ct).ConfigureAwait(false) ?? throw Conflict();
        if (!await mutex.Context.Persons.AnyAsync(p => p.Id == actor && p.PlatformAccess && p.Status == AccountStatuses.Active, ct).ConfigureAwait(false))
            throw Conflict();

        if (binding is null)
        {
            var tenant = await SelectEnterpriseAsync(expected, ct).ConfigureAwait(false);
            var existing = await ReadAsync(tenant.Id, db => db.Memberships.AsNoTracking()
                .SingleOrDefaultAsync(m => m.PersonId == actor, ct), ct).ConfigureAwait(false);
            if (existing is not null && (existing.DirectoryDeleted || existing.Status != AccountStatuses.Active)) throw Conflict();
            binding = new EnterpriseBindingRow
            {
                EnterpriseId = tenant.Id,
                OperatorId = actor,
                MembershipId = existing?.Id ?? Guid.CreateVersion7(),
                Step = 1
            };
            await WriteAsync(null, db =>
            {
                db.Add(binding);
                return Task.FromResult(true);
            }, ct).ConfigureAwait(false);
            afterStep?.Invoke(1);
        }

        var id = binding.EnterpriseId;
        var directory = await context.Directory.GetByIdAsync(id, ct).ConfigureAwait(false);
        if (directory is not { Status: TenantStatus.Active or TenantStatus.Trial }) throw Conflict();
        var space = await ReadAsync(null, db => db.Set<OrgSpaceRow>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == id.ToString("D"), ct), ct).ConfigureAwait(false);
        if (space is { DirectoryBacked: false }) throw Conflict();
        var code = space?.Code ?? directory.Code;
        if (space is null)
        {
            var profile = (await new EnterpriseProfileService(context).ReadAsync(ct).ConfigureAwait(false)).Document;
            var displayCode = string.IsNullOrWhiteSpace(profile.Code) ? "default" : profile.Code;
            if (directory.Code == "org" + Hash(displayCode)[..32]) code = displayCode;
        }
        var seeded = await CreateSpaceCoreAsync(code, directory.Name, directory, null, true, ct, ensureDefaults: true).ConfigureAwait(false);
        if (!seeded.DirectoryBacked || seeded.TenantId != id.ToString("D")) throw Conflict();
        if (binding.Step == 1)
        {
            using (context.TenantScope(id))
                await new MembershipProvisioner(context).ProvisionAsync(new TenantAdministrator(binding.MembershipId, actor.ToString("D")),
                    "bootstrap:" + binding.MembershipId.ToString("N"), ct).ConfigureAwait(false);
            await WriteAsync(null, async db =>
            {
                var state = await db.Set<EnterpriseBindingRow>().SingleAsync(ct).ConfigureAwait(false);
                state.Step = 2;
                return true;
            }, ct).ConfigureAwait(false);
            afterStep?.Invoke(2);
        }

        await DirectoryWriteAsync(id, actor.ToString("D"), async (db, events) =>
        {
            var member = await MemberRowAsync(db, binding.MembershipId, ct).ConfigureAwait(false);
            if (!member.IsTenantAdministrator || member.Status != AccountStatuses.Active || member.PersonId != actor) throw Conflict();
            var root = await db.Set<OrganizationRow>().SingleAsync(x => x.ParentId == null, ct).ConfigureAwait(false);
            var position = await db.Set<PositionRow>().SingleAsync(x => x.OrganizationId == root.Id && x.IsResponsible, ct).ConfigureAwait(false);
            var groups = await db.Set<MemberRelationRow>().Where(x => x.MembershipId == member.Id && x.GroupId != null)
                .Select(x => x.GroupId!.Value).ToArrayAsync(ct).ConfigureAwait(false);
            await SetAssignmentAsync(db, events, id, member, new(root.Id, position.Id, GroupIds: groups), ct).ConfigureAwait(false);
            var state = await db.Set<EnterpriseBindingRow>().SingleAsync(ct).ConfigureAwait(false);
            state.Step = 3;
            await AuditAsync(db, id.ToString("D"), actor.ToString("D"), "org", "space.bound", "完成默认企业首管绑定", member.Id, ct).ConfigureAwait(false);
            return true;
        }, ct, members: true).ConfigureAwait(false);
        afterStep?.Invoke(3);
        return id;
    }

    private async Task<TenantDescriptor> SelectEnterpriseAsync(Guid? expected, CancellationToken ct)
    {
        TenantDescriptor? tenant;
        if (expected is { } selected)
        {
            if (selected == Guid.Empty) throw Conflict();
            tenant = await context.Directory.GetByIdAsync(selected, ct).ConfigureAwait(false);
        }
        else
        {
            var candidates = await context.Directory.ListAsync(null, 0, 2, ct).ConfigureAwait(false);
            if (candidates.Count > 1) throw Conflict();
            tenant = candidates.SingleOrDefault();
            var profile = (await new EnterpriseProfileService(context).ReadAsync(ct).ConfigureAwait(false)).Document;
            var code = string.IsNullOrWhiteSpace(profile.Code) ? "default" : profile.Code;
            var name = string.IsNullOrWhiteSpace(profile.Name) ? "默认企业组织空间" : profile.Name;
            var key = "org" + Hash(code)[..32];
            if (tenant is null || tenant.Status == TenantStatus.Pending && tenant.Code == key && tenant.Name == name)
            {
                if (await ReadAsync(null, db => db.Set<OrgSpaceRow>().AnyAsync(ct), ct).ConfigureAwait(false)) throw Conflict();
                tenant = await context.Directory.EnsureOrganizationSpaceAsync(key, name, "kun.identity", ct).ConfigureAwait(false);
            }
        }
        if (tenant is not { Status: TenantStatus.Active or TenantStatus.Trial } || tenant.Id == Guid.Empty ||
            expected.HasValue && tenant.Id != expected) throw Conflict();
        if (await ReadAsync(null, db => db.Set<OrgSpaceRow>().AnyAsync(x =>
            x.TenantId == tenant.Id.ToString("D") && !x.DirectoryBacked || expected == null && x.TenantId != tenant.Id.ToString("D"), ct), ct).ConfigureAwait(false))
            throw Conflict();
        return tenant;
    }
}
