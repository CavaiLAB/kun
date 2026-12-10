using Microsoft.EntityFrameworkCore;

namespace Kun.ModelGateway;

internal sealed class ModelLimit
{
    public Guid TenantId { get; set; }
    public string Actor { get; set; } = "";
    public string ModelGroup { get; set; } = "";
    public bool? Enabled { get; set; }
    public string? Period { get; set; }
    public decimal? Credits { get; set; }
    public decimal? DefaultMemberCredits { get; set; }
    public long? TokensPerMinute { get; set; }
}

internal sealed class ModelMeterEvent
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Actor { get; set; } = "";
    public string ModelName { get; set; } = "";
    public string ModelGroup { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public string Unit { get; set; } = "token";
    public string Source { get; set; } = "reported";
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CachedTokens { get; set; }
    public decimal Credits { get; set; }
}

internal sealed class ModelUsageReservation
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Actor { get; set; } = "";
    public string ModelName { get; set; } = "";
    public string ModelGroup { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public long Tokens { get; set; }
    public decimal Credits { get; set; }
}

public sealed partial class ModelCatalogDbContext
{
    internal DbSet<ModelLimit> ModelLimits => Set<ModelLimit>();
    internal DbSet<ModelMeterEvent> MeterEvents => Set<ModelMeterEvent>();
    internal DbSet<ModelUsageReservation> ModelUsageReservations => Set<ModelUsageReservation>();

    private static void MapMetering(ModelBuilder modelBuilder)
    {
        var limits = modelBuilder.Entity<ModelLimit>();
        limits.HasAnnotation("Qian:CrossTenantManagement", true);
        limits.ToTable("model_limits").HasKey(row => new { row.TenantId, row.Actor, row.ModelGroup });
        limits.Property(row => row.Actor).HasMaxLength(200);
        limits.Property(row => row.ModelGroup).HasMaxLength(96);
        limits.Property(row => row.Period).HasMaxLength(8);
        limits.Property(row => row.Credits).HasPrecision(28, 12);
        limits.Property(row => row.DefaultMemberCredits).HasPrecision(28, 12);

        var events = modelBuilder.Entity<ModelMeterEvent>();
        events.HasAnnotation("Qian:CrossTenantManagement", true);
        events.ToTable("meter_events").HasKey(row => row.Id);
        events.Property(row => row.Actor).HasMaxLength(200);
        events.Property(row => row.ModelName).HasMaxLength(96);
        events.Property(row => row.ModelGroup).HasMaxLength(96);
        events.Property(row => row.Unit).HasMaxLength(12);
        events.Property(row => row.Source).HasMaxLength(12);
        events.Property(row => row.Credits).HasPrecision(28, 12);
        events.HasIndex(row => new { row.TenantId, row.At });
        events.HasIndex(row => new { row.TenantId, row.Actor, row.ModelGroup, row.At });

        var reservations = modelBuilder.Entity<ModelUsageReservation>();
        reservations.HasAnnotation("Qian:CrossTenantManagement", true);
        reservations.ToTable("model_usage_reservations").HasKey(row => row.Id);
        reservations.Property(row => row.Actor).HasMaxLength(200);
        reservations.Property(row => row.ModelName).HasMaxLength(96);
        reservations.Property(row => row.ModelGroup).HasMaxLength(96);
        reservations.Property(row => row.Credits).HasPrecision(28, 12);
        reservations.HasIndex(row => new { row.TenantId, row.ExpiresAt });
    }
}
