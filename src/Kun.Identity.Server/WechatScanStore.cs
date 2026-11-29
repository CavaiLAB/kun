using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using StackExchange.Redis;

namespace Kun.Identity.Server;

// 桌面凭据和扫码 scene 不可互换。Redis 只记浏览器与客户端的摘要、已核验的账号修订和标识主键。
internal sealed class WechatScanStore(IConnectionMultiplexer redis, WechatChannelOptions options, IdentityServerOptions server)
{
    internal const int Lifetime = 300;
    private readonly string _prefix = "kun:identity:wx:" + Digest(server.Issuer.AbsoluteUri + "\n" + options.AppId) + ":";
    private readonly IDatabase _db = redis.GetDatabase();

    internal static string Challenge() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    internal static string Scene(string challenge) => Digest(challenge)[..32];
    internal static bool ValidScene(string? value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigitLower);
    internal static bool ValidChallenge(string? value) => value is { Length: 43 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    internal static string Owner(string browser, string client) => Digest(browser + "\n" + client);
    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal string Key(string scene) => _prefix + "scan:{" + Digest(scene) + "}";

    internal async Task<bool> AllowAsync(string kind, string address, int maximum, CancellationToken ct)
    {
        var result = await _db.ScriptEvaluateAsync(
            "local n = redis.call('INCR',KEYS[1]); if n == 1 then redis.call('EXPIRE',KEYS[1],60) end; return n",
            [_prefix + kind + ":" + Digest(address)], []).WaitAsync(ct).ConfigureAwait(false);
        return (long)result <= maximum;
    }

    internal Task<bool> CreateAsync(string scene, string owner, CancellationToken ct) =>
        _db.StringSetAsync(Key(scene), "P" + owner, TimeSpan.FromSeconds(Lifetime), When.NotExists).WaitAsync(ct);

    // 手机换码前占位。租约独立于二维码本身：进程中断后可重试，扫码有效期始终不延长。
    internal async Task<bool> BeginConfirmationAsync(string scene, string lease, CancellationToken ct)
    {
        var key = Key(scene);
        var value = await _db.ScriptEvaluateAsync("""
            local v=redis.call('GET',KEYS[1])
            if not v or string.sub(v,1,1)~='P' then return 0 end
            if redis.call('SET',KEYS[2],ARGV[1],'NX','EX',45) then return 1 end
            return 0
            """, [key, key + ":lease"], [lease]).WaitAsync(ct).ConfigureAwait(false);
        return (long)value == 1;
    }

    internal async Task<bool> FinishConfirmationAsync(string scene, string lease, WechatAccountMatch? match, CancellationToken ct)
    {
        var key = Key(scene);
        var payload = match?.Format() ?? "-";
        var result = await _db.ScriptEvaluateAsync("""
            if redis.call('GET',KEYS[2])~=ARGV[1] then return 0 end
            redis.call('DEL',KEYS[2])
            local v=redis.call('GET',KEYS[1])
            if not v or string.sub(v,1,1)~='P' then return 0 end
            redis.call('SET',KEYS[1],'A'..string.sub(v,2)..ARGV[2],'KEEPTTL'); return 1
            """, [key, key + ":lease"], [lease, payload]).WaitAsync(ct).ConfigureAwait(false);
        return (long)result == 1;
    }

    internal Task ReleaseAsync(string scene, string lease, CancellationToken ct) =>
        _db.ScriptEvaluateAsync("if redis.call('GET',KEYS[1])==ARGV[1] then return redis.call('DEL',KEYS[1]) end; return 0",
            [Key(scene) + ":lease"], [lease]).WaitAsync(ct);

    // 只有发起流程的浏览器可以领取；读取与删除原子完成，并发轮询至多签发一个会话。
    internal async Task<string> PollAsync(string scene, string owner, CancellationToken ct)
    {
        var value = await _db.ScriptEvaluateAsync("""
            local v=redis.call('GET',KEYS[1])
            if not v or string.sub(v,2,65)~=ARGV[1] then return 'expired' end
            if string.sub(v,1,1)=='P' then return 'pending' end
            redis.call('DEL',KEYS[1]); return string.sub(v,66)
            """, [Key(scene)], [owner]).WaitAsync(ct).ConfigureAwait(false);
        return (string)value!;
    }
}

internal sealed record WechatAccountMatch(Guid Person, Guid Identifier, long Revision)
{
    internal string Format() => FormattableString.Invariant($"{Person:N}.{Identifier:N}.{Revision}");
    internal static WechatAccountMatch? Parse(string value)
    {
        var fields = value.Split('.');
        return fields.Length == 3 && Guid.TryParseExact(fields[0], "N", out var person) && Guid.TryParseExact(fields[1], "N", out var identifier)
            && long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var rev) ? new(person, identifier, rev) : null;
    }
}
