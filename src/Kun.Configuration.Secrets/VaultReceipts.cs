using System.Buffers.Binary;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using Kun.Core.MultiTenancy;
using Kun.Data.Native;
using Kun.Errors;

namespace Kun.Configuration.Secrets;

public sealed partial class EncryptedSecretStore
{
    // 在写第一把密钥之前固定整批输入，防止同操作号重试时把不同批次拼在一起。
    // 仅 Pending 期间保存经主密钥保护的校验值。独立上下文绑定域、条目和操作，不保留可离线猜测的裸摘要。
    internal async ValueTask<WrappedSecretKey> VerifyVaultIntentAsync(string? tenantId, string purpose, string entryId, Guid operation,
        string actor, string reason, IEnumerable<VaultChange> changes, WrappedSecretKey? saved, CancellationToken ct)
    {
        var context = Encoding.UTF8.GetBytes($"kun.vault/intent/v1/{tenantId ?? "platform"}/{purpose}/{entryId}/{operation:N}");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Field(ReadOnlySpan<byte> bytes)
        {
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
        Field(Encoding.UTF8.GetBytes(actor));
        Field(Encoding.UTF8.GetBytes(reason));
        var version = new byte[8];
        foreach (var item in changes)
        {
            Field(Encoding.UTF8.GetBytes(item.Key));
            BinaryPrimitives.WriteInt64BigEndian(version, item.ExpectedVersion);
            Field(version);
            Field(item.Value.Bytes.Span);
        }
        var digest = hash.GetHashAndReset();
        try
        {
            if (saved is null) return await _masterKey.WrapAsync(digest, context, ct).ConfigureAwait(false);
            var expected = await _masterKey.UnwrapAsync(saved.KeyId, saved.Value, context, ct).ConfigureAwait(false);
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(expected, digest)) throw Error(PlatformErrors.Conflict);
                return saved;
            }
            finally { CryptographicOperations.ZeroMemory(expected); }
        }
        finally { CryptographicOperations.ZeroMemory(digest); }
    }

    // 只有受信目录能启动带操作号的变更。禁止业务写句柄绕过目录，也不能把成员令牌路径交给目录。
    internal async ValueTask<long?> ReconcileAsync(ITenantContext tenant, string reference, Guid operationId,
        long expected, bool delete, SecretValue? value, CancellationToken ct)
    {
        var locator = Locate(reference, Tenant(tenant), false);
        _ = VaultPath.Parse(locator, reference);
        if (operationId == Guid.Empty || expected < 0 || delete && expected == 0) throw Error(PlatformErrors.InputInvalid);
        var action = delete ? SecretOperations.Delete : expected == 0 ? SecretOperations.Write : SecretOperations.Rotate;
        try
        {
            if (!delete && value is null)
            {
                await using var session = await OpenAsync(locator.TenantId, ct).ConfigureAwait(false);
                await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
                var version = await FindOperationAsync(session, locator, operationId, action, expected, ct).ConfigureAwait(false);
                await session.CommitAsync(ct).ConfigureAwait(false);
                return version;
            }
            var receipt = await MutateAsync(action, "kun.vault", tenant, reference, value, expected,
                action == SecretOperations.Rotate ? TimeSpan.FromHours(24) : null, ct, operationId).ConfigureAwait(false);
            return receipt.Version.Version;
        }
        catch (Exception error) when (!(error is OperationCanceledException && ct.IsCancellationRequested)) { throw Map(error); }
    }

    private static async ValueTask<long?> FindOperationAsync(INativeDataSession session, SecretLocator locator, Guid id,
        string operation, long expected, CancellationToken ct)
    {
        await using var query = Command(session, "SELECT operation, expected_version, actual_version FROM plugin_kun_config_secrets.operation_receipts WHERE " +
            KeyFilter(locator) + " AND operation_id = @op", [.. KeyParameters(locator), ("op", id)]);
        await using var reader = await query.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;
        if (reader.GetString(0) != operation || reader.GetInt64(1) != expected) throw Error(PlatformErrors.Conflict);
        return reader.GetInt64(2);
    }
}

internal readonly record struct VaultPath(string Purpose, string Entry, string Key)
{
    internal static bool Reserved(string path) => path == "vault" || path.StartsWith("vault/", StringComparison.Ordinal);
    internal static VaultPath Parse(SecretLocator locator, string input)
    {
        if (locator.Scope is not ("platform" or "tenant") || locator.Path.Length > SecretLocator.MaximumPathLength ||
            input != "secretRef://" + locator.Scope + "/" + locator.Path ||
            locator.Path.Split('/') is not ["vault", var purpose, var entry, var key] ||
            !Segment(purpose) || !Segment(entry) || !Segment(key))
            throw new ErrorException(new Error(SecretErrors.InvalidReference));
        return new(purpose, entry, key);
    }

    internal static bool Segment(string? value) => value is { Length: > 0 and <= 512 } and not ("." or "..") &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
}
