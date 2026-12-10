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

internal static class OrgConsoleEndpoints
{
    private sealed record Admin(string Subject, Guid? PersonId, Guid? Tenant);
    private sealed record GroupInput(string? Name);
    private static readonly object CallerKey = new();

    internal static void Map(IEndpointRouteBuilder endpoints, Func<IPluginContext> source)
    {
        var routes = endpoints.MapGroup("/api/integrations").RequireAuthorization();
        routes.AddEndpointFilter(async (call, next) =>
        {
            var http = call.HttpContext;
            http.Response.Headers.CacheControl = "private, no-store";
            var current = http.RequestServices.GetRequiredService<ICurrentUser>();
            if (http.User.Identity?.IsAuthenticated != true || !current.IsAuthenticated || current.Principal is not { } principal ||
                current.UserId != principal.Subject || http.User.FindFirst("sub")?.Value != principal.Subject) throw IdentityAccountContext.Error(PlatformErrors.Unauthenticated);
            if (principal.Kind != PrincipalKind.User || principal.Actor is not null)
                throw Denied();

            var personId = Guid.TryParse(principal.Subject, out var actor) ? actor : (Guid?)null;
            Guid? tenant = null;
            var scope = http.RequestServices.GetRequiredService<ITenantContext>().TenantId;
            if (principal.TenantId is { } raw)
            {
                if (personId is null || !Guid.TryParseExact(raw, "D", out var id) || id == Guid.Empty || scope != id ||
                    (string?)http.Request.RouteValues["tenantId"] is { } path && (!Guid.TryParse(path, out var target) || id != target))
                    throw Denied();
                if (!await Service(http).IsAdministratorAsync(id, actor, http.RequestAborted).ConfigureAwait(false)) throw Denied();
                tenant = id;
            }
            else
            {
                if (scope is not null || http.User.FindAll("tenant_id").Any(c => c.Value.Length != 0)) throw Denied();
                var permission = HttpMethods.IsGet(http.Request.Method) ? "read" : "write";
                var decision = await source().Inject<ISuperadminBypass>(AuthzDefinition.SuperadminBypassKey)
                    .AuthorizeAsync(new SuperadminAccess(new AuthorizationSubject(principal.Subject, null, "user"),
                        "qian.identity.server:integration:" + permission, null, http.Request.Path, "api"), http.RequestAborted).ConfigureAwait(false);
                if (!decision.Allow) throw Denied();
            }
            http.Items[CallerKey] = new Admin(principal.Subject, personId, tenant);
            if (Guid.TryParse((string?)http.Request.RouteValues["tenantId"], out var requested))
                await Service(http).RequireSpaceAsync(requested, http.RequestAborted).ConfigureAwait(false);
            return await next(call).ConfigureAwait(false);
        });

        var org = routes.MapGroup("/org-console");
        org.MapGet("/spaces", (HttpContext http, CancellationToken ct) => Service(http).SpacesAsync(Caller(http).Tenant, ct));
        org.MapPost("/spaces", (HttpContext http, SpaceInput input, CancellationToken ct) =>
        {
            var caller = Caller(http);
            if (caller.Tenant is not null) throw Denied();
            return Service(http).CreateSpaceAsync(input, caller.Subject, ct);
        });

        MapDirectory(org.MapGroup("/{tenantId:guid}"));
        MapAudit(routes);
        MapAgentServices(routes);
        MapMcpServices(routes);
        MapMarketplace(routes);
    }

