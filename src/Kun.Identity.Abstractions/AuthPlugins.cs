using System.Text.Json.Serialization;
using Kun.Errors;
using Kun.Runtime;

namespace Kun.Identity.Abstractions;

/// <summary>可插拔登录渠道组件登记项（对应前端 <c>@jx/auth-*</c> 插件）。</summary>
/// <param name="Id">渠道标识（<c>password</c>、<c>email</c>、<c>sms</c>、<c>wechat</c>、<c>sso</c>）。</param>
/// <param name="PluginId">后端组件 ID（如 <c>kun.identity.auth.email</c>）。</param>
/// <param name="SupportsRegistration">该渠道是否承载自助注册入口（如邮箱注册）。</param>
public sealed record IdentityAuthChannelDescriptor(string Id, string PluginId, bool SupportsRegistration = false);

/// <summary>绑定当前插件上下文的登录渠道注册表（R38 注册表 seam）。</summary>
public interface IIdentityAuthChannelRegistry
{
    /// <summary>挂载一个登录渠道；返回的句柄随渠道插件卸载自动撤销。</summary>
    IDisposable Register(IdentityAuthChannelDescriptor descriptor);
    /// <summary>按渠道 ID 查找当前可见的已挂载登录渠道。</summary>
    IdentityAuthChannelDescriptor? Find(string id);
    /// <summary>列出当前已挂载的全部登录渠道。</summary>
    IReadOnlyList<IdentityAuthChannelDescriptor> List();
}

/// <summary>初始化向导提交的 PostgreSQL 连接参数。</summary>
/// <param name="Host">数据库主机名或 IP。</param>
/// <param name="Port">数据库端口（1–65535）。</param>
/// <param name="Database">数据库名称。</param>
/// <param name="Username">数据库登录名。</param>
/// <param name="Password">数据库口令。</param>
/// <param name="SslMode">TLS 模式（<c>disable</c>、<c>prefer</c>、<c>require</c>）。</param>
public sealed record IdentityBootstrapPostgres(
    [property: JsonPropertyName("host")] string Host,
    [property: JsonPropertyName("port")] int Port,
    [property: JsonPropertyName("database")] string Database,
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("password")] string? Password = null,
    [property: JsonPropertyName("sslMode")] string SslMode = "prefer")
{
    /// <inheritdoc />
    public override string ToString() => $"IdentityBootstrapPostgres({Host}:{Port}/{Database})";
}

/// <summary>初始化向导提交的 Redis 缓存连接参数。</summary>
/// <param name="Enabled">是否启用外部 Redis。</param>
/// <param name="Host">Redis 主机名或 IP。</param>
/// <param name="Port">Redis 端口（1–65535）。</param>
/// <param name="Password">可选口令。</param>
/// <param name="Database">可选逻辑库编号。</param>
/// <param name="UseTls">是否启用 TLS。</param>
public sealed record IdentityBootstrapRedis(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("host")] string Host,
    [property: JsonPropertyName("port")] int Port,
    [property: JsonPropertyName("password")] string? Password = null,
    [property: JsonPropertyName("database")] int? Database = null,
    [property: JsonPropertyName("useTls")] bool? UseTls = null)
{
    /// <inheritdoc />
    public override string ToString() => $"IdentityBootstrapRedis(enabled={Enabled},{Host}:{Port})";
}

/// <summary>集群初始化插件提交的对象存储（S3 / RustFS）配置。</summary>
/// <param name="Provider">存储类型（<c>s3</c> 或 <c>rustfs</c>）。</param>
/// <param name="EndpointUrl">HTTP/HTTPS 端点地址。</param>
/// <param name="Region">存储区域。</param>
/// <param name="Bucket">存储桶名。</param>
/// <param name="AccessKeyId">访问密钥 ID。</param>
/// <param name="SecretAccessKey">私有访问密钥。</param>
/// <param name="ForcePathStyle">是否启用路径风格寻址。</param>
public sealed record IdentityBootstrapObjectStorage(
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("endpointUrl")] string EndpointUrl,
    [property: JsonPropertyName("region")] string Region,
    [property: JsonPropertyName("bucket")] string Bucket,
    [property: JsonPropertyName("accessKeyId")] string AccessKeyId,
    [property: JsonPropertyName("secretAccessKey")] string SecretAccessKey,
    [property: JsonPropertyName("forcePathStyle")] bool ForcePathStyle = true)
{
    /// <inheritdoc />
    public override string ToString() => $"IdentityBootstrapObjectStorage({Provider},{EndpointUrl}/{Bucket})";
}

/// <summary>初始化向导提交的站点与本地数据目录配置。</summary>
/// <param name="SystemName">系统显示名称。</param>
/// <param name="EnterpriseName">可选初始企业名。</param>
/// <param name="PublicOrigin">可选外部访问源地址。</param>
/// <param name="DataDirectory">单机本地数据目录。</param>
public sealed record IdentityBootstrapSite(
    [property: JsonPropertyName("systemName")] string SystemName,
    [property: JsonPropertyName("enterpriseName")] string? EnterpriseName = null,
    [property: JsonPropertyName("publicOrigin")] string? PublicOrigin = null,
    [property: JsonPropertyName("dataDirectory")] string? DataDirectory = null);

