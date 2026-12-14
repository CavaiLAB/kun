using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Kun.Audit;
using Kun.Core.MultiTenancy;
using Kun.Data;
using Kun.EntityFrameworkCore;
using Kun.EntityFrameworkCore.Extensions;
using Kun.EventBus;
using Kun.EventBus.DependencyInjection;
using Kun.Identity.Abstractions;
using Kun.Identity.Configuration;
using Kun.Identity.Implementations;
using Kun.Mediator.DependencyInjection;
using Kun.MultiTenancy;
using Kun.Runtime;
using Kun.Tenancy;
using Kun.Testing;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using OpenIddict.Abstractions;
using StackExchange.Redis;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Kun.Identity.Server.Tests;

// 内置账号模型的真实装配：PostgreSQL（受限应用角色 + 强制 RLS）、OpenIddict 协议面、账号 HTTP 接口、同事务 Outbox。
// 租户目录与配额是可控的替身（真实的 Tenancy 组件由 CRM 示例的集成测试覆盖），其余全部是生产代码。
internal static class AccountsHost
{
    internal const string Resource = "https://api.kun.test";
    internal static CancellationToken Ct => TestContext.Current.CancellationToken;

    // 发行方带端口，构建宿主前就要确定：端口在建表、挂载期间被占时换端口从头启动（S1-QA-014）。
    // identityEvents: false 模拟宿主漏装 AddKunIdentityEvents（没有把身份与目录事件写进 Outbox 的处理器）。
    // clients：在 web、mobile、machine 三个缺省客户端之后再登记的客户端（回调不依赖发行方端口的，比如本机回环回调的公开客户端）。
    internal static Task<Running> Start(PostgresFixture postgres, IdentityAccountOptions? accounts = null, string flavor = "default", string? redis = null, LogLevel logLevel = LogLevel.Warning,
        bool identityEvents = true, Action<WebApplicationBuilder>? configure = null, IReadOnlyList<IdentityClientRegistration>? clients = null, Action<WebApplication>? mapEndpoints = null, IdentityServerPlugin? identity = null, Running? primary = null, bool singleEnterprise = false, Guid? defaultEnterprise = null) =>
        LoopbackPort.StartAsync(port => StartOn(port, postgres, accounts, redis, logLevel, identityEvents, configure, clients ?? [], mapEndpoints, identity, primary, singleEnterprise, defaultEnterprise));

