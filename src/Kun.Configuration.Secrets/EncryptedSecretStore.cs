using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using Kun.Core.MultiTenancy;
using Kun.Data.Native;
using Kun.Errors;
using Kun.Runtime;

namespace Kun.Configuration.Secrets;

/// <summary>可写密钥库缺省后端的装配项，只来自可信宿主引导，不从请求或组件配置取。</summary>
public sealed class EncryptedSecretStoreOptions
{
    /// <summary>NativeData 的租户绑定名，租户引用经它读写。</summary>
    public required string TenantBinding { get; init; }
    /// <summary>NativeData 的平台绑定名，平台与开发引用经它读写；不配时这两类引用不可用。</summary>
    public string? PlatformBinding { get; init; }
    /// <summary>只有开发宿主显式开启才能写开发引用。</summary>
    public bool AllowDevelopmentReferences { get; init; }
    /// <summary>由同一份可信挂载配置生成的完整引用。密钥库拒绝写入这些引用，解析器在装配时核对集合一致。</summary>
    public IReadOnlyCollection<string> MountedReferences { get; init; } = [];
    /// <summary>新写入与轮换用的算法，缺省 AES-256-GCM。记录里写着算法名，换算法以后已有的 AES-256-GCM 记录照旧能读。</summary>
    public ISecretCipher Cipher { get; init; } = SecretCiphers.Aes256Gcm;
}

/// <summary>
/// 可写密钥库的缺省后端：平台自带的加密表（<see cref="SecretStoreStorage"/>）。信封加密：每个版本一把随机数据密钥，
/// 用 <see cref="EncryptedSecretStoreOptions.Cipher"/> 加密值；数据密钥由 <see cref="ISecretMasterKey"/> 包裹，主密钥不进库。
/// 密文与包裹都绑定租户、scope、路径、版本与算法，换任一项都解不开。租户引用经 NativeData 的租户绑定读写（RLS 只放行当前租户），
/// 平台与开发引用经平台绑定。写入、轮换、删除、重新包裹各记一笔访问审计，审计写不进去时不提交；解析经
/// <see cref="SecretResolverOptions.Store"/> 交给 <see cref="SecretResolverFactory"/>，由它查权限、记审计。
/// 本类不记日志，错误只带错误码，不带值、密钥、路径或数据库原文。
/// </summary>
public sealed partial class EncryptedSecretStore
{
    /// <summary>单个值的上限：64 KiB。</summary>
    public const int MaximumValueBytes = 64 * 1024;
    private const string TableName = SecretStoreStorage.Schema + "." + SecretStoreStorage.Table;
    private readonly Func<IPluginContext> _owner;
    private readonly string _tenantBinding;
    private readonly string? _platformBinding;
    private readonly bool _allowDev;
    private readonly HashSet<string> _mounted;
    private readonly byte[] _mountFingerprint;
    private readonly ISecretCipher _cipher;
    private readonly Dictionary<string, ISecretCipher> _ciphers = new(StringComparer.Ordinal);
    private readonly ISecretMasterKey _masterKey;
    private readonly ISecretAccessObserver _observer;

