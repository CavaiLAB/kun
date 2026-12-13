using System.Text.Json;
using System.Text.Json.Serialization;
using Kun.Authorization;
using Kun.Authorization.Rbac.Abstractions;
using Kun.Core.MultiTenancy;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Kun.Lifecycle;
using Kun.Plugin.Sdk;
using Kun.Registry;
using Kun.Runtime;
using Kun.Security;
using Microsoft.AspNetCore.Http.Features;

namespace Kun.Platform.Host;

internal static class PlatformFeatures
{
    private static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = 8,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    // 本机身份交付的默认上限也由宿主随包冻结。外部部署必须显式覆盖整份文件，不按请求选取。
    private const string IdentityDefault = """
        {
          "deployment":"identity-v1",
          "components":[{
            "pluginId":"kun.identity.server","version":"1.3.0",
            "provider":"kun.identity.server","providerVersion":"1.3.0","preinstalled":true,
            "allowed":["connect","view","manage"],
            "features":{
              "connect":{"meaning":"connections.create","required":false,"default":true,"configurableBy":["platform","tenant"],"capabilities":[]},
              "view":{"meaning":"connections.self","required":true,"default":true,"configurableBy":[],"capabilities":[]},
              "manage":{"meaning":"connections.configure","required":false,"default":true,"configurableBy":["platform"],"capabilities":[]}
            },
            "operations":{
              "connections.connect":{"featureId":"connect"},
              "connections.view":{"featureId":"view"},
              "connections.manage":{"featureId":"manage","permission":"kun.identity.server:connection:manage"}
            }
          }]
        }
        """;

