using Kun.Authorization.Rbac.Abstractions;
using Kun.Core.MultiTenancy;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Kun.Identity.Abstractions;
using Kun.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server;

/// <summary>
/// 客户端工作区插件市场消费与个人提交接口（ADR-014、客户端第 13 节）：
/// 获取当前成员工作区已授权插件与 MCP 运行时清单、安装或卸载可选目录插件、发起并查看本人提交记录。
/// 逐请求校验当前网关换签用户主体、在任成员身份与企业空间分发范围策略。
/// </summary>
public static class MarketplaceGatewayEndpoints
{
    private static readonly PermissionEnforcedInHandlerAttribute MemberScopedInHandler =
        new("工作区插件市场端点逐请求核验网关用户主体、在任成员身份与租户组织/角色分发范围，仅操作调用方本人安装状态与提交记录。");

    /// <summary>
    /// 映射经网关的客户端工作区插件市场接口（<c>/api/marketplace/…</c>）。
    /// </summary>
    public static IEndpointRouteBuilder MapKunMarketplace(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var group = endpoints.MapGroup("/api/marketplace")
            .RequireAuthorization()
            .WithMetadata(MemberScopedInHandler);

        group.MapGet("/workspace-manifest", (Delegate)GetWorkspaceManifest);
        group.MapGet("/packages/{packageId}", (Delegate)GetPackageDetail);
        group.MapPost("/installations/{packageId}", (Delegate)InstallPackage);
        group.MapDelete("/installations/{packageId}", (Delegate)UninstallPackage);
        group.MapGet("/submissions/mine", (Delegate)ListMySubmissions);
        group.MapPost("/submissions", (Delegate)SubmitPackage);

        return endpoints;
    }

