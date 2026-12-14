> For AI agents: the complete documentation index is available at https://kun.zcclaw.cn/llms.txt, the full documentation bundle is available at https://kun.zcclaw.cn/llms-full.txt.

# 编写运行时组件

当一项能力需要由宿主决定何时启用、何时撤销时，可以把它实现成 `IKunPlugin`。这个例子将生成批次标签的服务注册到运行时，读出一次结果，然后主动卸载组件。

## 创建项目

```bash
dotnet new console -n InspectionComponents --framework net10.0
cd InspectionComponents
dotnet add package Kun.Runtime --version 2026.12.2
```

## 注册服务，再卸载组件

将 `Program.cs` 替换为以下代码。`PluginEntry` 标识本次挂载的条目，`PluginDefinition` 把条目与实现及其提供的服务键关联起来。示例直接在代码里组装这三个部分。

```csharp
using System.Text.Json;
using Kun.Runtime;
using Microsoft.Extensions.DependencyInjection;
using ServiceKey = Kun.Runtime.ServiceKey;

using var services = new ServiceCollection().BuildServiceProvider();
await using var loader = new PluginLoader(services);

var entry = new PluginEntry("batch-label", "batch-label", "1.0.0",
    ScopeKey.Global, 0, JsonSerializer.SerializeToElement(new { }));
var plugin = new PluginDefinition(entry, new BatchLabelPlugin(), [BatchLabelPlugin.Key]);
await loader.MountAsync([plugin]);

var context = loader.GetContext(entry.Id, entry.Scope);
var labels = context.Inject<BatchLabel>(BatchLabelPlugin.Key);
Console.WriteLine(labels.Format("B-17"));

await loader.UnmountAsync(entry.Id, entry.Scope);

public sealed class BatchLabel
{
    public string Format(string id) => $"质检批次 {id}";
}

public sealed class BatchLabelPlugin : IKunPlugin
{
    public static readonly ServiceKey Key = new("inspection.batch-label");
    public IReadOnlyList<ServiceKey> Inject => [];

    public ValueTask ApplyAsync(IPluginContext context, JsonElement config, CancellationToken ct)
    {
        context.Provide(Key, new BatchLabel());
        context.Effect(() => Console.WriteLine("批次标签组件已卸载"));
        return ValueTask.CompletedTask;
    }
}
```

```bash
dotnet run
```

```text
质检批次 B-17
批次标签组件已卸载
```

## 把示例换成业务组件

- **声明依赖。** `Inject` 列表放本组件需要的服务键。提供方在 `PluginDefinition.Provides` 声明键，在 `ApplyAsync` 调用 `Provide` 注册实例。需要配套的提供方和使用方时，可把它们作为同一批定义交给 `MountAsync`。
- **配对资源的获取与释放。** 通过 `Provide` 注册的服务会在卸载时撤销。组件自己打开的订阅、文件等资源，应在获取时通过 `Effect` 登记释放动作。多个动作按登记的逆序执行。
- **检查挂载结果。** 宿主可用 `loader.GetState(entry.Id, entry.Scope)` 查看状态。若为 `PluginState.Failed`，用 `loader.GetFailure(entry.Id, entry.Scope)` 检查组件启动时抛出的异常。只在组件就绪时使用它提供的服务。
