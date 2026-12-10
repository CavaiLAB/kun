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

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        MapMetering(modelBuilder);
        var upstream = modelBuilder.Entity<Upstream>();
        upstream.ToTable("upstreams").HasKey(x => x.Id);
        upstream.Property(x => x.CatalogId).HasColumnName("catalog_id");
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
    }
}

internal sealed class Upstream
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string? CatalogId { get; set; }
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
