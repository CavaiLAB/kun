using System.Globalization;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kun.Identity.Server;

internal static class InvitationEndpoints
{
    private sealed record SendCodeInput(string? Email)
    {
        public override string ToString() => nameof(SendCodeInput);
    }

    internal static void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(IdentityAccountEndpoints.Prefix + "/invitations/by-code/{code}", async (HttpContext http, string code, CancellationToken ct) =>
        {
            var resolved = await Service(http).ResolveInvitationByCodeAsync(code, ct).ConfigureAwait(false);
            return resolved is not null ? Results.Json(resolved) : KunResults.Error(new Error(PlatformErrors.NotFound));
        }).AllowAnonymous();

        var group = routes.MapGroup(IdentityAccountEndpoints.Prefix + "/invitations/{token}").AllowAnonymous();
        group.MapGet("", (HttpContext http, string token, Guid? applicationId, CancellationToken ct) => Service(http).InviteeAsync(token, ct, applicationId));
        group.MapPost("/send-code", (Delegate)SendCode);
        group.MapPost("/apply", (Delegate)Apply);
        group.MapGet("/events", (Delegate)Stream);
    }

    private static OrgConsoleService Service(HttpContext http) => IdentityAccountEndpoints.Service(http).OrgConsole;

    private static async Task<IResult> SendCode(HttpContext http, string token)
    {
        if (await IdentityAccountEndpoints.Guard(http).ConfigureAwait(false) is { } rejected) return rejected;
        var body = await IdentityAccountEndpoints.Read<SendCodeInput>(http).ConfigureAwait(false);
        if (body is null) return IdentityAccountEndpoints.BadInput();
        try
        {
            var code = await Service(http).SendInviteCodeAsync(token, body.Email, http.Connection.RemoteIpAddress?.ToString(), http.RequestAborted).ConfigureAwait(false);
            return Results.Json(new { challenge_id = code.ChallengeId, expires_in = code.ExpiresIn, retry_after = code.RetryAfter });
        }
        catch (IdentityCodeRateLimitException limited)
        {
            http.Response.Headers.RetryAfter = limited.RetryAfter.ToString(CultureInfo.InvariantCulture);
            return KunResults.Error(new Error(PlatformErrors.RateLimited));
        }
    }

    private static async Task<IResult> Apply(HttpContext http, string token)
    {
        if (await IdentityAccountEndpoints.Guard(http).ConfigureAwait(false) is { } rejected) return rejected;
        var body = await IdentityAccountEndpoints.Read<InvitationApply>(http).ConfigureAwait(false);
        if (body is null) return IdentityAccountEndpoints.BadInput();
        var app = await Service(http).ApplyAsync(token, body, http.RequestAborted).ConfigureAwait(false);
        return Results.Json(new
        {
            application_id = app.Id,
            status = app.Status,
            tenant_name = app.TenantName,
            organization_name = app.OrganizationName,
            position_name = app.PositionName,
            email = app.Email,
            display_name = app.DisplayName
        });
    }

    private static async Task Stream(HttpContext http, string token)
    {
        var service = Service(http);
        var ct = http.RequestAborted;
        var hash = OrgConsoleService.Hash(token);
        var appId = Guid.TryParse(http.Request.Query["applicationId"].FirstOrDefault(), out var parsedId) ? parsedId : (Guid?)null;
        // 先订阅再读当前状态，审批在页面打开与订阅之间发生也能被看到。
        using var subscription = await service.Hub.SubscribeAsync(null, false, x => x.InvitationHash == hash, ct).ConfigureAwait(false);
        var view = await service.InviteeAsync(token, ct, appId).ConfigureAwait(false);
        await NotificationPushHub.StreamAsync(http, subscription, x => ("status", new { status = x.Status }),
            "status", new { status = view.Status }, Terminal(view), async () =>
            {
                // 连接建立后即使跨副本消息丢失，下一个心跳也会读取已提交的审批结果。
                var current = await service.InviteeAsync(token, ct, appId).ConfigureAwait(false);
                return Terminal(current) ? ("status", new { status = current.Status }) : null;
            }).ConfigureAwait(false);

        static bool Terminal(InviteeView state) => !state.Valid || state.Status is "approved" or "rejected";
    }
}
