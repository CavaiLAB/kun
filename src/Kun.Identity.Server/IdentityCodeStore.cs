using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Kun.Errors;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using StackExchange.Redis;

namespace Kun.Identity.Server;

internal sealed record IdentityCodeScope(string ClientId, string Purpose, string Channel, string Destination)
{
    internal string Binding => string.Join('\0', ClientId, Purpose, Channel, Destination);
    public override string ToString() => "IdentityCodeScope(redacted)";
}

internal sealed record IssuedIdentityCode(string ChallengeId, int ExpiresIn, int RetryAfter)
{
    public override string ToString() => "IssuedIdentityCode(redacted)";
}

internal sealed class IdentityCodeRateLimitException(int retryAfter) : Exception
{
    internal int RetryAfter { get; } = retryAfter;
}

// 挑战标识由浏览器保存，Redis 只保存标识摘要、答案的 HMAC 和剩余次数。
// 最后一次投递成功后才替换旧码。限流、替换及核销各在 Redis 内原子执行，所有副本共享。
internal sealed class IdentityCodeStore(IDatabase database, string issuer, IDataProtectionProvider protection)
{
    internal const int LifetimeSeconds = 300, CooldownSeconds = 60;
    private const int MaxTries = 5, PerDestinationPerHour = 6, PerIpPerHour = 30, PerChannelPerHour = 2000;
    private readonly string _prefix = "kun:otp:{" + Hash(issuer) + "}:";
    private readonly IDataProtector _protector = protection.CreateProtector("Kun.Identity.Server.VerificationCodes.v1", issuer);

    private const string Reserve = """
        local cooldown = redis.call('ttl', KEYS[1])
        if cooldown >= 0 then return math.max(cooldown, 1) end
        for i = 2, 4 do
            if tonumber(redis.call('get', KEYS[i]) or 0) >= tonumber(ARGV[i+1]) then
                return math.max(redis.call('ttl', KEYS[i]), 1)
            end
        end
        for i = 2, 4 do
            if redis.call('incr', KEYS[i]) == 1 then redis.call('expire', KEYS[i], 3600) end
        end
        redis.call('set', KEYS[1], ARGV[1], 'EX', ARGV[2])
        return 0
        """;

    private const string Activate = """
        if redis.call('get', KEYS[1]) ~= ARGV[1] then return 0 end
        redis.call('hset', KEYS[2], 'id', ARGV[1], 'mac', ARGV[2], 'tries', ARGV[3])
        redis.call('expire', KEYS[2], ARGV[4])
        redis.call('expire', KEYS[1], ARGV[5])
        return 1
        """;

    private const string Cancel = """
        if redis.call('get', KEYS[1]) == ARGV[1] then return redis.call('del', KEYS[1]) end
        return 0
        """;

    private const string Consume = """
        if redis.call('hget', KEYS[1], 'id') ~= ARGV[1] then return 0 end
        if redis.call('hget', KEYS[1], 'mac') == ARGV[2] then
            redis.call('del', KEYS[1])
            return 1
        end
        if redis.call('hincrby', KEYS[1], 'tries', -1) <= 0 then redis.call('del', KEYS[1]) end
        return 0
        """;

    internal async Task<IssuedIdentityCode> IssueAsync(IdentityCodeScope scope, string remoteAddress,
        Func<CancellationToken, Task<string>> readOwner, Func<string, CancellationToken, Task> send, CancellationToken ct)
    {
        var secret = RandomNumberGenerator.GetBytes(32);
        var challenge = WebEncoders.Base64UrlEncode(_protector.Protect(secret));
        var handle = Hash(challenge);
        var destination = Hash(scope.Channel + "\0" + scope.Destination);
        RedisKey cooldown = _prefix + "cool:" + destination;
        var reserved = false;
        try
        {
            var delay = (int)await database.ScriptEvaluateAsync(Reserve,
                [cooldown, _prefix + "dest:" + destination, _prefix + "ip:" + Hash(remoteAddress), _prefix + "channel:" + scope.Channel],
                [handle, CooldownSeconds, PerDestinationPerHour, PerIpPerHour, PerChannelPerHour]).WaitAsync(ct).ConfigureAwait(false);
            if (delay > 0) throw new IdentityCodeRateLimitException(delay);
            reserved = true;
            var owner = await readOwner(ct).ConfigureAwait(false);
            var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);
            var mac = CodeMac(secret, scope, owner, code);
            await send(code, ct).ConfigureAwait(false);
            // 外部已接收投递，本次提交与请求是否还连着无关；否则会在提交结果未知时撤掉冷却。
            var activated = (int)await database.ScriptEvaluateAsync(Activate, [cooldown, Key(scope)],
                [handle, mac, MaxTries, LifetimeSeconds, CooldownSeconds]).ConfigureAwait(false);
            if (activated != 1) throw new ErrorException(new Error(PlatformErrors.Unavailable));
            reserved = false;
            return new IssuedIdentityCode(challenge, LifetimeSeconds, CooldownSeconds);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            // 释放本次占用，允许投递故障后立即重试；限额保留，以免持续失败拖垮外部通道。
            if (reserved)
            {
                try { await database.ScriptEvaluateAsync(Cancel, [cooldown], [handle]).ConfigureAwait(false); }
                catch (RedisException) { /* Redis 恢复后，过期时间会释放占用。 */ }
            }
        }
    }

    internal async Task<bool> ConsumeAsync(IdentityCodeScope scope, string owner, string challenge, string code, CancellationToken ct)
    {
        if (!ValidAnswer(challenge, code)) return false;
        byte[] secret;
        try { secret = _protector.Unprotect(WebEncoders.Base64UrlDecode(challenge)); }
        catch (CryptographicException) { return false; }
        catch (FormatException) { return false; }
        try
        {
            return secret.Length == 32 && (int)await database.ScriptEvaluateAsync(Consume, [Key(scope)], [Hash(challenge), CodeMac(secret, scope, owner, code)])
                .WaitAsync(ct).ConfigureAwait(false) == 1;
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    internal static bool ValidAnswer(string? challenge, string? code) =>
        challenge is { Length: > 40 and <= 512 } && challenge.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') &&
        code is { Length: 6 } && code.All(char.IsAsciiDigit);

    private string Key(IdentityCodeScope scope) => _prefix + "active:" + Hash(scope.Binding);
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    // 每次发码单独生成 HMAC 密钥，用宿主的数据保护密钥封装成浏览器的挑战标识。只拿到 Redis 与挑战标识仍不能枚举六位答案。
    private static string CodeMac(byte[] secret, IdentityCodeScope scope, string owner, string code) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(scope.Binding + "\0" + owner + "\0" + code)));
}
