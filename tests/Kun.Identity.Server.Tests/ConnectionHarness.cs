using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Kun.Audit;
using Kun.Configuration;
using Kun.Core.MultiTenancy;
using Kun.Data;
using Kun.EntityFrameworkCore.Extensions;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Kun.Identity.Abstractions;
using Kun.Plugin.Sdk;
using Kun.Runtime;
using Kun.Security;
using Kun.Tenancy;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using static Kun.Identity.Server.Tests.AccountSupport;

namespace Kun.Identity.Server.Tests;

// 连接器代持授权（S1-IDP-049）的端到端测试支架：
// - 真实 PostgreSQL（受限应用角色 + 强制 RLS）、Kestrel、IdentityServerPlugin
// - 可编排的假上游 MCP + OAuth 2.1 AS（RFC 9728 / RFC 8414 / RFC 9207 iss / PKCE S256 / RFC 7009 revoke）
// - 受控密钥库（验证租户绑定、路径规范性、读写删失败注入与写入端口隔离）
// - 租户审计收集器（挂载真实 IAuditService，验证契约第 10 节的全部字段与 on_behalf_of）
// - 经网关测试认证/鉴权（支持用户/服务/委托/平台主体与权限点判定，使用真实的数据库会话 sid）
internal sealed class ConnectionHarness : IAsyncDisposable
{
    internal const string LandingPath = "/account/connections";
    internal string ClientSecretValue => Upstream.ClientCredential;
    internal const string ClientSecretRef = "secretRef://platform/connectors/example-mcp";

    internal AccountsHost.Running Host { get; }
    internal AccountsHost.ManualClock MetadataClock { get; }
    internal FakeOAuthMcpUpstream Upstream { get; }
    internal FakeSecretBackend Secrets { get; }
    internal FakeAuditRecorder TenantAuditShadow { get; }
    internal TenantDescriptor Alpha { get; }
    internal TenantDescriptor Beta { get; }
    internal (Person Person, string Phone, Membership Member, Guid SessionId) Alice { get; }
    internal (Person Person, string Phone, Membership Member, Guid SessionId) Bob { get; }
    internal (Person Person, string Phone, Membership Member, Guid SessionId) BetaUser { get; }
    internal (Person Person, string Phone, Guid SessionId) PlatformUser { get; }

    private readonly List<HttpClient> _clients = [];
    private bool _ownsUpstream = true;

    private ConnectionHarness(AccountsHost.Running host, AccountsHost.ManualClock metadataClock, FakeOAuthMcpUpstream upstream, FakeSecretBackend secrets, FakeAuditRecorder audit,
        TenantDescriptor alpha, TenantDescriptor beta,
        (Person, string, Membership, Guid) alice, (Person, string, Membership, Guid) bob, (Person, string, Membership, Guid) betaUser, (Person, string, Guid) platformUser)
    {
        Host = host;
        MetadataClock = metadataClock;
        Upstream = upstream;
        Secrets = secrets;
        TenantAuditShadow = audit;
        Alpha = alpha;
        Beta = beta;
        Alice = alice;
        Bob = bob;
        BetaUser = betaUser;
        PlatformUser = platformUser;
    }

    internal static async Task<ConnectionHarness> StartAsync(PostgresFixture postgres,
        Action<FakeOAuthMcpUpstream>? configureUpstream = null,
        Action<Dictionary<string, string?>>? configureSettings = null,
        bool wireSecretAccess = true,
        bool useSecondConnector = false, bool installTenantAuditShadow = false, ConnectionHarness? primary = null, TokenValidationParameters? gatewayValidation = null,
        Kun.Plugin.Sdk.IFeatureGate? featureGate = null)
    {
        var scheme = gatewayValidation is null ? TestGatewayAuthHandler.SchemeName : "signed-test-gateway";
        var upstream = primary?.Upstream ?? await FakeOAuthMcpUpstream.StartAsync();
        configureUpstream?.Invoke(upstream);

        var secrets = primary?.Secrets ?? new FakeSecretBackend();
        if (primary is null) secrets.SetPlatformSecret(ClientSecretRef, upstream.ClientCredential);
        var audit = primary?.TenantAuditShadow ?? new FakeAuditRecorder();

        var settings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [ConnectorRegistry.LandingPathKey] = LandingPath
        };
        foreach (var pair in ConnectionSupport.Entry(0, "example-mcp", upstream.Resource, upstream.Issuer,
            ("DisplayName", "示例服务"),
            ("ClientId", "kun-client-1"),
            ("ClientSecretRef", ClientSecretRef),
            ("AllowedInternalAddresses:0", "127.0.0.1")))
        {
            settings[pair.Key] = pair.Value;
        }
        if (useSecondConnector)
        {
            foreach (var pair in ConnectionSupport.Entry(1, "second-mcp", upstream.Resource + "/v2", upstream.Issuer,
                ("DisplayName", "第二个服务"),
                ("ClientId", "kun-client-public"),
                ("Scopes:0", "docs.read"),
                ("AllowedInternalAddresses:0", "127.0.0.1")))
            {
                settings[pair.Key] = pair.Value;
            }
        }
        configureSettings?.Invoke(settings);

