> For AI agents: the complete documentation index is available at https://kun.zcclaw.cn/llms.txt, the full documentation bundle is available at https://kun.zcclaw.cn/llms-full.txt.

# 排查常见问题

## 还原时提示找不到包

先看错误里缺少的**包名和版本**，然后在项目目录运行 `dotnet nuget list source`。基础示例中的 Kun 包使用正式版 [Kun 2026.12.2](https://github.com/CavaiLAB/kun/releases/tag/v2026.12.2 "当前验证版本")，可以在 nuget.org 的版本列表中找到。项目已有 `NuGet.config` 时，还要检查 `packageSourceMapping` 是否允许该包从目标源还原。平台包的名称和映射见[选择模块与包](https://kun.zcclaw.cn/modules.md)。

## 读取结果时出现 InvalidOperationException

`Result<T>` 成功时可读取 `Value`，失败时可读取 `Error`。在调试器里检查 `IsSuccess` 或 `IsFailure`，确认访问的是对应分支。业务函数应明确调用 `Ok` 或 `Fail` 创建结果，避免从 `default(Result<T>)` 读取错误信息。[成功和失败的完整示例](https://kun.zcclaw.cn/getting-started.md)

## 发送查询时提示没有处理程序

找到传给 `ISender.Send` 的请求类型，检查宿主启动时有没有为它调用 `AddRequestHandler`。请求泛型参数、处理程序声明的返回类型和注册时填写的返回类型需要一致。若处理程序还依赖自己的存储接口，也要把其实现注册到同一宿主的服务容器。[查询的注册与调用](https://kun.zcclaw.cn/requests.md)

## HTTP 客户端收到空的错误响应

先用 `curl -i` 看 HTTP 状态码和 `Content-Type`。如果是应用返回的错误，核对 `AddKunErrors()` 是否在构建宿主前执行，以及 `UseKunErrors()` 是否位于产生响应的中间件之前。业务端点可以显式返回 `KunResults.Error(error)`。收到 `application/problem+json` 后，以 `code` 判断错误类型，用 `trace_id` 关联服务端的日志。[Web 接入示例](https://kun.zcclaw.cn/aspnet-core.md)

## 组件装载失败或等不到服务

先比较提供方声明的键、`Provide` 注册的键和使用方 `Inject` 需要的键，并确认这些组件在同一个可见作用域工作。缺少依赖或依赖成环时，先修正整批定义。某个组件在执行 `ApplyAsync` 时失败，则查看该条目的 `GetFailure`。卸载再启用组件时应重新读取服务，避免使用上一次挂载留下的对象引用。[装配和释放示例](https://kun.zcclaw.cn/components.md)
