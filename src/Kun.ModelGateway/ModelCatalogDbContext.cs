using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kun.Core.MultiTenancy;
using Kun.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Kun.ModelGateway;

/// <summary>全平台模型目录及与写操作同事务保存的变更记录。</summary>
public sealed partial class ModelCatalogDbContext(DbContextOptions<ModelCatalogDbContext> options, ITenantContext tenant) : KunStrictDbContext(options, tenant)
{
    /// <summary>模型服务独立的数据库 schema。</summary>
    public const string Schema = "plugin_kun_model_gateway";
    internal DbSet<Upstream> Upstreams => Set<Upstream>();
    internal DbSet<CatalogModel> Models => Set<CatalogModel>();
    internal DbSet<CatalogChange> Changes => Set<CatalogChange>();
    internal DbSet<GpuWorksUsageReceipt> GpuWorksUsage => Set<GpuWorksUsageReceipt>();
    internal DbSet<QuotaTierRow> QuotaTiers => Set<QuotaTierRow>();
    internal DbSet<TenantQuotaPolicyRow> QuotaPolicies => Set<TenantQuotaPolicyRow>();
    internal DbSet<UserQuotaRow> UserQuotas => Set<UserQuotaRow>();
    internal DbSet<ModelUsageDailyRow> UsageDaily => Set<ModelUsageDailyRow>();
    internal DbSet<ModelUsageEventRow> UsageEvents => Set<ModelUsageEventRow>();
    internal DbSet<CreditLedgerEntryRow> CreditLedgerEntries => Set<CreditLedgerEntryRow>();
    internal DbSet<DshSessionSummaryRow> DshSessionSummaries => Set<DshSessionSummaryRow>();
    internal DbSet<DshToolInvocationRow> DshToolInvocations => Set<DshToolInvocationRow>();
    internal DbSet<DshMemberDailyActivityRow> DshMemberDailyActivities => Set<DshMemberDailyActivityRow>();
    internal DbSet<DshRuntimePolicyRow> DshRuntimePolicies => Set<DshRuntimePolicyRow>();
    internal DbSet<ProviderDirectorySnapshotRow> ProviderDirectorySnapshots => Set<ProviderDirectorySnapshotRow>();
    internal DbSet<VaultItemRow> VaultItems => Set<VaultItemRow>();
    internal DbSet<VaultVersionRow> VaultVersions => Set<VaultVersionRow>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        MapMetering(modelBuilder);
        var upstream = modelBuilder.Entity<Upstream>();
        upstream.ToTable("upstreams").HasKey(x => x.Id);
        upstream.Property(x => x.CatalogId).HasColumnName("catalog_id");
        upstream.Property(x => x.VaultItemId).HasColumnName("vault_item_id");
        upstream.Property(x => x.ConnectionMode).HasColumnName("connection_mode").HasDefaultValue("public");
        upstream.Property(x => x.ApiKeysJson).HasColumnName("api_keys").HasColumnType("jsonb");
        upstream.Property(x => x.ManagementJson).HasColumnName("management").HasColumnType("jsonb");
        upstream.Property(x => x.DeploymentSourcesJson).HasColumnName("deployment_sources").HasColumnType("jsonb");
        upstream.Property(x => x.CandidateModels).HasColumnName("candidate_models").HasDefaultValueSql("'{}'::text[]");
        upstream.Property(x => x.ProbeJson).HasColumnName("probe").HasColumnType("jsonb");
        upstream.Property(x => x.ProbeBinding).HasColumnName("probe_binding");
        upstream.Property(x => x.Revision).IsConcurrencyToken();
        var model = modelBuilder.Entity<CatalogModel>();
        model.ToTable("models").HasKey(x => x.Name);
        model.Property(x => x.CapabilityJson).HasColumnName("capabilities").HasColumnType("jsonb");
        model.Property(x => x.Revision).IsConcurrencyToken();
        model.HasOne<Upstream>().WithMany().HasForeignKey(x => x.UpstreamId).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<CatalogChange>().ToTable("changes").HasKey(x => new { x.Actor, x.Key });
        var usage = modelBuilder.Entity<GpuWorksUsageReceipt>();
        // 用量是平台对账数据，只经运营权限按上游读取。租户列标识调用归属。
        usage.HasAnnotation("Kun:CrossTenantManagement", true);
        usage.ToTable("gpuworks_usage").HasKey(x => x.Id);
        usage.HasIndex(x => new { x.UpstreamId, x.At });