        var metadataClock = new AccountsHost.ManualClock(new DateTimeOffset(DateTimeOffset.UtcNow.UtcTicks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero));
        var host = await AccountsHost.Start(
            postgres,
            logLevel: LogLevel.Information,
            primary: primary?.Host,
            identity: wireSecretAccess ? new IdentityServerPlugin((_, _) => ValueTask.FromResult(new ConnectionSecretAccess(secrets.StoreFor, secrets.ResolverFor))) : null,
            configure: builder =>
            {
                builder.Configuration.AddInMemoryCollection(settings);
                builder.Services.AddKunData<AuditDbContext>((_, options) => options.UseNpgsql(postgres.AppConnectionString).UseKunSchema(AuditDbContext.Schema));
                builder.Services.AddSingleton<TimeProvider>(metadataClock);
                if (featureGate is not null) builder.Services.AddSingleton(featureGate);
                builder.Services.AddHttpContextAccessor();
                builder.Services.AddScoped<ICurrentUser, TestGatewayCurrentUser>();
                var authentication = builder.Services.AddAuthentication();
                if (gatewayValidation is null)
                    authentication.AddScheme<AuthenticationSchemeOptions, TestGatewayAuthHandler>(scheme, _ => { });
                else
                    authentication.AddJwtBearer(scheme, options =>
                    {
                        options.MapInboundClaims = false;
                        options.TokenValidationParameters = gatewayValidation;
                        options.Events = new JwtBearerEvents
                        {
                            OnTokenValidated = verified =>
                        {
                            if (verified.SecurityToken is not JsonWebToken token || !token.Audiences.SequenceEqual([gatewayValidation.ValidAudience]))
                            { verified.Fail("受众不符"); return Task.CompletedTask; }
                            using var body = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(token.EncodedPayload));
                            var error = Kun.Security.Authentication.PrincipalClaims.ReadS2s(verified.Principal, body.RootElement, DateTimeOffset.UtcNow, out var caller);
                            if (error is not null || caller is null) verified.Fail("主体不符");
                            else verified.HttpContext.Items[TestGatewayAuthHandler.PrincipalKey] = caller;
                            return Task.CompletedTask;
                        }
                        };
                    });
                builder.Services.AddSingleton<IStartupFilter>(new TestGatewayPipelineFilter(scheme));
            },
            mapEndpoints: app =>
            {
                app.MapKunConnections((route, permission) =>
                {
                    route.RequireAuthorization(policy => policy.AddAuthenticationSchemes(scheme).RequireAuthenticatedUser());
                    route.AddEndpointFilter(async (call, next) =>
                    {
                        var http = call.HttpContext;
                        var granted = http.Items[TestGatewayAuthHandler.PermissionsKey] as HashSet<string>;
                        if (granted is null || !granted.Contains(permission))
                            return KunResults.Error(new Error(PlatformErrors.AuthzDenied));
                        return await next(call).ConfigureAwait(false);
                    });
                });
            });

        var alpha = primary?.Alpha ?? host.Tenants.Add("alpha");
        var beta = primary?.Beta ?? host.Tenants.Add("beta");
        await host.Loader.MountAsync([new(new PluginEntry("audit", "kun.audit", "1.0.0", ScopeKey.Global, 0, JsonSerializer.SerializeToElement(new { })),
            new AuditComponent(), [AuditDefinition.Key, CommandPolicies.AuditKey])], ConnectionSupport.Ct);
        Assert.Equal(PluginState.Ready, host.Loader.GetState("audit", ScopeKey.Global));
        if (installTenantAuditShadow)
            await host.Loader.MountAsync([new(new PluginEntry("audit-view", "test.audit", "1.0.0", new ScopeKey("tenant", alpha.Id.ToString("D")), 0,
                JsonSerializer.SerializeToElement(new { })), new FakeAuditPlugin(audit), [AuditDefinition.Key])], ConnectionSupport.Ct);
        await host.Loader.WhenIdleAsync(ConnectionSupport.Ct);

        if (primary is not null)
            return new(host, metadataClock, upstream, secrets, audit, alpha, beta, primary.Alice, primary.Bob, primary.BetaUser, primary.PlatformUser) { _ownsUpstream = false };
        var (alice, alicePhone) = await CreatePerson(host, "爱丽丝");
        var aliceMember = await Join(host, alpha, alice.Id, "爱丽丝", account: "alice", admin: true);
        var (bob, bobPhone) = await CreatePerson(host, "鲍勃");
        var bobMember = await Join(host, alpha, bob.Id, "鲍勃", account: "bob", admin: false);
        var (betaPerson, betaPhone) = await CreatePerson(host, "贝塔");
        var betaMember = await Join(host, beta, betaPerson.Id, "贝塔", account: "beta", admin: true);
        var (platformPerson, platformPhone) = await CreatePerson(host, "平台人", platform: true);

        var aliceSid = await CreateSessionAsync(host, alicePhone, alpha.Id);
        var bobSid = await CreateSessionAsync(host, bobPhone, alpha.Id);
        var betaSid = await CreateSessionAsync(host, betaPhone, beta.Id);
        var platformSid = await CreateSessionAsync(host, platformPhone, null);

        return new ConnectionHarness(host, metadataClock, upstream, secrets, audit, alpha, beta,
            (alice, alicePhone, aliceMember, aliceSid),
            (bob, bobPhone, bobMember, bobSid),
            (betaPerson, betaPhone, betaMember, betaSid),
            (platformPerson, platformPhone, platformSid));
    }

    // 只读已提交的审计链；PostgreSQL 回滚或重新执行的可串行化事务不应产生可见记录。
    internal async Task<AuditRecord[]> ConnectionAuditsAsync()
    {
        var audit = Host.Loader.GetContext("identity", ScopeKey.Global).Audit();
        var records = new List<AuditRecord>();
        foreach (var tenant in new[] { Alpha, Beta })
        {
            using var scope = Host.Tenant.BeginScope(tenant.Id);
            var entries = await audit.ReadAsync(0, 1000, cancellationToken: ConnectionSupport.Ct);
            records.AddRange(entries.Select(entry => entry.Record).Where(record => record.ContractVersion == ConnectionAudit.ContractVersion));
        }
        return records.ToArray();
    }

    private static async Task<Guid> CreateSessionAsync(AccountsHost.Running host, string phone, Guid? tenantId)
    {
        var result = await host.SignIn.SignInAsync(Input(phone, Password, tenant: tenantId), new LoginContext(), ConnectionSupport.Ct);
        Assert.Equal(SignInStatus.Authenticated, result.Status);
        return result.Session!.SessionId;
    }

    internal static Principal MakePrincipal(string subject, string? tenantId, PrincipalKind kind, string? membershipId, Guid sessionId, DelegationActor? actor = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return new Principal
        {
            Issuer = "https://gateway.test",
            Audience = ["jiangxin-platform"],
            Subject = subject,
            Kind = kind,
            TenantId = tenantId,
            MembershipId = membershipId,
            Roles = [],
            Scope = "kun.api",
            SessionId = sessionId.ToString("D"),
            Actor = actor,
            IssuedAt = now,
            NotBefore = now,
            ExpiresAt = now + 300,
            TokenId = Guid.NewGuid().ToString("D")
        };
    }

    internal HttpClient GatewayClient(Principal principal, params string[] permissions)
    {
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(Host.Issuer) };
        var envelope = new TestGatewayEnvelope(principal, permissions);
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope)));
        http.DefaultRequestHeaders.Add(TestGatewayAuthHandler.HeaderName, encoded);
        _clients.Add(http);
        return http;
    }

    internal HttpClient GatewayMemberClient((Person Person, string Phone, Membership Member, Guid SessionId) user, params string[] permissions) =>
        GatewayClient(MakePrincipal(user.Person.Id.ToString("D"), user.Member.TenantId.ToString("D"), PrincipalKind.User, user.Member.Id.ToString("D"), user.SessionId), permissions);

    internal async Task<AccountsHost.Browser> SignedInBrowserAsync(string identifier, Guid? tenantId)
    {
        var browser = Host.NewBrowser();
        var (status, _, raw) = await browser.Login(identifier, Password, tenant: tenantId);
        raw.Dispose();
        Assert.Equal(HttpStatusCode.OK, status);
        return browser;
    }

    internal async Task EnableConnectorAsync((Person Person, string Phone, Membership Member, Guid SessionId) admin, string connectorId = "example-mcp", long expectedRevision = 0)
    {
        var client = GatewayMemberClient(admin, ConnectionGatewayEndpoints.ReadPermission, ConnectionGatewayEndpoints.ManagePermission);
        using var response = await client.PutAsync($"/api/connections/admin/connectors/{connectorId}",
            new StringContent(JsonSerializer.Serialize(new { enabled = true, expected_revision = expectedRevision }), Encoding.UTF8, "application/json"), ConnectionSupport.Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    internal async Task<(Guid FlowId, string RedirectUri)> BeginAndApproveCallbackAsync(AccountsHost.Browser browser, string connectorId = "example-mcp", string? returnUrl = "/account", string? overrideIss = null, bool omitIss = false, string? error = null, string? errorDescription = null)
    {
        var body = returnUrl is null ? (object)new { } : new { return_url = returnUrl };
        var (beginStatus, beginBody, beginRaw) = await browser.Json(HttpMethod.Post, $"api/identity/connections/{connectorId}/begin", body);
        beginRaw.Dispose();
        Assert.Equal(HttpStatusCode.OK, beginStatus);
        var flowId = Guid.Parse(beginBody.GetProperty("flow").GetString()!);
        var redirectUri = beginBody.GetProperty("redirect_uri").GetString()!;
        var query = QueryHelpers.ParseQuery(new Uri(redirectUri).Query);
        var state = query["state"].ToString();
        var callbackParams = new Dictionary<string, string?> { ["state"] = state };
        if (!omitIss) callbackParams["iss"] = overrideIss ?? Upstream.Issuer;
        if (error is not null)
        {
            callbackParams["error"] = error;
            if (errorDescription is not null) callbackParams["error_description"] = errorDescription;
        }
        else
        {
            callbackParams["code"] = Upstream.IssueCode(query);
        }
        var callbackPath = QueryHelpers.AddQueryString($"/connect/grant/callback/{connectorId}", callbackParams);
        using var callbackResponse = await browser.Http.GetAsync(callbackPath, ConnectionSupport.Ct);
        Assert.Equal(HttpStatusCode.Redirect, callbackResponse.StatusCode);
        Assert.Equal($"{LandingPath}?flow={flowId:D}", callbackResponse.Headers.Location?.OriginalString);
        return (flowId, redirectUri);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients) client.Dispose();
        await Host.DisposeAsync();
        if (_ownsUpstream) await Upstream.DisposeAsync();
    }
}

