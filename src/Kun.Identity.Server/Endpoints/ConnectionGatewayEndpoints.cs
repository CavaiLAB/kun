using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kun.Authorization.Rbac.Abstractions;
using Kun.Core.MultiTenancy;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Kun.Identity.Abstractions;
using Kun.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server;

/// <summary>
/// 连接器代持授权经网关的 HTTP 接口（ADR-025 取舍八、契约 <c>connections-gateway.openapi.json</c>）：
/// 本人连接列表（<c>GET /api/connections</c>）以及租户管理员的四个管理接口（<c>/api/connections/admin/…</c>）。
/// 声明两个权限点并由宿主经 <c>requirePermission</c> 接入 <c>Kun.Authorization</c>；只收用户主体，服务主体、委托主体（带 <c>act</c>）一律 403。
/// </summary>
[Permission("connection", "read")]
[Permission("connection", "manage", Risk = PermissionRisk.High)]
public static class ConnectionGatewayEndpoints
{
    /// <summary>查看本租户连接器启用状态与成员连接列表的权限点。</summary>
    public const string ReadPermission = "kun.identity.server:connection:read";
    /// <summary>开关本租户连接器与收回成员连接的权限点。</summary>
    public const string ManagePermission = "kun.identity.server:connection:manage";

    private const int MaxBodyBytes = 16 * 1024;
    private static readonly PermissionEnforcedInHandlerAttribute SelfListInHandler =
        new("GET /api/connections 只返回当前已认证用户本人在当前租户的连接状态，不涉及其他成员或管理操作，不需要 RBAC 权限点。");

    /// <summary>
    /// 映射经网关的连接查询与管理接口。宿主须先装配网关 S2S 认证、可信租户边界、错误映射与权限执行；
    /// <paramref name="requirePermission"/> 为管理接口附加权限点检查（例如 <c>(route, permission) =&gt; route.RequireKunPermission(permission)</c>）。
    /// </summary>
    public static IEndpointRouteBuilder MapKunConnections(this IEndpointRouteBuilder endpoints, Action<RouteHandlerBuilder, string> requirePermission)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(requirePermission);

        endpoints.MapGet("/api/connections", (Delegate)ListSelf)
            .RequireAuthorization()
            .WithMetadata(SelfListInHandler);

        const string mcp = "/api/connections/{connectorId}/mcp";
        var memberOnly = new PermissionEnforcedInHandlerAttribute("代发逐次验证网关用户主体、在任成员、启用状态和成员本人的授权。");
        foreach (var method in new[] { "GET", "POST", "DELETE" })
            endpoints.MapMethods(mcp, [method], (Delegate)Broker).RequireAuthorization().WithMetadata(memberOnly, ConnectionBrokerLogFilter.Metadata);
        // 精确模板的低优先级端点给其他方法返回统一错误，同时避免通配子路径进入代发。
        endpoints.Map(mcp, (Delegate)Broker).WithOrder(1).RequireAuthorization().WithMetadata(memberOnly, ConnectionBrokerLogFilter.Metadata).ExcludeFromDescription();
        var usage = endpoints.MapGet("/api/connections/admin/usage", (Delegate)TenantUsage);
        requirePermission(usage, ReadPermission);

        var listConnectors = endpoints.MapGet("/api/connections/admin/connectors", (Delegate)ListTenantConnectors);
        requirePermission(listConnectors, ReadPermission);

        var setConnector = endpoints.MapPut("/api/connections/admin/connectors/{connectorId}", (Delegate)SetTenantConnector);
        requirePermission(setConnector, ManagePermission);

        var listGrants = endpoints.MapGet("/api/connections/admin/grants", (Delegate)ListTenantGrants);
        requirePermission(listGrants, ReadPermission);

        var revokeGrant = endpoints.MapPost("/api/connections/admin/grants/{grantId}:revoke", (Delegate)RevokeGrant);
        requirePermission(revokeGrant, ManagePermission);