        var tier = modelBuilder.Entity<QuotaTierRow>();
        tier.ToTable("quota_tiers").HasKey(x => x.Id);
        tier.Property(x => x.CreditLimit).HasPrecision(18, 4);
        tier.Property(x => x.Revision).IsConcurrencyToken();

        var policy = modelBuilder.Entity<TenantQuotaPolicyRow>();
        policy.ToTable("tenant_quota_policies").HasKey(x => x.ScopeKey);
        policy.Property(x => x.Revision).IsConcurrencyToken();

        var userQuota = modelBuilder.Entity<UserQuotaRow>();
        userQuota.ToTable("user_quotas").HasKey(x => new { x.TenantId, x.Subject });
        userQuota.HasAnnotation("Kun:CrossTenantManagement", true);
        userQuota.Property(x => x.BonusCredits).HasPrecision(18, 4);
        userQuota.Property(x => x.CustomCreditLimit).HasPrecision(18, 4);
        userQuota.Property(x => x.Revision).IsConcurrencyToken();

        var daily = modelBuilder.Entity<ModelUsageDailyRow>();
        daily.ToTable("model_usage_daily").HasKey(x => new { x.TenantId, x.Subject, x.Day });
        daily.HasAnnotation("Kun:CrossTenantManagement", true);
        daily.Property(x => x.Credits).HasPrecision(18, 6);
        daily.Property(x => x.ModelBreakdownJson).HasColumnName("model_breakdown").HasColumnType("jsonb");
        daily.Property(x => x.EffortBreakdownJson).HasColumnName("effort_breakdown").HasColumnType("jsonb");
        daily.HasIndex(x => x.Day);
        daily.HasIndex(x => new { x.Subject, x.Day });

        var ev = modelBuilder.Entity<ModelUsageEventRow>();
        ev.ToTable("model_usage_events").HasKey(x => x.Id);
        ev.HasAnnotation("Kun:CrossTenantManagement", true);
        ev.Property(x => x.Credits).HasPrecision(18, 6);
        ev.Property(x => x.RequestId).HasMaxLength(128).HasDefaultValue("");
        ev.Property(x => x.ServedModel).HasMaxLength(128).HasDefaultValue("");
        ev.Property(x => x.SessionId).HasMaxLength(128);
        ev.Property(x => x.ParentSessionId).HasMaxLength(128);
        ev.Property(x => x.AgentRole).HasMaxLength(32).HasDefaultValue("main");
        ev.Property(x => x.RunMode).HasMaxLength(32).HasDefaultValue("default");
        ev.Property(x => x.RuntimeHost).HasMaxLength(32).HasDefaultValue("desktop");
        ev.Property(x => x.DshVersion).HasMaxLength(48).HasDefaultValue("");
        ev.Property(x => x.HttpStatus).HasDefaultValue(200);
        ev.Property(x => x.FinishReason).HasMaxLength(32).HasDefaultValue("stop");
        ev.Property(x => x.ErrorCode).HasMaxLength(64);
        ev.HasIndex(x => x.OccurredAt);
        ev.HasIndex(x => new { x.TenantId, x.Day });
        ev.HasIndex(x => new { x.TenantId, x.Subject, x.OccurredAt });
        ev.HasIndex(x => new { x.TenantId, x.SessionId, x.OccurredAt });

