using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kun.Core.MultiTenancy;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Kun.Identity.Abstractions;
using Kun.Identity.Server;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Kun.Platform.Host;

/// <summary>
/// 平台宿主未配置数据库连接时的冷启动首次引导模式与持久化配置加载器：
/// <list type="number">
/// <item>当配置了 <c>Bootstrap:Directory</c> 且尚未配置 <c>ConnectionFiles:App</c>（也未封口 <c>bootstrap.sealed</c>）时，先启动仅开放 <c>/healthz</c>、<c>/readyz</c>、<c>/login</c>、<c>/api/identity/csrf</c>、<c>/api/identity/setup</c> 与 <c>/api/identity/setup/probe</c> 的受限引导监听器。</item>
/// <item>引导提交后，实时核验 PostgreSQL（及可选/必选 Redis），以 <c>0600</c> 权限原子写入连接凭据文件与脱敏的 <c>bootstrap-config.json</c>，执行 EF Core 数据库建表迁移，挂载插件树创建首位超级管理员，并写入 <c>bootstrap.sealed</c> 永久封口。</item>
/// <item>引导完成后自动平滑切换至完整平台宿主；后续重启自动读取 <c>Bootstrap:Directory</c> 下已封口的连接文件。</item>
/// </list>
/// </summary>
internal static class PlatformBootstrapMode
{
    internal const string DirectoryKey = "Bootstrap:Directory";
    internal const string DefaultProfileKey = "Bootstrap:DefaultProfile";
    internal const string ProfilesKey = "Bootstrap:Profiles";
    internal const string SealedFileName = "bootstrap.sealed";
    internal const string ConfigFileName = "bootstrap-config.json";
    internal const string PostgresSecretFileName = "pg.conn";
    internal const string PostgresAuthzSecretFileName = "pg-authz.conn";
    internal const string PostgresAuditSecretFileName = "pg-audit.conn";
    internal const string PostgresMigratorSecretFileName = "pg-migrator.conn";
    internal const string PostgresAdminSecretFileName = "pg-admin.conn";
    internal const string RedisSecretFileName = "redis.conn";
    internal const string StorageSecretFileName = "s3-credentials.json";

    private static readonly JsonSerializerOptions IndentedJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static bool IsSealed(string bootstrapDirectory) =>
        Path.IsPathFullyQualified(bootstrapDirectory) && File.Exists(Path.Combine(bootstrapDirectory, SealedFileName));

    internal static void ApplyPersistedConfiguration(IConfigurationManager configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration[DirectoryKey] is not { Length: > 0 } rawDir || !Path.IsPathFullyQualified(rawDir))
            return;

        var dir = Path.GetFullPath(rawDir);
        if (!File.Exists(Path.Combine(dir, SealedFileName)))
            return;

        var overrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var pgFile = Path.Combine(dir, PostgresSecretFileName);
        if (File.Exists(pgFile))
        {
            var pgAuthz = Path.Combine(dir, PostgresAuthzSecretFileName);
            var pgAudit = Path.Combine(dir, PostgresAuditSecretFileName);
            var pgMigrator = Path.Combine(dir, PostgresMigratorSecretFileName);
            var pgAdmin = Path.Combine(dir, PostgresAdminSecretFileName);

            if (IsUnsetOrMissingFile(configuration["ConnectionFiles:App"]))
                overrides["ConnectionFiles:App"] = pgFile;
            if (IsUnsetOrMissingFile(configuration["ConnectionFiles:PlatformAuthz"]))
                overrides["ConnectionFiles:PlatformAuthz"] = File.Exists(pgAuthz) ? pgAuthz : pgFile;
            if (IsUnsetOrMissingFile(configuration["ConnectionFiles:PlatformAudit"]))
                overrides["ConnectionFiles:PlatformAudit"] = File.Exists(pgAudit) ? pgAudit : pgFile;
            if (IsUnsetOrMissingFile(configuration["ConnectionFiles:Migrations"]))
                overrides["ConnectionFiles:Migrations"] = File.Exists(pgMigrator) ? pgMigrator : pgFile;
            if (File.Exists(pgAdmin))
            {
                if (IsUnsetOrMissingFile(configuration["ConnectionFiles:MigrationAdmin"]))
                    overrides["ConnectionFiles:MigrationAdmin"] = pgAdmin;
                if (string.IsNullOrEmpty(configuration["Migrations:AppRole"]))
                    overrides["Migrations:AppRole"] = "kun_app";
                if (string.IsNullOrEmpty(configuration["Migrations:AuditWriterRole"]))
                    overrides["Migrations:AuditWriterRole"] = "kun_audit_writer";
            }
        }

