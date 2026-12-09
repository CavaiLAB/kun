using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kun.Errors;
using Kun.Identity.Abstractions;

namespace Kun.Identity.Server;

// 网页端只拿到小程序码。openid、微信返回的原始手机号和 access_token 只在服务端内存中短时使用。
internal sealed class WechatPlatformClient(IHttpClientFactory clients, WechatChannelOptions settings, TimeProvider? time = null) : IDisposable
{
    internal const string PagePath = "pages/confirm/index";
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private Token? _cached;

    private ActiveWechatConfig DefaultConfig() => new(settings.AppId ?? "", settings.SecretAsync, settings.EnvironmentVersion, true);

    internal Task<string> QrImageAsync(string scene, CancellationToken ct) => QrImageAsync(DefaultConfig(), scene, ct);

    internal async Task<string> QrImageAsync(ActiveWechatConfig config, string scene, CancellationToken ct)
    {
        var (type, bytes) = await PostAuthorizedAsync(config, "wxa/getwxacodeunlimit",
            new { scene, page = PagePath, env_version = config.EnvironmentVersion, check_path = config.EnvironmentVersion == "release", width = 280 }, ct).ConfigureAwait(false);
        var mime = bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]) ? "image/png" :
            bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8, 0xff]) ? "image/jpeg" : null;
        if (mime is null || (type?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true && !string.Equals(type, mime, StringComparison.OrdinalIgnoreCase)))
            throw Unavailable();
        return "data:" + mime + ";base64," + Convert.ToBase64String(bytes);
    }

    internal async Task<string> ExchangeLoginCodeAsync(ActiveWechatConfig config, string loginCode, CancellationToken ct)
    {
        var secret = await config.SecretAsync(ct).ConfigureAwait(false);
        using var client = clients.CreateClient(WechatSignInHosting.Client);
        var url = "sns/jscode2session?appid=" + Uri.EscapeDataString(config.AppId) + "&secret=" + Uri.EscapeDataString(secret)
            + "&js_code=" + Uri.EscapeDataString(loginCode) + "&grant_type=authorization_code";
        using var response = await client.GetAsync(url, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw Unavailable();
        using var session = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
        CheckResult(session.RootElement);
        var openId = String(session.RootElement, "openid");
        if (string.IsNullOrWhiteSpace(openId)) throw Unavailable();
        return openId;
    }

    internal async Task<(string OpenId, string Phone)> VerifyPhoneAsync(ActiveWechatConfig config, string loginCode, string phoneCode, CancellationToken ct)
    {
        var openId = await ExchangeLoginCodeAsync(config, loginCode, ct).ConfigureAwait(false);
        var (_, bytes) = await PostAuthorizedAsync(config, "wxa/business/getuserphonenumber", new { code = phoneCode }, ct).ConfigureAwait(false);
        using var phone = JsonDocument.Parse(bytes);
        var data = phone.RootElement;
        CheckResult(data);
        if (!data.TryGetProperty("phone_info", out var info) || info.ValueKind != JsonValueKind.Object ||
            !info.TryGetProperty("watermark", out var watermark) || watermark.ValueKind != JsonValueKind.Object ||
            String(watermark, "appid") != config.AppId) throw Unavailable();
        var country = String(info, "countryCode"); var national = String(info, "purePhoneNumber");
        if (country is not { Length: >= 1 and <= 3 } || national is not { Length: >= 4 and <= 14 } ||
            !country.All(char.IsAsciiDigit) || !national.All(char.IsAsciiDigit)) throw Unavailable();
        var normalized = IdentifierRules.Normalize(IdentifierKind.Phone, "+" + country + national, country) ?? throw Unavailable();
        return (openId, normalized);
    }

    private async Task<(string? Type, byte[] Bytes)> PostAuthorizedAsync<T>(ActiveWechatConfig config, string path, T body, CancellationToken ct)
    {
        string? invalidToken = null;
        using var client = clients.CreateClient(WechatSignInHosting.Client);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await AccessAsync(config, invalidToken, ct).ConfigureAwait(false);
            using var response = await client.PostAsJsonAsync(path + "?access_token=" + Uri.EscapeDataString(token), body, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw Unavailable();
            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var type = response.Content.Headers.ContentType?.MediaType;
            if (bytes.AsSpan().TrimStart((byte)' ').StartsWith("{"u8) || type?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
            {
                using var json = JsonDocument.Parse(bytes);
                if (attempt == 0 && ErrorCode(json.RootElement) is 40001 or 40014 or 42001)
                {
                    invalidToken = token;
                    continue;
                }
                CheckResult(json.RootElement);
            }
            return (type, bytes);
        }
        throw Unavailable();
    }

    private async Task<string> AccessAsync(ActiveWechatConfig config, string? invalid, CancellationToken ct)
    {
        var secret = await config.SecretAsync(ct).ConfigureAwait(false);
        var credentialDigest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(config.AppId + "\n" + secret)));
        await _refresh.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cached is { } cached && cached.CredentialDigest == credentialDigest && cached.Value != invalid && cached.Until > _time.GetUtcNow())
                return cached.Value;
            using var client = clients.CreateClient(WechatSignInHosting.Client);
            using var response = await client.PostAsJsonAsync("cgi-bin/stable_token",
                new { grant_type = "client_credential", appid = config.AppId, secret, force_refresh = invalid is not null }, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw Unavailable();
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            var data = json.RootElement;
            CheckResult(data);
            var token = String(data, "access_token");
            if (string.IsNullOrWhiteSpace(token) || !data.TryGetProperty("expires_in", out var expires) ||
                expires.ValueKind != JsonValueKind.Number || !expires.TryGetInt32(out var seconds) || seconds < 1) throw Unavailable();
            _cached = new(credentialDigest, token, _time.GetUtcNow().AddSeconds(Math.Clamp(seconds - 60, 0, 7200)));
            return token;
        }
        finally { _refresh.Release(); }
    }

    private static string? String(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var property)
        && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    private static int ErrorCode(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Unavailable();
        if (!value.TryGetProperty("errcode", out var field)) return 0;
        return field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var code) ? code : throw Unavailable();
    }
    private static void CheckResult(JsonElement value)
    {
        var code = ErrorCode(value);
        if (code is 40029 or 40163) throw new ErrorException(new Error(IdentityErrors.InvalidCredentials));
        if (code != 0) throw Unavailable();
    }
    private static ErrorException Unavailable() => new(new Error(PlatformErrors.Unavailable));
    private sealed record Token(string CredentialDigest, string Value, DateTimeOffset Until)
    {
        public override string ToString() => "[微信访问令牌]";
    }
    public void Dispose() => _refresh.Dispose();
}
