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

/// <summary>平台集成中心的投递服务与运营端口。</summary>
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
        services.TryAddSingleton<IIdentityCodeDelivery, ConfiguredDelivery>();
    }

    /// <summary>映射到网关的运营受众路由组，读写均要求平台管理员身份。</summary>
    public static void MapDeliveryIntegrations(this IEndpointRouteBuilder endpoints, Func<IPluginContext> source)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(source);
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
    }

    private static async Task<IResult> Edit(IntegrationStore store, long revision, Action<DeliveryDocument> edit, CancellationToken ct)
    {
        await store.EditAsync(revision, edit, ct).ConfigureAwait(false);
        return Results.NoContent();
    }
}