internal sealed record TestGatewayEnvelope(Principal Principal, string[] Permissions);

internal sealed class TestGatewayAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    internal const string SchemeName = "test-gateway";
    internal const string HeaderName = "X-Test-Gateway-Principal";
    internal const string PrincipalKey = "test.gateway.principal";
    internal const string PermissionsKey = "test.gateway.permissions";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(HeaderName, out var raw) || raw.Count != 1)
            return Task.FromResult(AuthenticateResult.NoResult());
        var envelope = JsonSerializer.Deserialize<TestGatewayEnvelope>(Encoding.UTF8.GetString(Convert.FromBase64String(raw[0]!)))!;
        Context.Items[PrincipalKey] = envelope.Principal;
        Context.Items[PermissionsKey] = new HashSet<string>(envelope.Permissions, StringComparer.Ordinal);
        var claims = new List<Claim> { new("sub", envelope.Principal.Subject) };
        if (envelope.Principal.TenantId is { } tenant) claims.Add(new("tenant_id", tenant));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
    }
}

internal sealed class TestGatewayCurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    public Principal? Principal => accessor.HttpContext?.Items[TestGatewayAuthHandler.PrincipalKey] as Principal;
    public string? UserId => Principal?.Subject;
    public IReadOnlyList<string> Roles => [];
    public bool IsAuthenticated => accessor.HttpContext?.User.Identity?.IsAuthenticated == true && Principal is not null;
}

