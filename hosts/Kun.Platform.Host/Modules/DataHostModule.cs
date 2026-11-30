using Kun.Data;

namespace Kun.Platform.Host;

internal sealed class DataHostModule : IPlatformHostModule
{
    public PlatformComponent Component { get; } = new("qian.data", "Kun.Data.DataPlugin, Kun.Data", _ => new DataPlugin(), services =>
    {
        // 平台宿主按登录分别绑定上下文（应用登录、平台授权登录、平台审计登录）：data 条目不能再用 connection 把它们收窄到一个引用。
        if (services.ConfigString("connection") is not null)
            throw new InvalidOperationException("platform 宿主按登录分别绑定数据上下文，data 条目不能指定 connection；用宿主 overlay 的 data 配置。");
    });
}
