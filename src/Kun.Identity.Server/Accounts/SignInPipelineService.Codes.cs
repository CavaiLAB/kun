using System.Globalization;
using System.Text;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Kun.Identity.Server;

internal sealed partial class SignInPipelineService
{
    private void SeedCodeFactors()
    {
        if (_context.Plugin.Services.GetService<IIdentityCodeDelivery>() is null) return;
        foreach (var channel in new[] { "email", "sms" })
            _factors.Seed(new CodeFactor(this, channel));
    }

    internal async Task<bool> CodesAvailableAsync(string channel, string purpose, CancellationToken ct) =>
        await CodeAvailabilityAsync(channel, purpose, ct).ConfigureAwait(false) == CodeAvailability.Available;

    /// <summary>验证码渠道能不能用、不能用时缺的是哪一样：投递（集成中心的场景没绑模板，或宿主没装投递）还是共享缓存（Redis）。</summary>
    internal enum CodeAvailability { Available, NotBound, CacheUnavailable }

    internal async Task<CodeAvailability> CodeAvailabilityAsync(string channel, string purpose, CancellationToken ct)
    {
        if (channel is not ("email" or "sms") || _context.Plugin.Services.GetService<IIdentityCodeDelivery>() is not { } delivery ||
            !await delivery.IsAvailableAsync(channel, purpose, ct).ConfigureAwait(false)) return CodeAvailability.NotBound;
        try { return _context.Plugin.Services.GetService<IConnectionMultiplexer>()?.IsConnected == true ? CodeAvailability.Available : CodeAvailability.CacheUnavailable; }
        catch (RedisException) { return CodeAvailability.CacheUnavailable; }
    }

    private IdentityCodeStore CodeStore()
    {
        var redis = _context.Plugin.Services.GetService<IConnectionMultiplexer>() ?? throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
        return new IdentityCodeStore(redis.GetDatabase(), _context.Options.Issuer.AbsoluteUri, _context.Plugin.Services.GetRequiredService<IDataProtectionProvider>());
    }

    private string? CodeDestination(string? channel, string? identifier) => channel switch
    {
        "email" => IdentifierRules.Normalize(IdentifierKind.Email, identifier, _context.AccountOptions.DefaultPhoneCountryCode),
        "sms" => IdentifierRules.Normalize(IdentifierKind.Phone, identifier, _context.AccountOptions.DefaultPhoneCountryCode),
        _ => null
    };

    private async Task<bool> EmailDomainAllowedAsync(string normalizedEmail, CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var row = await session.Context.LoginMethodConfig.AsNoTracking().SingleAsync(x => x.Id == 1, ct).ConfigureAwait(false);
        var doc = row.Revision == 0 ? LoginMethodDocument.Default : LoginMethodDocument.Parse(row.Document);
        return doc.Email.AllowsEmail(normalizedEmail);
    }

    private async Task<string?> VerifiedCodeOwnerAsync(IdentityCodeScope scope, Guid? expectedPerson, CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var kind = scope.Channel == "email" ? "email" : "phone";
        var owner = await (from identifier in session.Context.Identifiers.AsNoTracking()
                           join person in session.Context.Persons.AsNoTracking() on identifier.PersonId equals person.Id
                           where !identifier.IsDeleted && identifier.Kind == kind && identifier.Value == scope.Destination && identifier.VerifiedAt != null &&
                                 person.Status != AccountStatuses.Purged
                           select new { person.Id, person.IdentityRevision }).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (owner is null || expectedPerson.HasValue && owner.Id != expectedPerson) return null;
        return string.Create(CultureInfo.InvariantCulture, $"{owner.Id:N}:{owner.IdentityRevision}");
    }

