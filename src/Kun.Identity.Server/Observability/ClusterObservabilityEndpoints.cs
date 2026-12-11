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

    private sealed record ObservabilityCaller(
        string Subject,
        Guid? PersonId,
        Guid? TenantId,
        bool IsPlatformOperator,
        IReadOnlySet<string> Buttons);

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

            var personId = Guid.TryParse(principal.Subject, out var parsedPerson) ? parsedPerson : (Guid?)null;
            var scope = http.RequestServices.GetRequiredService<ITenantContext>().TenantId;

            if (principal.TenantId is { } rawTenant)
            {
                if (personId is null || !Guid.TryParseExact(rawTenant, "D", out var tenantId) || tenantId == Guid.Empty || scope != tenantId)
                {
                    throw Denied();
                }

                var membershipId = Guid.TryParse(principal.MembershipId, out var mid) ? mid : (Guid?)null;
                var orgSvc = OrgService(http);
                var (snapshot, err) = await orgSvc.GetAppPermissionsSnapshotAsync(
                    "k3s_observability",
                    personId.Value,
                    tenantId,
                    membershipId,
                    null,
                    principal.IdentityRevision ?? 0,
                    http.RequestAborted).ConfigureAwait(false);

                if (err is not null || snapshot is null)
                {
                    var isSpaceAdmin = await orgSvc.IsAdministratorAsync(tenantId, personId.Value, http.RequestAborted).ConfigureAwait(false);
                    if (!isSpaceAdmin)
                    {
                        throw Denied();
                    }
                    http.Items[CallerItemKey] = new ObservabilityCaller(
                        principal.Subject, personId, tenantId, IsPlatformOperator: false,
                        new HashSet<string>(["metrics.query", "logs.query", "traces.query", "node.cordon", "stack.probe", "stack.manage"], StringComparer.OrdinalIgnoreCase));
                }
                else
                {
                    var buttons = snapshot.IsAdministrator
                        ? new HashSet<string>(["metrics.query", "logs.query", "traces.query", "node.cordon", "stack.probe", "stack.manage"], StringComparer.OrdinalIgnoreCase)
                        : new HashSet<string>(snapshot.Buttons, StringComparer.OrdinalIgnoreCase);
                    http.Items[CallerItemKey] = new ObservabilityCaller(
                        principal.Subject, personId, tenantId, IsPlatformOperator: false, buttons);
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
                        "qian.identity.server:integration:" + action,
                        null,
                        http.Request.Path,
                        "api"), http.RequestAborted).ConfigureAwait(false);

                if (!decision.Allow)
                {
                    throw Denied();
                }

                http.Items[CallerItemKey] = new ObservabilityCaller(
                    principal.Subject,
                    personId,
                    TenantId: null,
                    IsPlatformOperator: true,
                    new HashSet<string>(["node.cordon", "metrics.query", "logs.query", "traces.query", "stack.probe", "stack.manage"], StringComparer.OrdinalIgnoreCase));
            }

            return await next(call).ConfigureAwait(false);
        });

        group.MapGet("/overview", async (HttpContext http, CancellationToken ct) =>
        {
            var caller = Caller(http);
            var svc = Observability(http);
            var canNodes = await svc.CanWriteAsync(caller.IsPlatformOperator, caller.TenantId, caller.PersonId, "node.cordon", ct).ConfigureAwait(false);
            var canStack = await svc.CanWriteAsync(caller.IsPlatformOperator, caller.TenantId, caller.PersonId, "stack.manage", ct).ConfigureAwait(false);
            return Results.Json(await svc.GetOverviewAsync(canNodes, canStack, ct).ConfigureAwait(false), OrgConsoleService.Json);
        });

        group.MapGet("/nodes", async (HttpContext http, CancellationToken ct) =>
        {
            var caller = Caller(http);
            var svc = Observability(http);
            var canCordon = await svc.CanWriteAsync(caller.IsPlatformOperator, caller.TenantId, caller.PersonId, "node.cordon", ct).ConfigureAwait(false);
            return Results.Json(await svc.GetNodesAsync(canCordon, ct).ConfigureAwait(false), OrgConsoleService.Json);
        });

        group.MapPost("/nodes/{nodeName}/cordon", async (HttpContext http, string nodeName, CancellationToken ct) =>
        {
            var caller = Caller(http);
            var svc = Observability(http);
            if (!await svc.CanWriteAsync(caller.IsPlatformOperator, caller.TenantId, caller.PersonId, "node.cordon", ct).ConfigureAwait(false))
            {
                throw Denied();
            }
            return Results.Json(await svc.SetNodeSchedulableAsync(nodeName, schedulable: false, caller.Subject, ct).ConfigureAwait(false), OrgConsoleService.Json);
        });

        group.MapPost("/nodes/{nodeName}/uncordon", async (HttpContext http, string nodeName, CancellationToken ct) =>
        {
            var caller = Caller(http);
            var svc = Observability(http);
            if (!await svc.CanWriteAsync(caller.IsPlatformOperator, caller.TenantId, caller.PersonId, "node.cordon", ct).ConfigureAwait(false))
            {
                throw Denied();
            }
            return Results.Json(await svc.SetNodeSchedulableAsync(nodeName, schedulable: true, caller.Subject, ct).ConfigureAwait(false), OrgConsoleService.Json);
        });

        group.MapGet("/metrics", async (HttpContext http, CancellationToken ct) =>
            Results.Json(await Observability(http).GetMetricsAsync(ct).ConfigureAwait(false), OrgConsoleService.Json));

        group.MapGet("/logs", async (
            HttpContext http,
            string? level,
            string? service,
            string? traceId,
            string? q,
            int? limit,
            CancellationToken ct) =>
            Results.Json(await Observability(http).GetLogsAsync(level, service, traceId, q, limit ?? 100, ct).ConfigureAwait(false), OrgConsoleService.Json));

        group.MapGet("/traces", async (
            HttpContext http,
            string? service,
            string? traceId,
            string? status,
            string? q,
            int? limit,
            CancellationToken ct) =>
            Results.Json(await Observability(http).GetTracesAsync(service, traceId, status, q, limit ?? 40, ct).ConfigureAwait(false), OrgConsoleService.Json));

        group.MapGet("/config", async (HttpContext http, CancellationToken ct) =>
        {
            var caller = Caller(http);
            var svc = Observability(http);
            var canStack = await svc.CanWriteAsync(caller.IsPlatformOperator, caller.TenantId, caller.PersonId, "stack.manage", ct).ConfigureAwait(false);
            return Results.Json(await svc.GetConfigViewAsync(canStack, ct).ConfigureAwait(false), OrgConsoleService.Json);
        });

        group.MapPut("/config", async (HttpContext http, ClusterObservabilityConfigInput input, CancellationToken ct) =>
        {
            var caller = Caller(http);
            var svc = Observability(http);
            if (!await svc.CanWriteAsync(caller.IsPlatformOperator, caller.TenantId, caller.PersonId, "stack.manage", ct).ConfigureAwait(false))
            {
                throw Denied();
            }
            return Results.Json(await svc.SaveConfigAsync(input, caller.Subject, ct).ConfigureAwait(false), OrgConsoleService.Json);
        });

        group.MapPost("/probe", async (HttpContext http, ClusterObservabilityProbeInput? input, CancellationToken ct) =>
        {
            var caller = Caller(http);
            var svc = Observability(http);
            if (!await svc.CanWriteAsync(caller.IsPlatformOperator, caller.TenantId, caller.PersonId, "stack.probe", ct).ConfigureAwait(false))
            {
                throw Denied();
            }
            return Results.Json(await svc.ProbeStackAsync(input, ct).ConfigureAwait(false), OrgConsoleService.Json);
        });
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
