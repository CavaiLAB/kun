using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Kun.Audit;
using Kun.Authorization.AspNetCore;
using Kun.Authorization.Rbac;
using Kun.Core.MultiTenancy;
using Kun.Data;
using Kun.EntityFrameworkCore;
using Kun.Lifecycle;
using Kun.Plugin.Sdk;
using Kun.Registry;
using Kun.Tenancy;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace Kun.Testing.CrmHost;

// 参考应用与平台验收共用的宿主夹具，每个主题测试类持有独立的 PostgreSQL 容器。
public abstract partial class CrmHostFixture(PostgresFixture postgres)
{
    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;
    // 主题类的主构造参数只转交基类；用例要直接用类夹具时经这里取，同一参数不在主题类里再捕获一份（CS9107）。
    private protected PostgresFixture Postgres => postgres;
    private protected const string A = "01900000-0000-7000-8000-000000000001";
    private protected const string B = "01900000-0000-7000-8000-000000000002";
    private protected const string Writer = "crm-command-writer";
    private protected const string Issuer = "crm-command-acceptance";
    private protected const string Audience = "qian.sample.crm";
    private protected static readonly string[] DeclaredTokenRoles = ["tenant.owner"];
}

public abstract partial class CrmHostFixture
{
    private protected async Task<RunningApp> Start(bool concurrentWrites = false, bool capabilities = false, bool hooks = false, string? runtimeProfile = null, string? events = null,
        HumanOnlyProbe? humanOnlyProbe = null, IReadOnlyList<IExecutableCapability>? probes = null, object? capabilitiesConfig = null, string? pathBase = null,
        LifecyclePlatform? lifecycle = null, bool contractExclusion = false, bool identity = false, bool grpc = false, Action<WebApplication>? map = null, double decisionLogSampling = 0,
        Action<WebApplicationBuilder>? configure = null, Uri? relyingParty = null, Func<IServiceProvider, string>? schema = null)
    {
        if (grpc && identity) throw new ArgumentException("gRPC 验收宿主不挂身份组件：身份签发者占用固定监听地址，h2c 需要独占端点。", nameof(grpc));
        if (lifecycle is not null) await PreparePlatformLogins(lifecycle);
        // 内置账号模型与协议面挂进同一个宿主：租户目录、配额与开通编排用的都是宿主里真实的 Tenancy。
        // 发行方即宿主的监听地址，要在构建宿主前确定：绑定前端口被占就换端口、从头建宿主（S1-QA-014）；不挂身份的宿主监听端口 0，没有这个竞争。
        return identity ? await LoopbackPort.StartAsync(port => Attempt(NewIdentityParts(port))) : await Attempt(null);

        async Task<RunningApp> Attempt(IdentityParts? identityParts)
        {
            var platform = capabilities || lifecycle is not null || runtimeProfile == "platform";
            var suffix = Guid.NewGuid().ToString("N")[..8]; var role = "qian_crm_cmd_" + suffix; var owner = "qian_audit_fn_" + suffix;
            var migrator = "qian_cap_owner_" + suffix;
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            await Admin($"CREATE ROLE \"{role}\" LOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD '{password}'; CREATE ROLE \"{owner}\" NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION;");
            // 能力上下文的迁移属主：与生产迁移任务一样是受限角色（NOSUPERUSER / NOBYPASSRLS），只多一项建 schema 的权限。
            if (platform) await Admin($"CREATE ROLE \"{migrator}\" LOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD '{password}'; GRANT CONNECT, CREATE ON DATABASE {PostgresFixture.DatabaseName} TO \"{migrator}\";");
            var connection = new NpgsqlConnectionStringBuilder(postgres.AppConnectionString) { Username = role, Password = password }.ConnectionString;
            var migrations = new NpgsqlConnectionStringBuilder(postgres.AppConnectionString) { Username = migrator, Password = password }.ConnectionString;
            var signing = RSA.Create(2048); using var publicKey = RSA.Create(); publicKey.ImportParameters(signing.ExportParameters(false));
            var key = new RsaSecurityKey(signing) { KeyId = "crm-command-key" };
            var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(publicKey) { KeyId = key.KeyId });
            var publicJwks = JsonSerializer.Serialize(new { keys = new[] { new { kty = jwk.Kty, kid = jwk.Kid, n = jwk.N, e = jwk.E } } });
            var evidence = new FailureEvidence(); var barrier = new ConcurrentSaveBarrier();
            var app = CrmCommandApplication.Build([], builder =>
            {
                builder.Logging.ClearProviders();
                // gRPC 验收：Kestrel 的明文 HTTP/2（h2c）须独占监听端点，所以 HTTP/1.1 与 gRPC 各开一个回环端口；授权 PEP 拦截器与 HTTP 端点共用执行端口。
                if (grpc)
                {
                    builder.WebHost.ConfigureKestrel(options =>
                    {
                        options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
                        options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2);
                    });
                    builder.Services.AddGrpc(options => options.AddKunAuthorizationInterceptor());
                }
                else builder.WebHost.UseUrls(identityParts?.Issuer ?? "http://127.0.0.1:0");
                if (identityParts is not null) ConfigureIdentity(builder, identityParts, relyingParty);
                if (platform) ConfigureCapabilities(builder, postgres.AppConnectionString, connection, migrations);
                if (lifecycle is not null) ConfigureLifecycle(builder, connection, lifecycle);
                if (humanOnlyProbe is not null) PreviewAgentAuthorization(builder);
                if (pathBase is not null) builder.Services.AddSingleton<IStartupFilter>(new PathBaseFilter(pathBase));
                if (runtimeProfile is not null) builder.Services.AddSingleton<ICrmRuntimeAssembly>(_ => new ProfileModeAssembly(runtimeProfile, RepositoryRoot()));
                builder.Services.AddSingleton(evidence); builder.Services.AddExceptionHandler<FailureRecorder>();
                if (concurrentWrites) builder.Services.ConfigureDbContext<CrmDbContext>((_, options) => options.AddInterceptors(barrier));
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Crm"] = connection,
                    ["ConnectionStrings:Authz"] = postgres.AppConnectionString,
                    ["ConnectionStrings:Tenancy"] = postgres.AppConnectionString,
                    ["ConnectionStrings:Audit"] = postgres.AppConnectionString,
                    ["S2S:Issuer"] = Issuer,
                    ["S2S:Audience"] = Audience,
                    ["S2S:PublicJwks"] = publicJwks,
                    ["S2S:ReaderClientId"] = "crm-command-reader",
                    ["S2S:WriterClientId"] = Writer,
                    ["ConnectionStrings:Events"] = events,
                    // 决策审计采样：早于 S1-AZ-004 的用例按命令审计数断言链长，缺省不记放行判定（拒绝仍必记）；PEP 验收显式传 1。
                    ["Authz:DecisionLogSampling"] = decisionLogSampling.ToString(System.Globalization.CultureInfo.InvariantCulture)
                });
                // 用例自己的配置与登记：先于参考宿主的装配执行，后加的配置源覆盖上面的同名键。
                configure?.Invoke(builder);
            }, lifecycle is null && !identity ? null : registrar =>
            {
                if (lifecycle is not null) registrar.RegisterRegistryEvents().RegisterLifecycleEvents();
                if (identity) Kun.Identity.Abstractions.IdentityEventRegistration.RegisterIdentityEvents(registrar);
            }, lifecycle is null && !identity ? null : mediator =>
            {
                if (lifecycle is not null) mediator.AddKunRegistryEvents().AddKunLifecycleEvents();
                if (identity) Kun.Identity.Server.IdentityEventHandlers.AddKunIdentityEvents(mediator);
            });
            try
            {
                using (var scope = app.Services.CreateScope())
                {
                    var schemas = new[] { CrmDbContext.Schema, AuthzDbContext.Schema, TenancyDbContext.Schema, AuditDbContext.Schema };
                    if (platform) schemas = [.. schemas, Kun.Registry.RegistryDbContext.Schema, Kun.Capabilities.CapabilitiesDbContext.Schema, Kun.Lifecycle.LifecycleDbContext.Schema];
                    if (identity) schemas = [.. schemas, Kun.Identity.Server.IdentityDbContext.Schema];
                    var sql = string.Join('\n', schemas.Select(schema => "DROP SCHEMA IF EXISTS " + schema + " CASCADE;"));
                    sql += scope.ServiceProvider.GetRequiredService<CrmDbContext>().Database.GenerateCreateScript();
                    sql += scope.ServiceProvider.GetRequiredService<AuthzDbContext>().GetService<IMigrator>().GenerateScript();
                    sql += scope.ServiceProvider.GetRequiredService<TenancyDbContext>().GetService<IMigrator>().GenerateScript();
                    sql += scope.ServiceProvider.GetRequiredService<AuditDbContext>().GetService<IMigrator>().GenerateScript();
                    // 能力上下文随包提供迁移，下面经迁移器建表，不用 GenerateCreateScript。
                    if (platform) sql += scope.ServiceProvider.GetRequiredService<Kun.Registry.RegistryDbContext>().GetService<IMigrator>().GenerateScript();
                    if (identity) sql += IdentitySchemaSql(scope.ServiceProvider);
                    // 用例自己登记的上下文（如开通申请组件，S1-TEN-019）：建表脚本自带清理与授权，在宿主启动校验迁移之前执行。
                    if (schema is not null) sql += schema(scope.ServiceProvider);
                    await Admin(sql);
                    if (platform) await Admin("GRANT USAGE ON SCHEMA plugin_qian_registry TO qian_app; GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA plugin_qian_registry TO qian_app;");
                    await Admin($"GRANT USAGE ON SCHEMA plugin_qian_sample_crm TO \"{role}\"; GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA plugin_qian_sample_crm TO \"{role}\"; GRANT USAGE ON SCHEMA plugin_qian_authz, plugin_qian_tenancy, plugin_qian_audit TO qian_app; GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA plugin_qian_authz, plugin_qian_tenancy, plugin_qian_audit TO qian_app;");
                    await Admin("BEGIN;" + AuditTransactionAccess.CreateMigrationSql(owner, role) + "COMMIT;");
                    // 平台审计链有生命周期的宿主都要（平台级生命周期操作与状态变更同一事务入平台链，S1-RT-037 / S1-AUD-009）：三参重载另建平台链的同事务函数，
                    // 属主与租户链函数相同，Lifecycle 的业务登录只获执行权；Authz 的平台角色只有管理面宿主要。
                    if (lifecycle is not null)
                        await Admin("BEGIN;" + (lifecycle.Management ? AuthzPlatformAccess.CreateMigrationSql(lifecycle.AuthzRole) : "") + AuditPlatformAccess.CreateMigrationSql(lifecycle.AuditRole, owner, role) + "COMMIT;");
                }
                if (platform)
                {
                    // 与 --migrate-only 迁移任务同一入口：属主角色在 advisory lock 内执行包内迁移；没有迁移的上下文照常跳过。
                    var reports = await app.Services.GetRequiredService<IDataMigrator>().MigrateAsync(Ct);
                    Assert.NotEmpty(Assert.Single(reports, report => report.ContextType == typeof(Kun.Capabilities.CapabilitiesDbContext)).Applied);
                    await Admin($"GRANT USAGE ON SCHEMA plugin_qian_capabilities TO \"{role}\"; GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA plugin_qian_capabilities TO \"{role}\";");
                    if (lifecycle is not null)
                    {
                        Assert.NotEmpty(Assert.Single(reports, report => report.ContextType == typeof(Kun.Lifecycle.LifecycleDbContext)).Applied);
                        await Admin($"GRANT USAGE ON SCHEMA plugin_qian_lifecycle TO \"{role}\"; GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA plugin_qian_lifecycle TO \"{role}\";");
                    }
                }
                var data = app.Services.GetRequiredService<IDataService>(); var tenant = app.Services.GetRequiredService<ITenantContext>();
                await new PostgresPermissionCatalogStore(data).PutAsync(CrmPermissions.Compile(), Ct);
                foreach (var id in new[] { A, B })
                {
                    await Admin($"INSERT INTO plugin_qian_tenancy.tenants(id, code, name, isolation, status, created_at) VALUES ('{id}'::uuid, '{(id == A ? "a" : "b")}', 'command tenant', 'row', 'active', now());");
                    using var context = tenant.BeginScope(Guid.ParseExact(id, "D")); var roles = new PostgresTenantRoleStore(data, tenant);
                    await roles.EnsureBuiltinsAsync("test-bootstrap", Ct); await roles.InstallDefaultsAsync("qian.sample.crm", "1.0.0", null, "test-bootstrap", Ct);
                    await roles.AssignAsync(id == A ? "tenant.owner" : "tenant.user", "service", Writer, "test-bootstrap", Ct);
                }
                if (platform) MapCapabilities(app);
                if (contractExclusion) MapContractExclusion(app);
                if (lifecycle is not null) MapLifecycle(app);
                if (lifecycle is { Management: true }) MapSettingsRegistry(app);
                if (hooks) MapHookEntry(app);
                if (identityParts is not null) MapIdentity(app, identityParts);
                map?.Invoke(app);
                await app.StartAsync(Ct);
                if (identityParts is not null) await MountIdentity(app, identityParts);
                if (capabilities) await AttachCapabilities(app, [.. humanOnlyProbe is null ? [] : new IExecutableCapability[] { humanOnlyProbe }, .. probes ?? []], capabilitiesConfig);
                if (lifecycle is not null) await AttachLifecycle(app, lifecycle);
                if (hooks) await AttachHooks(app);
                using (tenant.BeginScope(Guid.ParseExact(A, "D")))
                {
                    var decision = await app.Services.GetRequiredService<Kun.Authorization.IPermissionChecker>().CheckAsync(new Kun.Authorization.PermissionRequest(new Kun.Authorization.AuthorizationSubject(Writer, A, "service"), "qian.sample.crm:customer:write"), Ct);
                    Assert.True(decision.Allow, decision.Reason);
                }
                var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.ToArray();
                Assert.Equal(grpc ? 2 : 1, addresses.Length);
                return new RunningApp(app, signing, key, new HttpClient { BaseAddress = new Uri(addresses[0]) }, evidence, role, connection, migrations, grpc ? addresses[1] : null, identityParts);
            }
            catch { await app.DisposeAsync(); signing.Dispose(); identityParts?.Dispose(); throw; }
        }
    }
    // 以管理员连接执行，返回受影响的行数。
    private protected async Task<int> Admin(string sql)
    {
        await using var connection = new NpgsqlConnection(postgres.ConnectionString); await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection); return await command.ExecuteNonQueryAsync(Ct);
    }
    private protected sealed class ConcurrentSaveBarrier : SaveChangesInterceptor
    {
        private int _arrivals;
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context?.ChangeTracker.HasChanges() == true && Interlocked.Increment(ref _arrivals) <= 2)
            {
                if (Volatile.Read(ref _arrivals) == 2) _ready.TrySetResult();
                await _ready.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            return result;
        }
    }
    private protected sealed class FailureEvidence { internal ConcurrentQueue<string> Failures { get; } = new(); }
    // 宿主挂在子路径下（反向代理常见做法）：UsePathBase 先于路由执行，应用看到去掉前缀的路径，PathBase 进入生成的链接。
    private protected sealed class PathBaseFilter(string pathBase) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app => { app.UsePathBase(pathBase); next(app); };
    }
    private protected sealed class FailureRecorder(FailureEvidence evidence) : IExceptionHandler
    {
        public ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
        {
            var chain = new List<string>();
            for (var current = exception; current is not null; current = current.InnerException)
                chain.Add(current is PostgresException postgres ? current.GetType().Name + ":" + postgres.SqlState + ":" + postgres.ConstraintName : current.GetType().Name);
            evidence.Failures.Enqueue(string.Join(" -> ", chain) + "\n" + exception.StackTrace);
            return ValueTask.FromResult(false);
        }
    }

    private protected sealed class RunningApp(WebApplication app, RSA signing, RsaSecurityKey key, HttpClient client, FailureEvidence evidence, string role, string connection, string migrations,
        string? grpcAddress = null, IdentityParts? identity = null) : IAsyncDisposable
    {
        internal WebApplication App => app;
        // 只在 Start(grpc: true) 时存在：独立的 h2c 监听地址。
        internal string GrpcAddress => grpcAddress ?? throw new InvalidOperationException("宿主未按 grpc: true 启动。");
        /// <summary>挂载了内置账号模型时的身份侧句柄；未挂载为 null。</summary>
        internal IdentityParts Identity => identity ?? throw new InvalidOperationException("该宿主没有挂载身份组件，Start 时传 identity: true。");
        internal RsaSecurityKey ManagementSigningKey => key;
        internal string BusinessRole => role;
        // 受限业务登录（NOSUPERUSER / NOBYPASSRLS），用来从数据库侧核对 RLS 的实际效果。
        internal string BusinessConnection => connection;
        internal HttpClient Client => client;
        internal string FailureEvidence => string.Join("\n", evidence.Failures);
        internal Task<HttpResponseMessage> Post(string tenant, CreateCustomerCommand command)
        {
            var message = new HttpRequestMessage(HttpMethod.Post, "/api/customers") { Content = JsonContent.Create(command) };
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(tenant, "crm.write"));
            return Send(message);
        }
        internal Task<HttpResponseMessage> Get(string tenant, string path)
        {
            var message = new HttpRequestMessage(HttpMethod.Get, path);
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(tenant, "crm.read"));
            return Send(message);
        }
        internal string Token(string? tenant, string scope, string? subject = null, string kind = "service", object? actor = null, long? identityRevision = null)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); var id = Guid.CreateVersion7().ToString();
            var payload = new Dictionary<string, object?>
            {
                ["iss"] = Issuer,
                ["aud"] = new[] { Audience },
                ["sub"] = subject ?? Writer,
                ["principal_kind"] = kind,
                ["tenant_id"] = tenant,
                ["roles"] = DeclaredTokenRoles,
                ["scope"] = scope,
                ["session_id"] = id,
                ["jti"] = id,
                ["iat"] = now,
                ["nbf"] = now,
                ["exp"] = now + 60
            };
            if (actor is not null) payload["act"] = actor;
            if (identityRevision is not null) payload["identity_revision"] = identityRevision;
            return new JsonWebTokenHandler().CreateToken(JsonSerializer.Serialize(payload), new SigningCredentials(key, SecurityAlgorithms.RsaSha256));
        }
        internal async Task<HttpResponseMessage> Send(HttpRequestMessage message)
        { using (message) return await client.SendAsync(message, Ct); }
        public async ValueTask DisposeAsync()
        {
            client.Dispose(); await app.StopAsync(Ct); await app.DisposeAsync(); signing.Dispose(); identity?.Dispose();
            // 每次宿主创建独立受限登录，池不能积压到 PostgreSQL 默认连接上限；只清理本宿主的池。
            using var business = new NpgsqlConnection(connection); NpgsqlConnection.ClearPool(business);
            using var migration = new NpgsqlConnection(migrations); NpgsqlConnection.ClearPool(migration);
        }
    }
}