internal sealed class TestGatewayPipelineFilter(string scheme) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (http, forward) =>
        {
            if (http.Request.Path.StartsWithSegments("/api/connections", StringComparison.OrdinalIgnoreCase))
            {
                var auth = await http.AuthenticateAsync(scheme).ConfigureAwait(false);
                if (auth.Succeeded) http.User = auth.Principal;
                Guid? tenant = http.Items[TestGatewayAuthHandler.PrincipalKey] is Principal p && Guid.TryParseExact(p.TenantId, "D", out var parsed) ? parsed : null;
                using var scope = http.RequestServices.GetRequiredService<ITenantContext>().BeginScope(tenant);
                await forward(http).ConfigureAwait(false);
                return;
            }
            await forward(http).ConfigureAwait(false);
        });
        next(app);
    };
}

internal sealed class FakeSecretBackend
{
    private readonly ConcurrentDictionary<string, (byte[] Bytes, long Version, string? TenantId)> _items = new(StringComparer.Ordinal);

    internal bool FailWrites { get; set; }
    internal bool FailDeletes { get; set; }
    internal bool FailResolves { get; set; }
    internal Func<Task>? BeforeVersionRead { get; set; }
    internal ConcurrentQueue<(string Op, string Ref, string? TenantId)> Operations { get; } = new();

