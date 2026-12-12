using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

internal sealed class OrgSpaceRow
{
    public string TenantId { get; set; } = "";
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Status { get; set; } = "active";
    public bool DirectoryBacked { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

internal sealed class OrgNodeMetaRow
{
    public Guid OrganizationId { get; set; }
    public string TenantId { get; set; } = "";
    public string Code { get; set; } = "";
    public int SortOrder { get; set; }
    public string Status { get; set; } = "active";
}

internal sealed class OrgPositionMetaRow
{
    public Guid PositionId { get; set; }
    public string TenantId { get; set; } = "";
    public string Code { get; set; } = "";
    public int SortOrder { get; set; }
    public string ConstraintsJson { get; set; } = "{}";
}

internal sealed class OrgRbacConfigRow
{
    public string TenantId { get; set; } = "";
    public long Revision { get; set; }
    public string Document { get; set; } = "{}";
}

internal sealed class OrgInvitationRow
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string TokenHash { get; set; } = "";
    public string InviteToken { get; set; } = "";
    public string? TargetEmail { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid? PositionId { get; set; }
    public Guid? RoleId { get; set; }
    public string Status { get; set; } = "active";
    public bool EmailDelivered { get; set; }
    public string? EmailError { get; set; }
    public string? CustomMessage { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

internal sealed class OrgJoinApplicationRow
{
    public Guid Id { get; set; }
    public Guid InvitationId { get; set; }
    public string TenantId { get; set; } = "";
    public Guid PersonId { get; set; }
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public Guid OrganizationId { get; set; }
    public Guid? PositionId { get; set; }
    public Guid? RoleId { get; set; }
    public string? Remark { get; set; }
    public string Status { get; set; } = "pending_approval";
    public DateTimeOffset SubmittedAt { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public string? ReviewedBy { get; set; }
    public string? ReviewNote { get; set; }
}

internal sealed class OperationAuditEntryRow
{
    public Guid Id { get; set; }
    public long Sequence { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public string Actor { get; set; } = "";
    public string? TenantId { get; set; }
    public string Category { get; set; } = "";
    public string Action { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Status { get; set; } = "succeeded";
    public string PreviousHash { get; set; } = "";
    public string EntryHash { get; set; } = "";
    public string PayloadJson { get; set; } = "{}";
}

internal sealed class NotificationMessageRow
{
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public Guid? RecipientPersonId { get; set; }
    public string Category { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string? LinkRoute { get; set; }
    public string? AuditRef { get; set; }
    public bool IsRead { get; set; }
    public string EmailStatus { get; set; } = "skipped";
    public DateTimeOffset CreatedAt { get; set; }
}

internal sealed class NotificationRulesConfigRow
{
    public int Id { get; set; } = 1;
    public long Revision { get; set; }
    public string Document { get; set; } = "[]";
}

internal sealed class AgentServicesConfigRow
{
    public int Id { get; set; } = 1;
    public long Revision { get; set; }
    public string Document { get; set; } = "[]";
}

internal sealed class McpManagedConnectorRow
{
    public string Id { get; set; } = "";
    public string? OwnerTenantId { get; set; }
    public string DisplayName { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Origin { get; set; } = "enterprise";
    public string InstallKind { get; set; } = "http";
    public string DeploymentMode { get; set; } = "direct";
    public string ResourceUrl { get; set; } = "";
    public string AuthMode { get; set; } = "oauth_delegated";
    public string? CredentialHeader { get; set; }
    public string? CredentialPrefix { get; set; }
    public string? SecretRef { get; set; }
    public string? ProtectedSecret { get; set; }
    public string? SecretBundleRef { get; set; }
    public string? ProtectedSecretBundle { get; set; }
    public bool HasSecret { get; set; }
    public string ConfigJson { get; set; } = "{}";
    public string ApiSpecJson { get; set; } = "{}";
    public string OAuthConfigJson { get; set; } = "{}";
    public string AllowedInternalIpsJson { get; set; } = "[]";
    public string McpAppsPolicyJson { get; set; } = "{}";
    public Guid? ApprovedSnapshotId { get; set; }
    public string? ApprovedSchemaDigest { get; set; }
    public string LatestProbeStatus { get; set; } = "unprobed";
    public DateTimeOffset? LatestProbedAt { get; set; }
    public long Revision { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class McpToolSnapshotRow
{
    public Guid Id { get; set; }
    public string ConnectorId { get; set; } = "";
    public string SchemaDigest { get; set; } = "";
    public string ToolsJson { get; set; } = "[]";
    public string UiResourcesJson { get; set; } = "[]";
    public string Status { get; set; } = "probed";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public string? ApprovedBy { get; set; }
}

internal sealed class MarketplaceSourceRow
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string SourceType { get; set; } = "manual";
    public string Location { get; set; } = "";
    public string PublicKeysJson { get; set; } = "[]";
    public string DefaultTrustLevel { get; set; } = "verified_enterprise";
    public bool AllowCode { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTimeOffset? LastSyncedAt { get; set; }
    public long Revision { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class MarketplacePackageRow
{
    public string Id { get; set; } = "";
    public string SourceId { get; set; } = "enterprise-private";
    public string? OwnerTenantId { get; set; }
    public string PrimaryKind { get; set; } = "skill";
    public string OriginBadge { get; set; } = "enterprise";
    public bool IsBuiltin { get; set; }
    public string DisplayName { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Description { get; set; } = "";
    public string BrandColor { get; set; } = "#1664FF";
    public string Category { get; set; } = "docs-files";
    public string TagsJson { get; set; } = "[]";
    public string Publisher { get; set; } = "企业自建";
    public bool Verified { get; set; } = true;
    public string? ConnectorId { get; set; }
    public string LatestVersion { get; set; } = "1.0.0";
    public string Status { get; set; } = "listed";
    public long Revision { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class MarketplaceReleaseRow
{
    public Guid Id { get; set; }
    public string PackageId { get; set; } = "";
    public string Version { get; set; } = "1.0.0";
    public string ArtifactDigest { get; set; } = "";
    public string TrustLevel { get; set; } = "verified_enterprise";
    public string SurfacesJson { get; set; } = "{}";
    public string ScanReportJson { get; set; } = "{}";
    public string FilesJson { get; set; } = "[]";
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

internal sealed class TenantPluginPolicyRow
{
    public string TenantId { get; set; } = "";
    public string PackageId { get; set; } = "";
    public bool Enabled { get; set; }
    public string DeliveryMode { get; set; } = "catalog_optional";
    public string? PinnedVersion { get; set; }
    public string ScopeMode { get; set; } = "all_members";
    public string AllowedOrgIdsJson { get; set; } = "[]";
    public bool IncludeSubOrgs { get; set; } = true;
    public string AllowedRoleIdsJson { get; set; } = "[]";
    public long Revision { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class MarketplaceSubmissionRow
{
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public Guid? SubmitterPersonId { get; set; }
    public string SubmitterName { get; set; } = "";
    public string PackageId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Version { get; set; } = "1.0.0";
    public string PrimaryKind { get; set; } = "skill";
    public string OriginBadge { get; set; } = "enterprise";
    public string TargetScope { get; set; } = "enterprise_market";
    public string Summary { get; set; } = "";
    public string BrandColor { get; set; } = "#1664FF";
    public string Category { get; set; } = "docs-files";
    public string TagsJson { get; set; } = "[]";
    public string? ConnectorId { get; set; }
    public string FilesJson { get; set; } = "[]";
    public string SurfacesJson { get; set; } = "{}";
    public string ScanReportJson { get; set; } = "{}";
    public string ArtifactDigest { get; set; } = "";
    public string Status { get; set; } = "pending_review";
    public string? ReviewedBy { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public string? ReviewNote { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

internal sealed class MemberPluginInstallationRow
{
    public string TenantId { get; set; } = "";
    public Guid MembershipId { get; set; }
    public string PackageId { get; set; } = "";
    public string InstalledVersion { get; set; } = "1.0.0";
    public bool PinnedToSidebar { get; set; }
    public DateTimeOffset InstalledAt { get; set; }
}

internal sealed class WeaverConnectorConfigRow
{
    public string TenantId { get; set; } = "";
    public bool Enabled { get; set; }
    public string DisplayName { get; set; } = "泛微 OA";
    public string BaseUrl { get; set; } = "";
    public bool AllowHttp { get; set; }
    public string AllowedInternalIpsJson { get; set; } = "[]";
    public bool DirectorySyncEnabled { get; set; } = true;
    public string? SyncAppId { get; set; }
    public string? ProtectedSyncBundle { get; set; }
    public bool HasSyncRegistration { get; set; }
    public string SubcompanyPath { get; set; } = "/api/hrm/resful/getHrmsubcompanyWithPage";
    public string DepartmentPath { get; set; } = "/api/hrm/resful/getHrmdepartmentWithPage";
    public string JobTitlePath { get; set; } = "/api/hrm/resful/getHrmJobtitleInfoWithPage";
    public string UserPath { get; set; } = "/api/hrm/resful/getHrmUserInfoWithPage";
    public string AccountMatchRule { get; set; } = "loginid";
    public int AutoSyncIntervalMinutes { get; set; }
    public DateTimeOffset? LastSyncedAt { get; set; }
    public string LastSyncStatus { get; set; } = "never";
    public string LastSyncSummaryJson { get; set; } = "{}";
    public bool SsoEnabled { get; set; }
    public string SsoMode { get; set; } = "oauth2";
    public string? SsoClientId { get; set; }
    public string? ProtectedSsoSecret { get; set; }
    public bool HasSsoSecret { get; set; }
    public string AuthorizePath { get; set; } = "/papi/sso/oauth2.0/authorize";
    public string TokenPath { get; set; } = "/papi/sso/oauth2.0/accessToken";
    public string ProfilePath { get; set; } = "/papi/sso/oauth2.0/profile";
    public string SubjectField { get; set; } = "loginid";
    public long Revision { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class OrgExternalMappingRow
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public string ConnectorId { get; set; } = "weaver";
    public string EntityType { get; set; } = "";
    public string ExternalId { get; set; } = "";
    public Guid LocalId { get; set; }
    public string? ExternalCode { get; set; }
    public DateTimeOffset LastSyncedAt { get; set; }
}

internal static class OrgConsoleModel
{
    internal static void Configure(ModelBuilder model)
    {
        model.Entity<OrgSpaceRow>(e =>
        {
            e.ToTable("org_spaces");
            e.HasAnnotation("Kun:CrossTenantManagement", true);
            e.HasKey(x => x.TenantId);
            e.HasIndex(x => x.Code).IsUnique();
        });
        model.Entity<OrgNodeMetaRow>(e =>
        {
            e.ToTable("org_node_meta");
            e.HasAnnotation("Kun:CrossTenantManagement", true);
            e.HasKey(x => x.OrganizationId);
            e.HasIndex(x => new { x.TenantId, x.Code }).IsUnique();
        });
        model.Entity<OrgPositionMetaRow>(e =>
        {
            e.ToTable("org_position_meta");
            e.HasAnnotation("Kun:CrossTenantManagement", true);
            e.HasKey(x => x.PositionId);
            e.HasIndex(x => new { x.TenantId, x.Code }).IsUnique();
            e.Property(x => x.ConstraintsJson).HasColumnType("jsonb");
        });
        model.Entity<OrgRbacConfigRow>(e =>
        {
            e.ToTable("org_rbac_config");
            e.HasAnnotation("Kun:CrossTenantManagement", true);
            e.HasKey(x => x.TenantId);
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.Property(x => x.Document).HasColumnType("jsonb");
        });
        model.Entity<OrgInvitationRow>(e =>
        {
            e.ToTable("org_invitations");
            e.HasAnnotation("Kun:CrossTenantManagement", true);
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.CreatedAt });
        });
        model.Entity<OrgJoinApplicationRow>(e =>
        {
            e.ToTable("org_join_applications");
            e.HasAnnotation("Kun:CrossTenantManagement", true);
            e.HasIndex(x => new { x.InvitationId, x.PersonId }).IsUnique();
            e.HasIndex(x => new { x.PersonId, x.Status });
            e.HasIndex(x => new { x.TenantId, x.Status });
            e.HasOne<OrgInvitationRow>().WithMany().HasForeignKey(x => x.InvitationId);
            e.HasOne<PersonRow>().WithMany().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<OperationAuditEntryRow>(e =>
        {
            e.ToTable("operation_audit_entries");
            e.HasIndex(x => x.Sequence).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.Sequence });
            e.Property(x => x.Sequence).ValueGeneratedNever();
            e.Property(x => x.PayloadJson).HasColumnType("jsonb");
        });
        model.Entity<NotificationMessageRow>(e =>
        {
            e.ToTable("notification_messages");
            e.HasIndex(x => new { x.TenantId, x.RecipientPersonId, x.CreatedAt });
        });
        model.Entity<NotificationRulesConfigRow>(e =>
        {
            e.ToTable("notification_rules_config");
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.Property(x => x.Document).HasColumnType("jsonb");
        });
        model.Entity<AgentServicesConfigRow>(e =>
        {
            e.ToTable("agent_services_config");
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.Property(x => x.Document).HasColumnType("jsonb");
        });
        model.Entity<McpManagedConnectorRow>(e =>
        {
            e.ToTable("mcp_managed_connectors");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(64);
            e.Property(x => x.OwnerTenantId).HasMaxLength(36);
            e.Property(x => x.DisplayName).HasMaxLength(128).IsRequired();
            e.Property(x => x.Origin).HasMaxLength(32).IsRequired();
            e.Property(x => x.InstallKind).HasMaxLength(24).IsRequired().HasDefaultValue("http");
            e.Property(x => x.DeploymentMode).HasMaxLength(24).IsRequired().HasDefaultValue("direct");
            e.Property(x => x.AuthMode).HasMaxLength(32).IsRequired();
            e.Property(x => x.ResourceUrl).HasMaxLength(2048).IsRequired();
            e.Property(x => x.CredentialHeader).HasMaxLength(128);
            e.Property(x => x.CredentialPrefix).HasMaxLength(64);
            e.Property(x => x.SecretRef).HasMaxLength(512);
            e.Property(x => x.SecretBundleRef).HasMaxLength(512);
            e.Property(x => x.ConfigJson).HasColumnType("jsonb").IsRequired().HasDefaultValue("{}");
            e.Property(x => x.ApiSpecJson).HasColumnType("jsonb").IsRequired().HasDefaultValue("{}");
            e.Property(x => x.OAuthConfigJson).HasColumnType("jsonb");
            e.Property(x => x.AllowedInternalIpsJson).HasColumnType("jsonb");
            e.Property(x => x.McpAppsPolicyJson).HasColumnType("jsonb");
            e.Property(x => x.Revision).IsConcurrencyToken();
        });
        model.Entity<McpToolSnapshotRow>(e =>
        {
            e.ToTable("mcp_tool_snapshots");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.ConnectorId).HasMaxLength(64).IsRequired();
            e.Property(x => x.SchemaDigest).HasMaxLength(128).IsRequired();
            e.Property(x => x.Status).HasMaxLength(24).IsRequired();
            e.Property(x => x.ToolsJson).HasColumnType("jsonb");
            e.Property(x => x.UiResourcesJson).HasColumnType("jsonb");
            e.HasIndex(x => new { x.ConnectorId, x.CreatedAt });
        });
        model.Entity<MarketplaceSourceRow>(e =>
        {
            e.ToTable("marketplace_sources");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(64);
            e.Property(x => x.DisplayName).HasMaxLength(128).IsRequired();
            e.Property(x => x.SourceType).HasMaxLength(32).IsRequired();
            e.Property(x => x.Location).HasMaxLength(2048);
            e.Property(x => x.PublicKeysJson).HasColumnType("jsonb");
            e.Property(x => x.DefaultTrustLevel).HasMaxLength(40).IsRequired();
            e.Property(x => x.Revision).IsConcurrencyToken();
        });
        model.Entity<MarketplacePackageRow>(e =>
        {
            e.ToTable("marketplace_packages");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(80);
            e.Property(x => x.SourceId).HasMaxLength(64).IsRequired();
            e.Property(x => x.OwnerTenantId).HasMaxLength(36);
            e.Property(x => x.PrimaryKind).HasMaxLength(24).IsRequired();
            e.Property(x => x.OriginBadge).HasMaxLength(24).IsRequired();
            e.Property(x => x.DisplayName).HasMaxLength(128).IsRequired();
            e.Property(x => x.BrandColor).HasMaxLength(16).IsRequired();
            e.Property(x => x.Category).HasMaxLength(48).IsRequired().HasDefaultValue("docs-files");
            e.Property(x => x.TagsJson).HasColumnType("jsonb").IsRequired().HasDefaultValue("[]");
            e.Property(x => x.Publisher).HasMaxLength(64).IsRequired().HasDefaultValue("企业自建");
            e.Property(x => x.ConnectorId).HasMaxLength(64);
            e.Property(x => x.LatestVersion).HasMaxLength(40).IsRequired();
            e.Property(x => x.Status).HasMaxLength(24).IsRequired();
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasIndex(x => new { x.PrimaryKind, x.Status });
        });
        model.Entity<MarketplaceReleaseRow>(e =>
        {
            e.ToTable("marketplace_releases");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.PackageId).HasMaxLength(80).IsRequired();
            e.Property(x => x.Version).HasMaxLength(40).IsRequired();
            e.Property(x => x.ArtifactDigest).HasMaxLength(128).IsRequired();
            e.Property(x => x.TrustLevel).HasMaxLength(40).IsRequired();
            e.Property(x => x.SurfacesJson).HasColumnType("jsonb");
            e.Property(x => x.ScanReportJson).HasColumnType("jsonb");
            e.Property(x => x.FilesJson).HasColumnType("jsonb");
            e.HasIndex(x => new { x.PackageId, x.Version }).IsUnique();
        });
        model.Entity<TenantPluginPolicyRow>(e =>
        {
            e.ToTable("tenant_plugin_policies");
            e.HasAnnotation("Kun:CrossTenantManagement", true);
            e.HasKey(x => new { x.TenantId, x.PackageId });
            e.Property(x => x.TenantId).HasMaxLength(36);
            e.Property(x => x.PackageId).HasMaxLength(80);
            e.Property(x => x.DeliveryMode).HasMaxLength(32).IsRequired();
            e.Property(x => x.PinnedVersion).HasMaxLength(40);
            e.Property(x => x.ScopeMode).HasMaxLength(24).IsRequired();
            e.Property(x => x.AllowedOrgIdsJson).HasColumnType("jsonb");
            e.Property(x => x.AllowedRoleIdsJson).HasColumnType("jsonb");
            e.Property(x => x.Revision).IsConcurrencyToken();
        });
        model.Entity<MarketplaceSubmissionRow>(e =>
        {
            e.ToTable("marketplace_submissions");
            e.HasAnnotation("Kun:CrossTenantManagement", true);
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.TenantId).HasMaxLength(36);
            e.Property(x => x.PackageId).HasMaxLength(80).IsRequired();
            e.Property(x => x.DisplayName).HasMaxLength(128).IsRequired();
            e.Property(x => x.Version).HasMaxLength(40).IsRequired();
            e.Property(x => x.PrimaryKind).HasMaxLength(24).IsRequired();
            e.Property(x => x.OriginBadge).HasMaxLength(24).IsRequired();
            e.Property(x => x.TargetScope).HasMaxLength(32).IsRequired();
            e.Property(x => x.BrandColor).HasMaxLength(16).IsRequired();
            e.Property(x => x.Category).HasMaxLength(48).IsRequired().HasDefaultValue("docs-files");
            e.Property(x => x.TagsJson).HasColumnType("jsonb").IsRequired().HasDefaultValue("[]");
            e.Property(x => x.ConnectorId).HasMaxLength(64);
            e.Property(x => x.FilesJson).HasColumnType("jsonb");
            e.Property(x => x.SurfacesJson).HasColumnType("jsonb");
            e.Property(x => x.ScanReportJson).HasColumnType("jsonb");
            e.Property(x => x.ArtifactDigest).HasMaxLength(128).IsRequired();
            e.Property(x => x.Status).HasMaxLength(24).IsRequired();
            e.HasIndex(x => new { x.Status, x.CreatedAt });
        });
        model.Entity<MemberPluginInstallationRow>(e =>
        {
            e.ToTable("member_plugin_installations");
            e.HasAnnotation("Kun:CrossTenantManagement", true);
            e.HasKey(x => new { x.TenantId, x.MembershipId, x.PackageId });
            e.Property(x => x.TenantId).HasMaxLength(36);
            e.Property(x => x.PackageId).HasMaxLength(80);
            e.Property(x => x.InstalledVersion).HasMaxLength(40).IsRequired();
        });
        model.Entity<WeaverConnectorConfigRow>(e =>
        {
            e.ToTable("weaver_connector_configs");
            e.HasAnnotation("Kun:CrossTenantManagement", true);
            e.HasKey(x => x.TenantId);
            e.Property(x => x.TenantId).HasMaxLength(36);
            e.Property(x => x.DisplayName).HasMaxLength(64).IsRequired();
            e.Property(x => x.BaseUrl).HasMaxLength(2048).IsRequired();
            e.Property(x => x.AllowedInternalIpsJson).HasColumnType("jsonb").IsRequired().HasDefaultValue("[]");
            e.Property(x => x.SyncAppId).HasMaxLength(128);
            e.Property(x => x.SubcompanyPath).HasMaxLength(256).IsRequired();
            e.Property(x => x.DepartmentPath).HasMaxLength(256).IsRequired();
            e.Property(x => x.JobTitlePath).HasMaxLength(256).IsRequired();
            e.Property(x => x.UserPath).HasMaxLength(256).IsRequired();
            e.Property(x => x.AccountMatchRule).HasMaxLength(24).IsRequired();
            e.Property(x => x.LastSyncStatus).HasMaxLength(24).IsRequired();
            e.Property(x => x.LastSyncSummaryJson).HasColumnType("jsonb").IsRequired().HasDefaultValue("{}");
            e.Property(x => x.SsoMode).HasMaxLength(24).IsRequired();
            e.Property(x => x.SsoClientId).HasMaxLength(256);
            e.Property(x => x.AuthorizePath).HasMaxLength(512).IsRequired();
            e.Property(x => x.TokenPath).HasMaxLength(512).IsRequired();
            e.Property(x => x.ProfilePath).HasMaxLength(512).IsRequired();
            e.Property(x => x.SubjectField).HasMaxLength(64).IsRequired();
            e.Property(x => x.Revision).IsConcurrencyToken();
        });
        model.Entity<OrgExternalMappingRow>(e =>
        {
            e.ToTable("org_external_mappings");
            e.HasAnnotation("Kun:CrossTenantManagement", true);
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.TenantId).HasMaxLength(36).IsRequired();
            e.Property(x => x.ConnectorId).HasMaxLength(64).IsRequired();
            e.Property(x => x.EntityType).HasMaxLength(24).IsRequired();
            e.Property(x => x.ExternalId).HasMaxLength(128).IsRequired();
            e.Property(x => x.ExternalCode).HasMaxLength(128);
            e.HasIndex(x => new { x.TenantId, x.ConnectorId, x.EntityType, x.ExternalId }).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.ConnectorId, x.EntityType, x.LocalId });
        });
    }
}