        var redisFile = Path.Combine(dir, RedisSecretFileName);
        if (File.Exists(redisFile) && IsUnsetOrMissingFile(configuration["ConnectionFiles:Redis"]))
            overrides["ConnectionFiles:Redis"] = redisFile;

        var configFile = Path.Combine(dir, ConfigFileName);
        if (File.Exists(configFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(configFile));
                if (doc.RootElement.TryGetProperty("cluster", out var cluster) &&
                    cluster.ValueKind == JsonValueKind.Object &&
                    !configuration.GetSection("Identity:TrustedProxyNetworks").GetChildren().Any() &&
                    cluster.TryGetProperty("trustedProxyCidrs", out var cidrs) &&
                    cidrs.ValueKind == JsonValueKind.Array)
                {
                    var index = 0;
                    foreach (var item in cidrs.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } cidr)
                            overrides[$"Identity:TrustedProxyNetworks:{index++}"] = cidr;
                    }
                }
            }
            catch (JsonException)
            {
                // 元数据摘要损坏时不覆盖显式宿主配置，连接文件本身保持有效。
            }
        }

        if (overrides.Count > 0)
            configuration.AddInMemoryCollection(overrides);
    }

    internal static bool ShouldEnterColdStart(IConfiguration configuration, IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(args);
        if (args.Contains("--migrate-only", StringComparer.Ordinal) ||
            PlatformOperatorBootstrap.IsRequested(args) ||
            PlatformSystemRevisions.IsRequested(args))
        {
            return false;
        }
        if (configuration[DirectoryKey] is not { Length: > 0 } rawDir || !Path.IsPathFullyQualified(rawDir))
            return false;
        var dir = Path.GetFullPath(rawDir);
        if (File.Exists(Path.Combine(dir, SealedFileName)))
            return false;
        return IsUnsetOrMissingFile(configuration["ConnectionFiles:App"]);
    }

    private static bool IsUnsetOrMissingFile(string? configuredPath) =>
        string.IsNullOrWhiteSpace(configuredPath) || !File.Exists(configuredPath);

    internal static async Task<bool> RunColdStartSetupAsync(
        string[] args,
        Action<PlatformHostComposition>? extend,
        Action<WebApplicationBuilder>? configure,
        CancellationToken cancellationToken = default)
    {
        var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var coldApp = BuildColdStartHost(args, extend, configure, onCompleted: () => completed.TrySetResult(true));
        coldApp.Lifetime.ApplicationStarted.Register(() =>
        {
            _ = completed.Task.ContinueWith(_ =>
            {
                try { coldApp.Lifetime.StopApplication(); }
                catch (ObjectDisposedException) { }
            }, TaskScheduler.Default);
        });
        await coldApp.RunAsync(cancellationToken).ConfigureAwait(false);
        return completed.Task.IsCompletedSuccessfully && completed.Task.Result;
    }

    internal static WebApplication BuildColdStartHost(
        string[] args,
        Action<PlatformHostComposition>? extend = null,
        Action<WebApplicationBuilder>? configure = null,
        Action? onCompleted = null)
    {
        var builder = PlatformHost.CreateBuilder(args);
        configure?.Invoke(builder);

        // 冷启动阶段不挂载完整 PlatformRuntime 与数据库身份管线，移除 configure 中由 PlatformIdentity.Configure 预先挂入的正式运行期服务。
        builder.Services.RemoveAll<IIdentityFirstRun>();
        for (var i = builder.Services.Count - 1; i >= 0; i--)
        {
            var descriptor = builder.Services[i];
            if (descriptor.ServiceType == typeof(IStartupFilter) &&
                descriptor.ImplementationInstance?.GetType().Name == "IdentityBranch")
            {
                builder.Services.RemoveAt(i);
            }
        }

        var rawDir = builder.Configuration[DirectoryKey];
        if (string.IsNullOrWhiteSpace(rawDir) || !Path.IsPathFullyQualified(rawDir))
            throw new InvalidOperationException("冷启动引导模式要求配置绝对路径 Bootstrap:Directory。");
        var bootstrapDir = Path.GetFullPath(rawDir);
        Directory.CreateDirectory(bootstrapDir);

        var supportedProfiles = ReadSupportedProfiles(builder.Configuration);
        var defaultProfile = builder.Configuration[DefaultProfileKey] is { Length: > 0 } preferred && supportedProfiles.Contains(preferred, StringComparer.Ordinal)
            ? preferred
            : supportedProfiles[0];

        var protection = builder.Services.AddDataProtection().SetApplicationName(LegacyNamingMigration.ApplicationName);
        var keysDir = builder.Configuration["Identity:DataProtectionKeysDirectory"] is { Length: > 0 } configuredKeys
            ? Path.GetFullPath(configuredKeys)
            : Path.Combine(bootstrapDir, "dpkeys");
        Directory.CreateDirectory(keysDir);
        protection.PersistKeysToFileSystem(new DirectoryInfo(keysDir));

        builder.Services.AddAntiforgery();
        builder.Services.AddKunErrors();
        builder.Services.AddHttpClient();

        var coordinator = new ColdStartBootstrapCoordinator(
            bootstrapDir,
            defaultProfile,
            supportedProfiles,
            builder.Configuration,
            args,
            extend,
            configure,
            onCompleted);
        builder.Services.AddSingleton<IIdentityBootstrapCoordinator>(coordinator);

        var forwarded = PlatformIdentity.ProxyHeaders(builder.Configuration);
        var pagesRoot = builder.Configuration["Identity:PagesRoot"] is { Length: > 0 } rawPages &&
            File.Exists(Path.Combine(Path.GetFullPath(rawPages), "index.html"))
                ? Path.GetFullPath(rawPages)
                : null;

        var app = builder.Build();
        if (forwarded is not null) app.UseForwardedHeaders(forwarded);
        app.UseKunErrors();
        app.Use(async (http, next) =>
        {
            if (http.Request.Path.StartsWithSegments("/api/identity"))
            {
                http.Response.Headers.CacheControl = "no-store";
                http.Response.Headers.Pragma = "no-cache";
                http.Response.Headers.XContentTypeOptions = "nosniff";
                http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; form-action 'self'; frame-ancestors 'none'";
                http.Response.Headers["Referrer-Policy"] = "no-referrer";
            }
            await next(http).ConfigureAwait(false);
        });
        if (pagesRoot is not null)
            app.UseKunIdentityPages(pagesRoot);

        app.MapGet("/healthz", () => Results.Text("ok")).AllowAnonymous().ExcludeFromDescription();
        app.MapGet("/readyz", () => coordinator.IsCompleted
            ? Results.Text("ready")
            : Results.Text("bootstrap_pending", statusCode: StatusCodes.Status503ServiceUnavailable))
            .AllowAnonymous()
            .ExcludeFromDescription();
        app.MapKunIdentityBootstrap();
        return app;
    }

    internal static void WritePrivateFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options))
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                stream.Write(bytes);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static string[] ReadSupportedProfiles(ConfigurationManager configuration)
    {
        var configured = configuration.GetSection(ProfilesKey).GetChildren()
            .Select(item => item.Value)
            .Where(val => val is "standalone" or "cluster")
            .Cast<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (configured.Length > 0) return configured;
        if (configuration[ProfilesKey] is { Length: > 0 } csv)
        {
            var split = csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(val => val is "standalone" or "cluster")
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (split.Length > 0) return split;
        }
        return ["standalone", "cluster"];
    }

    private static async Task<Dictionary<string, string?>> ProvisionPostgresConnectionFilesAsync(
        string bootstrapDir,
        IdentityBootstrapPostgres postgres,
        IConfiguration hostConfig,
        CancellationToken ct)
    {
        var suppliedConn = IdentitySetupProber.BuildPostgresConnectionString(postgres);
        var pgConnPath = Path.Combine(bootstrapDir, PostgresSecretFileName);
        var pgAuthzPath = Path.Combine(bootstrapDir, PostgresAuthzSecretFileName);
        var pgAuditPath = Path.Combine(bootstrapDir, PostgresAuditSecretFileName);
        var pgMigratorPath = Path.Combine(bootstrapDir, PostgresMigratorSecretFileName);
        var pgAdminPath = Path.Combine(bootstrapDir, PostgresAdminSecretFileName);

        bool isPrivileged;
        string currentDb;
        await using (var connection = new NpgsqlConnection(suppliedConn))
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var checkCmd = new NpgsqlCommand(
                "SELECT (rolsuper OR rolbypassrls), current_database() FROM pg_catalog.pg_roles WHERE rolname = current_user;",
                connection);
            await using var reader = await checkCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            isPrivileged = await reader.ReadAsync(ct).ConfigureAwait(false) && reader.GetBoolean(0);
            currentDb = isPrivileged ? reader.GetString(1) : postgres.Database;
        }

        if (!isPrivileged)
        {
            WritePrivateFile(pgConnPath, suppliedConn);
            foreach (var stale in new[] { pgAuthzPath, pgAuditPath, pgMigratorPath, pgAdminPath })
            {
                if (File.Exists(stale)) File.Delete(stale);
            }
            return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["ConnectionFiles:App"] = pgConnPath,
                ["ConnectionFiles:PlatformAuthz"] = pgConnPath,
                ["ConnectionFiles:PlatformAudit"] = pgConnPath,
                ["ConnectionFiles:Migrations"] = pgConnPath
            };
        }

        var appRole = ValidRoleOrDefault(hostConfig["Migrations:AppRole"], "kun_app");
        var migratorRole = "kun_migrator";
        var authzRole = "kun_platform_authz";
        var auditRole = "kun_platform_audit";
        var auditWriterRole = ValidRoleOrDefault(hostConfig["Migrations:AuditWriterRole"], "kun_audit_writer");

        var appPwd = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var migratorPwd = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var authzPwd = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var auditPwd = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

        var sql = new StringBuilder();
        AppendEnsureLoginRole(sql, appRole, appPwd);
        AppendEnsureLoginRole(sql, migratorRole, migratorPwd);
        AppendEnsureLoginRole(sql, authzRole, authzPwd);
        AppendEnsureLoginRole(sql, auditRole, auditPwd);
        AppendEnsureNoLoginRole(sql, auditWriterRole);

        var connectRoles = new List<string> { QuoteIdent(appRole), QuoteIdent(authzRole), QuoteIdent(auditRole) };
        if (hostConfig.GetSection("Migrations:GatewayAudit").Exists())
        {
            var gwTenant = ValidRoleOrDefault(hostConfig["Migrations:GatewayAudit:TenantRole"], "kun_gateway_audit_tenant");
            var gwPlatform = ValidRoleOrDefault(hostConfig["Migrations:GatewayAudit:PlatformRole"], "kun_gateway_audit_platform");
            var gwWriter = ValidRoleOrDefault(hostConfig["Migrations:GatewayAudit:FunctionOwner"], "kun_gateway_audit_writer");
            AppendEnsureLoginRole(sql, gwTenant, Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));
            AppendEnsureLoginRole(sql, gwPlatform, Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));
            AppendEnsureNoLoginRole(sql, gwWriter);
            connectRoles.Add(QuoteIdent(gwTenant));
            connectRoles.Add(QuoteIdent(gwPlatform));
        }

        var quotedDb = QuoteIdent(currentDb);
        sql.Append("GRANT CONNECT ON DATABASE ").Append(quotedDb).Append(" TO ").Append(string.Join(", ", connectRoles)).AppendLine(";");
        sql.Append("GRANT CONNECT, CREATE ON DATABASE ").Append(quotedDb).Append(" TO ").Append(QuoteIdent(migratorRole)).AppendLine(";");

        await using (var adminConn = new NpgsqlConnection(suppliedConn))
        {
            await adminConn.OpenAsync(ct).ConfigureAwait(false);
            await using var provisionCmd = new NpgsqlCommand(sql.ToString(), adminConn);
            await provisionCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        string BuildRoleConn(string role, string pwd) =>
            new NpgsqlConnectionStringBuilder(suppliedConn) { Username = role, Password = pwd }.ConnectionString;

        WritePrivateFile(pgConnPath, BuildRoleConn(appRole, appPwd));
        WritePrivateFile(pgAuthzPath, BuildRoleConn(authzRole, authzPwd));
        WritePrivateFile(pgAuditPath, BuildRoleConn(auditRole, auditPwd));
        WritePrivateFile(pgMigratorPath, BuildRoleConn(migratorRole, migratorPwd));
        WritePrivateFile(pgAdminPath, suppliedConn);

        return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["ConnectionFiles:App"] = pgConnPath,
            ["ConnectionFiles:PlatformAuthz"] = pgAuthzPath,
            ["ConnectionFiles:PlatformAudit"] = pgAuditPath,
            ["ConnectionFiles:Migrations"] = pgMigratorPath,
            ["ConnectionFiles:MigrationAdmin"] = pgAdminPath,
            ["Migrations:AppRole"] = appRole,
            ["Migrations:AuditWriterRole"] = auditWriterRole
        };

        static void AppendEnsureLoginRole(StringBuilder sb, string role, string hexPassword)
        {
            const string Restricted = "LOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION";
            var quoted = QuoteIdent(role);
            sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $$"""
                DO $bootstrap$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = '{{role}}') THEN
                        CREATE ROLE {{quoted}} {{Restricted}} PASSWORD '{{hexPassword}}';
                    ELSE
                        ALTER ROLE {{quoted}} WITH {{Restricted}} PASSWORD '{{hexPassword}}';
                    END IF;
                END
                $bootstrap$;
                """);
        }

        static void AppendEnsureNoLoginRole(StringBuilder sb, string role)
        {
            const string Restricted = "NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION";
            var quoted = QuoteIdent(role);
            sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $$"""
                DO $bootstrap$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = '{{role}}') THEN
                        CREATE ROLE {{quoted}} {{Restricted}};
                    END IF;
                END
                $bootstrap$;
                """);
        }

        static string ValidRoleOrDefault(string? candidate, string fallback) =>
            candidate is { Length: > 0 and <= 63 } &&
            candidate[0] is >= 'a' and <= 'z' &&
            candidate.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_')
                ? candidate
                : fallback;

        static string QuoteIdent(string identifier) =>
            "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private sealed class ColdStartBootstrapCoordinator(
        string bootstrapDir,
        string defaultProfile,
        IReadOnlyList<string> supportedProfiles,
        IConfiguration hostConfiguration,
        string[] hostArgs,
        Action<PlatformHostComposition>? extend,
        Action<WebApplicationBuilder>? configure,
        Action? onCompleted) : IIdentityBootstrapCoordinator, IDisposable
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private volatile bool _completed = File.Exists(Path.Combine(bootstrapDir, SealedFileName));

        public void Dispose() => _gate.Dispose();

        private FileStream AcquireDeployment()
        {
            try { return new FileStream(Path.Combine(bootstrapDir, ".install.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { throw new ErrorException(new Error(PlatformErrors.Conflict)); }
        }

        public bool IsCompleted => _completed || File.Exists(Path.Combine(bootstrapDir, SealedFileName));
        public bool IsDatabaseConfigured => IsCompleted;
        public string DefaultProfile => defaultProfile;
        public IReadOnlyList<string> SupportedProfiles => supportedProfiles;

        public async Task<bool> BootstrapAsync(
            IdentityBootstrapPayload? bootstrap,
            string username,
            AuthenticationProof password,
            CancellationToken cancellationToken)
        {
            if (bootstrap?.Postgres is null)
                throw new ErrorException(new Error(PlatformErrors.InputInvalid) { Pointer = "#/bootstrap/postgres" });
            if (_completed)
                return false;

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // 同一部署的多个安装进程共享私有卷。串行覆盖探测、角色凭据写入、迁移和封口。
                using var deployment = AcquireDeployment();
                if (_completed || File.Exists(Path.Combine(bootstrapDir, SealedFileName)))
                {
                    _completed = true;
                    return false;
                }

                var pgProbe = await IdentitySetupProber.ProbeAsync(
                    new IdentitySetupProbeInput("postgres", Postgres: bootstrap.Postgres),
                    cancellationToken).ConfigureAwait(false);
                if (pgProbe is not { Ok: true })
                    throw new ErrorException(new Error(PlatformErrors.Unavailable));

                if (bootstrap.Redis is { Enabled: true } redis)
                {
                    var redisProbe = await IdentitySetupProber.ProbeAsync(
                        new IdentitySetupProbeInput("redis", Redis: redis),
                        cancellationToken).ConfigureAwait(false);
                    if (redisProbe is not { Ok: true })
                        throw new ErrorException(new Error(PlatformErrors.Unavailable));
                }

                var redisConnPath = Path.Combine(bootstrapDir, RedisSecretFileName);
                var storageSecretPath = Path.Combine(bootstrapDir, StorageSecretFileName);
                var configJsonPath = Path.Combine(bootstrapDir, ConfigFileName);

                var pgInjected = await ProvisionPostgresConnectionFilesAsync(
                    bootstrapDir,
                    bootstrap.Postgres,
                    hostConfiguration,
                    cancellationToken).ConfigureAwait(false);
                if (bootstrap.Redis is { Enabled: true } enabledRedis)
                    WritePrivateFile(redisConnPath, IdentitySetupProber.BuildRedisConnectionString(enabledRedis));
                else if (File.Exists(redisConnPath))
                    File.Delete(redisConnPath);

                if (bootstrap.Storage is { } storage)
                {
                    WritePrivateFile(storageSecretPath, JsonSerializer.Serialize(new
                    {
                        storage.Provider,
                        storage.AccessKeyId,
                        storage.SecretAccessKey
                    }, IndentedJson));
                }

                WritePrivateFile(configJsonPath, JsonSerializer.Serialize(new
                {
                    profile = bootstrap.Profile,
                    initializedAt = DateTimeOffset.UtcNow,
                    postgres = new
                    {
                        bootstrap.Postgres.Host,
                        bootstrap.Postgres.Port,
                        bootstrap.Postgres.Database,
                        bootstrap.Postgres.Username,
                        bootstrap.Postgres.SslMode
                    },
                    redis = bootstrap.Redis is null
                        ? null
                        : new
                        {
                            bootstrap.Redis.Enabled,
                            bootstrap.Redis.Host,
                            bootstrap.Redis.Port,
                            bootstrap.Redis.Database,
                            bootstrap.Redis.UseTls
                        },
                    storage = bootstrap.Storage is null
                        ? null
                        : new
                        {
                            bootstrap.Storage.Provider,
                            bootstrap.Storage.EndpointUrl,
                            bootstrap.Storage.Region,
                            bootstrap.Storage.Bucket,
                            bootstrap.Storage.ForcePathStyle
                        },
                    site = bootstrap.Site,
                    cluster = bootstrap.Cluster
                }, IndentedJson));

                void ApplyBootstrapFiles(WebApplicationBuilder targetBuilder)
                {
                    configure?.Invoke(targetBuilder);
                    var injected = new Dictionary<string, string?>(pgInjected, StringComparer.OrdinalIgnoreCase)
                    {
                        [DirectoryKey] = bootstrapDir
                    };
                    if (bootstrap.Redis is { Enabled: true })
                        injected["ConnectionFiles:Redis"] = redisConnPath;
                    targetBuilder.Configuration.AddInMemoryCollection(injected);
                }

                await using (var migrateApp = PlatformHost.Build(["--migrate-only", .. hostArgs], extend, ApplyBootstrapFiles))
                {
                    await PlatformMigrations.RunAsync(migrateApp, cancellationToken).ConfigureAwait(false);
                }

                await using (var seedApp = PlatformHost.Build(hostArgs, extend, ApplyBootstrapFiles))
                {
                    var runtime = seedApp.Services.GetRequiredService<PlatformRuntime>();
                    try
                    {
                        await runtime.StartAsync(cancellationToken).ConfigureAwait(false);
                        using var neutral = seedApp.Services.GetRequiredService<ITenantContext>().BeginScope(null);
                        var firstRun = new PlatformFirstRun(seedApp.Services, runtime);
                        var created = await firstRun.InitializeAsync(
                            token => IdentityBootstrapEndpoints.PrepareFirstOperatorAsync(seedApp.Services, username, password, token),
                            cancellationToken).ConfigureAwait(false);
                        // 数据库先提交、私有卷后封口。仅原安装者可用同一凭据收尾，不给任何人二次授予。
                        if (!created)
                            await IdentityBootstrapEndpoints.ConfirmFirstOperatorAsync(seedApp.Services, username, password, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        await runtime.DisposeAsync().ConfigureAwait(false);
                    }
                }

                WritePrivateFile(Path.Combine(bootstrapDir, SealedFileName), DateTimeOffset.UtcNow.ToString("O"));
                _completed = true;
                onCompleted?.Invoke();
                return true;
            }
            finally
            {
                _gate.Release();
            }
        }
    }
}
