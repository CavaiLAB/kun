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
    private static readonly object CallerKey = new();

    internal static void Map(IEndpointRouteBuilder endpoints, Func<IPluginContext> source)
    {
        var selfRoutes = endpoints.MapGroup("/api/integrations").RequireAuthorization();
        selfRoutes.MapGet("/console-access", async (HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "private, no-store";
            var current = http.RequestServices.GetRequiredService<ICurrentUser>();
            if (http.User.Identity?.IsAuthenticated != true || !current.IsAuthenticated || current.Principal is not { } principal ||
                current.UserId != principal.Subject || http.User.FindFirst("sub")?.Value != principal.Subject)
                throw IdentityAccountContext.Error(PlatformErrors.Unauthenticated);
            if (principal.Kind != PrincipalKind.User || principal.Actor is not null)
                throw Denied();

            var scope = http.RequestServices.GetRequiredService<ITenantContext>().TenantId;
            if (principal.TenantId is { } raw)
            {
                if (!Guid.TryParse(principal.Subject, out var actor) || !Guid.TryParseExact(raw, "D", out var tenantId) ||
                    tenantId == Guid.Empty || scope != tenantId)
                    throw Denied();
                return Results.Json(await Service(http).EvaluateConsoleAccessAsync(tenantId, actor, ct).ConfigureAwait(false), OrgConsoleService.Json);
            }

            if (scope is not null || http.User.FindAll("tenant_id").Any(c => c.Value.Length != 0))
                throw Denied();
            var decision = await source().Inject<ISuperadminBypass>(AuthzDefinition.SuperadminBypassKey)
                .AuthorizeAsync(new SuperadminAccess(new AuthorizationSubject(principal.Subject, null, "user"),
                    "kun.identity.server:integration:read", null, http.Request.Path, "api"), ct).ConfigureAwait(false);
            var requestedTenant = http.Request.Query["tenantId"].FirstOrDefault();
            return Results.Json(await Service(http).EvaluatePlatformConsoleAccessAsync(decision.Allow, requestedTenant, ct).ConfigureAwait(false), OrgConsoleService.Json);
        });

        selfRoutes.MapGet("/apps/{appCode}/me/permissions", async (HttpContext http, string appCode, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "private, no-store";
            var current = http.RequestServices.GetRequiredService<ICurrentUser>();
            if (http.User.Identity?.IsAuthenticated != true || !current.IsAuthenticated || current.Principal is not { } principal ||
                current.UserId != principal.Subject || http.User.FindFirst("sub")?.Value != principal.Subject ||
                !Guid.TryParse(principal.Subject, out var personId))
                throw IdentityAccountContext.Error(PlatformErrors.Unauthenticated);
            if (principal.Kind != PrincipalKind.User || principal.Actor is not null)
                throw Denied();

            Guid? tenantId = null;
            Guid? membershipId = Guid.TryParse(principal.MembershipId, out var mid) ? mid : null;
            var scope = http.RequestServices.GetRequiredService<ITenantContext>().TenantId;
            if (principal.TenantId is { } raw)
            {
                if (!Guid.TryParseExact(raw, "D", out var tid) || tid == Guid.Empty || scope != tid)
                    throw Denied();
                tenantId = tid;
            }
            else
            {
                if (scope is not null || http.User.FindAll("tenant_id").Any(c => c.Value.Length != 0))
                    throw Denied();
                var decision = await source().Inject<ISuperadminBypass>(AuthzDefinition.SuperadminBypassKey)
                    .AuthorizeAsync(new SuperadminAccess(new AuthorizationSubject(principal.Subject, null, "user"),
                        "kun.identity.server:integration:read", null, http.Request.Path, "api"), ct).ConfigureAwait(false);
                if (!decision.Allow) throw Denied();
            }

            var (snapshot, errorKind) = await Service(http).GetAppPermissionsSnapshotAsync(
                appCode,
                personId,
                tenantId,
                membershipId,
                null,
                principal.IdentityRevision ?? 0,
                ct).ConfigureAwait(false);

            return errorKind switch
            {
                null when snapshot is not null => Results.Json(snapshot, OrgConsoleService.Json),
                "not_found" => Kun.Errors.AspNetCore.KunResults.Error(new Error(PlatformErrors.NotFound)),
                "app_not_enabled" => Kun.Errors.AspNetCore.KunResults.Error(new Error(IdentityAppPermissionEndpoints.AppNotEnabled)),
                "app_access_denied" => Kun.Errors.AspNetCore.KunResults.Error(new Error(IdentityAppPermissionEndpoints.AppAccessDenied)),
                _ => Kun.Errors.AspNetCore.KunResults.Error(new Error(PlatformErrors.Unauthenticated))
            };
        });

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
                        "kun.identity.server:integration:" + permission, null, http.Request.Path, "api"), http.RequestAborted).ConfigureAwait(false);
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
        org.MapPost("/positions/{positionId:guid}/duty", (HttpContext http, Guid tenantId, Guid positionId, CancellationToken ct) =>
            Service(http).SetDutyPositionAsync(tenantId, Caller(http).Subject, positionId, ct));
        org.MapPost("/positions/{positionId:guid}/duty-user", (HttpContext http, Guid tenantId, Guid positionId, DutyUserInput input, CancellationToken ct) =>
            Service(http).SetPositionDutyUserAsync(tenantId, Caller(http).Subject, positionId, input, ct));

        org.MapPost("/groups", (HttpContext http, Guid tenantId, GroupSaveInput input, CancellationToken ct) =>
            Service(http).SaveGroupAsync(tenantId, Caller(http).Subject, null, input, ct));
        org.MapPut("/groups/{groupId:guid}", (HttpContext http, Guid tenantId, Guid groupId, GroupSaveInput input, CancellationToken ct) =>
            Service(http).SaveGroupAsync(tenantId, Caller(http).Subject, groupId, input, ct));
        org.MapDelete("/groups/{groupId:guid}", (HttpContext http, Guid tenantId, Guid groupId, CancellationToken ct) =>
            NoContent(Service(http).DeleteGroupAsync(tenantId, Caller(http).Subject, groupId, ct)));
        org.MapPost("/groups/{groupId:guid}/members", (HttpContext http, Guid tenantId, Guid groupId, GroupMembersInput input, CancellationToken ct) =>
            Service(http).ModifyGroupMembersAsync(tenantId, Caller(http).Subject, groupId, input, false, ct));
        org.MapPost("/groups/{groupId:guid}/members/remove", (HttpContext http, Guid tenantId, Guid groupId, GroupMembersInput input, CancellationToken ct) =>
            Service(http).ModifyGroupMembersAsync(tenantId, Caller(http).Subject, groupId, input, true, ct));

        org.MapGet("/members", (HttpContext http, Guid tenantId, Guid? orgId, Guid? positionId, Guid? groupId, bool? descendants,
            string? status, string? gender, string? q, int? offset, int? limit, CancellationToken ct) =>
            Service(http).MembersAsync(tenantId, orgId, positionId, groupId, descendants ?? true, status, q, offset ?? 0, limit ?? 50, ct, gender));
        org.MapPost("/members", (HttpContext http, Guid tenantId, NewOrgMember input, CancellationToken ct) =>
            Service(http).CreateMemberAsync(tenantId, Caller(http).Subject, input, ct));
        org.MapGet("/members/{membershipId:guid}", (HttpContext http, Guid tenantId, Guid membershipId, CancellationToken ct) =>
            Service(http).MemberDetailAsync(tenantId, membershipId, ct));
        org.MapPut("/members/{membershipId:guid}", (HttpContext http, Guid tenantId, Guid membershipId, UpdateOrgMemberInput input, CancellationToken ct) =>
            Service(http).UpdateMemberAsync(tenantId, Caller(http).Subject, membershipId, input, ct));
        org.MapDelete("/members/{membershipId:guid}", (HttpContext http, Guid tenantId, Guid membershipId, CancellationToken ct) =>
            NoContent(Service(http).DeleteMemberAsync(tenantId, Caller(http).Subject, membershipId, ct)));
        org.MapPut("/members/{membershipId:guid}/assignment", (HttpContext http, Guid tenantId, Guid membershipId, OrgAssignment input, CancellationToken ct) =>
            Service(http).AssignMemberAsync(tenantId, Caller(http).Subject, membershipId, input, ct));
        org.MapPost("/members/batch", (HttpContext http, Guid tenantId, OrgMemberBatch input, CancellationToken ct) =>
            Service(http).BatchMembersAsync(tenantId, Caller(http).Subject, input, ct));
        org.MapPost("/members/{membershipId:guid}/reset-password", (HttpContext http, Guid tenantId, Guid membershipId, AdminResetPasswordInput input, CancellationToken ct) =>
            NoContent(Service(http).ResetMemberPasswordAsync(tenantId, Caller(http).Subject, membershipId, input, ct)));
        org.MapPost("/members/{membershipId:guid}/unlock", (HttpContext http, Guid tenantId, Guid membershipId, CancellationToken ct) =>
            Service(http).UnlockMemberAsync(tenantId, Caller(http).Subject, membershipId, ct));
        org.MapGet("/members/{membershipId:guid}/socials", (HttpContext http, Guid tenantId, Guid membershipId, CancellationToken ct) =>
            Service(http).MemberSocialsAsync(tenantId, membershipId, ct));
        org.MapDelete("/members/{membershipId:guid}/socials/{bindingId:guid}", (HttpContext http, Guid tenantId, Guid membershipId, Guid bindingId, CancellationToken ct) =>
            NoContent(Service(http).UnbindMemberSocialAsync(tenantId, Caller(http).Subject, membershipId, bindingId, ct)));
        org.MapGet("/members/{membershipId:guid}/handover", (HttpContext http, Guid tenantId, Guid membershipId, CancellationToken ct) =>
            Service(http).HandoverPreviewAsync(tenantId, membershipId, ct));
        org.MapPost("/members/{membershipId:guid}/handover", (HttpContext http, Guid tenantId, Guid membershipId, WorkHandoverInput input, CancellationToken ct) =>
            Service(http).ExecuteHandoverAsync(tenantId, Caller(http).Subject, membershipId, input, ct));
        org.MapGet("/members/{membershipId:guid}/permissions", (HttpContext http, Guid tenantId, Guid membershipId, string? scopeType, Guid? scopeId, CancellationToken ct) =>
            Service(http).MemberPermissionsAsync(tenantId, membershipId, scopeType, scopeId, ct));

        org.MapPost("/import/preview", (BatchImportRequest input) =>
            OrgConsoleService.PreviewImport(input));
        org.MapPost("/import/commit", (HttpContext http, Guid tenantId, BatchImportRequest input, CancellationToken ct) =>
            Service(http).CommitImportAsync(tenantId, Caller(http).Subject, input, ct));
        org.MapGet("/export/{type}", (HttpContext http, Guid tenantId, string type, string? fields, int? offset, int? limit, CancellationToken ct) =>
            Service(http).ExportDataAsync(tenantId, type, fields, offset, limit, ct));

        org.MapGet("/apps", (HttpContext http, Guid tenantId, CancellationToken ct) =>
            Service(http).AppsAsync(tenantId, ct));
        org.MapPost("/apps", (HttpContext http, Guid tenantId, OrgApplicationInput input, CancellationToken ct) =>
            Service(http).SaveAppAsync(tenantId, Caller(http).Subject, Caller(http).Tenant is null, null, input, ct));
        org.MapPut("/apps/{code}", (HttpContext http, Guid tenantId, string code, OrgApplicationInput input, CancellationToken ct) =>
            Service(http).SaveAppAsync(tenantId, Caller(http).Subject, Caller(http).Tenant is null, code, input, ct));
        org.MapDelete("/apps/{code}", (HttpContext http, Guid tenantId, string code, CancellationToken ct) =>
            NoContent(Service(http).DeleteAppAsync(tenantId, Caller(http).Subject, Caller(http).Tenant is null, code, ct)));

        MapRbac(org.MapGroup("/rbac"));

        org.MapGet("/invitations", (HttpContext http, Guid tenantId, CancellationToken ct) => Service(http).InvitationsAsync(tenantId, ct));
        org.MapPost("/invitations", (HttpContext http, Guid tenantId, InvitationInput input, CancellationToken ct) =>
            Service(http).CreateInvitationsAsync(tenantId, Caller(http).Subject, input, ct));
        org.MapPut("/invitations/global-settings", (HttpContext http, Guid tenantId, GlobalInvitationSettingsInput input, CancellationToken ct) =>
            Service(http).SaveGlobalInvitationSettingsAsync(tenantId, Caller(http).Subject, input, ct));
        org.MapPut("/invitations/department-settings", (HttpContext http, Guid tenantId, DepartmentInvitationSettingsInput input, CancellationToken ct) =>
            Service(http).SaveDepartmentInvitationSettingsAsync(tenantId, Caller(http).Subject, input, ct));
        org.MapPost("/invitations/{invitationId:guid}/revoke", (HttpContext http, Guid tenantId, Guid invitationId, CancellationToken ct) =>
            NoContent(Service(http).RevokeInvitationAsync(tenantId, Caller(http).Subject, invitationId, ct)));
        org.MapPost("/applications/{applicationId:guid}/approve", (HttpContext http, Guid tenantId, Guid applicationId, ApplicationReview? input, CancellationToken ct) =>
            Service(http).ReviewAsync(tenantId, Caller(http).Subject, applicationId, true, input ?? new(), ct));
        org.MapPost("/applications/{applicationId:guid}/reject", (HttpContext http, Guid tenantId, Guid applicationId, ApplicationReview? input, CancellationToken ct) =>
            Service(http).ReviewAsync(tenantId, Caller(http).Subject, applicationId, false, input ?? new(), ct));

        var weaver = org.MapGroup("/weaver");
        weaver.MapGet("", (HttpContext http, Guid tenantId, CancellationToken ct) =>
            Service(http).GetWeaverConnectorAsync(tenantId, RequestOrigin(http), ct));
        weaver.MapPut("", (HttpContext http, Guid tenantId, WeaverConnectorInput input, CancellationToken ct) =>
            Service(http).SaveWeaverConnectorAsync(tenantId, Caller(http).Subject, input, RequestOrigin(http), ct));
        weaver.MapPost("/register", (HttpContext http, Guid tenantId, CancellationToken ct) =>
            Service(http).RegisterWeaverConnectorAsync(tenantId, Caller(http).Subject, RequestOrigin(http), ct));
        weaver.MapPost("/probe", (HttpContext http, Guid tenantId, CancellationToken ct) =>
            Service(http).ProbeWeaverConnectorAsync(tenantId, ct));
        weaver.MapPost("/sync", (HttpContext http, Guid tenantId, CancellationToken ct) =>
            Service(http).SyncWeaverDirectoryAsync(tenantId, Caller(http).Subject, RequestOrigin(http), ct));
    }

    private static string? RequestOrigin(HttpContext http) =>
        http.Request.Host.HasValue && http.Request.Scheme is "http" or "https"
            ? $"{http.Request.Scheme}://{http.Request.Host.Value}"
            : null;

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
        routes.MapPost("/roles/{roleId:guid}/bindings/batch", (HttpContext http, Guid tenantId, Guid roleId, OrgBatchBindingInput input, CancellationToken ct) =>
            Service(http).SaveBindingsBatchAsync(tenantId, Caller(http).Subject, roleId, input, ct));
        routes.MapPost("/roles/{roleId:guid}/bindings/remove", (HttpContext http, Guid tenantId, Guid roleId, OrgBatchBindingRemoveInput input, CancellationToken ct) =>
            Service(http).DeleteBindingsBatchAsync(tenantId, Caller(http).Subject, roleId, input, ct));
        routes.MapDelete("/roles/{roleId:guid}/bindings/{bindingId:guid}", (HttpContext http, Guid tenantId, Guid roleId, Guid bindingId, CancellationToken ct) =>
            NoContent(Service(http).DeleteBindingAsync(tenantId, Caller(http).Subject, roleId, bindingId, ct)));

        routes.MapPost("/identities", (HttpContext http, Guid tenantId, OrgIdentityInput input, CancellationToken ct) =>
            Service(http).SaveIdentityAsync(tenantId, Caller(http).Subject, null, input, ct));
        routes.MapPut("/identities/{identityId:guid}", (HttpContext http, Guid tenantId, Guid identityId, OrgIdentityInput input, CancellationToken ct) =>
            Service(http).SaveIdentityAsync(tenantId, Caller(http).Subject, identityId, input, ct));
        routes.MapDelete("/identities/{identityId:guid}", (HttpContext http, Guid tenantId, Guid identityId, CancellationToken ct) =>
            NoContent(Service(http).DeleteIdentityAsync(tenantId, Caller(http).Subject, identityId, ct)));
        routes.MapPost("/identities/{identityId:guid}/objects", (HttpContext http, Guid tenantId, Guid identityId, OrgIdentityObjectsInput input, CancellationToken ct) =>
            Service(http).ModifyIdentityObjectsAsync(tenantId, Caller(http).Subject, identityId, input, false, ct));
        routes.MapPost("/identities/{identityId:guid}/objects/remove", (HttpContext http, Guid tenantId, Guid identityId, OrgIdentityObjectsInput input, CancellationToken ct) =>
            Service(http).ModifyIdentityObjectsAsync(tenantId, Caller(http).Subject, identityId, input, true, ct));

        routes.MapGet("/authorize/{subjectType}/{subjectId:guid}", (HttpContext http, Guid tenantId, string subjectType, Guid subjectId, CancellationToken ct) =>
            Service(http).GetSubjectAuthorizeAsync(tenantId, subjectType, subjectId, ct));
        routes.MapPut("/authorize/{subjectType}/{subjectId:guid}", (HttpContext http, Guid tenantId, string subjectType, Guid subjectId, SubjectAuthorizeInput input, CancellationToken ct) =>
            Service(http).SaveSubjectAuthorizeAsync(tenantId, Caller(http).Subject, subjectType, subjectId, input, ct));

        routes.MapGet("/permission-groups", (HttpContext http, Guid tenantId, string? q, CancellationToken ct) =>
            Service(http).PermissionGroupsAsync(tenantId, q, ct));
        routes.MapPost("/permission-groups", (HttpContext http, Guid tenantId, OrgPermissionGroupInput input, CancellationToken ct) =>
            Service(http).SavePermissionGroupAsync(tenantId, Caller(http).Subject, null, input, ct));
        routes.MapPut("/permission-groups/{groupId:guid}", (HttpContext http, Guid tenantId, Guid groupId, OrgPermissionGroupInput input, CancellationToken ct) =>
            Service(http).SavePermissionGroupAsync(tenantId, Caller(http).Subject, groupId, input, ct));
        routes.MapDelete("/permission-groups/{groupId:guid}", (HttpContext http, Guid tenantId, Guid groupId, CancellationToken ct) =>
            NoContent(Service(http).DeletePermissionGroupAsync(tenantId, Caller(http).Subject, groupId, ct)));
        routes.MapPost("/permission-groups/{groupId:guid}/copy", (HttpContext http, Guid tenantId, Guid groupId, CancellationToken ct) =>
            Service(http).CopyPermissionGroupAsync(tenantId, Caller(http).Subject, groupId, ct));
        routes.MapPut("/permission-groups/{groupId:guid}/targets", (HttpContext http, Guid tenantId, Guid groupId, OrgPermissionGroupTargetsInput input, CancellationToken ct) =>
            Service(http).AuthorizePermissionGroupTargetsAsync(tenantId, Caller(http).Subject, groupId, input, ct));

        routes.MapGet("/actions", (HttpContext http, Guid tenantId, string? q, string? type, int? offset, int? limit, CancellationToken ct) =>
            Service(http).ActionsAsync(tenantId, q, type, offset ?? 0, limit ?? 100, ct));
        routes.MapPost("/actions", (HttpContext http, Guid tenantId, OrgActionInput input, CancellationToken ct) =>
            Service(http).SaveActionAsync(tenantId, Caller(http).Subject, null, input, ct));
        routes.MapPut("/actions/{actionId:guid}", (HttpContext http, Guid tenantId, Guid actionId, OrgActionInput input, CancellationToken ct) =>
            Service(http).SaveActionAsync(tenantId, Caller(http).Subject, actionId, input, ct));
        routes.MapDelete("/actions/{actionId:guid}", (HttpContext http, Guid tenantId, Guid actionId, CancellationToken ct) =>
            NoContent(Service(http).DeleteActionAsync(tenantId, Caller(http).Subject, actionId, ct)));

        MapMenus(routes.MapGroup("/menus"));
    }

    private static void MapMenus(RouteGroupBuilder menus)
    {
        menus.MapGet("", (HttpContext http, Guid tenantId, string? systemScope, string? appCode, string? category, string? enabled, string? q, CancellationToken ct) =>
            Service(http).MenusAsync(tenantId, systemScope, appCode, category, enabled, q, ct));
        menus.MapPost("", (HttpContext http, Guid tenantId, OrgMenuInput input, CancellationToken ct) =>
            Service(http).SaveMenuAsync(tenantId, Caller(http).Subject, null, input, ct));
        menus.MapPut("/{menuId}", (HttpContext http, Guid tenantId, string menuId, OrgMenuInput input, CancellationToken ct) =>
            Service(http).SaveMenuAsync(tenantId, Caller(http).Subject, menuId, input, ct));
        menus.MapDelete("/{menuId}", (HttpContext http, Guid tenantId, string menuId, CancellationToken ct) =>
            NoContent(Service(http).DeleteMenuAsync(tenantId, Caller(http).Subject, menuId, ct)));
        menus.MapGet("/{menuId}/export", (HttpContext http, Guid tenantId, string menuId, CancellationToken ct) =>
            Service(http).ExportMenuTemplateAsync(tenantId, menuId, ct));
        menus.MapPost("/import", (HttpContext http, Guid tenantId, MenuTemplateImportInput input, CancellationToken ct) =>
            Service(http).ImportMenuTemplateAsync(tenantId, Caller(http).Subject, input, ct));

        menus.MapPost("/{menuId}/buttons", (HttpContext http, Guid tenantId, string menuId, OrgMenuButtonInput input, CancellationToken ct) =>
            Service(http).SaveMenuButtonAsync(tenantId, Caller(http).Subject, menuId, null, input, ct));
        menus.MapPut("/{menuId}/buttons/{buttonId:guid}", (HttpContext http, Guid tenantId, string menuId, Guid buttonId, OrgMenuButtonInput input, CancellationToken ct) =>
            Service(http).SaveMenuButtonAsync(tenantId, Caller(http).Subject, menuId, buttonId, input, ct));
        menus.MapDelete("/{menuId}/buttons/{buttonId:guid}", (HttpContext http, Guid tenantId, string menuId, Guid buttonId, CancellationToken ct) =>
            NoContent(Service(http).DeleteMenuButtonAsync(tenantId, Caller(http).Subject, menuId, buttonId, ct)));
        menus.MapPost("/{menuId}/buttons/import-actions", (HttpContext http, Guid tenantId, string menuId, MenuImportActionsInput input, CancellationToken ct) =>
            Service(http).ImportMenuButtonsFromActionsAsync(tenantId, Caller(http).Subject, menuId, input, ct));

        menus.MapPost("/{menuId}/forms", (HttpContext http, Guid tenantId, string menuId, OrgMenuFieldInput input, CancellationToken ct) =>
            Service(http).SaveMenuFieldAsync(tenantId, Caller(http).Subject, menuId, "form", null, input, ct));
        menus.MapPut("/{menuId}/forms/{fieldId:guid}", (HttpContext http, Guid tenantId, string menuId, Guid fieldId, OrgMenuFieldInput input, CancellationToken ct) =>
            Service(http).SaveMenuFieldAsync(tenantId, Caller(http).Subject, menuId, "form", fieldId, input, ct));
        menus.MapDelete("/{menuId}/forms/{fieldId:guid}", (HttpContext http, Guid tenantId, string menuId, Guid fieldId, CancellationToken ct) =>
            NoContent(Service(http).DeleteMenuFieldAsync(tenantId, Caller(http).Subject, menuId, "form", fieldId, ct)));
        menus.MapPost("/{menuId}/forms/batch", (HttpContext http, Guid tenantId, string menuId, MenuBatchFieldsInput input, CancellationToken ct) =>
            Service(http).BatchSaveMenuFieldsAsync(tenantId, Caller(http).Subject, menuId, "form", input, ct));

        menus.MapPost("/{menuId}/columns", (HttpContext http, Guid tenantId, string menuId, OrgMenuFieldInput input, CancellationToken ct) =>
            Service(http).SaveMenuFieldAsync(tenantId, Caller(http).Subject, menuId, "column", null, input, ct));
        menus.MapPut("/{menuId}/columns/{fieldId:guid}", (HttpContext http, Guid tenantId, string menuId, Guid fieldId, OrgMenuFieldInput input, CancellationToken ct) =>
            Service(http).SaveMenuFieldAsync(tenantId, Caller(http).Subject, menuId, "column", fieldId, input, ct));
        menus.MapDelete("/{menuId}/columns/{fieldId:guid}", (HttpContext http, Guid tenantId, string menuId, Guid fieldId, CancellationToken ct) =>
            NoContent(Service(http).DeleteMenuFieldAsync(tenantId, Caller(http).Subject, menuId, "column", fieldId, ct)));
        menus.MapPost("/{menuId}/columns/batch", (HttpContext http, Guid tenantId, string menuId, MenuBatchFieldsInput input, CancellationToken ct) =>
            Service(http).BatchSaveMenuFieldsAsync(tenantId, Caller(http).Subject, menuId, "column", input, ct));

        menus.MapPost("/{menuId}/data-schemes", (HttpContext http, Guid tenantId, string menuId, OrgMenuDataSchemeInput input, CancellationToken ct) =>
            Service(http).SaveMenuDataSchemeAsync(tenantId, Caller(http).Subject, menuId, null, input, ct));
        menus.MapPut("/{menuId}/data-schemes/{schemeId:guid}", (HttpContext http, Guid tenantId, string menuId, Guid schemeId, OrgMenuDataSchemeInput input, CancellationToken ct) =>
            Service(http).SaveMenuDataSchemeAsync(tenantId, Caller(http).Subject, menuId, schemeId, input, ct));
        menus.MapDelete("/{menuId}/data-schemes/{schemeId:guid}", (HttpContext http, Guid tenantId, string menuId, Guid schemeId, CancellationToken ct) =>
            NoContent(Service(http).DeleteMenuDataSchemeAsync(tenantId, Caller(http).Subject, menuId, schemeId, ct)));
        menus.MapPost("/{menuId}/data-schemes/preset-all", (HttpContext http, Guid tenantId, string menuId, CancellationToken ct) =>
            Service(http).CreatePresetAllDataSchemeAsync(tenantId, Caller(http).Subject, menuId, ct));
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
        group.MapPost("/discover", (HttpContext http, McpDiscoverInput input, CancellationToken ct) =>
            Service(http).DiscoverMcpServiceAsync(Caller(http).Tenant, input, ct));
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
        group.MapDelete("/packages/{id}", (HttpContext http, string id, CancellationToken ct) =>
            NoContent(Service(http).DeleteMarketplacePackageAsync(Caller(http).Tenant, Caller(http).Subject, id, ct)));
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
