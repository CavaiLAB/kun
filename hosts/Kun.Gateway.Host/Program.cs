using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Kun.Audit;
using Kun.Audit.Postgres;
using Kun.Configuration;
using Kun.Configuration.Platform;
using Kun.Configuration.Secrets;
using Kun.Data.Native;
using Kun.Data.Native.Postgres;
using Kun.Gateway;
using Kun.Gateway.DependencyInjection;
using Kun.Gateway.Host;
using Kun.Gateway.Shell;
using Kun.Identity.Abstractions;
using Kun.Identity.Client;
using Kun.MultiTenancy.DependencyInjection;
using Kun.Observability.Extensions;
using Kun.Plugin.Sdk;
using Kun.Runtime;
using Microsoft.AspNetCore.DataProtection;
using StackExchange.Redis;
using Yarp.ReverseProxy.Configuration;

// 内容根固定为程序所在目录（与平台宿主相同），配置源按它读 appsettings.json，见 GatewayBootstrap.CreateBuilder。
var (builder, configurationOptions) = GatewayBootstrap.CreateBuilder(args);
builder.WebHost.UseKestrelHttpsConfiguration();
var gateway = new GatewayConfiguration(Required("Gateway:IdentityIssuer"), Required("Gateway:IdentityAudience"), Required("Gateway:Issuer"),
    Required("Gateway:SigningKeyPath"), Required("Gateway:PublicKeyPath"),
    builder.Configuration.GetSection("Gateway:TrustedProxyNetworks").GetChildren().Select(item => item.Value ?? "").ToArray(),
    GatewayRouteTable.Read(builder.Configuration.GetSection("Gateway:Routes")),
    builder.Configuration.GetSection("Gateway:Clusters").GetChildren().Select(item => new GatewayCluster(item["Id"] ?? "", item["Address"] ?? "")).ToArray())
{
    RateLimits = new GatewayRateLimits
    {
        KeyPrefix = builder.Configuration["Gateway:RateLimits:KeyPrefix"] ?? "qian:gateway:rate",
        WindowSeconds = RateLimit("WindowSeconds", 60),
        IpPermitLimit = RateLimit("IpPermitLimit", 100),
        TenantPermitLimit = RateLimit("TenantPermitLimit", 100),
        UserPermitLimit = RateLimit("UserPermitLimit", 100)
    }
};
var gatewayJson = JsonSerializer.SerializeToElement(gateway, HostJson.Default.GatewayConfiguration);
gateway = GatewayHosting.ReadConfiguration(gatewayJson);
builder.Services.AddKunMultiTenancy();
builder.Services.AddKunHostObservability(key => builder.Configuration[key], "kun-gateway", isNativeAot: true);
builder.Services.AddKunConfiguration(builder.Configuration);
var auditRoles = new NativeAuditRoles(Required("Audit:TenantRole"), Required("Audit:FunctionOwner"), Required("Audit:PlatformRole"));
var auditGuard = NativeAuditStorage.ExpectedGuard(auditRoles);
NativeDataTable[] auditTables = [
    new(NativeAuditStorage.Schema, "audit_entries", NativeAuditStorage.GuardPolicy, auditGuard, auditGuard),
    new(NativeAuditStorage.Schema, "audit_chain_state", NativeAuditStorage.GuardPolicy, auditGuard, auditGuard)
];
builder.Services.AddKunNativeData(new("audit_tenant", auditRoles.TenantLogin, NativeDataAccess.Tenant,
    _ => ValueTask.FromResult(ReadCredential(Required("ConnectionFiles:Audit"))), auditTables));
builder.Services.AddKunNativeData(new("audit_platform", auditRoles.PlatformLogin!, NativeDataAccess.Platform,
    _ => ValueTask.FromResult(ReadCredential(Required("ConnectionFiles:PlatformAudit"))), auditTables));
builder.Services.AddSingleton<IProxyConfigFilter>(new GatewayProxyTimeouts(builder.Configuration.GetSection("Gateway:Clusters")));
builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(ReadCredential(Required("ConnectionFiles:Redis"))));
builder.Services.AddDataProtection().SetApplicationName("qian.gateway")
    .PersistKeysToFileSystem(new DirectoryInfo(Required("Identity:DataProtectionKeysDirectory")));
