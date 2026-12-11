using Kun.Authorization;
using Kun.Authorization.Rbac.Abstractions;
using Kun.Core.MultiTenancy;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Kun.Runtime;
using Kun.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kun.Identity.Server;

/// <summary>平台集成中心的投递服务与运营端口；登录方式的平台级设置（S1-IDP-053）也挂在这组运营端口下，鉴权与审计相同。</summary>
[Permission("integration", "read")]
[Permission("integration", "write", Risk = PermissionRisk.High)]
public static class DeliveryIntegrations
{
    /// <summary>在具备身份数据库与数据保护密钥的宿主中启用可配置的短信和邮件投递。</summary>
    public static void AddDeliveryIntegrations(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<DeploymentChannels>();
        services.TryAddSingleton<IntegrationStore>();
        services.TryAddSingleton<ConfiguredDelivery>();
        services.TryAddSingleton<OidcApplicationService>();
        services.TryAddSingleton<IIdentityCodeDelivery>(sp => sp.GetRequiredService<ConfiguredDelivery>());
    }

    /// <summary>
    /// 映射到网关的运营受众路由组，读写均要求平台管理员身份：集成中心的连接、模板与场景绑定，以及登录方式的设置（<c>/api/integrations/login-methods</c>）。
    /// 每次放行都经 Authz 的超管旁路写一条平台审计（权限点与请求路径）。
    /// </summary>
    public static void MapDeliveryIntegrations(this IEndpointRouteBuilder endpoints, Func<IPluginContext> source)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(source);
        OrgConsoleEndpoints.Map(endpoints, source);
        ClusterObservabilityEndpoints.Map(endpoints, source);
        var group = endpoints.MapGroup("/api/integrations").RequireAuthorization();
        group.AddEndpointFilter(async (call, next) =>
        {
            var http = call.HttpContext;
            http.Response.Headers.CacheControl = "private, no-store";
            var current = http.RequestServices.GetRequiredService<ICurrentUser>();
            if (http.User.Identity?.IsAuthenticated != true || !current.IsAuthenticated || current.Principal is not { } p ||
                current.UserId != p.Subject || http.User.FindFirst("sub")?.Value != p.Subject) throw new ErrorException(new Error(PlatformErrors.Unauthenticated));
            if (p.Kind != PrincipalKind.User || p.Actor is not null || p.TenantId is not null ||
                http.User.FindAll("tenant_id").Any(c => c.Value.Length != 0) || http.RequestServices.GetRequiredService<ITenantContext>().TenantId is not null)
                throw new ErrorException(new Error(PlatformErrors.AuthzDenied));
            var permission = HttpMethods.IsGet(http.Request.Method) ? "read" : "write";
            var decision = await source().Inject<ISuperadminBypass>(AuthzDefinition.SuperadminBypassKey)
                .AuthorizeAsync(new SuperadminAccess(new AuthorizationSubject(p.Subject, null, "user"), "qian.identity.server:integration:" + permission,
                    null, http.Request.Path, "api"), http.RequestAborted).ConfigureAwait(false);
            if (!decision.Allow) throw new ErrorException(new Error(PlatformErrors.AuthzDenied));
            return await next(call).ConfigureAwait(false);
        });
        group.MapGet("/", ([FromServices] IntegrationStore store, CancellationToken ct) => store.ViewAsync(ct));
        group.MapPut("/connections/{id:guid}", ([FromServices] IntegrationStore store, Guid id, ConnectionInput input, CancellationToken ct) =>
            Edit(store, input.Revision, d => store.SaveConnection(d, id, input), ct));
        group.MapPut("/templates/{id:guid}", ([FromServices] IntegrationStore store, Guid id, TemplateInput input, CancellationToken ct) =>
            Edit(store, input.Revision, d => store.SaveTemplate(d, id, input.Template), ct));
        group.MapPut("/routes/{scene}", ([FromServices] IntegrationStore store, string scene, RouteInput input, CancellationToken ct) =>
            Edit(store, input.Revision, d => store.Bind(d, scene, input.TemplateId), ct));
        group.MapDelete("/{kind}/{id:guid}", ([FromServices] IntegrationStore store, string kind, Guid id, [FromBody] RevisionInput input, CancellationToken ct) =>
            Edit(store, input.Revision, d => IntegrationStore.Remove(d, kind, id), ct));
        group.MapPost("/test-email", ([FromServices] ConfiguredDelivery delivery, TestEmailInput input, CancellationToken ct) =>
            delivery.SendTestEmailAsync(input, ct));
        group.MapGet("/login-methods", (HttpContext http, CancellationToken ct) => LoginMethods(http).ViewAsync(ct));
        group.MapPut("/login-methods", async (HttpContext http, LoginMethodsInput input, CancellationToken ct) =>
        {
            await LoginMethods(http).EditAsync(input, ct).ConfigureAwait(false);
            return Results.NoContent();
        });
        group.MapGet("/enterprise", (HttpContext http, CancellationToken ct) => Enterprise(http).ViewAsync(ct));
        group.MapPut("/enterprise", async (HttpContext http, EnterpriseProfileInput input, CancellationToken ct) =>
        {
            await Enterprise(http).EditAsync(input, ct).ConfigureAwait(false);
            return Results.NoContent();
        });
        group.MapGet("/system-settings", (HttpContext http, CancellationToken ct) => SystemSettings(http).ViewAsync(ct));
        group.MapPut("/system-settings", async (HttpContext http, SystemSettingsInput input, CancellationToken ct) =>
        {
            await SystemSettings(http).EditAsync(input, ct).ConfigureAwait(false);
            return Results.NoContent();
        });
        group.MapGet("/applications", ([FromServices] OidcApplicationService apps) => apps.List());
        group.MapPost("/applications", ([FromServices] OidcApplicationService apps, CreateOidcApplicationInput input, CancellationToken ct) =>
            apps.CreateAsync(input, ct));
        group.MapPut("/applications/{clientId}", ([FromServices] OidcApplicationService apps, string clientId, UpdateOidcApplicationInput input, CancellationToken ct) =>
            apps.UpdateAsync(clientId, input, ct));
        group.MapPost("/applications/{clientId}/rotate-secret", ([FromServices] OidcApplicationService apps, string clientId, CancellationToken ct) =>
            apps.RotateSecretAsync(clientId, ct));
        group.MapDelete("/applications/{clientId}", async ([FromServices] OidcApplicationService apps, string clientId, CancellationToken ct) =>
        {
            await apps.DeleteAsync(clientId, ct).ConfigureAwait(false);
            return Results.NoContent();
        });
    }

    // 登录方式与企业信息的设置归内置账号模型的那次挂载；宿主自带账号服务、组件已卸载时没有它，答 404。
    private static LoginMethodService LoginMethods(HttpContext http) =>
        http.RequestServices.GetRequiredService<IdentityAccountGate>().Service?.LoginMethods ?? throw new ErrorException(new Error(PlatformErrors.NotFound));

    private static EnterpriseProfileService Enterprise(HttpContext http) =>
        http.RequestServices.GetRequiredService<IdentityAccountGate>().Service?.Enterprise ?? throw new ErrorException(new Error(PlatformErrors.NotFound));

    private static SystemSettingsService SystemSettings(HttpContext http) =>
        http.RequestServices.GetRequiredService<IdentityAccountGate>().Service?.SystemSettings ?? throw new ErrorException(new Error(PlatformErrors.NotFound));

    private static async Task<IResult> Edit(IntegrationStore store, long revision, Action<DeliveryDocument> edit, CancellationToken ct)
    {
        await store.EditAsync(revision, edit, ct).ConfigureAwait(false);
        return Results.NoContent();
    }
}
