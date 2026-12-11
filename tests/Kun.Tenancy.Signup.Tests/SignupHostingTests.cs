using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kun.Tenancy.Signup.Tests;

// 在真实 Kestrel 上验证公开页托管扩展。
public sealed class SignupHostingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task 公开页同源托管_页面路由回入口且不缓存_带哈希资源长缓存_不存在的资源404_安全头齐全()
    {
        var root = Directory.CreateTempSubdirectory("kun-signup-pages-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "index.html"), "<!doctype html><title>signup</title>", Ct);
            Directory.CreateDirectory(Path.Combine(root.FullName, "assets"));
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "assets", "app-1a2b.js"), "export {};", Ct);
            Assert.Throws<ArgumentException>(() => WebApplication.CreateBuilder().Build().UseKunTenancySignupPages(Path.Combine(root.FullName, "missing")));
            var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
            await using var app = builder.Build();
            app.UseKunTenancySignupPages(root.FullName);
            app.MapGet("/other", () => "other");
            await app.StartAsync(Ct);
            using var client = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
            foreach (var page in new[] { "/signup", "/signup/", "/signup/status", "/signup/status/AP-20261103-0001" })
            {
                using var response = await client.GetAsync(page, Ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Contains("<title>signup</title>", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
                Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
                Headers(response);
            }
            using (var asset = await client.GetAsync("/signup/assets/app-1a2b.js", Ct))
            {
                Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
                Assert.Equal("public, max-age=31536000, immutable", asset.Headers.CacheControl!.ToString());
                Headers(asset);
            }
            using (var missing = await client.GetAsync("/signup/assets/missing.js", Ct))
            { Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode); Headers(missing); }
            using (var other = await client.GetAsync("/other", Ct)) Assert.Equal("other", await other.Content.ReadAsStringAsync(Ct));
            await app.StopAsync(Ct);
        }
        finally { root.Delete(true); }

        static void Headers(HttpResponseMessage response)
        {
            Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
            Assert.Equal("frame-ancestors 'none'", response.Headers.GetValues("Content-Security-Policy").Single());
        }
    }
}
