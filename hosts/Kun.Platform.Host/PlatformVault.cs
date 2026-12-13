using System.Text.Json;
using Kun.Configuration;
using Kun.Configuration.Secrets;
using Kun.Core.MultiTenancy;
using Kun.Data.Native;
using Kun.Data.Native.Postgres;
using Kun.Errors;
using Kun.Runtime;
using Npgsql;

namespace Kun.Platform.Host;

// 通用保险箱和成员连接器分库。密钥、特权句柄、迁移连接均不交给插件可见的 DI。
internal sealed partial class PlatformVault
{
    private const string Owner = "kun.vault";
    private static readonly string[] Roles = ["SecretTenant", "SecretPlatform", "DirectoryTenant", "DirectoryPlatform"];
    private static readonly string[] Bindings = ["vault_secret_tenant", "vault_secret_platform", "vault_directory_tenant", "vault_directory_platform"];
    private readonly IConfigurationSection _vault;
    private readonly bool _development;
    private readonly string _mount;
    private readonly string[] _roles;
    private readonly Dictionary<string, string> _keys;
    private readonly string _currentKey;
    private VaultDirectory? _current;
    private readonly Dictionary<string, SecretAccessPolicy> _consumers = new(StringComparer.Ordinal);
    internal VaultDirectory? Current => Volatile.Read(ref _current);

    private PlatformVault(IConfiguration configuration, IHostEnvironment environment)
    {
        _vault = configuration.GetSection("Vault");
        _development = environment.IsDevelopment();
        _mount = Absolute(configuration["Secrets:MountRoot"]);
        _roles = Roles.Select(role => Required(role + "Role")).ToArray();
        if (_roles.Distinct(StringComparer.Ordinal).Count() != Roles.Length) throw Invalid();
        _ = SecretStoreStorage.ExpectedGuard(_roles[0], _roles[1]);
        _ = VaultStorage.ExpectedGuard(_roles[2], _roles[3]);
        _currentKey = Required("CurrentKeyId");
        _keys = _vault.GetSection("KeyFiles").GetChildren().ToDictionary(item => item.Key, item => Absolute(item.Value), StringComparer.Ordinal);
        if (!_keys.ContainsKey(_currentKey)) throw Invalid();
    }

    internal static PlatformVault? Configure(PlatformHostComposition composition)
    {
        var config = composition.Builder.Configuration;
        if (!config.GetValue<bool>("Vault:Enabled")) return null;
        if (composition.Settings.SecretMountRoot is null) throw Invalid();
        var vault = new PlatformVault(config, composition.Builder.Environment);
        composition.AddPatch(Path.Combine(AppContext.BaseDirectory, "vault.overlay.yml"))
            .AddComponent(new PlatformComponent(Owner, "Kun.Configuration.Secrets.VaultComponent, Kun.Configuration.Secrets",
                activation => new Trusted(activation.Runtime, new VaultComponent(
                    ct => vault.OpenAsync(activation.Runtime.GetContext("vault", ScopeKey.Global), ct), vault.Attach))));
        if (PlatformIdentity.Enabled(config)) composition.AddOperations("/api/integrations", vault.Map);
        return vault;
    }

    internal SecretAccessPolicy[] Policies(PlatformComposition composed, SecretAccessPolicy[] policies)
    {
        if (!composed.Components.TryGetValue("vault", out var vault) || vault.Plugin != Owner) throw Invalid();
        var merged = policies.ToDictionary(item => item.Id, StringComparer.Ordinal);
        foreach (var entry in composed.Snapshot.Entries)
        {
            var id = composed.Components[entry.Id].Plugin;
            if (!entry.Manifest.TryGetProperty("policy", out var policy) || !policy.TryGetProperty("permissions", out var permissions)
                || !permissions.TryGetProperty("secrets", out var secrets)) continue;
            var declared = secrets.EnumerateArray().Select(grant => new SecretGrant(
                grant.GetProperty("name").GetString()!, grant.GetProperty("scope").GetString()!))
                .Where(grant => Specific(grant.Name)).ToArray();
            if (declared.Length == 0) continue;
            var approved = _vault.GetSection("Approved:" + id).GetChildren().Select(item =>
                new SecretGrant(item["Name"] ?? throw Invalid(), item["Scope"] ?? throw Invalid())).ToArray();
            if (approved.Any(grant => !Specific(grant.Name))) throw Invalid();
            var consumer = new SecretAccessPolicy(id, declared, approved);
            if (!_consumers.TryAdd(id, consumer)) throw Invalid();
            merged[id] = merged.TryGetValue(id, out var prior)
                ? new(id, [.. prior.Declared, .. declared], [.. prior.Approved, .. approved]) : consumer;
        }
        return merged.Values.ToArray();

        static bool Specific(string name) => name.Split('/') is ["vault", not ("" or "*"), .., _];
    }