        return endpoints;
    }

    // ---- 响应模型 ----

    private sealed record TenantConnectorBody(
        [property: JsonPropertyName("connector")] IdentityConnectionEndpoints.ConnectorRefBody Connector,
        [property: JsonPropertyName("enabled")] bool Enabled,
        [property: JsonPropertyName("revision")] long Revision,
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("connected_members")] long ConnectedMembers);

    private sealed record TenantConnectorListBody([property: JsonPropertyName("items")] IReadOnlyList<TenantConnectorBody> Items);

    private sealed record ConnectorEnabledStateBody(
        [property: JsonPropertyName("enabled")] bool Enabled,
        [property: JsonPropertyName("revision")] long Revision,
        [property: JsonPropertyName("revoking")] long Revoking);

    private sealed record GrantMemberBody(
        [property: JsonPropertyName("membership_id")] Guid MembershipId,
        [property: JsonPropertyName("display_name")] string DisplayName);

    // 严格遵守 D25.15：只有五个字段，不带用量、最近使用时间或授权范围。
    private sealed record GrantBody(
        [property: JsonPropertyName("id")] Guid Id,
        [property: JsonPropertyName("member")] GrantMemberBody Member,
        [property: JsonPropertyName("connector_id")] string ConnectorId,
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("connected_at")] DateTimeOffset ConnectedAt);

    private sealed record GrantListBody(
        [property: JsonPropertyName("items")] IReadOnlyList<GrantBody> Items,
        [property: JsonPropertyName("total")] long Total);

    // ---- 端点 ----

    private static async Task<IResult> ListSelf(HttpContext http)
    {
        NoStore(http);
        if (Accounts(http) is not { } accounts) return NotFound();
        var resolved = await ResolveCallerAsync(http, accounts, allowPlatform: true).ConfigureAwait(false);
        if (resolved.Failure is { } failure) return failure;
        if (resolved.Member is null)
            return Results.Json(new IdentityConnectionEndpoints.ConnectionListBody([]), IdentityAccountEndpoints.JsonOptions);
        if (!await accounts.Connections.FeatureAsync("connections.view", resolved.Member.PersonId, resolved.Member.TenantId,
            resolved.Member.MembershipId, null, http.RequestAborted).ConfigureAwait(false)) return KunResults.Error(new Error(PlatformErrors.NotFound));
        var items = await accounts.Connections.ListMemberConnectionsAsync(resolved.Member.TenantId, resolved.Member.MembershipId, http.RequestAborted).ConfigureAwait(false);
        return Results.Json(IdentityConnectionEndpoints.RenderList(items), IdentityAccountEndpoints.JsonOptions);
    }

    private static async Task<IResult> Broker(HttpContext http, string connectorId)
    {
        NoStore(http);
        if (Accounts(http) is not { } accounts) return NotFound();
        var caller = await ResolveCallerAsync(http, accounts, allowPlatform: true, requireMembership: true).ConfigureAwait(false);
        if (caller.Failure is { } failure) return failure;
        if (caller.Member is null) return KunResults.Error(new Error(IdentityErrors.ConnectionNotEnabled));
        try
        {
            await accounts.Connections.BrokerAsync(caller.Member, connectorId, http).ConfigureAwait(false);
            return Results.Empty;
        }
        catch (Exception) when (http.Response.HasStarted || http.RequestAborted.IsCancellationRequested)
        {
            http.Abort();
            return Results.Empty;
        }
        catch (ErrorException error)
        {
            if (error.Error.Code == PlatformErrors.RateLimited) http.Response.Headers.RetryAfter = "1";
            if (error.Error.Code == PlatformErrors.MethodNotAllowed) http.Response.Headers.Allow = "GET, POST, DELETE";
            return KunResults.Error(error.Error);
        }
        catch (Exception) { return KunResults.Error(new Error(PlatformErrors.Unavailable)); }
    }

    private static async Task<IResult> TenantUsage(HttpContext http)
    {
        NoStore(http);
        if (Accounts(http) is not { } accounts) return NotFound();
        var caller = await ResolveCallerAsync(http, accounts, allowPlatform: false).ConfigureAwait(false);
        if (caller.Failure is { } failure) return failure;
        try
        {
            var report = await accounts.Connections.UsageAsync(caller.Member!.TenantId, null, http.Request.Query, true, http.RequestAborted).ConfigureAwait(false);
            return Results.Json(report, IdentityAccountEndpoints.JsonOptions);
        }
        catch (ErrorException error) { return KunResults.Error(error.Error); }
    }

    private static async Task<IResult> ListTenantConnectors(HttpContext http)
    {
        NoStore(http);
        if (Accounts(http) is not { } accounts) return NotFound();
        var resolved = await ResolveCallerAsync(http, accounts, allowPlatform: false).ConfigureAwait(false);
        if (resolved.Failure is { } failure) return failure;
        var items = await accounts.Connections.ListTenantConnectorsAsync(resolved.Member!.TenantId, http.RequestAborted).ConfigureAwait(false);
        return Results.Json(new TenantConnectorListBody([.. items.Select(item => new TenantConnectorBody(
            new IdentityConnectionEndpoints.ConnectorRefBody(item.Connector.Id, item.Connector.DisplayName),
            item.Enabled, item.Revision, item.Status, item.ConnectedMembers))]), IdentityAccountEndpoints.JsonOptions);
    }

    private static async Task<IResult> SetTenantConnector(HttpContext http, string connectorId)
    {
        NoStore(http);
        if (Accounts(http) is not { } accounts) return NotFound();
        var resolved = await ResolveCallerAsync(http, accounts, allowPlatform: false).ConfigureAwait(false);
        if (resolved.Failure is { } failure) return failure;
        if (!await accounts.Connections.FeatureAsync("connections.manage", resolved.Member!.PersonId, resolved.Member.TenantId,
            resolved.Member.MembershipId, connectorId, http.RequestAborted).ConfigureAwait(false)) return NotFound();
        if (!http.Request.HasJsonContentType()) return KunResults.Error(new Error(PlatformErrors.UnsupportedMediaType));
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = MaxBodyBytes;
        if (http.Request.ContentLength is > MaxBodyBytes)
        {
            http.Response.Headers.Connection = "close";
            return KunResults.Error(new Error(PlatformErrors.PayloadTooLarge));
        }

        var parsed = await ReadSetEnabledBodyAsync(http).ConfigureAwait(false);
        if (parsed.Error is { } bodyError) return KunResults.Error(bodyError);
        if (!ConnectorRegistry.IsValidId(connectorId)) return NotFound();
        try
        {
            var state = await accounts.Connections.SetTenantConnectorEnabledAsync(resolved.Member!.TenantId, resolved.Member.PersonId,
                connectorId, parsed.Enabled, parsed.ExpectedRevision, http.RequestAborted).ConfigureAwait(false);
            return Results.Json(new ConnectorEnabledStateBody(state.Enabled, state.Revision, state.Revoking), IdentityAccountEndpoints.JsonOptions);
        }
        catch (ErrorException error) { return KunResults.Error(error.Error); }
    }

    private static async Task<IResult> ListTenantGrants(HttpContext http)
    {
        NoStore(http);
        if (Accounts(http) is not { } accounts) return NotFound();
        var resolved = await ResolveCallerAsync(http, accounts, allowPlatform: false).ConfigureAwait(false);
        if (resolved.Failure is { } failure) return failure;

        if (!TryReadSingleQuery(http, "connector", out var connectorFilter))
            return KunResults.Error(SignInPipelineService.Field(PlatformErrors.ValueNotAllowed, "#/connector"));
        if (string.IsNullOrEmpty(connectorFilter)) connectorFilter = null;

        if (!TryReadIntQuery(http, "limit", 50, out var limit))
            return KunResults.Error(SignInPipelineService.Field(PlatformErrors.OutOfRange, "#/limit"));
        if (!TryReadIntQuery(http, "offset", 0, out var offset))
            return KunResults.Error(SignInPipelineService.Field(PlatformErrors.OutOfRange, "#/offset"));

        try
        {
            var page = await accounts.Connections.ListTenantGrantsAsync(resolved.Member!.TenantId, connectorFilter, limit, offset, http.RequestAborted).ConfigureAwait(false);
            return Results.Json(new GrantListBody([.. page.Items.Select(item => new GrantBody(
                item.Id, new GrantMemberBody(item.Member.MembershipId, item.Member.DisplayName),
                item.ConnectorId, item.Status, item.ConnectedAt))], page.Total), IdentityAccountEndpoints.JsonOptions);
        }
        catch (ErrorException error) { return KunResults.Error(error.Error); }
    }

    private static async Task<IResult> RevokeGrant(HttpContext http, string grantId)
    {
        NoStore(http);
        if (Accounts(http) is not { } accounts) return NotFound();
        var resolved = await ResolveCallerAsync(http, accounts, allowPlatform: false).ConfigureAwait(false);
        if (resolved.Failure is { } failure) return failure;
        if (!Guid.TryParseExact(grantId, "D", out var parsedGrantId)) return NotFound();
        try
        {
            var result = await accounts.Connections.RevokeGrantAsync(resolved.Member!.TenantId, resolved.Member.PersonId, parsedGrantId, http.RequestAborted).ConfigureAwait(false);
            return Results.Json(new IdentityConnectionEndpoints.RevocationResultBody(result), IdentityAccountEndpoints.JsonOptions);
        }
        catch (ErrorException error) { return KunResults.Error(error.Error); }
    }

    // ---- 调用方认证与解析 ----

    private sealed record ResolvedCaller(ConnectionService.GatewayMember? Member, IResult? Failure);

    private static async Task<ResolvedCaller> ResolveCallerAsync(HttpContext http, IdentityAccountService accounts, bool allowPlatform, bool requireMembership = false)
    {
        var current = http.RequestServices.GetService<ICurrentUser>();
        if (http.User.Identity?.IsAuthenticated != true || current is not { IsAuthenticated: true } || current.Principal is not { } principal ||
            current.UserId != principal.Subject || http.User.FindFirst("sub")?.Value != principal.Subject)
            return new(null, Unauthenticated());

        if (principal.Kind != PrincipalKind.User || principal.Actor is not null)
            return new(null, Denied());

        if (!Guid.TryParseExact(principal.Subject, "D", out var personId) || personId == Guid.Empty)
            return new(null, Unauthenticated());

        Guid? sessionId = null;
        if (principal.SessionId is not null)
        {
            if (!Guid.TryParseExact(principal.SessionId, "D", out var sid) || sid == Guid.Empty)
                return new(null, Unauthenticated());
            sessionId = sid;
        }

        var contextTenant = http.RequestServices.GetRequiredService<ITenantContext>().TenantId;
        if (principal.TenantId is null)
        {
            if (contextTenant is not null) return new(null, Denied());
            if (!allowPlatform) return new(null, Denied());
            var active = await accounts.Connections.IsGatewayPlatformUserActiveAsync(personId, sessionId, principal.IdentityRevision, http.RequestAborted).ConfigureAwait(false);
            return active ? new(null, null) : new(null, Unauthenticated());
        }

        if (!Guid.TryParseExact(principal.TenantId, "D", out var tenantId) || tenantId == Guid.Empty || contextTenant != tenantId)
            return new(null, Denied());

        Guid? membershipId = null;
        if (principal.MembershipId is not null)
        {
            if (!Guid.TryParseExact(principal.MembershipId, "D", out var mid) || mid == Guid.Empty)
                return new(null, Unauthenticated());
            membershipId = mid;
        }

        if (requireMembership && membershipId is null) return new(null, Denied());
        if (requireMembership && sessionId is null) return new(null, Unauthenticated());
        var member = await accounts.Connections.ResolveGatewayMemberAsync(personId, tenantId, membershipId, sessionId, principal.IdentityRevision, http.RequestAborted).ConfigureAwait(false);
        return member is null ? new(null, Unauthenticated()) : new(member, null);
    }

    // ---- 输入校验 ----

    private static async Task<(bool Enabled, long ExpectedRevision, Error? Error)> ReadSetEnabledBodyAsync(HttpContext http)
    {
        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(http.Request.Body, new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false }, http.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException) { return (false, 0, new Error(PlatformErrors.BadRequest)); }
        catch (BadHttpRequestException error) when (error.StatusCode == StatusCodes.Status413PayloadTooLarge) { return (false, 0, new Error(PlatformErrors.PayloadTooLarge)); }
        catch (BadHttpRequestException) { return (false, 0, new Error(PlatformErrors.BadRequest)); }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (false, 0, new Error(PlatformErrors.BadRequest));
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name is not ("enabled" or "expected_revision"))
                    return (false, 0, new Error(PlatformErrors.BadRequest));
            }

            var errors = new List<FieldError>();
            bool enabled = false;
            if (!root.TryGetProperty("enabled", out var enabledNode) || enabledNode.ValueKind == JsonValueKind.Null)
                errors.Add(new FieldError(PlatformErrors.Required, "#/enabled"));
            else if (enabledNode.ValueKind is JsonValueKind.True or JsonValueKind.False)
                enabled = enabledNode.GetBoolean();
            else
                errors.Add(new FieldError(PlatformErrors.TypeMismatch, "#/enabled"));

            long expectedRevision = 0;
            if (!root.TryGetProperty("expected_revision", out var revisionNode) || revisionNode.ValueKind == JsonValueKind.Null)
                errors.Add(new FieldError(PlatformErrors.Required, "#/expected_revision"));
            else if (revisionNode.ValueKind != JsonValueKind.Number || !revisionNode.TryGetInt64(out expectedRevision))
                errors.Add(new FieldError(PlatformErrors.TypeMismatch, "#/expected_revision"));
            else if (expectedRevision < 0)
                errors.Add(new FieldError(PlatformErrors.OutOfRange, "#/expected_revision"));

            if (errors.Count > 0) return (false, 0, new Error(PlatformErrors.InputInvalid) { Errors = errors });
            return (enabled, expectedRevision, null);
        }
    }

    private static bool TryReadSingleQuery(HttpContext http, string key, out string? value)
    {
        value = null;
        if (!http.Request.Query.TryGetValue(key, out var values)) return true;
        if (values.Count != 1) return false;
        value = values[0];
        return true;
    }

    private static bool TryReadIntQuery(HttpContext http, string key, int fallback, out int value)
    {
        value = fallback;
        if (!TryReadSingleQuery(http, key, out var raw)) return false;
        if (string.IsNullOrEmpty(raw)) return true;
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static IdentityAccountService? Accounts(HttpContext http) => http.RequestServices.GetRequiredService<IdentityAccountGate>().Service;
    private static KunErrorResult NotFound() => KunResults.Error(new Error(PlatformErrors.NotFound));
    private static KunErrorResult Unauthenticated() => KunResults.Error(new Error(PlatformErrors.Unauthenticated));
    private static KunErrorResult Denied() => KunResults.Error(new Error(PlatformErrors.AuthzDenied));

    private static void NoStore(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        http.Response.Headers.XContentTypeOptions = "nosniff";
    }
}