        var ledger = modelBuilder.Entity<CreditLedgerEntryRow>();
        ledger.ToTable("credit_ledger_entries").HasKey(x => x.Id);
        ledger.HasAnnotation("Kun:CrossTenantManagement", true);
        ledger.Property(x => x.Subject).HasMaxLength(128);
        ledger.Property(x => x.Day).HasMaxLength(16);
        ledger.Property(x => x.EntryKind).HasMaxLength(32);
        ledger.Property(x => x.SessionId).HasMaxLength(128);
        ledger.Property(x => x.Title).HasMaxLength(240);
        ledger.Property(x => x.Subtitle).HasMaxLength(240);
        ledger.Property(x => x.LogicalModel).HasMaxLength(128);
        ledger.Property(x => x.DeltaCredits).HasPrecision(18, 6);
        ledger.HasIndex(x => new { x.TenantId, x.Subject, x.Day });
        ledger.HasIndex(x => new { x.TenantId, x.Subject, x.OccurredAt });
        ledger.HasIndex(x => new { x.TenantId, x.SessionId });

        var sessionSummary = modelBuilder.Entity<DshSessionSummaryRow>();
        sessionSummary.ToTable("dsh_session_summaries").HasKey(x => new { x.TenantId, x.SessionId });
        sessionSummary.HasAnnotation("Kun:CrossTenantManagement", true);
        sessionSummary.Property(x => x.SessionId).HasMaxLength(128);
        sessionSummary.Property(x => x.Subject).HasMaxLength(128);
        sessionSummary.Property(x => x.ParentSessionId).HasMaxLength(128);
        sessionSummary.Property(x => x.Title).HasMaxLength(240);
        sessionSummary.Property(x => x.Cwd).HasMaxLength(300);
        sessionSummary.Property(x => x.RunMode).HasMaxLength(32).HasDefaultValue("default");
        sessionSummary.Property(x => x.RuntimeHost).HasMaxLength(32).HasDefaultValue("desktop");
        sessionSummary.Property(x => x.DshVersion).HasMaxLength(48).HasDefaultValue("");
        sessionSummary.Property(x => x.TotalCredits).HasPrecision(18, 6);
        sessionSummary.Property(x => x.CompositionJson).HasColumnName("composition").HasColumnType("jsonb");
        sessionSummary.Property(x => x.TrajectoryStepsJson).HasColumnName("trajectory_steps").HasColumnType("jsonb");
        sessionSummary.Property(x => x.WorkspaceItemsJson).HasColumnName("workspace_items").HasColumnType("jsonb");
        sessionSummary.HasIndex(x => new { x.TenantId, x.Subject, x.LastActiveAt });
        sessionSummary.HasIndex(x => new { x.TenantId, x.ParentSessionId });

        var toolCall = modelBuilder.Entity<DshToolInvocationRow>();
        toolCall.ToTable("dsh_tool_invocations").HasKey(x => new { x.TenantId, x.SessionId, x.CallId });
        toolCall.HasAnnotation("Kun:CrossTenantManagement", true);
        toolCall.Property(x => x.SessionId).HasMaxLength(128);
        toolCall.Property(x => x.CallId).HasMaxLength(128);
        toolCall.Property(x => x.Subject).HasMaxLength(128);
        toolCall.Property(x => x.Day).HasMaxLength(16);
        toolCall.Property(x => x.ToolName).HasMaxLength(128);
        toolCall.Property(x => x.SourceKind).HasMaxLength(24);
        toolCall.Property(x => x.SourceId).HasMaxLength(128);
        toolCall.Property(x => x.ErrorCode).HasMaxLength(64);
        toolCall.Property(x => x.SummaryText).HasMaxLength(500);
        toolCall.HasIndex(x => new { x.TenantId, x.Day, x.SourceKind, x.SourceId });
        toolCall.HasIndex(x => new { x.TenantId, x.Subject, x.Day });

        var memberDaily = modelBuilder.Entity<DshMemberDailyActivityRow>();
        memberDaily.ToTable("dsh_member_daily_activities").HasKey(x => new { x.TenantId, x.Subject, x.Day });
        memberDaily.HasAnnotation("Kun:CrossTenantManagement", true);
        memberDaily.Property(x => x.Subject).HasMaxLength(128);
        memberDaily.Property(x => x.Day).HasMaxLength(16);
        memberDaily.Property(x => x.RuntimeHost).HasMaxLength(32).HasDefaultValue("desktop");
        memberDaily.Property(x => x.DshVersion).HasMaxLength(48).HasDefaultValue("");
        memberDaily.Property(x => x.EnabledPluginsJson).HasColumnName("enabled_plugins").HasColumnType("jsonb");
        memberDaily.Property(x => x.WorkspacesJson).HasColumnName("workspaces").HasColumnType("jsonb");
        memberDaily.Property(x => x.ProgramCountsJson).HasColumnName("program_counts").HasColumnType("jsonb");
        memberDaily.HasIndex(x => new { x.TenantId, x.Day });
        memberDaily.HasIndex(x => new { x.Subject, x.Day });