    internal async Task<IssuedIdentityCode> IssueCodeAsync(string? clientId, string? purpose, string? channel, string? identifier, string? remoteAddress, CancellationToken ct)
    {
        if (!IsInteractiveChannelClient(clientId) || purpose is not ("login" or "register") || channel is not ("email" or "sms") ||
            purpose == "register" && channel != "email" || CodeDestination(channel, identifier) is not { } destination)
            throw IdentityAccountContext.Error(PlatformErrors.InputInvalid);
        if (channel == "email" && !await EmailDomainAllowedAsync(destination, ct).ConfigureAwait(false))
            throw new ErrorException(new Error(PlatformErrors.InputInvalid) { Pointer = "#/identifier" });
        if (purpose == "register" && !await IsSelfRegistrationEnabledAsync(ct).ConfigureAwait(false) || !await CodesAvailableAsync(channel, purpose, ct).ConfigureAwait(false))
            throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
        var delivery = _context.Plugin.Services.GetRequiredService<IIdentityCodeDelivery>();
        var scope = new IdentityCodeScope(clientId!, purpose, channel, destination);
        async Task<string> Owner(CancellationToken token) => purpose == "register" ? "registration" :
            await VerifiedCodeOwnerAsync(scope, null, token).ConfigureAwait(false) ?? "unbound";
        async Task Send(string code, CancellationToken token)
        {
            try { await delivery.SendAsync(channel, purpose, destination, code, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            // 投递端口可能由不同宿主实现。厂商的异常常带目的地或服务端凭证，不能交给 HTTP 层记录或显示。
            catch (Exception failure) when (failure is not OutOfMemoryException) { throw IdentityAccountContext.Error(PlatformErrors.Unavailable); }
        }
        try
        {
            // 已有和未知标识使用相同投递与响应。只有发码和核验两个时刻都经验证的同一归属才能用于登录。
            return await CodeStore().IssueAsync(scope, remoteAddress ?? "unknown", Owner, Send, ct).ConfigureAwait(false);
        }
        catch (RedisException) { throw IdentityAccountContext.Error(PlatformErrors.Unavailable); }
        catch (TimeoutException) { throw IdentityAccountContext.Error(PlatformErrors.Unavailable); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw IdentityAccountContext.Error(PlatformErrors.Unavailable); }
    }

    internal async Task<bool> ConsumeRegistrationCodeAsync(string clientId, string email, string challengeId, string code, CancellationToken ct)
    {
        if (!await IsSelfRegistrationEnabledAsync(ct).ConfigureAwait(false) || !await CodesAvailableAsync("email", "register", ct).ConfigureAwait(false))
            throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
        if (!IsInteractiveChannelClient(clientId) || CodeDestination("email", email) is not { } normalized) return false;
        if (!await EmailDomainAllowedAsync(normalized, ct).ConfigureAwait(false))
            throw new ErrorException(new Error(PlatformErrors.InputInvalid) { Pointer = "#/email" });
        try { return await CodeStore().ConsumeAsync(new(clientId, "register", "email", normalized), "registration", challengeId, code, ct).ConfigureAwait(false); }
        catch (RedisException) { throw IdentityAccountContext.Error(PlatformErrors.Unavailable); }
        catch (TimeoutException) { throw IdentityAccountContext.Error(PlatformErrors.Unavailable); }
    }

    internal async Task<SignInResult> SignInCodeAsync(string clientId, string channel, string identifier, string challengeId, string code,
        CaptchaAnswer? captcha, LoginContext context, CancellationToken ct)
    {
        if (!IsInteractiveChannelClient(clientId) || channel is not ("email" or "sms")) return SignInResult.Failure(new Error(PlatformErrors.InputInvalid));
        if (!await CodesAvailableAsync(channel, "login", ct).ConfigureAwait(false)) return SignInResult.Failure(new Error(PlatformErrors.Unavailable));
        var destination = CodeDestination(channel, identifier) ?? "";
        if (channel == "email" && destination.Length > 0 && !await EmailDomainAllowedAsync(destination, ct).ConfigureAwait(false))
            return SignInResult.Failure(new Error(PlatformErrors.InputInvalid) { Pointer = "#/identifier" });
        // 分隔符不会出现在规范化标识、Base64url 挑战标识与六位答案里；校验失败的输入仍走统一失败审计。
        using var proof = new AuthenticationProof(IdentityCodeStore.ValidAnswer(challengeId, code)
            ? Encoding.UTF8.GetBytes(string.Join('\0', challengeId, code, destination)) : []);
        return await SignInAsync(new LoginInput(clientId, null, null, channel + "_otp", proof) { Identifier = destination, Captcha = captcha }, context, ct).ConfigureAwait(false);
    }

    private sealed class CodeFactor(SignInPipelineService owner, string channel) : IAuthenticatorFactor
    {
        public FactorDescriptor Descriptor { get; } = new(channel + "_otp", channel == "sms" ? "短信验证码" : "邮箱验证码", "otp", true);

        // 获取验证码需要目的地与独立的发码限流，从 /codes 发起。通用接口里没有用户提交的目的地。
        public Task<AuthenticationChallenge?> BeginAsync(AuthenticationFactorContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<AuthenticationChallenge?>(null);

        public async Task<AuthenticationResult> VerifyAsync(AuthenticationProof proof, AuthenticationFactorContext context, CancellationToken cancellationToken = default)
        {
            if (!await owner.CodesAvailableAsync(channel, "login", cancellationToken).ConfigureAwait(false)) return new AuthenticationResult(false, new Error(PlatformErrors.Unavailable), [], null);
            var invalid = new AuthenticationResult(false, new Error(IdentityErrors.InvalidCredentials), [], null);
            if (proof.Data.Length is 0 or > 2048) return invalid;
            var parts = Encoding.UTF8.GetString(proof.Data.Span).Split('\0', 3);
            if (parts.Length != 3 || !IdentityCodeStore.ValidAnswer(parts[0], parts[1]) || owner.CodeDestination(channel, parts[2]) is not { } destination) return invalid;
            if (channel == "email" && !await owner.EmailDomainAllowedAsync(destination, cancellationToken).ConfigureAwait(false)) return invalid;
            var scope = new IdentityCodeScope(context.ClientId, "login", channel, destination);
            var identity = await owner.VerifiedCodeOwnerAsync(scope, context.PersonId, cancellationToken).ConfigureAwait(false);
            if (identity is null) return invalid;
            try
            {
                return await owner.CodeStore().ConsumeAsync(scope, identity, parts[0], parts[1], cancellationToken).ConfigureAwait(false)
                    ? new AuthenticationResult(true, null, ["otp", channel], null) : invalid;
            }
            catch (RedisException) { return new AuthenticationResult(false, new Error(PlatformErrors.Unavailable), [], null); }
            catch (TimeoutException) { return new AuthenticationResult(false, new Error(PlatformErrors.Unavailable), [], null); }
        }
    }
}
