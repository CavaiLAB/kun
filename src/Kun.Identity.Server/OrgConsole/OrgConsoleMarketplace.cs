using System.Text.Json;
using System.Text.RegularExpressions;
using Kun.Errors;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

internal sealed record MarketplaceSourceView(
    string Id,
    string DisplayName,
    string SourceType,
    string? Location,
    string DefaultTrustLevel,
    bool Enabled,
    IReadOnlyList<string> PublicKeys,
    long Revision,
    DateTimeOffset UpdatedAt);

internal sealed record MarketplaceSourceInput(
    string? Id,
    string? DisplayName,
    string? SourceType,
    string? Location,
    string? DefaultTrustLevel,
    bool Enabled = true,
    IReadOnlyList<string>? PublicKeys = null,
    long ExpectedRevision = 0);

internal sealed record TenantPluginPolicyView(
    string TenantId,
    string PackageId,
    bool Enabled,
    string DeliveryMode,
    string? PinnedVersion,
    string ScopeMode,
    IReadOnlyList<Guid> AllowedOrgIds,
    bool IncludeSubOrgs,
    IReadOnlyList<Guid> AllowedRoleIds,
    long Revision,
    DateTimeOffset? UpdatedAt);

internal sealed record TenantPluginPolicyInput(
    bool Enabled,
    string? DeliveryMode = "catalog_optional",
    string? PinnedVersion = null,
    string? ScopeMode = "all_members",
    IReadOnlyList<Guid>? AllowedOrgIds = null,
    bool IncludeSubOrgs = true,
    IReadOnlyList<Guid>? AllowedRoleIds = null,
    long ExpectedRevision = 0);

internal sealed record MarketplaceReleaseView(
    Guid Id,
    string PackageId,
    string Version,
    string ArtifactDigest,
    string TrustLevel,
    MarketplacePackageSurfacesView Surfaces,
    MarketplaceScanReportView? ScanReport,
    DateTimeOffset CreatedAt,
    string CreatedBy);

internal sealed record MarketplacePackageView(
    string Id,
    string SourceId,
    string? OwnerTenantId,
    string PrimaryKind,
    string OriginBadge,
    string DisplayName,
    string Summary,
    string Description,
    string BrandColor,
    string? ConnectorId,
    bool IsBuiltin,
    bool Verified,
    string LatestVersion,
    string Status,
    string ArtifactDigest,
    string TrustLevel,
    MarketplacePackageSurfacesView Surfaces,
    IReadOnlyList<string> Versions,
    TenantPluginPolicyView? TenantPolicy,
    long Revision,
    DateTimeOffset UpdatedAt,
    string Category = "docs-files",
    IReadOnlyList<string>? Tags = null,
    string Publisher = "企业自建");

internal sealed record MarketplacePackageDetailView(
    MarketplacePackageView Package,
    IReadOnlyList<MarketplaceReleaseView> Releases,
    IReadOnlyList<MarketplaceImportFile> LatestFiles);

internal sealed record MarketplaceScanInput(
    string? ExpectedId,
    string? OriginBadge,
    IReadOnlyList<MarketplaceImportFile>? Files);

internal sealed record MarketplaceImportInput(
    string? Id,
    string? SourceId,
    string? PrimaryKind,
    string? OriginBadge,
    string? DisplayName,
    string? Summary,
    string? Description,
    string? BrandColor,
    string? ConnectorId,
    string? Version,
    bool Verified = true,
    bool AutoEnableForTenant = false,
    IReadOnlyList<MarketplaceImportFile>? Files = null,
    string? Category = null,
    IReadOnlyList<string>? Tags = null,
    string? Publisher = null,
    string? ConnectorAuthMode = null,
    string? ConnectorSecret = null,
    IReadOnlyList<string>? AllowedInternalIps = null,
    string? DeliveryMode = null,
    string? ScopeMode = null,
    IReadOnlyList<Guid>? AllowedOrgIds = null,
    bool IncludeSubOrgs = true,
    IReadOnlyList<Guid>? AllowedRoleIds = null);

internal sealed record MarketplacePackageUpdateInput(
    string? DisplayName,
    string? Summary,
    string? Description,
    string? BrandColor,
    string? Status,
    bool? Verified,
    long ExpectedRevision,
    string? Category = null,
    IReadOnlyList<string>? Tags = null,
    string? Publisher = null);

internal sealed record MarketplaceSubmissionInput(
    string? PackageId,
    string? DisplayName,
    string? Version,
    string? PrimaryKind,
    string? OriginBadge,
    string? TargetScope,
    string? Summary,
    string? BrandColor,
    string? ConnectorId,
    IReadOnlyList<MarketplaceImportFile>? Files,
    string? Category = null,
    IReadOnlyList<string>? Tags = null);

internal sealed record MarketplaceSubmissionReviewInput(
    string? ReviewNote = null);

internal sealed record MarketplaceSubmissionView(
    Guid Id,
    string? TenantId,
    Guid? SubmitterPersonId,
    string SubmitterName,
    string PackageId,
    string DisplayName,
    string Version,
    string PrimaryKind,
    string OriginBadge,
    string TargetScope,
    string Summary,
    string BrandColor,
    string? ConnectorId,
    string ArtifactDigest,
    MarketplacePackageSurfacesView Surfaces,
    MarketplaceScanReportView? ScanReport,
    string Status,
    string? ReviewedBy,
    DateTimeOffset? ReviewedAt,
    string? ReviewNote,
    DateTimeOffset CreatedAt,
    string Category = "docs-files",
    IReadOnlyList<string>? Tags = null);

internal sealed record MarketplaceOverviewView(
    IReadOnlyList<MarketplacePackageView> Packages,
    IReadOnlyList<MarketplaceSubmissionView> Submissions,
    IReadOnlyList<MarketplaceSourceView> Sources);

internal sealed record WorkspaceManifestItemView(
    string PackageId,
    string DisplayName,
    string Summary,
    string PrimaryKind,
    string OriginBadge,
    string BrandColor,
    bool IsBuiltin,
    bool Verified,
    string Version,
    string ArtifactDigest,
    string DeliveryMode,
    bool Installed,
    bool Mandatory,
    bool PinnedToSidebar,
    string? ConnectorId,
    string? ConnectionStatus,
    MarketplacePackageSurfacesView Surfaces,
    string Category = "docs-files",
    IReadOnlyList<string>? Tags = null,
    string Publisher = "企业自建");

internal sealed record WorkspaceMcpRuntimeItemView(
    string ConnectorId,
    string DisplayName,
    string AuthMode,
    string ConnectionStatus,
    string BrokerEndpoint,
    string? ApprovedSchemaDigest,
    McpAppsPolicyView McpAppsPolicy,
    IReadOnlyList<McpToolPolicyView> EnabledTools,
    IReadOnlyList<McpUiResourceView> UiResources);

internal sealed record WorkspaceMarketplaceManifestView(
    Guid TenantId,
    Guid MembershipId,
    IReadOnlyList<WorkspaceManifestItemView> Installed,
    IReadOnlyList<WorkspaceManifestItemView> Catalog,
    IReadOnlyList<WorkspaceMcpRuntimeItemView> McpRuntime);

internal sealed record MemberPluginInstallInput(
    string? Version = null,
    bool PinnedToSidebar = false);

