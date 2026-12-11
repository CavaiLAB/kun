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
    public const string Schema = "plugin_qian_model_gateway";
    internal DbSet<Upstream> Upstreams => Set<Upstream>();
    internal DbSet<CatalogModel> Models => Set<CatalogModel>();
    internal DbSet<CatalogChange> Changes => Set<CatalogChange>();
    internal DbSet<GpuWorksUsageReceipt> GpuWorksUsage => Set<GpuWorksUsageReceipt>();
    internal DbSet<QuotaTierRow> QuotaTiers => Set<QuotaTierRow>();
    internal DbSet<TenantQuotaPolicyRow> QuotaPolicies => Set<TenantQuotaPolicyRow>();
    internal DbSet<UserQuotaRow> UserQuotas => Set<UserQuotaRow>();
    internal DbSet<ModelUsageDailyRow> UsageDaily => Set<ModelUsageDailyRow>();
    internal DbSet<ModelUsageEventRow> UsageEvents => Set<ModelUsageEventRow>();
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
        usage.HasAnnotation("Qian:CrossTenantManagement", true);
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
        userQuota.HasAnnotation("Qian:CrossTenantManagement", true);
        userQuota.Property(x => x.BonusCredits).HasPrecision(18, 4);
        userQuota.Property(x => x.CustomCreditLimit).HasPrecision(18, 4);
        userQuota.Property(x => x.Revision).IsConcurrencyToken();

        var daily = modelBuilder.Entity<ModelUsageDailyRow>();
        daily.ToTable("model_usage_daily").HasKey(x => new { x.TenantId, x.Subject, x.Day });
        daily.HasAnnotation("Qian:CrossTenantManagement", true);
        daily.Property(x => x.Credits).HasPrecision(18, 6);
        daily.Property(x => x.ModelBreakdownJson).HasColumnName("model_breakdown").HasColumnType("jsonb");
        daily.Property(x => x.EffortBreakdownJson).HasColumnName("effort_breakdown").HasColumnType("jsonb");
        daily.HasIndex(x => x.Day);
        daily.HasIndex(x => new { x.Subject, x.Day });

        var ev = modelBuilder.Entity<ModelUsageEventRow>();
        ev.ToTable("model_usage_events").HasKey(x => x.Id);
        ev.HasAnnotation("Qian:CrossTenantManagement", true);
        ev.Property(x => x.Credits).HasPrecision(18, 6);
        ev.HasIndex(x => x.OccurredAt);
        ev.HasIndex(x => new { x.TenantId, x.Subject, x.OccurredAt });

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
    public string LogicalModel { get; set; } = "";
    public string UpstreamId { get; set; } = "";
    public bool Streaming { get; set; }
    public string ReasoningEffort { get; set; } = "none";
    public bool FastMode { get; set; }
    public long PromptTokens { get; set; }
    public long CompletionTokens { get; set; }
    public long CachedTokens { get; set; }
    public long TotalTokens { get; set; }
    public decimal Credits { get; set; }
    public long DurationMs { get; set; }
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
