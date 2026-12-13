using System.Data.Common;

namespace Kun.Plugin.Sdk;

/// <summary>组件代码声明的功能项绑定，版本必须来自实际装载的修订。</summary>
public sealed record FeatureBinding(string PluginId, string Version, string FeatureId);

/// <summary>从已验证令牌或持久化授权流程恢复的主体。不能从业务参数构造。</summary>
public sealed record FeatureSubject(string Id, string? TenantId, string Kind, string? MembershipId = null);

/// <summary>稳定操作标识和资源。调用者仍须核实业务权限与资源归属。未绑定和未知绑定有不同语义。</summary>
public sealed record FeatureRequest(string Operation, FeatureBinding? Binding, FeatureSubject? Subject, string? ResourceId = null);

/// <summary>服务端核验结果。原因与适用修订仅供可信诊断，不得直接向匿名或普通用户返回。</summary>
public sealed record FeatureDecision(bool Allowed, string Reason, string Deployment, long? PlatformRevision, long? TenantRevision, string TraceId);

/// <summary>执行门禁。声明不授予权限，目录结果和灰度命中都不能替代本次检查。</summary>
public interface IFeatureGate
{
    /// <summary>按受信操作表取得唯一的普通接口绑定。能力登记必须使用代码绑定，不能用此方法掩盖登记错误。</summary>
    FeatureBinding? BindingFor(string operation);

    /// <summary>按当前主体、实际安装与权威修订核实，不缓存授权结果。</summary>
    ValueTask<FeatureDecision> CheckAsync(FeatureRequest request, CancellationToken cancellationToken = default);

    /// <summary>在最终发布事务内复核，并把和收窄互斥的锁保留到本次提交或回滚。</summary>
    ValueTask<FeatureDecision> CheckForCommitAsync(FeatureRequest request, DbTransaction transaction, CancellationToken cancellationToken = default);
}