internal sealed partial class OrgConsoleService
{
    private static readonly Regex PackageSlugRegex = new(
        @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex HexColorRegex = new(
        @"\A#[0-9A-Fa-f]{6}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex SemVerCheckRegex = new(
        @"\A\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal async Task EnsureMarketplaceSeededInDbAsync(IdentityDbContext db, CancellationToken ct)
    {
        if (await db.Set<MarketplaceSourceRow>().AnyAsync(ct).ConfigureAwait(false))
            return;

        var now = context.Now;
        MarketplaceSourceRow[] defaultSources =
        [
            new()
            {
                Id = "official",
                DisplayName = "DSH Market 精选源",
                SourceType = "official",
                Location = "https://market.dsh.internal/official",
                DefaultTrustLevel = "verified_official",
                Enabled = true,
                PublicKeysJson = "[\"ed25519:qian-official-root-2026\"]",
                Revision = 1,
                UpdatedAt = now
            },
            new()
            {
                Id = "enterprise-private",
                DisplayName = "企业私有制品库",
                SourceType = "enterprise",
                Location = "oci://harbor.enterprise.internal/plugins",
                DefaultTrustLevel = "verified_enterprise",
                Enabled = true,
                PublicKeysJson = "[\"ed25519:enterprise-signing-2026\"]",
                Revision = 1,
                UpdatedAt = now
            },
            new()
            {
                Id = "community-curated",
                DisplayName = "受控社区精选源",
                SourceType = "community",
                Location = "https://registry.qian.internal/community-curated",
                DefaultTrustLevel = "sandbox_declarative",
                Enabled = true,
                PublicKeysJson = "[]",
                Revision = 1,
                UpdatedAt = now
            }
        ];
        db.AddRange(defaultSources);

        (string Id, string SourceId, string Kind, string Origin, string Name, string Summary, string Color, string Category, string[] Tags, string Publisher, bool IsBuiltin, MarketplacePackageSurfacesView Surfaces)[] seeds =
        [
            ("pending-confirmations", "official", "app", "official", "待确认事项",
                "内置确认队列宿主应用，统一承接人工审批与高风险工具调用确认。", "#D97706",
                "workorders-tasks", ["工单和任务", "自动化与工作流", "运营"], "匠心内置", true,
                new([], [], ["pending-confirmations"], ["ui:workbench"], [], false)),
            ("model-services-builtin", "official", "app", "official", "模型服务路由",
                "内置多供应商模型路由与工作区默认推理模型配置面板。", "#2563EB",
                "ai-agents", ["AI 模型与智能体", "IT 与安全"], "匠心内置", true,
                new([], [], ["model-services"], ["ui:workbench"], [], false)),
            ("enterprise-workbench", "enterprise-private", "app", "enterprise", "设备台账",
                "产线设备台账、点检工单与嵌入式交互卡片应用。", "#0D9488",
                "manufacturing", ["工单和任务", "工程", "制造业"], "企业自建", false,
                new(["equipment-inspect"], [], ["equipment-ledger"], ["ui:workbench"], [], false)),
            ("dev-tasks", "enterprise-private", "connector", "enterprise", "开发任务",
                "研发缺陷流转、迭代看板连接器与需求拆解技能组合包。", "#4F46E5",
                "code-dev", ["代码", "工单和任务", "工程", "软件与 SaaS"], "企业自建", false,
                new(["issue-triage"], ["dev-tracker"], [], ["mcp:outbound"], ["tracker.example.internal"], false)),
            ("doc-processing", "official", "skill", "official", "文档处理",
                "企业技术规范、工艺规程结构化撰写与合规审校技能包。", "#1664FF",
                "docs-files", ["文件和文档", "参考文档", "产品", "质量"], "DSH Market", false,
                new(["spec-doc-writer", "sop-formatter"], [], [], [], [], false)),
            ("table-analytics", "official", "skill", "official", "表格分析",
                "生产良率报表透视、指标异常归因与自动化图表摘要技能。", "#059669",
                "data-sheets", ["数据库", "数据", "制造业", "运营"], "DSH Market", false,
                new(["sheet-insights", "kpi-anomaly-check"], [], [], [], [], false))
        ];

        foreach (var seed in seeds)
        {
            var pkg = new MarketplacePackageRow
            {
                Id = seed.Id,
                SourceId = seed.SourceId,
                PrimaryKind = seed.Kind,
                OriginBadge = seed.Origin,
                DisplayName = seed.Name,
                Summary = seed.Summary,
                Description = seed.Summary,
                BrandColor = seed.Color,
                Category = seed.Category,
                TagsJson = JsonSerializer.Serialize(seed.Tags, Json),
                Publisher = seed.Publisher,
                IsBuiltin = seed.IsBuiltin,
                Verified = true,
                LatestVersion = "1.0.0",
                Status = "listed",
                Revision = 1,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Add(pkg);

            var digest = "sha256:" + Hash($"builtin:{seed.Id}:1.0.0");
            db.Add(new MarketplaceReleaseRow
            {
                Id = Guid.CreateVersion7(),
                PackageId = seed.Id,
                Version = "1.0.0",
                ArtifactDigest = digest,
                TrustLevel = seed.Origin == "official" ? "verified_official" : "verified_enterprise",
                SurfacesJson = JsonSerializer.Serialize(seed.Surfaces, Json),
                ScanReportJson = "{}",
                FilesJson = "[]",
                CreatedBy = "system",
                CreatedAt = now
            });
        }
    }

    private async Task EnsureMarketplaceReadyAsync(CancellationToken ct)
    {
        var (hasSources, needsSeedBackfill) = await ReadAsync(null, async db =>
        {
            var any = await db.Set<MarketplaceSourceRow>().AnyAsync(ct).ConfigureAwait(false);
            if (!any) return (false, false);
            var oldOfficial = await db.Set<MarketplaceSourceRow>()
                .AnyAsync(s => s.Id == "official" && s.DisplayName == "官方签名市场", ct).ConfigureAwait(false);
            var untaggedSeed = await db.Set<MarketplacePackageRow>()
                .AnyAsync(p => p.Id == "doc-processing" && p.TagsJson == "[]", ct).ConfigureAwait(false);
            return (true, oldOfficial || untaggedSeed);
        }, ct).ConfigureAwait(false);

        if (!hasSources)
        {
            await WriteAsync(null, async db =>
            {
                await EnsureMarketplaceSeededInDbAsync(db, ct).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
        }
        else if (needsSeedBackfill)
        {
            await WriteAsync(null, async db =>
            {
                var officialSrc = await db.Set<MarketplaceSourceRow>().SingleOrDefaultAsync(s => s.Id == "official", ct).ConfigureAwait(false);
                if (officialSrc is { DisplayName: "官方签名市场" })
                {
                    officialSrc.DisplayName = "DSH Market 精选源";
                }
                var seedDefaults = new Dictionary<string, (string Category, string[] Tags, string Publisher)>(StringComparer.Ordinal)
                {
                    ["pending-confirmations"] = ("workorders-tasks", ["工单和任务", "自动化与工作流", "运营"], "匠心内置"),
                    ["model-services-builtin"] = ("ai-agents", ["AI 模型与智能体", "IT 与安全"], "匠心内置"),
                    ["enterprise-workbench"] = ("manufacturing", ["工单和任务", "工程", "制造业"], "企业自建"),
                    ["dev-tasks"] = ("code-dev", ["代码", "工单和任务", "工程", "软件与 SaaS"], "企业自建"),
                    ["doc-processing"] = ("docs-files", ["文件和文档", "参考文档", "产品", "质量"], "DSH Market"),
                    ["table-analytics"] = ("data-sheets", ["数据库", "数据", "制造业", "运营"], "DSH Market")
                };
                var existingPkgs = await db.Set<MarketplacePackageRow>()
                    .Where(p => seedDefaults.Keys.Contains(p.Id))
                    .ToListAsync(ct).ConfigureAwait(false);
                foreach (var pkg in existingPkgs)
                {
                    if (pkg.TagsJson == "[]" && seedDefaults.TryGetValue(pkg.Id, out var def))
                    {
                        pkg.Category = def.Category;
                        pkg.TagsJson = JsonSerializer.Serialize(def.Tags, Json);
                        pkg.Publisher = def.Publisher;
                    }
                }
                return true;
            }, ct).ConfigureAwait(false);
        }
    }

    internal async Task<MarketplaceOverviewView> MarketplaceOverviewAsync(Guid? callerTenant, Guid? filterTenant, CancellationToken ct)
    {
        await EnsureMarketplaceReadyAsync(ct).ConfigureAwait(false);
        var effectiveTenant = callerTenant ?? filterTenant;
        var tenantKey = effectiveTenant?.ToString("D");

        return await ReadAsync(null, async db =>
        {
            var sources = await db.Set<MarketplaceSourceRow>().AsNoTracking()
                .OrderBy(x => x.Id)
                .ToListAsync(ct).ConfigureAwait(false);

            var packages = await db.Set<MarketplacePackageRow>().AsNoTracking()
                .Where(x => x.OwnerTenantId == null || x.OwnerTenantId == tenantKey || callerTenant == null)
                .OrderByDescending(x => x.IsBuiltin)
                .ThenBy(x => x.Id)
                .ToListAsync(ct).ConfigureAwait(false);

            var releases = await db.Set<MarketplaceReleaseRow>().AsNoTracking()
                .OrderByDescending(x => x.CreatedAt)
                .ToListAsync(ct).ConfigureAwait(false);

            var policies = tenantKey is null
                ? []
                : await db.Set<TenantPluginPolicyRow>().AsNoTracking()
                    .Where(x => x.TenantId == tenantKey)
                    .ToListAsync(ct).ConfigureAwait(false);

            var submissionsQuery = db.Set<MarketplaceSubmissionRow>().AsNoTracking();
            if (callerTenant is { } ctId)
            {
                var ctKey = ctId.ToString("D");
                submissionsQuery = submissionsQuery.Where(x => x.TenantId == ctKey);
            }
            else if (tenantKey is not null)
            {
                submissionsQuery = submissionsQuery.Where(x => x.TenantId == tenantKey);
            }

            var submissions = await submissionsQuery
                .OrderBy(x => x.Status == "pending_review" ? 0 : 1)
                .ThenByDescending(x => x.CreatedAt)
                .Take(200)
                .ToListAsync(ct).ConfigureAwait(false);

            var releasesByPkg = releases.GroupBy(r => r.PackageId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var policyByPkg = policies.ToDictionary(p => p.PackageId, StringComparer.Ordinal);

            var packageViews = packages.Select(pkg =>
                BuildPackageView(pkg, releasesByPkg.GetValueOrDefault(pkg.Id), policyByPkg.GetValueOrDefault(pkg.Id), tenantKey))
                .ToList();

            var submissionViews = submissions.Select(BuildSubmissionView).ToList();
            var sourceViews = sources.Select(BuildSourceView).ToList();

            return new MarketplaceOverviewView(packageViews, submissionViews, sourceViews);
        }, ct).ConfigureAwait(false);
    }

    internal async Task<MarketplacePackageDetailView> MarketplacePackageDetailAsync(Guid? callerTenant, string packageId, CancellationToken ct)
    {
        if (!IsValidPackageSlug(packageId)) throw Missing();
        await EnsureMarketplaceReadyAsync(ct).ConfigureAwait(false);
        var tenantKey = callerTenant?.ToString("D");

        return await ReadAsync(null, async db =>
        {
            var pkg = await db.Set<MarketplacePackageRow>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == packageId, ct).ConfigureAwait(false) ?? throw Missing();
            if (callerTenant is not null && pkg.OwnerTenantId is not null && pkg.OwnerTenantId != tenantKey)
                throw Missing();

            var releases = await db.Set<MarketplaceReleaseRow>().AsNoTracking()
                .Where(x => x.PackageId == packageId)
                .OrderByDescending(x => x.CreatedAt)
                .ToListAsync(ct).ConfigureAwait(false);

            var policy = tenantKey is null
                ? null
                : await db.Set<TenantPluginPolicyRow>().AsNoTracking()
                    .SingleOrDefaultAsync(x => x.TenantId == tenantKey && x.PackageId == packageId, ct).ConfigureAwait(false);

            var latest = releases.FirstOrDefault(r => r.Version == pkg.LatestVersion) ?? releases.FirstOrDefault();
            var latestFiles = ParseFiles(latest?.FilesJson);
            var releaseViews = releases.Select(r => new MarketplaceReleaseView(
                r.Id,
                r.PackageId,
                r.Version,
                r.ArtifactDigest,
                r.TrustLevel,
                ParseSurfaces(r.SurfacesJson),
                ParseScanReport(r.ScanReportJson),
                r.CreatedAt,
                r.CreatedBy)).ToList();

            return new MarketplacePackageDetailView(
                BuildPackageView(pkg, releases, policy, tenantKey),
                releaseViews,
                latestFiles);
        }, ct).ConfigureAwait(false);
    }

    internal static MarketplaceScanReportView ScanMarketplacePackage(MarketplaceScanInput input)
    {
        var origin = NormalizeOriginBadge(input.OriginBadge);
        string? expectedId = null;
        if (!string.IsNullOrWhiteSpace(input.ExpectedId))
        {
            var trimmed = input.ExpectedId.Trim().ToLowerInvariant();
            if (!IsValidPackageSlug(trimmed)) throw Invalid();
            expectedId = trimmed;
        }
        return MarketplaceSecurityScanner.ScanPackage(input.Files, expectedId, origin);
    }

    internal async Task<MarketplacePackageView> ImportMarketplacePackageAsync(
        Guid? callerTenant, string actor, MarketplaceImportInput input, CancellationToken ct)
    {
        await EnsureMarketplaceReadyAsync(ct).ConfigureAwait(false);
        var origin = NormalizeOriginBadge(input.OriginBadge);
        if (callerTenant is not null && origin == "official")
            throw IdentityAccountContext.Error(PlatformErrors.AuthzDenied);

        var requestedId = string.IsNullOrWhiteSpace(input.Id) ? null : input.Id.Trim().ToLowerInvariant();
        if (requestedId is not null && !IsValidPackageSlug(requestedId)) throw Invalid();

        var report = MarketplaceSecurityScanner.ScanPackage(input.Files, requestedId, origin, ConnectorReg.AllowLoopbackHttp);
        if (!report.Passed)
        {
            throw new ErrorException(new Error(PlatformErrors.InputInvalid) { Pointer = "#/files" });
        }

        var id = requestedId ?? report.DetectedId ?? throw Invalid();
        if (!IsValidPackageSlug(id)) throw Invalid();

        var version = string.IsNullOrWhiteSpace(input.Version) ? (report.DetectedVersion ?? "1.0.0") : input.Version.Trim();
        if (!SemVerCheckRegex.IsMatch(version)) throw Invalid();

        var kind = NormalizePrimaryKind(input.PrimaryKind, report.Surfaces);
        var displayName = !string.IsNullOrWhiteSpace(input.DisplayName)
            ? Required(input.DisplayName, 128)
            : Required(report.DetectedName ?? id, 128);
        var summary = !string.IsNullOrWhiteSpace(input.Summary)
            ? Required(input.Summary, 500)
            : Required(report.DetectedDescription ?? displayName, 500);
        var description = string.IsNullOrWhiteSpace(input.Description) ? summary : Required(input.Description, 4000);
        var brandColor = NormalizeBrandColor(input.BrandColor, origin);
        var (inferredCategory, inferredTags, inferredPublisher) = InferPackageCategoryAndTags(id, displayName, summary, origin, kind, input.Files);
        var category = NormalizeCategorySlug(input.Category, inferredCategory);
        var tags = NormalizePluginTags(input.Tags, inferredTags);
        var publisher = !string.IsNullOrWhiteSpace(input.Publisher) ? Required(input.Publisher, 64) : inferredPublisher;

        var connectorId = string.IsNullOrWhiteSpace(input.ConnectorId) ? null : input.ConnectorId.Trim();
        if (connectorId is not null && !ConnectorRegistry.IsValidId(connectorId)) throw Invalid();

        // 若导入的插件包内携带 .mcp.json / mcp.json / mcp_config.json 且未手填 ConnectorId，自动登记并绑定对应的 MCP 连接器（含 OAuth 动态注册）。
        var mcpConfigFile = (input.Files ?? []).FirstOrDefault(f => f.Path is ".mcp.json" or "mcp.json" or "mcp_config.json");
        if (connectorId is null && mcpConfigFile is not null && !string.IsNullOrWhiteSpace(mcpConfigFile.Content))
        {
            await EnsureManagedConnectorsLoadedAsync(ct).ConfigureAwait(false);
            var candidateConnId = ConnectorRegistry.IsValidId(id) ? id : null;
            McpManagedConnectorRow? existingConnRow = null;
            if (candidateConnId is not null)
            {
                existingConnRow = await ReadAsync(null, db =>
                    db.Set<McpManagedConnectorRow>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == candidateConnId, ct), ct).ConfigureAwait(false);
                if (existingConnRow is not null && callerTenant is { } ctGuid && existingConnRow.OwnerTenantId != ctGuid.ToString("D"))
                {
                    candidateConnId = McpConfigParser.NormalizeConnectorId($"{id}-{ctGuid.ToString("N")[..6]}");
                    existingConnRow = null;
                }
                else if (ConnectorReg.IsSeed(candidateConnId))
                {
                    candidateConnId = McpConfigParser.NormalizeConnectorId($"{id}-pkg");
                }
            }

            var autoConn = await SaveMcpServiceAsync(
                callerTenant,
                actor,
                existingConnRow?.Id,
                new McpServiceInput(
                    Id: existingConnRow?.Id ?? candidateConnId,
                    DisplayName: displayName,
                    Summary: summary,
                    Origin: origin,
                    ResourceUrl: null,
                    AuthMode: string.IsNullOrWhiteSpace(input.ConnectorAuthMode) ? "auto" : input.ConnectorAuthMode,
                    CredentialHeader: null,
                    CredentialPrefix: null,
                    Secret: input.ConnectorSecret,
                    OAuthIssuer: null,
                    OAuthClientId: null,
                    OAuthTokenEndpointAuthMethod: null,
                    OAuthScopes: null,
                    AllowedInternalIps: input.AllowedInternalIps,
                    DeclaredTools: null,
                    SyncToMarketplace: false,
                    ExpectedRevision: existingConnRow?.Revision ?? 0,
                    McpServersJson: mcpConfigFile.Content,
                    AutoEnableForTenant: input.AutoEnableForTenant),
                ct).ConfigureAwait(false);
            connectorId = autoConn.Id;
        }

        var sourceId = string.IsNullOrWhiteSpace(input.SourceId)
            ? (origin == "official" ? "official" : (origin == "community" ? "community-curated" : "enterprise-private"))
            : Required(input.SourceId, 64);

        var tenantKey = callerTenant?.ToString("D");
        var deliveryMode = (input.DeliveryMode ?? "catalog_optional").Trim().ToLowerInvariant();
        if (deliveryMode is not ("mandatory_push" or "catalog_optional")) deliveryMode = "catalog_optional";
        var scopeMode = (input.ScopeMode ?? "all_members").Trim().ToLowerInvariant();
        if (scopeMode is not ("all_members" or "scoped")) scopeMode = "all_members";
        var allowedOrgs = (input.AllowedOrgIds ?? []).Where(oid => oid != Guid.Empty).Distinct().ToArray();
        var allowedRoles = (input.AllowedRoleIds ?? []).Where(rid => rid != Guid.Empty).Distinct().ToArray();
        if (scopeMode == "scoped" && allowedOrgs.Length == 0 && allowedRoles.Length == 0)
            scopeMode = "all_members";

        await WriteAsync(null, async db =>
        {
            var source = await db.Set<MarketplaceSourceRow>().SingleOrDefaultAsync(x => x.Id == sourceId, ct).ConfigureAwait(false)
                ?? throw Invalid();
            if (!source.Enabled) throw Conflict();

            var pkg = await db.Set<MarketplacePackageRow>().SingleOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
            if (pkg is not null)
            {
                if (pkg.IsBuiltin) throw Conflict();
                if (callerTenant is not null && pkg.OwnerTenantId != tenantKey)
                    throw IdentityAccountContext.Error(PlatformErrors.AuthzDenied);
                if (await db.Set<MarketplaceReleaseRow>().AnyAsync(r => r.PackageId == id && r.Version == version, ct).ConfigureAwait(false))
                    throw Conflict();
            }
            else
            {
                pkg = new MarketplacePackageRow
                {
                    Id = id,
                    SourceId = sourceId,
                    OwnerTenantId = tenantKey,
                    CreatedAt = context.Now
                };
                db.Add(pkg);
            }

            pkg.SourceId = sourceId;
            pkg.PrimaryKind = kind;
            pkg.OriginBadge = origin;
            pkg.DisplayName = displayName;
            pkg.Summary = summary;
            pkg.Description = description;
            pkg.BrandColor = brandColor;
            pkg.Category = category;
            pkg.TagsJson = JsonSerializer.Serialize(tags, Json);
            pkg.Publisher = publisher;
            pkg.ConnectorId = connectorId;
            pkg.Verified = origin == "community" ? false : input.Verified;
            pkg.LatestVersion = version;
            pkg.Status = "listed";
            pkg.Revision += 1;
            pkg.UpdatedAt = context.Now;

            var release = new MarketplaceReleaseRow
            {
                Id = Guid.CreateVersion7(),
                PackageId = id,
                Version = version,
                ArtifactDigest = report.ArtifactDigest,
                TrustLevel = source.DefaultTrustLevel,
                SurfacesJson = JsonSerializer.Serialize(report.Surfaces, Json),
                ScanReportJson = JsonSerializer.Serialize(report, Json),
                FilesJson = JsonSerializer.Serialize(input.Files ?? [], Json),
                CreatedBy = actor,
                CreatedAt = context.Now
            };
            db.Add(release);

            if (input.AutoEnableForTenant && tenantKey is not null)
            {
                var policy = await db.Set<TenantPluginPolicyRow>()
                    .SingleOrDefaultAsync(x => x.TenantId == tenantKey && x.PackageId == id, ct).ConfigureAwait(false);
                if (policy is null)
                {
                    db.Add(new TenantPluginPolicyRow
                    {
                        TenantId = tenantKey,
                        PackageId = id,
                        Enabled = true,
                        DeliveryMode = deliveryMode,
                        ScopeMode = scopeMode,
                        AllowedOrgIdsJson = JsonSerializer.Serialize(allowedOrgs, Json),
                        IncludeSubOrgs = input.IncludeSubOrgs,
                        AllowedRoleIdsJson = JsonSerializer.Serialize(allowedRoles, Json),
                        Revision = 1,
                        UpdatedAt = context.Now
                    });
                }
                else
                {
                    policy.Enabled = true;
                    policy.DeliveryMode = deliveryMode;
                    policy.ScopeMode = scopeMode;
                    policy.AllowedOrgIdsJson = JsonSerializer.Serialize(allowedOrgs, Json);
                    policy.IncludeSubOrgs = input.IncludeSubOrgs;
                    policy.AllowedRoleIdsJson = JsonSerializer.Serialize(allowedRoles, Json);
                    policy.Revision += 1;
                    policy.UpdatedAt = context.Now;
                }
            }

            var audit = await AuditAsync(db, tenantKey, actor, "security", "marketplace.import",
                $"导入并发布市场插件：{displayName} ({id}@{version})", release.Id, ct).ConfigureAwait(false);
            Notify(db, audit, "security", "插件已通过安全门禁并上架",
                $"插件「{displayName} ({version})」已完成 5 道静态安全核验并锁定摘要。", "plugins");
            return true;
        }, ct, actor: actor).ConfigureAwait(false);

        var overview = await MarketplaceOverviewAsync(callerTenant, callerTenant, ct).ConfigureAwait(false);
        return overview.Packages.Single(x => x.Id == id);
    }

    internal async Task<MarketplacePackageView> UpdateMarketplacePackageAsync(
        Guid? callerTenant, string actor, string packageId, MarketplacePackageUpdateInput input, CancellationToken ct)
    {
        if (!IsValidPackageSlug(packageId)) throw Missing();
        var tenantKey = callerTenant?.ToString("D");

        await WriteAsync(null, async db =>
        {
            var pkg = await db.Set<MarketplacePackageRow>().SingleOrDefaultAsync(x => x.Id == packageId, ct).ConfigureAwait(false)
                ?? throw Missing();
            if (pkg.IsBuiltin) throw Conflict();
            if (callerTenant is not null && pkg.OwnerTenantId != tenantKey)
                throw IdentityAccountContext.Error(PlatformErrors.AuthzDenied);
            if (pkg.Revision != input.ExpectedRevision) throw Conflict();

            if (!string.IsNullOrWhiteSpace(input.DisplayName)) pkg.DisplayName = Required(input.DisplayName, 128);
            if (!string.IsNullOrWhiteSpace(input.Summary)) pkg.Summary = Required(input.Summary, 500);
            if (!string.IsNullOrWhiteSpace(input.Description)) pkg.Description = Required(input.Description, 4000);
            if (!string.IsNullOrWhiteSpace(input.BrandColor)) pkg.BrandColor = NormalizeBrandColor(input.BrandColor, pkg.OriginBadge);
            if (!string.IsNullOrWhiteSpace(input.Category)) pkg.Category = NormalizeCategorySlug(input.Category, pkg.Category);
            if (input.Tags is not null) pkg.TagsJson = JsonSerializer.Serialize(NormalizePluginTags(input.Tags, []), Json);
            if (!string.IsNullOrWhiteSpace(input.Publisher)) pkg.Publisher = Required(input.Publisher, 64);
            if (!string.IsNullOrWhiteSpace(input.Status))
            {
                var st = input.Status.Trim().ToLowerInvariant();
                if (st is not ("listed" or "unlisted" or "suspended")) throw Invalid();
                pkg.Status = st;
            }
            if (input.Verified is { } ver && callerTenant is null)
            {
                pkg.Verified = ver;
            }
            pkg.Revision += 1;
            pkg.UpdatedAt = context.Now;

            var audit = await AuditAsync(db, tenantKey, actor, "security", "marketplace.update",
                $"更新插件市场条目：{pkg.DisplayName} ({packageId}，状态 {pkg.Status})", null, ct).ConfigureAwait(false);
            Notify(db, audit, "security", "插件目录状态已更新",
                $"插件「{pkg.DisplayName}」当前目录状态为 {pkg.Status}。", "plugins");
            return true;
        }, ct, actor: actor).ConfigureAwait(false);

        var overview = await MarketplaceOverviewAsync(callerTenant, callerTenant, ct).ConfigureAwait(false);
        return overview.Packages.Single(x => x.Id == packageId);
    }

    internal async Task<TenantPluginPolicyView> SetTenantPluginPolicyAsync(
        Guid tenantId, string actor, string packageId, TenantPluginPolicyInput input, CancellationToken ct)
    {
        if (!IsValidPackageSlug(packageId)) throw Missing();
        await EnsureMarketplaceReadyAsync(ct).ConfigureAwait(false);

        var deliveryMode = (input.DeliveryMode ?? "catalog_optional").Trim().ToLowerInvariant();
        if (deliveryMode is not ("mandatory_push" or "catalog_optional")) throw Invalid();

        var scopeMode = (input.ScopeMode ?? "all_members").Trim().ToLowerInvariant();
        if (scopeMode is not ("all_members" or "scoped")) throw Invalid();

        var allowedOrgs = (input.AllowedOrgIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        var allowedRoles = (input.AllowedRoleIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (allowedOrgs.Length > 200 || allowedRoles.Length > 200) throw Invalid();
        if (scopeMode == "scoped" && input.Enabled && allowedOrgs.Length == 0 && allowedRoles.Length == 0)
            throw Invalid();

        var pinnedVersion = string.IsNullOrWhiteSpace(input.PinnedVersion) ? null : input.PinnedVersion.Trim();
        var tenantKey = tenantId.ToString("D");

        string? linkedConnectorId = null;
        var result = await WriteAsync(tenantId, async db =>
        {
            var pkg = await db.Set<MarketplacePackageRow>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == packageId, ct).ConfigureAwait(false) ?? throw Missing();
            if (pkg.OwnerTenantId is not null && pkg.OwnerTenantId != tenantKey)
                throw Missing();
            if (pkg.IsBuiltin && !input.Enabled)
                throw Invalid();
            linkedConnectorId = pkg.ConnectorId;

            if (pinnedVersion is not null)
            {
                var versionExists = await db.Set<MarketplaceReleaseRow>().AsNoTracking()
                    .AnyAsync(r => r.PackageId == packageId && r.Version == pinnedVersion, ct).ConfigureAwait(false);
                if (!versionExists) throw Invalid();
            }

            if (allowedOrgs.Length > 0)
            {
                var validOrgs = await db.Set<OrganizationRow>().AsNoTracking()
                    .CountAsync(o => allowedOrgs.Contains(o.Id), ct).ConfigureAwait(false);
                if (validOrgs != allowedOrgs.Length) throw Invalid();
            }

            if (allowedRoles.Length > 0)
            {
                var rbac = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([tenantKey], ct).ConfigureAwait(false));
                if (allowedRoles.Any(rid => rbac.Roles.All(r => r.Id != rid))) throw Invalid();
            }

            var policy = await db.Set<TenantPluginPolicyRow>()
                .SingleOrDefaultAsync(x => x.TenantId == tenantKey && x.PackageId == packageId, ct).ConfigureAwait(false);

            if (policy is null)
            {
                if (input.ExpectedRevision != 0) throw Conflict();
                policy = new TenantPluginPolicyRow
                {
                    TenantId = tenantKey,
                    PackageId = packageId,
                    Revision = 1
                };
                db.Add(policy);
            }
            else
            {
                if (policy.Revision != input.ExpectedRevision) throw Conflict();
                policy.Revision += 1;
            }

            policy.Enabled = pkg.IsBuiltin || input.Enabled;
            policy.DeliveryMode = pkg.IsBuiltin ? "mandatory_push" : deliveryMode;
            policy.PinnedVersion = pinnedVersion;
            policy.ScopeMode = pkg.IsBuiltin ? "all_members" : scopeMode;
            policy.AllowedOrgIdsJson = JsonSerializer.Serialize(allowedOrgs, Json);
            policy.IncludeSubOrgs = input.IncludeSubOrgs;
            policy.AllowedRoleIdsJson = JsonSerializer.Serialize(allowedRoles, Json);
            policy.UpdatedAt = context.Now;

            var audit = await AuditAsync(db, tenantKey, actor, "rbac", "marketplace.policy_updated",
                $"更新工作区插件分发策略：{pkg.DisplayName}（{(policy.Enabled ? "启用" : "停用")} · {policy.DeliveryMode} · {policy.ScopeMode}）",
                null, ct).ConfigureAwait(false);
            Notify(db, audit, "org", "工作区插件分发范围已更新",
                $"插件「{pkg.DisplayName}」在当前企业空间的分发与组织/角色范围策略已生效。", "plugins");

            return BuildPolicyView(policy);
        }, ct, actor: actor).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(linkedConnectorId) && ConnectionSvc is { } connSvc)
        {
            await EnsureManagedConnectorsLoadedAsync(ct).ConfigureAwait(false);
            if (ConnectorReg.Find(linkedConnectorId) is not null)
            {
                var conns = await connSvc.ListTenantConnectorsAsync(tenantId, ct).ConfigureAwait(false);
                var match = conns.FirstOrDefault(x => x.Connector.Id == linkedConnectorId);
                if (match is not null && match.Enabled != result.Enabled)
                {
                    _ = await connSvc.SetTenantConnectorEnabledAsync(
                        tenantId, Guid.Empty, linkedConnectorId, result.Enabled, match.Revision, ct).ConfigureAwait(false);
                }
            }
        }

        return result;
    }

    internal async Task DeleteMarketplacePackageAsync(Guid? callerTenant, string actor, string packageId, CancellationToken ct)
    {
        if (!IsValidPackageSlug(packageId)) throw Missing();
        var tenantKey = callerTenant?.ToString("D");
        string? orphanConnectorId = null;

        await WriteAsync(null, async db =>
        {
            var pkg = await db.Set<MarketplacePackageRow>().SingleOrDefaultAsync(x => x.Id == packageId, ct).ConfigureAwait(false)
                ?? throw Missing();
            if (pkg.IsBuiltin) throw Conflict();
            if (callerTenant is not null && pkg.OwnerTenantId != tenantKey)
                throw IdentityAccountContext.Error(PlatformErrors.AuthzDenied);

            if (!string.IsNullOrEmpty(pkg.ConnectorId))
            {
                var otherRefs = await db.Set<MarketplacePackageRow>()
                    .AnyAsync(p => p.Id != packageId && p.ConnectorId == pkg.ConnectorId, ct).ConfigureAwait(false);
                if (!otherRefs && !ConnectorReg.IsSeed(pkg.ConnectorId))
                {
                    var connRow = await db.Set<McpManagedConnectorRow>()
                        .AsNoTracking()
                        .SingleOrDefaultAsync(c => c.Id == pkg.ConnectorId, ct).ConfigureAwait(false);
                    if (connRow is not null && (callerTenant is null || connRow.OwnerTenantId == tenantKey))
                    {
                        orphanConnectorId = pkg.ConnectorId;
                    }
                }
            }

            var releases = await db.Set<MarketplaceReleaseRow>().Where(r => r.PackageId == packageId).ToListAsync(ct).ConfigureAwait(false);
            var policies = await db.Set<TenantPluginPolicyRow>().Where(p => p.PackageId == packageId).ToListAsync(ct).ConfigureAwait(false);
            var installs = await db.Set<MemberPluginInstallationRow>().Where(i => i.PackageId == packageId).ToListAsync(ct).ConfigureAwait(false);
            db.RemoveRange(releases);
            db.RemoveRange(policies);
            db.RemoveRange(installs);
            db.Remove(pkg);

            var audit = await AuditAsync(db, tenantKey, actor, "security", "marketplace.delete",
                $"移除插件条目：{pkg.DisplayName} ({packageId})", null, ct).ConfigureAwait(false);
            Notify(db, audit, "security", "插件已从目录移除",
                $"插件「{pkg.DisplayName} ({packageId})」及其分发策略已移除。", "plugins");
            return true;
        }, ct, actor: actor).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(orphanConnectorId))
        {
            await DeleteMcpServiceAsync(callerTenant, actor, orphanConnectorId, ct).ConfigureAwait(false);
        }
    }

    internal async Task<MarketplaceSubmissionView> SubmitMarketplacePackageAsync(
        Guid? tenantId, Guid? submitterPersonId, string submitterName, string actor, MarketplaceSubmissionInput input, CancellationToken ct)
    {
        await EnsureMarketplaceReadyAsync(ct).ConfigureAwait(false);
        var origin = NormalizeOriginBadge(input.OriginBadge);
        var targetScope = (input.TargetScope ?? "enterprise_market").Trim().ToLowerInvariant();
        if (targetScope is not ("workspace_only" or "enterprise_market")) throw Invalid();

        var requestedId = string.IsNullOrWhiteSpace(input.PackageId) ? null : input.PackageId.Trim().ToLowerInvariant();
        if (requestedId is not null && !IsValidPackageSlug(requestedId)) throw Invalid();

        var report = MarketplaceSecurityScanner.ScanPackage(input.Files, requestedId, origin);
        if (!report.Passed)
        {
            throw new ErrorException(new Error(PlatformErrors.InputInvalid) { Pointer = "#/files" });
        }

        var pkgId = requestedId ?? report.DetectedId ?? throw Invalid();
        var version = string.IsNullOrWhiteSpace(input.Version) ? (report.DetectedVersion ?? "1.0.0") : input.Version.Trim();
        if (!SemVerCheckRegex.IsMatch(version)) throw Invalid();

        var kind = NormalizePrimaryKind(input.PrimaryKind, report.Surfaces);
        var displayName = !string.IsNullOrWhiteSpace(input.DisplayName)
            ? Required(input.DisplayName, 128)
            : Required(report.DetectedName ?? pkgId, 128);
        var summary = !string.IsNullOrWhiteSpace(input.Summary)
            ? Required(input.Summary, 500)
            : Required(report.DetectedDescription ?? displayName, 500);
        var brandColor = NormalizeBrandColor(input.BrandColor, origin);
        var (subInferredCategory, subInferredTags, _) = InferPackageCategoryAndTags(pkgId, displayName, summary, origin, kind, input.Files);
        var subCategory = NormalizeCategorySlug(input.Category, subInferredCategory);
        var subTags = NormalizePluginTags(input.Tags, subInferredTags);
        var connectorId = string.IsNullOrWhiteSpace(input.ConnectorId) ? null : input.ConnectorId.Trim();
        if (connectorId is not null && !ConnectorRegistry.IsValidId(connectorId)) throw Invalid();

        var tenantKey = tenantId?.ToString("D");

        return await WriteAsync(null, async db =>
        {
            var row = new MarketplaceSubmissionRow
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantKey,
                SubmitterPersonId = submitterPersonId,
                SubmitterName = string.IsNullOrWhiteSpace(submitterName) ? actor : Required(submitterName, 128),
                PackageId = pkgId,
                DisplayName = displayName,
                Version = version,
                PrimaryKind = kind,
                OriginBadge = origin,
                TargetScope = targetScope,
                Summary = summary,
                BrandColor = brandColor,
                Category = subCategory,
                TagsJson = JsonSerializer.Serialize(subTags, Json),
                ConnectorId = connectorId,
                FilesJson = JsonSerializer.Serialize(input.Files ?? [], Json),
                SurfacesJson = JsonSerializer.Serialize(report.Surfaces, Json),
                ScanReportJson = JsonSerializer.Serialize(report, Json),
                ArtifactDigest = report.ArtifactDigest,
                Status = "pending_review",
                CreatedAt = context.Now
            };
            db.Add(row);

            var audit = await AuditAsync(db, tenantKey, actor, "approval", "marketplace.submission_created",
                $"提交插件上架申请：{displayName} ({pkgId}@{version})", row.Id, ct).ConfigureAwait(false);
            Notify(db, audit, "approval", "收到新的插件上架审核申请",
                $"提交人「{row.SubmitterName}」申请上架「{displayName} ({version})」，5 道安全扫描已通过，待管理员核准。", "plugins");

            return BuildSubmissionView(row);
        }, ct, actor: actor).ConfigureAwait(false);
    }

    internal async Task<IReadOnlyList<MarketplaceSubmissionView>> ListMemberSubmissionsAsync(
        Guid tenantId, Guid personId, CancellationToken ct)
    {
        var tenantKey = tenantId.ToString("D");
        return await ReadAsync(null, async db =>
        {
            var rows = await db.Set<MarketplaceSubmissionRow>().AsNoTracking()
                .Where(x => x.TenantId == tenantKey && x.SubmitterPersonId == personId)
                .OrderByDescending(x => x.CreatedAt)
                .Take(100)
                .ToListAsync(ct).ConfigureAwait(false);
            return rows.Select(BuildSubmissionView).ToList();
        }, ct).ConfigureAwait(false);
    }

    internal async Task<MarketplaceSubmissionView> ReviewMarketplaceSubmissionAsync(
        Guid? callerTenant, string actor, Guid submissionId, bool approve, MarketplaceSubmissionReviewInput? input, CancellationToken ct)
    {
        await EnsureMarketplaceReadyAsync(ct).ConfigureAwait(false);
        var note = string.IsNullOrWhiteSpace(input?.ReviewNote) ? null : OptionalText(input.ReviewNote, 1000);
        var callerTenantKey = callerTenant?.ToString("D");

        return await WriteAsync(null, async db =>
        {
            var sub = await db.Set<MarketplaceSubmissionRow>()
                .SingleOrDefaultAsync(x => x.Id == submissionId, ct).ConfigureAwait(false) ?? throw Missing();
            if (callerTenant is not null && sub.TenantId != callerTenantKey)
                throw IdentityAccountContext.Error(PlatformErrors.AuthzDenied);
            if (sub.Status != "pending_review")
                throw Conflict();

            sub.ReviewedBy = actor;
            sub.ReviewedAt = context.Now;
            sub.ReviewNote = note;

            if (!approve)
            {
                sub.Status = "rejected";
                var rejectAudit = await AuditAsync(db, sub.TenantId, actor, "approval", "marketplace.submission_rejected",
                    $"驳回插件上架申请：{sub.DisplayName} ({sub.PackageId}@{sub.Version})", sub.Id, ct).ConfigureAwait(false);
                var rejectNotify = Notify(db, rejectAudit, "approval", "插件上架申请已驳回",
                    $"「{sub.DisplayName} ({sub.Version})」未获通过{(note is null ? "" : $"：{note}")}。", "plugins");
                rejectNotify.RecipientPersonId = sub.SubmitterPersonId;
                return BuildSubmissionView(sub);
            }

            sub.Status = "approved";
            var sourceId = sub.OriginBadge == "community" ? "community-curated" : "enterprise-private";
            var ownerTenant = sub.TargetScope == "workspace_only" ? sub.TenantId : (callerTenant is not null ? callerTenantKey : null);

            var pkg = await db.Set<MarketplacePackageRow>()
                .SingleOrDefaultAsync(x => x.Id == sub.PackageId, ct).ConfigureAwait(false);

            if (pkg is null)
            {
                pkg = new MarketplacePackageRow
                {
                    Id = sub.PackageId,
                    SourceId = sourceId,
                    OwnerTenantId = ownerTenant,
                    PrimaryKind = sub.PrimaryKind,
                    OriginBadge = sub.OriginBadge == "official" && callerTenant is not null ? "enterprise" : sub.OriginBadge,
                    DisplayName = sub.DisplayName,
                    Summary = sub.Summary,
                    Description = sub.Summary,
                    BrandColor = sub.BrandColor,
                    Category = NormalizeCategorySlug(sub.Category, "docs-files"),
                    TagsJson = string.IsNullOrWhiteSpace(sub.TagsJson) ? "[]" : sub.TagsJson,
                    Publisher = sub.OriginBadge == "official" && callerTenant is null ? "DSH Market" : "企业自建",
                    ConnectorId = sub.ConnectorId,
                    IsBuiltin = false,
                    Verified = true,
                    LatestVersion = sub.Version,
                    Status = "listed",
                    Revision = 1,
                    CreatedAt = context.Now,
                    UpdatedAt = context.Now
                };
                db.Add(pkg);
            }
            else
            {
                if (pkg.IsBuiltin) throw Conflict();
                pkg.DisplayName = sub.DisplayName;
                pkg.Summary = sub.Summary;
                pkg.Description = sub.Summary;
                pkg.BrandColor = sub.BrandColor;
                pkg.ConnectorId = sub.ConnectorId ?? pkg.ConnectorId;
                pkg.Verified = true;
                pkg.LatestVersion = sub.Version;
                pkg.Status = "listed";
                pkg.Revision += 1;
                pkg.UpdatedAt = context.Now;
            }

            var existingRelease = await db.Set<MarketplaceReleaseRow>()
                .AnyAsync(r => r.PackageId == sub.PackageId && r.Version == sub.Version, ct).ConfigureAwait(false);
            if (!existingRelease)
            {
                db.Add(new MarketplaceReleaseRow
                {
                    Id = Guid.CreateVersion7(),
                    PackageId = sub.PackageId,
                    Version = sub.Version,
                    ArtifactDigest = sub.ArtifactDigest,
                    TrustLevel = "verified_enterprise",
                    SurfacesJson = sub.SurfacesJson,
                    ScanReportJson = sub.ScanReportJson,
                    FilesJson = sub.FilesJson,
                    CreatedBy = sub.SubmitterName,
                    CreatedAt = context.Now
                });
            }

            if (sub.TenantId is { } subTenant)
            {
                var policy = await db.Set<TenantPluginPolicyRow>()
                    .SingleOrDefaultAsync(x => x.TenantId == subTenant && x.PackageId == sub.PackageId, ct).ConfigureAwait(false);
                if (policy is null)
                {
                    db.Add(new TenantPluginPolicyRow
                    {
                        TenantId = subTenant,
                        PackageId = sub.PackageId,
                        Enabled = true,
                        DeliveryMode = "catalog_optional",
                        ScopeMode = "all_members",
                        Revision = 1,
                        UpdatedAt = context.Now
                    });
                }
                else if (!policy.Enabled)
                {
                    policy.Enabled = true;
                    policy.Revision += 1;
                    policy.UpdatedAt = context.Now;
                }
            }

            var audit = await AuditAsync(db, sub.TenantId, actor, "approval", "marketplace.submission_approved",
                $"批准插件上架：{sub.DisplayName} ({sub.PackageId}@{sub.Version})", sub.Id, ct).ConfigureAwait(false);
            var notify = Notify(db, audit, "approval", "插件上架申请已批准并认证",
                $"「{sub.DisplayName} ({sub.Version})」已获批准并授予已验证徽标。", "plugins");
            notify.RecipientPersonId = sub.SubmitterPersonId;
            return BuildSubmissionView(sub);
        }, ct, actor: actor).ConfigureAwait(false);
    }

    internal async Task<MarketplaceSourceView> SaveMarketplaceSourceAsync(
        Guid? callerTenant, string actor, string? existingId, MarketplaceSourceInput input, CancellationToken ct)
    {
        if (callerTenant is not null)
            throw IdentityAccountContext.Error(PlatformErrors.AuthzDenied);

        await EnsureMarketplaceReadyAsync(ct).ConfigureAwait(false);
        var id = existingId ?? Required(input.Id, 64).ToLowerInvariant();
        if (!IsValidPackageSlug(id)) throw Invalid();

        var displayName = Required(input.DisplayName, 128);
        var sourceType = (input.SourceType ?? "enterprise").Trim().ToLowerInvariant();
        if (sourceType is not ("official" or "enterprise" or "community")) throw Invalid();

        var trustLevel = (input.DefaultTrustLevel ?? "verified_enterprise").Trim().ToLowerInvariant();
        if (trustLevel is not ("verified_official" or "verified_enterprise" or "sandbox_declarative")) throw Invalid();

        var location = string.IsNullOrWhiteSpace(input.Location) ? null : Required(input.Location, 1024);
        var keys = (input.PublicKeys ?? [])
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => Required(k, 256))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return await WriteAsync(null, async db =>
        {
            var row = await db.Set<MarketplaceSourceRow>().SingleOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
            if (existingId is null)
            {
                if (row is not null) throw Conflict();
                row = new MarketplaceSourceRow { Id = id, Revision = 1 };
                db.Add(row);
            }
            else
            {
                if (row is null) throw Missing();
                if (row.Revision != input.ExpectedRevision) throw Conflict();
                row.Revision += 1;
            }

            row.DisplayName = displayName;
            row.SourceType = sourceType;
            row.Location = location ?? "";
            row.DefaultTrustLevel = trustLevel;
            row.Enabled = id == "official" || input.Enabled;
            row.PublicKeysJson = JsonSerializer.Serialize(keys, Json);
            row.UpdatedAt = context.Now;

            var audit = await AuditAsync(db, null, actor, "security",
                existingId is null ? "marketplace.source_created" : "marketplace.source_updated",
                $"更新市场信任源：{displayName} ({id})", null, ct).ConfigureAwait(false);
            Notify(db, audit, "security", "插件市场源配置已更新",
                $"市场源「{displayName}」信任等级已设为 {trustLevel}。", "plugins");

            return BuildSourceView(row);
        }, ct, actor: actor).ConfigureAwait(false);
    }

