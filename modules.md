> For AI agents: the complete documentation index is available at https://kun.zcclaw.cn/llms.txt, the full documentation bundle is available at https://kun.zcclaw.cn/llms-full.txt.

# 选择模块与包

从你准备修改的那一层选包。业务函数要返回可判断的错误，就引用 `Kun.Core`。HTTP 入口要把错误写成响应，就在 Web 宿主引用 `Kun.Errors.AspNetCore`。NuGet 会还原这些包声明的依赖。

## 常用内核包

稳定版的下列包可以直接从 nuget.org 安装。

| 你正在做的事        | 直接使用的包                      | 使用时机                                                                                                |
| ------------- | --------------------------- | --------------------------------------------------------------------------------------------------- |
| 给业务操作返回成功值或错误 | `Kun.Core`                  | 用 `Result<T>` 表达一次操作的结果。见[第一次使用 Kun](https://kun.zcclaw.cn/getting-started.md)                      |
| 为应用定义错误码      | `Kun.Errors`                | 用 `ErrorCode.Business` 定义业务错误，在宿主的错误码目录登记                                                           |
| 输出一致的 HTTP 错误 | `Kun.Errors.AspNetCore`     | 在 Web 宿主注册目录和中间件，用 `KunResults.Error` 返回错误。见[接入 ASP.NET Core](https://kun.zcclaw.cn/aspnet-core.md) |
| 把命令或查询交给处理程序  | `Kun.Mediator`              | 显式注册处理程序，通过 `ISender` 调用。见[请求处理程序](https://kun.zcclaw.cn/requests.md)                               |
| 在执行请求前校验输入    | `Kun.Validation`            | 为请求实现验证器，在 Mediator 管道中登记校验行为                                                                       |
| 挂载和卸载一组能力     | `Kun.Runtime`               | 用插件上下文注册服务、声明依赖和登记释放动作。见[运行时组件](https://kun.zcclaw.cn/components.md)                                |
| 在应用中描述权限要求    | `Kun.Authorization`         | 用 `IPermissionChecker` 作为权限判定接口，由宿主接入判定实现                                                           |
| 映射业务实体并提交更新   | `Kun.EntityFrameworkCore`   | 与 EF Core 配合使用，按实际数据库选用对应的提供程序                                                                      |
| 定义跨服务事件       | `Kun.EventBus.Abstractions` | 共享事件契约。生产者和消费者再分别装配事件写入、转发和接收                                                                       |
| 验证业务结果或领域事件   | `Kun.Testing`               | 在测试项目中添加断言，验证成功结果、错误码或聚合产生的事件                                                                       |

## 接入平台能力

平台包适用于需要身份、角色权限、业务数据或文件管理的项目。先决定谁提供能力，再把调用方依赖的接口和宿主需要加载的实现放在相应项目中。

| 目标                    | 可以从这些包开始                                                                                |
| --------------------- | --------------------------------------------------------------------------------------- |
| 让应用作为 OIDC 客户端登录      | `Kun.Identity.Client` 提供依赖方接入能力，配合应用已经登记的客户端和回调地址                                       |
| 给 ASP.NET Core 端点绑定权限 | `Kun.Authorization.AspNetCore` 提供执行点，`Kun.Authorization.Rbac` 提供基于角色的权限判定实现。认证和权限授权分别配置 |
| 接入业务数据与文件             | `Kun.Data.Abstractions`、`Kun.Files.Abstractions` 定义相应契约，具体提供者由应用宿主装配                    |

平台包发布在 CavaiLAB 的 GitHub Packages。对应版本的发布附件中，`release-packages.json` 列出包名和档位，`NuGet.config` 给出准确的包源映射。将所需映射合并到项目的 NuGet 配置，在本机的凭据管理工具或 CI 的机密中配置 GitHub Packages 的读取凭据，然后还原项目。发行附件见 [Kun 2026.12.2](https://github.com/CavaiLAB/kun/releases/tag/v2026.12.2 "当前验证版本")。

## 升级一个项目

1. 对照目标版本的发布说明和包清单，更新项目直接引用的 Kun 包到同一版本。使用中央包管理时，在 `Directory.Packages.props` 更新。
2. 在解决方案或项目目录运行 `dotnet restore` 和 `dotnet build`。需要查看传递依赖时运行 `dotnet list package --include-transitive`。
3. 运行应用的测试，验证调用方依赖的返回值、错误码和 HTTP 状态。若客户端按完整的 `type` URI 匹配错误，升级到 `2026.12.2` 时更新匹配值。新旧服务并行期间可按 `code` 匹配。使用外部存储或身份服务的项目，再验证涉及这些依赖的集成测试。
