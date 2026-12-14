using System.Text.Json.Serialization;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server;

/// <summary>
/// 登录页的公开接口（S1-IDP-053 / S1-IDP-055）：按登录入口给出登录方式、邮箱策略与脱敏企业品牌摘要，以及企业单点登录的企业名称搜索。都是匿名 GET，响应 no-store。
/// </summary>
internal static class LoginMethodEndpoints
{
    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(IdentityAccountEndpoints.Prefix + "/login-methods", (Delegate)Methods);
        endpoints.MapGet(IdentityAccountEndpoints.Prefix + "/sso/enterprises", (Delegate)Enterprises);
    }

    private sealed record MethodsBody(
        [property: JsonPropertyName("registration")] bool Registration,
        [property: JsonPropertyName("email")] bool Email,
        [property: JsonPropertyName("sms")] bool Sms,
        [property: JsonPropertyName("wechat")] bool Wechat,
        [property: JsonPropertyName("surface")] string Surface,
        [property: JsonPropertyName("methods")] IReadOnlyList<string> Methods,
        [property: JsonPropertyName("sso")] SsoBody? Sso = null,
        [property: JsonPropertyName("terms")] TermsBody? Terms = null,
        [property: JsonPropertyName("email_policy")] EmailPolicyBody? EmailPolicy = null,
        [property: JsonPropertyName("enterprise")] EnterpriseBrandingBody? Enterprise = null,
        [property: JsonPropertyName("application")] ApplicationBrandingBody? Application = null);

    private sealed record SsoBody(
        [property: JsonPropertyName("default_domain")] string? DefaultDomain,
        [property: JsonPropertyName("domain_suffix")] string? DomainSuffix,
        [property: JsonPropertyName("search_enabled")] bool SearchEnabled,
        [property: JsonPropertyName("email_domains")] IReadOnlyList<string>? EmailDomains = null);

    private sealed record EmailPolicyBody(
        [property: JsonPropertyName("enterprise_only")] bool EnterpriseOnly,
        [property: JsonPropertyName("allowed_domains")] IReadOnlyList<string> AllowedDomains);

    private sealed record EnterpriseBrandingBody(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("short_name")] string ShortName,
        [property: JsonPropertyName("code")] string? Code,
        [property: JsonPropertyName("logo_data_url")] string? LogoDataUrl,
        [property: JsonPropertyName("portal_title")] string PortalTitle,
        [property: JsonPropertyName("welcome_message")] string? WelcomeMessage);

    private sealed record ApplicationBrandingBody(
        [property: JsonPropertyName("client_id")] string ClientId,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("app_kind")] string AppKind,
        [property: JsonPropertyName("audience_mode")] string AudienceMode);

    private sealed record TermsBody([property: JsonPropertyName("service_url")] string? ServiceUrl, [property: JsonPropertyName("privacy_url")] string? PrivacyUrl);

    private sealed record EnterpriseList([property: JsonPropertyName("items")] IReadOnlyList<EnterpriseView> Items);

    private sealed record EnterpriseView([property: JsonPropertyName("name")] string Name, [property: JsonPropertyName("domain")] string Domain);

    private static async Task<IResult> Methods(HttpContext http)
    {
        var accounts = IdentityAccountEndpoints.Service(http);
        var ct = http.RequestAborted;
        var clientId = http.Request.Query["client_id"] is { Count: 1 } values ? values[0] : null;
        var view = await accounts.LoginMethods.ResolveAsync(accounts.LoginMethods.SurfaceOf(clientId), ct).ConfigureAwait(false);
        var branding = await accounts.Enterprise.PublicBrandingAsync(ct).ConfigureAwait(false);
        var registration = accounts.LoginMethods.IsRegistrationPluginInstalled() &&
            await accounts.SignIn.IsSelfRegistrationEnabledAsync(ct).ConfigureAwait(false) &&
            await accounts.SignIn.CodesAvailableAsync("email", "register", ct).ConfigureAwait(false);
        var appMeta = http.RequestServices.GetService<IdentityClientCatalog>()?.FindDynamicMeta(clientId);
        var effectiveMethods = view.Methods;
        if (appMeta is not null)
        {
            var filtered = view.Methods.Where(m => appMeta.AllowedMethods.Contains(m, StringComparer.Ordinal)).ToArray();
            effectiveMethods = filtered.Length > 0
                ? filtered
                : accounts.LoginMethods.IsChannelInstalled(LoginMethodIds.Password)
                    ? [LoginMethodIds.Password]
                    : [];
        }

        return Results.Json(new MethodsBody(
            registration,
            effectiveMethods.Contains(LoginMethodIds.Email),
            effectiveMethods.Contains(LoginMethodIds.Sms),
            effectiveMethods.Contains(LoginMethodIds.Wechat),
            view.Surface,
            effectiveMethods,
            view.Sso is { } sso && effectiveMethods.Contains(LoginMethodIds.Sso)
                ? new SsoBody(
                    sso.DefaultDomain,
                    sso.DomainSuffix,
                    sso.SearchEnabled,
                    sso.EmailDomains is { Count: > 0 } domains ? domains : null)
                : null,
            view.Terms is { } terms ? new TermsBody(terms.ServiceUrl, terms.PrivacyUrl) : null,
            view.EmailPolicy is { EnterpriseOnly: true, AllowedDomains: { Count: > 0 } allowed }
                ? new EmailPolicyBody(true, allowed)
                : null,
            branding is { } ent
                ? new EnterpriseBrandingBody(ent.Name, ent.ShortName, ent.Code, ent.LogoDataUrl, ent.PortalTitle, ent.WelcomeMessage)
                : null,
            appMeta is not null
                ? new ApplicationBrandingBody(appMeta.ClientId, appMeta.DisplayName, appMeta.AppKind, appMeta.AudienceMode)
                : null), IdentityAccountEndpoints.JsonOptions);
    }

    // 搜索关着时一律 404，先于限流与参数检查，不区分关键词对应的企业存不存在；打开时先按来源地址限流，再检查关键词。
    private static async Task<IResult> Enterprises(HttpContext http)
    {
        var service = IdentityAccountEndpoints.Service(http).LoginMethods;
        if (!service.IsChannelInstalled(LoginMethodIds.Sso)) return KunResults.Error(new Error(PlatformErrors.NotFound));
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
