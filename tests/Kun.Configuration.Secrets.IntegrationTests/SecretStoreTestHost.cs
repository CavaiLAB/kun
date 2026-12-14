using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Kun.Audit;
using Kun.Audit.Postgres;
using Kun.Configuration.Platform;
using Kun.Core.MultiTenancy;
using Kun.Data.Native;
using Kun.Data.Native.Postgres;
using Kun.Errors;
using Kun.MultiTenancy;
using Kun.Plugin.Sdk;
using Kun.Runtime;
using Kun.Testing.Containers;
using Kun.Testing.NativeAudit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Kun.Configuration.Secrets.IntegrationTests;

/// <summary>一个测试库：密钥库的两个受限登录与表、原生审计的角色与表。两个宿主可以共用同一个库。</summary>
internal sealed record SecretStoreDatabase(string Admin, string TenantRole, string PlatformRole, string TenantConnection, string PlatformConnection,
    NativeAuditDatabase Audit)
{
    internal string CatalogTenantRole => TenantRole + "_directory";
    internal string CatalogPlatformRole => PlatformRole + "_directory";
    internal string DirectoryConnection(bool platform)
    {
        var connection = new NpgsqlConnectionStringBuilder(platform ? PlatformConnection : TenantConnection)
        {
            Username = platform ? CatalogPlatformRole : CatalogTenantRole
        };
        return connection.ConnectionString;
    }
    public override string ToString() => "SecretStoreDatabase(redacted)";

    internal static async Task<SecretStoreDatabase> Create(PostgresFixture postgres, CancellationToken ct)
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var tenantRole = "secrets_t_" + suffix; var platformRole = "secrets_p_" + suffix;
        var tenantPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var platformPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        await using (var admin = new NpgsqlConnection(postgres.ConnectionString))
        {
            await admin.OpenAsync(ct);
            await using (var command = new NpgsqlCommand($"""
                DROP SCHEMA IF EXISTS {SecretStoreStorage.Schema} CASCADE;
                DROP SCHEMA IF EXISTS {VaultStorage.Schema} CASCADE;
                CREATE ROLE {tenantRole}_directory LOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD '{tenantPassword}';
                CREATE ROLE {platformRole}_directory LOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD '{platformPassword}';
                CREATE ROLE {tenantRole} LOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD '{tenantPassword}';
                CREATE ROLE {platformRole} LOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD '{platformPassword}';
                """, admin)) await command.ExecuteNonQueryAsync(ct);
            await SecretStoreStorage.MigrateAsync(admin, tenantRole, platformRole, ct);
            await VaultStorage.MigrateAsync(admin, tenantRole + "_directory", platformRole + "_directory", ct);
            // 模拟旧版曾授出过多的列权限，两种在线角色升级后都只能更新重新包裹的两列。
            await using (var grants = new NpgsqlCommand($"GRANT UPDATE (state, ciphertext) ON {SecretStoreStorage.Schema}.{SecretStoreStorage.Table} TO {tenantRole}, {platformRole}", admin))
                await grants.ExecuteNonQueryAsync(ct);
            await SecretStoreStorage.MigrateAsync(admin, tenantRole, platformRole, ct);
        }
        string Connection(string role, string password) => new NpgsqlConnectionStringBuilder(postgres.ConnectionString)
        { Username = role, Password = password, MaxPoolSize = 20, Enlist = false }.ConnectionString;
        return new(postgres.ConnectionString, tenantRole, platformRole, Connection(tenantRole, tenantPassword), Connection(platformRole, platformPassword),
            await NativeAuditDatabase.Create(postgres, ct));
    }
}

/// <summary>
/// 一个宿主：NativeData 挂四条绑定（密钥库租户、平台，审计租户、平台），挂原生审计组件、一个 global 的可信上下文（owner）、
/// 平台配置组件与一个租户里的消费者。密钥库、解析器与配置组件共用同一个审计链接收端；日志全部收下供检查。
/// </summary>
internal sealed class SecretStoreTestHost : IAsyncDisposable
{
    internal const string TenantA = "01900000-0000-7000-8000-000000000001";
    internal const string TenantB = "01900000-0000-7000-8000-000000000002";
    internal const string Consumer = "kun.consumer";
    private static readonly string[] Connections = ["secrets_tenant", "secrets_platform", "audit_tenant", "audit_platform", "vault_tenant", "vault_platform"];
    private readonly ServiceProvider _services;
    private readonly ConfigurationRoot _configuration;
    private readonly string _mountRoot;