/// <summary>集群初始化插件提交的集群签发地址、可信反向代理网段与 K3s 接入配置。</summary>
/// <param name="IssuerUrl">外部 HTTPS 签发地址。</param>
/// <param name="TrustedProxyCidrs">可信反向代理网段 CIDR 列表。</param>
/// <param name="K3sEnabled">是否启用 K3s API 预设接入。</param>
/// <param name="K3sApiServerUrl">可选 K3s API Server HTTPS 地址。</param>
/// <param name="K3sNamespace">可选默认工作负载命名空间。</param>
public sealed record IdentityBootstrapCluster(
    [property: JsonPropertyName("issuerUrl")] string IssuerUrl,
    [property: JsonPropertyName("trustedProxyCidrs")] IReadOnlyList<string>? TrustedProxyCidrs = null,
    [property: JsonPropertyName("k3sEnabled")] bool K3sEnabled = false,
    [property: JsonPropertyName("k3sApiServerUrl")] string? K3sApiServerUrl = null,
    [property: JsonPropertyName("k3sNamespace")] string? K3sNamespace = null);

/// <summary>单机或集群初始化形态插件汇总提交的基础设施引导载荷。</summary>
/// <param name="Profile">形态标识（<c>standalone</c> 或 <c>cluster</c>）。</param>
/// <param name="Postgres">PostgreSQL 数据库连接配置。</param>
/// <param name="Redis">Redis 缓存连接配置。</param>
/// <param name="Storage">对象存储连接配置。</param>
/// <param name="Site">站点与本地数据目录配置。</param>
/// <param name="Cluster">集群网络与 K3s 接入配置。</param>
public sealed record IdentityBootstrapPayload(
    [property: JsonPropertyName("profile")] string Profile,
    [property: JsonPropertyName("postgres")] IdentityBootstrapPostgres? Postgres = null,
    [property: JsonPropertyName("redis")] IdentityBootstrapRedis? Redis = null,
    [property: JsonPropertyName("storage")] IdentityBootstrapObjectStorage? Storage = null,
    [property: JsonPropertyName("site")] IdentityBootstrapSite? Site = null,
    [property: JsonPropertyName("cluster")] IdentityBootstrapCluster? Cluster = null)
{
    /// <inheritdoc />
    public override string ToString() => $"IdentityBootstrapPayload(profile={Profile})";
}

/// <summary>单机或集群首次初始化形态插件协议。</summary>
public interface IIdentitySetupProfile
{
    /// <summary>形态标识（如 <c>standalone</c>、<c>cluster</c>）。</summary>
    string Id { get; }
    /// <summary>后端组件 ID（如 <c>kun.identity.setup.standalone</c>）。</summary>
    string PluginId { get; }
    /// <summary>形态显示名称。</summary>
    string DisplayName { get; }
    /// <summary>校验引导配置必填项与安全约束；不合法时抛出 <see cref="ErrorException"/>（<c>INPUT_INVALID</c>）。</summary>
    void Validate(IdentityBootstrapPayload payload);
}

/// <summary>绑定当前插件上下文的首次初始化部署形态注册表。</summary>
public interface IIdentitySetupProfileRegistry
{
    /// <summary>挂载一个初始化部署形态；返回的句柄随插件卸载自动撤销。</summary>
    IDisposable Register(IIdentitySetupProfile profile);
    /// <summary>按形态 ID 查找已挂载的初始化部署形态。</summary>
    IIdentitySetupProfile? Find(string id);
    /// <summary>列出当前已挂载的全部初始化部署形态。</summary>
    IReadOnlyList<IIdentitySetupProfile> List();
}

internal sealed class PluginAuthChannelRegistry(IPluginContext context) : IIdentityAuthChannelRegistry
{
    public IDisposable Register(IdentityAuthChannelDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (string.IsNullOrWhiteSpace(descriptor.Id) || string.IsNullOrWhiteSpace(descriptor.PluginId))
            throw new ErrorException(new Error(PlatformErrors.InputInvalid));
        return context.Provide(IdentityDefinition.AuthChannelsKey, descriptor.Id, descriptor);
    }

    public IdentityAuthChannelDescriptor? Find(string id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : context.TryInject<IdentityAuthChannelDescriptor>(new ServiceKey(IdentityDefinition.AuthChannelsKey.Name + ":" + id));

    public IReadOnlyList<IdentityAuthChannelDescriptor> List() =>
        [.. context.List(IdentityDefinition.AuthChannelsKey)
            .Select(item => item.Value)
            .OfType<IdentityAuthChannelDescriptor>()
            .OrderBy(item => item.Id, StringComparer.Ordinal)];
}

internal sealed class PluginSetupProfileRegistry(IPluginContext context) : IIdentitySetupProfileRegistry
{
    public IDisposable Register(IIdentitySetupProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(profile.PluginId))
            throw new ErrorException(new Error(PlatformErrors.InputInvalid));
        return context.Provide(IdentityDefinition.SetupProfilesKey, profile.Id, profile);
    }

    public IIdentitySetupProfile? Find(string id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : context.TryInject<IIdentitySetupProfile>(new ServiceKey(IdentityDefinition.SetupProfilesKey.Name + ":" + id));

    public IReadOnlyList<IIdentitySetupProfile> List() =>
        [.. context.List(IdentityDefinition.SetupProfilesKey)
            .Select(item => item.Value)
            .OfType<IIdentitySetupProfile>()
            .OrderBy(item => item.Id, StringComparer.Ordinal)];
}
