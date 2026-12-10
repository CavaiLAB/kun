using Kun.Errors;
using Kun.Identity.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

internal sealed class AccountCredentials
{
    internal const string PasswordFactorId = "password";

    internal const string PasswordAmr = "pwd";

    private readonly IdentityAccountContext _context;

    internal AccountCredentials(IdentityAccountContext context)
    {
        _context = context;
    }

    internal void CheckPassword(PasswordSecret secret)
    {
        var policy = _context.AccountOptions.Password;
        var dyn = _context.SystemSettings.ActiveCached()?.PasswordPolicy;
        var minLength = dyn is not null
            ? (dyn.StrengthLimitEnabled && dyn.MinLengthEnabled ? Math.Max(8, dyn.MinLength) : 8)
            : policy.MinLength;

        string? rule = secret.Length < minLength ? "minLength=" + minLength
            : secret.Length > policy.MaxLength ? "maxLength=" + policy.MaxLength
            : secret.HasControl ? "noControlCharacters"
            : secret.HasEdgeWhitespace ? "noEdgeWhitespace"
            : dyn is { StrengthLimitEnabled: true }
                ? (dyn.RequireDigit && !secret.HasDigit ? "requireDigit"
                    : dyn.RequireLowercase && !secret.HasLowercase ? "requireLowercase"
                    : dyn.RequireUppercase && !secret.HasUppercase ? "requireUppercase"
                    : dyn.RequireSymbol && !secret.HasSymbol ? "requireSymbol" : null)
                : null;
        if (rule is not null)
            throw new ErrorException(new Error(IdentityErrors.PasswordPolicyViolation, new Dictionary<string, string> { ["rule"] = rule }) { Pointer = "#/new_password" });
    }

    // 新密码不得与当前密码或最近 HistorySize 个密码相同；比较的是哈希，历史里没有明文。
    internal async Task EnsureNotReusedAsync(IdentityDbContext db, PersonRow person, PasswordSecret next, CancellationToken ct)
    {
        var dyn = (await _context.SystemSettings.ActiveAsync(ct).ConfigureAwait(false))?.PasswordPolicy;
        if (dyn is { DisallowOldPasswords: false }) return;
        var historySize = dyn is not null ? Math.Clamp(dyn.OldPasswordCount, 1, 24) : _context.AccountOptions.Password.HistorySize;
        var hashes = await db.PasswordHistory.AsNoTracking().Where(h => h.PersonId == person.Id).OrderByDescending(h => h.CreatedAt)
            .Take(historySize).Select(h => h.Hash).ToListAsync(ct).ConfigureAwait(false);
        if (person.PasswordHash is not null && !hashes.Contains(person.PasswordHash)) hashes.Add(person.PasswordHash);
        foreach (var hash in hashes)
            if (Argon2idPasswordHasher.Verify(hash, next.Bytes))
                throw new ErrorException(new Error(IdentityErrors.PasswordReused, new Dictionary<string, string> { ["count"] = historySize.ToString(System.Globalization.CultureInfo.InvariantCulture) }) { Pointer = "#/new_password" });
    }

    // 设置密码的唯一入口：写哈希与历史、清失败计数；mustChange 控制是否强制下次改密。
    internal async Task SetPasswordAsync(IdentityDbContext db, PersonRow person, PasswordSecret next, bool mustChange, DateTimeOffset now, CancellationToken ct)
    {
        var hash = _context.Hasher.Hash(next.Bytes);
        person.PasswordHash = hash; person.PasswordChangedAt = now; person.MustChangePassword = mustChange;
        person.FailedAttempts = 0; person.LastFailedAt = null; person.LockoutUntil = null;
        db.PasswordHistory.Add(new PasswordHistoryRow { Id = Guid.CreateVersion7(), PersonId = person.Id, Hash = hash, CreatedAt = now });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        // 历史只留最近 HistorySize 条（含当前）。
        var dyn = _context.SystemSettings.ActiveCached()?.PasswordPolicy;
        var keep = dyn is not null ? Math.Clamp(dyn.OldPasswordCount, 1, 24) : _context.AccountOptions.Password.HistorySize;
        await IdentitySql.ExecuteAsync(db, $"""
            DELETE FROM {IdentitySql.PasswordHistory} WHERE person_id = @person AND id NOT IN
              (SELECT id FROM {IdentitySql.PasswordHistory} WHERE person_id = @person ORDER BY created_at DESC, id DESC LIMIT @keep)
            """, ct, ("person", person.Id), ("keep", keep)).ConfigureAwait(false);
    }

    // ---- 限流：占位在先，验证在后 ----

    internal sealed record Throttle(bool Locked, bool JustLocked, TimeSpan? RetryAfter, AuthenticationResult? Result);

    // 在行锁内占用一次尝试并决定是否放行；验证在锁外进行，所以慢哈希不会拖住其他请求。
    // 成功清零，失败保留占位；达到阈值那次尝试起账号进入锁定（或累进延时）。
    internal async Task<Throttle> VerifyWithThrottleAsync(Guid personId, Func<CancellationToken, Task<AuthenticationResult>> verify, CancellationToken ct)
    {
        var gate = await ReserveAttemptAsync(personId, ct).ConfigureAwait(false);
        if (gate.Blocked) return new Throttle(true, false, gate.RetryAfter, null);
        var result = await verify(ct).ConfigureAwait(false);
        if (result.Succeeded)
        {
            await ClearFailuresAsync(personId, ct).ConfigureAwait(false);
            return new Throttle(false, false, null, result);
        }
        // 锁定事件等验证确认失败之后才发：阈值那次尝试若输对了，账号并没有被锁，不能通知出去。
        if (gate.Crossed) await PublishLockedAsync(personId, ct).ConfigureAwait(false);
        return gate.JustLocked ? new Throttle(true, true, gate.RetryAfter, result) : new Throttle(false, false, null, result);
    }

