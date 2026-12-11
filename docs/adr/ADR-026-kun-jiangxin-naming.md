# ADR-026 统一 Kun 框架与匠心部署标识

**状态** 已接受，2026-12-11。[决策任务](../../pm/tasks/S1-DEC-057.md)

产品负责人于 2026-12-11 13:06 检查现网并裁定。

> 现在怎么还有  qian- 开头的，检查一下，统一修改
> 全部处理掉

这项裁定覆盖仓库与发布设施、开发与生产运行配置、已落库的框架标识三层。框架用 `kun`，匠心发布设施与运行资源用 `jiangxin`。旧的保留约定由本文修订。

## 命名

| 范围 | 生效名称 |
| --- | --- |
| 框架运行时 | `.kun-plugin/plugin.json`、`kun.profile.yml`、`kun.patch.yml`、组件及权限 `kun.*`、PostgreSQL 插件 schema `plugin_kun_*` |
| 框架交付 | `packages/kun-cli` 提供 `kun`，`packages/kun-surfaces` 提供声明式表面 SDK，工作流使用 `kun-*`，必需检查仍叫 `CI 汇总` |
| 框架设施 | 命名空间 `kun-tools`，组件 `kun-docs-site` 与 `kun-pm-board` |
| 匠心部署 | OIDC 客户端 `jiangxin-gateway`，网关路由簇 `jiangxin-platform` 和 `jiangxin-operations`，Harbor 项目 `jiangxin` |
| 匠心环境 | 部署仓 `2-jiangxin/`、`env-ds/jiangxin-prod-qd/`、`env-ds/jiangxin-prod/`、`env-ds/jiangxin-staging/`，正式命名空间 `jiangxin-prod`，工作负载与挂载路径使用 `jiangxin` |

按决策 S1-DEC-050 冻结的旧外壳及身份、租户、开通前端包在本次移除。当前匠心前端继续承担登录页与管理端。历史 ADR 正文、CHANGELOG 已发布条目和认证产物的归档包拦截断言保留。历史 ADR 在文首注明本次修订。迁移程序读取旧 schema 和标识，验收按新运行态判定。

## 接管与切换

1. Kun 用事务接管旧 schema，沿用数据、对象标识、授权关系和迁移历史。同步替换可写运行数据中的系统修订标识、有效权限和 OIDC 客户端标识。涉及密文的升级用已有密钥环解密后以新名称重新保护。用升级前后的账号、授权结果与已知绑定验证接管。
2. 匠心对齐权限点、CLI 与产品环境配置。部署仓接续代码合入，更新镜像、工作负载、精确网络出口和发布验证。各仓以独立工作树开 PR，适用 CI 通过后合入主干。
3. Spark 2 先核对数据库、配置和密钥环归档，再迁移与重建。验收现有 `ops` 登录、新客户端 ID、就绪、真实 GPUWorks 推理和用量对账。
4. K3s 从正式数据与密钥环备份恢复到新命名空间。切换使用最终一致性副本，先验证数据和真实请求再收走旧入口及活动资源。离线节点与绑定卷继续保留，记录恢复后的核查事项。现有 GPUWorks 推理实例与 CosyVoice 继续提供服务。

实施与验收分别见 [框架命名](../../pm/tasks/S1-KUN-040.md)、[数据接管](../../pm/tasks/S1-DATA-010.md) 和 [环境切换](../../pm/tasks/S1-DEP-014.md)。

## 平台 0.x 的包

以下对照覆盖 GitHub Packages 上已发布的 54 个包。这些包从 0.3.0 起停更，已发布的所有版本均保留，固定版本的项目可以继续还原。一行有多个目标时，可按使用的功能选取。

