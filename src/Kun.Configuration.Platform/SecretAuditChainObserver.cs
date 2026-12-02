using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kun.Audit;
using Kun.Core.MultiTenancy;
using Kun.Errors;
using Kun.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Configuration.Platform;

/// <summary>
/// 把密钥访问写进现有的审计链：带租户的记录进该租户的链（审计组件按环境租户追加，须与记录的租户一致），平台与开发引用的
/// 记录进平台链（以 <paramref name="producer"/> 作 global 生产方，平台链要显式启用）。能力 ID 按操作取
/// <see cref="ConfigEvents"/> 里的 <c>qian.config:secret:*</c>，主体是调用方（service），输入哈希是规范引用的 SHA-256，
/// 补充数据只有引用、是否放行、操作与版本，不含值。与配置发布审计不同，这里写失败就抛出：解析器据此不返回值，密钥库据此不提交写入。
/// </summary>
/// <param name="producer">返回挂在 global、能注入 Audit 的可信组件上下文。</param>
public sealed class SecretAuditChainObserver(Func<IPluginContext> producer) : ISecretAccessObserver
{
    private const string ContractVersion = "1.0.0";
    private readonly Func<IPluginContext> _producer = producer ?? throw new ArgumentNullException(nameof(producer));

    /// <inheritdoc />
    public async ValueTask RecordAsync(SecretAccessEvent access, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(access);
        var context = _producer();
        var ambient = context.Services.GetService<ITenantContext>()?.TenantId?.ToString("D");
        if (access.TenantId != ambient)
        {
            if (access.Allowed) throw new ErrorException(new Error(SecretErrors.AccessDenied));
            access = access with { TenantId = ambient, Reference = "[tenant-context-mismatch]", Outcome = SecretErrors.AccessDenied.Code };
        }
        var record = Record(access);
        var audit = context.Audit();
        if (record.TenantId is null) await audit.AppendPlatformAsync(context, record, cancellationToken).ConfigureAwait(false);
        else await audit.AppendAsync(record, cancellationToken).ConfigureAwait(false);
    }

    internal static AuditRecord Record(SecretAccessEvent access)
    {
        var capability = access.Operation switch
        {
            SecretOperations.Resolve => ConfigEvents.SecretResolveCapabilityId,
            SecretOperations.Write => ConfigEvents.SecretWriteCapabilityId,
            SecretOperations.Rotate => ConfigEvents.SecretRotateCapabilityId,
            SecretOperations.Delete => ConfigEvents.SecretDeleteCapabilityId,
            SecretOperations.Rewrap => ConfigEvents.SecretRewrapCapabilityId,
            _ => throw new ArgumentException("未知的密钥操作。", nameof(access))
        };
        var trace = Activity.Current?.TraceId is { } id && id != default ? id.ToHexString() : ActivityTraceId.CreateRandom().ToHexString();
        var inputHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(access.Reference)));
        return new AuditRecord(Guid.CreateVersion7(), access.TenantId, "service", access.Caller, null, capability, ContractVersion,
            inputHash, "api", null, access.Outcome, trace, DateTimeOffset.UtcNow, Payload(access));
    }

    private static JsonElement Payload(SecretAccessEvent access)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("reference", access.Reference);
            writer.WriteBoolean("allowed", access.Allowed);
            writer.WriteString("operation", access.Operation);
            if (access.Version is { } version) writer.WriteNumber("version", version);
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }
}