    private SecretStoreTestHost(ServiceProvider services, ConfigurationRoot configuration, PluginLoader loader, AsyncLocalTenantContext tenant,
        SecretStoreDatabase database, EncryptedSecretStore store, SecretResolverFactory resolvers, ConcurrentQueue<string> logs, string mountRoot)
    {
        _services = services; _configuration = configuration; Loader = loader; Tenant = tenant; Database = database; Store = store;
        Resolvers = resolvers; Logs = logs; _mountRoot = mountRoot;
    }

    internal PluginLoader Loader { get; }
    internal AsyncLocalTenantContext Tenant { get; }
    internal SecretStoreDatabase Database { get; }
    internal EncryptedSecretStore Store { get; }
    internal SecretResolverFactory Resolvers { get; }
    internal VaultDirectory DirectoryHandle() => new(() => Owner, Tenant, Store, "vault_tenant", "vault_platform");
    internal ISecretResolver VaultResolver(VaultDirectory vault, string scope, string policy = "vault/model/*", string approved = "vault/model/*", bool privateHost = true)
    {
        var factory = new SecretResolverFactory(new()
        {
            MountRoot = _mountRoot,
            Vault = () => vault,
            PrivateVaultHost = privateHost,
            Policies = [new(Consumer, [new(policy, scope)], [new(approved, scope)])]
        }, new SecretAuditChainObserver(() => Owner));
        return factory.ForHost(Consumer, Tenant);
    }
    internal ConcurrentQueue<string> Logs { get; }
    internal IPluginContext Owner => Loader.GetContext("owner", ScopeKey.Global);
    /// <summary>宿主的日志器，模拟宿主把操作失败的异常照常记进日志。</summary>
    internal ILogger Logger => _services.GetRequiredService<ILoggerFactory>().CreateLogger("Kun.Configuration.Secrets.IntegrationTests.Host");
    internal IAuditService Audit => Owner.Audit();
    internal INativeDataService Data => Owner.NativeData();
    internal ISecretStore Platform => Store.ForHost("kun.host");
    internal ISecretStore ForTenant() => Store.ForHost("kun.host", Tenant);
    internal ISecretResolver Resolver() => Resolvers.ForHost(Consumer, Tenant);
    internal IPluginContext TenantConsumer(string tenant) => Loader.GetContext("consumer-" + tenant[^1..], new ScopeKey("tenant", tenant));
    internal IDisposable In(string tenant) => Tenant.BeginScope(Guid.ParseExact(tenant, "D"));

