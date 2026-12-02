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
    private const string ConnectionAuditActor = "qian.identity.server";

    public async ValueTask RecordAsync(SecretAccessEvent access, CancellationToken cancellationToken = default)
    {
        var tenantId = tenant.TenantId?.ToString("D");
        var record = Record(access, tenantId);
        if (tenantId is null) await identity.Audit().AppendPlatformAsync(identity, record, cancellationToken).ConfigureAwait(false);
        else await identity.Audit().AppendAsync(record, cancellationToken).ConfigureAwait(false);
    }

    internal static AuditRecord Record(SecretAccessEvent access, string? tenantId)
    {
        var trusted = access.TenantId == tenantId && access.Caller == ConnectionAuditActor;
        var member = trusted && tenantId is not null ? Member(access.Reference, tenantId) : null;
        if (access.Allowed && (!trusted || (tenantId is not null && member is null)))
            throw new ErrorException(new Error(SecretErrors.AccessDenied));

        var capability = access.Operation switch
        {
            SecretOperations.Resolve => ConfigEvents.SecretResolveCapabilityId,
            SecretOperations.Write => ConfigEvents.SecretWriteCapabilityId,
            SecretOperations.Rotate => ConfigEvents.SecretRotateCapabilityId,
            SecretOperations.Delete => ConfigEvents.SecretDeleteCapabilityId,
            SecretOperations.Rewrap => ConfigEvents.SecretRewrapCapabilityId,
            _ => throw new ErrorException(new Error(PlatformErrors.InputInvalid))
        };
        var payload = JsonSerializer.SerializeToElement(new { operation = access.Operation, allowed = access.Allowed, version = trusted ? access.Version : null });
        var trace = Activity.Current?.TraceId.ToHexString() ?? ActivityTraceId.CreateRandom().ToHexString();
        return new AuditRecord(Guid.CreateVersion7(), tenantId, "service", ConnectionAuditActor, member, capability, "connections-v1",
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload.GetRawText()))), "api", null,
            access.Allowed ? "success" : trusted ? Failure(access.Outcome) : SecretErrors.AccessDenied.Code, trace, DateTimeOffset.UtcNow, payload);
    }

    private static string? Member(string reference, string tenant)
    {
        if (!SecretReference.IsValid(reference)) return null;
        var parsed = SecretReference.Parse(reference);
        var parts = parsed.Path.Split('/');
        return parsed.Scope == "tenant" && parts.Length == 5 && parts[0] == tenant && parts[1] == "connections" &&
            Guid.TryParseExact(parts[3], "D", out var member) && Guid.TryParseExact(parts[4], "D", out _)
            ? member.ToString("D") : null;
    }

    private static string Failure(string outcome) => outcome switch
    {
        "SECRET_REFERENCE_INVALID" or "SECRET_ACCESS_DENIED" or "SECRET_NOT_FOUND" or "SECRET_UNAVAILABLE" or
        "SECRET_INTEGRITY_FAILED" or "CONFLICT" or "INPUT_INVALID" => outcome,
        _ => SecretErrors.Unavailable.Code
    };
}
