using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Kun.Errors;

namespace Kun.Configuration.Secrets;

internal static class SecretMasterKeyRegistration
{
    internal const string TableName = SecretStoreStorage.Schema + ".master_key_checks";
    private const string Versions = SecretStoreStorage.Schema + "." + SecretStoreStorage.Table;
    private static readonly byte[] Marker = SHA256.HashData("kun.secret.master-key-check.v1"u8);

    // 迁移连接登记当前编号，在线角色只有查询权。旧库第一次登记须跨租户核对该编号包裹的所有数据密钥。
    internal static async Task RegisterAsync(DbConnection connection, ISecretMasterKey key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(key);
        if (!FileSecretMasterKey.ValidKeyId(key.CurrentKeyId)) throw Unavailable();
        await using var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await SecretStoreStorage.RequireUnrestrictedAsync(connection, tx, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('qian.config.secrets:migration', 0));";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        var id = command.CreateParameter();
        id.ParameterName = "key";
        id.Value = key.CurrentKeyId;
        command.Parameters.Add(id);
        command.CommandText = "SELECT wrapped_check FROM " + TableName + " WHERE key_id = @key";
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is byte[] stored)
        {
            await VerifyAsync(key, key.CurrentKeyId, stored, ct).ConfigureAwait(false);
        }
        else
        {
            command.CommandText = "LOCK TABLE " + Versions + " IN SHARE MODE";
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            command.CommandText = "SELECT tenant_id, scope, path, version, algorithm, wrapped_key, envelope_format FROM " + Versions + " WHERE key_id = @key";
            await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var locator = new SecretLocator(reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetString(1), reader.GetString(2));
                    if (!locator.IsCanonical) throw Unavailable();
                    var context = SecretEnvelope.Context(locator, reader.GetInt64(3), reader.GetString(4), reader.GetInt16(6));
                    var dataKey = await key.UnwrapAsync(key.CurrentKeyId, (byte[])reader.GetValue(5), context, ct).ConfigureAwait(false);
                    CryptographicOperations.ZeroMemory(dataKey);
                }
            var wrapped = await key.WrapAsync(Marker, Context(key.CurrentKeyId), ct).ConfigureAwait(false);
            if (!string.Equals(wrapped.KeyId, key.CurrentKeyId, StringComparison.Ordinal)) throw Unavailable();
            command.CommandText = "INSERT INTO " + TableName + " (key_id, wrapped_check) VALUES (@key, @check)";
            var check = command.CreateParameter();
            check.ParameterName = "check";
            check.Value = wrapped.Value.ToArray();
            command.Parameters.Add(check);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    internal static async ValueTask VerifyAsync(ISecretMasterKey key, string id, byte[]? stored, CancellationToken ct)
    {
        if (stored is null) throw Unavailable();
        try
        {
            var opened = await key.UnwrapAsync(id, stored, Context(id), ct).ConfigureAwait(false);
            try { if (!CryptographicOperations.FixedTimeEquals(opened, Marker)) throw Unavailable(); }
            finally { CryptographicOperations.ZeroMemory(opened); }
        }
        catch (ErrorException) { throw Unavailable(); }
        catch (CryptographicException) { throw Unavailable(); }
    }

    private static byte[] Context(string id) => Encoding.UTF8.GetBytes("kun.secret.master-key-check.v1:" + id);
    private static ErrorException Unavailable() => new(new Error(SecretErrors.Unavailable));
}
