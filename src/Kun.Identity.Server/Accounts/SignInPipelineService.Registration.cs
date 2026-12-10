using Kun.Errors;
using Kun.Identity.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Kun.Identity.Server;

internal sealed partial class SignInPipelineService
{
    internal bool SelfRegistrationEnabled =>
        bool.TryParse(_context.Plugin.Services.GetService<IConfiguration>()?["Identity:Channels:Registration"], out var enabled) && enabled;

    internal async Task<bool> IsSelfRegistrationEnabledAsync(CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var row = await session.Context.LoginMethodConfig.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct).ConfigureAwait(false);
        if (row is { Revision: > 0 } && LoginMethodDocument.Parse(row.Document).RegistrationEnabled is { } configured)
        {
            return configured;
        }

        return SelfRegistrationEnabled;
    }

    internal bool IsInteractiveChannelClient(string? clientId) =>
        FindClient(clientId)?.Application.Permissions.Contains(Permissions.GrantTypes.AuthorizationCode) == true;

    internal async Task RegisterVerifiedEmailAsync(string clientId, string email, string username, AuthenticationProof password,
        string challengeId, string code, CancellationToken ct)
    {
        if (!await IsSelfRegistrationEnabledAsync(ct).ConfigureAwait(false) || !await CodesAvailableAsync("email", "register", ct).ConfigureAwait(false))
            throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
        if (!IsInteractiveChannelClient(clientId)) throw new ErrorException(Field(PlatformErrors.ValueNotAllowed, "#/client_id"));
        var address = IdentifierRules.Normalize(IdentifierKind.Email, email, _context.AccountOptions.DefaultPhoneCountryCode) ?? throw IdentifierRules.Invalid("#/email");
        var name = IdentifierRules.Normalize(IdentifierKind.Username, username, _context.AccountOptions.DefaultPhoneCountryCode) ?? throw IdentifierRules.Invalid("#/username");
        // 先提示可修正的表单错误，以免改用户名格式或密码时烧掉仍然有效的验证码。
        await _context.SystemSettings.ActiveAsync(ct).ConfigureAwait(false);
        using (var secret = PasswordSecret.From(password)) _credentials.CheckPassword(secret);
        if (!await ConsumeRegistrationCodeAsync(clientId, address, challengeId, code, ct).ConfigureAwait(false))
            throw IdentityAccountContext.Error(IdentityErrors.InvalidCredentials);

        // 验证邮箱只建立自然人身份。加入企业及授予角色继续走授权成员入口。
        await _accounts.CreatePersonAsync(new CreatePerson(name,
            [new IdentifierInput(IdentifierKind.Username, name, true), new IdentifierInput(IdentifierKind.Email, address, true)])
        { InitialPassword = password, RequirePasswordChange = false, PlatformAccess = false }, ct).ConfigureAwait(false);
    }
}
