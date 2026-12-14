using System.Net;
using System.Text.Json;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Kun.Plugin.Sdk;
using Kun.Runtime;

namespace Kun.Identity.Server;

/// <summary>首次安装与登录初始化向导协调组件（对应前端 <c>@jx/auth-setup</c>）。</summary>
[KunPlugin("kun.identity.setup")]
[KunConfigSchema(IdentityExtensionSchemas.EmptyObject)]
public sealed class IdentitySetupComponent : IKunPlugin
{
    /// <inheritdoc />
    public IReadOnlyList<ServiceKey> Inject => [];

    /// <inheritdoc />
    public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (ctx.Scope != ScopeKey.Global) throw new ErrorException(new Error(PlatformErrors.InputInvalid));
        IdentityExtensionSchemas.RequireEmptyConfig(config);
        ctx.Provide(IdentityDefinition.SetupKey, IdentitySetupMarker.Instance);
        return ValueTask.CompletedTask;
    }

    private sealed class IdentitySetupMarker
    {
        internal static readonly IdentitySetupMarker Instance = new();
    }
}

/// <summary>单机部署初始化形态组件（对应前端 <c>@jx/auth-setup-standalone</c>）。</summary>
[KunPlugin("kun.identity.setup.standalone")]
[KunConfigSchema(IdentityExtensionSchemas.EmptyObject)]
[Contributes(typeof(IdentityDefinition), nameof(IdentityDefinition.SetupProfilesKey), StandaloneProfile.ProfileId)]
public sealed class StandaloneSetupProfileComponent : IKunPlugin
{
    /// <inheritdoc />
    public IReadOnlyList<ServiceKey> Inject => [IdentityDefinition.SetupKey];

    /// <inheritdoc />
    public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (ctx.Scope != ScopeKey.Global) throw new ErrorException(new Error(PlatformErrors.InputInvalid));
        IdentityExtensionSchemas.RequireEmptyConfig(config);
        ctx.Provide<IIdentitySetupProfile>(IdentityDefinition.SetupProfilesKey, StandaloneProfile.ProfileId, StandaloneProfile.Instance);
        return ValueTask.CompletedTask;
    }
}

/// <summary>集群高可用部署初始化形态组件（对应前端 <c>@jx/auth-setup-cluster</c>）。</summary>
[KunPlugin("kun.identity.setup.cluster")]
[KunConfigSchema(IdentityExtensionSchemas.EmptyObject)]
[Contributes(typeof(IdentityDefinition), nameof(IdentityDefinition.SetupProfilesKey), ClusterProfile.ProfileId)]
public sealed class ClusterSetupProfileComponent : IKunPlugin
{
    /// <inheritdoc />
    public IReadOnlyList<ServiceKey> Inject => [IdentityDefinition.SetupKey];

    /// <inheritdoc />
    public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (ctx.Scope != ScopeKey.Global) throw new ErrorException(new Error(PlatformErrors.InputInvalid));
        IdentityExtensionSchemas.RequireEmptyConfig(config);
        ctx.Provide<IIdentitySetupProfile>(IdentityDefinition.SetupProfilesKey, ClusterProfile.ProfileId, ClusterProfile.Instance);
        return ValueTask.CompletedTask;
    }
}

internal sealed class StandaloneProfile : IIdentitySetupProfile
{
    internal const string ProfileId = "standalone";
    internal static readonly StandaloneProfile Instance = new();

    public string Id => ProfileId;
    public string PluginId => "kun.identity.setup.standalone";
    public string DisplayName => "单机初始化";

    public void Validate(IdentityBootstrapPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (!string.Equals(payload.Profile, ProfileId, StringComparison.Ordinal))
            throw Invalid("#/bootstrap/profile");
        ValidatePostgres(payload.Postgres);
        if (payload.Redis is { Enabled: true } redis)
            ValidateRedis(redis);
        if (payload.Site?.PublicOrigin is { Length: > 0 } origin &&
            (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")))
            throw Invalid("#/bootstrap/site/publicOrigin");
        if (payload.Site?.DataDirectory is { Length: > 0 } dir && dir.Contains('\0', StringComparison.Ordinal))
            throw Invalid("#/bootstrap/site/dataDirectory");
    }

    internal static void ValidatePostgres(IdentityBootstrapPostgres? pg)
    {
        if (pg is null ||
            string.IsNullOrWhiteSpace(pg.Host) ||
            pg.Port is < 1 or > 65535 ||
            string.IsNullOrWhiteSpace(pg.Database) ||
            string.IsNullOrWhiteSpace(pg.Username) ||
            pg.SslMode is not ("disable" or "prefer" or "require"))
        {
            throw Invalid("#/bootstrap/postgres");
        }
    }

    internal static void ValidateRedis(IdentityBootstrapRedis? redis)
    {
        if (redis is null || !redis.Enabled || string.IsNullOrWhiteSpace(redis.Host) || redis.Port is < 1 or > 65535)
            throw Invalid("#/bootstrap/redis");
    }

    internal static ErrorException Invalid(string pointer) =>
        new(new Error(PlatformErrors.InputInvalid) { Pointer = pointer });
}

internal sealed class ClusterProfile : IIdentitySetupProfile
{
    internal const string ProfileId = "cluster";
    internal static readonly ClusterProfile Instance = new();

    public string Id => ProfileId;
    public string PluginId => "kun.identity.setup.cluster";
    public string DisplayName => "集群初始化";

    public void Validate(IdentityBootstrapPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (!string.Equals(payload.Profile, ProfileId, StringComparison.Ordinal))
            throw StandaloneProfile.Invalid("#/bootstrap/profile");
        StandaloneProfile.ValidatePostgres(payload.Postgres);
        StandaloneProfile.ValidateRedis(payload.Redis);
        if (payload.Storage is { EndpointUrl.Length: > 0 } storage)
        {
            if (storage.Provider is not ("s3" or "rustfs") ||
                !Uri.TryCreate(storage.EndpointUrl, UriKind.Absolute, out var endpoint) ||
                endpoint.Scheme is not ("http" or "https") ||
                string.IsNullOrWhiteSpace(storage.Bucket) ||
                string.IsNullOrWhiteSpace(storage.AccessKeyId) ||
                string.IsNullOrWhiteSpace(storage.SecretAccessKey))
            {
                throw StandaloneProfile.Invalid("#/bootstrap/storage");
            }
        }
        if (payload.Cluster is { } cluster)
        {
            if (!string.IsNullOrWhiteSpace(cluster.IssuerUrl) &&
                (!Uri.TryCreate(cluster.IssuerUrl, UriKind.Absolute, out var issuer) || issuer.Scheme != "https"))
            {
                throw StandaloneProfile.Invalid("#/bootstrap/cluster/issuerUrl");
            }
            if (cluster.TrustedProxyCidrs is { Count: > 0 } cidrs)
            {
                foreach (var cidr in cidrs)
                {
                    if (!IPNetwork.TryParse(cidr, out var network) || network.PrefixLength == 0)
                        throw StandaloneProfile.Invalid("#/bootstrap/cluster/trustedProxyCidrs");
                }
            }
            if (cluster.K3sEnabled &&
                (!Uri.TryCreate(cluster.K3sApiServerUrl, UriKind.Absolute, out var k3s) || k3s.Scheme != "https"))
            {
                throw StandaloneProfile.Invalid("#/bootstrap/cluster/k3sApiServerUrl");
            }
        }
    }
}
