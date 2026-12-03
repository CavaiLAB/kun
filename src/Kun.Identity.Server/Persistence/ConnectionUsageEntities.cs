using Kun.Core.Domain;

namespace Kun.Identity.Server;

internal sealed class ConnectionUsageRow : IMultiTenant
{
    public string TenantId { get; set; } = "";
    public Guid MembershipId { get; set; }
    public string ConnectorId { get; set; } = "";
    public DateOnly Date { get; set; }
    public long Requests { get; set; }
    public long Refused { get; set; }
    public long UpstreamErrors { get; set; }
}

internal sealed class ConnectionStreamSlot : IMultiTenant
{
    public string TenantId { get; set; } = "";
    public Guid MembershipId { get; set; }
    public int Slot { get; set; }
    public Guid LeaseId { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

// 后台仅用租户及日期找到已过期的数据；成员编号、连接器和计数留在强制 RLS 表中。
internal sealed class ConnectionUsageDay
{
    public DateOnly Date { get; set; }
    public Guid OwnerTenantId { get; set; }
}
