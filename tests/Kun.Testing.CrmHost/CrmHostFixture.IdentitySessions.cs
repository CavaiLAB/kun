using System.Net;
using System.Net.Http.Headers;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    // 以 web 客户端的身份用 refresh token 换令牌，返回状态码（被拒是 400）。
    private protected static async Task<HttpStatusCode> RefreshStatus(RunningApp host, string refreshToken)
    {
        using var http = new HttpClient { BaseAddress = new Uri(host.Identity.Issuer) };
        using var response = await http.PostAsync("connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = "web",
            ["client_secret"] = host.Identity.Secret
        }), Ct);
        return response.StatusCode;
    }

    // 用访问令牌请求 userinfo：令牌仍对应有效会话是 200，会话失效或修订过期是 401。
    private protected static async Task<HttpStatusCode> UserInfoStatus(RunningApp host, string accessToken)
    {
        using var http = new HttpClient { BaseAddress = new Uri(host.Identity.Issuer) };
        using var request = new HttpRequestMessage(HttpMethod.Get, "connect/userinfo");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await http.SendAsync(request, Ct);
        return response.StatusCode;
    }
}