        var dshPolicy = modelBuilder.Entity<DshRuntimePolicyRow>();
        dshPolicy.ToTable("dsh_runtime_policies").HasKey(x => x.ScopeKey);
        dshPolicy.Property(x => x.DocumentJson).HasColumnName("document").HasColumnType("jsonb");
        dshPolicy.Property(x => x.Revision).IsConcurrencyToken();

        var snapshot = modelBuilder.Entity<ProviderDirectorySnapshotRow>();
        snapshot.ToTable("provider_directory_snapshots").HasKey(x => x.SourceKey);

        var vaultItem = modelBuilder.Entity<VaultItemRow>();
        vaultItem.ToTable("vault_items").HasKey(x => x.Id);
        vaultItem.Property(x => x.EntriesJson).HasColumnName("entries").HasColumnType("jsonb");
        vaultItem.Property(x => x.Tags).HasDefaultValueSql("'{}'::text[]");
        vaultItem.Property(x => x.Revision).IsConcurrencyToken();
        vaultItem.HasIndex(x => new { x.Category, x.Environment });

        var vaultVersion = modelBuilder.Entity<VaultVersionRow>();
        vaultVersion.ToTable("vault_versions").HasKey(x => new { x.ItemId, x.Version });
        vaultVersion.Property(x => x.EntriesJson).HasColumnName("entries").HasColumnType("jsonb");
        vaultVersion.Property(x => x.ChangedKeys).HasDefaultValueSql("'{}'::text[]");
        vaultVersion.HasOne<VaultItemRow>().WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Cascade);

        upstream.HasOne<VaultItemRow>().WithMany().HasForeignKey(x => x.VaultItemId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class QuotaTierRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Period { get; set; } = "monthly";
    public long? TokenLimit { get; set; }
    public decimal? CreditLimit { get; set; }
    public int AlertPercent { get; set; } = 80;
    public string? MaxReasoningEffort { get; set; }
    public bool IsDefault { get; set; }
    public bool IsBuiltin { get; set; }
    public int SortOrder { get; set; }
    public int Revision { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class TenantQuotaPolicyRow
{
    public string ScopeKey { get; set; } = "platform";
    public string DefaultTierId { get; set; } = "standard";
    public bool EnforceQuota { get; set; } = true;
    public int Revision { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class UserQuotaRow
{
    public Guid TenantId { get; set; }
    public string Subject { get; set; } = "";
    public string? DisplayName { get; set; }
    public string? Handle { get; set; }
    public string? TierId { get; set; }
    public long BonusTokens { get; set; }
    public decimal BonusCredits { get; set; }
    public long? CustomTokenLimit { get; set; }
    public decimal? CustomCreditLimit { get; set; }
    public bool Suspended { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset? CycleResetAt { get; set; }
    public int Revision { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class ModelUsageDailyRow
{
    public Guid TenantId { get; set; }
    public string Subject { get; set; } = "";
    public string Day { get; set; } = "";
    public int Requests { get; set; }
    public long PromptTokens { get; set; }
    public long CompletionTokens { get; set; }
    public long CachedTokens { get; set; }
    public long TotalTokens { get; set; }
    public decimal Credits { get; set; }
    public long MaxDurationMs { get; set; }
    public long TotalDurationMs { get; set; }
    public int FastRequests { get; set; }
    public string ModelBreakdownJson { get; set; } = "{}";
    public string EffortBreakdownJson { get; set; } = "{}";
}

internal sealed class ModelUsageEventRow
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Subject { get; set; } = "";
    public DateTimeOffset OccurredAt { get; set; }
    public string Day { get; set; } = "";
    public string RequestId { get; set; } = "";
    public string LogicalModel { get; set; } = "";
    public string UpstreamId { get; set; } = "";
    public string ServedModel { get; set; } = "";
    public string? SessionId { get; set; }
    public string? ParentSessionId { get; set; }
    public int TurnNumber { get; set; }
    public int StepNumber { get; set; }
    public string AgentRole { get; set; } = "main";
    public string RunMode { get; set; } = "default";
    public string RuntimeHost { get; set; } = "desktop";
    public string DshVersion { get; set; } = "";
    public int ToolsCount { get; set; }
    public bool Streaming { get; set; }
    public string ReasoningEffort { get; set; } = "none";
    public bool FastMode { get; set; }
    public long PromptTokens { get; set; }
    public long CompletionTokens { get; set; }
    public long CachedTokens { get; set; }
    public long CacheWriteTokens { get; set; }
    public long ReasoningTokens { get; set; }
    public long TotalTokens { get; set; }
    public decimal Credits { get; set; }
    public int TtftMs { get; set; }
    public int DecodeMs { get; set; }
    public long DurationMs { get; set; }
    public int RetryCount { get; set; }
    public int HttpStatus { get; set; } = 200;
    public string FinishReason { get; set; } = "stop";
    public string? ErrorCode { get; set; }
}

internal sealed class CreditLedgerEntryRow
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Subject { get; set; } = "";
    public string Day { get; set; } = "";
    public string EntryKind { get; set; } = "call_consume";
    public string? SessionId { get; set; }
    public Guid? CallEventId { get; set; }
    public string Title { get; set; } = "";
    public string? Subtitle { get; set; }
    public string? LogicalModel { get; set; }
    public decimal DeltaCredits { get; set; }
    public long DeltaTokens { get; set; }
    public long CachedTokens { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}

internal sealed class DshSessionSummaryRow
{
    public Guid TenantId { get; set; }
    public string SessionId { get; set; } = "";
    public string Subject { get; set; } = "";
    public string? ParentSessionId { get; set; }
    public string Title { get; set; } = "";
    public string? Cwd { get; set; }
    public string RunMode { get; set; } = "default";
    public string RuntimeHost { get; set; } = "desktop";
    public string DshVersion { get; set; } = "";
    public int Turns { get; set; }
    public int Steps { get; set; }
    public int ToolCalls { get; set; }
    public int SkillLoads { get; set; }
    public int Compactions { get; set; }
    public int FilesRead { get; set; }
    public int FilesWritten { get; set; }
    public int LinesAdded { get; set; }
    public int LinesRemoved { get; set; }
    public int CommandsRun { get; set; }
    public int CommandsFailed { get; set; }
    public long LlmMs { get; set; }
    public long ToolMs { get; set; }
    public long TtftMs { get; set; }
    public long DecodeMs { get; set; }
    public long TotalTokens { get; set; }
    public long CachedTokens { get; set; }
    public long ReasoningTokens { get; set; }
    public decimal TotalCredits { get; set; }
    public string CompositionJson { get; set; } = "{}";
    public string TrajectoryStepsJson { get; set; } = "[]";
    public string WorkspaceItemsJson { get; set; } = "{}";
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset LastActiveAt { get; set; }
}

internal sealed class DshToolInvocationRow
{
    public Guid TenantId { get; set; }
    public string SessionId { get; set; } = "";
    public string CallId { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Day { get; set; } = "";
    public int TurnNumber { get; set; }
    public int StepNumber { get; set; }
    public string ToolName { get; set; } = "";
    public string SourceKind { get; set; } = "builtin";
    public string SourceId { get; set; } = "";
    public int SchemaTokens { get; set; }
    public int DurationMs { get; set; }
    public bool IsError { get; set; }
    public string? ErrorCode { get; set; }
    public string? SummaryText { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}

internal sealed class DshMemberDailyActivityRow
{
    public Guid TenantId { get; set; }
    public string Subject { get; set; } = "";
    public string Day { get; set; } = "";
    public int ActiveSeconds { get; set; }
    public int SessionsCount { get; set; }
    public int TurnsCount { get; set; }
    public int StepsCount { get; set; }
    public int ToolCallsCount { get; set; }
    public int PluginCallsCount { get; set; }
    public int McpCallsCount { get; set; }
    public int SkillLoadsCount { get; set; }
    public int SubagentsSpawned { get; set; }
    public int FilesRead { get; set; }
    public int FilesWritten { get; set; }
    public int LinesAdded { get; set; }
    public int LinesRemoved { get; set; }
    public int CommandsRun { get; set; }
    public int CommandsSucceeded { get; set; }
    public int ScheduledJobsRun { get; set; }
    public int SandboxSessions { get; set; }
    public string RuntimeHost { get; set; } = "desktop";
    public string DshVersion { get; set; } = "";
    public string EnabledPluginsJson { get; set; } = "[]";
    public string WorkspacesJson { get; set; } = "[]";
    public string ProgramCountsJson { get; set; } = "{}";
    public DateTimeOffset FirstActiveAt { get; set; }
    public DateTimeOffset LastActiveAt { get; set; }
}

internal sealed class DshRuntimePolicyRow
{
    public string ScopeKey { get; set; } = "platform";
    public string DocumentJson { get; set; } = "{}";
    public int Revision { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class ProviderDirectorySnapshotRow
{
    public string SourceKey { get; set; } = "models.dev";
    public byte[] CompressedPayload { get; set; } = [];
    public int ProviderCount { get; set; }
    public int ModelCount { get; set; }
    public DateTimeOffset FetchedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

internal sealed class VaultItemRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Category { get; set; } = "model-provider";
    public string Environment { get; set; } = "production";
    public string FolderPath { get; set; } = "/";
    public string Description { get; set; } = "";
    public string? TargetUrl { get; set; }
    public string? ProviderPreset { get; set; }
    public string[] Tags { get; set; } = [];
    public string EntriesJson { get; set; } = "[]";
    public int CurrentVersion { get; set; } = 1;
    public int Revision { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
    public DateTimeOffset? LastRotatedAt { get; set; }
}

internal sealed class VaultVersionRow
{
    public string ItemId { get; set; } = "";
    public int Version { get; set; }
    public string EntriesJson { get; set; } = "[]";
    public string Summary { get; set; } = "";
    public string[] ChangedKeys { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
}

internal sealed class Upstream
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string? CatalogId { get; set; }
    public string? VaultItemId { get; set; }
    public string ConnectionMode { get; set; } = "public";
    public string? ApiKeysJson { get; set; }
    public string? ManagementJson { get; set; }
    public string[] CandidateModels { get; set; } = [];
    public string? DeploymentSourcesJson { get; set; }
    public string? ProbeJson { get; set; }
    public string? ProbeBinding { get; set; }
    public string Provider { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string? CredentialRef { get; set; }
    public int Revision { get; set; }
    public string Health { get; set; } = "unknown";
    public DateTimeOffset? CheckedAt { get; set; }
    public string? CheckedBinding { get; set; }
    public string[] Discovered { get; set; } = [];
}

internal sealed class CatalogModel
{
    public string Name { get; set; } = "";
    public string Label { get; set; } = "";
    public string UpstreamId { get; set; } = "";
    [JsonIgnore] public string? CapabilityJson { get; set; }
    [NotMapped] public ModelCapabilities? Capabilities => CapabilityJson is null ? null : JsonSerializer.Deserialize<ModelCapabilities>(CapabilityJson, JsonSerializerOptions.Web);
    public string RemoteName { get; set; } = "";
    public string Kind { get; set; } = "";
    public int Capacity { get; set; }
    public bool AllTenants { get; set; }
    public Guid[] Tenants { get; set; } = [];
    public bool Enabled { get; set; }
    public int Revision { get; set; }
}

internal sealed class CatalogChange
{
    public string Actor { get; set; } = "";
    public Guid Key { get; set; }
    public string Action { get; set; } = "";
    public string Resource { get; set; } = "";
    public string Digest { get; set; } = "";
    public DateTimeOffset At { get; set; }
}
