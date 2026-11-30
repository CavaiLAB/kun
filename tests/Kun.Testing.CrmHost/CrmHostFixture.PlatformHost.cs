using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kun.Audit;
using Kun.Authorization.Rbac;
using Kun.Authorization.Rbac.Abstractions;
using Kun.Capabilities;
using Kun.Core.MultiTenancy;
using Kun.Data;
using Kun.EntityFrameworkCore;
using Kun.Gateway;
using Kun.Lifecycle;
using Kun.Platform.Host;
using Kun.Plugin.Sdk;
using Kun.Registry;
using Kun.Runtime;
using Kun.Tenancy;
using Kun.Testing.Containers;
using Kun.Testing.Gateway;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    // 同一载荷的不签名形式（alg none，签名段为空）。
    private protected static string Unsigned(string token)
    {
        var payload = Encoding.UTF8.GetString(Base64UrlEncoder.DecodeBytes(token.Split('.')[1]));
        return new JsonWebTokenHandler().CreateToken(payload);
    }

    // 保留头与签名、只改载荷里的一个字段。
    private protected static string Tampered(string token, string name, string value)
    {
        var parts = token.Split('.');
        var payload = JsonNode.Parse(Base64UrlEncoder.DecodeBytes(parts[1]))!; payload[name] = value;
        return parts[0] + "." + Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(payload.ToJsonString())) + "." + parts[2];
    }

    private static readonly string[] PlatformSurfaceRoutes = ["/api/capabilities/{**rest}", "/api/authz/{**rest}"];

    // 网关宿主交付的路由表与簇（hosts/Kun.Gateway.Host/appsettings.json），簇地址换成本宿主的回环地址。
    private protected static (GatewayRoute[] Routes, GatewayCluster[] Clusters) ProductionRoutes(Uri platform)
    {
        var configuration = new ConfigurationBuilder().AddJsonFile(Path.Combine(RepositoryRoot(), "hosts/Kun.Gateway.Host/appsettings.json"), optional: false, reloadOnChange: false).Build();
        var routes = configuration.GetSection("Gateway:Routes").GetChildren().Select(item => new GatewayRoute(item["Id"] ?? "", item["Path"] ?? "", item["Cluster"] ?? "")
        { RateLimiterPolicy = item["RateLimiterPolicy"] ?? "" }).ToArray();
        var clusters = configuration.GetSection("Gateway:Clusters").GetChildren().ToArray();
        Assert.Equal([PlatformHostSettings.OperationsAudience, PlatformHostSettings.PlatformAudience], clusters.Select(cluster => cluster["Id"]!).Order(StringComparer.Ordinal));
        Assert.Single(clusters.Select(cluster => cluster["Address"]).Distinct(StringComparer.Ordinal));
        Assert.Equal(PlatformHostSettings.OperationsAudience, routes.Single(route => route.Path == "/api/tenancy/{**rest}").Cluster);
        foreach (var path in PlatformSurfaceRoutes) Assert.Equal(PlatformHostSettings.PlatformAudience, routes.Single(route => route.Path == path).Cluster);
        return (routes, [.. clusters.Select(cluster => new GatewayCluster(cluster["Id"]!, platform.AbsoluteUri))]);
    }

    // 网关签 S2S 的那把钥（与它公开的 JWKS 同一 kid），用来照网关形状直调本宿主。
    private protected static async Task<RsaSecurityKey> GatewaySigningKey(GatewayTestHost gateway, RsaSecurityKey signing)
    {
        using var client = new HttpClient();
        var keys = JsonNode.Parse(await client.GetStringAsync(new Uri(gateway.HttpAddress, ".well-known/jwks.json"), Ct))!["keys"]!.AsArray();
        return new RsaSecurityKey(signing.Rsa) { KeyId = (string)Assert.Single(keys)!["kid"]! };
    }

    // 本宿主插件树里某租户的审计链（全部记录与决策日志）与参考应用的 Outbox 事件信封；顺带核对客户行数与整条链的哈希。
    private protected static async Task<(AuditRecord[] Records, (string Actor, string Result, string EntryPoint, string Target, string Reason)[] Decisions, JsonElement[] Events)> PlatformTrail(
        PlatformHostRun platform, string tenantId, int customers)
    {
        using (platform.Services.GetRequiredService<ITenantContext>().BeginScope(Guid.ParseExact(tenantId, "D")))
        {
            List<string> events;
            await using (var session = await platform.Services.GetRequiredService<IDataService>().OpenAsync<CrmDbContext>(Ct))
            {
                Assert.Equal(customers, await session.Context.Customers.CountAsync(Ct));
                events = await session.Context.OutboxMessages.Where(row => row.TenantId == tenantId).Select(row => row.Payload).ToListAsync(Ct);
            }
            var trail = platform.Runtime.Global("audit").Scoped(new ScopeKey("tenant", tenantId)).Audit();
            var records = (await ReadTenantChain(trail)).Select(entry => entry.Record).ToArray();
            Assert.True((await trail.VerifyAsync(Ct)).Valid);
            return (records, [.. records.Where(record => record.CapabilityId == AuthzEnforcement.DecisionCapabilityId).Select(record => (record.ActorId, record.Result,
                record.Payload.GetProperty("entryPoint").GetString()!, record.Payload.GetProperty("target").GetString()!, record.Payload.GetProperty("reason").GetString()!))],
                [.. events.Select(text => JsonSerializer.Deserialize<JsonElement>(text))]);
        }
    }

    // 起生产平台宿主：受限登录（应用登录、平台授权与平台审计登录、审计函数属主、迁移属主）各建一个，连接串写成 0600 的 Secret 文件；
    // 环境 overlay 给两个平台登录的角色名、events 不接 broker（Outbox 用 skip-locked 领取）；参考应用以 module 应用的组件文件夹与扩展 overlay 加进全局 scope。
    // Registry、Capabilities 和 Lifecycle 经宿主的 IDataMigrator 以迁移属主执行（与 --migrate-only 同一入口），之后才授权、启动。
    // extend 在参考应用之后再加扩展登记（用例自己的扩展端点等）。
    private protected async Task<PlatformHostRun> StartPlatformHost(RunningApp business, Uri jwks, LoopbackPort.Reservation? port = null, ConcurrentQueue<string>? seen = null,
        Action<PlatformHostComposition>? extend = null)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        string app = "qian_plat_app_" + suffix, writer = "qian_plat_fn_" + suffix, authz = "qian_plat_az_" + suffix, audit = "qian_plat_au_" + suffix, migrator = "qian_plat_mig_" + suffix;
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        const string Restricted = "NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION";
        await Admin($"""
            CREATE ROLE "{app}" LOGIN {Restricted} PASSWORD '{password}';
            CREATE ROLE "{authz}" LOGIN {Restricted} PASSWORD '{password}';
            CREATE ROLE "{audit}" LOGIN {Restricted} PASSWORD '{password}';
            CREATE ROLE "{migrator}" LOGIN {Restricted} PASSWORD '{password}';
            CREATE ROLE "{writer}" NOLOGIN {Restricted};
            GRANT CONNECT, CREATE ON DATABASE {PostgresFixture.DatabaseName} TO "{migrator}";
            """);
        var connections = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["App"] = Login(app),
            ["PlatformAuthz"] = Login(authz),
            ["PlatformAudit"] = Login(audit),
            ["Migrations"] = Login(migrator)
        };
        var directory = Directory.CreateTempSubdirectory("qian-platform-host-");
        try
        {
            var settings = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Root"] = RepositoryRoot(),
                ["S2S:Issuer"] = ShellGatewayIssuer,
                ["S2S:JwksUri"] = jwks.AbsoluteUri,
                ["S2S:AllowHttpJwks"] = "true",
                ["Secrets:MountRoot"] = directory.FullName
            };
            foreach (var (name, connection) in connections)
            {
                var file = Path.Combine(directory.FullName, name.ToLowerInvariant() + "-connection");
                await GatewayTestHost.WritePrivate(file, connection);
                settings["ConnectionFiles:" + name] = file;
            }
            var environment = Path.Combine(directory.FullName, "environment.yml");
            await File.WriteAllTextAsync(environment, JsonSerializer.Serialize(new object[]
            {
                new { id = "authz", config = new { advancedMode = false, platformRole = authz } },
                new { id = "audit", config = new { chain = new { store = "pg", platformRole = audit } } },
                new { id = "events", config = new { } }
            }), Ct);
            var components = Path.Combine(directory.FullName, "components");
            CrmComponent(Path.Combine(components, "crm"));
            var modules = Path.Combine(directory.FullName, "modules.yml");
            await File.WriteAllTextAsync(modules, """[{"id":"crm","plugin":"qian.sample.crm","config":{}}]""", Ct);
            var host = PlatformHost.Build(["--patch", environment], composition =>
            {
                composition
                    .AddComponentDirectory(components).AddPatch(modules)
                    .AddComponent(new PlatformComponent("qian.sample.crm", "Kun.Sample.Crm.CrmPlugin, Kun.Sample.Crm", _ => new CrmPlugin(),
                        services => services.AddAppData<CrmDbContext>(CrmDbContext.Schema)))
                    .AddEvents(registrar => registrar.RegisterCrmEvents())
                    .AddMediator(mediator => mediator
                        .AddKunCapability<CreateCustomerCommand, CustomerItem, CreateCustomerHandler, CrmDbContext>(Crm)
                        .AddKunCapability<ListCustomersQuery, CustomerPage, ListCustomersHandler, CrmDbContext>(Crm)
                        .AddKunCapability<GetCustomerQuery, CustomerItem, GetCustomerHandler, CrmDbContext>(Crm)
                        .AddKunCapability<PurgeCustomersCommand, CustomerPurgeResult, PurgeCustomersHandler, CrmDbContext>(Crm))
                    .AddLifecycleHooks((id, _) => id == "qian.sample.crm" ? new CrmPlugin() : null);
                extend?.Invoke(composition);
            }, builder =>
            {
                builder.WebHost.UseUrls(port is null ? "http://127.0.0.1:0" : $"http://127.0.0.1:{port.Port}"); builder.Logging.ClearProviders();
                if (seen is not null) builder.Services.AddSingleton<IStartupFilter>(new RequestLog(seen));
                builder.Configuration.AddInMemoryCollection(settings);
            });
            try
            {
                await Admin("DROP SCHEMA IF EXISTS plugin_qian_registry CASCADE; DROP SCHEMA IF EXISTS plugin_qian_capabilities CASCADE; DROP SCHEMA IF EXISTS plugin_qian_lifecycle CASCADE;");
                // 业务夹具已迁移三个共享 schema。此宿主的独立迁移登录只需读取它们的历史。
                foreach (var schema in new[] { TenancyDbContext.Schema, AuthzDbContext.Schema, AuditDbContext.Schema })
                    await Admin($"GRANT USAGE ON SCHEMA {schema} TO {migrator}; GRANT SELECT ON {schema}.\"__EFMigrationsHistory\" TO {migrator};");
                var reports = await host.Services.GetRequiredService<IDataMigrator>().MigrateAsync(Ct);
                foreach (var context in new[] { typeof(RegistryDbContext), typeof(CapabilitiesDbContext), typeof(LifecycleDbContext) })
                    Assert.NotEmpty(Assert.Single(reports, report => report.ContextType == context).Applied);
                const string Schemas = "plugin_qian_tenancy, plugin_qian_authz, plugin_qian_audit, plugin_qian_registry, plugin_qian_capabilities, plugin_qian_lifecycle, plugin_qian_sample_crm";
                await Admin($"GRANT USAGE ON SCHEMA {Schemas} TO \"{app}\"; GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA {Schemas} TO \"{app}\";");
                await Admin("BEGIN;" + AuditTransactionAccess.CreateMigrationSql(writer, app) + AuthzPlatformAccess.CreateMigrationSql(authz) +
                    AuditPlatformAccess.CreateMigrationSql(audit, writer, app) + "COMMIT;");
                port?.Dispose();
                await host.StartAsync(Ct);
                return new PlatformHostRun(host, directory, [.. connections.Values], app, authz, audit);
            }
            catch { await host.DisposeAsync(); throw; }
        }
        catch
        {
            ClearPools(connections.Values); directory.Delete(true);
            throw;
        }

        string Login(string role) => new NpgsqlConnectionStringBuilder(Postgres.AppConnectionString) { Username = role, Password = password }.ConnectionString;
        static IPluginContext Crm(IServiceProvider services) => services.GetRequiredService<PlatformRuntime>().Tenant("crm");
    }

    private static void ClearPools(IEnumerable<string> connections)
    {
        foreach (var connection in connections) { using var pool = new NpgsqlConnection(connection); NpgsqlConnection.ClearPool(pool); }
    }

    private static readonly string[] CrmComponentFiles = ["metadata/permissions.json", "metadata/roles.json", "schemas/config.schema.json"];

    // 参考应用的 module 组件文件夹：清单、metadata、工具与配置 Schema 取自 samples/Kun.Sample.Crm（代码派生的那份），
    // UI 清单取自远程模块 samples/qian-sample-crm-ui（与外壳联调环境托管的同一份），清单加上 surfaces.ui。
    private static void CrmComponent(string folder)
    {
        var source = Path.GetFullPath("samples/Kun.Sample.Crm", RepositoryRoot());
        var files = CrmComponentFiles
            .Concat(Directory.EnumerateFiles(Path.Combine(source, "tools"), "*.json").Select(file => "tools/" + Path.GetFileName(file)));
        foreach (var relative in files) Copy(Path.Combine(source, relative), relative);
        Copy(Path.Combine(RepositoryRoot(), "samples", "qian-sample-crm-ui", "ui", "manifest.json"), "ui/manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(source, ".qian-plugin", "plugin.json")))!;
        manifest["surfaces"]!["ui"] = "./ui/manifest.json";
        Directory.CreateDirectory(Path.Combine(folder, ".qian-plugin"));
        File.WriteAllText(Path.Combine(folder, ".qian-plugin", "plugin.json"), manifest.ToJsonString());

        void Copy(string from, string relative)
        {
            var target = Path.Combine(folder, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.Copy(from, target);
        }
    }

    private protected sealed class PlatformHostRun(WebApplication app, DirectoryInfo directory, IReadOnlyList<string> connections, string appRole, string authzRole, string auditRole)
        : IAsyncDisposable
    {
        internal IServiceProvider Services => app.Services;
        internal PlatformRuntime Runtime => app.Services.GetRequiredService<PlatformRuntime>();
        internal Uri Address => new(app.Urls.Single());
        internal string AppRole => appRole;
        internal string AuthzRole => authzRole;
        internal string AuditRole => auditRole;

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync(Ct); await app.DisposeAsync();
            ClearPools(connections); directory.Delete(true);
        }
    }
}
