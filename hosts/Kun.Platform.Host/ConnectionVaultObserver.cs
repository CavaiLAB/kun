using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kun.Audit;
using Kun.Configuration;
using Kun.Core.MultiTenancy;
using Kun.Errors;
using Kun.Runtime;

namespace Kun.Platform.Host;

internal sealed class ConnectionVaultObserver(IPluginContext identity, ITenantContext tenant) : ISecretAccessObserver
{
    public async ValueTask RecordAsync(SecretAccessEvent access, CancellationToken cancellationToken = default)
    {
        var tenantId = tenant.TenantId?.ToString("D");
        if (access.TenantId != tenantId || access.Caller != "qian.identity.server")
            throw new ErrorException(new Error(PlatformErrors.AuthzDenied));
        string? member = null;
        if (tenantId is not null && access.Allowed)
        {
            var reference = SecretReference.Parse(access.Reference);
            var parts = reference.Path.Split('/');
            if (reference.Scope != "tenant" || parts.Length != 5 || parts[0] != tenantId || parts[1] != "connections" ||
                !Guid.TryParseExact(parts[3], "D", out var id) || !Guid.TryParseExact(parts[4], "D", out _))
                throw new ErrorException(new Error(PlatformErrors.AuthzDenied));
            member = id.ToString("D");
        }
        var capability = access.Operation switch
        {
            SecretOperations.Resolve => ConfigEvents.SecretResolveCapabilityId,
            SecretOperations.Write => ConfigEvents.SecretWriteCapabilityId,
            SecretOperations.Rotate => ConfigEvents.SecretRotateCapabilityId,
            SecretOperations.Delete => ConfigEvents.SecretDeleteCapabilityId,
            SecretOperations.Rewrap => ConfigEvents.SecretRewrapCapabilityId,
            _ => throw new ErrorException(new Error(PlatformErrors.InputInvalid))
        };
        var payload = JsonSerializer.SerializeToElement(new { operation = access.Operation, allowed = access.Allowed, version = access.Version });
        var trace = Activity.Current?.TraceId.ToHexString() ?? ActivityTraceId.CreateRandom().ToHexString();
        var record = new AuditRecord(Guid.CreateVersion7(), tenantId, "service", access.Caller, member, capability, "connections-v1",
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload.GetRawText()))), "api", null,
            access.Allowed ? "success" : "denied", trace, DateTimeOffset.UtcNow, payload);
        if (tenantId is null) await identity.Audit().AppendPlatformAsync(identity, record, cancellationToken).ConfigureAwait(false);
        else await identity.Scoped(new ScopeKey("tenant", tenantId)).Audit().AppendAsync(record, cancellationToken).ConfigureAwait(false);
    }
}