    internal ISecretResolver ForIdentity(IPluginContext identity, ITenantContext tenant)
    {
        const string id = "kun.identity.server";
        if (identity.Entry.Plugin != id || !_consumers.TryGetValue(id, out var policy)) throw Invalid();
        return new SecretResolverFactory(new SecretResolverOptions
        {
            MountRoot = _mount,
            Policies = [policy],
            Vault = () => Current,
            PrivateVaultHost = true
        }, identity.Services.GetRequiredService<ISecretAccessObserver>()).ForHost(id, tenant);
    }

    private Attachment Attach(VaultDirectory directory)
    {
        if (Interlocked.CompareExchange(ref _current, directory, null) is not null) throw Invalid();
        return new Attachment(this, directory);
    }

    private sealed class Attachment(PlatformVault host, VaultDirectory directory) : IDisposable
    {
        public void Dispose() => Interlocked.CompareExchange(ref host._current, null, directory);
    }

    private async ValueTask<VaultDirectory> OpenAsync(IPluginContext ctx, CancellationToken ct)
    {
        ServiceProvider? provider = null;
        PluginLoader? loader = null;
        var stage = "装配";
        try
        {
            var tenant = ctx.Services.GetRequiredService<ITenantContext>();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(tenant);
            services.AddSingleton(ErrorCatalog.CreateDefault());
            var connections = Roles.Select(role => ReadConnection(role + "ConnectionFile")).ToArray();
            if (connections.Select(c => (c.Host, c.Port, c.Database)).Distinct().Count() != 1) throw Invalid();
            var secrets = SecretStoreStorage.ExpectedGuard(_roles[0], _roles[1]);
            var directory = VaultStorage.ExpectedGuard(_roles[2], _roles[3]);
            var secretTables = new[] { SecretStoreStorage.Table, "secret_heads", "operation_receipts" }.Select(
                name => new NativeDataTable(SecretStoreStorage.Schema, name, SecretStoreStorage.GuardPolicy, secrets, secrets)).ToArray();
            var directoryTables = VaultStorage.Tables.Select(
                name => new NativeDataTable(VaultStorage.Schema, name, VaultStorage.GuardPolicy, directory, directory)).ToArray();
            for (var i = 0; i < connections.Length; i++)
            {
                stage = Roles[i];
                var connection = connections[i];
                if (connection.Username != _roles[i]) throw Invalid();
                await using var check = new NpgsqlConnection(connection.ConnectionString);
                await check.OpenAsync(ct).ConfigureAwait(false);
                await VerifyAsync(check, false, i < 2 ? VaultStorage.Schema : SecretStoreStorage.Schema, ct).ConfigureAwait(false);
                services.AddKunNativeData(new(Bindings[i], _roles[i], i % 2 == 0 ? NativeDataAccess.Tenant : NativeDataAccess.Platform,
                    _ => ValueTask.FromResult(connection.ConnectionString), i < 2 ? secretTables : directoryTables));
            }
            stage = "受限数据连接";
            provider = services.BuildServiceProvider();
            loader = new PluginLoader(provider);
            var data = new PluginDefinition(new PluginEntry("data", "kun.data.native", "1.0.0", ScopeKey.Global, 0,
                JsonSerializer.SerializeToElement(new { connections = Bindings })), new NativeDataComponent(), [NativeDataDefinition.Key]);
            var owner = new PluginDefinition(new PluginEntry("owner", Owner, "1.0.0", ScopeKey.Global, 0,
                JsonSerializer.SerializeToElement(new { })), new PrivateOwner(), []);
            await loader.MountAsync([data, owner], ct).ConfigureAwait(false);
            foreach (var key in new[] { "data", "owner" })
                if (loader.GetState(key, ScopeKey.Global) != PluginState.Ready)
                    throw loader.GetFailure(key, ScopeKey.Global) ?? Invalid();
            stage = "密钥和审计";
            IPluginContext Context() => loader.GetContext("owner", ScopeKey.Global);
            var store = new EncryptedSecretStore(Context, new EncryptedSecretStoreOptions
            {
                TenantBinding = Bindings[0],
                PlatformBinding = Bindings[1]
            }, Master(_currentKey), ctx.Services.GetRequiredService<ISecretAccessObserver>());
            ctx.Effect(() => provider.DisposeAsync());
            ctx.Effect(() => loader.DisposeAsync());
            return new VaultDirectory(Context, tenant, store, Bindings[2], Bindings[3]);
        }
        catch (Exception error)
        {
            if (loader is not null) await loader.DisposeAsync().ConfigureAwait(false);
            if (provider is not null) await provider.DisposeAsync().ConfigureAwait(false);
            if (error is OperationCanceledException && ct.IsCancellationRequested) throw;
            throw new InvalidOperationException($"保险箱启动检查失败（{stage}，{error.GetType().Name}）。");
        }
    }

