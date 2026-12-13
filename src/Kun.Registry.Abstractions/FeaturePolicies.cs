using System.Data.Common;
using Kun.Identity.Abstractions;

namespace Kun.Registry;

/// <summary>部署清单中的功能项，Meaning 是禁止跨版本改变的业务含义标识。</summary>
public sealed record FeatureRule(string PluginId, string Version, string FeatureId, string Meaning, bool Required,
    bool Default, bool Platform, bool Tenant, bool Delivered, bool Preinstalled, string Provider, string ProviderVersion);

/// <summary>已核对的部署只读视图。未交付的功能项可以有声明，但不能据此开放。</summary>
public interface IFeatureDelivery
{
    /// <summary>不可热改的部署修订。</summary>
    string Deployment { get; }
    /// <summary>已声明功能项的组件不得用未交付的目标版本绕过审批。空表仅用于明确移除。</summary>
    bool Contains(string pluginId, string? version = null);
    /// <summary>按组件与精确版本检索，保留未批准的声明以供升级差异核对。</summary>
    IReadOnlyList<FeatureRule> Rules(string pluginId, string version);
}

/// <summary>管理操作的精确目标；没有租户、身份和产品选择参数。</summary>
public sealed record FeatureKey(string PluginId, string Version, string FeatureId);

/// <summary>原始覆盖值，清除覆盖仍推进修订，拒绝旧请求重放。</summary>
public sealed record FeatureSetting(long Revision, bool? Enabled);

/// <summary>一次正式提交的回执。没有实际变化不生成新修订。状态不能作为执行许可。</summary>
public sealed record FeaturePublication(FeatureSetting Setting, bool Changed, string State, string? Diagnostic);

/// <summary>平台、租户分别鉴权的管理端口。永远不接受用户指定的 TenantId 或写入层级。</summary>
public interface IFeaturePolicies
{
    /// <summary>核对平台管理身份后读取平台限制。</summary>
    ValueTask<FeatureSetting> ReadPlatformAsync(FeatureKey key, ICurrentUser user, CancellationToken cancellationToken = default);
    /// <summary>核对本租户权限后读取租户选择。</summary>
    ValueTask<FeatureSetting> ReadTenantAsync(FeatureKey key, ICurrentUser user, CancellationToken cancellationToken = default);
    /// <summary>平台限制发布，空值为清除覆盖。</summary>
    ValueTask<FeaturePublication> PublishPlatformAsync(FeatureKey key, FeatureSetting change, ICurrentUser user, CancellationToken cancellationToken = default);
    /// <summary>本租户选择发布，空值为清除覆盖。</summary>
    ValueTask<FeaturePublication> PublishTenantAsync(FeatureKey key, FeatureSetting change, ICurrentUser user, CancellationToken cancellationToken = default);
}

/// <summary>供生命周期在最终 Purge 事务内清除目标组件的租户选择。</summary>
public interface IFeaturePolicyPurge
{
    /// <summary>仅清除当前真实租户、指定组件的选择。不能触及平台表。</summary>
    ValueTask PurgeAsync(string tenantId, string pluginId, DbTransaction transaction, CancellationToken cancellationToken = default);
}