    internal async Task<WorkspaceMarketplaceManifestView> WorkspaceManifestAsync(
        Guid tenantId, Guid personId, Guid membershipId, CancellationToken ct)
    {
        await EnsureMarketplaceReadyAsync(ct).ConfigureAwait(false);
        await EnsureManagedConnectorsLoadedAsync(ct).ConfigureAwait(false);

        var tenantKey = tenantId.ToString("D");

        var (memberRelations, allOrgs, memberRoleIds) = await ReadAsync(tenantId, async db =>
        {
            var member = await db.Memberships.AsNoTracking()
                .SingleOrDefaultAsync(m => m.Id == membershipId && !m.DirectoryDeleted, ct).ConfigureAwait(false)
                ?? throw IdentityAccountContext.Error(PlatformErrors.Unauthenticated);

            var rels = await db.Set<MemberRelationRow>().AsNoTracking()
                .Where(r => r.MembershipId == membershipId)
                .ToListAsync(ct).ConfigureAwait(false);

            var orgs = await db.Set<OrganizationRow>().AsNoTracking()
                .ToDictionaryAsync(o => o.Id, ct).ConfigureAwait(false);

            var rbac = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([tenantKey], ct).ConfigureAwait(false));
            var roles = rbac.Roles
                .Where(r => RoleApplies(r, membershipId, rels) || (r.Code == "role.space_admin" && member.IsTenantAdministrator))
                .Select(r => r.Id)
                .ToHashSet();

            return (rels, orgs, roles);
        }, ct).ConfigureAwait(false);

