using Kun.Runtime;

namespace Kun.ModelGateway;

/// <summary>已向租户开放的逻辑模型。</summary>
public sealed record PublishedModel(string Name, string Label, string Kind, int Capacity);

/// <summary>逻辑模型实际使用的上游与远端模型名。</summary>
public sealed record ModelRoute(string UpstreamId, string RemoteName);

/// <summary>部署批准的上游绑定。CredentialRef 是凭据引用，秘密由 Provider 在转发时解析。</summary>
public sealed record ModelUpstreamBinding(string Provider, string BaseUrl, string? CredentialRef);

/// <summary>当前租户可选择的模型目录。</summary>
public interface IModelCatalog
{
    /// <summary>返回已启用、已批准且向指定租户开放的模型。租户必须与当前请求上下文相同。</summary>
    Task<IReadOnlyList<PublishedModel>> VisibleAsync(Guid tenant, CancellationToken ct = default);
}

/// <summary>将当前租户可用的聊天模型映射到已批准的上游。</summary>
public interface IModelRouter
{
    /// <summary>按逻辑名查找路由。未开放或不可用的模型沿用目录的缺失错误。</summary>
    Task<ModelRoute> ChatRouteAsync(Guid tenant, string name, CancellationToken ct = default);
}

/// <summary>供可信宿主读取已评审的上游地址与凭据引用。</summary>
public interface IModelCredentialBindings
{
    /// <summary>取得部署已批准的绑定。未知上游沿用目录的缺失错误。</summary>
    ModelUpstreamBinding GetApprovedBinding(string upstreamId);
}

/// <summary>模型服务的组件键及只读端口。</summary>
public static class ModelGatewayDefinition
{
    /// <summary>既有模型目录服务键。</summary>
    public static readonly ServiceKey Key = new("ModelCatalog");
    /// <summary>取得租户模型目录。</summary>
    public static IModelCatalog ModelCatalog(this IPluginContext context) => context.Inject<IModelCatalog>(Key);
    /// <summary>取得聊天路由解析器。</summary>
    public static IModelRouter ModelRouter(this IPluginContext context) => context.Inject<IModelRouter>(Key);
    /// <summary>取得可信宿主批准的绑定。</summary>
    public static IModelCredentialBindings ModelCredentialBindings(this IPluginContext context) => context.Inject<IModelCredentialBindings>(Key);
}