    private static async Task<Running> StartOn(int port, PostgresFixture postgres, IdentityAccountOptions? accounts, string? redis, LogLevel logLevel, bool identityEvents,
        Action<WebApplicationBuilder>? configure, IReadOnlyList<IdentityClientRegistration> clients, Action<WebApplication>? mapEndpoints, IdentityServerPlugin? identity, Running? primary, bool singleEnterprise, Guid? defaultEnterprise)
    {
        var issuer = $"http://127.0.0.1:{port}/";
        using var rsa = RSA.Create(2048);
        var cert = new CertificateRequest("CN=Kun accounts", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        var secret = primary?.Secret ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseUrls(issuer); builder.Logging.ClearProviders(); builder.Logging.SetMinimumLevel(logLevel);
        var logs = new CapturedLogs(); builder.Logging.AddProvider(logs);
        builder.Services.AddSingleton<ITenantContext>(new AsyncLocalTenantContext());
        builder.Services.AddKunEventBus(events => events.RegisterIdentityEvents());
        builder.Services.AddKunMediator(mediator => { if (identityEvents) mediator.AddKunIdentityEvents(); });
        builder.Services.AddKunEvents();
        var gate = new StatementGate();
        builder.Services.AddKunData<IdentityDbContext>((_, options) => options.UseNpgsql(postgres.AppConnectionString).UseKunSchema(IdentityDbContext.Schema).AddInterceptors(gate));
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthentication("kun.identity.signin").AddCookie("kun.identity.signin");
        builder.Services.AddHttpClient();
        // 会话中心的 Redis 索引是可选的：传了连接串才装配（短超时，宕机时不拖慢登录）。
        if (redis is not null)
            builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(new ConfigurationOptions
            { EndPoints = { redis }, AbortOnConnectFail = false, ConnectTimeout = 2000, SyncTimeout = 2000, AsyncTimeout = 2000, ConnectRetry = 1 }));
        var web = new OpenIddictApplicationDescriptor { ClientId = "web", ClientSecret = secret, ClientType = ClientTypes.Confidential, ConsentType = ConsentTypes.Implicit };
        web.RedirectUris.Add(new Uri(issuer + "callback")); web.PostLogoutRedirectUris.Add(new Uri(issuer + "signed-out")); web.PostLogoutRedirectUris.Add(new Uri("https://rp.example.org/signed-out"));
        web.Permissions.UnionWith([Permissions.Endpoints.Authorization, Permissions.Endpoints.Token, Permissions.Endpoints.EndSession, Permissions.Endpoints.Revocation,
            Permissions.GrantTypes.AuthorizationCode, Permissions.GrantTypes.RefreshToken, Permissions.ResponseTypes.Code, Permissions.Prefixes.Scope + "kun.api"]);
        var mobile = new OpenIddictApplicationDescriptor { ClientId = "mobile", ClientType = ClientTypes.Public, ConsentType = ConsentTypes.Explicit };
        mobile.RedirectUris.Add(new Uri(issuer + "mobile-callback")); mobile.Permissions.UnionWith(web.Permissions);
        var machine = new OpenIddictApplicationDescriptor { ClientId = "machine", ClientSecret = secret, ClientType = ClientTypes.Confidential, ConsentType = ConsentTypes.Implicit };
        machine.Permissions.UnionWith([Permissions.Endpoints.Token, Permissions.GrantTypes.ClientCredentials, Permissions.Prefixes.Scope + "kun.api"]);
        builder.Services.AddKunIdentityServer(new IdentityServerOptions
        {
            Issuer = new Uri(issuer),
            SingleEnterprise = singleEnterprise,
            DefaultEnterpriseId = defaultEnterprise,
            AllowLoopbackHttp = true,
            SigningCertificates = [cert],
            EncryptionCertificates = [cert],
            Accounts = accounts ?? new IdentityAccountOptions(),
            Clients = [new() { Application = web, Resources = [Resource], BackchannelLogoutUri = new Uri(issuer + "_test/backchannel") }, new() { Application = mobile, Resources = [Resource], DeviceType = "mobile" }, new() { Application = machine, Resources = [Resource] },
                .. clients]
        }, builder.Environment);
        if (mapEndpoints is not null) builder.Services.AddAuthorization();
        configure?.Invoke(builder);
        var app = builder.Build(); app.UseKunIdentityServer(); app.UseAuthentication();
        if (mapEndpoints is not null) app.UseAuthorization();
        app.MapKunIdentityServer(); app.MapKunIdentityAccounts();
        mapEndpoints?.Invoke(app);
        // 依赖方（RP）的后通道登出接收端：只收集身份服务发来的 logout_token。
        var logoutTokens = new System.Collections.Concurrent.ConcurrentQueue<string>();
        app.MapPost("/_test/backchannel", async (HttpContext http) =>
        {
            var form = await http.Request.ReadFormAsync(http.RequestAborted); logoutTokens.Enqueue(form["logout_token"].ToString());
            return Results.Ok();
        });
        if (primary is null)
        {
            await using var scope = app.Services.CreateAsyncScope();
            var sql = scope.ServiceProvider.GetRequiredService<IdentityDbContext>().GetService<IMigrator>().GenerateScript();
            await using var db = new NpgsqlConnection(postgres.ConnectionString); await db.OpenAsync(Ct);
            await using var command = new NpgsqlCommand("DROP SCHEMA IF EXISTS plugin_kun_identity CASCADE;" + sql +
                "GRANT USAGE ON SCHEMA plugin_kun_identity TO kun_app; GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA plugin_kun_identity TO kun_app;", db);
            await command.ExecuteNonQueryAsync(Ct);
            if (scope.ServiceProvider.GetService<AuditDbContext>() is { } audit)
            {
                var auditSql = audit.GetService<IMigrator>().GenerateScript();
                command.CommandText = "DROP SCHEMA IF EXISTS plugin_kun_audit CASCADE;" + auditSql +
                    "GRANT USAGE ON SCHEMA plugin_kun_audit TO kun_app; GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA plugin_kun_audit TO kun_app;" +
                    "DO $block$ BEGIN IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname='connector_test_audit_writer') THEN CREATE ROLE connector_test_audit_writer NOLOGIN NOINHERIT; END IF; END $block$;";
                await command.ExecuteNonQueryAsync(Ct);
                command.CommandText = "BEGIN;" + AuditTransactionAccess.CreateMigrationSql("connector_test_audit_writer", PostgresFixture.AppRoleName) + "COMMIT;";
                await command.ExecuteNonQueryAsync(Ct);
            }
        }
        var tenancy = new FakeTenancy(app.Services.GetRequiredService<ITenantContext>(), primary?.Tenants);
        var loader = new PluginLoader(app.Services);
        await loader.MountAsync([
            new(new PluginEntry("data", "kun.data", "1.0.0", ScopeKey.Global, 0, JsonSerializer.SerializeToElement(new { })), new DataPlugin(), [DataDefinition.Key]),
            new(new PluginEntry("tenancy", "kun.tenancy", "1.0.0", ScopeKey.Global, 0, JsonSerializer.SerializeToElement(new { })), tenancy, [TenancyDefinition.Key]),
            new(new PluginEntry("identity", "kun.identity.server", "1.0.0", ScopeKey.Global, 0, JsonSerializer.SerializeToElement(new { issuer })), identity ?? new IdentityServerPlugin(),
                [IdentityDefinition.Key, IdentityDefinition.AccountsKey, IdentityDefinition.SignInKey, IdentityDefinition.FactorsKey])], Ct);
        Assert.True(loader.GetState("identity", ScopeKey.Global) == PluginState.Ready, loader.GetFailure("identity", ScopeKey.Global)?.ToString());
        // 启动失败（含端口被占）先释放这次建的宿主，LoopbackPort 才能换端口重来。
        try { await app.StartAsync(Ct); }
        catch { await loader.DisposeAsync(); await app.DisposeAsync(); cert.Dispose(); throw; }
        // 起点取整秒：时间戳列只有微秒精度，100 纳秒刻度会让「写入再读回」的时刻与内存里的差几个刻度，影响精确断言。
        var clock = new ManualClock(new DateTimeOffset(DateTimeOffset.UtcNow.UtcTicks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero));
        var service = app.Services.GetRequiredService<IdentityAccountGate>().Service!;
        service.Clock = clock;
        return new Running(app, loader, issuer, secret, cert, tenancy, clock, service, postgres, logs, logoutTokens, gate);
    }