    private static void MapDirectory(RouteGroupBuilder org)
    {
        org.MapGet("/directory", (HttpContext http, Guid tenantId, CancellationToken ct) => Service(http).DirectoryAsync(tenantId, ct));
        org.MapPost("/orgs", (HttpContext http, Guid tenantId, OrganizationInputView input, CancellationToken ct) =>
            Service(http).SaveOrganizationAsync(tenantId, Caller(http).Subject, null, input, ct));
        org.MapPut("/orgs/{orgId:guid}", (HttpContext http, Guid tenantId, Guid orgId, OrganizationInputView input, CancellationToken ct) =>
            Service(http).SaveOrganizationAsync(tenantId, Caller(http).Subject, orgId, input, ct));
        org.MapDelete("/orgs/{orgId:guid}", (HttpContext http, Guid tenantId, Guid orgId, CancellationToken ct) =>
            NoContent(Service(http).DeleteOrganizationAsync(tenantId, Caller(http).Subject, orgId, ct)));
        org.MapPost("/positions", (HttpContext http, Guid tenantId, PositionInputView input, CancellationToken ct) =>
            Service(http).SavePositionAsync(tenantId, Caller(http).Subject, null, input, ct));
        org.MapPut("/positions/{positionId:guid}", (HttpContext http, Guid tenantId, Guid positionId, PositionInputView input, CancellationToken ct) =>
            Service(http).SavePositionAsync(tenantId, Caller(http).Subject, positionId, input, ct));
        org.MapDelete("/positions/{positionId:guid}", (HttpContext http, Guid tenantId, Guid positionId, CancellationToken ct) =>
            NoContent(Service(http).DeletePositionAsync(tenantId, Caller(http).Subject, positionId, ct)));
        org.MapPost("/groups", (HttpContext http, Guid tenantId, GroupInput input, CancellationToken ct) =>
            Service(http).EditGroupAsync(tenantId, Caller(http).Subject, null, input.Name, ct));
        org.MapDelete("/groups/{groupId:guid}", (HttpContext http, Guid tenantId, Guid groupId, CancellationToken ct) =>
            NoContent(Service(http).EditGroupAsync(tenantId, Caller(http).Subject, groupId, null, ct)));
        org.MapGet("/members", (HttpContext http, Guid tenantId, Guid? orgId, Guid? positionId, Guid? groupId, bool? descendants,
            string? status, string? q, int? offset, int? limit, CancellationToken ct) =>
            Service(http).MembersAsync(tenantId, orgId, positionId, groupId, descendants ?? true, status, q, offset ?? 0, limit ?? 50, ct));
        org.MapPost("/members", (HttpContext http, Guid tenantId, NewOrgMember input, CancellationToken ct) =>
            Service(http).CreateMemberAsync(tenantId, Caller(http).Subject, input, ct));
        org.MapPut("/members/{membershipId:guid}/assignment", (HttpContext http, Guid tenantId, Guid membershipId, OrgAssignment input, CancellationToken ct) =>
            Service(http).AssignMemberAsync(tenantId, Caller(http).Subject, membershipId, input, ct));
        org.MapPost("/members/batch", (HttpContext http, Guid tenantId, OrgMemberBatch input, CancellationToken ct) =>
            Service(http).BatchMembersAsync(tenantId, Caller(http).Subject, input, ct));
        MapRbac(org.MapGroup("/rbac"));
        org.MapGet("/invitations", (HttpContext http, Guid tenantId, CancellationToken ct) => Service(http).InvitationsAsync(tenantId, ct));
        org.MapPost("/invitations", (HttpContext http, Guid tenantId, InvitationInput input, CancellationToken ct) =>
            Service(http).CreateInvitationsAsync(tenantId, Caller(http).Subject, input, ct));
        org.MapPost("/invitations/{invitationId:guid}/revoke", (HttpContext http, Guid tenantId, Guid invitationId, CancellationToken ct) =>
            NoContent(Service(http).RevokeInvitationAsync(tenantId, Caller(http).Subject, invitationId, ct)));
        org.MapPost("/applications/{applicationId:guid}/approve", (HttpContext http, Guid tenantId, Guid applicationId, ApplicationReview? input, CancellationToken ct) =>
            Service(http).ReviewAsync(tenantId, Caller(http).Subject, applicationId, true, input ?? new(), ct));
        org.MapPost("/applications/{applicationId:guid}/reject", (HttpContext http, Guid tenantId, Guid applicationId, ApplicationReview? input, CancellationToken ct) =>
            Service(http).ReviewAsync(tenantId, Caller(http).Subject, applicationId, false, input ?? new(), ct));
    }

