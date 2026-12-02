using System.Data.Common;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kun.Audit;
using Kun.Errors;
using Kun.Runtime;

namespace Kun.Identity.Server;

/// <summary>
/// 连接器代持授权的租户审计写入（契约草案第 10 节、ADR-025 §5.1 / §5.2）：
/// 写进目标租户的审计链，代成员操作时在 <see cref="AuditRecord.OnBehalfOf"/> 上记录成员编号；
/// 载荷字段采用小驼峰，绝不记录令牌、授权码、state、verifier、client secret、引用路径或对方错误原文。
/// </summary>
internal sealed class ConnectionAudit(IdentityAccountContext context)
{
    internal const string ContractVersion = "connections-v1";
    internal const string ServiceActor = "qian.identity.server";

    internal const string ConnectCapability = "qian.identity.server/connection.connect";
    internal const string DisconnectCapability = "qian.identity.server/connection.disconnect";
    internal const string RevokeCapability = "qian.identity.server/connection.revoke";
    internal const string RefreshCapability = "qian.identity.server/connection.refresh";
    internal const string EnableCapability = "qian.identity.server/connection.enable";
    internal const string DisableCapability = "qian.identity.server/connection.disable";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    // RFC 6749 §5.2 / RFC 6750 标准 OAuth 错误码白名单；除此之外一律记为 other（契约草案第 10 节）。
    private static readonly HashSet<string> StandardOAuthErrors = new(StringComparer.Ordinal)
    {
        "invalid_request", "invalid_client", "invalid_grant", "unauthorized_client",
        "unsupported_grant_type", "invalid_scope", "access_denied", "server_error",
        "temporarily_unavailable", "invalid_token", "insufficient_scope", "unsupported_token_type"
    };

    internal static string SanitizeOAuthError(string? code) =>
        code is not null && StandardOAuthErrors.Contains(code) ? code : "other";

    internal Task ConnectAsync(Guid tenantId, Guid personId, Guid membershipId, string connectorId, Guid grantId, IReadOnlyList<string> scopes, CancellationToken ct, DbTransaction? transaction = null) =>
        WriteAsync(tenantId, "user", personId.ToString("D"), membershipId.ToString("D"), ConnectCapability, "ui", "connector:" + connectorId, "success",
            new { connectorId, grantId, scopes }, ct, transaction);

    internal Task DisconnectAsync(Guid tenantId, Guid personId, Guid membershipId, string connectorId, Guid grantId, string upstreamRevocation, CancellationToken ct, DbTransaction? transaction = null) =>
        WriteAsync(tenantId, "user", personId.ToString("D"), membershipId.ToString("D"), DisconnectCapability, "ui", "connector:" + connectorId, "success",
            new { connectorId, grantId, upstreamRevocation }, ct, transaction);

    internal Task RevokeAsync(Guid tenantId, string actorType, string actorId, Guid membershipId, string connectorId, Guid grantId, string reason, string upstreamRevocation, string channel, CancellationToken ct, DbTransaction? transaction = null) =>
        WriteAsync(tenantId, actorType, actorId, membershipId.ToString("D"), RevokeCapability, channel, "connector:" + connectorId, "success",
            new { connectorId, grantId, membershipId, reason, upstreamRevocation }, ct, transaction);

    internal Task RefreshFailedAsync(Guid tenantId, Guid membershipId, string connectorId, Guid grantId, string cause, string? oauthError, CancellationToken ct)
    {
        object payload = cause == "oauth_error"
            ? new { connectorId, grantId, cause, oauthError = SanitizeOAuthError(oauthError) }
            : new { connectorId, grantId, cause };
        return WriteAsync(tenantId, "service", ServiceActor, membershipId.ToString("D"), RefreshCapability, "api", "connector:" + connectorId, "failure", payload, ct);
    }

    internal Task EnableChangedAsync(Guid tenantId, Guid adminPersonId, string connectorId, bool enabled, long revisionBefore, long revisionAfter, long revoking, CancellationToken ct, DbTransaction? transaction = null)
    {
        var capability = enabled ? EnableCapability : DisableCapability;
        object payload = enabled
            ? new { connectorId, revisionBefore, revisionAfter }
            : new { connectorId, revisionBefore, revisionAfter, revoking };
        return WriteAsync(tenantId, "user", adminPersonId.ToString("D"), null, capability, "api", "connector:" + connectorId, "success", payload, ct, transaction);
    }

    private async Task WriteAsync(Guid tenantId, string actorType, string actorId, string? onBehalfOf, string capabilityId, string channel, string resource,
        string result, object payloadObject, CancellationToken ct, DbTransaction? transaction = null)
    {
        var tenant = tenantId.ToString("D");
        var audit = context.Plugin.Scoped(new ScopeKey("tenant", tenant)).TryInject<IAuditService>(AuditDefinition.Key);
        if (audit is null) throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
        var payload = JsonSerializer.SerializeToElement(payloadObject, Json);
        var inputHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(capabilityId + "\n" + payload.GetRawText())));
        var trace = Activity.Current is { } current && current.TraceId != default ? current.TraceId.ToHexString() : ActivityTraceId.CreateRandom().ToHexString();
        var record = new AuditRecord(Guid.CreateVersion7(context.Now), tenant, actorType, actorId, onBehalfOf,
            capabilityId, ContractVersion, inputHash, channel, resource, result, trace, context.Now, payload);
        using var scope = context.TenantScope(tenantId);
        using var finish = CancellationTokenSource.CreateLinkedTokenSource(ct);
        finish.CancelAfter(TimeSpan.FromSeconds(5));
        if (transaction is null) await audit.AppendAsync(record, finish.Token).ConfigureAwait(false);
        else await audit.AppendEnlistedAsync(record, transaction, finish.Token).ConfigureAwait(false);
    }
}