    internal static async Task MigrateAsync(IConfiguration config, IHostEnvironment environment, CancellationToken ct)
    {
        if (!config.GetValue<bool>("Vault:Enabled")) return;
        try
        {
            var vault = new PlatformVault(config, environment);
            var admin = vault.ReadConnection("MigrationConnectionFile");
            if (vault._roles.Contains(admin.Username)) throw Invalid();
            await using var connection = new NpgsqlConnection(admin.ConnectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await VerifyAsync(connection, true, null, ct).ConfigureAwait(false);
            var roles = vault._roles;
            await SecretStoreStorage.MigrateAsync(connection, roles[0], roles[1], ct).ConfigureAwait(false);
            await SecretStoreStorage.RegisterMasterKeysAsync(connection, vault._keys.Keys.Select(vault.Master).ToArray(), ct).ConfigureAwait(false);
            await VaultStorage.MigrateAsync(connection, roles[2], roles[3], ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { throw Invalid(); }
    }

    private static async Task VerifyAsync(NpgsqlConnection connection, bool initialize, string? forbidden, CancellationToken ct)
    {
        await using var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand { Connection = connection, Transaction = tx };
        if (initialize)
        {
            command.CommandText = "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('kun.config.secrets:migration', 0))";
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        command.CommandText = "SELECT pg_catalog.to_regnamespace('kun_identity_vault') IS NULL";
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true) throw Invalid();
        if (initialize)
        {
            // 认领和身份专库使用同一把锁；后者拒绝已被目录认领的库。
            command.CommandText = "CREATE SCHEMA IF NOT EXISTS plugin_kun_vault";
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        else
        {
            command.CommandText = "SELECT NOT pg_catalog.has_schema_privilege(current_user,@forbidden,'usage')";
            command.Parameters.AddWithValue("forbidden", forbidden!);
            if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true) throw Invalid();
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private ISecretMasterKey Master(string id) => _development
        ? new FileSecretMasterKey(id, _keys) : FileSecretMasterKey.FromProjectedVolume(id, _keys);

    private string Required(string field) => _vault[field] is { Length: > 0 } value ? value : throw Invalid();
    private static string Absolute(string? path) => !string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path) ? path : throw Invalid();
    private NpgsqlConnectionStringBuilder ReadConnection(string field)
    {
        var connection = new NpgsqlConnectionStringBuilder(PlatformHostSettings.ReadSecret(Absolute(_vault[field])));
        return !string.IsNullOrWhiteSpace(connection.Database) && !string.IsNullOrWhiteSpace(connection.Host) ? connection : throw Invalid();
    }

    private static InvalidOperationException Invalid() => new("保险箱没有通过角色、库域或引导材料校验。");

    private sealed class Trusted(PluginLoader runtime, VaultComponent component) : IKunPlugin
    {
        public IReadOnlyList<ServiceKey> Inject => component.Inject;
        public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct)
        {
            if (!ReferenceEquals(ctx, runtime.GetContext("vault", ScopeKey.Global))) throw Invalid();
            return component.ApplyAsync(ctx, config, ct);
        }
    }

    private sealed class PrivateOwner : IKunPlugin
    {
        public IReadOnlyList<ServiceKey> Inject => [NativeDataDefinition.Key];
        public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct) => ValueTask.CompletedTask;
    }
}
