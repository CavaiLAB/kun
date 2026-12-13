using System.Text.Json;
using System.Text.Json.Serialization;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Kun.Identity.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Kun.Identity.Server;

internal static class WechatSignInEndpoints
{
    private const string Prefix = IdentityAccountEndpoints.Prefix + "/wechat";
    private const int MaxMobileBody = 4096;

    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(Prefix + "/start", (Delegate)((HttpContext http) => RunAsync(http, StartAsync)));
        endpoints.MapPost(Prefix + "/status", (Delegate)((HttpContext http) => RunAsync(http, StatusAsync)));
        endpoints.MapPost(Prefix + "/confirm", (Delegate)((HttpContext http) => RunAsync(http, ConfirmAsync)));
    }

    private static async Task<IResult> RunAsync(HttpContext http, Func<HttpContext, WechatScanStore, ActiveWechatConfig, Task<IResult>> action)
    {
        http.Response.Headers.CacheControl = "no-store";
        var service = http.RequestServices.GetRequiredService<IdentityAccountGate>().Service;
        if (service is null || !service.LoginMethods.IsChannelInstalled(LoginMethodIds.Wechat)) return KunResults.Error(new Error(PlatformErrors.NotFound));
        try
        {
            var config = await service.LoginMethods.ActiveWechatAsync(http.RequestAborted).ConfigureAwait(false);
            if (config is null) return Unavailable();
            return await action(http, http.RequestServices.GetRequiredService<WechatScanStore>(), config).ConfigureAwait(false);
        }
        catch (ErrorException e) { return KunResults.Error(e.Error); }
        catch (Exception e) when (e is RedisException or HttpRequestException or IOException or JsonException or UnauthorizedAccessException ||
            e is OperationCanceledException && !http.RequestAborted.IsCancellationRequested)
        { return Unavailable(); }
    }

    private static async Task<IResult> StartAsync(HttpContext http, WechatScanStore store, ActiveWechatConfig config)
    {
        if (await IdentityAccountEndpoints.Guard(http).ConfigureAwait(false) is { } rejected) return rejected;
        var input = await IdentityAccountEndpoints.Read<StartBody>(http).ConfigureAwait(false);
        var accounts = IdentityAccountEndpoints.Service(http);
        if (input?.ClientId is not { Length: > 0 and <= 100 } clientId || !accounts.SignIn.IsInteractiveChannelClient(clientId)) return IdentityAccountEndpoints.BadInput();
        if (!await AllowAsync(http, store, "start", 12, config.AppId).ConfigureAwait(false)) return Limited(http);
        var ct = http.RequestAborted;
        var challenge = WechatScanStore.Challenge(); var scene = WechatScanStore.Scene(challenge);
        var qr = await http.RequestServices.GetRequiredService<WechatPlatformClient>().QrImageAsync(config, scene, ct).ConfigureAwait(false);
        var owner = WechatScanStore.Owner(IdentityConnectorEndpoints.EnsureBrowser(http), clientId);
        if (!await store.CreateAsync(scene, owner, ct, config.AppId).ConfigureAwait(false)) return Unavailable();
        return Results.Json(new { challenge_id = challenge, qr_image = qr, expires_in = WechatScanStore.Lifetime });
    }

    private static async Task<IResult> StatusAsync(HttpContext http, WechatScanStore store, ActiveWechatConfig config)
    {
        if (await IdentityAccountEndpoints.Guard(http).ConfigureAwait(false) is { } rejected) return rejected;
        var input = await IdentityAccountEndpoints.Read<StatusBody>(http).ConfigureAwait(false);
        var accounts = IdentityAccountEndpoints.Service(http);
        if (input?.ClientId is not { Length: > 0 and <= 100 } clientId || !accounts.SignIn.IsInteractiveChannelClient(clientId) ||
            !WechatScanStore.ValidChallenge(input.Challenge)) return IdentityAccountEndpoints.BadInput();
        if (IdentityConnectorEndpoints.BrowserSecret(http) is not { } browser) return Expired();
        var ct = http.RequestAborted;
        var value = await store.PollAsync(WechatScanStore.Scene(input.Challenge!), WechatScanStore.Owner(browser, clientId), ct, config.AppId).ConfigureAwait(false);
        if (value == "expired") return Expired();
        if (value == "pending") return Results.Json(new { status = "pending" });
        return await IdentityAccountEndpoints.Complete(http, await accounts.SignIn.CompleteWechatSignInAsync(clientId, WechatAccountMatch.Parse(value),
            IdentityAccountEndpoints.ContextOf(http), ct).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async Task<IResult> ConfirmAsync(HttpContext http, WechatScanStore store, ActiveWechatConfig config)
    {
        // 原生小程序无桌面 Cookie，仅携带小程序码 scene 和微信一次性授权材料。此接口不创建浏览器会话。
        if (!http.Request.HasJsonContentType()) return KunResults.Error(new Error(PlatformErrors.UnsupportedMediaType));
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = MaxMobileBody;
        if (http.Request.ContentLength > MaxMobileBody) return KunResults.Error(new Error(PlatformErrors.PayloadTooLarge));
        var input = await IdentityAccountEndpoints.Read<ConfirmBody>(http).ConfigureAwait(false);
        var hasPhoneCode = !string.IsNullOrEmpty(input?.PhoneCode);
        if (input is null || !WechatScanStore.ValidScene(input.Scene) || !ValidCode(input.LoginCode) || (hasPhoneCode && !ValidCode(input.PhoneCode)))
            return IdentityAccountEndpoints.BadInput();
        if (!await AllowAsync(http, store, "confirm", 45, config.AppId).ConfigureAwait(false)) return Limited(http);
        var scene = input.Scene!; var ct = http.RequestAborted; var lease = WechatScanStore.Challenge();
        if (!await store.BeginConfirmationAsync(scene, lease, ct, config.AppId).ConfigureAwait(false)) return KunResults.Error(new Error(IdentityErrors.LoginTicketInvalid));
        var finished = false;
        try
        {
            var platform = http.RequestServices.GetRequiredService<WechatPlatformClient>();
            var signIn = IdentityAccountEndpoints.Service(http).SignIn;
            WechatAccountMatch? match;
            if (hasPhoneCode)
            {
                var (openId, phone) = await platform.VerifyPhoneAsync(config, input.LoginCode!, input.PhoneCode!, ct).ConfigureAwait(false);
                match = await signIn.MatchAndBindWechatPhoneAsync(config.AppId, openId, phone, ct).ConfigureAwait(false);
            }
            else
            {
                if (!config.QuickLoginEnabled)
                    return Results.Json(new { status = "phone_required" });
                var openId = await platform.ExchangeLoginCodeAsync(config, input.LoginCode!, ct).ConfigureAwait(false);
                match = await signIn.MatchWechatOpenIdAsync(config.AppId, openId, ct).ConfigureAwait(false);
                if (match is null)
                    return Results.Json(new { status = "phone_required" });
            }
            finished = await store.FinishConfirmationAsync(scene, lease, match, ct, config.AppId).ConfigureAwait(false);
            if (!finished) return KunResults.Error(new Error(IdentityErrors.LoginTicketInvalid));
            return Results.NoContent();
        }
        finally
        {
            if (!finished && !ct.IsCancellationRequested) await store.ReleaseAsync(scene, lease, ct, config.AppId).ConfigureAwait(false);
        }
    }

    private static Task<bool> AllowAsync(HttpContext http, WechatScanStore store, string area, int max, string appId) =>
        store.AllowAsync(area, http.Connection.RemoteIpAddress?.ToString() ?? "local", max, http.RequestAborted, appId);

    private static KunErrorResult Limited(HttpContext http)
    {
        http.Response.Headers.RetryAfter = "60";
        return KunResults.Error(new Error(PlatformErrors.RateLimited));
    }

    private static bool ValidCode(string? value) => value is { Length: > 0 and <= 256 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '=' or '+' or '/');
    private static KunErrorResult Unavailable() => KunResults.Error(new Error(PlatformErrors.Unavailable));
    private static IResult Expired() => Results.Json(new { status = "expired" });

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record StartBody([property: JsonPropertyName("client_id")] string? ClientId);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record StatusBody([property: JsonPropertyName("client_id")] string? ClientId, [property: JsonPropertyName("challenge_id")] string? Challenge)
    {
        public override string ToString() => "[微信桌面挑战]";
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ConfirmBody([property: JsonPropertyName("scene")] string? Scene, [property: JsonPropertyName("js_code")] string? LoginCode,
        [property: JsonPropertyName("phone_code")] string? PhoneCode = null)
    {
        public override string ToString() => "[微信小程序授权]";
    }
}
