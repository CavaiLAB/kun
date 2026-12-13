using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server;

/// <summary>
/// 连接器代持授权给账号页用的 HTTP 接口（ADR-025 取舍八、契约 <c>connections-account.openapi.json</c>）：
/// 列出本人连接、发起连接、对方回调 <c>/connect/grant/callback/{connectorId}</c>、读流程结果与本人断开。
/// 全部认账号 Cookie 并对照数据库实时核验，写接口要求防伪令牌；响应头由 <c>UseKunIdentityServer</c> 统一设为 no-store。
/// </summary>
internal static class IdentityConnectionEndpoints
{
    private const int MaxCallbackParameters = 32;
    private const int MaxCallbackValue = 4096;

    internal const string CallbackPrefix = "/connect/grant/callback/";

    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        var prefix = IdentityAccountEndpoints.Prefix;
        endpoints.MapGet(prefix + "/connections", (Delegate)List);
        endpoints.MapGet(prefix + "/connections/usage", (Delegate)Usage);
        endpoints.MapPost(prefix + "/connections/{connectorId}/begin", (Delegate)Begin);
        endpoints.MapGet(CallbackPrefix + "{connectorId}", (Delegate)Callback);
        endpoints.MapGet(prefix + "/connection-flows/{flow}", (Delegate)Flow);
        endpoints.MapPost(prefix + "/connections/{connectorId}:disconnect", (Delegate)Disconnect);
        // 身份服务保留的本人恢复入口，不依赖连接器组件的装配或新增授权策略。
        endpoints.MapPost(prefix + "/recovery/connections/{connectorId}:disconnect", (Delegate)Disconnect);
    }

    // ---- 请求与响应 ----

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record BeginBody([property: JsonPropertyName("return_url")] string? ReturnUrl = null);

    internal sealed record ConnectorRefBody(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("display_name")] string DisplayName);

    internal sealed record ConnectionBody(
        [property: JsonPropertyName("connector")] ConnectorRefBody Connector,
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("connected_at")] DateTimeOffset? ConnectedAt = null,
        [property: JsonPropertyName("scopes")] IReadOnlyList<string>? Scopes = null,
        [property: JsonPropertyName("reauth_reason")] string? ReauthReason = null);

    internal sealed record ConnectionListBody([property: JsonPropertyName("items")] IReadOnlyList<ConnectionBody> Items);

    private sealed record ConnectionStartBody(
        [property: JsonPropertyName("flow")] string Flow,
        [property: JsonPropertyName("redirect_uri")] string RedirectUri,
        [property: JsonPropertyName("expires_at")] DateTimeOffset ExpiresAt);

    private sealed record ConnectionFlowBody(
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("connector")] ConnectorRefBody Connector,
        [property: JsonPropertyName("error")] JsonElement? Error = null,
        [property: JsonPropertyName("return_url")] string? ReturnUrl = null);

    internal sealed record RevocationResultBody([property: JsonPropertyName("upstream_revocation")] string UpstreamRevocation);

    // ---- 端点 ----

    private static IdentityAccountService? Accounts(HttpContext http) => http.RequestServices.GetRequiredService<IdentityAccountGate>().Service;

    private static KunErrorResult NotFound() => KunResults.Error(new Error(PlatformErrors.NotFound));
    private static KunErrorResult Unauthenticated() => KunResults.Error(new Error(PlatformErrors.Unauthenticated));

    private static async Task<SessionCenterService.SessionCaller?> CallerAsync(HttpContext http, IdentityAccountService accounts)
    {
        if (await IdentityAccountEndpoints.CurrentSession(http).ConfigureAwait(false) is not { } current) return null;
        return await accounts.Sessions.ResolveCallerAsync(current, http.RequestAborted).ConfigureAwait(false);
    }

    private static async Task<IResult> Usage(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (Accounts(http) is not { } accounts) return NotFound();
        if (await CallerAsync(http, accounts).ConfigureAwait(false) is not { } caller) return Unauthenticated();
        try
        {
            var report = await accounts.Connections.UsageAsync(caller.TenantId, caller.MembershipId, http.Request.Query, false, http.RequestAborted).ConfigureAwait(false);
            return Results.Json(report, IdentityAccountEndpoints.JsonOptions);
        }
        catch (ErrorException error) { return KunResults.Error(error.Error); }
    }

    private static async Task<IResult> List(HttpContext http)
    {
        if (Accounts(http) is not { } accounts) return NotFound();
        if (await CallerAsync(http, accounts).ConfigureAwait(false) is not { } caller) return Unauthenticated();
        if (caller.TenantId is { } tenant && caller.MembershipId is { } member &&
            !await accounts.Connections.FeatureAsync("connections.view", caller.PersonId, tenant, member, null, http.RequestAborted).ConfigureAwait(false)) return NotFound();
        var items = await accounts.Connections.ListMemberConnectionsAsync(caller.TenantId, caller.MembershipId, http.RequestAborted).ConfigureAwait(false);
        return Results.Json(RenderList(items), IdentityAccountEndpoints.JsonOptions);
    }

    private static async Task<IResult> Begin(HttpContext http, string connectorId)
    {
        if (Accounts(http) is not { } accounts) return NotFound();
        if (await IdentityAccountEndpoints.Guard(http).ConfigureAwait(false) is { } rejected) return rejected;
        if (await CallerAsync(http, accounts).ConfigureAwait(false) is not { } caller) return Unauthenticated();
        var body = await IdentityAccountEndpoints.Read<BeginBody>(http).ConfigureAwait(false);
        if (body is null) return IdentityAccountEndpoints.BadInput();
        if (!ConnectorRegistry.IsValidId(connectorId)) return NotFound();
        var browser = IdentityConnectorEndpoints.EnsureBrowser(http);
        var result = await accounts.Connections.BeginConnectionAsync(caller, connectorId, body.ReturnUrl, browser,
            CallbackUri(http, connectorId), IdentityAccountEndpoints.ContextOf(http), http.RequestAborted).ConfigureAwait(false);
        if (result.Error is { } error)
        {
            if (result.RetryAfter is { } wait)
                http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            return KunResults.Error(error);
        }
        return Results.Json(new ConnectionStartBody(result.Flow!.Value.ToString("D"), result.RedirectUri!.AbsoluteUri, result.ExpiresAt!.Value),
            IdentityAccountEndpoints.JsonOptions);
    }

    private static async Task<IResult> Callback(HttpContext http, string connectorId)
    {
        if (Accounts(http) is not { } accounts) return NotFound();
        if (!ConnectorRegistry.IsValidId(connectorId)) return NotFound();
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        var malformed = http.Request.Query.Count > MaxCallbackParameters;
        // 同名参数重复出现一律视为篡改（契约草案第 5.5 节），直接回 422 不跳转。
        foreach (var (name, values) in http.Request.Query)
        {
            if (values.Count != 1 || values[0] is not { } value || value.Length > MaxCallbackValue)
            {
                malformed = true;
                break;
            }
            parameters[name] = value;
        }
        var cookieSession = await IdentityAccountEndpoints.CurrentSession(http).ConfigureAwait(false);
        var result = await accounts.Connections.CompleteConnectionAsync(connectorId, parameters, malformed,
            IdentityConnectorEndpoints.BrowserSecret(http), cookieSession, CallbackUri(http, connectorId), http.RequestAborted).ConfigureAwait(false);
        if (result.Flow is not { } flow)
            return KunResults.Error(result.Error ?? new Error(PlatformErrors.NotFound));
        var landing = accounts.Connections.LandingPath
            ?? (http.RequestServices.GetService<ConnectorRegistry>()?.Find(connectorId)?.SourceKind == "managed"
                ? "/login/account/connections"
                : throw new InvalidOperationException("已登记连接器但缺少回调落点配置。"));
        return Results.Redirect(http.Request.PathBase + landing + "?flow=" + flow.ToString("D"));
    }

    private static async Task<IResult> Flow(HttpContext http, string flow)
    {
        if (Accounts(http) is not { } accounts) return NotFound();
        if (await CallerAsync(http, accounts).ConfigureAwait(false) is not { } caller) return Unauthenticated();
        if (!Guid.TryParseExact(flow, "D", out var flowId)) return NotFound();
        var view = await accounts.Connections.GetConnectionFlowAsync(flowId, caller, IdentityConnectorEndpoints.BrowserSecret(http), http.RequestAborted).ConfigureAwait(false);
        if (view is null) return NotFound();
        JsonElement? errorElement = null;
        if (view.Error is { } failure)
        {
            var catalog = http.RequestServices.GetRequiredService<ErrorCatalog>();
            var trace = Activity.Current is { } activity && activity.TraceId != default
                ? activity.TraceId.ToHexString() : ActivityTraceId.CreateRandom().ToHexString();
            var detail = catalog.CreateDetail(failure, trace, CultureInfo.CurrentUICulture);
            errorElement = JsonSerializer.SerializeToElement(detail, ErrorDetailJson.TypeInfo);
        }
        return Results.Json(new ConnectionFlowBody(view.Status, new ConnectorRefBody(view.Connector.Id, view.Connector.DisplayName), errorElement, view.ReturnUrl),
            IdentityAccountEndpoints.JsonOptions);
    }

    private static async Task<IResult> Disconnect(HttpContext http, string connectorId)
    {
        if (Accounts(http) is not { } accounts) return NotFound();
        if (await IdentityAccountEndpoints.GuardAction(http).ConfigureAwait(false) is { } rejected) return rejected;
        if (await CallerAsync(http, accounts).ConfigureAwait(false) is not { } caller) return Unauthenticated();
        if (!ConnectorRegistry.IsValidId(connectorId)) return NotFound();
        try
        {
            var result = await accounts.Connections.DisconnectAsync(caller, connectorId, http.RequestAborted).ConfigureAwait(false);
            return Results.Json(new RevocationResultBody(result), IdentityAccountEndpoints.JsonOptions);
        }
        catch (ErrorException error) { return KunResults.Error(error.Error); }
    }

    // ---- 公共 ----

    internal static ConnectionListBody RenderList(IReadOnlyList<ConnectionService.MemberConnectionView> items) =>
        new([.. items.Select(item => new ConnectionBody(
            new ConnectorRefBody(item.Connector.Id, item.Connector.DisplayName),
            item.Status, item.ConnectedAt, item.Scopes, item.ReauthReason))]);

    // 回调地址只取受信 issuer，不取请求的 Host 头。
    private static Uri CallbackUri(HttpContext http, string connectorId)
    {
        var issuer = http.RequestServices.GetRequiredService<IdentityServerOptions>().Issuer.AbsoluteUri;
        return new Uri(new Uri(issuer.EndsWith('/') ? issuer : issuer + "/"), (CallbackPrefix + connectorId).TrimStart('/'));
    }
}
