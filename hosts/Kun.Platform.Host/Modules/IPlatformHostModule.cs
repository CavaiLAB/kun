namespace Kun.Platform.Host;

/// <summary>平台宿主模块。目录项负责启用时的服务，Configure 收集事件、处理器、凭据策略及端点。</summary>
public interface IPlatformHostModule
{
    /// <summary>组件入口、挂载工厂与服务登记。</summary>
    PlatformComponent Component { get; }
    /// <summary>在 profile 合成前登记宿主扩展。</summary>
    void Configure(PlatformHostComposition composition) { }
}
