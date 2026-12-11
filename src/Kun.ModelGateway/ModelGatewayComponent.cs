using System.Text.Json;
using Kun.Configuration;
using Kun.EntityFrameworkCore;
using Kun.Plugin.Sdk;
using Kun.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.ModelGateway;

/// <summary>平台模型管理组件；批准出口只来自受信任的部署配置。</summary>
[KunPlugin("qian.model-gateway")]
[KunConfigSchema(ConfigSchema)]
[DelegatePlugin(typeof(ModelGatewayImplementation))]
[Provides(typeof(ModelGatewayComponent), nameof(CatalogKey))]
public sealed class ModelGatewayComponent : IKunPlugin
{
    internal const string ConfigSchema = """
    {"$schema":"https://json-schema.org/draft/2020-12/schema","type":"object","additionalProperties":false,"properties":{"approvedUpstreams":{"type":"array","maxItems":256,"items":{"type":"object","additionalProperties":false,"required":["id","provider","baseUrl"],"properties":{"id":{"type":"string"},"provider":{"enum":["openai-compatible","gpustack","gpuworks"]},"baseUrl":{"type":"string"},"credentialRef":{"type":"string","x-qian-sensitive":true},"managementBaseUrl":{"type":"string"},"managementCredentialRef":{"type":"string","x-qian-sensitive":true}}}}}}
    """;
    /// <summary>当前挂载的模型目录。</summary>
    public static readonly ServiceKey CatalogKey = ModelGatewayDefinition.Key;
    /// <inheritdoc />
    public IReadOnlyList<ServiceKey> Inject => [DataDefinition.Key, ConfigDefinition.Key];
    /// <inheritdoc />
    public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct)
        => new ModelGatewayImplementation().ApplyAsync(ctx, config, ct);
}

internal sealed class ModelGatewayImplementation : IKunPlugin
{
    public IReadOnlyList<ServiceKey> Inject => [DataDefinition.Key, ConfigDefinition.Key];
    public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ct.ThrowIfCancellationRequested();
        if (ctx.Scope != ScopeKey.Global) throw CatalogRules.Invalid("scope");
        var approved = new Dictionary<string, ModelUpstreamBinding>(StringComparer.Ordinal);
        var management = new Dictionary<string, ModelUpstreamBinding>(StringComparer.Ordinal);
        if (config.TryGetProperty("approvedUpstreams", out var list))
            foreach (var item in list.EnumerateArray())
            {
                var id = CatalogRules.Id(item.GetProperty("id").GetString());
                var binding = CatalogRules.Binding(item.GetProperty("provider").GetString(), item.GetProperty("baseUrl").GetString(),
                    item.TryGetProperty("credentialRef", out var secret) ? secret.GetString() : null);
                approved.Add(id, binding);
                var managementUrl = item.TryGetProperty("managementBaseUrl", out var url) ? url.GetString() : null;
                var managementKey = item.TryGetProperty("managementCredentialRef", out var key) ? key.GetString() : null;
                if (managementUrl is not null || managementKey is not null)
                {
                    if (binding.Provider != "gpuworks" || binding.CredentialRef is null || managementKey is null ||
                        managementKey == binding.CredentialRef) throw CatalogRules.Invalid("managementCredentialRef");
                    var endpoint = CatalogRules.Binding("gpuworks", managementUrl, managementKey);
                    management.Add(id, endpoint);
                }
            }
        var clients = ctx.Services.GetRequiredService<IHttpClientFactory>();
        var dataService = ctx.Data();
        var directory = new ProviderDirectory(clients, dataService);
        ctx.Effect(directory.Dispose);
        ctx.Provide(ModelGatewayComponent.CatalogKey, new ModelCatalog(ctx, dataService, approved, clients, directory, management));
        return ValueTask.CompletedTask;
    }
}
