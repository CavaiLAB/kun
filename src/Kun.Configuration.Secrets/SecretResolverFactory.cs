using Kun.Core.MultiTenancy;
using Kun.Errors;
using Kun.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Configuration.Secrets;

/// <summary>不可变策略、按需文件读取与可选的可写密钥库的组合；不缓存已解析值。</summary>
public sealed class SecretResolverFactory : ISecretResolverFactory
{
    private readonly MountedSecretStore _mounted;
    private readonly EncryptedSecretStore? _writable;
    private readonly Dictionary<string, Binding> _bindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SecretAccessPolicy> _policies = new(StringComparer.Ordinal);
    private readonly ISecretAccessObserver _observer;
    private readonly bool _allowDev;
    private readonly Func<VaultDirectory?>? _vault;
    private readonly bool _privateVaultHost;

    /// <summary>构造解析器工厂，复制绑定和策略，避免调用方事后扩大授权。</summary>
    public SecretResolverFactory(SecretResolverOptions options, ISecretAccessObserver observer)
    {
        ArgumentNullException.ThrowIfNull(options); ArgumentNullException.ThrowIfNull(observer);
        _vault = options.Vault;
        _privateVaultHost = options.PrivateVaultHost;
        _mounted = new MountedSecretStore(options.MountRoot); _writable = options.Store; _observer = observer; _allowDev = options.AllowDevelopmentReferences;
        foreach (var item in options.Bindings)
        {
            var reference = Parse(item.Reference);
            string path = reference.Path;
            if (reference.Scope == "tenant")
            {
                if (string.IsNullOrWhiteSpace(item.TenantId) || !path.StartsWith(item.TenantId + "/", StringComparison.Ordinal)) throw Error(SecretErrors.InvalidReference);
                path = path[(item.TenantId.Length + 1)..];
            }
            else if (item.TenantId is not null) throw Error(SecretErrors.InvalidReference);
            if (VaultPath.Reserved(path)) throw Error(SecretErrors.InvalidReference);
            if (!_bindings.TryAdd(reference.ToString(), new Binding(reference, path, item.Location, item.TenantId))) throw Error(SecretErrors.InvalidReference);
        }
        _writable?.CheckMounts(_bindings.Keys);
        foreach (var policy in options.Policies)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(policy.Id);
            foreach (var grant in policy.Declared.Concat(policy.Approved)) ValidatePermission(grant);
            if (!_policies.TryAdd(policy.Id, new SecretAccessPolicy(policy.Id, policy.Declared.ToArray(), policy.Approved.ToArray())))
                throw Error(SecretErrors.InvalidReference);
        }
    }

    /// <inheritdoc />
    public ISecretResolver ForPlugin(IPluginContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new Bound(this, context.Entry.Plugin, true, () => context.Services.GetService<ITenantContext>()?.TenantId?.ToString("D"), () =>
        {
            // 每次使用都核对上下文仍然活动且 Config 可见，缓存解析器不能跨卸载继续使用。
            if (!ReferenceEquals(context.Config().Secrets, this)) throw Error(SecretErrors.AccessDenied);
            var tenant = context.Services.GetService<ITenantContext>()?.TenantId?.ToString("D");
            if (context.Scope.Kind == "tenant" && context.Scope.Id != tenant) throw Error(SecretErrors.AccessDenied);
        });
    }
    /// <inheritdoc />
    public ISecretResolver ForHost(string policyId, ITenantContext? tenantContext = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(policyId);
        return new Bound(this, policyId, _privateVaultHost, () => tenantContext?.TenantId?.ToString("D"), static () => { });
    }

    private async ValueTask<SecretValue> ResolveAsync(string input, string caller, bool vaultCaller, string? tenantId, Action check, long? requestedVersion,
        CancellationToken cancellationToken)
    {
        var auditReference = SecretLocator.InvalidReference;
        var auditCaller = _policies.ContainsKey(caller) ? caller : "[unknown-caller]";
        SecretValue? result = null;
        try
        {
            check();
            if (requestedVersion is <= 0) throw Error(PlatformErrors.InputInvalid);
            var reference = Parse(input);
            // 引用解析得了就记规范引用，即使随后被拒；解析不了才记占位符。
            auditReference = SecretLocator.Audited(reference);
            if (!_policies.TryGetValue(caller, out var policy)) throw Error(SecretErrors.AccessDenied);
            _bindings.TryGetValue(reference.ToString(), out var binding);
            if (binding is null && reference.Scope == "tenant" && tenantId is not null)
                _bindings.TryGetValue("secretRef://tenant/" + tenantId + "/" + reference.Path, out binding);
            long? version = null;
            if (binding is not null)
            {
                auditReference = binding.Reference.ToString();
                if (!Allows(policy.Declared, binding.Reference.Scope, binding.Path) || !Allows(policy.Approved, binding.Reference.Scope, binding.Path) ||
                    binding.Reference.Scope == "tenant" && (tenantId is null || binding.TenantId != tenantId) ||
                    binding.Reference.Scope == "dev" && !_allowDev) throw Error(SecretErrors.AccessDenied);
                if (_writable is null && requestedVersion is not null) throw Error(SecretErrors.NotFound);
                result = _writable is null ? await _mounted.ReadAsync(binding.Location, cancellationToken).ConfigureAwait(false) :
                    await _writable.ReadMountAsync(_mounted, binding.Location, tenantId, requestedVersion, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // 未登记和无权访问的引用不对调用方暴露不同的存在性信息：没有可写库、定位不了或无权时都报拒绝，
                // 有权的调用方才会看到库里有没有这把密钥。
                var locator = EncryptedSecretStore.Locate(reference, tenantId, _allowDev);
                auditReference = locator.Reference;
                if (!Allows(policy.Declared, locator.Scope, locator.Path) || !Allows(policy.Approved, locator.Scope, locator.Path))
                    throw Error(SecretErrors.AccessDenied);
                if (VaultPath.Reserved(locator.Path))
                {
                    if (!vaultCaller || _vault?.Invoke() is not { } directory) throw Error(SecretErrors.AccessDenied);
                    var path = VaultPath.Parse(locator, input);
                    (result, version) = await directory.ResolveVersionAsync(caller, locator, path, requestedVersion, cancellationToken).ConfigureAwait(false);
                    if (!ReferenceEquals(directory, _vault())) throw Error(SecretErrors.AccessDenied);
                }
                else
                {
                    if (_writable is null) throw Error(SecretErrors.AccessDenied);
                    (result, version) = await _writable.ReadAsync(locator, requestedVersion, cancellationToken).ConfigureAwait(false);
                }
            }
            check();
            await _observer.RecordAsync(new(auditCaller, auditReference, tenantId, true, "resolved") { Version = version }, cancellationToken).ConfigureAwait(false);
            check();
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result?.Dispose(); throw;
        }
        catch (Exception error)
        {
            result?.Dispose();
            var failure = error switch
            {
                ErrorException coded => coded,
                ObjectDisposedException or ServiceNotReadyException => Error(SecretErrors.AccessDenied),
                _ => Error(SecretErrors.Unavailable)
            };
            var reference = failure.Error.Code.Code == SecretErrors.InvalidReference.Code ? SecretLocator.InvalidReference : auditReference;
            try { await _observer.RecordAsync(new(auditCaller, reference, tenantId, false, failure.Error.Code.Code), CancellationToken.None).ConfigureAwait(false); }
            catch { throw Error(SecretErrors.Unavailable); }
            throw failure;
        }
    }

    private static bool Allows(IReadOnlyList<SecretGrant> grants, string scope, string path) => grants.Any(grant =>
        grant.Scope == scope && (grant.Name == path ||
            grant.Name.EndsWith("/*", StringComparison.Ordinal) && path.StartsWith(grant.Name[..^1], StringComparison.Ordinal)));
    private static void ValidatePermission(SecretGrant permission)
    {
        if (string.IsNullOrWhiteSpace(permission.Name)) throw Error(SecretErrors.InvalidReference);
        if (permission.Scope is not ("platform" or "tenant" or "dev")) throw Error(SecretErrors.InvalidReference);
        var name = permission.Name.EndsWith("/*", StringComparison.Ordinal) ? permission.Name[..^2] : permission.Name;
        _ = Parse("secretRef://" + permission.Scope + "/" + name);
    }
    private static SecretReference Parse(string value)
    {
        try { return SecretReference.Parse(value); }
        catch (Exception error) when (error is FormatException or ArgumentException) { throw Error(SecretErrors.InvalidReference); }
    }
    private static ErrorException Error(ErrorCode code) => new(new Error(code));
    private sealed record Binding(SecretReference Reference, string Path, KubernetesSecretLocation Location, string? TenantId);
    private sealed class Bound(SecretResolverFactory owner, string caller, bool vaultCaller, Func<string?> tenant, Action check) : ISecretResolver
    {
        public ValueTask<SecretValue> ResolveAsync(string reference, CancellationToken cancellationToken = default) => Read(reference, null, cancellationToken);
        public ValueTask<SecretValue> ResolveVersionAsync(string reference, long version, CancellationToken cancellationToken = default) => Read(reference, version, cancellationToken);
        private ValueTask<SecretValue> Read(string reference, long? version, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var expectedTenant = tenant();
            return owner.ResolveAsync(reference, caller, vaultCaller, expectedTenant, () =>
            {
                check();
                if (tenant() != expectedTenant) throw Error(SecretErrors.AccessDenied);
            }, version, cancellationToken);
        }
    }
}