    /// <summary>
    /// <paramref name="owner"/> 返回挂在 global、能注入 NativeData 的可信组件上下文（平台会话以它作调用方）；
    /// 审计接收端必须显式提供，没有审计不能写。装配项在构造时复制。
    /// </summary>
    public EncryptedSecretStore(Func<IPluginContext> owner, EncryptedSecretStoreOptions options, ISecretMasterKey masterKey, ISecretAccessObserver observer)
    {
        ArgumentNullException.ThrowIfNull(owner); ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(masterKey); ArgumentNullException.ThrowIfNull(observer);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.TenantBinding);
        if (options.PlatformBinding is not null) ArgumentException.ThrowIfNullOrWhiteSpace(options.PlatformBinding);
        SecretCiphers.Check(options.Cipher);
        if (!FileSecretMasterKey.ValidKeyId(masterKey.CurrentKeyId)) throw new ArgumentException("主密钥编号无效。", nameof(masterKey));
        _owner = owner; _tenantBinding = options.TenantBinding; _platformBinding = options.PlatformBinding;
        _allowDev = options.AllowDevelopmentReferences; _cipher = options.Cipher; _masterKey = masterKey; _observer = observer;
        _mounted = SecretMountRegistry.Canonical(options.MountedReferences);
        _mountFingerprint = SecretMountRegistry.Fingerprint(_mounted);
        _ciphers[_cipher.Algorithm] = _cipher;
        _ciphers.TryAdd(SecretCiphers.Aes256Gcm.Algorithm, SecretCiphers.Aes256Gcm);
    }

    /// <summary>
    /// 绑定调用方与租户上下文的写入端口。<paramref name="caller"/> 只作审计里的主体，不授予权限：这是可信宿主 API，
    /// 管理接口与组件的权限检查在调用它之前做。租户取自 <paramref name="tenantContext"/> 的当前值；没有租户时只能写平台与开发引用。
    /// </summary>
    public ISecretStore ForHost(string caller, ITenantContext? tenantContext = null)
    {
        CheckCaller(caller);
        return new Bound(this, caller, tenantContext);
    }

    /// <summary>
    /// 换主密钥以后，把当前上下文里（没有租户时是平台与开发引用，有租户时是该租户的引用）仍由旧主密钥包裹的数据密钥，
    /// 改用 <see cref="ISecretMasterKey.CurrentKeyId"/> 重新包裹；密文不动、值不经手。每把密钥一个事务，成功与失败各记审计。
    /// 某一把解不开或写不进时记一笔失败审计、跳过它接着处理后面的，已完成的不回退；返回重新包裹与失败的个数。
    /// 只有调用方取消、或者失败审计也写不进去时才中途抛出。
    /// </summary>
    public async ValueTask<SecretRewrapResult> RewrapAsync(string caller, ITenantContext? tenantContext = null, CancellationToken cancellationToken = default)
    {
        CheckCaller(caller);
        cancellationToken.ThrowIfCancellationRequested();
        var tenantId = Tenant(tenantContext);
        var current = _masterKey.CurrentKeyId;
        var pending = new List<SecretLocator>();
        try
        {
            await using var session = await OpenAsync(tenantId, cancellationToken).ConfigureAwait(false);
            await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
            await CheckMountConfigurationAsync(session, cancellationToken).ConfigureAwait(false);
            (string Name, object? Value)[] parameters = tenantId is null ? [("key", current)] : [("tenant", tenantId), ("key", current)];
            await using (var select = Command(session, "SELECT DISTINCT scope, path FROM " + TableName + " WHERE " + TenantFilter(tenantId) +
                " AND key_id <> @key ORDER BY scope, path", parameters))
            await using (var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    pending.Add(new SecretLocator(tenantId, reader.GetString(0), reader.GetString(1)));
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (!(error is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            var failure = Map(error);
            await RecordRewrapFailureAsync(caller, "[rewrap-batch]", tenantId, failure.Error.Code.Code).ConfigureAwait(false);
            throw failure;
        }
        int rewrapped = 0, failed = 0;
        foreach (var locator in pending)
        {
            if (!locator.IsCanonical)
            {
                await RecordRewrapFailureAsync(caller, SecretLocator.InvalidReference, tenantId, SecretErrors.InvalidReference.Code).ConfigureAwait(false);
                failed++;
                continue;
            }
            var count = await RewrapAsync(caller, locator, current, cancellationToken).ConfigureAwait(false);
            if (count < 0) failed++;
            else rewrapped += count;
        }
        return new SecretRewrapResult(rewrapped, failed);
    }

    private async ValueTask RecordRewrapFailureAsync(string caller, string reference, string? tenantId, string outcome)
    {
        try
        {
            await _observer.RecordAsync(new(caller, reference, tenantId, false, outcome) { Operation = SecretOperations.Rewrap },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch { throw Error(SecretErrors.Unavailable); }
    }

    // 解析器在权限检查之后调用；不记审计，由解析器记。错误都换成密钥库的错误码。
    internal async ValueTask<(SecretValue Value, long Version)> ReadAsync(SecretLocator locator, long? requestedVersion, CancellationToken cancellationToken)
    {
        try
        {
            long version; short envelopeFormat; string algorithm, keyId; byte[] wrapped, nonce, sealedData;
            await using (var session = await OpenAsync(locator.TenantId, cancellationToken).ConfigureAwait(false))
            {
                await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
                await CheckMountConfigurationAsync(session, cancellationToken).ConfigureAwait(false);
                var state = requestedVersion is null ? "v.state = 'current'" :
                    "v.version = @requested AND (v.state = 'current' OR v.state = 'previous' AND v.previous_until > clock_timestamp())";
                var parameters = KeyParameters(locator);
                if (requestedVersion is { } requested) parameters = [.. parameters, ("requested", requested)];
                await using (var select = Command(session,
                    "SELECT v.version, v.algorithm, v.key_id, v.wrapped_key, v.nonce, v.ciphertext, " +
                    "CASE WHEN v.state='current' THEN h.version = v.version AND h.current_id = v.id " +
                    "ELSE h.version = v.version + 1 AND h.current_id IS NOT NULL END AS valid, v.envelope_format " +
                    "FROM (SELECT * FROM " + TableName + " WHERE " + KeyFilter(locator) + ") v LEFT JOIN " + SecretVersionHistory.Heads +
                    " h ON h.tenant_id IS NOT DISTINCT FROM v.tenant_id AND h.scope=v.scope AND h.path=v.path WHERE " + state, parameters))
                await using (var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) throw Error(SecretErrors.NotFound);
                    if (reader.IsDBNull(6) || !reader.GetBoolean(6)) throw Error(SecretErrors.IntegrityFailed);
                    envelopeFormat = reader.GetInt16(7); version = reader.GetInt64(0); algorithm = reader.GetString(1); keyId = reader.GetString(2);
                    wrapped = (byte[])reader.GetValue(3); nonce = (byte[])reader.GetValue(4); sealedData = (byte[])reader.GetValue(5);
                }
                await CheckMasterKeyAsync(session, keyId, cancellationToken).ConfigureAwait(false);
                await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            return (await DecryptAsync(locator, version, algorithm, envelopeFormat, keyId, wrapped, nonce, sealedData, cancellationToken).ConfigureAwait(false), version);
        }
        catch (Exception error) when (!(error is OperationCanceledException && cancellationToken.IsCancellationRequested)) { throw Map(error); }
    }

    internal static SecretLocator Locate(string input, string? tenantId, bool allowDevelopment) => Locate(Parse(input), tenantId, allowDevelopment);

    internal static SecretLocator Locate(SecretReference reference, string? tenantId, bool allowDevelopment)
    {
        if (reference.Scope == "dev" && !allowDevelopment) throw Error(SecretErrors.AccessDenied);
        var locator = SecretLocator.Create(reference, tenantId) ?? throw Error(SecretErrors.AccessDenied);
        return locator.Path.Length <= SecretLocator.MaximumPathLength ? locator : throw Error(SecretErrors.InvalidReference);
    }

    internal async ValueTask<SecretValue> ReadMountAsync(MountedSecretStore mounts, KubernetesSecretLocation location, string? tenantId, long? requestedVersion, CancellationToken ct)
    {
        SecretValue? value = null;
        try
        {
            await using var session = await OpenAsync(tenantId, ct).ConfigureAwait(false);
            await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
            await CheckMountConfigurationAsync(session, ct).ConfigureAwait(false);
            if (requestedVersion is not null) throw Error(SecretErrors.NotFound);
            value = await mounts.ReadAsync(location, ct).ConfigureAwait(false);
            await session.CommitAsync(ct).ConfigureAwait(false);
            return value;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { value?.Dispose(); throw; }
        catch (Exception error) { value?.Dispose(); throw Map(error); }
    }

    private async ValueTask CheckMountConfigurationAsync(INativeDataSession session, CancellationToken ct)
    {
        await using var acquire = Command(session, "SELECT pg_catalog.pg_advisory_xact_lock_shared(" + SecretMountRegistry.Gate + ")");
        await acquire.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await using var configuration = Command(session, "SELECT digest FROM " + SecretMountRegistry.State + " WHERE singleton");
        if (await configuration.ExecuteScalarAsync(ct).ConfigureAwait(false) is not byte[] digest || !digest.AsSpan().SequenceEqual(_mountFingerprint))
            throw Error(SecretErrors.Unavailable);
    }

    internal void CheckMounts(IEnumerable<string> references)
    {
        if (!_mounted.SetEquals(references)) throw Error(SecretErrors.InvalidReference);
    }

    private static SecretReference Parse(string input)
    {
        try { return SecretReference.Parse(input); }
        catch (Exception error) when (error is FormatException or ArgumentException) { throw Error(SecretErrors.InvalidReference); }
    }

    private async ValueTask<Receipt> MutateAsync(string operation, string caller, ITenantContext? tenantContext, string input, SecretValue? value,
        long? expectedVersion, TimeSpan? previousLifetime, CancellationToken cancellationToken, Guid? operationId = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var auditReference = SecretLocator.InvalidReference; string? tenantId = null; var recorded = false;
        try
        {
            // 引用解析得了就记规范引用，即使随后因为租户或开关被拒；解析不了才记占位符。
            var reference = Parse(input);
            auditReference = SecretLocator.Audited(reference);
            tenantId = Tenant(tenantContext);
            var locator = Locate(reference, tenantId, _allowDev);
            auditReference = locator.Reference;
            if (_mounted.Contains(locator.Reference) || VaultPath.Reserved(locator.Path) != operationId.HasValue)
                throw Error(SecretErrors.AccessDenied);
            var plaintext = value?.Bytes ?? default;
            if ((value is not null && plaintext.Length is 0 or > MaximumValueBytes) || expectedVersion is < 0 || expectedVersion == 0 && operationId is null ||
                previousLifetime is { } duration && (duration <= TimeSpan.Zero || duration > TimeSpan.FromDays(1))) throw Error(PlatformErrors.InputInvalid);
            await using var session = await OpenAsync(locator.TenantId, cancellationToken).ConfigureAwait(false);
            await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
            await CheckMountConfigurationAsync(session, cancellationToken).ConfigureAwait(false);
            // 同一把密钥的写入、轮换、删除与重新包裹按引用串行；不同密钥互不等待。
            await LockAsync(session, locator, cancellationToken).ConfigureAwait(false);
            if (operationId is { } retry)
            {
                var previous = await FindOperationAsync(session, locator, retry, operation, expectedVersion!.Value, cancellationToken).ConfigureAwait(false);
                if (previous.HasValue)
                {
                    await session.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return new(new(locator.Reference, previous.Value), false, "replayed");
                }
            }
            var (last, present) = await HeadAsync(session, locator, cancellationToken).ConfigureAwait(false);
            if (operationId.HasValue && (expectedVersion != last || present != (last > 0))) throw Error(PlatformErrors.Conflict);
            Receipt receipt;
            switch (operation)
            {
                case SecretOperations.Write:
                    if (present) throw Error(PlatformErrors.Conflict);
                    await InsertAsync(session, locator, checked(last + 1), plaintext, null, cancellationToken).ConfigureAwait(false);
                    receipt = new(new(locator.Reference, last + 1), true, "written");
                    break;
                case SecretOperations.Rotate:
                    if (!present) throw Error(SecretErrors.NotFound);
                    if (expectedVersion is { } expected && expected != last) throw Error(PlatformErrors.Conflict);
                    await InsertAsync(session, locator, checked(last + 1), plaintext, previousLifetime, cancellationToken).ConfigureAwait(false);
                    receipt = new(new(locator.Reference, last + 1), true, "rotated");
                    break;
                default:
                    var removed = await ExecuteAsync(session, "DELETE FROM " + TableName + " WHERE " + KeyFilter(locator), KeyParameters(locator), cancellationToken).ConfigureAwait(false);
                    receipt = new(new(locator.Reference, last), removed > 0, removed > 0 ? "deleted" : "absent");
                    break;
            }
            if (operationId is { } id)
                await ExecuteAsync(session, """
                    INSERT INTO plugin_kun_config_secrets.operation_receipts
                      (tenant_id, scope, path, operation_id, operation, expected_version, actual_version)
                    VALUES (@tenant, @scope, @path, @op, @kind, @expected, @actual)
                    """, [("tenant", locator.TenantId), ("scope", locator.Scope), ("path", locator.Path), ("op", id),
                    ("kind", operation), ("expected", expectedVersion), ("actual", receipt.Version.Version)], cancellationToken).ConfigureAwait(false);
            // 审计先于提交：审计写不进去时整笔回滚，不留没有审计的写入。事务里的活做完以后，审计与提交不再受调用方取消影响，
            // 免得审计已经写下、调用方一取消库里却回滚了。
            await _observer.RecordAsync(new(caller, auditReference, tenantId, true, receipt.Outcome)
            { Operation = operation, Version = receipt.Changed ? receipt.Version.Version : null }, CancellationToken.None).ConfigureAwait(false);
            recorded = true;
            await session.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return receipt;
        }
        catch (Exception error)
        {
            var canceled = error is OperationCanceledException && cancellationToken.IsCancellationRequested;
            // 调用方取消且还没记过成功审计时什么也没发生，与解析器一样不记；记过以后提交没完成，要补一笔失败。
            if (canceled && !recorded) throw;
            var failure = canceled ? Error(SecretErrors.Unavailable) : Map(error);
            var reference = failure.Error.Code.Code == SecretErrors.InvalidReference.Code ? SecretLocator.InvalidReference : auditReference;
            try
            {
                await _observer.RecordAsync(new(caller, reference, tenantId, false, failure.Error.Code.Code) { Operation = operation },
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch { throw Error(SecretErrors.Unavailable); }
            if (canceled) throw;
            throw failure;
        }
    }

    // 返回重新包裹的版本数；失败时记一笔失败审计并返回 -1，外层接着处理下一把。只有调用方取消、或者失败审计也写不进去时才抛出。
    private async ValueTask<int> RewrapAsync(string caller, SecretLocator locator, string current, CancellationToken cancellationToken)
    {
        var recorded = false;
        try
        {
            await using var session = await OpenAsync(locator.TenantId, cancellationToken).ConfigureAwait(false);
            await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
            await CheckMountConfigurationAsync(session, cancellationToken).ConfigureAwait(false);
            await LockAsync(session, locator, cancellationToken).ConfigureAwait(false);
            var rows = new List<(Guid Id, long Version, string Algorithm, string KeyId, byte[] Wrapped, short Format)>();
            await using (var select = Command(session, "SELECT id, version, algorithm, key_id, wrapped_key, envelope_format FROM " + TableName + " WHERE " + KeyFilter(locator) +
                " AND key_id <> @key ORDER BY version FOR UPDATE", [.. KeyParameters(locator), ("key", current)]))
            await using (var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    rows.Add((reader.GetGuid(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), (byte[])reader.GetValue(4), reader.GetInt16(5)));
            if (rows.Count > 0) await CheckMasterKeyAsync(session, current, cancellationToken).ConfigureAwait(false);
            foreach (var row in rows)
            {
                await CheckMasterKeyAsync(session, row.KeyId, cancellationToken).ConfigureAwait(false);
                var context = SecretEnvelope.Context(locator, row.Version, row.Algorithm, row.Format);
                var dataKey = await _masterKey.UnwrapAsync(row.KeyId, row.Wrapped, context, cancellationToken).ConfigureAwait(false);
                WrappedSecretKey wrapped;
                try { wrapped = await _masterKey.WrapAsync(dataKey, context, cancellationToken).ConfigureAwait(false); }
                finally { CryptographicOperations.ZeroMemory(dataKey); }
                if (wrapped.KeyId != current) throw Error(SecretErrors.Unavailable);
                await ExecuteAsync(session, "UPDATE " + TableName + " SET key_id = @key, wrapped_key = @wrapped WHERE id = @id",
                    [("key", wrapped.KeyId), ("wrapped", wrapped.Value.ToArray()), ("id", row.Id)], cancellationToken).ConfigureAwait(false);
            }
            // 事务里的活做完以后，审计与提交不再受调用方取消影响；审计先于提交，写不进去就整笔回滚。
            foreach (var row in rows)
            {
                await _observer.RecordAsync(new(caller, locator.Reference, locator.TenantId, true, "rewrapped") { Operation = SecretOperations.Rewrap, Version = row.Version },
                    CancellationToken.None).ConfigureAwait(false);
                recorded = true;
            }
            await session.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return rows.Count;
        }
        catch (Exception error)
        {
            var canceled = error is OperationCanceledException && cancellationToken.IsCancellationRequested;
            if (canceled && !recorded) throw;
            var failure = canceled ? Error(SecretErrors.Unavailable) : Map(error);
            try
            {
                await _observer.RecordAsync(new(caller, locator.Reference, locator.TenantId, false, failure.Error.Code.Code) { Operation = SecretOperations.Rewrap },
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch { throw Error(SecretErrors.Unavailable); }
            if (canceled) throw;
            return -1;
        }
    }

    private async ValueTask InsertAsync(INativeDataSession session, SecretLocator locator, long version, ReadOnlyMemory<byte> plaintext, TimeSpan? previousLifetime, CancellationToken cancellationToken)
    {
        var currentKey = _masterKey.CurrentKeyId;
        await CheckMasterKeyAsync(session, currentKey, cancellationToken).ConfigureAwait(false);
        var context = SecretEnvelope.Context(locator, version, _cipher.Algorithm, 2);
        var dataKey = RandomNumberGenerator.GetBytes(_cipher.KeySize);
        try
        {
            var (nonce, sealedData) = SecretEnvelope.Seal(_cipher, dataKey, plaintext.Span, context);
            var wrapped = await _masterKey.WrapAsync(dataKey, context, cancellationToken).ConfigureAwait(false);
            if (wrapped.KeyId != currentKey) throw Error(SecretErrors.Unavailable);
            await ExecuteAsync(session, "INSERT INTO " + TableName + " (id, tenant_id, scope, path, version, state, algorithm, key_id, wrapped_key, nonce, ciphertext, previous_until, envelope_format) " +
                "VALUES (@id, @tenant, @scope, @path, @version, 'pending', @algorithm, @key, @wrapped, @nonce, @sealed, CASE WHEN @lifetime > 0 THEN statement_timestamp() + @lifetime * interval '1 microsecond' END, 2)",
                [("id", Guid.CreateVersion7()), ("tenant", locator.TenantId), ("scope", locator.Scope), ("path", locator.Path), ("version", version),
                    ("algorithm", _cipher.Algorithm), ("key", wrapped.KeyId), ("wrapped", wrapped.Value.ToArray()), ("nonce", nonce), ("sealed", sealedData), ("lifetime", (previousLifetime.GetValueOrDefault().Ticks + 9) / 10)],
                cancellationToken).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(dataKey); }
    }

    private async ValueTask CheckMasterKeyAsync(INativeDataSession session, string id, CancellationToken ct)
    {
        await using var command = Command(session, "SELECT wrapped_check FROM " + SecretMasterKeyRegistration.TableName + " WHERE key_id = @key", ("key", id));
        var check = await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as byte[];
        await SecretMasterKeyRegistration.VerifyAsync(_masterKey, id, check, ct).ConfigureAwait(false);
    }

    private async ValueTask<SecretValue> DecryptAsync(SecretLocator locator, long version, string algorithm, short envelopeFormat, string keyId, byte[] wrapped, byte[] nonce,
        byte[] sealedData, CancellationToken cancellationToken)
    {
        if (!_ciphers.TryGetValue(algorithm, out var cipher)) throw Error(SecretErrors.Unavailable);
        var context = SecretEnvelope.Context(locator, version, algorithm, envelopeFormat);
        var dataKey = await _masterKey.UnwrapAsync(keyId, wrapped, context, cancellationToken).ConfigureAwait(false);
        try
        {
            if (dataKey.Length != cipher.KeySize) throw Error(SecretErrors.IntegrityFailed);
            return SecretEnvelope.Open(cipher, dataKey, nonce, sealedData, context);
        }
        catch (CryptographicException) { throw Error(SecretErrors.IntegrityFailed); }
        finally { CryptographicOperations.ZeroMemory(dataKey); }
    }

    private async ValueTask<INativeDataSession> OpenAsync(string? tenantId, CancellationToken cancellationToken)
    {
        var owner = _owner();
        var data = owner.NativeData();
        var session = tenantId is null
            ? await data.OpenPlatformAsync(_platformBinding ?? throw Error(SecretErrors.Unavailable), owner, cancellationToken).ConfigureAwait(false)
            : await data.OpenTenantAsync(_tenantBinding, cancellationToken).ConfigureAwait(false);
        // NativeData 按宿主的环境租户开会话；它与调用方绑定的租户不同时拒绝，不能借别的租户的会话读写。
        if (session.TenantId?.ToString("D") == tenantId) return session;
        await session.DisposeAsync().ConfigureAwait(false);
        throw Error(SecretErrors.AccessDenied);
    }

    private static async ValueTask LockAsync(INativeDataSession session, SecretLocator locator, CancellationToken cancellationToken)
    {
        await using var command = Command(session, "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@lock, 0))",
            ("lock", "kun.config.secrets:" + locator.Reference));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<(long Last, bool Present)> HeadAsync(INativeDataSession session, SecretLocator locator, CancellationToken cancellationToken)
    {
        await using var command = Command(session, "SELECT version, current_id IS NOT NULL FROM " + SecretVersionHistory.Heads + " WHERE " +
            KeyFilter(locator), KeyParameters(locator));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? (reader.GetInt64(0), reader.GetBoolean(1)) : (0, false);
    }

    private static async ValueTask<int> ExecuteAsync(INativeDataSession session, string sql, (string Name, object? Value)[] parameters, CancellationToken cancellationToken)
    {
        await using var command = Command(session, sql, parameters);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static DbCommand Command(INativeDataSession session, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = session.Connection.CreateCommand(); command.Transaction = session.Transaction; command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter(); parameter.ParameterName = name;
            if (value is null) { parameter.DbType = DbType.String; parameter.Value = DBNull.Value; }
            else parameter.Value = value;
            command.Parameters.Add(parameter);
        }
        return command;
    }

    // RLS 已按会话收窄到当前租户或平台；这里再按租户写一遍条件，两层都要对上才命中。
    private static string TenantFilter(string? tenantId) => tenantId is null ? "tenant_id IS NULL" : "tenant_id = @tenant";
    private static string KeyFilter(SecretLocator locator) => TenantFilter(locator.TenantId) + " AND scope = @scope AND path = @path";
    private static (string Name, object? Value)[] KeyParameters(SecretLocator locator) => locator.TenantId is null
        ? [("scope", locator.Scope), ("path", locator.Path)]
        : [("tenant", locator.TenantId), ("scope", locator.Scope), ("path", locator.Path)];

    private static string? Tenant(ITenantContext? context) => context?.TenantId switch
    {
        null => null,
        { } id when id == Guid.Empty => throw Error(SecretErrors.AccessDenied),
        { } id => id.ToString("D")
    };

    private static void CheckCaller(string caller)
    {
        if (string.IsNullOrWhiteSpace(caller) || caller.Length > 200 || caller.Any(char.IsControl))
            throw new ArgumentException("调用方标识无效。", nameof(caller));
    }

    // 只放过本组件自己的错误码；数据库、密码学与运行时的异常一律换成错误码，不把原文（可能含 SQL 片段或参数）带出去。
    private static ErrorException Map(Exception error) => error switch
    {
        ErrorException coded when Own(coded.Error.Code) => coded,
        ErrorException coded when coded.Error.Code.Code == PlatformErrors.AuthzDenied.Code => Error(SecretErrors.AccessDenied),
        DbException { SqlState: "23505" } => Error(PlatformErrors.Conflict),
        CryptographicException => Error(SecretErrors.IntegrityFailed),
        _ => Error(SecretErrors.Unavailable)
    };
    private static bool Own(ErrorCode code) => code.Code == SecretErrors.InvalidReference.Code || code.Code == SecretErrors.AccessDenied.Code ||
        code.Code == SecretErrors.NotFound.Code || code.Code == SecretErrors.Unavailable.Code || code.Code == SecretErrors.IntegrityFailed.Code ||
        code.Code == PlatformErrors.Conflict.Code || code.Code == PlatformErrors.InputInvalid.Code;
    private static ErrorException Error(ErrorCode code) => new(new Error(code));

    private sealed record Receipt(SecretVersion Version, bool Changed, string Outcome);

    private sealed class Bound(EncryptedSecretStore owner, string caller, ITenantContext? tenantContext) : ISecretStore
    {
        public async ValueTask<SecretVersion> WriteAsync(string reference, SecretValue value, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(value);
            return (await owner.MutateAsync(SecretOperations.Write, caller, tenantContext, reference, value, null, null, cancellationToken).ConfigureAwait(false)).Version;
        }

        public async ValueTask<SecretVersion> RotateAsync(string reference, SecretValue value, long? expectedVersion = null, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(value);
            return (await owner.MutateAsync(SecretOperations.Rotate, caller, tenantContext, reference, value, expectedVersion, null, cancellationToken).ConfigureAwait(false)).Version;
        }

        public async ValueTask<SecretVersion> RotateWithGraceAsync(string reference, SecretValue value, TimeSpan previousLifetime,
            long? expectedVersion = null, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(value);
            return (await owner.MutateAsync(SecretOperations.Rotate, caller, tenantContext, reference, value, expectedVersion, previousLifetime, cancellationToken)
                .ConfigureAwait(false)).Version;
        }

        public async ValueTask<bool> DeleteAsync(string reference, CancellationToken cancellationToken = default) =>
            (await owner.MutateAsync(SecretOperations.Delete, caller, tenantContext, reference, null, null, null, cancellationToken).ConfigureAwait(false)).Changed;

        public override string ToString() => "SecretStore(" + caller + ")";
    }
}

/// <summary>重新包裹的结果：重新包裹的版本数与失败的密钥数；失败的各有一笔失败审计，修好以后重跑即可。</summary>
public sealed record SecretRewrapResult(int Rewrapped, int Failed);
