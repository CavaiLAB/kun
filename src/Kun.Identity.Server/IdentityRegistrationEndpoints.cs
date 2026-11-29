using System.Text;
using System.Text.Json.Serialization;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Kun.Identity.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Kun.Identity.Server;

internal static class IdentityRegistrationEndpoints
{
    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(IdentityAccountEndpoints.Prefix + "/login-methods", (Delegate)Methods);
        endpoints.MapPost(IdentityAccountEndpoints.Prefix + "/register/verify", (Delegate)Register);
    }

    private sealed record RegistrationBody(
        [property: JsonPropertyName("client_id")] string? ClientId, string? Email, string? Username, string? Password,
        [property: JsonPropertyName("challenge_id")] string? ChallengeId, string? Code)
    {
        public override string ToString() => "RegistrationBody(redacted)";
    }

    private static async Task<IResult> Methods(HttpContext http)
    {
        var accounts = IdentityAccountEndpoints.Service(http);
        var email = await accounts.CodesAvailableAsync("email", "login", http.RequestAborted).ConfigureAwait(false);
        return Results.Json(new
        {
            registration = accounts.SelfRegistrationEnabled && await accounts.CodesAvailableAsync("email", "register", http.RequestAborted).ConfigureAwait(false),
            email,
            sms = await accounts.CodesAvailableAsync("sms", "login", http.RequestAborted).ConfigureAwait(false),
            wechat = WechatSignInHosting.Available(http.RequestServices)
        });
    }

    private static async Task<IResult> Register(HttpContext http)
    {
        if (await IdentityAccountEndpoints.Guard(http).ConfigureAwait(false) is { } rejected) return rejected;
        var body = await IdentityAccountEndpoints.Read<RegistrationBody>(http).ConfigureAwait(false);
        if (body is not { ClientId: not null, Email: not null, Username: not null, Password: not null, ChallengeId: not null, Code: not null })
            return IdentityAccountEndpoints.BadInput();
        try
        {
            using var password = new AuthenticationProof(Encoding.UTF8.GetBytes(body.Password));
            await IdentityAccountEndpoints.Service(http).RegisterVerifiedEmailAsync(body.ClientId, body.Email, body.Username,
                password, body.ChallengeId, body.Code, http.RequestAborted).ConfigureAwait(false);
            return Results.Json(new { status = "registered" });
        }
        catch (ErrorException error) { return KunResults.Error(error.Error); }
    }
}

internal sealed partial class IdentityAccountService
{
    internal bool SelfRegistrationEnabled =>
        bool.TryParse(_ctx.Services.GetService<IConfiguration>()?["Identity:Channels:Registration"], out var enabled) && enabled;

    internal bool IsInteractiveChannelClient(string? clientId) =>
        FindClient(clientId)?.Application.Permissions.Contains(Permissions.GrantTypes.AuthorizationCode) == true;

    internal async Task RegisterVerifiedEmailAsync(string clientId, string email, string username, AuthenticationProof password,
        string challengeId, string code, CancellationToken ct)
    {
        if (!SelfRegistrationEnabled || !await CodesAvailableAsync("email", "register", ct).ConfigureAwait(false)) throw Error(PlatformErrors.Unavailable);
        if (!IsInteractiveChannelClient(clientId)) throw new ErrorException(Field(PlatformErrors.ValueNotAllowed, "#/client_id"));
        var address = IdentifierRules.Normalize(IdentifierKind.Email, email, _account.DefaultPhoneCountryCode) ?? throw IdentifierRules.Invalid("#/email");
        var name = IdentifierRules.Normalize(IdentifierKind.Username, username, _account.DefaultPhoneCountryCode) ?? throw IdentifierRules.Invalid("#/username");
        // 先提示可修正的表单错误，以免改用户名格式或密码时烧掉仍然有效的验证码。
        using (var secret = PasswordSecret.From(password)) CheckPassword(secret);
        if (!await ConsumeRegistrationCodeAsync(clientId, address, challengeId, code, ct).ConfigureAwait(false))
            throw Error(IdentityErrors.InvalidCredentials);

        // 验证邮箱只建立自然人身份。加入企业及授予角色继续走授权成员入口。
        await CreatePersonAsync(new CreatePerson(name,
            [new IdentifierInput(IdentifierKind.Username, name, true), new IdentifierInput(IdentifierKind.Email, address, true)])
        { InitialPassword = password, RequirePasswordChange = false, PlatformAccess = false }, ct).ConfigureAwait(false);
    }
}
