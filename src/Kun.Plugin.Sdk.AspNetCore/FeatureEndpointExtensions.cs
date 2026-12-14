using Kun.Core.MultiTenancy;
using Kun.Identity.Abstractions;
using Kun.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Plugin.Sdk.AspNetCore;

internal sealed record FeatureEndpoint(string Operation, FeatureBinding Binding);

/// <summary>普通 HTTP 操作的功能项重检。保持原有 PEP、组件可见性与资源归属检查。</summary>
public static class FeatureEndpointExtensions
{
    /// <summary>操作和精确绑定由端点代码声明。未接中间件、缺门禁或缺少可信身份均拒绝。</summary>
    public static RouteHandlerBuilder RequireKunFeature(this RouteHandlerBuilder route, string operation, FeatureBinding binding)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(binding);
        var expected = new FeatureEndpoint(operation, binding);
        route.WithMetadata(expected);
        return route.AddEndpointFilter(async (invocation, next) =>
        {
            var http = invocation.HttpContext;
            var services = http.RequestServices;
            var endpoint = http.GetEndpoint();
            if (endpoint is null || !PluginEnabledMiddleware.Routed(http) ||
                !ReferenceEquals(expected, endpoint.Metadata.GetMetadata<FeatureEndpoint>()) ||
                services.GetService<IFeatureGate>() is not { } gate || gate.BindingFor(operation) != binding ||
                services.GetService<ITenantContext>() is not { } tenant) throw PluginEnabledMiddleware.NotFound();

            var current = services.GetService<ICurrentUser>();
            FeatureSubject? subject = null;
            if (http.User.Identity?.IsAuthenticated == true)
            {
                var subjects = http.User.FindAll("sub").ToArray();
                var tenants = http.User.FindAll("tenant_id").ToArray();
                if (current is not { IsAuthenticated: true, Principal: { Actor: null } actor } ||
                    actor.Subject != current.UserId || actor.TenantId != tenant.TenantId?.ToString("D") ||
                    subjects.Length != 1 || subjects[0].Value != actor.Subject || tenants.Length > 1 ||
                    (tenants.Length == 0 || tenants[0].Value.Length == 0 ? null : tenants[0].Value) != actor.TenantId)
                    throw PluginEnabledMiddleware.NotFound();
                subject = new(actor.Subject, actor.TenantId, actor.Kind switch
                {
                    PrincipalKind.User => "user",
                    PrincipalKind.Service => "service",
                    PrincipalKind.Agent => "agent",
                    _ => throw PluginEnabledMiddleware.NotFound()
                }, actor.MembershipId);
            }
            else if (current?.IsAuthenticated == true || tenant.TenantId is not null || endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null)
                throw PluginEnabledMiddleware.NotFound();

            if (!(await gate.CheckAsync(new FeatureRequest(operation, binding, subject), http.RequestAborted).ConfigureAwait(false)).Allowed ||
                !PluginEnabledMiddleware.Routed(http) || tenant.TenantId?.ToString("D") != subject?.TenantId)
                throw PluginEnabledMiddleware.NotFound();
            return await next(invocation).ConfigureAwait(false);
        });
    }
}