    internal void SetPlatformSecret(string reference, string value) =>
        _items[reference] = (Encoding.UTF8.GetBytes(value), 1, null);

    internal bool Contains(string reference) => _items.ContainsKey(reference);
    internal string? ReadUtf8(string reference) => _items.TryGetValue(reference, out var item) ? Encoding.UTF8.GetString(item.Bytes) : null;
    internal int TenantReferenceCount => _items.Count(item => item.Value.TenantId is not null);
    internal string SingleTenantReference => _items.Single(item => item.Value.TenantId is not null).Key;

    internal ISecretStore StoreFor(ITenantContext tenant) => new BoundStore(this, tenant);
    internal ISecretResolver ResolverFor(ITenantContext tenant) => new BoundResolver(this, tenant);

    private sealed class BoundStore(FakeSecretBackend owner, ITenantContext tenant) : ISecretStore
    {
        public ValueTask<SecretVersion> WriteAsync(string reference, SecretValue value, CancellationToken cancellationToken = default)
        {
            var tenantId = tenant.TenantId?.ToString("D");
            owner.Operations.Enqueue(("write", reference, tenantId));
            if (owner.FailWrites) throw new ErrorException(new Error(SecretErrors.Unavailable));
            VerifyTenantBinding(reference, tenantId);
            var copy = value.Bytes.ToArray();
            if (!owner._items.TryAdd(reference, (copy, 1, tenantId)))
                throw new ErrorException(new Error(PlatformErrors.Conflict));
            return ValueTask.FromResult(new SecretVersion(reference, 1));
        }

        public ValueTask<SecretVersion> RotateAsync(string reference, SecretValue value, long? expectedVersion = null, CancellationToken cancellationToken = default)
        {
            var tenantId = tenant.TenantId?.ToString("D");
            owner.Operations.Enqueue(("rotate", reference, tenantId));
            if (owner.FailWrites) throw new ErrorException(new Error(SecretErrors.Unavailable));
            VerifyTenantBinding(reference, tenantId);
            if (!owner._items.TryGetValue(reference, out var current)) throw new ErrorException(new Error(SecretErrors.NotFound));
            if (expectedVersion is { } expected && expected != current.Version) throw new ErrorException(new Error(PlatformErrors.Conflict));
            var next = current.Version + 1;
            owner._items[reference] = (value.Bytes.ToArray(), next, tenantId);
            return ValueTask.FromResult(new SecretVersion(reference, next));
        }

        public ValueTask<bool> DeleteAsync(string reference, CancellationToken cancellationToken = default)
        {
            var tenantId = tenant.TenantId?.ToString("D");
            owner.Operations.Enqueue(("delete", reference, tenantId));
            if (owner.FailDeletes) throw new ErrorException(new Error(SecretErrors.Unavailable));
            VerifyTenantBinding(reference, tenantId);
            return ValueTask.FromResult(owner._items.TryRemove(reference, out _));
        }
    }

    private sealed class BoundResolver(FakeSecretBackend owner, ITenantContext tenant) : ISecretResolver
    {
        public ValueTask<SecretValue> ResolveAsync(string reference, CancellationToken cancellationToken = default) => Read(reference, null);
        public async ValueTask<SecretValue> ResolveVersionAsync(string reference, long version, CancellationToken cancellationToken = default)
        {
            if (owner.BeforeVersionRead is { } before) await before();
            return await Read(reference, version);
        }