    internal sealed class Running(WebApplication app, PluginLoader loader, string issuer, string secret, X509Certificate2 certificate, FakeTenancy tenancy, ManualClock clock,
        IdentityAccountService service, PostgresFixture postgres, CapturedLogs logs, System.Collections.Concurrent.ConcurrentQueue<string> logoutTokens, StatementGate gate) : IAsyncDisposable
    {
        private readonly List<HttpClient> _browsers = [];
        /// <summary>身份数据库的语句闸门（缺省不拦截），用来确定地编排并发步骤。</summary>
        internal StatementGate Gate => gate;
        internal string Issuer => issuer;
        internal string Secret => secret;
        internal FakeTenancy Tenants => tenancy;
        internal ManualClock Clock => clock;
        internal IdentityAccountService Service => service;
        internal CapturedLogs Logs => logs;
        /// <summary>RP 后通道登出接收端收到的 logout_token。</summary>
        internal System.Collections.Concurrent.ConcurrentQueue<string> LogoutTokens => logoutTokens;
        /// <summary>宿主登记的 Redis 连接（启动时没传连接串则为 null）。</summary>
        internal IConnectionMultiplexer? Redis => app.Services.GetService<IConnectionMultiplexer>();
        internal IServiceProvider Services => app.Services;
        internal IIdentityAccounts Accounts => loader.GetContext("identity", ScopeKey.Global).IdentityAccounts();
        internal ISignInPipeline SignIn => loader.GetContext("identity", ScopeKey.Global).IdentitySignIn();
        internal IAuthenticatorFactorRegistry Factors => loader.GetContext("identity", ScopeKey.Global).IdentityFactors();
        internal PluginLoader Loader => loader;
        internal ITenantContext Tenant => app.Services.GetRequiredService<ITenantContext>();
        internal string Redirect => issuer + "callback";
        internal KunOidcClient Kun(string id) => new(new KunOidcClientOptions { Name = id, Authority = issuer, ClientId = id, ClientSecret = id == "web" ? secret : "", RequireHttpsMetadata = false },
            app.Services.GetRequiredService<IHttpClientFactory>());

        /// <summary>带 Cookie 的浏览器；每个实例各有自己的会话。</summary>
        internal Browser NewBrowser()
        {
            var cookies = new CookieContainer();
            var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true, CookieContainer = cookies }) { BaseAddress = new Uri(issuer) };
            _browsers.Add(http);
            return new Browser(http, this, cookies);
        }

        /// <summary>以超级用户执行 SQL 并返回第一列文本，用于断言库内事实（绕过 RLS，所以仅用于验证）。</summary>
        internal async Task<string> Text(string sql, params (string Name, object Value)[] args)
        {
            await using var connection = new NpgsqlConnection(postgres.ConnectionString); await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(sql, connection);
            foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value);
            return Convert.ToString(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture) ?? "";
        }

        internal async Task Exec(string sql, params (string Name, object Value)[] args)
        {
            await using var connection = new NpgsqlConnection(postgres.ConnectionString); await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(sql, connection);
            foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync(Ct);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var browser in _browsers) browser.Dispose();
            await loader.DisposeAsync(); await app.DisposeAsync(); certificate.Dispose();
        }
    }

    /// <summary>模拟用户的浏览器：先取防伪令牌，再以 JSON 调账号接口，并沿用 Cookie 走授权码流程。</summary>
    internal sealed class Browser(HttpClient http, Running host, CookieContainer cookies)
    {
        internal HttpClient Http => http;

        /// <summary>浏览器此刻是否持有账号会话 Cookie（防伪 Cookie 不算）。</summary>
        internal bool HasAccountCookie => cookies.GetCookies(new Uri(host.Issuer)).Any(cookie => cookie.Name.Contains("kun.identity.signin", StringComparison.Ordinal));

        /// <summary>以客户端身份向令牌端点提交表单；confidential 客户端带 secret，public 不带。</summary>
        internal Task<HttpResponseMessage> Grant(string client, Dictionary<string, string> form)
        {
            form["client_id"] = client; if (client == "web") form["client_secret"] = host.Secret;
            return http.PostAsync("connect/token", new FormUrlEncodedContent(form), Ct);
        }

        // 防伪令牌绑定当前登录身份：登录、切换、改密之后原来的令牌即告失效，所以每次写请求前都取一枚新的，和前端在登录后重新获取一致。
        internal async Task<(string Header, string Token)> Csrf()
        {
            var set = await ConnectionCsrf();
            return (set.Header, set.Token);
        }

        internal async Task<(string Header, string Token, string? Context)> ConnectionCsrf()
        {
            using var response = await http.GetAsync("api/identity/csrf", Ct);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            return (json.GetProperty("header").GetString()!, json.GetProperty("token").GetString()!,
                json.TryGetProperty("connection_context", out var proof) ? proof.GetString() : null);
        }

        private async Task AddCsrf(HttpRequestMessage request, string path)
        {
            var set = await ConnectionCsrf();
            request.Headers.Add(set.Header, set.Token);
            if (path.StartsWith("api/identity/connections/", StringComparison.Ordinal) && set.Context is not null)
                request.Headers.Add("X-Connection-Context", set.Context);
        }

        internal async Task<HttpResponseMessage> Post(string path, object body, bool csrf = true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
            if (csrf) await AddCsrf(request, path);
            return await http.SendAsync(request, Ct);
        }

        internal async Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Raw)> Json(HttpMethod method, string path, object? body = null, bool csrf = true)
        {
            using var request = new HttpRequestMessage(method, path);
            if (body is not null) request.Content = JsonContent.Create(body);
            if (csrf && method != HttpMethod.Get) await AddCsrf(request, path);
            var response = await http.SendAsync(request, Ct);
            var text = await response.Content.ReadAsStringAsync(Ct);
            return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone(), response);
        }

        internal Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Raw)> Login(string identifier, string password, string client = "web", Guid? tenant = null, object? captcha = null) =>
            Json(HttpMethod.Post, "api/identity/login", new { client_id = client, identifier, password, tenant_id = tenant, captcha });

        internal Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Raw)> Select(string ticket, Guid? membership) =>
            Json(HttpMethod.Post, "api/identity/login/select", new { ticket, membership_id = membership });

        /// <summary>
        /// 发出授权请求。公开客户端的请求会先被带到确认页（S1-IDP-045）：<paramref name="decision"/> 不为 null 时替用户点一次（allow / deny）再回到授权请求，
        /// 返回回去以后的响应；为 null 时原样返回第一步的响应。机密客户端与被协议库直接拒绝的请求没有确认这一步，原样返回。
        /// </summary>
        internal async Task<HttpResponseMessage> Authorize(string url, string? decision = "allow")
        {
            var response = await http.GetAsync(url, Ct);
            if (decision is null || ConsentPage(response) is not { } page) return response;
            response.Dispose();
            var decided = await Decide(page.Flow, decision);
            Assert.True(decided.Status == HttpStatusCode.OK, decided.Status.ToString());
            return await http.GetAsync(page.ReturnUrl, Ct);
        }

        /// <summary>响应是不是「去确认页」：是则给出流程编号与决定以后要回到的授权地址（同源相对路径）。</summary>
        internal static (string Flow, string ReturnUrl)? ConsentPage(HttpResponseMessage response)
        {
            if (response.StatusCode != HttpStatusCode.Redirect || response.Headers.Location?.OriginalString is not { } location || !location.StartsWith("/login/consent?", StringComparison.Ordinal)) return null;
            var query = QueryHelpers.ParseQuery(location[location.IndexOf('?', StringComparison.Ordinal)..]);
            return (query["flow"].ToString(), query["return_url"].ToString());
        }

        /// <summary>确认页读这一次请求要显示的内容。</summary>
        internal Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Raw)> Consent(string flow) => Json(HttpMethod.Get, "connect/consent?flow=" + Uri.EscapeDataString(flow));

        /// <summary>确认页提交决定（allow / deny）。</summary>
        internal Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Raw)> Decide(string flow, string decision, bool csrf = true) =>
            Json(HttpMethod.Post, "connect/consent", new { flow, decision }, csrf);

        /// <summary>完成授权码流程，返回 code 与 PKCE 材料；没有有效账号 Cookie 时返回 null（被引导去登录）。公开客户端的请求替用户点了「允许」。</summary>
        internal async Task<(string Code, string Verifier, string Nonce, string? ResponseIssuer)?> Code(string client = "web")
        {
            var verifier = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(48)); var nonce = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(24));
            var redirect = client == "web" ? host.Redirect : host.Issuer + "mobile-callback";
            using var response = await Authorize(QueryHelpers.AddQueryString("connect/authorize", new Dictionary<string, string?>
            {
                ["client_id"] = client,
                ["redirect_uri"] = redirect,
                ["response_type"] = "code",
                ["scope"] = "openid offline_access kun.api",
                ["nonce"] = nonce,
                ["code_challenge_method"] = "S256",
                ["code_challenge"] = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            }));
            if (response.StatusCode != HttpStatusCode.Redirect) return null;
            var query = QueryHelpers.ParseQuery(response.Headers.Location!.Query);
            return query.TryGetValue("code", out var code) ? (code.ToString(), verifier, nonce, query.TryGetValue("iss", out var responseIssuer) ? responseIssuer.ToString() : null) : null;
        }
    }

    internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private long _ticks = start.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        internal void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    internal sealed class CapturedLogs : ILoggerProvider
    {
        internal System.Collections.Concurrent.ConcurrentQueue<string> Messages { get; } = new();
        /// <summary>带类别的日志条目，用来区分本组件与第三方库的输出。</summary>
        internal System.Collections.Concurrent.ConcurrentQueue<(string Category, LogLevel Level, string Message)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Sink(categoryName, Messages, Entries);
        public void Dispose() { }
        private sealed class Sink(string category, System.Collections.Concurrent.ConcurrentQueue<string> messages,
            System.Collections.Concurrent.ConcurrentQueue<(string Category, LogLevel Level, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var message = formatter(state, exception);
                messages.Enqueue(message); entries.Enqueue((category, logLevel, message));
            }
        }
    }

    /// <summary>可控的租户目录、配额与租户设置：状态、人数上限与设置项由测试设定；配额判定与生产同一规则（达到上限即拒绝，平台超管不计）。</summary>
    internal sealed class FakeTenancy(ITenantContext tenant, FakeTenancy? primary = null) : IKunPlugin, ITenantDirectory, ITenantQuota, ITenantSettings
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (TenantDescriptor Descriptor, int? Limit)> _tenants = primary?._tenants ?? new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Tenant, string Plugin, string Key), object> _settings = primary?._settings ?? new();
        public IReadOnlyList<ServiceKey> Inject => [];

        public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct)
        {
            ctx.Provide<ITenantDirectory>(TenancyDefinition.Key, this);
            ctx.Provide<ITenantQuota>(TenantSettings.QuotaKey, this);
            ctx.Provide<ITenantSettings>(TenantSettings.Key, this);
            // 与真实 Tenancy 组件一样登记配额错误码，经 HTTP 返回时才不会落成 INTERNAL。
            ctx.Effect(ctx.Services.GetRequiredService<Kun.Errors.ErrorCatalog>().Register(TenancyErrors.UserLimit));
            return ValueTask.CompletedTask;
        }

        /// <summary>设定（value 为 null 时清除）某租户下某组件的设置项。</summary>
        internal void Set(Guid id, string plugin, string key, object? value)
        {
            if (value is null) _settings.TryRemove((id, plugin, key), out _); else _settings[(id, plugin, key)] = value;
        }

        // 与真实实现一样按当前租户上下文读取。
        public ValueTask<T?> Get<T>(string pluginId, string key, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(tenant.TenantId is { } id && _settings.TryGetValue((id, pluginId, key), out var value) ? (T?)value : default);

        internal bool ProvisionSpaces { get; set; }
        public ValueTask<TenantDescriptor?> EnsureOrganizationSpaceAsync(string code, string name, string actor, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(ProvisionSpaces ? _tenants.Values.Select(x => x.Descriptor).SingleOrDefault(x => x.Code == code) ?? Add(code, name: name) : null);

        internal TenantDescriptor Add(string code, TenantStatus status = TenantStatus.Active, int? limit = null, string? name = null)
        {
            var descriptor = new TenantDescriptor(Guid.CreateVersion7(), code, name ?? code.ToUpperInvariant(), TenantIsolation.Row, status);
            _tenants[descriptor.Id] = (descriptor, limit);
            return descriptor;
        }

        internal void SetStatus(Guid id, TenantStatus status) => _tenants.AddOrUpdate(id, _ => throw new KeyNotFoundException(), (_, current) => (current.Descriptor with { Status = status }, current.Limit));

        /// <summary>把租户从目录里移除（模拟租户被彻底清除）。</summary>
        internal void Remove(Guid id) => _tenants.TryRemove(id, out _);

        public ValueTask<TenantDescriptor?> GetAsync(string code, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_tenants.Values.Select(item => item.Descriptor).FirstOrDefault(item => item.Code == code));

        public ValueTask<TenantDescriptor?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_tenants.TryGetValue(id, out var item) ? item.Descriptor : null);

        /// <summary>真实目录调用 ListAsync 的次数（看企业 SSO 的逐个租户查有没有走缓存）。</summary>
        internal int Listed => Volatile.Read(ref _listed);
        private int _listed;

        // 与真实目录同一口径：名称含这段文字（不区分大小写，按字面），按名称、租户号排序分页。
        public ValueTask<IReadOnlyList<TenantDescriptor>> ListAsync(string? nameContains, int offset, int limit, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _listed);
            IReadOnlyList<TenantDescriptor> page = [.. _tenants.Values.Select(item => item.Descriptor)
                .Where(item => string.IsNullOrEmpty(nameContains) || item.Name.Contains(nameContains, StringComparison.OrdinalIgnoreCase))
                .OrderBy(item => item.Name, StringComparer.Ordinal).ThenBy(item => item.Code, StringComparer.Ordinal).Skip(offset).Take(limit)];
            return ValueTask.FromResult(page);
        }

        public ValueTask EnsureCanAddUserAsync(int currentUsers, TenantMemberKind kind, CancellationToken cancellationToken = default)
        {
            var id = Assert.IsType<Guid>(tenant.TenantId);
            if (kind != TenantMemberKind.PlatformSuperadmin && _tenants[id].Limit is { } limit && currentUsers >= limit)
                throw new Kun.Errors.ErrorException(new Kun.Errors.Error(TenancyErrors.UserLimit, new Dictionary<string, string> { ["limit"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture) }));
            return ValueTask.CompletedTask;
        }
    }
}