    private static async Task<IResult> GetWorkspaceManifest(HttpContext http)
    {
        NoStore(http);
        var (accounts, member, failure) = await ResolveMemberAsync(http).ConfigureAwait(false);
        if (failure is not null) return failure;

        try
        {
            var manifest = await accounts!.OrgConsole
                .WorkspaceManifestAsync(member!.TenantId, member.PersonId, member.MembershipId, http.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(manifest, OrgConsoleService.Json);
        }
        catch (ErrorException error) { return KunResults.Error(error.Error); }
    }

    private static async Task<IResult> GetPackageDetail(HttpContext http, string packageId)
    {
        NoStore(http);
        var (accounts, member, failure) = await ResolveMemberAsync(http).ConfigureAwait(false);
        if (failure is not null) return failure;

        try
        {
            var manifest = await accounts!.OrgConsole
                .WorkspaceManifestAsync(member!.TenantId, member.PersonId, member.MembershipId, http.RequestAborted)
                .ConfigureAwait(false);
            if (manifest.Catalog.All(x => x.PackageId != packageId))
                return KunResults.Error(new Error(PlatformErrors.NotFound));

            var detail = await accounts.OrgConsole
                .MarketplacePackageDetailAsync(member.TenantId, packageId, http.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(detail, OrgConsoleService.Json);
        }
        catch (ErrorException error) { return KunResults.Error(error.Error); }
    }

    private static async Task<IResult> InstallPackage(HttpContext http, string packageId, MemberPluginInstallInput? input)
    {
        NoStore(http);
        var (accounts, member, failure) = await ResolveMemberAsync(http).ConfigureAwait(false);
        if (failure is not null) return failure;

        try
        {
            var item = await accounts!.OrgConsole
                .SetMemberPluginInstallationAsync(member!.TenantId, member.PersonId, member.MembershipId, packageId, input, true, http.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(item, OrgConsoleService.Json);
        }
        catch (ErrorException error) { return KunResults.Error(error.Error); }
    }

    private static async Task<IResult> UninstallPackage(HttpContext http, string packageId)
    {
        NoStore(http);
        var (accounts, member, failure) = await ResolveMemberAsync(http).ConfigureAwait(false);
        if (failure is not null) return failure;

        try
        {
            var item = await accounts!.OrgConsole
                .SetMemberPluginInstallationAsync(member!.TenantId, member.PersonId, member.MembershipId, packageId, null, false, http.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(item, OrgConsoleService.Json);
        }
        catch (ErrorException error) { return KunResults.Error(error.Error); }
    }

    private static async Task<IResult> ListMySubmissions(HttpContext http)
    {
        NoStore(http);
        var (accounts, member, failure) = await ResolveMemberAsync(http).ConfigureAwait(false);
        if (failure is not null) return failure;

        try
        {
            var items = await accounts!.OrgConsole
                .ListMemberSubmissionsAsync(member!.TenantId, member.PersonId, http.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(new { items }, OrgConsoleService.Json);
        }
        catch (ErrorException error) { return KunResults.Error(error.Error); }
    }

    private static async Task<IResult> SubmitPackage(HttpContext http, MarketplaceSubmissionInput input)
    {
        NoStore(http);
        var (accounts, member, failure) = await ResolveMemberAsync(http).ConfigureAwait(false);
        if (failure is not null) return failure;

        try
        {
            var actor = member!.PersonId.ToString("D");
            var created = await accounts!.OrgConsole
                .SubmitMarketplacePackageAsync(member.TenantId, member.PersonId, actor, actor, input, http.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(created, OrgConsoleService.Json, statusCode: StatusCodes.Status201Created);
        }
        catch (ErrorException error) { return KunResults.Error(error.Error); }
    }

    private static async Task<(IdentityAccountService? Accounts, ConnectionService.GatewayMember? Member, IResult? Failure)> ResolveMemberAsync(HttpContext http)
    {
        var accounts = http.RequestServices.GetRequiredService<IdentityAccountGate>().Service;
        if (accounts is null) return (null, null, KunResults.Error(new Error(PlatformErrors.NotFound)));

        var current = http.RequestServices.GetService<ICurrentUser>();
        if (http.User.Identity?.IsAuthenticated != true || current is not { IsAuthenticated: true } || current.Principal is not { } principal ||
            current.UserId != principal.Subject || http.User.FindFirst("sub")?.Value != principal.Subject)
            return (null, null, KunResults.Error(new Error(PlatformErrors.Unauthenticated)));

        if (principal.Kind != PrincipalKind.User || principal.Actor is not null)
            return (null, null, KunResults.Error(new Error(PlatformErrors.AuthzDenied)));

        if (!Guid.TryParseExact(principal.Subject, "D", out var personId) || personId == Guid.Empty)
            return (null, null, KunResults.Error(new Error(PlatformErrors.Unauthenticated)));

        Guid? sessionId = null;
        if (principal.SessionId is not null)
        {
            if (!Guid.TryParseExact(principal.SessionId, "D", out var sid) || sid == Guid.Empty)
                return (null, null, KunResults.Error(new Error(PlatformErrors.Unauthenticated)));
            sessionId = sid;
        }

        var contextTenant = http.RequestServices.GetRequiredService<ITenantContext>().TenantId;
        if (principal.TenantId is null || !Guid.TryParseExact(principal.TenantId, "D", out var tenantId) || tenantId == Guid.Empty || contextTenant != tenantId)
            return (null, null, KunResults.Error(new Error(PlatformErrors.AuthzDenied)));

        Guid? membershipId = null;
        if (principal.MembershipId is not null)
        {
            if (!Guid.TryParseExact(principal.MembershipId, "D", out var mid) || mid == Guid.Empty)
                return (null, null, KunResults.Error(new Error(PlatformErrors.Unauthenticated)));
            membershipId = mid;
        }

        var member = await accounts.Connections.ResolveGatewayMemberAsync(personId, tenantId, membershipId, sessionId, principal.IdentityRevision, http.RequestAborted).ConfigureAwait(false);
        return member is null
            ? (null, null, KunResults.Error(new Error(PlatformErrors.Unauthenticated)))
            : (accounts, member, null);
    }

    private static void NoStore(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        http.Response.Headers.XContentTypeOptions = "nosniff";
    }
}