        private ValueTask<SecretValue> Read(string reference, long? version)
        {
            var tenantId = tenant.TenantId?.ToString("D");
            owner.Operations.Enqueue(("resolve", reference, tenantId));
            if (owner.FailResolves) throw new ErrorException(new Error(SecretErrors.Unavailable));
            VerifyTenantBinding(reference, tenantId);
            if (!owner._items.TryGetValue(reference, out var stored) || version is not null && version != stored.Version) throw new ErrorException(new Error(SecretErrors.NotFound));
            return ValueTask.FromResult(new SecretValue(stored.Bytes));
        }
    }

    private static void VerifyTenantBinding(string reference, string? tenantId)
    {
        if (reference.StartsWith("secretRef://tenant/", StringComparison.Ordinal))
        {
            if (tenantId is null || !reference.StartsWith("secretRef://tenant/" + tenantId + "/", StringComparison.Ordinal))
                throw new ErrorException(new Error(SecretErrors.AccessDenied));
        }
        else if (reference.StartsWith("secretRef://platform/", StringComparison.Ordinal))
        {
            if (tenantId is not null) throw new ErrorException(new Error(SecretErrors.AccessDenied));
        }
        else throw new ErrorException(new Error(SecretErrors.InvalidReference));
    }
}

internal sealed class FakeAuditRecorder
{
    internal ConcurrentQueue<AuditRecord> Records { get; } = new();
    internal AuditRecord[] Snapshot() => [.. Records];
}

internal sealed class FakeAuditPlugin(FakeAuditRecorder recorder) : IKunPlugin
{
    public IReadOnlyList<ServiceKey> Inject => [];

    public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct)
    {
        ctx.Provide<IAuditService>(AuditDefinition.Key, new FakeAuditService(recorder, ctx.Services.GetRequiredService<ITenantContext>()));
        return ValueTask.CompletedTask;
    }

    private sealed class FakeAuditService(FakeAuditRecorder recorder, ITenantContext tenant) : IAuditService
    {
        private long _sequence;

        public Task<AuditChainEntry> AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            if (tenant.TenantId?.ToString("D") != record.TenantId)
                throw new ErrorException(new Error(PlatformErrors.AuthzDenied));
            recorder.Records.Enqueue(record);
            var seq = Interlocked.Increment(ref _sequence);
            return Task.FromResult(new AuditChainEntry(seq, null, "hash", record));
        }

        public Task<AuditChainEntry> AppendEnlistedAsync(AuditRecord record, DbTransaction transaction, CancellationToken cancellationToken = default)
        {
            if (transaction.IsolationLevel != System.Data.IsolationLevel.Serializable) throw new ErrorException(new Error(PlatformErrors.InputInvalid));
            return AppendAsync(record, cancellationToken);
        }
        public Task<AuditChainEntry> AppendPlatformAsync(IPluginContext producer, AuditRecord record, CancellationToken cancellationToken = default) =>
            AppendAsync(record, cancellationToken);
        public Task<AuditChainEntry> AppendPlatformEnlistedAsync(IPluginContext producer, AuditRecord record, DbTransaction transaction, CancellationToken cancellationToken = default) =>
            AppendAsync(record, cancellationToken);
        public Task<IReadOnlyList<AuditChainEntry>> ReadAsync(long afterSequence, int take, string? onBehalfOf = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AuditChainEntry>>([]);
        public Task<IReadOnlyList<AuditChainEntry>> ReadPlatformAsync(IPluginContext producer, long afterSequence, int take, string? onBehalfOf = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AuditChainEntry>>([]);
        public Task<AuditChainVerification> VerifyAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AuditChainVerification(true, 0, null, null));
        public Task<AuditChainVerification> VerifyPlatformAsync(IPluginContext producer, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AuditChainVerification(true, 0, null, null));
    }
}