    internal static void Register(IServiceCollection services, IConfiguration config, PlatformComposition composed)
    {
        var providers = composed.Snapshot.Entries.Select(e => e.Plugin.Split('@', 2)).Select(p => (p[0], p[1])).ToArray();
        var identity = providers.Any(p => p.Item1 == "kun.identity.server");
        var path = config["Features:DeliveryFile"];
        var deployment = config["Features:Deployment"];
        FeatureDelivery delivery;
        if (path is null && deployment is null)
        {
            if (composed.Snapshot.Entries.Any(e => e.Manifest.TryGetProperty("features", out _)))
                throw new InvalidOperationException("已声明功能项的组件缺少部署交付清单。");
            if (!identity) return;
            delivery = FeatureDelivery.Parse("identity-v1", System.Text.Encoding.UTF8.GetBytes(IdentityDefault), providers);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(deployment) || string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
                !File.Exists(path) || new FileInfo(path).Length > 4194304)
                throw new InvalidOperationException("功能项部署和本机只读交付清单必须同时配置。");
            delivery = FeatureDelivery.Parse(deployment, File.ReadAllBytes(path), providers);
        }
        foreach (var entry in composed.Snapshot.Entries)
        {
            var plugin = entry.Plugin.Split('@', 2);
            if (entry.Manifest.TryGetProperty("features", out var declarations) &&
                (!delivery.Contains(plugin[0], plugin[1]) || !delivery.Rules(plugin[0], plugin[1]).Select(r => r.FeatureId)
                    .ToHashSet(StringComparer.Ordinal).SetEquals(declarations.EnumerateObject().Select(pair => pair.Name))))
                throw new InvalidOperationException("组件功能声明与交付清单不一致。");
        }
        services.AddSingleton(delivery);
        services.AddSingleton<IFeatureDelivery>(delivery);
        services.AddSingleton(sp =>
        {
            var runtime = sp.GetRequiredService<PlatformRuntime>();
            var access = sp.GetRequiredService<IHttpContextAccessor>();
            return new RegistryFeatures(delivery, () => runtime.Global("registry"),
                () => access.HttpContext is { } http && GatewayS2s.Principal(http) is { Actor: null } actor
                    ? new FeatureSubject(actor.Subject, actor.TenantId, actor.Kind switch
                    {
                        PrincipalKind.User => "user",
                        PrincipalKind.Service => "service",
                        PrincipalKind.Agent => "agent",
                        _ => ""
                    }, actor.MembershipId) : null,
                (plugin, version) => runtime.IsReady && runtime.Profile.Entries.Any(e => e.Plugin == plugin + "@" + version &&
                    runtime.Loader.GetState(e.Id, ScopeKey.Global) == PluginState.Ready), sp.GetService<TimeProvider>());
        });
        services.AddSingleton<IFeatureGate>(sp => sp.GetRequiredService<RegistryFeatures>());
        services.AddSingleton<IFeaturePolicies>(sp => sp.GetRequiredService<RegistryFeatures>());
        services.AddSingleton<IFeaturePolicyPurge>(sp => sp.GetRequiredService<RegistryFeatures>());
    }

    internal static void Map(WebApplication app, PlatformRuntime runtime)
    {
        if (app.Services.GetService<FeatureDelivery>() is not { } delivery) return;
        var features = app.Services.GetRequiredService<RegistryFeatures>();
        if (runtime.Profile.Entries.Any(entry => entry.Plugin.StartsWith("kun.identity.server@", StringComparison.Ordinal)) &&
            (features.BindingFor("connections.connect")?.PluginId != "kun.identity.server" ||
             features.BindingFor("connections.view")?.PluginId != "kun.identity.server" ||
             features.BindingFor("connections.manage")?.PluginId != "kun.identity.server"))
            throw new InvalidOperationException("身份服务缺少受信连接操作绑定。");
        var routes = app.MapGroup("/api").RequireAuthorization().WithMetadata(new PermissionEnforcedInHandlerAttribute(
            "平台、租户和安装决定分别由 Registry 与 Lifecycle 按验签身份授权。远程复核同时验证服务身份和用户 PEP。"));
        routes.AddEndpointFilter(async (invocation, next) =>
        {
            invocation.HttpContext.Response.Headers.CacheControl = "private, no-store";
            return await next(invocation).ConfigureAwait(false);
        });
        foreach (var tenant in new[] { false, true })
        {
            var route = "/registry/features/" + (tenant ? "tenant" : "platform") + "/{pluginId}/{version}/{featureId}";
            routes.MapGet(route, async (string pluginId, string version, string featureId, ICurrentUser user, CancellationToken ct) =>
            {
                var key = new FeatureKey(pluginId, version, featureId);
                return tenant ? await features.ReadTenantAsync(key, user, ct).ConfigureAwait(false)
                    : await features.ReadPlatformAsync(key, user, ct).ConfigureAwait(false);
            });
            routes.MapPut(route, async (HttpContext http, string pluginId, string version, string featureId, ICurrentUser user, CancellationToken ct) =>
            {
                var key = new FeatureKey(pluginId, version, featureId);
                var change = await BodyAsync<FeatureSetting>(http).ConfigureAwait(false);
                return tenant ? await features.PublishTenantAsync(key, change, user, ct).ConfigureAwait(false)
                    : await features.PublishPlatformAsync(key, change, user, ct).ConfigureAwait(false);
            });
            routes.MapGet(route + "/status/{revision:long}", (string pluginId, string version, string featureId, long revision,
                ICurrentUser user, CancellationToken ct) => tenant == (user.Principal?.TenantId is not null)
                ? features.StatusAsync(new(pluginId, version, featureId), revision, user, ct) : throw NotFound());
        }

        const string approvals = "/lifecycle/features/{pluginId}/{version}";
        routes.MapGet(approvals + "/{featureId}", async (string pluginId, string version, string featureId, ICurrentUser user, CancellationToken ct) =>
        {
            var tenant = user.Principal?.TenantId ?? throw NotFound();
            var controller = runtime.Global("lifecycle").Lifecycle();
            _ = await controller.GetPermissionApprovalAsync(tenant, pluginId, version, user, ct).ConfigureAwait(false);
            return await controller.GetFeatureApprovalAsync(tenant, pluginId, version, featureId, ct).ConfigureAwait(false) ?? throw NotFound();
        });
        routes.MapPut(approvals, async (HttpContext http, string pluginId, string version, ICurrentUser user, CancellationToken ct) =>
        {
            var tenant = user.Principal?.TenantId ?? throw NotFound();
            var choice = await BodyAsync<FeatureChoice>(http).ConfigureAwait(false);
            return await runtime.Global("lifecycle").Lifecycle().DecideFeatureAsync(tenant, pluginId, version, choice, user, ct).ConfigureAwait(false);
        });
        routes.MapPost("/authz/features/check", (Func<HttpContext, Task<IResult>>)(http => CheckAsync(http, delivery, features)));
    }

    private sealed record Check(string Operation, FeatureBinding Target, string ResourceId, string Nonce);

    private static async Task<IResult> CheckAsync(HttpContext http, FeatureDelivery delivery, RegistryFeatures gate)
    {
        var ct = http.RequestAborted;
        if (GatewayS2s.Principal(http) is not { Kind: PrincipalKind.User, Actor: null, TenantId: { } tenant } user ||
            http.RequestServices.GetRequiredService<ITenantContext>().TenantId?.ToString("D") != tenant ||
            await GatewayS2s.ServiceAsync(http).ConfigureAwait(false) is not { } service || service.TenantId != tenant)
            throw NotFound();
        var request = await BodyAsync<Check>(http).ConfigureAwait(false);
        if (!Guid.TryParseExact(request.Nonce, "N", out var nonce) || nonce == Guid.Empty || request.ResourceId.Length is 0 or > 200 ||
            string.IsNullOrWhiteSpace(request.ResourceId) || request.ResourceId.Any(char.IsControl) ||
            delivery.RemotePermission(service.Subject, request.Operation, request.Target) is not { } permission) throw NotFound();
        var pep = PlatformHost.Scoped(http, "authz").Enforcement();
        var access = await pep.EnforceAsync(new EnforcementRequest(new AuthorizationSubject(user.Subject, tenant, "user"),
            user.IdentityRevision, false, permission, request.ResourceId, "api", AuthzEnforcement.HttpEntryPoint, request.Operation), ct).ConfigureAwait(false);
        if (!access.Allow) throw NotFound();
        var result = await gate.CheckAsync(new FeatureRequest(request.Operation, request.Target,
            new(user.Subject, tenant, "user", user.MembershipId), request.ResourceId), ct).ConfigureAwait(false);
        return Results.Json(new
        {
            request.Nonce,
            request.Target,
            Decision = result with { Reason = result.Allowed ? "allowed" : result.Reason == "feature_policy_unverifiable" ? "unavailable" : "denied" }
        });
    }

    private static async Task<T> BodyAsync<T>(HttpContext http) where T : class
    {
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = 16384;
        if (!http.Request.HasJsonContentType() || http.Request.ContentLength > 16384) throw Invalid();
        try { return await JsonSerializer.DeserializeAsync<T>(http.Request.Body, Strict, http.RequestAborted).ConfigureAwait(false) ?? throw Invalid(); }
        catch (JsonException) { throw Invalid(); }
    }

    private static ErrorException NotFound() => new(new Error(PlatformErrors.NotFound));
    private static ErrorException Invalid() => new(new Error(PlatformErrors.InputInvalid));
}
