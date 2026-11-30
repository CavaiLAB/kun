using Kun.Identity.Abstractions;

namespace Kun.Identity.Server;

internal sealed partial class DirectoryService
{
    private static DirectoryOrganizationCreatedEvent OrganizationCreated(long revision, OrganizationRow row) =>
        new(revision, row.Id, row.ParentId, row.TypeCode, row.Path, row.Depth, row.ManagerMembershipId, row.ResponsiblePositionId);

    private static DirectoryOrganizationUpdatedEvent OrganizationUpdated(long revision, OrganizationRow row) =>
        new(revision, row.Id, row.ParentId, row.TypeCode, row.Path, row.Depth, row.ManagerMembershipId, row.ResponsiblePositionId);

    private static DirectoryPositionCreatedEvent PositionCreated(long revision, PositionRow row) =>
        new(revision, row.Id, row.OrganizationId, row.ParentId, row.Path, row.Depth, row.IsDefault, row.IsResponsible, row.ResponsibleMembershipId);

    private static DirectoryPositionUpdatedEvent PositionUpdated(long revision, PositionRow row) =>
        new(revision, row.Id, row.OrganizationId, row.ParentId, row.Path, row.Depth, row.IsDefault, row.IsResponsible, row.ResponsibleMembershipId);
}
