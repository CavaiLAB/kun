> For AI agents: the complete documentation index is available at https://kun.zcclaw.cn/llms.txt, the full documentation bundle is available at https://kun.zcclaw.cn/llms-full.txt.

# 编写请求处理程序

同一个批次查询可以来自 HTTP 端点，也可以来自后台任务。把输入、返回值和处理逻辑封装成一个请求处理程序，两处调用方就可以共用同一实现。下面用控制台作为调用方，查询一份内存里的示例数据。

## 安装调度器和依赖注入容器

```bash
dotnet new console -n InspectionQueries --framework net10.0
cd InspectionQueries
dotnet add package Kun.Mediator --version 2026.12.2
dotnet add package Microsoft.Extensions.DependencyInjection --version 10.0.12
```

单独的控制台项目需要能构建服务容器的实现。ASP.NET Core 项目可以直接使用宿主的 `builder.Services`。

## 定义查询并注册处理程序

将 `Program.cs` 替换为下面的代码。`IQuery<T>` 声明返回类型，`IRequestHandler<TRequest, TResponse>` 实现查询。`AddRequestHandler` 在启动时将请求类型和处理程序关联起来。

```csharp
using Kun.Core.Cqrs;
using Kun.Mediator;
using Kun.Mediator.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddKunMediator(mediator =>
    mediator.AddRequestHandler<FindBatch, BatchSummary?, FindBatchHandler>());

await using var provider = services.BuildServiceProvider();
var sender = provider.GetRequiredService<ISender>();
var batch = await sender.Send(new FindBatch("B-17"));
Console.WriteLine(batch is null ? "未找到批次" : $"{batch.Id} 已检 {batch.Inspected} 件");

public sealed record FindBatch(string Id) : IQuery<BatchSummary?>;
public sealed record BatchSummary(string Id, int Inspected);

public sealed class FindBatchHandler : IRequestHandler<FindBatch, BatchSummary?>
{
    public ValueTask<BatchSummary?> Handle(FindBatch query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        BatchSummary? summary = query.Id == "B-17" ? new(query.Id, 50) : null;
        return ValueTask.FromResult(summary);
    }
}
```

```bash
dotnet run
```

```text
B-17 已检 50 件
```

把调用方的编号改成 `B-99`，再次运行会得到 `未找到批次`。

## 放回应用

- 将 `services.AddKunMediator(...)` 放到现有宿主的服务注册位置，在端点或后台服务里注入 `ISender`。Web 项目交给宿主构建容器。
- 将存储接口通过构造函数传给处理程序，在 `Handle` 里把 `cancellationToken` 传给异步读写。这样调用者取消请求时，数据库或其他依赖也有机会及时结束工作。
- 只读操作可以使用 `IQuery<T>`，改变业务状态的操作使用 `ICommand<T>`。注册时，处理程序的返回类型要与请求声明一致。需要区分多种业务失败时，可把返回类型改为 [`Result<T>`](https://kun.zcclaw.cn/getting-started.md)。