var observer = new GatewaySecretAudit();
builder.Services.AddSingleton<ISecretAccessObserver>(observer);
const string identitySecret = "secretRef://platform/identity/client-secret";
builder.Services.AddKunSecrets(new SecretResolverOptions
{
    MountRoot = Required("Identity:SecretMountRoot"),
    Bindings = [new(identitySecret, new KubernetesSecretLocation("qian", "identity", "client-secret"))],
    Policies = [new("qian.identity.client", [new("identity/*", "platform")], [new("identity/*", "platform")])]
});
builder.Services.AddKunIdentityClient(new IdentityClientOptions
{
    Authority = new Uri(gateway.IdentityIssuer),
    ClientId = Required("Identity:ClientId"),
    Resource = gateway.IdentityAudience,
    RedirectUri = new Uri(Required("Identity:RedirectUri")),
    Scopes = ["openid", "offline_access", "qian.api"],
    PathPrefix = "/auth",
    RequireHttpsMetadata = !builder.Environment.IsDevelopment(),
    RequireSecureCookies = !builder.Environment.IsDevelopment() || !string.Equals(builder.Configuration["Identity:RequireSecureCookies"], "false", StringComparison.OrdinalIgnoreCase),
    AllowedReturnPaths = ["/"],
    DefaultReturnPath = "/",
    SessionKeyPrefix = "qian:gateway:sessions:"
});
builder.Services.AddKunGatewayShell();
builder.Services.AddKunGateway(gateway, IdentityClientDefaults.SessionScheme);
// 外壳与已部署组件的远程制品（S1-DEP-011，R144 ②）：shell 组合包的静态制品随网关镜像发布，运行时配置由 ConfigMap 挂成 /app-config.json；没有给出外壳目录时不托管。
var shell = builder.Configuration["Shell:Root"] is { Length: > 0 } shellRoot ? new ShellStaticOptions
{
    Root = shellRoot,
    ConfigFile = builder.Configuration["Shell:ConfigFile"] is { Length: > 0 } shellConfig ? shellConfig : null,
    Remotes = builder.Configuration.GetSection("Shell:Remotes").GetChildren().Where(item => !string.IsNullOrEmpty(item.Value))
        .ToDictionary(item => item.Key, item => item.Value!, StringComparer.Ordinal)
} : null;
await using var app = builder.Build();
app.UseForwardedHeaders();
if (shell is not null) app.UseKunShell(shell);
app.UseRouting(); app.UseKunIdentityClient(); app.UseKunGateway();
app.MapKunIdentityClient(); app.MapKunGateway();
if (shell is not null) { app.MapKunShellBootstrap(); app.MapKunShell(shell); }
await using var loader = new PluginLoader(app.Services);
observer.Source = () => loader.GetContext("config", ScopeKey.Global);
using var dataConfig = JsonDocument.Parse("""{"connections":["audit_tenant","audit_platform"]}""");
using var identityConfig = JsonDocument.Parse(new JsonObject
{
    ["issuer"] = gateway.IdentityIssuer,
    ["clientId"] = Required("Identity:ClientId"),
    ["clientSecret"] = identitySecret
}.ToJsonString());
using var auditConfig = JsonDocument.Parse(new JsonObject
{
    ["tenantBinding"] = "audit_tenant",
    ["platformBinding"] = "audit_platform",
    ["tenantRole"] = auditRoles.TenantLogin,
    ["functionOwner"] = auditRoles.FunctionOwner,
    ["platformRole"] = auditRoles.PlatformLogin,
    ["maxAttempts"] = 6
}.ToJsonString());
// 配置组件跟随配置源：Apollo（缺省）或只读宿主配置根的 qian.config（staging 过渡形状，R150 ①）。
using var configConfig = JsonDocument.Parse(configurationOptions.UseApollo ? new JsonObject
{
    ["appId"] = Required("Apollo:AppId"),
    ["env"] = Required("Apollo:Env"),
    ["meta"] = Required("Apollo:ConfigServer:0"),
    ["namespaces"] = new JsonArray(builder.Configuration.GetSection("Apollo:Namespaces").GetChildren().Select(item => (JsonNode?)JsonValue.Create(item.Value)).ToArray())
}.ToJsonString() : "{}");
await loader.MountAsync([
    Definition("data", "qian.data.native", new NativeDataComponent(), dataConfig.RootElement, NativeDataDefinition.Key),
    configurationOptions.UseApollo
        ? Definition("config", "qian.config.apollo", new ApolloConfigurationPlugin(), configConfig.RootElement, ConfigDefinition.Key)
        : Definition("config", "qian.config", new ConfigurationPlugin(), configConfig.RootElement, ConfigDefinition.Key),
    Definition("audit", "qian.audit.native", new NativeAuditComponent(), auditConfig.RootElement, AuditDefinition.Key, CommandPolicies.AuditKey),
    Definition("identity", "qian.identity.client", new IdentityClientComponent(), identityConfig.RootElement, IdentityDefinition.Key),
    Definition("gateway", "qian.gateway", new GatewayComponent(), gatewayJson, GatewayDefinition.Key)
]);
foreach (var id in new[] { "data", "config", "audit", "identity", "gateway" })
    if (loader.GetState(id, ScopeKey.Global) != PluginState.Ready)
        throw new InvalidOperationException("gateway 依赖未就绪：" + id, loader.GetFailure(id, ScopeKey.Global));