    private static void MapRbac(RouteGroupBuilder routes)
    {
        routes.MapGet("", (HttpContext http, Guid tenantId, CancellationToken ct) => Service(http).RbacAsync(tenantId, ct));
        routes.MapPost("/roles", (HttpContext http, Guid tenantId, OrgRoleInput input, CancellationToken ct) =>
            Service(http).SaveRoleAsync(tenantId, Caller(http).Subject, null, input, ct));
        routes.MapPut("/roles/{roleId:guid}", (HttpContext http, Guid tenantId, Guid roleId, OrgRoleInput input, CancellationToken ct) =>
            Service(http).SaveRoleAsync(tenantId, Caller(http).Subject, roleId, input, ct));
        routes.MapDelete("/roles/{roleId:guid}", (HttpContext http, Guid tenantId, Guid roleId, CancellationToken ct) =>
            NoContent(Service(http).DeleteRoleAsync(tenantId, Caller(http).Subject, roleId, ct)));
        routes.MapPost("/roles/{roleId:guid}/bindings", (HttpContext http, Guid tenantId, Guid roleId, OrgBindingInput input, CancellationToken ct) =>
            Service(http).SaveBindingAsync(tenantId, Caller(http).Subject, roleId, input, ct));
        routes.MapDelete("/roles/{roleId:guid}/bindings/{bindingId:guid}", (HttpContext http, Guid tenantId, Guid roleId, Guid bindingId, CancellationToken ct) =>
            NoContent(Service(http).DeleteBindingAsync(tenantId, Caller(http).Subject, roleId, bindingId, ct)));
        routes.MapPost("/identities", (HttpContext http, Guid tenantId, OrgIdentityInput input, CancellationToken ct) =>
            Service(http).SaveIdentityAsync(tenantId, Caller(http).Subject, null, input, ct));
        routes.MapPut("/identities/{identityId:guid}", (HttpContext http, Guid tenantId, Guid identityId, OrgIdentityInput input, CancellationToken ct) =>
            Service(http).SaveIdentityAsync(tenantId, Caller(http).Subject, identityId, input, ct));
        routes.MapDelete("/identities/{identityId:guid}", (HttpContext http, Guid tenantId, Guid identityId, CancellationToken ct) =>
            NoContent(Service(http).DeleteIdentityAsync(tenantId, Caller(http).Subject, identityId, ct)));
    }

    private static void MapAudit(RouteGroupBuilder routes)
    {
        routes.MapGet("/audit/overview", (HttpContext http, string? tenantId, CancellationToken ct) =>
            Service(http).AuditOverviewAsync(AuditTenant(http, tenantId), ct));
        routes.MapGet("/audit/logins", (HttpContext http, string? tenantId, string? q, string? status, int? offset, int? limit, CancellationToken ct) =>
            Service(http).LoginAuditAsync(AuditTenant(http, tenantId), q, status, offset ?? 0, limit ?? 30, ct));
        routes.MapGet("/audit/operations", (HttpContext http, string? tenantId, string? category, string? q, int? offset, int? limit, CancellationToken ct) =>
            Service(http).OperationAuditAsync(AuditTenant(http, tenantId), category, q, offset ?? 0, limit ?? 30, ct));
        var push = routes.MapGroup("/notifications");
        push.MapGet("", (HttpContext http, string? category, bool? unreadOnly, int? limit, CancellationToken ct) =>
            Service(http).NotificationsAsync(Caller(http).Tenant, Caller(http).PersonId, category, unreadOnly ?? false, limit ?? 50, ct));
        push.MapPost("/{id:guid}/read", (HttpContext http, Guid id, CancellationToken ct) =>
            NoContent(Service(http).MarkReadAsync(Caller(http).Tenant, Caller(http).PersonId, id, ct)));
        push.MapPost("/read-all", (HttpContext http, CancellationToken ct) =>
            NoContent(Service(http).MarkReadAsync(Caller(http).Tenant, Caller(http).PersonId, null, ct)));
        push.MapPut("/rules", (HttpContext http, NotificationRulesInput input, CancellationToken ct) =>
            NoContent(Service(http).EditRulesAsync(Caller(http).Tenant, Caller(http).Subject, input, ct)));
        push.MapPost("/simulate", (HttpContext http, NotificationSimulation? input, CancellationToken ct) =>
            Service(http).SimulateAsync(Caller(http).Tenant, Caller(http).Subject, input ?? new(null, null, null), ct));
        push.MapGet("/stream", async (HttpContext http, CancellationToken ct) =>
        {
            var caller = Caller(http); var tenant = caller.Tenant?.ToString("D");
            using var subscription = await Service(http).Hub.SubscribeAsync(tenant, true,
                x => x.Notification is not null && (tenant is null || x.TenantId == tenant) &&
                    (x.RecipientPersonId is null || x.RecipientPersonId == caller.PersonId), ct).ConfigureAwait(false);
            await NotificationPushHub.StreamAsync(http, subscription, x => ("notification", x.Notification!), "connected", new { ok = true },
                check: async () => caller is { Tenant: { } id, PersonId: { } person } &&
                    !await Service(http).IsAdministratorAsync(id, person, ct).ConfigureAwait(false)
                        ? ("access-revoked", new { code = "AUTHZ_DENIED" }) : null).ConfigureAwait(false);
        });
    }

