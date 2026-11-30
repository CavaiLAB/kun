using System.Collections.Concurrent;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

internal sealed partial class SignInPipelineService
{
    private readonly ConcurrentDictionary<AuthenticationProof, (string Client, WechatAccountMatch Account)> _wechatProofs = new();

    private void SeedWechatFactor()
    {
        if (WechatSignInHosting.Enabled(_context.Plugin.Services)) _factors.Seed(new WechatFactor(this));
    }

    internal async Task<WechatAccountMatch?> MatchWechatPhoneAsync(string verifiedPhone, CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        return await (from identity in session.Context.Identifiers.AsNoTracking()
                      join person in session.Context.Persons.AsNoTracking() on identity.PersonId equals person.Id
                      where identity.Kind == "phone" && identity.Value == verifiedPhone && identity.VerifiedAt != null && person.Status != AccountStatuses.Purged
                      select new WechatAccountMatch(person.Id, identity.Id, person.IdentityRevision)).SingleOrDefaultAsync(ct).ConfigureAwait(false);
    }

    private async Task<string?> ConfirmedWechatPhoneAsync(WechatAccountMatch match, CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        return await (from identity in session.Context.Identifiers.AsNoTracking()
                      join person in session.Context.Persons.AsNoTracking() on identity.PersonId equals person.Id
                      where identity.Id == match.Identifier && identity.Kind == "phone" && identity.VerifiedAt != null &&
                          person.Id == match.Person && person.IdentityRevision == match.Revision && person.Status != AccountStatuses.Purged
                      select identity.Value).SingleOrDefaultAsync(ct).ConfigureAwait(false);
    }

    internal async Task<SignInResult> CompleteWechatSignInAsync(string clientId, WechatAccountMatch? match, LoginContext context, CancellationToken ct)
    {
        // 同一次服务内调用按对象身份传递因子凭据，客户端或另一个请求构造的字节不能复用这个引用。
        using var proof = new AuthenticationProof([]);
        var identifier = match is null ? null : await ConfirmedWechatPhoneAsync(match, ct).ConfigureAwait(false);
        if (match is not null && identifier is not null) _wechatProofs.TryAdd(proof, (clientId, match));
        try
        {
            return await SignInAsync(new LoginInput(clientId, null, null, WechatFactor.Id, proof) { Identifier = identifier }, context, ct).ConfigureAwait(false);
        }
        finally { _wechatProofs.TryRemove(proof, out _); }
    }

    private sealed class WechatFactor(SignInPipelineService owner) : IAuthenticatorFactor
    {
        internal const string Id = "wechat";
        public FactorDescriptor Descriptor { get; } = new(Id, "微信扫码", Id, true);
        public Task<AuthenticationChallenge?> BeginAsync(AuthenticationFactorContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<AuthenticationChallenge?>(null);

        public async Task<AuthenticationResult> VerifyAsync(AuthenticationProof proof, AuthenticationFactorContext context, CancellationToken cancellationToken = default)
        {
            if (owner._wechatProofs.TryRemove(proof, out var verified) && verified.Client == context.ClientId && verified.Account.Person == context.PersonId &&
                await owner.ConfirmedWechatPhoneAsync(verified.Account, cancellationToken).ConfigureAwait(false) is not null)
                return new(true, null, [Id], null);
            return new(false, new Error(IdentityErrors.InvalidCredentials), [], null);
        }
    }
}
