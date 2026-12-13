using System.Data;
using System.Data.Common;
using Kun.Core.MultiTenancy;
using Kun.Data.Native;
using Kun.Errors;
using Kun.Runtime;

namespace Kun.Configuration.Secrets;

/// <summary>受信管理端输入。新键要求 ExpectedVersion 为 0，已有键要求传入其已发布版本。调用方释放 Value。</summary>
public sealed record VaultChange(string Key, long ExpectedVersion, SecretValue Value)
{
    /// <inheritdoc />
    public override string ToString() => "VaultChange(redacted)";
}

/// <summary>目录公开的键元数据；没有读明文或复制密文的入口。</summary>
public sealed record VaultKeyInfo(string EntryId, string Purpose, string DisplayName, string State, Guid OperationId,
    string Key, string Mask, long PublishedVersion, int ReferenceCount);

/// <summary>
/// 受信宿主专用的目录管理句柄。宿主先做身份和权限校验，调用时只信任绑定的租户上下文。
/// 不把此类型登记进业务组件可见的容器。业务读取只能通过已审批解析器。
/// </summary>
public sealed class VaultDirectory
{
    private const string Match = "tenant_id IS NOT DISTINCT FROM @tenant AND entry_id = @entry";
    private readonly Func<IPluginContext> _owner;
    private readonly ITenantContext _tenant;
    private readonly EncryptedSecretStore _store;
    private readonly string _tenantBinding;
    private readonly string _platformBinding;
    private sealed record Entry(string Purpose, string Display, string State, Guid Operation);
    private sealed record Step(string Key, long Expected, bool Delete);
    private sealed record Work(string Purpose, Step[] Steps, Dictionary<string, long> Receipts);
    internal Action<int>? AfterCommit { get; set; }