HostLog.Ready(app.Logger, RuntimeFeature.IsDynamicCodeSupported);
// 先停止 HTTP，再按声明逆序释放 Runtime；DI 容器在最外层 finally 最后释放。
// RunAsync 会自行 Dispose 宿主，不能先于仍拥有数据库会话和配置审计泵的 loader。
await app.StartAsync();
await app.WaitForShutdownAsync();

int RateLimit(string name, int fallback)
{
    var value = builder.Configuration["Gateway:RateLimits:" + name];
    if (value is null) return fallback;
    return int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
        ? parsed : throw new InvalidOperationException("网关限流配置必须是整数。");
}

string Required(string key) => builder.Configuration[key] is { Length: > 0 } value ? value : throw new InvalidOperationException("缺少网关宿主配置：" + key);
static string ReadCredential(string path) => GatewayBootstrap.ReadCredential(path);
static PluginDefinition Definition(string id, string plugin, IKunPlugin implementation, JsonElement config, params ServiceKey[] provides) =>
    new(new PluginEntry(id, plugin, "1.0.0", ScopeKey.Global, 0, config.Clone()), implementation, provides);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(GatewayConfiguration))]
internal sealed partial class HostJson : JsonSerializerContext;

internal static partial class HostLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "qian.gateway 全部业务组件已就绪；dynamic-code={DynamicCode}")]
    internal static partial void Ready(ILogger logger, bool dynamicCode);
}

internal sealed class GatewaySecretAudit : ISecretAccessObserver
{
    internal Func<IPluginContext>? Source { get; set; }
    public async ValueTask RecordAsync(SecretAccessEvent access, CancellationToken cancellationToken = default)
    {
        var source = Source?.Invoke() ?? throw new InvalidOperationException("密钥访问审计尚未就绪。");
        if (access.TenantId is not null) throw new InvalidOperationException("网关客户端密钥仅允许平台域。");
        using var payload = JsonDocument.Parse(new JsonObject { ["reference"] = access.Reference, ["allowed"] = access.Allowed }.ToJsonString());
        var inputHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(access.Reference)));
        var trace = Activity.Current?.TraceId.ToHexString() ?? ActivityTraceId.CreateRandom().ToHexString();
        await source.Audit().AppendPlatformAsync(source, new AuditRecord(Guid.CreateVersion7(), null, "service", access.Caller, null,
            "qian.config:secret:resolve", "1.0.0", inputHash, "api", null, access.Outcome, trace, DateTimeOffset.UtcNow, payload.RootElement), cancellationToken);
    }
}
