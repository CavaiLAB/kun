using System.Text.Json.Serialization;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kun.Identity.Server;

/// <summary>
/// 登录页的公开接口（S1-IDP-053）：按登录入口给出登录方式，以及企业单点登录的企业名称搜索。都是匿名 GET，响应 no-store。
/// </summary>
internal static class LoginMethodEndpoints
{
    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(IdentityAccountEndpoints.Prefix + "/login-methods", (Delegate)Methods);
        endpoints.MapGet(IdentityAccountEndpoints.Prefix + "/sso/enterprises", (Delegate)Enterprises);
    }

    private sealed record MethodsBody(
        [property: JsonPropertyName("registration")] bool Registration, [property: JsonPropertyName("email")] bool Email,
        [property: JsonPropertyName("sms")] bool Sms, [property: JsonPropertyName("wechat")] bool Wechat,
        [property: JsonPropertyName("surface")] string Surface, [property: JsonPropertyName("methods")] IReadOnlyList<string> Methods,
        [property: JsonPropertyName("sso")] SsoBody? Sso = null, [property: JsonPropertyName("terms")] TermsBody? Terms = null);

    private sealed record SsoBody([property: JsonPropertyName("default_domain")] string? DefaultDomain,
        [property: JsonPropertyName("domain_suffix")] string? DomainSuffix, [property: JsonPropertyName("search_enabled")] bool SearchEnabled);

    private sealed record TermsBody([property: JsonPropertyName("service_url")] string? ServiceUrl, [property: JsonPropertyName("privacy_url")] string? PrivacyUrl);

    private sealed record EnterpriseList([property: JsonPropertyName("items")] IReadOnlyList<EnterpriseView> Items);

    private sealed record EnterpriseView([property: JsonPropertyName("name")] string Name, [property: JsonPropertyName("domain")] string Domain);

    // 原来的四个字段照旧（现在的认证页用），邮箱、短信、微信三项改成「可用且在这个入口打开」；新增入口、方式列表、企业 SSO 的设置与协议链接。
    private static async Task<IResult> Methods(HttpContext http)
    {
        var accounts = IdentityAccountEndpoints.Service(http);
        var ct = http.RequestAborted;
        var clientId = http.Request.Query["client_id"] is { Count: 1 } values ? values[0] : null;
        var view = await accounts.LoginMethods.ResolveAsync(accounts.LoginMethods.SurfaceOf(clientId), ct).ConfigureAwait(false);
        var registration = accounts.SignIn.SelfRegistrationEnabled && await accounts.SignIn.CodesAvailableAsync("email", "register", ct).ConfigureAwait(false);
        return Results.Json(new MethodsBody(registration, view.Methods.Contains(LoginMethodIds.Email), view.Methods.Contains(LoginMethodIds.Sms),
            view.Methods.Contains(LoginMethodIds.Wechat), view.Surface, view.Methods,
            view.Sso is { } sso ? new SsoBody(sso.DefaultDomain, sso.DomainSuffix, sso.SearchEnabled) : null,
            view.Terms is { } terms ? new TermsBody(terms.ServiceUrl, terms.PrivacyUrl) : null), IdentityAccountEndpoints.JsonOptions);
    }

    // 搜索关着时一律 404，先于限流与参数检查，不区分关键词对应的企业存不存在；打开时先按来源地址限流，再检查关键词。
    private static async Task<IResult> Enterprises(HttpContext http)
    {
        var service = IdentityAccountEndpoints.Service(http).LoginMethods;
        var ct = http.RequestAborted;
        var (_, document) = await service.ReadAsync(ct).ConfigureAwait(false);
        if (!LoginMethodService.SearchOpen(document)) return KunResults.Error(new Error(PlatformErrors.NotFound));
        if (!await service.AllowSearchAsync(http.Connection.RemoteIpAddress?.ToString() ?? "local", ct).ConfigureAwait(false))
        {
            http.Response.Headers.RetryAfter = "60";
            return KunResults.Error(new Error(PlatformErrors.RateLimited));
        }
        var keyword = http.Request.Query["q"] is { Count: 1 } values ? values[0]?.Trim() : null;
        if (keyword is null || keyword.Length is < LoginMethodService.KeywordMin or > LoginMethodService.KeywordMax || keyword.Any(char.IsControl))
            return KunResults.Error(new Error(PlatformErrors.InputInvalid) { Pointer = "#/q" });
        var found = await service.SearchAsync(keyword, ct).ConfigureAwait(false);
        return Results.Json(new EnterpriseList([.. found.Select(tenant => new EnterpriseView(tenant.Name, tenant.Code))]), IdentityAccountEndpoints.JsonOptions);
    }
}
