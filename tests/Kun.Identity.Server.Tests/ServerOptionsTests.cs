using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using OpenIddict.Abstractions;

namespace Kun.Identity.Server.Tests;

public sealed class ServerOptionsTests
{
    [Theory]
    [InlineData("Production", "http://127.0.0.1:5000/", true, false)]
    [InlineData("Production", "https://identity.example/", false, true)]
    [InlineData("Development", "http://127.0.0.1:5000/", true, true)]
    [InlineData("Development", "http://remote.example/", true, false)]
    [InlineData("Development", "http://127.0.0.1:5000/", false, false)]
    [InlineData("Production", "https://identity.example/?untrusted=1", false, false)]
    public void 不允许通过开发开关放松生产HTTPS_配置序列化不包含证书或客户端密钥(string environment, string issuer, bool allowHttp, bool accepted)
    {
        using var rsa = RSA.Create(2048);
        using var cert = new CertificateRequest("CN=options-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var options = new IdentityServerOptions
        {
            Issuer = new Uri(issuer),
            AllowLoopbackHttp = allowHttp,
            SigningCertificates = [cert],
            EncryptionCertificates = [cert],
            Clients = [new() { Application = new OpenIddictApplicationDescriptor
            { ClientId = "test", ClientType = OpenIddictConstants.ClientTypes.Confidential, ClientSecret = secret, ConsentType = OpenIddictConstants.ConsentTypes.Implicit }, Resources = ["https://api.example"] }]
        };
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = environment });
        if (accepted) builder.Services.AddKunIdentityServer(options, builder.Environment);
        else Assert.Throws<ArgumentException>(() => builder.Services.AddKunIdentityServer(options, builder.Environment));
        var json = JsonSerializer.Serialize(options);
        Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(IdentityServerOptions.SigningCertificates), json, StringComparison.Ordinal);
        Assert.Equal("IdentityServerOptions(redacted)", options.ToString());
    }

    [Fact]
    public void 客户端的rsrc权限由Resources推导_宿主另写白名单外的资源权限被拒()
    {
        using var rsa = RSA.Create(2048);
        using var cert = new CertificateRequest("CN=options-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        IdentityServerOptions Options(params string[] permissions)
        {
            var application = new OpenIddictApplicationDescriptor
            { ClientId = "test", ClientType = OpenIddictConstants.ClientTypes.Confidential, ClientSecret = "secret", ConsentType = OpenIddictConstants.ConsentTypes.Implicit };
            application.Permissions.UnionWith(permissions);
            return new IdentityServerOptions
            {
                Issuer = new Uri("https://identity.example/"),
                SigningCertificates = [cert],
                EncryptionCertificates = [cert],
                Clients = [new() { Application = application, Resources = ["https://api.example", "https://files.example"] }]
            };
        }
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Production" });
        var accepted = Options(OpenIddictConstants.Permissions.Prefixes.Resource + "https://api.example");
        builder.Services.AddKunIdentityServer(accepted, builder.Environment);
        Assert.Equal(["rsrc:https://api.example", "rsrc:https://files.example"],
            accepted.Clients[0].Application.Permissions.Where(permission => permission.StartsWith("rsrc:", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.Throws<ArgumentException>(() => builder.Services.AddKunIdentityServer(Options(OpenIddictConstants.Permissions.Prefixes.Resource + "https://other.example"), builder.Environment));
    }

    // 协议库对标为 native 的应用不比回环回调的端口（PublicClientTests 实测），也把 localhost 当回环、机密客户端标了 native 照样放宽。
    // 所以启动时只许公开客户端标 native，它的回调只能是 127.0.0.1 或 [::1] 上的 http 地址；不标 native 的客户端不受这条限制，回调照旧逐字比对。
    [Theory]
    [InlineData("public", "native", "http://127.0.0.1/callback", true)]
    [InlineData("public", "native", "http://[::1]:8400/callback", true)]
    [InlineData("public", null, "http://localhost/callback", true)]
    [InlineData("confidential", "web", "https://app.example/callback", true)]
    [InlineData("confidential", "native", "http://127.0.0.1/callback", false)]
    [InlineData("public", "native", "http://localhost/callback", false)]
    [InlineData("public", "native", "http://localhost:8400/callback", false)]
    [InlineData("public", "native", "https://127.0.0.1/callback", false)]
    [InlineData("public", "native", "http://127.0.0.2/callback", false)]
    [InlineData("public", "native", "http://[::ffff:127.0.0.1]/callback", false)]
    [InlineData("public", "native", "https://app.example/callback", false)]
    [InlineData("public", "native", "com.example.desktop:/callback", false)]
    [InlineData("public", "native", "http://127.0.0.1/callback?from=desktop", false)]
    [InlineData("public", "native", "http://user@127.0.0.1/callback", false)]
    [InlineData("public", "Native", "http://127.0.0.1/callback", false)]
    [InlineData("public", "desktop", "http://127.0.0.1/callback", false)]
    public void 回环端口放宽只给标为native的公开客户端_回调只能是127001或1上的http地址(string clientType, string? applicationType, string redirect, bool accepted)
    {
        var application = Application(clientType, applicationType);
        application.RedirectUris.Add(new Uri(redirect));
        Check(application, accepted);
    }

    [Theory]
    [InlineData("http://127.0.0.1/signed-out", true)]
    [InlineData("https://app.example/signed-out", false)]
    [InlineData("http://localhost/signed-out", false)]
    public void native客户端的退出回跳同样只能是回环IP上的http地址(string postLogout, bool accepted)
    {
        var application = Application(OpenIddictConstants.ClientTypes.Public, OpenIddictConstants.ApplicationTypes.Native);
        application.RedirectUris.Add(new Uri("http://127.0.0.1/callback"));
        application.PostLogoutRedirectUris.Add(new Uri(postLogout));
        Check(application, accepted);
    }

    // 同意类型跟着客户端类型走（S1-IDP-045）：公开客户端的每一次授权请求都要人确认，只能登记为 explicit；机密客户端只能登记为 implicit。
    // 宿主没有办法把公开客户端登记成不用确认——登记成别的启动就失败；授权端点另按客户端类型判，不看这个登记。
    [Theory]
    [InlineData(OpenIddictConstants.ClientTypes.Public, OpenIddictConstants.ConsentTypes.Explicit, true)]
    [InlineData(OpenIddictConstants.ClientTypes.Public, OpenIddictConstants.ConsentTypes.Implicit, false)]
    [InlineData(OpenIddictConstants.ClientTypes.Public, OpenIddictConstants.ConsentTypes.External, false)]
    [InlineData(OpenIddictConstants.ClientTypes.Public, OpenIddictConstants.ConsentTypes.Systematic, false)]
    [InlineData(OpenIddictConstants.ClientTypes.Public, null, false)]
    [InlineData(OpenIddictConstants.ClientTypes.Confidential, OpenIddictConstants.ConsentTypes.Implicit, true)]
    [InlineData(OpenIddictConstants.ClientTypes.Confidential, OpenIddictConstants.ConsentTypes.Explicit, false)]
    [InlineData(OpenIddictConstants.ClientTypes.Confidential, null, false)]
    public void 公开客户端只能登记为显式同意_机密客户端只能登记为隐式同意(string clientType, string? consentType, bool accepted)
    {
        var application = Application(clientType, null);
        application.ConsentType = consentType;
        application.RedirectUris.Add(new Uri("https://app.example/callback"));
        Check(application, accepted);
    }

    [Theory]
    [InlineData("/login/consent", true)]
    [InlineData("/login/confirm-sign-in", true)]
    [InlineData("/login/consent?step=1", false)]
    [InlineData("/login/consent#top", false)]
    [InlineData("//evil.example/consent", false)]
    [InlineData("https://evil.example/consent", false)]
    [InlineData("login/consent", false)]
    [InlineData("", false)]
    public void 确认页路径必须是不带查询串与片段的同源相对路径(string path, bool accepted)
    {
        using var rsa = RSA.Create(2048);
        using var cert = new CertificateRequest("CN=options-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        var options = new IdentityServerOptions { Issuer = new Uri("https://identity.example/"), SigningCertificates = [cert], EncryptionCertificates = [cert], ConsentPath = path };
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Production" });
        if (accepted) builder.Services.AddKunIdentityServer(options, builder.Environment);
        else Assert.Throws<ArgumentException>(() => builder.Services.AddKunIdentityServer(options, builder.Environment));
    }

    private static OpenIddictApplicationDescriptor Application(string clientType, string? applicationType) => new()
    {
        ClientId = "desktop",
        ClientType = clientType,
        ApplicationType = applicationType,
        ClientSecret = clientType == OpenIddictConstants.ClientTypes.Confidential ? "secret" : null,
        ConsentType = clientType == OpenIddictConstants.ClientTypes.Public ? OpenIddictConstants.ConsentTypes.Explicit : OpenIddictConstants.ConsentTypes.Implicit
    };

    private static void Check(OpenIddictApplicationDescriptor application, bool accepted)
    {
        using var rsa = RSA.Create(2048);
        using var cert = new CertificateRequest("CN=options-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        var options = new IdentityServerOptions
        {
            Issuer = new Uri("https://identity.example/"),
            SigningCertificates = [cert],
            EncryptionCertificates = [cert],
            Clients = [new() { Application = application, Resources = ["https://api.example"] }]
        };
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Production" });
        if (accepted) builder.Services.AddKunIdentityServer(options, builder.Environment);
        else Assert.Throws<ArgumentException>(() => builder.Services.AddKunIdentityServer(options, builder.Environment));
    }
}
