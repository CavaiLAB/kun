using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Kun.Identity.Server;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Kun.Platform.Host.Tests;

// 身份分支从 Identity:Clients:N 登记客户端（S1-IDP-044）：不写 ClientType 照旧是机密客户端、要密钥文件；ClientType=public 读成不带密钥的公开客户端，
// 按本机应用（native）登记，回调只能是 127.0.0.1 或 [::1] 上的 http 地址，给了 SecretFile 或退出回跳地址都拒绝启动。
// 公开客户端在真实宿主里走完授权码加 PKCE 与刷新由 PlatformIdentityHostTests 第十二步覆盖；协议层的细节（回环端口、PKCE、刷新与吊销）在身份服务的 PublicClientTests。
public sealed class PlatformIdentityClientTests
{
    private const string Resource = "https://api.example.test";
    private static readonly string[] Granted = [Permissions.Endpoints.Authorization, Permissions.Endpoints.Token, Permissions.Endpoints.EndSession, Permissions.Endpoints.Revocation,
        Permissions.GrantTypes.AuthorizationCode, Permissions.GrantTypes.RefreshToken, Permissions.ResponseTypes.Code, Permissions.Prefixes.Scope + "qian.api"];

    [Fact]
    public void 服务客户端只接受客户端凭据并绑定单一租户()
    {
        var directory = Directory.CreateTempSubdirectory("kun-identity-service-");
        try
        {
            var secretFile = Path.Combine(directory.FullName, "service-secret");
            File.WriteAllText(secretFile, "fixture-secret\n");
            var tenant = Guid.NewGuid();
            var settings = new Dictionary<string, string?>
            {
                ["ClientId"] = "fixture-service",
                ["TenantId"] = tenant.ToString("D"),
                ["SecretFile"] = secretFile,
                ["Resource"] = Resource
            };
            var registration = PlatformIdentity.ServiceClient(Section(settings));
            Assert.Equal(tenant, registration.TenantId);
            Assert.Equal([Resource], registration.Resources);
            Assert.Equal(ClientTypes.Confidential, registration.Application.ClientType);
            Assert.Equal("fixture-secret", registration.Application.ClientSecret);
            Assert.Empty(registration.Application.RedirectUris);
            Assert.Equal([Permissions.Endpoints.Token, Permissions.GrantTypes.ClientCredentials, Permissions.Prefixes.Scope + "qian.api"],
                registration.Application.Permissions.Order(StringComparer.Ordinal));
            settings["TenantId"] = Guid.Empty.ToString("D");
            Assert.Throws<InvalidOperationException>(() => PlatformIdentity.ServiceClient(Section(settings)));
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("confidential")]
    [InlineData("Confidential")]
    public void 不写ClientType照旧是机密客户端_密钥从Secret文件读_回调与退出回跳原样登记(string? clientType)
    {
        var directory = Directory.CreateTempSubdirectory("kun-identity-client-");
        try
        {
            var secretFile = Path.Combine(directory.FullName, "gateway-client-secret");
            File.WriteAllText(secretFile, "gateway-secret-value\n");
            var registration = PlatformIdentity.Client(Section(new()
            {
                ["ClientId"] = "gateway",
                ["ClientType"] = clientType,
                ["SecretFile"] = secretFile,
                ["RedirectUri"] = "https://console.example.test/auth/callback",
                ["PostLogoutRedirectUri"] = "https://console.example.test/",
                ["Resource"] = Resource
            }));
            var application = registration.Application;
            Assert.Equal((ClientTypes.Confidential, (string?)null, "gateway-secret-value", ConsentTypes.Implicit, "gateway"),
                (application.ClientType, application.ApplicationType, application.ClientSecret, application.ConsentType, application.DisplayName));
            Assert.Equal(["https://console.example.test/auth/callback"], application.RedirectUris.Select(uri => uri.OriginalString));
            Assert.Equal(["https://console.example.test/"], application.PostLogoutRedirectUris.Select(uri => uri.OriginalString));
            Assert.Equal(Granted.Order(StringComparer.Ordinal), application.Permissions.Order(StringComparer.Ordinal));
            Assert.Equal([Resource], registration.Resources);
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("public", "http://127.0.0.1/callback")]
    [InlineData("Public", "http://[::1]/callback")]
    [InlineData("public", "http://127.0.0.1:47613/callback")]
    public void ClientType为public读成公开客户端_本机应用_不带密钥_没有客户端凭据(string clientType, string redirect)
    {
        var registration = PlatformIdentity.Client(Section(new()
        {
            ["ClientId"] = "desktop",
            ["ClientType"] = clientType,
            ["DisplayName"] = "桌面端",
            ["RedirectUri"] = redirect,
            ["Resource"] = Resource,
            ["Scopes:0"] = "qian.desktop"
        }));
        var application = registration.Application;
        // 公开客户端登记为显式同意：每一次授权请求都要人确认，没有配置项能改（S1-IDP-045）。
        Assert.Equal(("desktop", ClientTypes.Public, ApplicationTypes.Native, (string?)null, ConsentTypes.Explicit, "桌面端"),
            (application.ClientId, application.ClientType, application.ApplicationType, application.ClientSecret, application.ConsentType, application.DisplayName));
        Assert.Equal([redirect], application.RedirectUris.Select(uri => uri.OriginalString));
        Assert.Empty(application.PostLogoutRedirectUris);
        Assert.Equal(Granted.Append(Permissions.Prefixes.Scope + "qian.desktop").Order(StringComparer.Ordinal), application.Permissions.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(Permissions.GrantTypes.ClientCredentials, application.Permissions);
        Assert.Equal([Resource], registration.Resources);
    }

    [Theory]
    [InlineData("public", "SecretFile", "/var/run/secrets/desktop-secret", ":SecretFile")]
    [InlineData("public", "SecretFile", "", ":SecretFile")]
    [InlineData("public", "PostLogoutRedirectUri", "http://127.0.0.1/signed-out", ":PostLogoutRedirectUri")]
    [InlineData("public", "RedirectUri", "http://localhost/callback", ":RedirectUri")]
    [InlineData("public", "RedirectUri", "http://localhost:47613/callback", ":RedirectUri")]
    [InlineData("public", "RedirectUri", "https://127.0.0.1/callback", ":RedirectUri")]
    [InlineData("public", "RedirectUri", "http://127.0.0.2/callback", ":RedirectUri")]
    [InlineData("public", "RedirectUri", "https://desktop.example.test/callback", ":RedirectUri")]
    [InlineData("public", "RedirectUri", "com.example.desktop:/callback", ":RedirectUri")]
    [InlineData("public", "RedirectUri", "http://127.0.0.1/callback?from=desktop", ":RedirectUri")]
    [InlineData("public", "RedirectUri", "http://user@127.0.0.1/callback", ":RedirectUri")]
    [InlineData("machine", null, null, ":ClientType")]
    [InlineData("confidential", "SecretFile", null, ":SecretFile")]
    public void 配置不合格拒绝启动并指出是哪一项(string clientType, string? key, string? value, string reported)
    {
        var settings = new Dictionary<string, string?> { ["ClientId"] = "desktop", ["ClientType"] = clientType, ["RedirectUri"] = "http://127.0.0.1/callback", ["Resource"] = Resource };
        if (key is not null) settings[key] = value;
        var error = Assert.Throws<InvalidOperationException>(() => PlatformIdentity.Client(Section(settings)));
        Assert.Contains("Identity:Clients:0" + reported, error.Message, StringComparison.Ordinal);
    }

    // 端类型（S1-IDP-047）：公开客户端登录后有自己的一份账号会话，会话列表与单端模式按它登记的端类型算。
    // 不写时公开客户端缺省 desktop、带密钥的客户端缺省 pc；写了就照写的登记。
    [Theory]
    [InlineData("public", null, "desktop")]
    [InlineData("public", "", "desktop")]
    [InlineData("public", "mobile", "mobile")]
    [InlineData("confidential", null, "pc")]
    [InlineData(null, null, "pc")]
    [InlineData("confidential", "pad", "pad")]
    public void 端类型可选_公开客户端缺省desktop_带密钥的客户端缺省pc(string? clientType, string? deviceType, string expected)
    {
        var directory = Directory.CreateTempSubdirectory("kun-identity-client-");
        try
        {
            var secretFile = Path.Combine(directory.FullName, "gateway-client-secret");
            File.WriteAllText(secretFile, "gateway-secret-value");
            var isPublic = clientType == "public";
            var settings = new Dictionary<string, string?>
            {
                ["ClientId"] = isPublic ? "desktop" : "gateway",
                ["ClientType"] = clientType,
                ["DeviceType"] = deviceType,
                ["RedirectUri"] = isPublic ? "http://127.0.0.1/callback" : "https://console.example.test/auth/callback",
                ["Resource"] = Resource
            };
            if (!isPublic) settings["SecretFile"] = secretFile;
            Assert.Equal(expected, PlatformIdentity.Client(Section(settings)).DeviceType);
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("Desktop")]
    [InlineData("1pc")]
    [InlineData("a-very-long-device-type")]
    [InlineData("pc mobile")]
    public void 端类型写得不合格拒绝启动并指出是哪一项(string deviceType)
    {
        var error = Assert.Throws<InvalidOperationException>(() => PlatformIdentity.Client(Section(new()
        { ["ClientId"] = "desktop", ["ClientType"] = "public", ["DeviceType"] = deviceType, ["RedirectUri"] = "http://127.0.0.1/callback", ["Resource"] = Resource })));
        Assert.Contains("Identity:Clients:0:DeviceType", error.Message, StringComparison.Ordinal);
    }

    // 宿主读出的两种客户端都过得了身份服务的启动校验：宿主与协议库对本机回环回调用的是同一条规则。
    [Fact]
    public void 宿主读出的机密与公开客户端都过得了身份服务的启动校验()
    {
        var directory = Directory.CreateTempSubdirectory("kun-identity-client-");
        try
        {
            var secretFile = Path.Combine(directory.FullName, "gateway-client-secret");
            File.WriteAllText(secretFile, "gateway-secret-value");
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Identity:Clients:0:ClientId"] = "gateway",
                ["Identity:Clients:0:SecretFile"] = secretFile,
                ["Identity:Clients:0:RedirectUri"] = "https://console.example.test/auth/callback",
                ["Identity:Clients:0:Resource"] = Resource,
                ["Identity:Clients:1:ClientId"] = "desktop",
                ["Identity:Clients:1:ClientType"] = "public",
                ["Identity:Clients:1:RedirectUri"] = "http://127.0.0.1/callback",
                ["Identity:Clients:1:Resource"] = Resource
            }).Build();
            using var rsa = RSA.Create(2048);
            using var certificate = new CertificateRequest("CN=platform-identity-clients", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
            var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Production" });
            builder.Services.AddKunIdentityServer(new IdentityServerOptions
            {
                Issuer = new Uri("https://identity.example.test/"),
                SigningCertificates = [certificate],
                EncryptionCertificates = [certificate],
                Clients = [.. configuration.GetSection("Identity:Clients").GetChildren().Select(PlatformIdentity.Client)]
            }, builder.Environment);
        }
        finally { directory.Delete(true); }
    }

    private static IConfigurationSection Section(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(pair => new KeyValuePair<string, string?>("Identity:Clients:0:" + pair.Key, pair.Value))).Build()
            .GetSection("Identity:Clients:0");
}
