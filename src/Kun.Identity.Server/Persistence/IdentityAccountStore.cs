using Kun.EntityFrameworkCore;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

internal static class IdentityAccountStore
{
    internal static async Task<Person?> LoadPersonAsync(IdentityDbContext db, Guid personId, CancellationToken ct)
    {
        var row = await db.Persons.AsNoTracking().SingleOrDefaultAsync(p => p.Id == personId, ct).ConfigureAwait(false);
        if (row is null) return null;
        var identifiers = await db.Identifiers.AsNoTracking().Where(i => i.PersonId == personId).OrderBy(i => i.CreatedAt).ToListAsync(ct).ConfigureAwait(false);
        return ToPerson(row, identifiers);
    }

    internal static Person ToPerson(PersonRow row, IReadOnlyList<PersonIdentifierRow> identifiers)
    {
        var views = identifiers.Select(i => { var kind = IdentifierRules.ParseKind(i.Kind); return new IdentifierView(kind, IdentifierRules.Mask(kind, i.Value), i.VerifiedAt is not null); }).ToArray();
        string? Masked(IdentifierKind kind) => views.FirstOrDefault(v => v.Kind == kind)?.Masked;
        var username = identifiers.FirstOrDefault(i => i.Kind == "username")?.Value;
        return new Person(row.Id, row.DisplayName, username, Masked(IdentifierKind.Email), Masked(IdentifierKind.Phone), row.IdentityRevision)
        { Status = row.Status, PlatformAccess = row.PlatformAccess, Identifiers = views, HasPassword = row.PasswordHash is not null };
    }

    internal static Membership ToMembership(MembershipRow row) =>
        new(row.Id, row.PersonId, Guid.ParseExact(row.TenantId, "D"), row.DisplayName, row.Status, row.IsTenantAdministrator)
        { Account = row.Account, IdentityRevision = row.IdentityRevision };

    // 从目录删除即释放名额（R163）：被删的人之后经新增成员按标识恢复，恢复时重新占用名额。
    internal static Task<int> CountMembersAsync(IdentityDbContext db, CancellationToken ct) =>
        (from member in db.Memberships.AsNoTracking()
         join person in db.Persons.AsNoTracking() on member.PersonId equals person.Id
         where member.Status != AccountStatuses.Purged && !member.DirectoryDeleted && !person.PlatformAccess
         select member.Id).CountAsync(ct);

    internal static async Task<PersonRow> LockPersonAsync(IdentityDbContext db, Guid personId, CancellationToken ct)
    {
        // 行锁串行化同一 Person 的写入，之后读到的跟踪实体不会被并发的计数更新改写（避免 xmin 冲突与丢失更新）。
        var locked = await IdentitySql.QueryAsync(db, $"SELECT id FROM {IdentitySql.Persons} WHERE id = @id FOR UPDATE", r => r.GetGuid(0), ct, ("id", personId)).ConfigureAwait(false);
        if (locked.Count != 1) throw IdentityAccountContext.Error(PlatformErrors.NotFound);
        return await db.Persons.SingleAsync(p => p.Id == personId, ct).ConfigureAwait(false);
    }

    internal static async Task SaveAsync(IDataSession<IdentityDbContext> session, PersonRow person, IdentityIntegrationEvent? integrationEvent, CancellationToken ct)
    {
        if (integrationEvent is null) { await session.SaveChangesAsync(ct).ConfigureAwait(false); return; }
        var change = new IdentityChange(integrationEvent);
        person.Raise(change);
        await IdentityChange.Save(session, [change], ct).ConfigureAwait(false);
    }
}
