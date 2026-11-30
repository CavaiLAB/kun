using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Kun.Errors;
using Kun.Platform.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Kun.Testing;

internal static class PlatformHttp
{
    internal const string Issuer = "https://gateway.qian.test/s2s";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // 网关签给本宿主的 S2S 同形令牌（RS256、网关 issuer、单一受众、60 秒）；edit 在签名前改载荷，用来构造不合格的令牌。
    internal static string PlatformS2s(SecurityKey key, string? tenant, string subject, string kind = "user", string audience = PlatformHostSettings.PlatformAudience,
        string issuer = Issuer, string algorithm = SecurityAlgorithms.RsaSha256, Action<Dictionary<string, object?>>? edit = null, IReadOnlyDictionary<string, object?>? claims = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); var id = Guid.CreateVersion7().ToString();
        var payload = new Dictionary<string, object?>
        {
            ["iss"] = issuer,
            ["aud"] = new[] { audience },
            ["sub"] = subject,
            ["principal_kind"] = kind,
            ["tenant_id"] = tenant,
            ["roles"] = Array.Empty<string>(),
            ["scope"] = "crm.read crm.write",
            ["session_id"] = id,
            ["jti"] = id,
            ["iat"] = now,
            ["nbf"] = now,
            ["exp"] = now + 60
        };
        foreach (var (name, value) in claims ?? new Dictionary<string, object?>()) payload[name] = value;
        edit?.Invoke(payload);
        return new JsonWebTokenHandler().CreateToken(JsonSerializer.Serialize(payload), new SigningCredentials(key, algorithm));
    }

    internal static async Task<HttpResponseMessage> PlatformGet(HttpClient client, string path, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request, Ct);
    }

    internal static async Task<string> PlatformText(HttpClient client, string path, string token)
    {
        using var response = await PlatformGet(client, path, token);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, path + " " + body);
        return body;
    }

    // 网关只公开 JWKS；不经网关的用例用同一把签名钥起一个只发 JWKS 的替身。
    internal static async Task<WebApplication> JwksServer(RsaSecurityKey signing)
    {
        var builder = WebApplication.CreateSlimBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        var app = builder.Build();
        using var publicKey = RSA.Create(); publicKey.ImportParameters(signing.Rsa.ExportParameters(false));
        var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(publicKey) { KeyId = signing.KeyId });
        var document = JsonSerializer.Serialize(new { keys = new[] { new { kty = jwk.Kty, kid = jwk.Kid, use = "sig", alg = SecurityAlgorithms.RsaSha256, n = jwk.N, e = jwk.E } } });
        app.MapGet("/.well-known/jwks.json", () => Results.Text(document, "application/json"));
        await app.StartAsync(Ct);
        return app;
    }

    internal static async Task AssertHttp(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        using (response)
        { var body = await response.Content.ReadAsStringAsync(Ct); Assert.True(response.StatusCode == status, body); Assert.Equal(code, ErrorDetailJson.Deserialize(body)!.Code); }
    }
}
