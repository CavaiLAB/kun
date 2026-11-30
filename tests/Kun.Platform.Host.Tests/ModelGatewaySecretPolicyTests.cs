using Kun.Configuration.Secrets;
using Kun.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Platform.Host.Tests;

public sealed class ModelGatewaySecretPolicyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 模型密钥绑定只随启用的组件加入宿主(bool enabled)
    {
        var directory = Directory.CreateTempSubdirectory("kun-model-policy-");
        try
        {
            var patch = Path.Combine(directory.FullName, "environment.yml");
            await File.WriteAllTextAsync(patch, enabled ? """[{"id":"model-gateway","disabled":false}]""" : """[{"id":"model-gateway","disabled":true}]""", TestContext.Current.CancellationToken);
            var settings = new Dictionary<string, string?>
            {
                ["Root"] = PlatformTestFixture.RepositoryRoot(),
                ["Secrets:MountRoot"] = directory.FullName,
                ["S2S:Issuer"] = PlatformHttp.Issuer,
                ["S2S:JwksUri"] = "https://localhost/.well-known/jwks.json",
                [enabled ? "ModelGateway:SecretKeys:0" : "ModelGateway:SecretKeys:0:unexpected"] = "example"
            };
            var observed = new List<SecretBinding>();
            await using var app = PlatformHost.Build(["--patch", patch], composition =>
                composition.AddSecretPolicy((_, bindings) =>
                {
                    observed.AddRange(bindings);
                    // 禁用场景若仍登记了模型策略，解析器会拒绝重复组件 ID。
                    return new SecretAccessPolicy(enabled ? "test.observer" : "qian.model-gateway", [], []);
                }), builder => builder.Configuration.AddInMemoryCollection(settings));
            Assert.NotNull(app.Services.GetRequiredService<Kun.Configuration.ISecretResolverFactory>());
            Assert.Equal(enabled, observed.Any(binding => binding.Reference == "secretRef://platform/models/example"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task 生命周期信任根密钥随启用组件登记且未装配组件的策略不触发()
    {
        var directory = Directory.CreateTempSubdirectory("kun-lifecycle-policy-");
        try
        {
            var settings = new Dictionary<string, string?>
            {
                ["Root"] = PlatformTestFixture.RepositoryRoot(),
                ["Secrets:MountRoot"] = directory.FullName,
                ["S2S:Issuer"] = PlatformHttp.Issuer,
                ["S2S:JwksUri"] = "https://localhost/.well-known/jwks.json"
            };
            var observed = new List<SecretBinding>();
            var inactiveCalled = false;
            await using var app = PlatformHost.Build([], composition => composition
                .AddSecretPolicy("qian.inactive.example", (_, _) =>
                {
                    inactiveCalled = true;
                    return new SecretAccessPolicy("qian.inactive.example", [], []);
                })
                .AddSecretPolicy((_, bindings) =>
                {
                    observed.AddRange(bindings);
                    return new SecretAccessPolicy("test.observer", [], []);
                }), builder => builder.Configuration.AddInMemoryCollection(settings));
            Assert.NotNull(app.Services.GetRequiredService<Kun.Configuration.ISecretResolverFactory>());
            Assert.False(inactiveCalled);
            Assert.Contains(observed, binding => binding.Reference == "secretRef://platform/trust/platform");
        }
        finally { directory.Delete(recursive: true); }
    }
}
