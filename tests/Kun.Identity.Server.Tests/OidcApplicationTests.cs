using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kun.Identity.Abstractions;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server.Tests;

public sealed class OidcApplicationTests(PostgresFixture postgres, RedisFixture redis)
    : IClassFixture<PostgresFixture>, IClassFixture<RedisFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DirectoryAgentContract PublicContract = DirectoryAgentContract.Load(LoginMethodContractTests.PublicContract);

    private sealed class AlwaysAvailableDelivery : IIdentityCodeDelivery
    {
        public bool IsAvailable(string channel) => channel is "email" or "sms";
        public Task SendAsync(string channel, string destination, string code, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task 动态创建Web与SPA与桌面应用_支持完整PKCE换码_UserInfo_跨域CORS预检与密钥轮换()
    {
        await using var host = await AccountsHost.Start(
            postgres,
            redis: redis.ConnectionString,
            configure: builder =>
            {
                builder.Services.AddDeliveryIntegrations();
                builder.Services.AddSingleton<IIdentityCodeDelivery>(new AlwaysAvailableDelivery());
            });

        var apps = host.Services.GetRequiredService<OidcApplicationService>();
        var overview = apps.List();
        Assert.Equal(host.Issuer, overview.Issuer);
        Assert.NotEmpty(overview.BuiltIn);
        Assert.Empty(overview.Applications);

        // 1. 创建 Web 服务端机密应用与 SPA 前端公开应用、本地回环应用
        var webCreated = await apps.CreateAsync(new CreateOidcApplicationInput(
            "企业知识库",
            "web",
            "b2b",
            "kb-portal",
            ["https://kb.example.test/api/auth/callback"],
            ["https://kb.example.test/signed-out"],
            ["password", "email"]), Ct);
        Assert.Equal("kb-portal", webCreated.Application.ClientId);
        Assert.NotNull(webCreated.ClientSecret);
        Assert.StartsWith("jx_sec_", webCreated.ClientSecret, StringComparison.Ordinal);

        var spaCreated = await apps.CreateAsync(new CreateOidcApplicationInput(
            "前端工作台",
            "spa",
            "consumer",
            null,
            ["https://spa.example.test/auth/callback"],
            ["https://spa.example.test/"],
            ["email", "sms"]), Ct);
        Assert.StartsWith("app_", spaCreated.Application.ClientId, StringComparison.Ordinal);
        Assert.Null(spaCreated.ClientSecret);
        Assert.Contains("https://spa.example.test", spaCreated.Application.AllowedOrigins);

        var nativeCreated = await apps.CreateAsync(new CreateOidcApplicationInput(
            "本地命令行工具",
            "native",
            "b2b",
            null,
            ["http://127.0.0.1/callback"],
            null,
            ["password"]), Ct);
        Assert.Equal("native", nativeCreated.Application.AppKind);

        // 2. 登录方式公开接口按动态应用返回应用品牌标题并过滤允许的方式，同时支持后台动态开关自助注册
        var browser = host.NewBrowser();
        var currentSettings = await host.Service.LoginMethods.ViewAsync(Ct);
        Assert.False(currentSettings.Registration.Enabled);
        Assert.True(currentSettings.Registration.Available);

        await host.Service.LoginMethods.EditAsync(new LoginMethodsInput(
            currentSettings.Revision,
            [.. LoginMethodDocument.Default.Methods.Select(m => m with { Web = true, Desktop = true })],
            new SsoSetting(),
            new TermsSetting(),
            RegistrationEnabled: true), Ct);

        var appLoginView = await browser.Json(HttpMethod.Get, "api/identity/login-methods?client_id=kb-portal");
        Assert.Equal(HttpStatusCode.OK, appLoginView.Status);
        Assert.Empty(PublicContract.ValidateComponent("LoginMethods", appLoginView.Body));
        Assert.True(appLoginView.Body.GetProperty("registration").GetBoolean());
        Assert.Equal("企业知识库", appLoginView.Body.GetProperty("application").GetProperty("name").GetString());
        Assert.Equal("b2b", appLoginView.Body.GetProperty("application").GetProperty("audience_mode").GetString());
        var resolvedMethods = appLoginView.Body.GetProperty("methods").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(["password", "email"], resolvedMethods);

        // 3. SPA 应用跨域 CORS 预检：注册源放行，未注册源不附加 CORS 头
        using (var preflight = new HttpRequestMessage(HttpMethod.Options, "connect/token"))
        {
            preflight.Headers.Add("Origin", "https://spa.example.test");
            using var corsRes = await browser.Http.SendAsync(preflight, Ct);
            Assert.Equal(HttpStatusCode.NoContent, corsRes.StatusCode);
            Assert.Equal("https://spa.example.test", corsRes.Headers.GetValues("Access-Control-Allow-Origin").Single());
        }

        using (var evilPreflight = new HttpRequestMessage(HttpMethod.Options, "connect/token"))
        {
            evilPreflight.Headers.Add("Origin", "https://evil.example.test");
            using var evilRes = await browser.Http.SendAsync(evilPreflight, Ct);
            Assert.False(evilRes.Headers.Contains("Access-Control-Allow-Origin"));
        }

        // 4. 创建测试平台用户并用动态创建的 Web 应用跑完整 OIDC 授权码 + S256 PKCE + UserInfo 流程
        using (var pwd = new AuthenticationProof(Encoding.UTF8.GetBytes("StrongPass#2026!")))
        {
            await host.Accounts.CreatePersonAsync(new CreatePerson("张工",
                [new IdentifierInput(IdentifierKind.Username, "zhanggong", true)])
            {
                InitialPassword = pwd,
                RequirePasswordChange = false,
                PlatformAccess = true
            }, Ct);
        }

        var login = await browser.Login("zhanggong", "StrongPass#2026!", client: "kb-portal");
        Assert.Equal(HttpStatusCode.OK, login.Status);
        Assert.True(browser.HasAccountCookie);

        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var authorizeUrl = QueryHelpers.AddQueryString("connect/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = "kb-portal",
            ["redirect_uri"] = "https://kb.example.test/api/auth/callback",
            ["scope"] = "openid profile offline_access",
            ["state"] = "state-123",
            ["nonce"] = "nonce-456",
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256"
        });

        using var authRes = await browser.Authorize(authorizeUrl);
        Assert.Equal(HttpStatusCode.Redirect, authRes.StatusCode);
        var callbackUri = authRes.Headers.Location!;
        Assert.Equal("kb.example.test", callbackUri.Host);
        var query = QueryHelpers.ParseQuery(callbackUri.Query);
        var code = query["code"].ToString();
        Assert.False(string.IsNullOrEmpty(code));

        using var tokenRes = await browser.Http.PostAsync("connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = "kb-portal",
            ["client_secret"] = webCreated.ClientSecret!,
            ["redirect_uri"] = "https://kb.example.test/api/auth/callback",
            ["code"] = code,
            ["code_verifier"] = verifier
        }), Ct);
        Assert.Equal(HttpStatusCode.OK, tokenRes.StatusCode);
        var tokenJson = JsonDocument.Parse(await tokenRes.Content.ReadAsStringAsync(Ct)).RootElement;
        var accessToken = tokenJson.GetProperty("access_token").GetString()!;
        Assert.False(string.IsNullOrEmpty(accessToken));

        using var userInfoReq = new HttpRequestMessage(HttpMethod.Get, "connect/userinfo");
        userInfoReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var userInfoRes = await browser.Http.SendAsync(userInfoReq, Ct);
        Assert.Equal(HttpStatusCode.OK, userInfoRes.StatusCode);
        var userInfoJson = JsonDocument.Parse(await userInfoRes.Content.ReadAsStringAsync(Ct)).RootElement;
        Assert.Equal("张工", userInfoJson.GetProperty("name").GetString());

        // 5. 密钥轮换、停用与删除
        var rotated = await apps.RotateSecretAsync("kb-portal", Ct);
        Assert.NotNull(rotated.ClientSecret);
        Assert.NotEqual(webCreated.ClientSecret, rotated.ClientSecret);

        var disabled = await apps.UpdateAsync("kb-portal", new UpdateOidcApplicationInput("企业知识库 v2", Enabled: false), Ct);
        Assert.False(disabled.Enabled);
        Assert.Equal("企业知识库 v2", disabled.DisplayName);

        await apps.DeleteAsync(spaCreated.Application.ClientId, Ct);
        await apps.DeleteAsync(nativeCreated.Application.ClientId, Ct);
        Assert.Single(apps.List().Applications);
    }
}
