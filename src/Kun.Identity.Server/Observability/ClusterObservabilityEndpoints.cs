using Kun.Authorization;
using Kun.Authorization.Rbac.Abstractions;
using Kun.Core.MultiTenancy;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Kun.Runtime;
using Kun.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server;

internal static class ClusterObservabilityEndpoints
{
    private static readonly object CallerItemKey = new();

    private sealed record ObservabilityCaller(string Subject, bool IsPlatformOperator, IReadOnlySet<string> Buttons);
    private sealed record Access(string Menu, string? Button = null);

    internal static void Map(IEndpointRouteBuilder endpoints, Func<IPluginContext> source)
    {
        var group = endpoints.MapGroup("/api/integrations/cluster-observability").RequireAuthorization();
        group.AddEndpointFilter(async (call, next) =>
        {
            var http = call.HttpContext;
            http.Response.Headers.CacheControl = "private, no-store";

            var current = http.RequestServices.GetRequiredService<ICurrentUser>();
            if (http.User.Identity?.IsAuthenticated != true ||
                !current.IsAuthenticated ||
                current.Principal is not { } principal ||
                current.UserId != principal.Subject ||
                http.User.FindFirst("sub")?.Value != principal.Subject)
            {
                throw IdentityAccountContext.Error(PlatformErrors.Unauthenticated);
            }

            if (principal.Kind != PrincipalKind.User || principal.Actor is not null)
            {
                throw Denied();
            }

            if (!Guid.TryParse(principal.Subject, out var personId) || personId == Guid.Empty)
                throw Denied();

            var scope = http.RequestServices.GetRequiredService<ITenantContext>().TenantId;
            Guid? membershipId = null;
            if (principal.TenantId is { } rawTenant)
            {
                if (!Guid.TryParseExact(rawTenant, "D", out var tenantId) || tenantId == Guid.Empty || scope != tenantId)
                    throw Denied();
                if (principal.MembershipId is { } rawMember)
                {
                    if (!Guid.TryParseExact(rawMember, "D", out var member) || member == Guid.Empty)
                        throw Denied();
                    membershipId = member;
                }
            }
            else
            {
                if (scope is not null || http.User.FindAll("tenant_id").Any(c => c.Value.Length != 0))
                {
                    throw Denied();
                }

                var action = HttpMethods.IsGet(http.Request.Method) ? "read" : "write";
                var decision = await source().Inject<ISuperadminBypass>(AuthzDefinition.SuperadminBypassKey)
                    .AuthorizeAsync(new SuperadminAccess(
                        new AuthorizationSubject(principal.Subject, null, "user"),
                        "kun.identity.server:integration:" + action,
                        null,
                        http.Request.Path,
                        "api"), http.RequestAborted).ConfigureAwait(false);

                if (!decision.Allow)
                {
                    throw Denied();
                }
            }

            // 目录启用、本人菜单和按钮缺一不可。管理员权限也以服务端当前返回的项目为上限。
            var required = http.GetEndpoint()?.Metadata.GetMetadata<Access>() ?? throw Denied();
            var (snapshot, error) = await OrgService(http).GetAppPermissionsSnapshotAsync(
                "k3s_observability", personId, scope, membershipId, null,
                principal.IdentityRevision ?? 0, http.RequestAborted).ConfigureAwait(false);
            if (error is not null || snapshot is null ||
                !snapshot.Menus.Contains(required.Menu, StringComparer.Ordinal) ||
                (required.Button is not null && !snapshot.Buttons.Contains(required.Button, StringComparer.Ordinal)))
                throw Denied();
            http.Items[CallerItemKey] = new ObservabilityCaller(
                principal.Subject, scope is null, new HashSet<string>(snapshot.Buttons, StringComparer.Ordinal));

            return await next(call).ConfigureAwait(false);
        });

        group.MapGet("/overview", async (HttpContext http, CancellationToken ct) =>
        {
            var caller = Caller(http);
            var svc = Observability(http);
            var canNodes = await svc.CanWriteAsync(caller.IsPlatformOperator, caller.Buttons, "node.cordon", ct).ConfigureAwait(false);
            var canStack = await svc.CanWriteAsync(caller.IsPlatformOperator, caller.Buttons, "stack.manage", ct).ConfigureAwait(false);
            return Results.Json(await svc.GetOverviewAsync(canNodes, canStack, ct).ConfigureAwait(false), OrgConsoleService.Json);
        }).WithMetadata(new Access("obs.overview"));

        group.MapGet("/nodes", async (HttpContext http, CancellationToken ct) =>
        {
            var caller = Caller(http);
            var svc = Observability(http);
            var canCordon = await svc.CanWriteAsync(caller.IsPlatformOperator, caller.Buttons, "node.cordon", ct).ConfigureAwait(false);
            return Results.Json(await svc.GetNodesAsync(canCordon, ct).ConfigureAwait(false), OrgConsoleService.Json);
        }).WithMetadata(new Access("obs.nodes"));

        group.MapPost("/nodes/{nodeName}/cordon", async (HttpContext http, string nodeName, CancellationToken ct) =>
        {
            var caller = Caller(http);
            var svc = Observability(http);
            if (!await svc.CanWriteAsync(caller.IsPlatformOperator, caller.Buttons, "node.cordon", ct).ConfigureAwait(false))
            {
                throw Denied();
            }
            return Results.Json(await svc.SetNodeSchedulableAsync(nodeName, schedulable: false, caller.Subject, ct).ConfigureAwait(false), OrgConsoleService.Json);
        }).WithMetadata(new Access("obs.nodes", "node.cordon"));

        group.MapPost("/nodes/{nodeName}/uncordon", async (HttpContext http, string nodeName, CancellationToken ct) =>
        {
            var caller = Caller(http);
            var svc = Observability(http);
            if (!await svc.CanWriteAsync(caller.IsPlatformOperator, caller.Buttons, "node.cordon", ct).ConfigureAwait(false))
            {
                throw Denied();
            }
            return Results.Json(await svc.SetNodeSchedulableAsync(nodeName, schedulable: true, caller.Subject, ct).ConfigureAwait(false), OrgConsoleService.Json);
        }).WithMetadata(new Access("obs.nodes", "node.cordon"));

        group.MapGet("/metrics", async (HttpContext http, CancellationToken ct) =>
            Results.Json(await Observability(http).GetMetricsAsync(ct).ConfigureAwait(false), OrgConsoleService.Json)).WithMetadata(new Access("obs.metrics", "metrics.query"));

        group.MapGet("/logs", async (
            HttpContext http,
            string? level,
            string? service,
            string? traceId,
            string? q,
            int? limit,
            CancellationToken ct) =>
            Results.Json(await Observability(http).GetLogsAsync(level, service, traceId, q, limit ?? 100, ct).ConfigureAwait(false), OrgConsoleService.Json)).WithMetadata(new Access("obs.logs", "logs.query"));

        group.MapGet("/traces", async (
            HttpContext http,
            string? service,
            string? traceId,
            string? status,
            string? q,
            int? limit,
            CancellationToken ct) =>
            Results.Json(await Observability(http).GetTracesAsync(service, traceId, status, q, limit ?? 40, ct).ConfigureAwait(false), OrgConsoleService.Json)).WithMetadata(new Access("obs.traces", "traces.query"));

        group.MapGet("/config", async (HttpContext http, CancellationToken ct) =>
        {
            var caller = Caller(http);
            var svc = Observability(http);
            var canStack = await svc.CanWriteAsync(caller.IsPlatformOperator, caller.Buttons, "stack.manage", ct).ConfigureAwait(false);
            return Results.Json(await svc.GetConfigViewAsync(canStack, ct).ConfigureAwait(false), OrgConsoleService.Json);
        }).WithMetadata(new Access("obs.settings"));

        group.MapPut("/config", async (HttpContext http, ClusterObservabilityConfigInput input, CancellationToken ct) =>
        {
            var caller = Caller(http);
            var svc = Observability(http);
            if (!await svc.CanWriteAsync(caller.IsPlatformOperator, caller.Buttons, "stack.manage", ct).ConfigureAwait(false))
            {
                throw Denied();
            }
            return Results.Json(await svc.SaveConfigAsync(input, caller.Subject, ct).ConfigureAwait(false), OrgConsoleService.Json);
        }).WithMetadata(new Access("obs.settings", "stack.manage"));

        group.MapPost("/probe", async (HttpContext http, ClusterObservabilityProbeInput? input, CancellationToken ct) =>
        {
            var caller = Caller(http);
            var svc = Observability(http);
            if (!await svc.CanWriteAsync(caller.IsPlatformOperator, caller.Buttons, "stack.probe", ct).ConfigureAwait(false))
            {
                throw Denied();
            }
            return Results.Json(await svc.ProbeStackAsync(input, ct).ConfigureAwait(false), OrgConsoleService.Json);
        }).WithMetadata(new Access("obs.settings", "stack.probe"));
    }

    private static ObservabilityCaller Caller(HttpContext http) =>
        (ObservabilityCaller)(http.Items[CallerItemKey] ?? throw Denied());

    private static ClusterObservabilityService Observability(HttpContext http) =>
        http.RequestServices.GetRequiredService<IdentityAccountGate>().Service?.ClusterObservability
        ?? throw IdentityAccountContext.Error(PlatformErrors.NotFound);

    private static OrgConsoleService OrgService(HttpContext http) =>
        http.RequestServices.GetRequiredService<IdentityAccountGate>().Service?.OrgConsole
        ?? throw IdentityAccountContext.Error(PlatformErrors.NotFound);

    private static ErrorException Denied() =>
        IdentityAccountContext.Error(PlatformErrors.AuthzDenied);
}
