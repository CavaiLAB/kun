using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    private protected static long TokenRevision(string accessToken) =>
        long.Parse(new JsonWebToken(accessToken).GetClaim("identity_revision").Value, NumberStyles.None, CultureInfo.InvariantCulture);

    // 以 web 客户端用 refresh token 换令牌，返回新的访问令牌。
    private protected static async Task<string> RefreshAccessToken(RunningApp host, string refreshToken)
    {
        using var http = new HttpClient { BaseAddress = new Uri(host.Identity.Issuer) };
        using var response = await http.PostAsync("connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = "web",
            ["client_secret"] = host.Identity.Secret
        }), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("access_token").GetString()!;
    }
}
