namespace Kun.Identity.Server;

internal sealed class ConnectionAccessCache
{
    private const int Capacity = 1024;
    private readonly Dictionary<(Guid Grant, long Version), Entry> _entries = new();
    private readonly object _lock = new();
    private long _generation;

    private sealed class Entry(ConnectionGrantRow grant, string token, DateTimeOffset until)
    {
        internal string Tenant { get; } = grant.TenantId;
        internal Guid Member { get; } = grant.MembershipId;
        internal string Connector { get; } = grant.ConnectorId;
        internal string Access { get; } = token;
        internal DateTimeOffset Until { get; } = until;
    }

    internal string? Find(ConnectionGrantRow grant, DateTimeOffset now, out long generation)
    {
        lock (_lock)
        {
            generation = _generation;
            var key = (grant.Id, grant.TokenVersion);
            if (!_entries.TryGetValue(key, out var entry)) return null;
            if (entry.Until > now) return entry.Access;
            _entries.Remove(key);
            return null;
        }
    }

    internal void Remember(ConnectionGrantRow grant, string access, DateTimeOffset? expires, DateTimeOffset now, long generation)
    {
        if (expires is not { } until || until <= now) return;
        lock (_lock)
        {
            if (generation != _generation) return;
            if (_entries.Count >= Capacity) _entries.Remove(_entries.MinBy(item => item.Value.Until).Key);
            _entries[(grant.Id, grant.TokenVersion)] = new Entry(grant, access, until);
        }
    }

    internal void Forget(Guid tenant, Guid? member = null, string? connector = null, Guid? grant = null)
    {
        var tenantId = tenant.ToString("D");
        lock (_lock)
        {
            ++_generation;
            foreach (var item in _entries.Where(item => item.Value.Tenant == tenantId &&
                (member is null || member == item.Value.Member) && (connector is null || connector == item.Value.Connector) &&
                (grant is null || grant == item.Key.Grant)).ToArray()) _entries.Remove(item.Key);
        }
    }

    internal int Prune(DateTimeOffset now)
    {
        lock (_lock)
        {
            var expired = _entries.Where(item => item.Value.Until <= now).Select(item => item.Key).ToArray();
            foreach (var key in expired) _entries.Remove(key);
            return expired.Length;
        }
    }

    internal void Clear()
    {
        lock (_lock) { ++_generation; _entries.Clear(); }
    }
}
