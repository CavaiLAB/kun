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