internal sealed class FakeOAuthMcpUpstream : IAsyncDisposable
{
    private readonly FakeUpstream _server;
    private readonly ConcurrentDictionary<string, IssuedCode> _codes = new(StringComparer.Ordinal);
    private int _tokenCounter;
    private int _refreshCalls;
    private readonly ConcurrentDictionary<string, string> _refreshable = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, (string Access, string Refresh)> _issued = new();
    internal string ClientCredential { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    internal string AccessFor(int issue) => _issued[issue].Access;
    internal string RefreshFor(int issue) => _issued[issue].Refresh;

    private FakeOAuthMcpUpstream(FakeUpstream server) => _server = server;

    internal sealed record IssuedCode(string Challenge, string RedirectUri, string Resource, string Scope, string ClientId)
    {
        public override string ToString() => "IssuedCode(redacted)";
    }
    internal sealed record RevokeCall(string Token, string? TokenTypeHint, string? AuthHeader)
    {
        public override string ToString() => "RevokeCall(redacted)";
    }
    internal sealed record TokenExchangeCall(string Code, string Verifier, string Resource, string RedirectUri, string? AuthHeader, string? ClientIdBody)
    {
        public override string ToString() => "TokenExchangeCall(redacted)";
    }

    internal bool UseLocalhostName { get; set; }
    internal string Origin => UseLocalhostName ? $"http://localhost:{_server.Port}" : _server.Origin;
    internal string Resource => Origin + "/mcp";
    internal string Issuer => Origin + "/auth";

    internal bool IssuerParameterSupported { get; set; } = true;
    internal bool SupportRevocation { get; set; } = true;
    internal bool OfflineAccessSupported { get; set; } = true;
    internal bool FailMetadata { get; set; }
    internal bool FailTokenExchange { get; set; }
    internal bool ReturnInvalidTokenType { get; set; }
    internal bool FailRevocation { get; set; }
    internal bool StallRevocation { get; set; }
    internal string? OverrideRevocationEndpoint { get; set; }
    internal string? OverrideTokenEndpoint { get; set; }
    internal string[] ResourceScopes { get; set; } = ["mcp.read", "mcp.write"];
    internal string? ReturnedScope { get; set; }
    internal TimeSpan TokenDelay { get; set; }
    internal Func<Task>? BeforeTokenReply { get; set; }
    internal bool OmitRefreshToken { get; set; }
    internal int RefreshCalls => Volatile.Read(ref _refreshCalls);
    internal int RefreshStatus { get; set; } = 200;
    internal Func<HttpContext, Task>? McpReply { get; set; }
    internal int InitialLifetimeSeconds { get; set; } = 3600;
    internal bool RotateRefresh { get; set; } = true;
    internal bool InterruptRefreshResponse { get; set; }
    internal bool StallRefresh { get; set; }

    internal ConcurrentQueue<TokenExchangeCall> TokenExchanges { get; } = new();
    internal ConcurrentQueue<RevokeCall> Revocations { get; } = new();

    internal static async Task<FakeOAuthMcpUpstream> StartAsync()
    {
        var server = await FakeUpstream.StartAsync();
        var instance = new FakeOAuthMcpUpstream(server);
        server.Handle = instance.HandleAsync;
        return instance;
    }

    internal string IssueCode(IReadOnlyDictionary<string, Microsoft.Extensions.Primitives.StringValues> authorizeQuery)
    {
        var code = "code-" + Guid.NewGuid().ToString("N");
        _codes[code] = new IssuedCode(
            authorizeQuery["code_challenge"].ToString(),
            authorizeQuery["redirect_uri"].ToString(),
            authorizeQuery["resource"].ToString(),
            authorizeQuery.TryGetValue("scope", out var s) ? s.ToString() : "",
            authorizeQuery["client_id"].ToString());
        return code;
    }

    private async Task HandleAsync(HttpContext http)
    {
        var path = http.Request.Path.Value ?? "";
        if (FailMetadata && (path.StartsWith("/mcp", StringComparison.Ordinal) || path.StartsWith("/.well-known/", StringComparison.Ordinal)))
        {
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        if (path == "/mcp" || path == "/mcp/v2")
        {
            if (McpReply is { } respond && http.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.Ordinal))
            {
                await respond(http);
                return;
            }
            http.Response.StatusCode = StatusCodes.Status401Unauthorized;
            http.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{Origin}/.well-known/oauth-protected-resource{path}\"";
            return;
        }
        if (path is "/.well-known/oauth-protected-resource/mcp" or "/.well-known/oauth-protected-resource/mcp/v2")
        {
            var res = path.EndsWith("/v2", StringComparison.Ordinal) ? Resource + "/v2" : Resource;
            await WriteJson(http, new
            {
                resource = res,
                authorization_servers = new[] { Issuer },
                scopes_supported = ResourceScopes
            });
            return;
        }
        if (path == "/.well-known/oauth-authorization-server/auth")
        {
            var doc = new Dictionary<string, object?>
            {
                ["issuer"] = Issuer,
                ["authorization_endpoint"] = Issuer + "/authorize",
                ["token_endpoint"] = OverrideTokenEndpoint ?? (Issuer + "/token"),
                ["code_challenge_methods_supported"] = new[] { "S256" },
                ["authorization_response_iss_parameter_supported"] = IssuerParameterSupported,
                ["token_endpoint_auth_methods_supported"] = new[] { "client_secret_basic", "client_secret_post", "none" },
                ["scopes_supported"] = OfflineAccessSupported ? new[] { "mcp.read", "mcp.write", "offline_access" } : new[] { "mcp.read", "mcp.write" }
            };
            if (SupportRevocation) doc["revocation_endpoint"] = OverrideRevocationEndpoint ?? (Issuer + "/revoke");
            await WriteJson(http, doc);
            return;
        }
        if (path == "/auth/token")
        {
            if (TokenDelay > TimeSpan.Zero) await Task.Delay(TokenDelay, http.RequestAborted);
            var form = await http.Request.ReadFormAsync(http.RequestAborted);
            if (form["grant_type"] == "refresh_token")
            {
                Interlocked.Increment(ref _refreshCalls);
                if (StallRefresh) await Task.Delay(Timeout.InfiniteTimeSpan, http.RequestAborted);
                if (RefreshStatus != 200)
                {
                    http.Response.StatusCode = RefreshStatus;
                    await WriteJson(http, new { error = "invalid_grant" });
                    return;
                }
                var previous = form["refresh_token"].ToString();
                if (!_refreshable.TryGetValue(previous, out var audience) || form["resource"] != audience ||
                    RotateRefresh && !_refreshable.TryRemove(previous, out _))
                {
                    http.Response.StatusCode = 400;
                    await WriteJson(http, new { error = "invalid_grant" });
                    return;
                }
                await IssueTokensAsync(http, audience, true);
                return;
            }
            var code = form["code"].ToString();
            var verifier = form["code_verifier"].ToString();
            var resource = form["resource"].ToString();
            var redirectUri = form["redirect_uri"].ToString();
            var auth = http.Request.Headers.Authorization.ToString();
            TokenExchanges.Enqueue(new TokenExchangeCall(code, verifier, resource, redirectUri, auth, form["client_id"].ToString()));

            if (FailTokenExchange)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJson(http, new { error = "invalid_grant", error_description = "UPSTREAM_SECRET_DETAIL_DO_NOT_LEAK" });
                return;
            }
            if (!_codes.TryRemove(code, out var issued))
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJson(http, new { error = "invalid_grant" });
                return;
            }
            var expectedChallenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            if (expectedChallenge != issued.Challenge || resource != issued.Resource || redirectUri != issued.RedirectUri)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJson(http, new { error = "invalid_grant" });
                return;
            }
            await IssueTokensAsync(http, resource, false);
            return;
        }
        if (path == "/auth/revoke")
        {
            var form = await http.Request.ReadFormAsync(http.RequestAborted);
            Revocations.Enqueue(new RevokeCall(form["token"].ToString(), form["token_type_hint"].ToString(), http.Request.Headers.Authorization.ToString()));
            if (StallRevocation) await Task.Delay(Timeout.InfiniteTimeSpan, http.RequestAborted);
            http.Response.StatusCode = FailRevocation ? StatusCodes.Status500InternalServerError : StatusCodes.Status200OK;
            return;
        }
        http.Response.StatusCode = StatusCodes.Status404NotFound;
    }

    private async Task IssueTokensAsync(HttpContext http, string resource, bool refreshing)
    {
        var seq = Interlocked.Increment(ref _tokenCounter);
        var tokens = (Access: Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), Refresh: Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        _issued[seq] = tokens;
        var payload = new Dictionary<string, object?>
        {
            ["access_token"] = tokens.Access,
            ["token_type"] = ReturnInvalidTokenType ? "MAC" : "Bearer",
            ["expires_in"] = refreshing ? 3600 : InitialLifetimeSeconds
        };
        if (!OmitRefreshToken && (!refreshing || RotateRefresh))
        {
            payload["refresh_token"] = tokens.Refresh;
            _refreshable[tokens.Refresh] = resource;
        }
        if (refreshing && InterruptRefreshResponse)
        {
            http.Response.ContentType = "application/json";
            http.Response.ContentLength = 1024;
            await http.Response.WriteAsync("{", http.RequestAborted);
            await http.Response.Body.FlushAsync(http.RequestAborted);
            http.Abort();
            return;
        }
        if (ReturnedScope is not null) payload["scope"] = ReturnedScope;
        if (BeforeTokenReply is { } before) await before();
        await WriteJson(http, payload);
    }

    private static Task WriteJson(HttpContext http, object value)
    {
        http.Response.ContentType = "application/json";
        return http.Response.WriteAsync(JsonSerializer.Serialize(value), http.RequestAborted);
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();
}