    private sealed record Gate(bool Blocked, bool JustLocked, TimeSpan? RetryAfter, bool Crossed = false);

    private async Task<Gate> ReserveAttemptAsync(Guid personId, CancellationToken ct)
    {
        var now = _context.Now;
        var policy = _context.AccountOptions.Login;
        var dynLogin = (await _context.SystemSettings.ActiveAsync(ct).ConfigureAwait(false))?.LoginPolicy;
        using var neutral = _context.TenantScope(null); using var origin = IdentityAccountContext.OpenOrigin();
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var db = session.Context;
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var row = await IdentityAccountStore.LockPersonAsync(db, personId, ct).ConfigureAwait(false);
        // 管理员置为 locked 的账号只能由管理员解锁，不看计数。
        if (row.Status == AccountStatuses.Locked) return new Gate(true, false, null);
        if (row.LockoutUntil is { } until && until > now) return new Gate(true, false, until - now);
        if (dynLogin is { MaxFailedAttempts: <= 0 }) return new Gate(false, false, null);

        var maxFailed = dynLogin?.MaxFailedAttempts ?? policy.MaxFailedAttempts;
        var failed = (row.LastFailedAt is { } last && now - last <= policy.FailureWindow ? row.FailedAttempts : 0) + 1;
        row.FailedAttempts = failed; row.LastFailedAt = now;

        TimeSpan? span;
        if (dynLogin is not null)
        {
            if (failed < maxFailed)
            {
                span = null;
            }
            else if (dynLogin.LockoutMode == "delay")
            {
                var doublings = Math.Min(failed - maxFailed, 10);
                var minutes = dynLogin.LockoutMinutes * Math.Pow(2, doublings);
                span = TimeSpan.FromMinutes(Math.Min(minutes, 1440));
            }
            else
            {
                span = TimeSpan.FromMinutes(dynLogin.LockoutMinutes);
            }
        }
        else
        {
            span = policy.LockoutFor(failed);
        }

        row.LockoutUntil = span is { } lockFor ? now + lockFor : null;
        await IdentityAccountStore.SaveAsync(session, row, null, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        // 只在越过阈值的那一次通知，后续的延时累加不重复；是否真的锁住要等验证结果，所以事件由调用方稍后发。
        return new Gate(false, span is not null, span, span is not null && failed == maxFailed);
    }

    // 阈值那次尝试验证失败后补发锁定事件。重新加锁读取：期间若已被管理员解锁、或锁定已被清除，就不再通知。
    private async Task PublishLockedAsync(Guid personId, CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null); using var origin = IdentityAccountContext.OpenOrigin();
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var db = session.Context;
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var row = await IdentityAccountStore.LockPersonAsync(db, personId, ct).ConfigureAwait(false);
        if (row.LockoutUntil is not { } until || until <= _context.Now) return;
        await IdentityAccountStore.SaveAsync(session, row, new IdentityLockedEvent(row.Id, row.IdentityRevision, "too_many_attempts", until), ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private async Task ClearFailuresAsync(Guid personId, CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        await IdentitySql.ExecuteAsync(session.Context,
            $"UPDATE {IdentitySql.Persons} SET failed_attempts = 0, last_failed_at = NULL, lockout_until = NULL WHERE id = @id AND (failed_attempts <> 0 OR lockout_until IS NOT NULL)",
            ct, ("id", personId)).ConfigureAwait(false);
    }

    internal int RecentFailures(PersonRow person, DateTimeOffset now) =>
        person.LastFailedAt is { } last && now - last <= _context.AccountOptions.Login.FailureWindow ? person.FailedAttempts : 0;

    // ---- 因子 ----

    internal async Task<bool> VerifyStoredPasswordAsync(Guid personId, PasswordSecret secret, CancellationToken ct)
    {
        string? hash;
        {
            using var neutral = _context.TenantScope(null);
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            hash = await session.Context.Persons.AsNoTracking().Where(p => p.Id == personId).Select(p => p.PasswordHash).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        }
        if (hash is null) { _context.Hasher.BurnDummy(secret.Bytes); return false; }
        if (!Argon2idPasswordHasher.Verify(hash, secret.Bytes)) return false;
        // 成本参数调高之后，旧哈希在下一次成功登录时顺带升级；比较并交换，不覆盖并发的改密。
        if (_context.Hasher.NeedsRehash(hash))
        {
            var upgraded = _context.Hasher.Hash(secret.Bytes);
            using var neutral = _context.TenantScope(null);
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            await IdentitySql.ExecuteAsync(session.Context, $"UPDATE {IdentitySql.Persons} SET password_hash = @upgraded WHERE id = @id AND password_hash = @old", ct,
                ("upgraded", upgraded), ("id", personId), ("old", hash)).ConfigureAwait(false);
        }
        return true;
    }
}
