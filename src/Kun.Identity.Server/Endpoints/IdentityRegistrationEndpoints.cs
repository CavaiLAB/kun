using System.Text;
using System.Text.Json.Serialization;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Kun.Identity.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kun.Identity.Server;

internal static class IdentityRegistrationEndpoints
{
    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(IdentityAccountEndpoints.Prefix + "/register/verify", (Delegate)Register);
    }

    private sealed record RegistrationBody(
        [property: JsonPropertyName("client_id")] string? ClientId, string? Email, string? Username, string? Password,
        [property: JsonPropertyName("challenge_id")] string? ChallengeId, string? Code)
    {
        public override string ToString() => "RegistrationBody(redacted)";
    }

    private static async Task<IResult> Register(HttpContext http)
    {
        var service = IdentityAccountEndpoints.Service(http);
        if (!service.LoginMethods.IsRegistrationPluginInstalled())
            return KunResults.Error(new Error(PlatformErrors.NotFound));
        if (await IdentityAccountEndpoints.Guard(http).ConfigureAwait(false) is { } rejected) return rejected;
        var body = await IdentityAccountEndpoints.Read<RegistrationBody>(http).ConfigureAwait(false);
        if (body is not { ClientId: not null, Email: not null, Username: not null, Password: not null, ChallengeId: not null, Code: not null })
            return IdentityAccountEndpoints.BadInput();
        try
        {
            using var password = new AuthenticationProof(Encoding.UTF8.GetBytes(body.Password));
            await service.SignIn.RegisterVerifiedEmailAsync(body.ClientId, body.Email, body.Username,
                password, body.ChallengeId, body.Code, http.RequestAborted).ConfigureAwait(false);
            return Results.Json(new { status = "registered" });
        }
        catch (ErrorException error) { return KunResults.Error(error.Error); }
    }
}
