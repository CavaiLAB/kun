using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

internal sealed partial class SignInPipelineService
{
    private readonly ConcurrentDictionary<AuthenticationProof, (string Client, WechatAccountMatch Account)> _wechatProofs = new();

    private void SeedWechatFactor()
    {
        // 后台随时可开启微信小程序登录：因子始终注册，仅服务内对象引用（_wechatProofs）能通过核验，外部请求无法直接调用。
        _factors.Seed(new WechatFactor(this));
    }

    internal static string WechatOpenIdDigest(string appId, string openId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("kun:identity:wechat-openid:v1\n" + appId + "\n" + openId)));

    internal async Task<WechatAccountMatch?> MatchWechatPhoneAsync(string verifiedPhone, CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        return await (from identity in session.Context.Identifiers.AsNoTracking()
                      join person in session.Context.Persons.AsNoTracking() on identity.PersonId equals person.Id
                      where !identity.IsDeleted && identity.Kind == "phone" && identity.Value == verifiedPhone && identity.VerifiedAt != null && person.Status != AccountStatuses.Purged
                      select new WechatAccountMatch(person.Id, identity.Id, person.IdentityRevision)).SingleOrDefaultAsync(ct).ConfigureAwait(false);
    }

    internal async Task<WechatAccountMatch?> MatchAndBindWechatPhoneAsync(string appId, string openId, string verifiedPhone, CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var match = await (from identity in session.Context.Identifiers.AsNoTracking()
                           join person in session.Context.Persons.AsNoTracking() on identity.PersonId equals person.Id
                           where !identity.IsDeleted && identity.Kind == "phone" && identity.Value == verifiedPhone && identity.VerifiedAt != null && person.Status != AccountStatuses.Purged
                           select new WechatAccountMatch(person.Id, identity.Id, person.IdentityRevision)).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (match is null) return null;

        var now = _context.Now;
        var openIdHash = WechatOpenIdDigest(appId, openId);
        var existing = await session.Context.WechatBindings
            .SingleOrDefaultAsync(x => x.AppId == appId && x.OpenIdHash == openIdHash, ct)
            .ConfigureAwait(false);
        if (existing is null)
        {
            session.Context.WechatBindings.Add(new WechatBindingRow
            {
                Id = Guid.CreateVersion7(now),
                AppId = appId,
                OpenIdHash = openIdHash,
                PersonId = match.Person,
                PhoneIdentifierId = match.Identifier,
                CreatedAt = now,
                LastUsedAt = now
            });
        }
        else
        {
            existing.PersonId = match.Person;
            existing.PhoneIdentifierId = match.Identifier;
            existing.LastUsedAt = now;
        }
        try
        {
            await session.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // 并发扫码写同一 (appId, openIdHash) 时忽略唯一键竞争，不影响本次手机号匹配登录。
        }
        return match;
    }

    internal async Task<WechatAccountMatch?> MatchWechatOpenIdAsync(string appId, string openId, CancellationToken ct)
    {
        var openIdHash = WechatOpenIdDigest(appId, openId);
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var found = await (from binding in session.Context.WechatBindings
                           join identity in session.Context.Identifiers.AsNoTracking() on binding.PhoneIdentifierId equals identity.Id
                           join person in session.Context.Persons.AsNoTracking() on binding.PersonId equals person.Id
                           where binding.AppId == appId && binding.OpenIdHash == openIdHash &&
                                 !identity.IsDeleted && identity.PersonId == person.Id && identity.Kind == "phone" && identity.VerifiedAt != null &&
                                 person.Status != AccountStatuses.Purged
                           select new { Binding = binding, Match = new WechatAccountMatch(person.Id, identity.Id, person.IdentityRevision) })
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (found is null) return null;
        found.Binding.LastUsedAt = _context.Now;
        await session.SaveChangesAsync(ct).ConfigureAwait(false);
        return found.Match;
    }

    private async Task<string?> ConfirmedWechatPhoneAsync(WechatAccountMatch match, CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        return await (from identity in session.Context.Identifiers.AsNoTracking()
                      join person in session.Context.Persons.AsNoTracking() on identity.PersonId equals person.Id
                      where !identity.IsDeleted && identity.Id == match.Identifier && identity.Kind == "phone" && identity.VerifiedAt != null &&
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