    private static void MapAgentServices(RouteGroupBuilder routes)
    {
        routes.MapGet("/agent-services", (HttpContext http, CancellationToken ct) => Service(http).AgentServicesAsync(ct));
        routes.MapPost("/agent-services", (HttpContext http, AgentServiceInput input, CancellationToken ct) =>
            Service(http).EditAgentAsync(Caller(http).Tenant, Caller(http).Subject, null, input, ct));
        routes.MapPut("/agent-services/{id}", (HttpContext http, string id, AgentServiceInput input, CancellationToken ct) =>
            Service(http).EditAgentAsync(Caller(http).Tenant, Caller(http).Subject, id, input, ct));
        routes.MapDelete("/agent-services/{id}", (HttpContext http, string id, CancellationToken ct) =>
            NoContent(Service(http).EditAgentAsync(Caller(http).Tenant, Caller(http).Subject, id, null, ct)));
    }

    private static void MapMcpServices(RouteGroupBuilder routes)
    {
        var group = routes.MapGroup("/mcp-services");
        group.MapGet("", (HttpContext http, string? tenantId, CancellationToken ct) =>
            Service(http).McpServicesAsync(Caller(http).Tenant, AuditTenant(http, tenantId), ct));
        group.MapPost("", (HttpContext http, McpServiceInput input, CancellationToken ct) =>
            Service(http).SaveMcpServiceAsync(Caller(http).Tenant, Caller(http).Subject, null, input, ct));
        group.MapPost("/api-preview/parse", (ApiMcpParseInput input) =>
            OrgConsoleService.ParseApiMcpDefinition(input));
        group.MapPost("/api-preview/test-call", (HttpContext http, string? connectorId, ApiMcpTestCallInput input, CancellationToken ct) =>
            Service(http).TestApiMcpToolAsync(Caller(http).Tenant, connectorId, input, ct));
        group.MapPut("/{id}", (HttpContext http, string id, McpServiceInput input, CancellationToken ct) =>
            Service(http).SaveMcpServiceAsync(Caller(http).Tenant, Caller(http).Subject, id, input, ct));
        group.MapDelete("/{id}", (HttpContext http, string id, CancellationToken ct) =>
            NoContent(Service(http).DeleteMcpServiceAsync(Caller(http).Tenant, Caller(http).Subject, id, ct)));
        group.MapPost("/{id}/probe", (HttpContext http, string id, McpProbeInput? input, CancellationToken ct) =>
            Service(http).ProbeMcpServiceAsync(Caller(http).Tenant, Caller(http).Subject, id, input, ct));
        group.MapPut("/{id}/policy", (HttpContext http, string id, McpPolicyInput input, CancellationToken ct) =>
            Service(http).SaveMcpPolicyAsync(Caller(http).Tenant, Caller(http).Subject, id, input, ct));
        group.MapPut("/{id}/tenant/{tenantId:guid}", (HttpContext http, string id, Guid tenantId, McpTenantToggleInput input, CancellationToken ct) =>
        {
            var caller = Caller(http);
            return Service(http).SetMcpTenantEnabledAsync(tenantId, caller.PersonId, caller.Subject, id, input, ct);
        });
    }

