using Kun.Configuration;
using Kun.Configuration.Secrets;
using Kun.ModelGateway;

namespace Kun.Platform.Host;

internal sealed class ModelGatewayHostModule : IPlatformHostModule
{
    public PlatformComponent Component { get; } = new("qian.model-gateway", "Kun.ModelGateway.ModelGatewayComponent, Kun.ModelGateway", _ => new ModelGatewayComponent(), services =>
    {
        services.AddAppData<ModelCatalogDbContext>(ModelCatalogDbContext.Schema);
        services.Services.AddDataProtection();
        services.Services.AddHttpClient("kun-model-discovery", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(8);
            client.MaxResponseContentBufferSize = 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.Services.AddHttpClient("kun-provider-directory", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(90);
            client.MaxResponseContentBufferSize = 32 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = System.Net.DecompressionMethods.Brotli | System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate });
        services.Services.AddHttpClient("kun-model-probe", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(60);
            client.MaxResponseContentBufferSize = 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.Services.AddHttpClient("kun-gpuworks-management", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ActivityHeadersPropagator = null
        }).RedactLoggedHeaders(_ => true);
        services.Services.AddHttpClient("kun-model-chat", client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                ActivityHeadersPropagator = null
            });
    });

    public void Configure(PlatformHostComposition composition)
    {
        composition.AddOperations("/api/model-gateway", (routes, runtime) =>
        {
            if (runtime.Profile.Entries.Any(e => e.Id == "model-gateway")) routes.MapModelOperations(() => runtime.Global("model-gateway"));
        }).MapEndpoints((routes, runtime) =>
        {
            if (runtime.Profile.Entries.Any(e => e.Id == "model-gateway")) routes.MapAvailableModels(() => runtime.Global("model-gateway"));
        });
        composition.AddSecretPolicy(Component.Plugin, (configuration, bindings) =>
        {
            var keys = configuration.GetSection("ModelGateway:SecretKeys").GetChildren()
                .Select(item => item.Value ?? throw new InvalidOperationException("模型凭据绑定缺少名称。")).ToArray();
            bindings.AddRange(keys.Select(key => new SecretBinding("secretRef://platform/models/" + key, new KubernetesSecretLocation("qian", "model-upstreams", key))));
            return new SecretAccessPolicy("qian.model-gateway", [new("models/*", "platform")], keys.Select(key => new SecretGrant("models/" + key, "platform")).ToArray());
        });
    }
}
