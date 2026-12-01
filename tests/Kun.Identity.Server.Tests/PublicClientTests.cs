using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kun.Identity.Abstractions;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using static Kun.Identity.Server.Tests.AccountSupport;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Kun.Identity.Server.Tests;

// 公开客户端（S1-IDP-044）：桌面端这类装在用户电脑上、存不住密钥的程序。登记的形状与平台宿主从 Identity:Clients:N（ClientType=public）读出的相同——
// 公开、本机应用（native）、不带密钥、只开授权码与刷新，回调是本机回环地址（宿主读出的形状由 PlatformIdentityClientTests 核对）。这里在真实的协议面、
// 内置账号模型与 PostgreSQL 上验证：授权码加 PKCE、不带密钥换码与刷新轮换；回环回调登记时不写端口、请求可带任意端口，只对标为 native 的公开客户端；
// 别的地址与机密客户端照旧逐字比对；不带 PKCE、用客户端凭据都被拒；会话吊销、账号停用之后刷新失败。
public sealed class PublicClientTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Desktop = "desktop", Partner = "partner";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static string Id(Guid id) => id.ToString("D");

    // 与平台宿主给官方客户端的权限相同：授权、令牌、结束会话与撤销端点，授权码与刷新两种授权方式，没有客户端凭据。
    private static readonly string[] Granted = [Permissions.Endpoints.Authorization, Permissions.Endpoints.Token, Permissions.Endpoints.EndSession, Permissions.Endpoints.Revocation,
        Permissions.GrantTypes.AuthorizationCode, Permissions.GrantTypes.RefreshToken, Permissions.ResponseTypes.Code, Permissions.Prefixes.Scope + "qian.api"];

    private static IdentityClientRegistration DesktopClient()
    {
        var descriptor = new OpenIddictApplicationDescriptor { ClientId = Desktop, ClientType = ClientTypes.Public, ApplicationType = ApplicationTypes.Native, ConsentType = ConsentTypes.Explicit };
        descriptor.RedirectUris.UnionWith([new Uri("http://127.0.0.1/callback"), new Uri("http://[::1]/callback")]);
        descriptor.Permissions.UnionWith(Granted);
        return new IdentityClientRegistration { Application = descriptor, Resources = [AccountsHost.Resource] };
    }

    // 机密客户端也登记一个不带端口的回环回调与一个外部回调：它不是 native，两个都只认原样。
    private static IdentityClientRegistration PartnerClient()
    {
        var descriptor = new OpenIddictApplicationDescriptor
        {
            ClientId = Partner,
            ClientSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            ClientType = ClientTypes.Confidential,
            ConsentType = ConsentTypes.Implicit
        };
        descriptor.RedirectUris.UnionWith([new Uri("http://127.0.0.1/partner-callback"), new Uri("https://rp.example.org/callback")]);
        descriptor.Permissions.UnionWith(Granted);
        return new IdentityClientRegistration { Application = descriptor, Resources = [AccountsHost.Resource] };
    }

    // 桌面端在本机临时开的端口（系统分配的临时端口段里随便取一个，协议面只做 302，不会去连它）。
    private static int Port() => Random.Shared.Next(49152, 65535);

    [Fact]
    public async Task 公开客户端_授权码加PKCE_不带密钥换码_受众是登记的资源_刷新轮换_复用旧刷新整族吊销()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, person, _) = await SignedIn(host);
        // 登记成公开的本机应用，不存密钥；Kun 的客户端镜像记为 public。
        Assert.Equal("public|native|", await host.Text($"SELECT client_type || '|' || coalesce(application_type, '') || '|' || coalesce(client_secret, '') FROM plugin_qian_identity.open_iddict_applications WHERE client_id = '{Desktop}'"));
        Assert.Equal("public", await host.Text($"SELECT type FROM plugin_qian_identity.clients WHERE client_id = '{Desktop}'"));

        var redirect = $"http://127.0.0.1:{Port()}/callback";
        var authorization = await Authorize(browser, Desktop, redirect);
        Assert.Equal(HttpStatusCode.Redirect, authorization.Status);
        Assert.StartsWith(redirect + "?", authorization.Location, StringComparison.Ordinal);
        var exchanged = await Token(browser, new()
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = Desktop,
            ["code"] = authorization.Code!,
            ["redirect_uri"] = redirect,
            ["code_verifier"] = authorization.Verifier
        });
        Assert.True(exchanged.Status == HttpStatusCode.OK, exchanged.Body.ToString());
        var access = new JsonWebToken(exchanged.Body.GetProperty("access_token").GetString());
        Assert.Equal([AccountsHost.Resource], access.Audiences);
        Assert.Equal((Id(person), "user", Desktop), (access.Subject, access.GetClaim("principal_kind").Value, access.GetClaim("client_id").Value));
        Assert.InRange(exchanged.Body.GetProperty("expires_in").GetInt32(), 895, 900);
        Assert.Equal(JsonValueKind.String, exchanged.Body.GetProperty("id_token").ValueKind);
        var refresh = exchanged.Body.GetProperty("refresh_token").GetString()!;

        // 刷新只带 client_id：换到新的刷新令牌，受众仍是登记的资源。
        var rotated = await Token(browser, new() { ["grant_type"] = "refresh_token", ["client_id"] = Desktop, ["refresh_token"] = refresh });
        Assert.True(rotated.Status == HttpStatusCode.OK, rotated.Body.ToString());
        var next = rotated.Body.GetProperty("refresh_token").GetString()!;
        Assert.NotEqual(refresh, next);
        Assert.Equal([AccountsHost.Resource], new JsonWebToken(rotated.Body.GetProperty("access_token").GetString()).Audiences);
        // 复用已经换过的旧刷新令牌被拒，整个授权族随之吊销：刚换到的那枚也不能再用。
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_grant"), Error(await Token(browser, new() { ["grant_type"] = "refresh_token", ["client_id"] = Desktop, ["refresh_token"] = refresh })));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_grant"), Error(await Token(browser, new() { ["grant_type"] = "refresh_token", ["client_id"] = Desktop, ["refresh_token"] = next })));
    }

    [Fact]
    public async Task 回环回调_登记时不写端口_请求可带任意本机端口_IPv4与IPv6都认_别的写法一律不认_换码要用同一个回调()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, _, _) = await SignedIn(host);
        var port = Port();
        foreach (var redirect in new[] { $"http://127.0.0.1:{port}/callback", $"http://127.0.0.1:{Port()}/callback", $"http://[::1]:{port}/callback" })
        {
            var accepted = await Authorize(browser, Desktop, redirect);
            Assert.True(accepted.Status == HttpStatusCode.Redirect && accepted.Code is not null, redirect + " " + accepted.Status);
            Assert.StartsWith(redirect + "?", accepted.Location, StringComparison.Ordinal);
        }
        // localhost、127.0.0.0/8 里别的地址、IPv4 映射的 IPv6、https、显式写出缺省端口、路径或查询串不同、外部地址：都不是登记的回调，协议库直接 400，不跳转。
        foreach (var redirect in new[]
        {
            $"http://localhost:{port}/callback", $"http://127.0.0.2:{port}/callback", $"http://[::ffff:127.0.0.1]:{port}/callback", $"https://127.0.0.1:{port}/callback",
            "http://127.0.0.1:80/callback", $"http://127.0.0.1:{port}/callback/", $"http://127.0.0.1:{port}/other", $"http://127.0.0.1:{port}/callback?next=1",
            $"http://desktop.example:{port}/callback", "https://desktop.example/callback"
        })
        {
            var rejected = await Authorize(browser, Desktop, redirect);
            Assert.True(rejected.Status == HttpStatusCode.BadRequest && rejected.Location is null, redirect + " " + rejected.Status + " " + rejected.Location);
            Assert.Contains("redirect_uri", rejected.Body, StringComparison.Ordinal);
        }
        // 授权码绑定授权请求里的那个回调：换码时换个端口不行，原样才行。
        var issued = await Authorize(browser, Desktop, $"http://127.0.0.1:{port}/callback");
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_grant"), Error(await Token(browser, new()
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = Desktop,
            ["code"] = issued.Code!,
            ["redirect_uri"] = $"http://127.0.0.1:{port + 1}/callback",
            ["code_verifier"] = issued.Verifier
        })));
        var again = await Authorize(browser, Desktop, $"http://[::1]:{port}/callback");
        var exchanged = await Token(browser, new()
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = Desktop,
            ["code"] = again.Code!,
            ["redirect_uri"] = $"http://[::1]:{port}/callback",
            ["code_verifier"] = again.Verifier
        });
        Assert.True(exchanged.Status == HttpStatusCode.OK, exchanged.Body.ToString());
    }

    [Fact]
    public async Task 机密客户端与外部回调照旧逐字比对_登记不带端口的回环地址也不放宽()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient(), PartnerClient()]);
        var (browser, _, _) = await SignedIn(host);
        var port = Port();
        foreach (var redirect in new[] { "http://127.0.0.1/partner-callback", "https://rp.example.org/callback" })
            Assert.Equal(HttpStatusCode.Redirect, (await Authorize(browser, Partner, redirect)).Status);
        foreach (var (client, redirect) in new[]
        {
            (Partner, $"http://127.0.0.1:{port}/partner-callback"), (Partner, "https://rp.example.org:8443/callback"), (Partner, "https://rp.example.org/callback/"),
            (Partner, "https://rp.example.org/callback?next=1"), (Partner, "http://rp.example.org/callback"),
            // 缺省的机密客户端 web 登记的是发行方上带端口的回环地址：换个端口同样不认。
            ("web", $"http://127.0.0.1:{(new Uri(host.Redirect).Port == port ? port + 1 : port)}/callback")
        })
        {
            var rejected = await Authorize(browser, client, redirect);
            Assert.True(rejected.Status == HttpStatusCode.BadRequest && rejected.Location is null, client + " " + redirect + " " + rejected.Status);
        }
    }

    [Fact]
    public async Task 公开客户端_不带PKCE或用plain不签发_换码不带或带错校验串被拒_带密钥被拒_用客户端凭据被拒()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, _, _) = await SignedIn(host);
        var redirect = $"http://127.0.0.1:{Port()}/callback";
        // 协议库先查 PKCE 参数、后认回调，所以直接回 400，不跳转，更没有授权码。
        foreach (var method in new[] { null, "plain" })
        {
            var refused = await Authorize(browser, Desktop, redirect, method);
            Assert.True(refused.Status == HttpStatusCode.BadRequest && refused.Location is null, method + " " + refused.Status + " " + refused.Location);
            Assert.Contains("code_challenge", refused.Body, StringComparison.Ordinal);
        }
        // 换码时不带校验串、带错校验串都换不到；公开客户端带上密钥是客户端认证失败。
        var missing = await Authorize(browser, Desktop, redirect);
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"), Error(await Token(browser, new()
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = Desktop,
            ["code"] = missing.Code!,
            ["redirect_uri"] = redirect
        })));
        var wrong = await Authorize(browser, Desktop, redirect);
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_grant"), Error(await Token(browser, new()
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = Desktop,
            ["code"] = wrong.Code!,
            ["redirect_uri"] = redirect,
            ["code_verifier"] = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(48))
        })));
        var secret = await Authorize(browser, Desktop, redirect);
        Assert.Equal((HttpStatusCode.Unauthorized, "invalid_client"), Error(await Token(browser, new()
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = Desktop,
            ["client_secret"] = "not-a-secret",
            ["code"] = secret.Code!,
            ["redirect_uri"] = redirect,
            ["code_verifier"] = secret.Verifier
        })));
        // 客户端凭据：不带密钥时协议库要求先认证客户端（invalid_request），带了密钥也不是这个客户端能用的授权方式（unauthorized_client），都拿不到令牌。
        var machine = await Token(browser, new() { ["grant_type"] = "client_credentials", ["client_id"] = Desktop, ["scope"] = "qian.api" });
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"), Error(machine));
        var forged = await Token(browser, new() { ["grant_type"] = "client_credentials", ["client_id"] = Desktop, ["client_secret"] = "not-a-secret", ["scope"] = "qian.api" });
        Assert.Equal((HttpStatusCode.BadRequest, "unauthorized_client"), Error(forged));
        Assert.False(machine.Body.TryGetProperty("access_token", out _) || forged.Body.TryGetProperty("access_token", out _));
    }

    [Fact]
    public async Task 会话吊销或账号停用之后_公开客户端的刷新被拒()
    {
        await using var host = await AccountsHost.Start(postgres, clients: [DesktopClient()]);
        var (browser, person, phone) = await SignedIn(host);
        var revoked = await Tokens(browser);
        await host.Service.RevokeSessionsAsync(new SessionRevocation(person, null, "forced", "desktop-revoke"), Ct);
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_grant"), Error(await Token(browser, new() { ["grant_type"] = "refresh_token", ["client_id"] = Desktop, ["refresh_token"] = revoked })));

        var again = host.NewBrowser();
        Assert.Equal("authenticated", (await again.Login(phone, Password, Desktop)).Body.GetProperty("status").GetString());
        var disabled = await Tokens(again);
        await host.Accounts.SetPersonStatusAsync(person, AccountStatuses.Disabled, "ops", Ct);
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_grant"), Error(await Token(again, new() { ["grant_type"] = "refresh_token", ["client_id"] = Desktop, ["refresh_token"] = disabled })));
    }

    // 一个租户成员经账号接口登录（client_id 是桌面端），浏览器拿到账号 Cookie。
    private static async Task<(AccountsHost.Browser Browser, Guid Person, string Phone)> SignedIn(AccountsHost.Running host)
    {
        var tenant = host.Tenants.Add("desk-" + Guid.NewGuid().ToString("N")[..8]);
        var (person, phone) = await CreatePerson(host);
        await Join(host, tenant, person.Id);
        var browser = host.NewBrowser();
        Assert.Equal("authenticated", (await browser.Login(phone, Password, Desktop)).Body.GetProperty("status").GetString());
        return (browser, person.Id, phone);
    }

    // 走完授权码与换码，返回刷新令牌。
    private static async Task<string> Tokens(AccountsHost.Browser browser)
    {
        var redirect = $"http://127.0.0.1:{Port()}/callback";
        var authorization = await Authorize(browser, Desktop, redirect);
        var exchanged = await Token(browser, new()
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = Desktop,
            ["code"] = authorization.Code!,
            ["redirect_uri"] = redirect,
            ["code_verifier"] = authorization.Verifier
        });
        Assert.True(exchanged.Status == HttpStatusCode.OK, exchanged.Body.ToString());
        return exchanged.Body.GetProperty("refresh_token").GetString()!;
    }

    // 授权请求：浏览器带着账号 Cookie 访问授权端点。公开客户端的请求先被带到确认页，这里替用户点一次「允许」再回到授权请求（确认这一步本身的行为由 PublicClientConsentTests 验证）。
    // 签发时 302 到回调并带 code；回调不认时协议库回 400，不跳转。method 为 null 时不带 PKCE。
    private static async Task<Authorization> Authorize(AccountsHost.Browser browser, string client, string redirect, string? method = "S256")
    {
        var verifier = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(48));
        var query = new Dictionary<string, string?>
        {
            ["client_id"] = client,
            ["redirect_uri"] = redirect,
            ["response_type"] = "code",
            ["scope"] = "openid offline_access qian.api",
            ["nonce"] = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(24))
        };
        if (method is not null)
        {
            query["code_challenge_method"] = method;
            query["code_challenge"] = method == CodeChallengeMethods.Sha256 ? Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))) : verifier;
        }
        using var response = await browser.Authorize(QueryHelpers.AddQueryString("connect/authorize", query));
        var location = response.Headers.Location?.OriginalString;
        var code = location is null ? null : QueryHelpers.ParseQuery(new Uri(location).Query).TryGetValue("code", out var value) ? value.ToString() : null;
        return new(response.StatusCode, location, code, verifier, await response.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Token(AccountsHost.Browser browser, Dictionary<string, string> form)
    {
        using var response = await browser.Http.PostAsync("connect/token", new FormUrlEncodedContent(form), Ct);
        return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone());
    }

    private static (HttpStatusCode Status, string? Error) Error((HttpStatusCode Status, JsonElement Body) response) =>
        (response.Status, response.Body.TryGetProperty("error", out var error) ? error.GetString() : null);

    private sealed record Authorization(HttpStatusCode Status, string? Location, string? Code, string Verifier, string Body);
}