    /// <summary>两条目录绑定必须和密文库使用不同受限登录。</summary>
    public VaultDirectory(Func<IPluginContext> owner, ITenantContext tenant, EncryptedSecretStore store, string tenantBinding, string platformBinding)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantBinding);
        ArgumentException.ThrowIfNullOrWhiteSpace(platformBinding);
        if (tenantBinding == platformBinding) throw Invalid();
        _owner = owner;
        _tenant = tenant;
        _store = store;
        _tenantBinding = tenantBinding;
        _platformBinding = platformBinding;
    }

    /// <summary>在同一操作号下提交多键，成功后返回所有变更键的实际版本。中断后允许原操作重试。</summary>
    public async Task<IReadOnlyDictionary<string, long>> PublishAsync(string purpose, string entryId, string displayName,
        Guid operationId, IReadOnlyList<VaultChange> changes, string actor, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (!VaultPath.Segment(purpose) || !Text(displayName) || changes.Count is < 1 or > 100) throw Invalid();
        var writes = new SortedDictionary<string, VaultChange>(StringComparer.Ordinal);
        foreach (var change in changes)
        {
            if (change is null || change.Value is null || change.ExpectedVersion < 0 || !VaultPath.Segment(change.Key) ||
                !writes.TryAdd(change.Key, change) || change.Value.Bytes.Length is 0 or > EncryptedSecretStore.MaximumValueBytes ||
                change.Key.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToUpperInvariant() is
                    "APPID" or "BASEURL" or "MANAGEMENTBASEURL" or "SMTPHOST" or "ENDPOINT" or "CLIENTID" ||
                IsComposite(change.Value.Bytes.Span)) throw Invalid();
            _ = Reference(purpose, entryId, change.Key);
        }
        return await ExecuteAsync(entryId, operationId, purpose, displayName, writes, actor, reason, false, cancellationToken)
            .ConfigureAwait(false) ?? throw Failure(SecretErrors.Unavailable);
    }

    private static bool IsComposite(ReadOnlySpan<byte> input)
    {
        var reader = new System.Text.Json.Utf8JsonReader(input);
        try
        {
            // 不接受把多键配置打成一个 JSON 密文。不要把解析错误（含原始输入片段）带到日志。
            return reader.Read() && reader.TokenType is System.Text.Json.JsonTokenType.StartObject or System.Text.Json.JsonTokenType.StartArray;
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    /// <summary>核对已有回执，无值时不补写。尚缺回执则保持 Pending 并返回 null。删除操作可无值续做。</summary>
    public Task<IReadOnlyDictionary<string, long>?> RecoverAsync(string entryId, Guid operationId, CancellationToken cancellationToken = default) =>
        ExecuteAsync(entryId, operationId, null, null, null, null, null, false, cancellationToken);

    /// <summary>原子检查零引用并转入 Deleting，逐键清除密文，永久保留不可复用的墓碑。</summary>
    public async Task DeleteAsync(string entryId, Guid operationId, string actor, string reason, CancellationToken cancellationToken = default)
    {
        _ = await ExecuteAsync(entryId, operationId, null, null, null, actor, reason, true, cancellationToken).ConfigureAwait(false)
            ?? throw Failure(SecretErrors.Unavailable);
    }

    private async Task<IReadOnlyDictionary<string, long>?> ExecuteAsync(string entryId, Guid operationId, string? purpose, string? displayName,
        SortedDictionary<string, VaultChange>? writes, string? actor, string? reason, bool delete, CancellationToken ct)
    {
        if (!VaultPath.Segment(entryId) || operationId == Guid.Empty || (writes is not null || delete) && (!Text(actor) || !Text(reason))) throw Invalid();
        var scope = TenantId();
        var work = await TransactionAsync(scope, entryId, async db =>
        {
            var saved = await GetEntryAsync(db, ct).ConfigureAwait(false);
            if (saved is not null && purpose is not null && (purpose != saved.Purpose || displayName != saved.Display)) throw Conflict();
            var prior = await LoadAsync(db, operationId, ct).ConfigureAwait(false);
            if (prior.Steps.Length > 0)
            {
                if (saved is null || writes is not null && !prior.Steps.SequenceEqual(writes.Values.Select(x => new Step(x.Key, x.ExpectedVersion, false))) ||
                    delete && !prior.Steps[0].Delete || saved.Operation != operationId && prior.Receipts.Count != prior.Steps.Length)
                    throw Conflict();
                if (writes is not null && prior.Receipts.Count != prior.Steps.Length)
                {
                    var proofs = await db.ReadAsync("SELECT proof_id, proof FROM plugin_kun_vault.entries WHERE " + Match +
                        " AND state='Pending' AND operation_id=@id AND proof_id IS NOT NULL AND proof IS NOT NULL",
                        r => new WrappedSecretKey(r.GetString(0), r.GetFieldValue<byte[]>(1)), ct, ("id", operationId)).ConfigureAwait(false);
                    if (proofs.Length != 1) throw Failure(SecretErrors.IntegrityFailed);
                    await _store.VerifyVaultIntentAsync(scope, saved.Purpose, entryId, operationId, actor!, reason!,
                        writes.Values, proofs[0], ct).ConfigureAwait(false);
                }
                return prior with { Purpose = saved.Purpose };
            }
            if (!delete && writes is null) throw Failure(SecretErrors.NotFound);
            if (saved is not null && saved.State != "Active") throw Conflict();
            if (delete && saved is null) throw Failure(SecretErrors.NotFound);
            if (delete && await db.ExistsAsync("SELECT EXISTS (SELECT FROM plugin_kun_vault.bindings WHERE " + Match + ")", ct).ConfigureAwait(false))
                throw Conflict();
            var current = await db.ReadAsync("SELECT name, published FROM plugin_kun_vault.keys WHERE " + Match + " ORDER BY name COLLATE \"C\"",
                r => new Step(r.GetString(0), r.GetInt64(1), true), ct).ConfigureAwait(false);
            var steps = writes is null ? current : [.. writes.Values.Select(x => new Step(x.Key, x.ExpectedVersion, false))];
            if (steps.Length == 0) throw Conflict();
            foreach (var step in steps)
            {
                if ((current.SingleOrDefault(k => k.Key == step.Key)?.Expected ?? 0) != step.Expected) throw Conflict();
            }
            if (saved is null)
                await db.WriteAsync("""
                    INSERT INTO plugin_kun_vault.entries (tenant_id, entry_id, purpose, display_name, state, operation_id)
                    VALUES (@tenant, @entry, @purpose, @display, 'Pending', @id)
                    """, ct, ("purpose", purpose), ("display", displayName), ("id", operationId)).ConfigureAwait(false);
            else
                await db.WriteAsync("UPDATE plugin_kun_vault.entries SET state=@state, operation_id=@id WHERE " + Match,
                    ct, ("state", delete ? "Deleting" : "Pending"), ("id", operationId)).ConfigureAwait(false);
            if (writes is not null)
            {
                var proof = await _store.VerifyVaultIntentAsync(scope, purpose!, entryId, operationId, actor!, reason!,
                    writes.Values, null, ct).ConfigureAwait(false);
                await db.WriteAsync("UPDATE plugin_kun_vault.entries SET proof_id=@key, proof=@proof WHERE " + Match, ct,
                    ("key", proof.KeyId), ("proof", proof.Value.ToArray())).ConfigureAwait(false);
            }
            foreach (var step in steps)
            {
                if (step.Expected == 0)
                    await db.WriteAsync("INSERT INTO plugin_kun_vault.keys (tenant_id,entry_id,name) VALUES (@tenant,@entry,@key)", ct, ("key", step.Key)).ConfigureAwait(false);
                await db.WriteAsync("""
                    INSERT INTO plugin_kun_vault.operations (tenant_id, entry_id, operation_id, deleting, key_name, expected, actor, reason)
                    VALUES (@tenant,@entry,@id,@deleting,@key,@expected,@actor,@reason)
                    """, ct, ("id", operationId), ("deleting", delete), ("key", step.Key), ("expected", step.Expected),
                    ("actor", actor), ("reason", reason)).ConfigureAwait(false);
            }
            return new Work(saved?.Purpose ?? purpose!, steps, new Dictionary<string, long>(StringComparer.Ordinal));
        }, ct).ConfigureAwait(false);
        if (work.Receipts.Count == work.Steps.Length) return work.Receipts;

        // 目录先提交意图，逐键走独立密文连接。丢回执时按操作号核验，绝不靠路径存在推断成功。
        AfterCommit?.Invoke(0);
        var versions = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var step in work.Steps)
        {
            if (TenantId() != scope) throw Failure(SecretErrors.AccessDenied);
            var version = await _store.ReconcileAsync(_tenant, Reference(work.Purpose, entryId, step.Key), operationId,
                step.Expected, step.Delete, writes?[step.Key].Value, ct).ConfigureAwait(false);
            if (!version.HasValue) return null;
            versions.Add(step.Key, version.Value);
            AfterCommit?.Invoke(versions.Count);
        }

        return await TransactionAsync(scope, entryId, async db =>
        {
            var current = await GetEntryAsync(db, ct).ConfigureAwait(false);
            var prior = await LoadAsync(db, operationId, ct).ConfigureAwait(false);
            if (prior.Receipts.Count == prior.Steps.Length && prior.Steps.Length > 0) return prior.Receipts;
            if (current is null || current.Operation != operationId || !prior.Steps.SequenceEqual(work.Steps) ||
                current.State != (work.Steps[0].Delete ? "Deleting" : "Pending")) throw Conflict();
            foreach (var step in work.Steps)
            {
                var actual = versions[step.Key];
                if (actual != (step.Delete ? step.Expected : checked(step.Expected + 1))) throw Failure(SecretErrors.IntegrityFailed);
                if (!step.Delete)
                    await db.WriteAsync("""
                        UPDATE plugin_kun_vault.keys SET previous=published, published=@version,
                          previous_until=CASE WHEN published > 0 THEN clock_timestamp() + interval '24 hours' END
                        WHERE tenant_id IS NOT DISTINCT FROM @tenant AND entry_id=@entry AND name=@key AND published=@expected
                        """, ct, ("version", actual), ("key", step.Key), ("expected", step.Expected)).ConfigureAwait(false);
                await db.WriteAsync("""
                    INSERT INTO plugin_kun_vault.versions (tenant_id,entry_id,operation_id,key_name,version)
                    VALUES (@tenant,@entry,@id,@key,@version)
                    """, ct, ("id", operationId), ("key", step.Key), ("version", actual)).ConfigureAwait(false);
            }
            await db.WriteAsync("UPDATE plugin_kun_vault.entries SET state=@state, proof_id=NULL, proof=NULL WHERE " + Match,
                ct, ("state", work.Steps[0].Delete ? "Deleted" : "Active")).ConfigureAwait(false);
            return versions;
        }, ct).ConfigureAwait(false);
    }

    private static async Task<Work> LoadAsync(DirectorySession db, Guid operationId, CancellationToken ct)
    {
        var rows = await db.ReadAsync("""
            SELECT o.key_name,o.expected,o.deleting,v.version FROM plugin_kun_vault.operations o
            LEFT JOIN plugin_kun_vault.versions v ON v.tenant_id IS NOT DISTINCT FROM o.tenant_id
              AND v.entry_id=o.entry_id AND v.operation_id=o.operation_id AND v.key_name=o.key_name
            WHERE o.tenant_id IS NOT DISTINCT FROM @tenant AND o.entry_id=@entry AND o.operation_id=@id
            ORDER BY o.key_name COLLATE "C"
            """, r => (Step: new Step(r.GetString(0), r.GetInt64(1), r.GetBoolean(2)), Version: r.IsDBNull(3) ? 0 : r.GetInt64(3)),
            ct, ("id", operationId)).ConfigureAwait(false);
        return new("", [.. rows.Select(x => x.Step)], rows.Where(x => x.Version > 0).ToDictionary(x => x.Step.Key, x => x.Version, StringComparer.Ordinal));
    }

    private static async Task<Entry?> GetEntryAsync(DirectorySession db, CancellationToken ct) =>
        (await db.ReadAsync("SELECT purpose, display_name, state, operation_id FROM plugin_kun_vault.entries WHERE " + Match,
            r => new Entry(r.GetString(0), r.GetString(1), r.GetString(2), r.GetGuid(3)), ct).ConfigureAwait(false)).SingleOrDefault();

    /// <summary>登记或解除已核准的业务槽位引用。新增引用与删除使用同一把部署域、租户、条目锁。</summary>
    public async Task SetReferenceAsync(string reference, string consumer, string slot, bool bound, CancellationToken cancellationToken = default)
    {
        if (!VaultPath.Segment(consumer) || !VaultPath.Segment(slot)) throw Invalid();
        var tenant = TenantId();
        var locator = EncryptedSecretStore.Locate(reference, tenant, false);
        var path = VaultPath.Parse(locator, reference);
        await TransactionAsync(tenant, path.Entry, async db =>
        {
            var entry = await GetEntryAsync(db, cancellationToken).ConfigureAwait(false);
            if (entry is not { State: "Active" } || entry.Purpose != path.Purpose ||
                !await db.ExistsAsync("SELECT EXISTS (SELECT FROM plugin_kun_vault.keys WHERE " + Match + " AND name=@key AND published>0)",
                    cancellationToken, ("key", path.Key)).ConfigureAwait(false)) throw Conflict();
            var sql = bound
                ? "INSERT INTO plugin_kun_vault.bindings (tenant_id,entry_id,key_name,consumer,slot) VALUES (@tenant,@entry,@key,@consumer,@slot) ON CONFLICT DO NOTHING"
                : "DELETE FROM plugin_kun_vault.bindings WHERE " + Match + " AND key_name=@key AND consumer=@consumer AND slot=@slot";
            await using var command = db.Command(sql, ("key", path.Key), ("consumer", consumer), ("slot", slot));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>仅列举当前域的元数据。已删除条目不再出现。</summary>
    public async Task<IReadOnlyList<VaultKeyInfo>> ListAsync(CancellationToken cancellationToken = default) =>
        await TransactionAsync(TenantId(), null, db => db.ReadAsync("""
            SELECT e.entry_id,e.purpose,e.display_name,e.state,e.operation_id,k.name,k.mask,k.published,
              (SELECT count(*)::int FROM plugin_kun_vault.bindings b WHERE b.tenant_id IS NOT DISTINCT FROM k.tenant_id
                AND b.entry_id=k.entry_id AND b.key_name=k.name)
            FROM plugin_kun_vault.entries e JOIN plugin_kun_vault.keys k
              ON e.tenant_id IS NOT DISTINCT FROM k.tenant_id AND e.entry_id=k.entry_id
            WHERE e.tenant_id IS NOT DISTINCT FROM @tenant AND e.state <> 'Deleted' ORDER BY e.entry_id,k.name
            """, r => new VaultKeyInfo(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetGuid(4),
                r.GetString(5), r.GetString(6), r.GetInt64(7), r.GetInt32(8)), cancellationToken), cancellationToken).ConfigureAwait(false);

    internal async ValueTask<(SecretValue Value, long Version)> ResolveVersionAsync(string caller, SecretLocator locator, VaultPath path,
        long? requestedVersion, CancellationToken ct)
    {
        SecretValue? value = null;
        try
        {
            return await TransactionAsync(locator.TenantId, path.Entry, async db =>
            {
                var rows = await db.ReadAsync("""
                    SELECT k.published, CASE WHEN k.previous_until > clock_timestamp() THEN k.previous ELSE 0 END
                    FROM plugin_kun_vault.entries e JOIN plugin_kun_vault.keys k
                      ON e.tenant_id IS NOT DISTINCT FROM k.tenant_id AND e.entry_id=k.entry_id
                    WHERE e.tenant_id IS NOT DISTINCT FROM @tenant AND e.entry_id=@entry AND e.purpose=@purpose
                      AND e.state IN ('Active','Pending') AND k.name=@key AND k.published>0
                      AND EXISTS (SELECT FROM plugin_kun_vault.bindings b WHERE b.tenant_id IS NOT DISTINCT FROM @tenant
                        AND b.entry_id=@entry AND b.key_name=k.name AND b.consumer=@caller)
                    """, r => (Current: r.GetInt64(0), Previous: r.GetInt64(1)), ct,
                    ("caller", caller), ("purpose", path.Purpose), ("key", path.Key)).ConfigureAwait(false);
                if (rows.Length != 1) throw Failure(SecretErrors.AccessDenied);
                var version = requestedVersion ?? rows[0].Current;
                if (version <= 0 || version != rows[0].Current && version != rows[0].Previous) throw Failure(SecretErrors.AccessDenied);
                var result = await _store.ReadAsync(locator, version, ct).ConfigureAwait(false);
                value = result.Value;
                await db.WriteAsync("""
                    INSERT INTO plugin_kun_vault.uses (tenant_id, entry_id, key_name, consumer, version)
                    VALUES (@tenant, @entry, @key, @caller, @version)
                    """, ct, ("key", path.Key), ("caller", caller), ("version", version)).ConfigureAwait(false);
                return result;
            }, ct).ConfigureAwait(false);
        }
        catch { value?.Dispose(); throw; }
    }

    private string? TenantId() => _tenant.TenantId switch
    {
        null => null,
        { } id when id != Guid.Empty => id.ToString("D"),
        _ => throw Failure(SecretErrors.AccessDenied)
    };

    private string Reference(string purpose, string entryId, string key)
    {
        var scope = TenantId() is null ? "platform" : "tenant";
        var input = $"secretRef://{scope}/vault/{purpose}/{entryId}/{key}";
        _ = VaultPath.Parse(EncryptedSecretStore.Locate(input, TenantId(), false), input);
        return input;
    }

    private async Task<T> TransactionAsync<T>(string? tenant, string? entry, Func<DirectorySession, Task<T>> run, CancellationToken ct)
    {
        try
        {
            if (TenantId() != tenant) throw Failure(SecretErrors.AccessDenied);
            var owner = _owner();
            var data = owner.NativeData();
            await using var session = tenant is null
                ? await data.OpenPlatformAsync(_platformBinding, owner, ct).ConfigureAwait(false)
                : await data.OpenTenantAsync(_tenantBinding, ct).ConfigureAwait(false);
            if (session.TenantId?.ToString("D") != tenant) throw Failure(SecretErrors.AccessDenied);
            await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
            var db = new DirectorySession(session, tenant, entry);
            if (entry is not null)
            {
                await using var mutex = db.Command("SELECT pg_advisory_xact_lock(hashtextextended(@key,0))", ("key", "kun.vault:" + tenant + ":" + entry));
                await mutex.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            var result = await run(db).ConfigureAwait(false);
            if (TenantId() != tenant) throw Failure(SecretErrors.AccessDenied);
            await session.CommitAsync(ct).ConfigureAwait(false);
            return result;
        }
        catch (ErrorException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { throw Failure(SecretErrors.Unavailable); }
    }

    private sealed class DirectorySession(INativeDataSession session, string? tenant, string? entry)
    {
        internal DbCommand Command(string sql, params (string Name, object? Value)[] args)
        {
            var command = session.Connection.CreateCommand();
            command.Transaction = session.Transaction;
            command.CommandText = sql;
            Add("tenant", tenant);
            Add("entry", entry);
            foreach (var (name, value) in args) Add(name, value);
            return command;

            void Add(string name, object? value)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                if (value is null) parameter.DbType = DbType.String;
                parameter.Value = value ?? DBNull.Value;
                command.Parameters.Add(parameter);
            }
        }

        internal async Task<T[]> ReadAsync<T>(string sql, Func<DbDataReader, T> map, CancellationToken ct, params (string, object?)[] args)
        {
            await using var cmd = Command(sql, args);
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var rows = new List<T>();
            while (await reader.ReadAsync(ct).ConfigureAwait(false)) rows.Add(map(reader));
            return [.. rows];
        }

        internal async Task<bool> ExistsAsync(string sql, CancellationToken ct, params (string, object?)[] args)
        {
            await using var cmd = Command(sql, args);
            return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
        }

        internal async Task WriteAsync(string sql, CancellationToken ct, params (string, object?)[] args)
        {
            await using var cmd = Command(sql, args);
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) throw Conflict();
        }
    }

    private static bool Text(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 200 && !value.Any(char.IsControl);
    private static ErrorException Failure(ErrorCode code) => new(new Error(code));
    private static ErrorException Conflict() => Failure(PlatformErrors.Conflict);
    private static ErrorException Invalid() => Failure(PlatformErrors.InputInvalid);
}