        var memberOrgIds = memberRelations
            .Where(r => r.OrganizationId is not null)
            .Select(r => r.OrganizationId!.Value)
            .ToHashSet();
        var memberOrgPaths = memberOrgIds
            .Select(id => allOrgs.GetValueOrDefault(id)?.Path)
            .Where(p => !string.IsNullOrEmpty(p))
            .Select(p => p!)
            .ToArray();

        Dictionary<string, string> connectionStatusById = new(StringComparer.Ordinal);
        HashSet<string> enabledConnectorIds = new(StringComparer.Ordinal);
        if (ConnectionSvc is { } connSvc)
        {
            var memberConns = await connSvc.ListMemberConnectionsAsync(tenantId, membershipId, ct).ConfigureAwait(false);
            foreach (var c in memberConns)
            {
                connectionStatusById[c.Connector.Id] = c.Status;
                enabledConnectorIds.Add(c.Connector.Id);
            }
        }

        return await ReadAsync(null, async db =>
        {
            var sources = await db.Set<MarketplaceSourceRow>().AsNoTracking()
                .Where(s => s.Enabled)
                .Select(s => s.Id)
                .ToListAsync(ct).ConfigureAwait(false);
            var activeSources = sources.ToHashSet(StringComparer.Ordinal);

            var packages = await db.Set<MarketplacePackageRow>().AsNoTracking()
                .Where(p => p.Status == "listed" && (p.OwnerTenantId == null || p.OwnerTenantId == tenantKey))
                .OrderByDescending(p => p.IsBuiltin)
                .ThenBy(p => p.Id)
                .ToListAsync(ct).ConfigureAwait(false);

            var releases = await db.Set<MarketplaceReleaseRow>().AsNoTracking()
                .OrderByDescending(r => r.CreatedAt)
                .ToListAsync(ct).ConfigureAwait(false);
            var releasesByPkg = releases.GroupBy(r => r.PackageId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

            var policies = await db.Set<TenantPluginPolicyRow>().AsNoTracking()
                .Where(p => p.TenantId == tenantKey)
                .ToDictionaryAsync(p => p.PackageId, StringComparer.Ordinal, ct).ConfigureAwait(false);

            var installations = await db.Set<MemberPluginInstallationRow>().AsNoTracking()
                .Where(i => i.TenantId == tenantKey && i.MembershipId == membershipId)
                .ToDictionaryAsync(i => i.PackageId, StringComparer.Ordinal, ct).ConfigureAwait(false);

            var installedItems = new List<WorkspaceManifestItemView>();
            var catalogItems = new List<WorkspaceManifestItemView>();

            foreach (var pkg in packages)
            {
                if (!pkg.IsBuiltin && !activeSources.Contains(pkg.SourceId))
                    continue;

                policies.TryGetValue(pkg.Id, out var policy);
                var enabled = pkg.IsBuiltin || (policy?.Enabled ?? false);
                if (!enabled) continue;

                if (!pkg.IsBuiltin && policy is { ScopeMode: "scoped" })
                {
                    if (!MatchesMemberScope(policy, memberOrgIds, memberOrgPaths, allOrgs, memberRoleIds))
                        continue;
                }

                var deliveryMode = pkg.IsBuiltin ? "mandatory_push" : (policy?.DeliveryMode ?? "catalog_optional");
                var mandatory = deliveryMode == "mandatory_push";
                installations.TryGetValue(pkg.Id, out var memberInstall);
                var isInstalled = mandatory || memberInstall is not null;

                var targetVersion = policy?.PinnedVersion ?? memberInstall?.InstalledVersion ?? pkg.LatestVersion;
                var pkgReleases = releasesByPkg.GetValueOrDefault(pkg.Id) ?? [];
                var matchedRelease = pkgReleases.FirstOrDefault(r => r.Version == targetVersion) ?? pkgReleases.FirstOrDefault();
                var surfaces = ParseSurfaces(matchedRelease?.SurfacesJson);
                var digest = matchedRelease?.ArtifactDigest ?? ("sha256:" + Hash($"{pkg.Id}:{targetVersion}"));

                string? connStatus = pkg.ConnectorId is { } cid
                    ? (connectionStatusById.GetValueOrDefault(cid) ?? "not_enabled")
                    : null;

                var item = new WorkspaceManifestItemView(
                    pkg.Id,
                    pkg.DisplayName,
                    pkg.Summary,
                    pkg.PrimaryKind,
                    pkg.OriginBadge,
                    pkg.BrandColor,
                    pkg.IsBuiltin,
                    pkg.Verified,
                    matchedRelease?.Version ?? targetVersion,
                    digest,
                    deliveryMode,
                    isInstalled,
                    mandatory,
                    pkg.IsBuiltin || (memberInstall?.PinnedToSidebar ?? false),
                    pkg.ConnectorId,
                    connStatus,
                    surfaces,
                    pkg.Category,
                    OrgConsoleMcpServices.ParseStringArray(pkg.TagsJson),
                    pkg.Publisher);

                catalogItems.Add(item);
                if (isInstalled) installedItems.Add(item);
            }

            // 组装当前成员已启用连接器的 MCP 运行时清单与已核准工具/界面策略。
            var managedConnectors = await db.Set<McpManagedConnectorRow>().AsNoTracking()
                .ToDictionaryAsync(x => x.Id, StringComparer.Ordinal, ct).ConfigureAwait(false);
            var approvedSnapshots = await db.Set<McpToolSnapshotRow>().AsNoTracking()
                .Where(s => s.Status == "approved")
                .OrderByDescending(s => s.ApprovedAt)
                .ToListAsync(ct).ConfigureAwait(false);
            var snapByConnector = approvedSnapshots
                .GroupBy(s => s.ConnectorId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            var mcpRuntime = new List<WorkspaceMcpRuntimeItemView>();
            foreach (var connector in ConnectorReg.All)
            {
                if (!enabledConnectorIds.Contains(connector.Id)) continue;
                managedConnectors.TryGetValue(connector.Id, out var mRow);
                snapByConnector.TryGetValue(connector.Id, out var snap);
                var tools = snap is null
                    ? []
                    : OrgConsoleMcpServices.ParseTools(snap.ToolsJson)
                        .Where(t => t.ModelEnabled || t.AppAllowed)
                        .ToArray();
                var uiRes = snap is null ? [] : OrgConsoleMcpServices.ParseUiResources(snap.UiResourcesJson);
                var appsPolicy = OrgConsoleMcpServices.ParseMcpAppsPolicy(mRow?.McpAppsPolicyJson);

                mcpRuntime.Add(new WorkspaceMcpRuntimeItemView(
                    connector.Id,
                    connector.DisplayName,
                    connector.AuthMode,
                    connectionStatusById.GetValueOrDefault(connector.Id, "not_connected"),
                    $"/api/connections/{connector.Id}/mcp",
                    mRow?.ApprovedSchemaDigest ?? snap?.SchemaDigest,
                    appsPolicy,
                    tools,
                    uiRes));
            }

            return new WorkspaceMarketplaceManifestView(tenantId, membershipId, installedItems, catalogItems, mcpRuntime);
        }, ct).ConfigureAwait(false);
    }

    internal async Task<WorkspaceManifestItemView> SetMemberPluginInstallationAsync(
        Guid tenantId, Guid personId, Guid membershipId, string packageId, MemberPluginInstallInput? installInput, bool install, CancellationToken ct)
    {
        if (!IsValidPackageSlug(packageId)) throw Missing();
        var manifest = await WorkspaceManifestAsync(tenantId, personId, membershipId, ct).ConfigureAwait(false);
        var catalogEntry = manifest.Catalog.SingleOrDefault(x => x.PackageId == packageId)
            ?? throw IdentityAccountContext.Error(PlatformErrors.NotFound);

        if (!install && catalogEntry.Mandatory)
            throw Conflict();

        var tenantKey = tenantId.ToString("D");
        await WriteAsync(null, async db =>
        {
            var row = await db.Set<MemberPluginInstallationRow>()
                .SingleOrDefaultAsync(x => x.TenantId == tenantKey && x.MembershipId == membershipId && x.PackageId == packageId, ct)
                .ConfigureAwait(false);

            if (install)
            {
                if (row is null)
                {
                    row = new MemberPluginInstallationRow
                    {
                        TenantId = tenantKey,
                        MembershipId = membershipId,
                        PackageId = packageId
                    };
                    db.Add(row);
                }
                row.InstalledVersion = string.IsNullOrWhiteSpace(installInput?.Version) ? catalogEntry.Version : installInput.Version.Trim();
                row.PinnedToSidebar = installInput?.PinnedToSidebar ?? false;
                row.InstalledAt = context.Now;
            }
            else if (row is not null)
            {
                db.Remove(row);
            }
            return true;
        }, ct).ConfigureAwait(false);

        var updated = await WorkspaceManifestAsync(tenantId, personId, membershipId, ct).ConfigureAwait(false);
        return updated.Catalog.Single(x => x.PackageId == packageId);
    }

    private static bool MatchesMemberScope(
        TenantPluginPolicyRow policy,
        HashSet<Guid> memberOrgIds,
        string[] memberOrgPaths,
        Dictionary<Guid, OrganizationRow> allOrgs,
        HashSet<Guid> memberRoleIds)
    {
        var allowedOrgs = ParseGuidArray(policy.AllowedOrgIdsJson);
        var allowedRoles = ParseGuidArray(policy.AllowedRoleIdsJson);

        if (allowedRoles.Any(memberRoleIds.Contains))
            return true;

        foreach (var orgId in allowedOrgs)
        {
            if (memberOrgIds.Contains(orgId)) return true;
            if (policy.IncludeSubOrgs && allOrgs.TryGetValue(orgId, out var allowedOrg) && !string.IsNullOrEmpty(allowedOrg.Path))
            {
                if (memberOrgPaths.Any(mp => mp.StartsWith(allowedOrg.Path, StringComparison.Ordinal)))
                    return true;
            }
        }
        return false;
    }

    private static MarketplacePackageView BuildPackageView(
        MarketplacePackageRow pkg,
        IReadOnlyList<MarketplaceReleaseRow>? releases,
        TenantPluginPolicyRow? policy,
        string? tenantKey)
    {
        var list = releases ?? [];
        var latest = list.FirstOrDefault(r => r.Version == pkg.LatestVersion) ?? (list.Count > 0 ? list[0] : null);
        var surfaces = ParseSurfaces(latest?.SurfacesJson);
        var versions = list.Count > 0
            ? list.Select(r => r.Version).Distinct(StringComparer.Ordinal).ToArray()
            : [pkg.LatestVersion];

        TenantPluginPolicyView? policyView = null;
        if (policy is not null)
        {
            policyView = BuildPolicyView(policy);
        }
        else if (tenantKey is not null && pkg.IsBuiltin)
        {
            policyView = new TenantPluginPolicyView(
                tenantKey, pkg.Id, true, "mandatory_push", null, "all_members", [], true, [], 0, null);
        }

        return new MarketplacePackageView(
            pkg.Id,
            pkg.SourceId,
            pkg.OwnerTenantId,
            pkg.PrimaryKind,
            pkg.OriginBadge,
            pkg.DisplayName,
            pkg.Summary,
            pkg.Description,
            pkg.BrandColor,
            pkg.ConnectorId,
            pkg.IsBuiltin,
            pkg.Verified,
            pkg.LatestVersion,
            pkg.Status,
            latest?.ArtifactDigest ?? ("sha256:" + Hash($"{pkg.Id}:{pkg.LatestVersion}")),
            latest?.TrustLevel ?? "verified_enterprise",
            surfaces,
            versions,
            policyView,
            pkg.Revision,
            pkg.UpdatedAt,
            pkg.Category,
            OrgConsoleMcpServices.ParseStringArray(pkg.TagsJson),
            pkg.Publisher);
    }

    private static TenantPluginPolicyView BuildPolicyView(TenantPluginPolicyRow row) =>
        new(
            row.TenantId,
            row.PackageId,
            row.Enabled,
            row.DeliveryMode,
            row.PinnedVersion,
            row.ScopeMode,
            ParseGuidArray(row.AllowedOrgIdsJson),
            row.IncludeSubOrgs,
            ParseGuidArray(row.AllowedRoleIdsJson),
            row.Revision,
            row.UpdatedAt);

    private static MarketplaceSubmissionView BuildSubmissionView(MarketplaceSubmissionRow row) =>
        new(
            row.Id,
            row.TenantId,
            row.SubmitterPersonId,
            row.SubmitterName,
            row.PackageId,
            row.DisplayName,
            row.Version,
            row.PrimaryKind,
            row.OriginBadge,
            row.TargetScope,
            row.Summary,
            row.BrandColor,
            row.ConnectorId,
            row.ArtifactDigest,
            ParseSurfaces(row.SurfacesJson),
            ParseScanReport(row.ScanReportJson),
            row.Status,
            row.ReviewedBy,
            row.ReviewedAt,
            row.ReviewNote,
            row.CreatedAt,
            row.Category,
            OrgConsoleMcpServices.ParseStringArray(row.TagsJson));

    private static MarketplaceSourceView BuildSourceView(MarketplaceSourceRow row) =>
        new(
            row.Id,
            row.DisplayName,
            row.SourceType,
            row.Location,
            row.DefaultTrustLevel,
            row.Enabled,
            OrgConsoleMcpServices.ParseStringArray(row.PublicKeysJson),
            row.Revision,
            row.UpdatedAt);

    private static MarketplacePackageSurfacesView ParseSurfaces(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new([], [], [], [], [], false);
        try
        {
            var parsed = JsonSerializer.Deserialize<MarketplacePackageSurfacesView>(json, Json);
            return parsed ?? new([], [], [], [], [], false);
        }
        catch (JsonException)
        {
            return new([], [], [], [], [], false);
        }
    }

    private static MarketplaceScanReportView? ParseScanReport(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "{}") return null;
        try { return JsonSerializer.Deserialize<MarketplaceScanReportView>(json, Json); }
        catch (JsonException) { return null; }
    }