    internal static async Task<SecretStoreTestHost> Create(SecretStoreDatabase database, ISecretMasterKey masterKey, CancellationToken ct,
        Func<ISecretAccessObserver, ISecretAccessObserver>? observer = null, IReadOnlyList<SecretBinding>? mounted = null)
    {
        await using (var admin = new NpgsqlConnection(database.Admin))
        {
            await admin.OpenAsync(ct);
            await SecretStoreStorage.RegisterMasterKeyAsync(admin, masterKey, ct);
        }
        var logs = new ConcurrentQueue<string>();
        var tenant = new AsyncLocalTenantContext();
        var mountRoot = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "kun-secret-mount-" + Guid.NewGuid().ToString("N"))).FullName;
        PluginLoader? loader = null;
        IPluginContext Owner() => (loader ?? throw new InvalidOperationException("宿主还没建好。")).GetContext("owner", ScopeKey.Global);
        var chain = new SecretAuditChainObserver(Owner);
        var sink = observer?.Invoke(chain) ?? chain;
        var store = new EncryptedSecretStore(Owner, new()
        {
            TenantBinding = "secrets_tenant",
            PlatformBinding = "secrets_platform",
            AllowDevelopmentReferences = true,
            MountedReferences = mounted?.Select(b => b.Reference).ToArray() ?? []
        },
            masterKey, sink);
        var resolverOptions = new SecretResolverOptions
        {
            MountRoot = mountRoot,
            Bindings = mounted ?? [],
            Store = store,
            AllowDevelopmentReferences = true,
            Policies = [new(Consumer, [new("db/*", "tenant"), new("models/*", "platform"), new("app/*", "dev")],
                [new("db/*", "tenant"), new("models/*", "platform"), new("app/*", "dev")])]
        };
        var configuration = new ConfigurationRoot([]);
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(new CapturingLogs(logs)));
        services.AddSingleton<ITenantContext>(tenant);
        services.AddSingleton(ErrorCatalog.CreateDefault());
        services.AddSingleton<ISecretAccessObserver>(sink);
        services.AddKunSecrets(resolverOptions).AddKunConfiguration(configuration);
        var secretGuard = SecretStoreStorage.ExpectedGuard(database.TenantRole, database.PlatformRole);
        NativeDataTable[] secretTables = [new(SecretStoreStorage.Schema, SecretStoreStorage.Table, SecretStoreStorage.GuardPolicy, secretGuard, secretGuard),
            new(SecretStoreStorage.Schema, "operation_receipts", SecretStoreStorage.GuardPolicy, secretGuard, secretGuard),
            new(SecretStoreStorage.Schema, "secret_heads", SecretStoreStorage.GuardPolicy, secretGuard, secretGuard)];
        services.AddKunNativeData(new("secrets_tenant", database.TenantRole, NativeDataAccess.Tenant, _ => ValueTask.FromResult(database.TenantConnection), secretTables));
        services.AddKunNativeData(new("secrets_platform", database.PlatformRole, NativeDataAccess.Platform, _ => ValueTask.FromResult(database.PlatformConnection), secretTables));
        var directoryGuard = VaultStorage.ExpectedGuard(database.CatalogTenantRole, database.CatalogPlatformRole);
        var directoryTables = VaultStorage.Tables.Select(t => new NativeDataTable(VaultStorage.Schema, t, VaultStorage.GuardPolicy, directoryGuard, directoryGuard)).ToArray();
        services.AddKunNativeData(new("vault_tenant", database.CatalogTenantRole, NativeDataAccess.Tenant, _ => ValueTask.FromResult(database.DirectoryConnection(false)), directoryTables));
        services.AddKunNativeData(new("vault_platform", database.CatalogPlatformRole, NativeDataAccess.Platform, _ => ValueTask.FromResult(database.DirectoryConnection(true)), directoryTables));
        var roles = database.Audit.Roles;
        var auditGuard = NativeAuditStorage.ExpectedGuard(roles);
        NativeDataTable[] auditTables = [new(NativeAuditStorage.Schema, "audit_entries", NativeAuditStorage.GuardPolicy, auditGuard, auditGuard),
            new(NativeAuditStorage.Schema, "audit_chain_state", NativeAuditStorage.GuardPolicy, auditGuard, auditGuard)];
        services.AddKunNativeData(new("audit_tenant", roles.TenantLogin, NativeDataAccess.Tenant, _ => ValueTask.FromResult(database.Audit.TenantConnection), auditTables));
        services.AddKunNativeData(new("audit_platform", roles.PlatformLogin!, NativeDataAccess.Platform, _ => ValueTask.FromResult(database.Audit.PlatformConnection), auditTables));
        var provider = services.BuildServiceProvider();
        loader = new PluginLoader(provider, provider.GetRequiredService<ILogger<PluginLoader>>());
        var host = new SecretStoreTestHost(provider, configuration, loader, tenant, database, store,
            (SecretResolverFactory)provider.GetRequiredService<ISecretResolverFactory>(), logs, mountRoot);
        try
        {
            await loader.MountAsync([Define("data", "kun.data.native", new NativeDataComponent(), [NativeDataDefinition.Key], ScopeKey.Global, new { connections = Connections })], ct);
            Ready(loader, "data", ScopeKey.Global);
            await loader.MountAsync([Define("audit", "kun.audit.native", new NativeAuditComponent(), [AuditDefinition.Key, CommandPolicies.AuditKey], ScopeKey.Global,
                new { tenantBinding = "audit_tenant", platformBinding = "audit_platform", tenantRole = roles.TenantLogin, platformRole = roles.PlatformLogin, functionOwner = roles.FunctionOwner })], ct);
            Ready(loader, "audit", ScopeKey.Global);
            await loader.MountAsync([
                Define("owner", "kun.secrets.host", new Empty([]), [], ScopeKey.Global, new { }),
                Define("config", "kun.config", new ConfigurationPlugin(), [ConfigDefinition.Key], ScopeKey.Global, new { }),
                Define("consumer-1", Consumer, new Empty([ConfigDefinition.Key]), [], new ScopeKey("tenant", TenantA), new { }),
                Define("consumer-2", Consumer, new Empty([ConfigDefinition.Key]), [], new ScopeKey("tenant", TenantB), new { })], ct);
            foreach (var (id, scope) in new[] { ("owner", ScopeKey.Global), ("config", ScopeKey.Global), ("consumer-1", new ScopeKey("tenant", TenantA)), ("consumer-2", new ScopeKey("tenant", TenantB)) })
                Ready(loader, id, scope);
            return host;
        }
        catch { await host.DisposeAsync(); throw; }
    }

    internal static FileSecretMasterKey Keys(string directory, string current, params (string Id, byte[] Key)[] keys)
    {
        var files = new Dictionary<string, string>();
        foreach (var (id, key) in keys)
        {
            var path = Path.Combine(directory, id + "-" + Guid.NewGuid().ToString("N") + ".key");
            WriteKey(path, key);
            files[id] = path;
        }
        return new FileSecretMasterKey(current, files);
    }

    /// <summary>主密钥文件的内容：32 字节随机数的 Base64 文本，末尾带换行，跟部署时常见的写法一样。</summary>
    internal static void WriteKey(string path, byte[] key)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(path, options);
        using var writer = new StreamWriter(stream);
        writer.WriteLine(Convert.ToBase64String(key));
    }

    /// <summary>以超级用户执行，模拟拿到整个库的人改写或读取数据。</summary>
    internal Task<int> AdminAsync(string sql, CancellationToken ct) => AdminAsync(Database.Admin, sql, ct);

    internal static async Task<int> AdminAsync(string admin, string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(admin); await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteNonQueryAsync(ct);
    }

    internal Task<List<object?[]>> AdminRowsAsync(string sql, CancellationToken ct) => AdminRowsAsync(Database.Admin, sql, ct);

    internal static async Task<List<object?[]>> AdminRowsAsync(string admin, string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(admin); await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<object?[]>();
        while (await reader.ReadAsync(ct))
        {
            var row = new object?[reader.FieldCount];
            for (var index = 0; index < row.Length; index++) row[index] = reader.IsDBNull(index) ? null : reader.GetValue(index);
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>整张表与整条审计链的原始字节，用来搜明文与主密钥。</summary>
    internal async Task<byte[]> DumpAsync(CancellationToken ct)
    {
        var buffer = new MemoryStream();
        foreach (var sql in new[] { $"SELECT * FROM {SecretStoreStorage.Schema}.{SecretStoreStorage.Table}", $"SELECT * FROM {NativeAuditStorage.Schema}.audit_entries" })
            foreach (var row in await AdminRowsAsync(sql, ct))
                foreach (var value in row)
                {
                    if (value is byte[] bytes) buffer.Write(bytes);
                    else if (value is not null) buffer.Write(System.Text.Encoding.UTF8.GetBytes(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? ""));
                }
        return buffer.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        await Loader.DisposeAsync();
        await _services.DisposeAsync();
        _configuration.Dispose();
        Directory.Delete(_mountRoot, true);
    }

    private static PluginDefinition Define(string id, string pluginId, IKunPlugin plugin, IReadOnlyList<ServiceKey> provides, ScopeKey scope, object config) =>
        new(new PluginEntry(id, pluginId, "1.0.0", scope, 0, JsonSerializer.SerializeToElement(config)), plugin, provides);
    private static void Ready(PluginLoader loader, string id, ScopeKey scope) =>
        Assert.True(loader.GetState(id, scope) == PluginState.Ready, loader.GetFailure(id, scope)?.ToString());

    private sealed class Empty(IReadOnlyList<ServiceKey> inject) : IKunPlugin
    {
        public IReadOnlyList<ServiceKey> Inject => inject;
        public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct) => ValueTask.CompletedTask;
    }

    private sealed class CapturingLogs(ConcurrentQueue<string> entries) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Logger(entries, categoryName);
        public void Dispose() { }
        private sealed class Logger(ConcurrentQueue<string> entries, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Enqueue(category + "|" + logLevel + "|" + eventId.Id + "|" + formatter(state, exception) + "|" + exception);
        }
    }
}

/// <summary>测试宿主自己的日志点：模拟宿主照常把密钥库的对象与失败的异常记进日志。</summary>
internal static partial class HostLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "对照日志 {Marker}")]
    internal static partial void Canary(ILogger logger, string marker);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "密钥库对象 {MasterKey} {Value} {Store}")]
    internal static partial void Objects(ILogger logger, object masterKey, object value, object store);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "密钥操作失败：{Code}")]
    internal static partial void OperationFailed(ILogger logger, string code, Exception exception);
}
