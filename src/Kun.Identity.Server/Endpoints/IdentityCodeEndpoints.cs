using System.Globalization;
using System.Text.Json.Serialization;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Kun.Identity.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kun.Identity.Server;

internal static class IdentityCodeEndpoints
{
    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(IdentityAccountEndpoints.Prefix + "/codes", (Delegate)Issue);
        endpoints.MapPost(IdentityAccountEndpoints.Prefix + "/codes/login", (Delegate)Login);
    }

    private sealed record IssueBody(
        [property: JsonPropertyName("client_id")] string? ClientId, string? Purpose, string? Channel, string? Identifier)
    {
        public override string ToString() => "IssueBody(redacted)";
    }

    private sealed record LoginBody([property: JsonPropertyName("client_id")] string? ClientId, string? Channel, string? Identifier,
        [property: JsonPropertyName("challenge_id")] string? ChallengeId, string? Code, IdentityAccountEndpoints.CaptchaBody? Captcha = null)
    {
        public override string ToString() => "LoginBody(redacted)";
    }

    private static async Task<IResult> Issue(HttpContext http)
    {
        if (await IdentityAccountEndpoints.Guard(http).ConfigureAwait(false) is { } rejected) return rejected;
        var body = await IdentityAccountEndpoints.Read<IssueBody>(http).ConfigureAwait(false);
        if (body is null) return IdentityAccountEndpoints.BadInput();
        var service = IdentityAccountEndpoints.Service(http);
        if ((body.Channel is LoginMethodIds.Email or LoginMethodIds.Sms && !service.LoginMethods.IsChannelInstalled(body.Channel)) ||
            (string.Equals(body.Purpose, "register", StringComparison.Ordinal) && !service.LoginMethods.IsRegistrationPluginInstalled()))
        {
            return KunResults.Error(new Error(PlatformErrors.NotFound));
        }
        try
        {
            var issued = await service.SignIn.IssueCodeAsync(body.ClientId, body.Purpose, body.Channel,
                body.Identifier, http.Connection.RemoteIpAddress?.ToString(), http.RequestAborted).ConfigureAwait(false);
            return Results.Json(new { challenge_id = issued.ChallengeId, expires_in = issued.ExpiresIn, retry_after = issued.RetryAfter });
        }
        catch (IdentityCodeRateLimitException limited)
        {
            http.Response.Headers.RetryAfter = limited.RetryAfter.ToString(CultureInfo.InvariantCulture);
            return KunResults.Error(new Error(PlatformErrors.RateLimited));
        }
        catch (ErrorException error) { return KunResults.Error(error.Error); }
    }

    private static async Task<IResult> Login(HttpContext http)
    {
        if (await IdentityAccountEndpoints.Guard(http).ConfigureAwait(false) is { } rejected) return rejected;
        var body = await IdentityAccountEndpoints.Read<LoginBody>(http).ConfigureAwait(false);
        if (body is not { ClientId: not null, Channel: not null, Identifier: not null, ChallengeId: not null, Code: not null }) return IdentityAccountEndpoints.BadInput();
        var service = IdentityAccountEndpoints.Service(http);
        if (body.Channel is LoginMethodIds.Email or LoginMethodIds.Sms && !service.LoginMethods.IsChannelInstalled(body.Channel))
            return KunResults.Error(new Error(PlatformErrors.NotFound));
        var result = await service.SignIn.SignInCodeAsync(body.ClientId, body.Channel, body.Identifier, body.ChallengeId,
            body.Code, body.Captcha is { } captcha ? new CaptchaAnswer(captcha.Id, captcha.Answer) : null,
            IdentityAccountEndpoints.ContextOf(http), http.RequestAborted).ConfigureAwait(false);
        return await IdentityAccountEndpoints.Complete(http, result).ConfigureAwait(false);
    }
}
