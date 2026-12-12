using System.Text.Json;
using System.Text.RegularExpressions;
using Kun.EntityFrameworkCore;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Kun.Identity.Abstractions;
using Kun.Runtime;
using Kun.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using StackExchange.Redis;
using static OpenIddict.Abstractions.OpenIddictConstants;
using ProtocolErrors = OpenIddict.Abstractions.OpenIddictConstants.Errors;

namespace Kun.Identity.Server;

/// <summary>ASP.NET Core 宿主的协议装配；Data 上下文与账号 Cookie scheme 由宿主组合。</summary>
public static class IdentityServerHosting
{
    /// <summary>配置协议库；不会自行迁移数据库、创建账号或挂载组件。</summary>
    public static IServiceCollection AddKunIdentityServer(this IServiceCollection services, IdentityServerOptions options, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(services); ArgumentNullException.ThrowIfNull(options); ArgumentNullException.ThrowIfNull(environment);
        Validate(options, environment);
        var catalog = new IdentityClientCatalog(options);
        services.AddSingleton(options); services.AddSingleton(catalog); services.AddSingleton<IdentityProtocolGate>(); services.AddSingleton<IdentityAccountGate>();
        AddConnections(services, options);
        services.AddSingleton<NotificationPushHub>();
        WechatSignInHosting.Add(services);
        services.AddHostedService<IdentityBackchannelWorker>();
        // 会话中心：Redis 索引可选——宿主登记了 IConnectionMultiplexer 才启用，否则完全由 PostgreSQL 承担；后台处理器负责吊销旁路与租户状态对账。
        services.AddSingleton<SessionSignal>();
        services.AddSingleton<ISessionIndex>(sp => sp.GetService<IConnectionMultiplexer>() is { } redis
            ? new RedisSessionIndex(redis, sp.GetRequiredService<ILoggerFactory>().CreateLogger("Kun.Identity.SessionIndex")) : NoSessionIndex.Instance);
        services.AddHostedService<IdentitySessionProcessor>();
        services.AddHttpClient("Kun.Identity.Backchannel", client => client.Timeout = TimeSpan.FromSeconds(5))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddAntiforgery(); services.AddKunErrors();
        // 协议库的 Trace 会打印令牌，Hosting 的请求日志会打印 id_token_hint 查询串；保留警告及以上诊断。
        services.AddLogging(logging => logging.AddFilter("OpenIddict", LogLevel.Warning)
            .AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning));
        services.AddOpenIddict().AddCore(core => core.DisableEntityCaching().UseEntityFrameworkCore().UseDbContext<IdentityDbContext>())
            .AddServer(server =>
            {
                server.SetIssuer(options.Issuer).SetAuthorizationEndpointUris("/connect/authorize").SetTokenEndpointUris("/connect/token")
                    .SetUserInfoEndpointUris("/connect/userinfo").SetRevocationEndpointUris("/connect/revocation")
                    .SetIntrospectionEndpointUris("/connect/introspection").SetEndSessionEndpointUris("/connect/logout");
                server.AllowAuthorizationCodeFlow().AllowRefreshTokenFlow().AllowClientCredentialsFlow().RequireProofKeyForCodeExchange();
                server.Configure(configuration => configuration.CodeChallengeMethods.Remove(CodeChallengeMethods.Plain));
                // 发现文档的 prompt_values_supported 不列 consent：要不要确认由客户端类型决定（公开客户端每次都问），不由请求指定，授权端点对 prompt=consent
                // 照旧回 interaction_required。只改发现文档，不动协议库对请求的校验，否则这个值会在到达授权端点以前被当成不认识的参数拒掉。
                server.AddEventHandler<OpenIddictServerEvents.HandleConfigurationRequestContext>(handler => handler
                    .SetOrder(OpenIddictServerHandlers.Discovery.AttachPromptValues.Descriptor.Order + 1)
                    .UseInlineHandler(context => { context.PromptValues.Remove(PromptValues.Consent); return ValueTask.CompletedTask; }));
                // 发现文档公布带密钥的客户端结束账号会话的端点（Kun 私有的元数据）：依赖方读到它才走这条路，读不到（旧版本的身份服务）就只退自己的会话。
                // 地址与标准的结束会话端点同一个前缀，取协议库已经算好的那个地址来拼，发行方带路径时也对。
                server.AddEventHandler<OpenIddictServerEvents.HandleConfigurationRequestContext>(handler => handler
                    .SetOrder(OpenIddictServerHandlers.Discovery.AttachEndpoints.Descriptor.Order + 1)
                    .UseInlineHandler(context =>
                    {
                        if (context.EndSessionEndpoint is { } logout) context.Metadata[IdentityClientSessionEnd.Metadata] = new Uri(logout, "session/end").AbsoluteUri;
                        return ValueTask.CompletedTask;
                    }));
                server.SetAccessTokenLifetime(TimeSpan.FromMinutes(15)).SetAuthorizationCodeLifetime(TimeSpan.FromMinutes(5))
                    .SetRefreshTokenLifetime(TimeSpan.FromDays(14)).SetRefreshTokenReuseLeeway(TimeSpan.Zero);
                server.RegisterScopes(options.Clients.SelectMany(client => client.Application.Permissions)
                    .Where(permission => permission.StartsWith(Permissions.Prefixes.Scope, StringComparison.Ordinal))
                    .Select(permission => permission[Permissions.Prefixes.Scope.Length..])
                    .Concat([Scopes.OpenId, Scopes.Profile, Scopes.Email, Scopes.OfflineAccess, "kun.api"])
                    .Distinct(StringComparer.Ordinal).ToArray());
                // RFC 8707 resource 的两层检查。OpenIddict 自带的第一层拿请求原文去比 RegisterResources 登记项的 AbsoluteUri：只有主机的标识
                // （如 https://api.kun.test，也是 MCP 推荐的不带结尾斜杠写法）规范化后多一个 /，永远对不上（ID2190）。所以关掉它、不再登记，
                // 由本包在同一位置按该客户端的白名单逐字比较，越界报 invalid_target。第二层仍是 OpenIddict 的客户端 rsrc: 权限（ID2192），
                // 只由各自的 Resources 推导，随描述符镜像进 OpenIddict 应用。
                server.DisableResourceValidation();
                foreach (var client in options.Clients) client.Application.Permissions.UnionWith(client.Resources.Select(resource => Permissions.Prefixes.Resource + resource));
                server.AddEventHandler<OpenIddictServerEvents.ValidateAuthorizationRequestContext>(handler => handler
                    .SetOrder(OpenIddictServerHandlers.Authentication.ValidateResources.Descriptor.Order)
                    .UseInlineHandler(context => RejectForeignResources(context, context.Request, catalog)));
                // 令牌端点排在客户端认证之后：未认证的调用方不能借它试探某个客户端登记了哪些资源。
                server.AddEventHandler<OpenIddictServerEvents.ValidateTokenRequestContext>(handler => handler
                    .SetOrder(OpenIddictServerHandlers.Exchange.ValidateAuthentication.Descriptor.Order + 500)
                    .UseInlineHandler(context => RejectForeignResources(context, context.Request, catalog)));
                // 公开客户端吊销自己的刷新令牌（退出登录）时，先结束它自己那份账号会话，再由协议库吊销令牌本身；带密钥的客户端与别的令牌照旧只吊销令牌。
                server.AddEventHandler<OpenIddictServerEvents.HandleRevocationRequestContext>(handler => handler
                    .SetOrder(OpenIddictServerHandlers.Revocation.RevokeToken.Descriptor.Order - 500)
                    .UseInlineHandler(context => IdentityClientSessions.EndOnRevocationAsync(context, catalog)));
                foreach (var certificate in options.SigningCertificates) server.AddSigningCertificate(certificate);
                foreach (var certificate in options.EncryptionCertificates) server.AddEncryptionCertificate(certificate);
                // access token 可由 RP 使用 JWKS 验签；授权码与 refresh token 继续强制加密。
                server.DisableAccessTokenEncryption();
                server.AddEventHandler<OpenIddictServerEvents.GenerateTokenContext>(handler => handler
                    .SetOrder(OpenIddictServerHandlers.Protection.AttachTokenMetadata.Descriptor.Order + 100)
                    .UseInlineHandler(context =>
                    {
                        // ClaimsIdentity 的 JSON_NULL 经 IdentityModel Subject 序列化会退化为空字符串；显式写入 payload 的 JSON null。
                        if (context.TokenType == TokenTypeIdentifiers.AccessToken && context.Principal.HasClaim(claim => claim.Type == "tenant_id" && claim.ValueType == JsonClaimValueTypes.JsonNull))
                        {
                            var subject = context.SecurityTokenDescriptor.Subject!;
                            foreach (var claim in subject.FindAll("tenant_id").ToArray()) subject.RemoveClaim(claim);
                            context.SecurityTokenDescriptor.Claims!["tenant_id"] = null!;
                        }
                        return ValueTask.CompletedTask;
                    }));
                var aspnet = server.UseAspNetCore().EnableAuthorizationEndpointPassthrough().EnableTokenEndpointPassthrough()
                    .EnableUserInfoEndpointPassthrough().EnableEndSessionEndpointPassthrough();
                if (options.AllowLoopbackHttp) aspnet.DisableTransportSecurityRequirement();
            });
        return services;
    }

    /// <summary>必须在 UseAuthentication 前安装；卸载组件后协议面返回 404。</summary>
    public static IApplicationBuilder UseKunIdentityServer(this IApplicationBuilder app)
    {
        app.UseKunErrors();
        return app.Use(async (http, next) =>
        {
            var accountApi = http.Request.Path.StartsWithSegments(IdentityAccountEndpoints.Prefix) || http.Request.Path.StartsWithSegments(IdentityDirectoryEndpoints.Prefix);
            if (accountApi || http.Request.Path.StartsWithSegments("/connect") || http.Request.Path.StartsWithSegments("/.well-known"))
            {
                http.Response.Headers.CacheControl = "no-store"; http.Response.Headers.Pragma = "no-cache";
                http.Response.Headers.XContentTypeOptions = "nosniff"; http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; form-action 'self'; frame-ancestors 'none'";
                http.Response.Headers["Referrer-Policy"] = "no-referrer";
                if (!http.RequestServices.GetRequiredService<IdentityProtocolGate>().Active ||
                    accountApi && http.RequestServices.GetRequiredService<IdentityAccountGate>().Service is null) { http.Response.StatusCode = 404; return; }
                var catalog = http.RequestServices.GetService<IdentityClientCatalog>();
                if (catalog is not null && http.Request.Headers.Origin is [{ Length: > 0 } rawOrigin] &&
                    catalog.IsAllowedCorsOrigin(http.Request.Path, rawOrigin, out var allowedOrigin))
                {
                    http.Response.Headers.AccessControlAllowOrigin = allowedOrigin;
                    http.Response.Headers.Vary = "Origin";
                    if (Microsoft.AspNetCore.Http.HttpMethods.IsOptions(http.Request.Method))
                    {
                        http.Response.Headers.AccessControlAllowMethods = "GET, POST, OPTIONS";
                        http.Response.Headers.AccessControlAllowHeaders = "Authorization, Content-Type";
                        http.Response.Headers.AccessControlMaxAge = "600";
                        http.Response.StatusCode = 204;
                        return;
                    }
                }
            }
            await next(http).ConfigureAwait(false);
        });
    }

    // 连接器代持授权（ADR-025）的登记、出网组件、元数据核对与后台收回处理器。登记从宿主配置的 Identity:Connections:Connectors 读，
    // 宿主启动时读一次（排在其他后台服务之前），只校验字段、不访问对方，不合规宿主起不来；出网组件每个连接器一个连接池；核对的结果缓存在进程里。
    private static void AddConnections(IServiceCollection services, IdentityServerOptions options)
    {
        ConnectionBrokerLogFilter.Add(services);
        services.AddSingleton(sp => ConnectorRegistry.Read(sp.GetService<IConfiguration>(), options.AllowLoopbackHttp));
        services.AddHostedService<ConnectorRegistryCheck>();
        services.AddSingleton(sp => new ConnectorEgress(sp.GetRequiredService<ConnectorRegistry>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger(ConnectorEgress.LogCategory)));
        services.AddSingleton(sp => new ConnectorMetadataService(sp.GetRequiredService<ConnectorRegistry>(), sp.GetRequiredService<ConnectorEgress>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger(ConnectorEgress.LogCategory), sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton(sp => new McpStdioRunnerClient(sp.GetService<IConfiguration>()));
        services.AddSingleton<ConnectionRevocationSignal>();
        services.AddHostedService<ConnectionRevocationWorker>();
    }

    // resource 的第一层：请求里的每一项都须逐字命中该客户端的白名单（不做 URI 规范化），否则整个请求 invalid_target。
    private static ValueTask RejectForeignResources(OpenIddictServerEvents.BaseValidatingContext context, OpenIddictRequest request, IdentityClientCatalog catalog)
    {
        var resources = request.GetResources();
        if (resources.IsEmpty) return ValueTask.CompletedTask;
        var client = catalog.Find(request.ClientId);
        if (client is null || resources.Any(resource => !client.Resources.Contains(resource, StringComparer.Ordinal)))
            context.Reject(ProtocolErrors.InvalidTarget, "One of the specified 'resource' parameters is not allowed for this client.");
        return ValueTask.CompletedTask;
    }

    private static readonly Regex DeviceTypePattern = new(@"\A[a-z][a-z0-9_-]{0,15}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static void Validate(IdentityServerOptions options, IHostEnvironment environment)
    {
        var insecure = options.AllowLoopbackHttp && environment.IsDevelopment() && options.Issuer.IsAbsoluteUri && options.Issuer.IsLoopback;
        if (!options.Issuer.IsAbsoluteUri || options.Issuer.UserInfo.Length != 0 || options.Issuer.Query.Length != 0 || options.Issuer.Fragment.Length != 0 ||
            (options.Issuer.Scheme != "https" && !(insecure && options.Issuer.Scheme == "http")) || options.AllowLoopbackHttp && !insecure ||
            string.IsNullOrWhiteSpace(options.SignInScheme) || options.SigningCertificates.Count == 0 || options.EncryptionCertificates.Count == 0 ||
            options.SigningCertificates.Concat(options.EncryptionCertificates).Any(certificate => !certificate.HasPrivateKey || certificate.PublicKey.Oid.Value != "1.2.840.113549.1.1.1") ||
            options.Clients.Select(client => client.Application.ClientId).Distinct(StringComparer.Ordinal).Count() != options.Clients.Count)
            throw new ArgumentException("身份服务的 issuer、密钥或客户端配置无效。", nameof(options));
        options.Accounts.Validate();
        if (!IdentityAccountOptions.IsLocalPath(options.ConsentPath) || options.ConsentPath.IndexOfAny(['?', '#']) >= 0)
            throw new ArgumentException("ConsentPath 必须是不含查询串与片段的同源相对路径。", nameof(options));
        foreach (var client in options.Clients)
        {
            var descriptor = client.Application;
            if (string.IsNullOrWhiteSpace(descriptor.ClientId) || descriptor.ClientType is not (ClientTypes.Public or ClientTypes.Confidential) ||
                descriptor.ClientType == ClientTypes.Confidential && string.IsNullOrWhiteSpace(descriptor.ClientSecret) ||
                descriptor.Permissions.Contains(Permissions.GrantTypes.ClientCredentials) && descriptor.ClientType != ClientTypes.Confidential ||
                !DeviceTypePattern.IsMatch(client.DeviceType ?? "") || client.TenantId == Guid.Empty || client.Resources.Count == 0 || client.Resources.Any(resource => !Uri.TryCreate(resource, UriKind.Absolute, out var uri) || uri.Fragment.Length != 0) ||
                descriptor.Permissions.Any(permission => permission.StartsWith(Permissions.Prefixes.Resource, StringComparison.Ordinal) &&
                    !client.Resources.Contains(permission[Permissions.Prefixes.Resource.Length..], StringComparer.Ordinal)) ||
                client.BackchannelLogoutUri is { } callback && (!callback.IsAbsoluteUri || callback.UserInfo.Length != 0 || callback.Fragment.Length != 0 || callback.Query.Length != 0 ||
                    callback.Scheme != "https" && !(insecure && callback.IsLoopback && callback.Scheme == "http")))
                throw new ArgumentException("客户端必须具有受信类型、精确受众及安全后通道地址。", nameof(options));
            // 同意类型跟着客户端类型走，不是可以另配的选项：公开客户端的每一次授权请求都要人确认（RFC 8252 §8.6），登记为 explicit；
            // 机密客户端是宿主确认过的官方客户端，登记为 implicit。授权端点按客户端类型判要不要确认，这里只保证登记写的与实际一致。
            if (descriptor.ConsentType != (descriptor.ClientType == ClientTypes.Public ? ConsentTypes.Explicit : ConsentTypes.Implicit))
                throw new ArgumentException("公开客户端的同意类型必须登记为 explicit（它的每一次授权请求都要人确认），机密客户端必须登记为 implicit。", nameof(options));
            // 本机回环回调（RFC 8252 §7.3）：协议库只对标为 native 的应用放宽回环回调的端口——登记时不写端口，请求里可带任意端口；它认 localhost 也算回环，
            // 机密客户端标了 native 也照样放宽。所以只许公开客户端标 native，且它的回调与退出回跳只能是 127.0.0.1 或 [::1] 上的 http 地址；
            // 其余客户端与地址照旧逐字比对。
            if (descriptor.ApplicationType is not (null or ApplicationTypes.Web or ApplicationTypes.Native) ||
                descriptor.ApplicationType == ApplicationTypes.Native && (descriptor.ClientType != ClientTypes.Public ||
                    descriptor.RedirectUris.Concat(descriptor.PostLogoutRedirectUris).Any(uri => !IsLoopbackCallback(uri))))
                throw new ArgumentException("只有公开客户端可以标为本机应用（native），它的回调只能是 http://127.0.0.1 或 http://[::1] 上不带用户信息、查询串与片段的地址。", nameof(options));
        }
    }

    // 回环 IP 字面量上的 http 地址：主机是 127.0.0.1 或 [::1]（不是 localhost，也不是 127.0.0.0/8 里别的地址），不带用户信息、查询串与片段；端口可写可不写。
    private static bool IsLoopbackCallback(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttp && uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 &&
        uri.Host is "127.0.0.1" or "[::1]" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
}

/// <summary>
/// Identity Provider 的可撤销挂载。无参构造使用内置的 Person / Membership 账号模型与统一登录流水线（需要 Data 与 Tenancy）；
/// 传入 <see cref="IIdentityService"/> 则由宿主自带账号服务，本组件只承担协议面。
/// </summary>
public sealed class IdentityServerPlugin : IKunPlugin
{
    private readonly IIdentityService? _accounts;
    private readonly Func<IPluginContext, CancellationToken, ValueTask<ConnectionSecretAccess>>? _connections;

    /// <summary>内置账号模型，从宿主私有工厂获取连接器凭据访问端口。</summary>
    public IdentityServerPlugin(Func<IPluginContext, CancellationToken, ValueTask<ConnectionSecretAccess>> connections) =>
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));

    /// <summary>内置账号模型：账号表、统一登录流水线、成员开户与用户计数端口一并提供。</summary>
    public IdentityServerPlugin() { }

    /// <summary>宿主自带账号服务；账号流水线由 IDP-003 之外的实现承担。</summary>
    public IdentityServerPlugin(IIdentityService accounts) => _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));

    /// <inheritdoc />
    public IReadOnlyList<ServiceKey> Inject => _accounts is null ? [DataDefinition.Key, TenancyDefinition.Key] : [DataDefinition.Key];

    /// <inheritdoc />
    public async ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var options = ctx.Services.GetRequiredService<IdentityServerOptions>();
        if (ctx.Scope != ScopeKey.Global || config.ValueKind != JsonValueKind.Object || config.EnumerateObject().Count() != 1 ||
            !config.TryGetProperty("issuer", out var issuer) || issuer.ValueKind != JsonValueKind.String || issuer.GetString() != options.Issuer.AbsoluteUri)
            throw new ErrorException(new Error(PlatformErrors.InputInvalid));
        await using var scope = ctx.Services.CreateAsyncScope();
        var gate = ctx.Services.GetRequiredService<IdentityProtocolGate>();
        if (gate.Active) throw new InvalidOperationException("同一宿主只允许一个 Identity Server。");
        var database = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await database.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended('kun.identity:clients', 0))", ct).ConfigureAwait(false);
        var applications = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
        foreach (var client in options.Clients)
        {
            var existing = await applications.FindByClientIdAsync(client.Application.ClientId!, ct).ConfigureAwait(false);
            if (existing is null) await applications.CreateAsync(client.Application, ct).ConfigureAwait(false);
            else await applications.UpdateAsync(existing, client.Application, ct).ConfigureAwait(false);
        }
        await MirrorClientsAsync(database, options, ct).ConfigureAwait(false);
        await ctx.Services.GetRequiredService<IdentityClientCatalog>().LoadFromDatabaseAsync(database, applications, ct).ConfigureAwait(false);
        await ctx.Services.GetRequiredService<ConnectorRegistry>().LoadManagedFromDatabaseAsync(database, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        IIdentityService service;
        var accountGate = ctx.Services.GetRequiredService<IdentityAccountGate>();
        if (_accounts is null)
        {
            if (accountGate.Service is not null) throw new InvalidOperationException("同一宿主只允许一个 Identity Server。");
            var ports = _connections is null ? null : await _connections(ctx, ct).ConfigureAwait(false);
            var built = new IdentityAccountService(ctx, options, ports);
            await built.Weaver.LoadAllAsync(ct).ConfigureAwait(false);
            service = built;
            var errorCatalog = ctx.Services.GetRequiredService<ErrorCatalog>();
            ctx.Effect(IdentityErrors.Register(errorCatalog));
            ctx.Effect(IdentityAppPermissionEndpoints.RegisterErrors(errorCatalog));
            ctx.Provide<IIdentityAccounts>(IdentityDefinition.AccountsKey, built.Accounts);
            ctx.Provide<IIdentityDirectory>(IdentityDefinition.DirectoryKey, built.Directory);
            var disable = new DirectoryDisableCapability(ctx, built);
            ctx.Effect(disable.Dispose);
            ctx.Services.GetService<Kun.Plugin.Sdk.ICapabilityContractCheck>()?.Check(disable.Contract);
            ctx.Provide<Kun.Plugin.Sdk.IExecutableCapability>(Kun.Plugin.Sdk.CapabilityBindingRegistration.Key, disable.Contract.Id, disable);
            var add = new DirectoryAddCapability(ctx, built);
            ctx.Effect(add.Dispose);
            ctx.Services.GetService<Kun.Plugin.Sdk.ICapabilityContractCheck>()?.Check(add.Contract);
            ctx.Provide<Kun.Plugin.Sdk.IExecutableCapability>(Kun.Plugin.Sdk.CapabilityBindingRegistration.Key, add.Contract.Id, add);
            ctx.Provide<ISignInPipeline>(IdentityDefinition.SignInKey, built.SignIn);
            ctx.Provide<IAuthenticatorFactorRegistry>(IdentityDefinition.FactorsKey, built.SignIn.Factors);
            ctx.Provide<ITenantMembershipProvisioner>(TenantProvisioning.MembershipKey, built.Memberships);
            ctx.Provide<ITenantUserCounter>(TenantSettings.UserCounterKey, built.Memberships);
            accountGate.Service = built; ctx.Effect(() => { accountGate.Service = null; });
            // 卸载按登记的逆序执行：先排空后台工作（连接收回、吊销旁路、租户对账），再释放服务；Data 的会话随后才会被释放。
            ctx.Effect(built); ctx.Effect(built.Sessions.CloseAsync); ctx.Effect(built.Connections.CloseAsync);
        }
        else service = _accounts;
        ctx.Provide(IdentityDefinition.Key, service);
        gate.Active = true; ctx.Effect(() => { gate.Active = false; });
    }

    // Client 实体是可信配置的镜像，另记 Kun 的类型、端类型与归属；OpenIddict 应用仍是协议侧的事实来源。
    private static async Task MirrorClientsAsync(IdentityDbContext database, IdentityServerOptions options, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var client in options.Clients)
        {
            var application = client.Application; var id = application.ClientId!;
            var machine = application.Permissions.Contains(Permissions.GrantTypes.ClientCredentials) && !application.Permissions.Contains(Permissions.GrantTypes.AuthorizationCode);
            var type = machine ? "machine" : application.ClientType == ClientTypes.Public ? "public" : "confidential";
            var scopes = application.Permissions.Where(p => p.StartsWith(Permissions.Prefixes.Scope, StringComparison.Ordinal)).Select(p => p[Permissions.Prefixes.Scope.Length..]).Order(StringComparer.Ordinal).ToArray();
            var row = await database.Clients.SingleOrDefaultAsync(c => c.ClientId == id, ct).ConfigureAwait(false);
            if (row is null) database.Clients.Add(row = new ClientRow { ClientId = id, CreatedAt = now });
            row.Type = type; row.DeviceType = client.DeviceType; row.TenantId = client.TenantId?.ToString("D"); row.PluginId = client.PluginId; row.Status = "active"; row.UpdatedAt = now;
            row.RedirectUris = JsonSerializer.Serialize(application.RedirectUris.Select(uri => uri.OriginalString).Order(StringComparer.Ordinal).ToArray());
            row.Scopes = JsonSerializer.Serialize(scopes); row.Resources = JsonSerializer.Serialize(client.Resources.Order(StringComparer.Ordinal).ToArray());
        }
        await database.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
internal sealed class IdentityProtocolGate
{
    private int _active;
    internal bool Active { get => Volatile.Read(ref _active) == 1; set => Volatile.Write(ref _active, value ? 1 : 0); }
}

/// <summary>内置账号服务的可撤销句柄；卸载组件后账号接口返回 404，协议端点也不再做会话校验。</summary>
internal sealed class IdentityAccountGate
{
    private IdentityAccountService? _service;
    internal IdentityAccountService? Service { get => Volatile.Read(ref _service); set => Volatile.Write(ref _service, value); }
}