    private static void MapMarketplace(RouteGroupBuilder routes)
    {
        var group = routes.MapGroup("/marketplace");
        group.MapGet("", (HttpContext http, string? tenantId, CancellationToken ct) =>
            Service(http).MarketplaceOverviewAsync(Caller(http).Tenant, AuditTenant(http, tenantId), ct));
        group.MapGet("/packages/{id}", (HttpContext http, string id, CancellationToken ct) =>
            Service(http).MarketplacePackageDetailAsync(Caller(http).Tenant, id, ct));
        group.MapPost("/packages/scan", (MarketplaceScanInput input) =>
            OrgConsoleService.ScanMarketplacePackage(input));
        group.MapPost("/packages/import", (HttpContext http, MarketplaceImportInput input, CancellationToken ct) =>
            Service(http).ImportMarketplacePackageAsync(Caller(http).Tenant, Caller(http).Subject, input, ct));
        group.MapPut("/packages/{id}", (HttpContext http, string id, MarketplacePackageUpdateInput input, CancellationToken ct) =>
            Service(http).UpdateMarketplacePackageAsync(Caller(http).Tenant, Caller(http).Subject, id, input, ct));
        group.MapPut("/policy/{tenantId:guid}/{packageId}", (HttpContext http, Guid tenantId, string packageId, TenantPluginPolicyInput input, CancellationToken ct) =>
            Service(http).SetTenantPluginPolicyAsync(tenantId, Caller(http).Subject, packageId, input, ct));
        group.MapPost("/submissions", (HttpContext http, MarketplaceSubmissionInput input, CancellationToken ct) =>
        {
            var caller = Caller(http);
            return Service(http).SubmitMarketplacePackageAsync(caller.Tenant, caller.PersonId, caller.Subject, caller.Subject, input, ct);
        });
        group.MapPost("/submissions/{id:guid}/approve", (HttpContext http, Guid id, MarketplaceSubmissionReviewInput? input, CancellationToken ct) =>
            Service(http).ReviewMarketplaceSubmissionAsync(Caller(http).Tenant, Caller(http).Subject, id, true, input, ct));
        group.MapPost("/submissions/{id:guid}/reject", (HttpContext http, Guid id, MarketplaceSubmissionReviewInput? input, CancellationToken ct) =>
            Service(http).ReviewMarketplaceSubmissionAsync(Caller(http).Tenant, Caller(http).Subject, id, false, input, ct));
        group.MapPost("/sources", (HttpContext http, MarketplaceSourceInput input, CancellationToken ct) =>
            Service(http).SaveMarketplaceSourceAsync(Caller(http).Tenant, Caller(http).Subject, null, input, ct));
        group.MapPut("/sources/{id}", (HttpContext http, string id, MarketplaceSourceInput input, CancellationToken ct) =>
            Service(http).SaveMarketplaceSourceAsync(Caller(http).Tenant, Caller(http).Subject, id, input, ct));
    }

    private static Admin Caller(HttpContext http) => (Admin)http.Items[CallerKey]!;

    private static Guid? AuditTenant(HttpContext http, string? filter)
    {
        var tenant = Caller(http).Tenant;
        if (string.IsNullOrWhiteSpace(filter)) return tenant;
        if (!Guid.TryParseExact(filter, "D", out var requested) || requested == Guid.Empty)
            throw IdentityAccountContext.Error(PlatformErrors.InputInvalid);
        return tenant is not null && tenant != requested ? throw Denied() : requested;
    }

    private static ErrorException Denied() => IdentityAccountContext.Error(PlatformErrors.AuthzDenied);

    private static OrgConsoleService Service(HttpContext http) =>
        http.RequestServices.GetRequiredService<IdentityAccountGate>().Service?.OrgConsole ?? throw IdentityAccountContext.Error(PlatformErrors.NotFound);

    private static async Task<IResult> NoContent(Task work)
    {
        await work.ConfigureAwait(false);
        return Results.NoContent();
    }
}
