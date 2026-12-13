using System.Text.Json;
using Kun.Errors;
using Kun.Plugin.Sdk;
using Kun.Runtime;

namespace Kun.Configuration.Secrets;

/// <summary>独立的保险箱组件。只给受信宿主安装目录句柄，不把写入端口或密钥登记到插件容器。</summary>
[KunPlugin("kun.vault")]
[KunConfigSchema("""{"$schema":"https://json-schema.org/draft/2020-12/schema","type":"object","additionalProperties":false}""")]
public sealed class VaultComponent(
    Func<CancellationToken, ValueTask<VaultDirectory>> open,
    Func<VaultDirectory, IDisposable> attach) : IKunPlugin
{
    /// <inheritdoc />
    public IReadOnlyList<ServiceKey> Inject => [ConfigDefinition.Key];

    /// <inheritdoc />
    public async ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (ctx.Scope != ScopeKey.Global || ctx.Entry.Plugin != "kun.vault" || config.ValueKind != JsonValueKind.Object || config.EnumerateObject().Any())
            throw new ErrorException(new Error(PlatformErrors.InputInvalid));
        if (ctx.Inject<IConfigService>(ConfigDefinition.Key).Secrets is null) throw new ErrorException(new Error(SecretErrors.Unavailable));
        var directory = await open(ct).ConfigureAwait(false);
        // 通过真实受限连接验证目录可用，未完成迁移或行级守卫缺失不发布服务。
        _ = await directory.ListAsync(ct).ConfigureAwait(false);
        ctx.Effect(attach(directory));
    }
}
