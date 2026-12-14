using System.Text.Json;
using Kun.Configuration;
using Kun.Configuration.Secrets;
using Kun.Core.MultiTenancy;
using Kun.Data.Native;
using Kun.Data.Native.Postgres;
using Kun.Errors;
using Kun.Identity.Server;
using Kun.Runtime;
using Npgsql;

namespace Kun.Platform.Host;

// 凭据绑定、主密钥及带 ForHost 权限的工厂只在身份实例的闭包中存活。
internal sealed class PlatformConnectionVault
{
    private const string Owner = "kun.identity.server";
    private const string TenantBinding = "connection_tenant";
    private const string PlatformBinding = "connection_platform";
    private readonly IConfigurationSection _vault;
    private readonly bool _development;
    private readonly string _tenantRole;
    private readonly string _platformRole;
    private readonly Dictionary<string, string> _keyFiles;
    private readonly string _currentKey;
    private readonly SecretBinding[] _bindings;
    private readonly SecretGrant[] _grants;
    private readonly PlatformVault? _general;
    private readonly HashSet<string> _clientSecrets;

    private PlatformConnectionVault(IConfiguration configuration, IHostEnvironment environment, PlatformVault? general)
    {
        _general = general;
        _vault = configuration.GetSection("Identity:Connections:Vault");
        _development = environment.IsDevelopment();
        _tenantRole = Required("TenantRole");
        _platformRole = Required("PlatformRole");
        _ = SecretStoreStorage.ExpectedGuard(_tenantRole, _platformRole);
        _currentKey = Required("CurrentKeyId");
        _keyFiles = _vault.GetSection("KeyFiles").GetChildren().ToDictionary(item => item.Key, item => Absolute(item.Value), StringComparer.Ordinal);
        var clients = configuration.GetSection("Identity:Connections:Connectors").GetChildren()
            .Select(item => item["ClientSecretRef"]).OfType<string>().Select(SecretReference.Parse).ToArray();
        if (clients.Any(reference => reference.Scope != "platform")) throw Misconfigured();
        _clientSecrets = clients.Where(reference => reference.Path.StartsWith("vault/", StringComparison.Ordinal))
            .Select(reference => reference.ToString()).ToHashSet(StringComparer.Ordinal);
        if (_clientSecrets.Count != 0 && general is null && !configuration.GetValue<bool>("Vault:Enabled")) throw Misconfigured();
        clients = clients.Where(reference => !_clientSecrets.Contains(reference.ToString())).ToArray();
        var allowed = clients.Select(reference => reference.ToString()).ToHashSet(StringComparer.Ordinal);
        _bindings = _vault.GetSection("Bindings").GetChildren().Select(item =>
        {
            if (item["Reference"] is not { } reference || !allowed.Contains(reference)) throw Misconfigured();
            return new SecretBinding(reference, KubernetesSecretLocation.Parse(item["Locator"] ?? throw Misconfigured()));
        }).ToArray();
        if (_bindings.Length != _bindings.DistinctBy(binding => binding.Reference, StringComparer.Ordinal).Count()) throw Misconfigured();
        _grants = [new("connections/*", "tenant"), .. clients.Select(reference => new SecretGrant(reference.Path, "platform")).Distinct()];
    }

    internal static IKunPlugin Component(IConfiguration configuration, IHostEnvironment environment, PluginLoader runtime, PlatformVault? general = null) =>
        configuration.GetSection("Identity:Connections:Connectors").GetChildren().Any()
            ? new TrustedIdentity(runtime, new IdentityServerComponent(new PlatformConnectionVault(configuration, environment, general).OpenAsync))
            : new IdentityServerComponent();

