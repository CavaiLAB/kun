using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using NpgsqlTypes;

namespace Kun.Platform.Host;

/// <summary>One-time adoption before any EF migration or system revision installation.</summary>
internal static class LegacyNamingMigration
{
    internal const string ApplicationName = "kun.identity";

    internal static async Task MigrateAsync(string connectionString, string? keysDirectory, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (var gate = new NpgsqlCommand("""
            SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('kun:legacy-naming', 0))
            """, connection, transaction))
            await gate.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await using (var query = new NpgsqlCommand("""
            SELECT EXISTS (SELECT FROM pg_catalog.pg_namespace WHERE starts_with(nspname, 'plugin_qian_'))
            """, connection, transaction))
            if (await query.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true) return;

        using var stream = typeof(LegacyNamingMigration).Assembly.GetManifestResourceStream("kun/adopt-legacy-names.sql")
            ?? throw new InvalidOperationException("缺少数据库命名接管脚本。");
        using var source = new StreamReader(stream);
        await using (var command = new NpgsqlCommand(await source.ReadToEndAsync(ct).ConfigureAwait(false), connection, transaction))
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        await ReprotectAsync(connection, transaction, keysDirectory, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task ReprotectAsync(NpgsqlConnection db, NpgsqlTransaction tx, string? directory, CancellationToken ct)
    {
        // Both providers share the same durable key ring. The old discriminator is used only by this migration.
        var protectors = new Lazy<(IDataProtectionProvider Old, IDataProtectionProvider New)>(() =>
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                throw new InvalidOperationException("接管加密配置需要原平台的 DataProtection 密钥环。");
            var keys = new DirectoryInfo(directory);
            return (DataProtectionProvider.Create(keys, builder => builder.SetApplicationName("qian.identity").DisableAutomaticKeyGeneration()),
                DataProtectionProvider.Create(keys, builder => builder.SetApplicationName(ApplicationName)));
        });
        string Protect(string value, string purpose, params string[] parts)
        {
            var (old, current) = protectors.Value;
            var previous = old.CreateProtector(purpose, parts);
            var next = current.CreateProtector(purpose, parts);
            return next.Protect(previous.Unprotect(value));
        }

        await RewriteAsync(db, tx, "plugin_kun_model_gateway.upstreams", "id", "api_keys", "id", (doc, id, _) =>
        {
            foreach (var key in doc.AsArray())
                if (key is JsonObject item && item["protectedKey"]?.GetValue<string>() is { Length: > 0 } value)
                    item["protectedKey"] = Protect(value, "Kun.ModelGateway.UpstreamApiKeys.v1", id);
        }, ct).ConfigureAwait(false);
        await RewriteAsync(db, tx, "plugin_kun_model_gateway.upstreams", "id", "management", "id", (doc, id, _) =>
        {
            if (doc["protectedToken"]?.GetValue<string>() is { Length: > 0 } value)
                doc["protectedToken"] = Protect(value, "Kun.ModelGateway.GpuWorksManagementToken.v1", id,
                    doc["baseUrl"]?.GetValue<string>() ?? throw new InvalidOperationException("管理令牌缺少保护范围。"));
        }, ct).ConfigureAwait(false);

        void RewriteVault(JsonNode doc, string id, string version)
        {
            foreach (var key in doc.AsArray())
                if (key is JsonObject item && item["protectedValue"]?.GetValue<string>() is { Length: > 0 } value)
                    item["protectedValue"] = Protect(value, "Kun.ModelGateway.ConfigVault.v1", id, version);
        }
        await RewriteAsync(db, tx, "plugin_kun_model_gateway.vault_items", "id", "entries", "current_version", RewriteVault, ct).ConfigureAwait(false);
        await RewriteAsync(db, tx, "plugin_kun_model_gateway.vault_versions", "item_id", "entries", "version", RewriteVault, ct).ConfigureAwait(false);
        await RewriteAsync(db, tx, "plugin_kun_identity.delivery_config", "id", "document", "id", (doc, _, _) =>
        {
            if (doc["credentials"] is not JsonObject entries) return;
            foreach (var (id, value) in entries.ToArray())
                if (value?.GetValue<string>() is { Length: > 0 } secret)
                    entries[id] = Protect(secret, "Kun.Identity.Delivery.Credentials.v1", Guid.Parse(id).ToString("D"));
        }, ct).ConfigureAwait(false);
        await RewriteAsync(db, tx, "plugin_kun_identity.login_method_config", "id", "document", "id", (doc, _, _) =>
        {
            if (doc["wechat"] is JsonObject wechat && wechat["protectedAppSecret"]?.GetValue<string>() is { Length: > 0 } value)
                wechat["protectedAppSecret"] = Protect(value, "Kun.Identity.Wechat.AppSecret.v1");
        }, ct).ConfigureAwait(false);
        await RewriteAsync(db, tx, "plugin_kun_identity.enterprise_profile_config", "id", "document", "id", (doc, _, _) =>
        {
            foreach (var (section, key) in new[] { ("k3s", "protectedBearerToken"), ("grafana", "protectedApiToken"), ("elk", "protectedApiKey") })
                if (doc[section] is JsonObject settings && settings[key]?.GetValue<string>() is { Length: > 0 } value)
                    settings[key] = Protect(value, "Kun.Identity.ClusterObservability.Secrets.v1");
        }, ct).ConfigureAwait(false);
        await RewriteStringAsync(db, tx, "mcp_managed_connectors", "protected_secret",
            (plain, id) => Protect(plain, "Kun.Identity.McpConnector." + id), ct).ConfigureAwait(false);
        await RewriteStringAsync(db, tx, "mcp_managed_connectors", "protected_secret_bundle",
            (plain, id) => Protect(plain, "Kun.Identity.McpConnectorBundle." + id), ct).ConfigureAwait(false);
        await RewriteStringAsync(db, tx, "org_invitations", "invite_token",
            (plain, _) => Protect(plain, "kun.identity.org-invitation.v1"), ct).ConfigureAwait(false);
    }

    // Table and column names below come only from static migration descriptors. Values are parameterized.
    private static async Task RewriteAsync(NpgsqlConnection db, NpgsqlTransaction tx, string table, string id, string column, string scope,
        Action<JsonNode, string, string> rewrap, CancellationToken ct)
    {
        if (!await ColumnExistsAsync(db, tx, table, column, ct).ConfigureAwait(false)) return;
        var changes = new List<(string Id, string Scope, string Json)>();
        await using (var select = new NpgsqlCommand($"SELECT {id}::text, {scope}::text, {column}::text FROM {table} WHERE {column} IS NOT NULL", db, tx))
        await using (var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var value = JsonNode.Parse(reader.GetString(2));
                if (value is null) continue;
                var previous = value.ToJsonString();
                rewrap(value, reader.GetString(0), reader.GetString(1));
                var next = value.ToJsonString();
                if (next != previous) changes.Add((reader.GetString(0), reader.GetString(1), next));
            }
        }
        await using var update = new NpgsqlCommand($"UPDATE {table} SET {column} = @value WHERE {id}::text = @id AND {scope}::text = @scope", db, tx);
        var valueParameter = update.Parameters.Add("value", NpgsqlDbType.Jsonb);
        var idParameter = update.Parameters.Add("id", NpgsqlDbType.Text);
        var scopeParameter = update.Parameters.Add("scope", NpgsqlDbType.Text);
        foreach (var change in changes)
        {
            valueParameter.Value = change.Json;
            idParameter.Value = change.Id;
            scopeParameter.Value = change.Scope;
            if (await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                throw new InvalidOperationException("接管期间加密配置发生变化。");
        }
    }

    private static async Task RewriteStringAsync(NpgsqlConnection db, NpgsqlTransaction tx, string name, string column,
        Func<string, string, string> rewrap, CancellationToken ct)
    {
        var table = "plugin_kun_identity." + name;
        if (!await ColumnExistsAsync(db, tx, table, column, ct).ConfigureAwait(false)) return;
        var changes = new List<(string Id, string Value)>();
        await using (var select = new NpgsqlCommand($"SELECT id::text, {column} FROM {table} WHERE coalesce({column}, '') <> ''", db, tx))
        await using (var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false))
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                changes.Add((reader.GetString(0), rewrap(reader.GetString(1), reader.GetString(0))));

        await using var update = new NpgsqlCommand($"UPDATE {table} SET {column} = @value WHERE id::text = @id", db, tx);
        var valueParameter = update.Parameters.Add("value", NpgsqlDbType.Text);
        var idParameter = update.Parameters.Add("id", NpgsqlDbType.Text);
        foreach (var change in changes)
        {
            valueParameter.Value = change.Value;
            idParameter.Value = change.Id;
            if (await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                throw new InvalidOperationException("接管期间加密配置发生变化。");
        }
    }

    private static async Task<bool> ColumnExistsAsync(NpgsqlConnection db, NpgsqlTransaction tx, string table, string name, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS(SELECT FROM pg_catalog.pg_attribute
                WHERE attrelid = pg_catalog.to_regclass(@table) AND attname = @column AND NOT attisdropped)
            """, db, tx);
        command.Parameters.AddWithValue("table", table);
        command.Parameters.AddWithValue("column", name);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }
}
