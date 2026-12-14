namespace Kun.Configuration.Secrets;

/// <summary>公开引用到 Kubernetes 挂载文件的可信绑定。</summary>
public sealed record SecretBinding(string Reference, KubernetesSecretLocation Location, string? TenantId = null);

/// <summary>调用方的声明与审批策略，两者都必须允许访问。</summary>
public sealed record SecretAccessPolicy(string Id, IReadOnlyList<SecretGrant> Declared, IReadOnlyList<SecretGrant> Approved);

/// <summary>只来自可信宿主引导，不从请求或模型输入建立授权。</summary>
public sealed class SecretResolverOptions
{
    /// <summary>只读 Secret 投射根目录。</summary>
    public required string MountRoot { get; init; }
    /// <summary>公开引用绑定；tenant 绑定必须使用完整 tenant/id/path 形式及同一个 TenantId。</summary>
    public IReadOnlyList<SecretBinding> Bindings { get; init; } = [];
    /// <summary>插件或独立宿主的已审批策略。</summary>
    public IReadOnlyList<SecretAccessPolicy> Policies { get; init; } = [];
    /// <summary>只有开发宿主显式开启才可访问 dev 引用。</summary>
    public bool AllowDevelopmentReferences { get; init; }
    /// <summary>
    /// 可选的可写密钥库。没有挂载绑定的引用改到这里取，权限检查（声明与审批取交集、租户、开发引用开关）与审计照旧；
    /// 挂载集合与可写库和离线登记一致，挂载引用拒绝写库。不配时没有绑定的引用一律拒绝。
    /// </summary>
    public EncryptedSecretStore? Store { get; init; }
    /// <summary>当前已挂载的受信保险箱。仅从宿主闭包取得，未装配时保险箱路径一律拒绝。</summary>
    public Func<VaultDirectory?>? Vault { get; init; }
    /// <summary>仅供独立宿主私有工厂启用。对插件可见的工厂不能允许 ForHost 代选调用身份。</summary>
    public bool PrivateVaultHost { get; init; }
}