| 已发布包 | 合并版包 | 引用说明 |
|---|---|---|
| `Qian.Audit` | `Kun.Audit.EntityFrameworkCore` | EF 与命令审计。 |
| `Qian.Audit.Abstractions` | `Kun.Audit.Abstractions` | 更新包引用与对应的命名空间。 |
| `Qian.Audit.Native` | `Kun.Audit.Postgres` | 原生 PostgreSQL 审计。 |
| `Qian.Authz` | `Kun.Authorization.Rbac` | RBAC 权限计算。 |
| `Qian.Authz.Abstractions` | `Kun.Authorization.Rbac.Abstractions`、`Kun.Authorization` | RBAC 契约与内核授权端口按使用方引用。 |
| `Qian.Authz.AspNetCore` | `Kun.Authorization.AspNetCore` | HTTP 与 gRPC 的授权入口。 |
| `Qian.Capabilities` | `Kun.Capabilities` | 更新包引用与对应的命名空间。 |
| `Qian.Capabilities.Abstractions` | `Kun.Capabilities.Abstractions` | 更新包引用与对应的命名空间。 |
| `Qian.Capabilities.AspNetCore` | `Kun.Capabilities.AspNetCore` | 更新包引用与对应的命名空间。 |
| `Qian.Config.Abstractions` | `Kun.Configuration.Abstractions` | 配置契约进入内核档。 |
| `Qian.Config.Apollo` | `Kun.Configuration.Apollo`、`Kun.Configuration.Platform` | 前者接 Apollo 配置源，后者提供组件登记、开关与平台配置管理。 |
| `Qian.Config.AspNetCore` | `Kun.Configuration.AspNetCore` | 平台配置端点。 |
| `Qian.Config.Secrets` | `Kun.Configuration.Secrets` | 密钥解析提供者。 |
| `Qian.Data` | `Kun.Data`、`Kun.EntityFrameworkCore.PostgreSQL` | 平台装配使用前者，自定义 EF 宿主按需引入 PostgreSQL 租户迁移生成器。 |
| `Qian.Data.Abstractions` | `Kun.Data.Abstractions`、`Kun.EntityFrameworkCore` | 数据服务契约在前者，严格上下文与 EF 数据会话契约在后者。 |
| `Qian.Data.AspNetCore` | `Kun.Data.AspNetCore` | 更新包引用与对应的命名空间。 |
| `Qian.Data.Dialect.Pg` | `Kun.Data.Dialect.Pg` | 更新包引用与对应的命名空间。 |
| `Qian.Data.Native.Abstractions` | `Kun.Data.Native.Abstractions` | 更新包引用与对应的命名空间。 |
| `Qian.Data.Native.Postgres` | `Kun.Data.Native.Postgres` | 更新包引用与对应的命名空间。 |
| `Qian.Docs` | `Kun.Docs` | 更新包引用与对应的命名空间。 |
| `Qian.Docs.Abstractions` | `Kun.Docs.Abstractions` | 更新包引用与对应的命名空间。 |
| `Qian.Events` | `Kun.EventBus`、`Kun.EventBus.EntityFrameworkCore`、`Kun.EventBus.RabbitMQ` | 按写入信封、投递 Outbox、接入消息代理三项职责选包。 |
| `Qian.Events.Abstractions` | `Kun.EventBus.Abstractions` | 事件信封、来源作用域及拓扑契约。 |
| `Qian.Files` | `Kun.Files`、`Kun.Storage.Local` | 文件宿主引用本地后端并调用 `AddKunLocalStorageMounts()`。已有的 `AddKunLocalFileStorage(...)` 登记也提供挂载工厂。 |
| `Qian.Files.Abstractions` | `Kun.Files.Abstractions`、`Kun.Storage.Abstractions` | 文件领域契约与底层存储端口分别引用。 |
| `Qian.Files.AspNetCore` | `Kun.Files.AspNetCore` | 更新包引用与对应的命名空间。 |
| `Qian.Gateway` | `Kun.Gateway`、`Kun.Gateway.Shell`、`Kun.RateLimit` | 代理与网络配置、平台外壳、限流实现分别引用。 |
| `Qian.Gateway.Abstractions` | `Kun.Gateway.Abstractions` | 更新包引用与对应的命名空间。 |
| `Qian.Identity.Abstractions` | `Kun.Identity.Abstractions`、`Kun.Security.Abstractions` | 人员、成员与连接器契约在前者，请求主体与 claim 契约在后者。 |
| `Qian.Identity.Client` | `Kun.Identity.Client`、`Kun.Identity.AspNetCore` | 平台客户端与内核 ASP.NET Core 身份验证分别引用。 |
| `Qian.Identity.Connector.Oidc` | `Kun.Identity.Connector.Oidc`、`Kun.Identity` | 连接器使用前者，共享 OIDC 协议与会话实现来自后者。 |
| `Qian.Identity.Server` | `Kun.Identity.Server` | 更新包引用与对应的命名空间。 |
| `Qian.Lifecycle` | `Kun.Lifecycle` | 更新包引用与对应的命名空间。 |
| `Qian.Lifecycle.Abstractions` | `Kun.Lifecycle.Abstractions` | 更新包引用与对应的命名空间。 |
| `Qian.Lifecycle.AspNetCore` | `Kun.Lifecycle.AspNetCore` | 更新包引用与对应的命名空间。 |
| `Qian.Plugin.Sdk` | `Kun.Plugin.Sdk`、`Kun.Plugin.Sdk.Commands` | 组件声明使用内核 SDK，使用事务命令管道时另加平台包。 |
| `Qian.Plugin.Sdk.AspNetCore` | `Kun.Plugin.Sdk.AspNetCore` | 更新包引用与对应的命名空间。 |
| `Qian.Plugin.Sdk.Generators` | `Kun.Plugin.Sdk.Generators` | 更新包引用与对应的命名空间。 |
| `Qian.Profiles` | `Kun.Profiles` | 更新包引用与对应的命名空间。 |
| `Qian.Profiles.Abstractions` | `Kun.Profiles.Abstractions` | 更新包引用与对应的命名空间。 |
| `Qian.Registry` | `Kun.Registry` | 更新包引用与对应的命名空间。 |
| `Qian.Registry.Abstractions` | `Kun.Registry.Abstractions` | 更新包引用与对应的命名空间。 |
| `Qian.Registry.AspNetCore` | `Kun.Registry.AspNetCore` | 更新包引用与对应的命名空间。 |
| `Qian.Runtime` | `Kun.Runtime` | 更新包引用与对应的命名空间。 |
| `Qian.Runtime.Errors` | `Kun.Errors` | 进程内错误码与错误契约。 |
| `Qian.Runtime.Errors.AspNetCore` | `Kun.Errors.AspNetCore` | 将错误映射为 HTTP 响应。 |
| `Qian.Scheduler` | `Kun.Scheduler` | 更新包引用与对应的命名空间。 |
| `Qian.Scheduler.Abstractions` | `Kun.Scheduler.Abstractions` | 更新包引用与对应的命名空间。 |
| `Qian.Surfaces` | `Kun.Surfaces` | 更新包引用与对应的命名空间。 |
| `Qian.Surfaces.Abstractions` | `Kun.Surfaces.Abstractions` | 更新包引用与对应的命名空间。 |
| `Qian.Surfaces.Hosting` | `Kun.Surfaces.Hosting` | 更新包引用与对应的命名空间。 |
| `Qian.Tenancy` | `Kun.Tenancy`、`Kun.MultiTenancy` | 租户开通使用前者，基础租户作用域与消息传播使用后者。 |
| `Qian.Tenancy.Abstractions` | `Kun.Tenancy.Abstractions` | 更新包引用与对应的命名空间。 |
| `Qian.Tenancy.AspNetCore` | `Kun.Tenancy.AspNetCore` | 更新包引用与对应的命名空间。 |
