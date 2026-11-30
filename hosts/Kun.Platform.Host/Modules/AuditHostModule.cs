using Kun.Audit;

namespace Kun.Platform.Host;

internal sealed class AuditHostModule : IPlatformHostModule
{
    public PlatformComponent Component { get; } = new("qian.audit", "Kun.Audit.AuditComponent, Kun.Audit.EntityFrameworkCore", _ => new AuditComponent(), services =>
    {
        services.AddAppData<AuditDbContext>(AuditDbContext.Schema);
        if (services.ConfigString("chain", "platformRole") is not null) services.AddData<PlatformAuditDbContext>(AuditDbContext.Schema, "PlatformAudit");
    });
}