    // 所有可能涉及引导凭据的异常都在这里截断，宿主可以安全输出启动失败。
    private async ValueTask<ConnectionSecretAccess> OpenAsync(IPluginContext identity, CancellationToken ct)
    {
        var services = new ServiceCollection();
        var tenant = identity.Services.GetRequiredService<ITenantContext>();
        services.AddSingleton(tenant);
        services.AddSingleton(ErrorCatalog.CreateDefault());
        var guard = SecretStoreStorage.ExpectedGuard(_tenantRole, _platformRole);
        NativeDataTable[] tables = [new(SecretStoreStorage.Schema, SecretStoreStorage.Table, SecretStoreStorage.GuardPolicy, guard, guard),
            new(SecretStoreStorage.Schema, "operation_receipts", SecretStoreStorage.GuardPolicy, guard, guard),
            new(SecretStoreStorage.Schema, "secret_heads", SecretStoreStorage.GuardPolicy, guard, guard)];
        ServiceProvider? provider = null;
        PluginLoader? loader = null;
        try
        {
            var tenantConnection = ReadConnection("TenantConnectionFile");
            var platformConnection = ReadConnection("PlatformConnectionFile");
            if (tenantConnection.Username != _tenantRole || platformConnection.Username != _platformRole ||
                tenantConnection.Database != platformConnection.Database || tenantConnection.Host != platformConnection.Host || tenantConnection.Port != platformConnection.Port)
                throw Misconfigured();
            await using (var check = new NpgsqlConnection(tenantConnection.ConnectionString))
            {
                await check.OpenAsync(ct).ConfigureAwait(false);
                await ConnectionVaultDatabase.VerifyAsync(check, _tenantRole, _platformRole, false, ct).ConfigureAwait(false);
            }
            services.AddKunNativeData(new(TenantBinding, _tenantRole, NativeDataAccess.Tenant, _ => ValueTask.FromResult(tenantConnection.ConnectionString), tables));
            services.AddKunNativeData(new(PlatformBinding, _platformRole, NativeDataAccess.Platform, _ => ValueTask.FromResult(platformConnection.ConnectionString), tables));
            provider = services.BuildServiceProvider();
            loader = new PluginLoader(provider);
            var data = new PluginDefinition(new PluginEntry("data", "kun.data.native", "1.0.0", ScopeKey.Global, 0,
                JsonSerializer.SerializeToElement(new { connections = new[] { TenantBinding, PlatformBinding } })), new NativeDataComponent(), [NativeDataDefinition.Key]);
            var owner = new PluginDefinition(new PluginEntry("owner", Owner, "1.0.0", ScopeKey.Global, 0, JsonSerializer.SerializeToElement(new { })), new VaultOwner(), []);
            await loader.MountAsync([data, owner], ct).ConfigureAwait(false);
            if (loader.GetState("owner", ScopeKey.Global) != PluginState.Ready || loader.GetState("data", ScopeKey.Global) != PluginState.Ready) throw Misconfigured();
            IPluginContext PrivateOwner() => loader.GetContext("owner", ScopeKey.Global);
            var observer = new ConnectionVaultObserver(identity, tenant);
            var options = new EncryptedSecretStoreOptions
            {
                TenantBinding = TenantBinding,
                PlatformBinding = PlatformBinding,
                MountedReferences = _bindings.Select(binding => binding.Reference).ToArray()
            };
            var store = new EncryptedSecretStore(PrivateOwner, options, Master(_currentKey), observer);
            var resolvers = new SecretResolverFactory(new SecretResolverOptions
            {
                MountRoot = Absolute(_vault["MountRoot"]),
                Bindings = _bindings,
                Policies = [new(Owner, _grants, _grants)],
                Store = store
            }, observer);
            identity.Effect(() => provider.DisposeAsync());
            identity.Effect(() => loader.DisposeAsync());
            var legacy = resolvers.ForHost(Owner, tenant);
            ISecretResolver resolver = _clientSecrets.Count == 0 ? legacy :
                new ClientResolver(_clientSecrets, _general!.ForIdentity(identity, tenant), legacy);
            return new ConnectionSecretAccess(_ => store.ForHost(Owner, tenant), _ => resolver);
        }
        catch (Exception error)
        {
            if (loader is not null) await loader.DisposeAsync().ConfigureAwait(false);
            if (provider is not null) await provider.DisposeAsync().ConfigureAwait(false);
            if (error is OperationCanceledException && ct.IsCancellationRequested) throw;
            throw Misconfigured();
        }
    }