    private static MarketplaceImportFile[] ParseFiles(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<MarketplaceImportFile[]>(json, Json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static Guid[] ParseGuidArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<Guid[]>(json, Json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static bool IsValidPackageSlug(string? slug) =>
        slug is { Length: >= 2 and <= 80 } && PackageSlugRegex.IsMatch(slug);

    private static string NormalizeOriginBadge(string? raw)
    {
        var value = string.IsNullOrWhiteSpace(raw) ? "enterprise" : raw.Trim().ToLowerInvariant();
        return value is "official" or "enterprise" or "community" ? value : throw Invalid();
    }

    private static string NormalizePrimaryKind(string? raw, MarketplacePackageSurfacesView surfaces)
    {
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var k = raw.Trim().ToLowerInvariant();
            return k is "connector" or "skill" or "app" ? k : throw Invalid();
        }
        if (surfaces.UiPages.Count > 0) return "app";
        if (surfaces.McpServers.Count > 0) return "connector";
        return "skill";
    }

    private static readonly HashSet<string> KnownCategorySlugs = new(StringComparer.Ordinal)
    {
        "notes-memory",
        "docs-files",
        "code-dev",
        "workorders-tasks",
        "data-sheets",
        "mail-collab",
        "automation-workflow",
        "ai-agents",
        "design-media",
        "servers-cloud",
        "api-integration",
        "manufacturing"
    };

    internal static string NormalizeCategorySlug(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return KnownCategorySlugs.Contains(fallback) ? fallback : "docs-files";
        var cleaned = raw.Trim().ToLowerInvariant();
        if (KnownCategorySlugs.Contains(cleaned))
            return cleaned;
        return PackageSlugRegex.IsMatch(cleaned) && cleaned.Length <= 48 ? cleaned : fallback;
    }

    internal static string[] NormalizePluginTags(IReadOnlyList<string>? rawTags, IReadOnlyList<string> fallbackTags)
    {
        var source = rawTags is { Count: > 0 } ? rawTags : fallbackTags;
        var list = new List<string>();
        foreach (var raw in source)
        {
            var trimmed = raw?.Trim().TrimStart('#');
            if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 24 || trimmed.Any(char.IsControl))
                continue;
            if (!list.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                list.Add(trimmed);
            if (list.Count >= 10) break;
        }
        return [.. list];
    }

    private static (string Category, string[] Tags, string Publisher) InferPackageCategoryAndTags(
        string id,
        string displayName,
        string summary,
        string origin,
        string primaryKind,
        IReadOnlyList<MarketplaceImportFile>? files)
    {
        var publisher = origin == "official" ? "DSH Market" : (origin == "community" ? "社区精选" : "企业自建");
        var tags = new List<string>();
        string? explicitCategory = null;

        var manifest = (files ?? []).FirstOrDefault(f => f.Path is ".qian-plugin/plugin.json" or ".claude-plugin/plugin.json" or "plugin.json");
        if (manifest is not null && !string.IsNullOrWhiteSpace(manifest.Content))
        {
            try
            {
                using var doc = JsonDocument.Parse(manifest.Content);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("category", out var catEl) && catEl.ValueKind == JsonValueKind.String)
                        explicitCategory = catEl.GetString();

                    if (root.TryGetProperty("keywords", out var kwEl) && kwEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in kwEl.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.String) continue;
                            var mapped = MapEnglishKeywordToChineseTag(item.GetString() ?? "");
                            if (!string.IsNullOrEmpty(mapped) && !tags.Contains(mapped, StringComparer.Ordinal))
                                tags.Add(mapped);
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // 扫描阶段已核验过 JSON，此处仅作补充元数据推断。
            }
        }

        var combined = $"{id} {displayName} {summary}".ToLowerInvariant();
        string category;
        if (combined.Contains("notion", StringComparison.Ordinal) || combined.Contains("笔记", StringComparison.Ordinal) || combined.Contains("记忆", StringComparison.Ordinal) || combined.Contains("知识", StringComparison.Ordinal))
        {
            category = "notes-memory";
            AddTag(tags, "笔记与记忆");
            AddTag(tags, "文件和文档");
        }
        else if (combined.Contains("github", StringComparison.Ordinal) || combined.Contains("git", StringComparison.Ordinal) || combined.Contains("代码", StringComparison.Ordinal) || combined.Contains("研发", StringComparison.Ordinal))
        {
            category = "code-dev";
            AddTag(tags, "代码");
            AddTag(tags, "工程");
        }
        else if (combined.Contains("设备", StringComparison.Ordinal) || combined.Contains("产线", StringComparison.Ordinal) || combined.Contains("制造", StringComparison.Ordinal) || combined.Contains("点检", StringComparison.Ordinal) || combined.Contains("质检", StringComparison.Ordinal) || combined.Contains("mes", StringComparison.Ordinal))
        {
            category = "manufacturing";
            AddTag(tags, "制造业");
            AddTag(tags, "工程");
        }
        else if (combined.Contains("工单", StringComparison.Ordinal) || combined.Contains("任务", StringComparison.Ordinal) || combined.Contains("linear", StringComparison.Ordinal) || combined.Contains("看板", StringComparison.Ordinal))
        {
            category = "workorders-tasks";
            AddTag(tags, "工单和任务");
        }
        else if (combined.Contains('表', StringComparison.Ordinal) || combined.Contains("数据", StringComparison.Ordinal) || combined.Contains("sql", StringComparison.Ordinal) || combined.Contains("统计", StringComparison.Ordinal))
        {
            category = "data-sheets";
            AddTag(tags, "数据库");
            AddTag(tags, "数据");
        }
        else if (combined.Contains("邮件", StringComparison.Ordinal) || combined.Contains("消息", StringComparison.Ordinal) || combined.Contains("日历", StringComparison.Ordinal) || combined.Contains("会议", StringComparison.Ordinal))
        {
            category = "mail-collab";
            AddTag(tags, "邮件和消息");
        }
        else if (combined.Contains("figma", StringComparison.Ordinal) || combined.Contains("设计", StringComparison.Ordinal) || combined.Contains('图', StringComparison.Ordinal))
        {
            category = "design-media";
            AddTag(tags, "设计与媒体");
        }
        else if (primaryKind == "connector")
        {
            category = "api-integration";
            AddTag(tags, "API");
            AddTag(tags, "自动化与工作流");
        }
        else
        {
            category = "docs-files";
            AddTag(tags, "文件和文档");
        }

        if (!string.IsNullOrWhiteSpace(explicitCategory) && KnownCategorySlugs.Contains(explicitCategory.Trim().ToLowerInvariant()))
        {
            category = explicitCategory.Trim().ToLowerInvariant();
        }

        return (category, [.. tags.Take(6)], publisher);

        static void AddTag(List<string> target, string tag)
        {
            if (!target.Contains(tag, StringComparer.Ordinal)) target.Add(tag);
        }
    }

    private static string? MapEnglishKeywordToChineseTag(string keyword)
    {
        return keyword.Trim().ToLowerInvariant() switch
        {
            "notion" or "notes" or "memory" or "wiki" or "knowledge" => "笔记与记忆",
            "documentation" or "docs" or "document" or "files" => "文件和文档",
            "productivity" or "workflow" or "automation" => "自动化与工作流",
            "code" or "git" or "github" or "coding" => "代码",
            "pull-request" or "pr" => "拉取请求",
            "engineering" => "工程",
            "design" or "ui" or "figma" => "设计与媒体",
            "database" or "sql" or "data" or "analytics" => "数据库",
            "tasks" or "issues" or "project" or "workorder" => "工单和任务",
            "manufacturing" or "industrial" or "mes" or "wms" => "制造业",
            "mail" or "email" or "calendar" or "chat" => "邮件和消息",
            "security" or "it" => "IT 与安全",
            "finance" => "财务",
            "mcp" or "api" => "API",
            _ => keyword.Length is >= 2 and <= 16 && keyword.Any(c => c > 127) ? keyword.Trim() : null
        };
    }

    private static string NormalizeBrandColor(string? raw, string originBadge)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return originBadge switch
            {
                "official" => "#1664FF",
                "community" => "#059669",
                _ => "#4F46E5"
            };
        }
        var trimmed = raw.Trim();
        return HexColorRegex.IsMatch(trimmed) ? trimmed : throw Invalid();
    }
}
