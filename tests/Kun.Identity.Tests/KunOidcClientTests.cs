using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Kun.Identity.Configuration;
using Kun.Identity.Implementations;
using Kun.Identity.Tests.Infrastructure;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Kun.Identity.Tests;

public sealed class KunOidcClientTests
{
    [Fact]
    public async Task CodeExchange_SendsPkceAndValidatesSignedNonceBoundIdentity()
    {
        using var provider = new ProtocolFixture();
        var tokens = await provider.Client.ExchangeCodeAsync(provider.Request, TestContext.Current.CancellationToken);
        tokens.ValidatedPrincipal!.FindFirst("sub")!.Value.Should().Be("user-a");
        provider.Handler.LastForm.Should().Contain("code_verifier=" + provider.Request.CodeVerifier).And.Contain("grant_type=authorization_code");
        provider.Handler.LastAuthorization.Should().Be("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-client:s%3Ae+c")));
    }

    [Fact]
    public void Defaults_ExposeTheSupportedSigningAlgorithmsAndClockSkew()
    {
        var options = new KunOidcClientOptions();
        options.AllowedSigningAlgorithms.Should().BeEquivalentTo(
            "RS256", "RS384", "RS512", "PS256", "PS384", "PS512", "ES256", "ES384", "ES512");
        options.ClockSkew.Should().Be(TimeSpan.FromMinutes(2));
        options.AllowAdditionalAudiences.Should().BeFalse();
    }

    [Fact]
    public async Task CodeExchange_UsesConfiguredAsymmetricAlgorithmAndAuthorizedAudiences()
    {
        using var provider = new ProtocolFixture(SecurityAlgorithms.RsaSsaPssSha384, additionalAudience: true);
        var tokens = await provider.Client.ExchangeCodeAsync(provider.Request, TestContext.Current.CancellationToken);
        tokens.ValidatedPrincipal!.FindAll("aud").Select(claim => claim.Value).Should().BeEquivalentTo("test-client", "profile-api");
        tokens.ValidatedPrincipal.FindFirst("azp")!.Value.Should().Be("test-client");
    }

    [Theory]
    [InlineData("nonce")]
    [InlineData("issuer")]
    [InlineData("audience")]
    [InlineData("signature")]
    [InlineData("expiry")]
    [InlineData("issued-in-future")]
    [InlineData("additional-audience")]
    public async Task CodeExchange_RejectsInvalidIdToken(string fault)
    {
        using var provider = new ProtocolFixture();
        provider.Handler.Token = provider.Token(fault);
        var exchange = () => provider.Client.ExchangeCodeAsync(provider.Request, TestContext.Current.CancellationToken);
        await exchange.Should().ThrowAsync<SecurityTokenValidationException>();
    }

    [Fact]
    public async Task Grants_RefreshChecksSubject_AndMachineGrantUsesClientCredentials()
    {
        using var provider = new ProtocolFixture();
        var refresh = await provider.Client.RefreshAsync("refresh-value", "user-a", TestContext.Current.CancellationToken);
        refresh.ValidatedPrincipal.Should().NotBeNull();
        provider.Handler.LastForm.Should().Contain("grant_type=refresh_token").And.Contain("refresh_token=refresh-value");
        var wrongSubject = () => provider.Client.RefreshAsync("refresh-value", "other-user", TestContext.Current.CancellationToken);
        await wrongSubject.Should().ThrowAsync<SecurityTokenValidationException>();
        provider.Handler.Token = null;
        (await provider.Client.ClientCredentialsAsync("catalog.read", TestContext.Current.CancellationToken)).AccessToken.Should().Be("access-value");
        provider.Handler.LastForm.Should().Contain("grant_type=client_credentials").And.Contain("scope=catalog.read");
    }

    [Fact]
    public async Task Discovery_RefreshesAfterConfiguredInterval()
    {
        using var provider = new ProtocolFixture();
        (await provider.Client.DiscoverAsync(TestContext.Current.CancellationToken)).TokenEndpoint.Should().EndWith("/token");
        provider.Handler.TokenPath = "/next-token";
        (await provider.Client.DiscoverAsync(TestContext.Current.CancellationToken)).TokenEndpoint.Should().EndWith("/token");
        provider.Clock.Advance(TimeSpan.FromMinutes(6));
        (await provider.Client.DiscoverAsync(TestContext.Current.CancellationToken)).TokenEndpoint.Should().EndWith("/next-token");
        provider.Handler.DiscoveryCalls.Should().Be(2);
    }

    [Fact]
    public async Task Logout_RequiresSignedLogoutEventAndForbidsNonce()
    {
        using var provider = new ProtocolFixture();
        var logout = await provider.Client.ValidateLogoutTokenAsync(provider.Token(logout: true), TestContext.Current.CancellationToken);
        logout.Issuer.Should().Be(ProtocolFixture.Authority); logout.Subject.Should().Be("user-a"); logout.SessionId.Should().Be("provider-session");
        var idAsLogout = () => provider.Client.ValidateLogoutTokenAsync(provider.Token(), TestContext.Current.CancellationToken);
        await idAsLogout.Should().ThrowAsync<SecurityTokenValidationException>();
        var nonceInLogout = () => provider.Client.ValidateLogoutTokenAsync(provider.Token("nonce", logout: true), TestContext.Current.CancellationToken);
        await nonceInLogout.Should().ThrowAsync<SecurityTokenValidationException>();
    }

    [Fact]
    public async Task EndSession_PostsSubjectAndSessionWithClientAuthentication_AndMapsProviderAnswers()
    {
        using var provider = new ProtocolFixture();
        var ct = TestContext.Current.CancellationToken;
        // 发现文档没有公布结束会话的端点（别的发行方，或旧版本的身份服务）：走不了这条路，也不发任何请求。
        (await provider.Client.DiscoverAsync(ct)).SessionEndEndpoint.Should().BeNull();
        (await provider.Client.EndSessionAsync("user-a", "provider-session", ct)).Should().Be(OidcSessionEndResult.NotSupported);
        provider.Handler.LastForm.Should().BeNull();

        // 公布了以后：表单只有 sub 与 sid，客户端凭据与令牌端点同一种方式（这里是 Basic），不带任何令牌。
        provider.Handler.SessionEndEndpoint = ProtocolFixture.Authority + "/session/end";
        provider.Clock.Advance(TimeSpan.FromMinutes(6));
        (await provider.Client.DiscoverAsync(ct)).SessionEndEndpoint.Should().Be(ProtocolFixture.Authority + "/session/end");
        (await provider.Client.EndSessionAsync("user-a", "provider session", ct)).Should().Be(OidcSessionEndResult.Ended);
        provider.Handler.LastPath.Should().Be("/session/end");
        provider.Handler.LastForm.Should().Be("sub=user-a&sid=provider+session");
        provider.Handler.LastAuthorization.Should().Be("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-client:s%3Ae+c")));

        // 发行方答复「这个客户端名下没有这个会话」：不是故障，调用方照常清自己的会话。
        provider.Handler.SessionEnd = (HttpStatusCode.NotFound, "{\"code\":\"NOT_FOUND\",\"status\":404}", "application/problem+json");
        (await provider.Client.EndSessionAsync("user-a", "provider-session", ct)).Should().Be(OidcSessionEndResult.NotFound);

        // 其余一律是故障：不带这个错误码的 404（代理、组件未挂载）、凭据被拒、发行方出错。会话有没有结束不知道，交给调用方决定。
        foreach (var failure in new (HttpStatusCode, string, string)[]
        {
            (HttpStatusCode.NotFound, "", "text/plain"), (HttpStatusCode.NotFound, "{\"code\":\"TENANT_NOT_FOUND\"}", "application/problem+json"),
            (HttpStatusCode.NotFound, "not json", "application/problem+json"), (HttpStatusCode.Unauthorized, "{\"code\":\"UNAUTHENTICATED\"}", "application/problem+json"),
            (HttpStatusCode.InternalServerError, "", "text/plain"), (HttpStatusCode.Redirect, "", "text/plain")
        })
        {
            provider.Handler.SessionEnd = failure;
            var call = () => provider.Client.EndSessionAsync("user-a", "provider-session", ct);
            (await call.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(failure.Item1);
        }
        var blank = () => provider.Client.EndSessionAsync("user-a", " ", ct);
        await blank.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task EndSession_PublicClientCannotUseIt_AndInsecureEndpointIsRejected()
    {
        // 公开客户端没有密钥，证明不了自己：不发请求。
        using (var open = new ProtocolFixture(secret: ""))
        {
            open.Handler.SessionEndEndpoint = ProtocolFixture.Authority + "/session/end";
            (await open.Client.EndSessionAsync("user-a", "provider-session", TestContext.Current.CancellationToken)).Should().Be(OidcSessionEndResult.NotSupported);
            open.Handler.LastForm.Should().BeNull();
        }
        // 端点与其他发行方端点守同一条规则：不是 HTTPS 的地址整份发现文档不认，客户端密钥不会发到明文地址。
        using var insecure = new ProtocolFixture();
        insecure.Handler.SessionEndEndpoint = "http://idp.test/session/end";
        var call = () => insecure.Client.EndSessionAsync("user-a", "provider-session", TestContext.Current.CancellationToken);
        await call.Should().ThrowAsync<InvalidOperationException>();
        insecure.Handler.LastForm.Should().BeNull();
    }

    [Fact]
    public async Task LegacyExchange_RejectsFlowWithoutPkceAndNonce()
    {
        using var provider = new ProtocolFixture();
#pragma warning disable KUNOIDC001 // Compatibility gate: old signature remains callable but fails closed.
        var exchange = () => provider.Client.ExchangeCodeAsync("code", "https://app.test/callback", TestContext.Current.CancellationToken);
#pragma warning restore KUNOIDC001
        await exchange.Should().ThrowAsync<NotSupportedException>();
    }

    private sealed class ProtocolFixture : IDisposable
    {
        internal const string Authority = "https://idp.test";
        private readonly RSA _key = RSA.Create(2048);
        internal FakeTimeProvider Clock { get; } = new();
        internal ProtocolHandler Handler { get; }
        internal KunOidcClient Client { get; }
        internal OidcCodeExchange Request { get; } = new("auth-code", "https://app.test/callback", new string('a', 64), "nonce-value");
        private readonly string _algorithm;
        private readonly bool _additionalAudience;

        public ProtocolFixture(string algorithm = SecurityAlgorithms.RsaSha256, bool additionalAudience = false, string secret = "s:e c")
        {
            _algorithm = algorithm;
            _additionalAudience = additionalAudience;
            Clock.SetUtcNow(DateTimeOffset.UtcNow);
            var key = _key.ExportParameters(false);
            var jwks = JsonSerializer.Serialize(new { keys = new[] { new { kty = "RSA", kid = "test-key", alg = algorithm, use = "sig", n = Base64UrlEncoder.Encode(key.Modulus!), e = Base64UrlEncoder.Encode(key.Exponent!) } } });
            Handler = new ProtocolHandler(jwks) { Token = Token() };
            Client = new KunOidcClient(new KunOidcClientOptions { Name = "test", Authority = Authority, ClientId = "test-client", ClientSecret = secret, AllowedSigningAlgorithms = [algorithm], AllowAdditionalAudiences = additionalAudience }, new Factory(Handler), Clock);
        }
        internal string Token(string? fault = null, bool logout = false)
        {
            var now = Clock.GetUtcNow().UtcDateTime;
            var claims = new Dictionary<string, object> { ["sub"] = "user-a", ["sid"] = "provider-session", ["jti"] = Guid.NewGuid().ToString("N") };
            // additional-audience：客户端不允许额外受众时，带本客户端 azp 的多受众令牌也要被拒。
            var multipleAudiences = _additionalAudience || fault == "additional-audience";
            if (multipleAudiences)
            {
                claims["aud"] = new[] { "test-client", "profile-api" };
                claims["azp"] = "test-client";
            }
            if (!logout || fault == "nonce") claims["nonce"] = fault == "nonce" ? "wrong-nonce" : "nonce-value";
            if (logout) claims["events"] = new Dictionary<string, object> { ["http://schemas.openid.net/event/backchannel-logout"] = new Dictionary<string, object>() };
            using var other = RSA.Create(2048);
            return new JwtSecurityTokenHandler().CreateEncodedJwt(new SecurityTokenDescriptor
            {
                Issuer = fault == "issuer" ? "https://other.test" : Authority,
                Audience = multipleAudiences ? null : fault == "audience" ? "other-client" : "test-client",
                // issued-in-future：签发时间比当前时间晚 3 分钟，超出缺省的 2 分钟时钟容差。
                IssuedAt = fault == "issued-in-future" ? now.AddMinutes(3) : now.AddMinutes(-5),
                NotBefore = now.AddMinutes(-5),
                Expires = fault switch { "expiry" => now.AddMinutes(-3), "issued-in-future" => now.AddMinutes(10), _ => now.AddMinutes(2) },
                Claims = claims,
                SigningCredentials = new SigningCredentials(new RsaSecurityKey(fault == "signature" ? other : _key) { KeyId = "test-key" }, _algorithm)
            });
        }
        public void Dispose() { Client.Dispose(); Handler.Dispose(); _key.Dispose(); }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
    private sealed class ProtocolHandler(string jwks) : HttpMessageHandler
    {
        internal string? Token { get; set; }
        internal string TokenPath { get; set; } = "/token";
        internal string? LastForm { get; private set; }
        internal string? LastAuthorization { get; private set; }
        internal string? LastPath { get; private set; }
        internal int DiscoveryCalls { get; private set; }
        /// <summary>发现文档里公布的结束会话端点（Kun 私有的元数据）；null 时不公布。</summary>
        internal string? SessionEndEndpoint { get; set; }
        /// <summary>结束会话端点的答复：状态码、响应体与媒体类型。</summary>
        internal (HttpStatusCode Status, string Body, string MediaType) SessionEnd { get; set; } = (HttpStatusCode.NoContent, "", "text/plain");
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body;
            if (request.RequestUri!.AbsolutePath == "/.well-known/openid-configuration")
            {
                DiscoveryCalls++;
                body = JsonSerializer.Serialize(new { issuer = ProtocolFixture.Authority, authorization_endpoint = ProtocolFixture.Authority + "/auth", token_endpoint = ProtocolFixture.Authority + TokenPath, jwks_uri = ProtocolFixture.Authority + "/jwks", kun_session_end_endpoint = SessionEndEndpoint });
            }
            else if (request.RequestUri.AbsolutePath == "/jwks") body = jwks;
            else if (request.RequestUri.AbsolutePath == "/session/end")
            {
                LastPath = request.RequestUri.AbsolutePath;
                LastForm = await request.Content!.ReadAsStringAsync(cancellationToken);
                LastAuthorization = request.Headers.Authorization?.ToString();
                var answer = new HttpResponseMessage(SessionEnd.Status);
                if (SessionEnd.Body.Length > 0) answer.Content = new StringContent(SessionEnd.Body, Encoding.UTF8, SessionEnd.MediaType);
                return answer;
            }
            else
            {
                LastForm = await request.Content!.ReadAsStringAsync(cancellationToken);
                LastAuthorization = request.Headers.Authorization?.ToString();
                body = JsonSerializer.Serialize(new { access_token = "access-value", id_token = Token, refresh_token = "refresh-value", token_type = "Bearer", expires_in = 300 });
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