    internal static async Task MigrateAsync(IConfiguration config, IHostEnvironment environment, CancellationToken ct)
    {
        if (!PlatformIdentity.Enabled(config) || !config.GetSection("Identity:Connections:Connectors").GetChildren().Any()) return;
        try
        {
            var vault = new PlatformConnectionVault(config, environment, null);
            var migration = vault.ReadConnection("MigrationConnectionFile");
            await using var connection = new NpgsqlConnection(migration.ConnectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await ConnectionVaultDatabase.VerifyAsync(connection, vault._tenantRole, vault._platformRole, true, ct).ConfigureAwait(false);
            await SecretStoreStorage.MigrateAsync(connection, vault._tenantRole, vault._platformRole, ct).ConfigureAwait(false);
            var masters = vault._keyFiles.Keys.Select(vault.Master).ToArray();
            if (!masters.Any(key => key.CurrentKeyId == vault._currentKey)) throw Misconfigured();
            await SecretStoreStorage.RegisterMasterKeysAsync(connection, masters, ct).ConfigureAwait(false);
            await SecretStoreStorage.ConfigureMountedReferencesAsync(connection, vault._bindings.Select(binding => binding.Reference), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { throw Misconfigured(); }
    }

    private ISecretMasterKey Master(string id) => _development
        ? new FileSecretMasterKey(id, _keyFiles) : FileSecretMasterKey.FromProjectedVolume(id, _keyFiles);

    private string Required(string name) => _vault[name] is { Length: > 0 } value ? value : throw Misconfigured();
    private static string Absolute(string? path) => !string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path) ? path : throw Misconfigured();
    private NpgsqlConnectionStringBuilder ReadConnection(string field)
    {
        var connection = new NpgsqlConnectionStringBuilder(PlatformHostSettings.ReadSecret(Absolute(_vault[field])));
        return !string.IsNullOrWhiteSpace(connection.Database) && !string.IsNullOrWhiteSpace(connection.Host) ? connection : throw Misconfigured();
    }

    // 只有逐一登记的平台客户端密钥可转交通用保险箱，成员路径永远留在成员专库。
    private sealed class ClientResolver(HashSet<string> clients, ISecretResolver general, ISecretResolver legacy) : ISecretResolver
    {
        public ValueTask<SecretValue> ResolveAsync(string reference, CancellationToken cancellationToken = default) =>
            (clients.Contains(reference) ? general : legacy).ResolveAsync(reference, cancellationToken);
        public ValueTask<SecretValue> ResolveVersionAsync(string reference, long version, CancellationToken cancellationToken = default) =>
            (clients.Contains(reference) ? general : legacy).ResolveVersionAsync(reference, version, cancellationToken);
    }

    // 预装 Registry 可列举组件实例。只有宿主装载器当前的 identity 上下文能启动持有私库的实例。
    private sealed class TrustedIdentity(PluginLoader runtime, IdentityServerComponent component) : IKunPlugin
    {
        public IReadOnlyList<ServiceKey> Inject => component.Inject;

        public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct)
        {
            if (!ReferenceEquals(ctx, runtime.GetContext("identity", ScopeKey.Global))) throw Misconfigured();
            return component.ApplyAsync(ctx, config, ct);
        }
    }

    private static InvalidOperationException Misconfigured() => new("身份专用连接器凭据库未配置，或未通过数据库、角色与引导材料校验。");

    private sealed class VaultOwner : IKunPlugin
    {
        public IReadOnlyList<ServiceKey> Inject => [NativeDataDefinition.Key];
        public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct) => ValueTask.CompletedTask;
    }
}
