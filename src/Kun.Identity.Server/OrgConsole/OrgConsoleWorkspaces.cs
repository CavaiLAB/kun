using Kun.Identity.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

internal sealed partial class OrgConsoleService
{
    internal Task<(string? Organization, string? Position, string? Email)> WorkspaceDetailsAsync(Guid tenant, Guid member, Guid person, CancellationToken ct) =>
        ReadAsync(tenant, db => WorkspaceDetailsAsync(db, member, person, true, ct), ct);

    internal static async Task<(string? Organization, string? Position, string? Email)> WorkspaceDetailsAsync(IdentityDbContext db,
        Guid member, Guid person, bool includeEmail, CancellationToken ct)
    {
        var relations = await db.Set<MemberRelationRow>().AsNoTracking().Where(x => x.MembershipId == member && x.IsPrimary)
            .ToArrayAsync(ct).ConfigureAwait(false);
        var (organization, position) = await TargetNamesAsync(db, relations.FirstOrDefault(x => x.OrganizationId != null)?.OrganizationId,
            relations.FirstOrDefault(x => x.PositionId != null)?.PositionId, ct).ConfigureAwait(false);
        var email = includeEmail ? await db.Identifiers.AsNoTracking().Where(x => x.PersonId == person && !x.IsDeleted && x.Kind == "email" && x.VerifiedAt != null)
            .OrderBy(x => x.Id).Select(x => x.Value).FirstOrDefaultAsync(ct).ConfigureAwait(false) : null;
        return (organization, position, email);
    }

    internal static async Task<TenantChoice[]> PendingChoicesAsync(IdentityAccountContext context, Guid person, Guid? tenantFilter, CancellationToken ct)
    {
        OrgJoinApplicationRow[] pending;
        var filter = tenantFilter?.ToString("D");
        using (context.TenantScope(null))
        {
            await using var session = await context.OpenAsync(ct).ConfigureAwait(false);
            pending = await session.Context.Set<OrgJoinApplicationRow>().AsNoTracking().Where(x => x.PersonId == person &&
                x.Status == "pending_approval" && (filter == null || x.TenantId == filter))
                .OrderByDescending(x => x.SubmittedAt).ThenBy(x => x.Id).ToArrayAsync(ct).ConfigureAwait(false);
        }
        var choices = new List<TenantChoice>(pending.Length);
        foreach (var row in pending)
        {
            if (!Guid.TryParse(row.TenantId, out var tenant)) continue;
            using var scope = context.TenantScope(tenant);
            await using var session = await context.OpenAsync(ct).ConfigureAwait(false);
            var space = await FindSpaceAsync(session.Context, row.TenantId, ct).ConfigureAwait(false);
            if (space is null) continue;
            var (organization, position) = await TargetNamesAsync(session.Context, row.OrganizationId, row.PositionId, ct).ConfigureAwait(false);
            choices.Add(new TenantChoice(null, tenant, space.Code, space.Name, row.DisplayName, false, false)
            {
                Pending = true,
                ApplicationId = row.Id,
                SubmittedAt = row.SubmittedAt,
                OrganizationName = organization,
                PositionName = position
            });
        }
        return [.. choices];
    }
}
