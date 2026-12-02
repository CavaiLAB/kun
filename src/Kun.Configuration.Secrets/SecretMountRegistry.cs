using System.Data.Common;
using System.Security.Cryptography;
using System.Text;

namespace Kun.Configuration.Secrets;

internal static class SecretMountRegistry
{
    internal const string Gate = "pg_catalog.hashtextextended('qian.config.secrets:mounts', 0)";
    internal const string State = SecretStoreStorage.Schema + ".mount_configuration";
    internal const string References = SecretStoreStorage.Schema + ".mounted_references";

    internal static byte[] Fingerprint(IEnumerable<string> names) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', names.Order(StringComparer.Ordinal))));

    internal static HashSet<string> Canonical(IEnumerable<string> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in inputs)
        {
            var reference = SecretReference.Parse(input);
            string? tenant = reference.Scope == "tenant" ? reference.Path.Split('/')[0] : null;
            var locator = EncryptedSecretStore.Locate(reference, tenant, true);
            if (!locator.IsCanonical || !names.Add(locator.Reference)) throw new ArgumentException("挂载引用无效或重复。", nameof(inputs));
        }
        return names;
    }

    internal static async Task ConfigureAsync(DbConnection connection, IEnumerable<string> inputs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var names = Canonical(inputs);
        await using var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await SecretStoreStorage.RequireUnrestrictedAsync(connection, tx, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT pg_catalog.pg_advisory_xact_lock(" + Gate + "); LOCK TABLE " +
            SecretStoreStorage.Schema + "." + SecretStoreStorage.Table + " IN SHARE ROW EXCLUSIVE MODE; DELETE FROM " + References;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        var digest = command.CreateParameter();
        digest.ParameterName = "digest";
        digest.DbType = System.Data.DbType.Binary;
        digest.Value = DBNull.Value;
        command.Parameters.Add(digest);
        foreach (var name in names)
        {
            digest.Value = SHA256.HashData(Encoding.UTF8.GetBytes(name));
            command.CommandText = "INSERT INTO " + References + "(digest) VALUES (@digest)";
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM " + SecretStoreStorage.Schema + "." + SecretStoreStorage.Table +
            " v JOIN " + References + " m ON m.digest = " + RowDigest("v") + ")";
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is true) throw new InvalidOperationException("挂载引用仍在密钥库中，须先完成迁移和删除。");
        digest.Value = Fingerprint(names);
        command.CommandText = "UPDATE " + State + " SET digest=@digest WHERE singleton";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    internal static string RowDigest(string row) => "pg_catalog.sha256(pg_catalog.convert_to('secretRef://' || " + row +
        ".scope || '/' || COALESCE(" + row + ".tenant_id || '/', '') || " + row + ".path, 'UTF8'))";
}
