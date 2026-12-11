# Kun 架构决策记录（ADR）索引

> 本文保留当时的决策。方括号中的能力描述用于标出整理时替换的引擎或下游名称。

> 来源：`docs/decisions/key-decisions-v0.md`（D1–D18、Q1–Q18 默认与补充裁决，2026-10-06 全部获认可；D19「库优先」与 D20「组件模型 v2」为同日两条方向修正新增，其待确认项已于 2026-10-07 全部拍板，ADR-019 / ADR-020 转为 Accepted；D21「产品族结构」于 2026-10-07 应产品负责人「Kun 与 Kun 如何定位、Kun 要体现在文档中」之问新增，ADR-021 Accepted，修订 ADR-001 / ADR-013；D23「合并蓝图」于 2026-11-17 由产品负责人裁定并逐条确认，ADR-023 Accepted，部分取代 ADR-001 / ADR-021、修订 ADR-013 / ADR-019 / ADR-020）。每份 ADR 的决策条目编号为 `D{n}.k`，PRD 只引用不重复。被借鉴的商业低代码产品一律称「参考平台」。
>
> 结构：YAML front matter（title / status / date / decision_id / supersedes，被后续 ADR 取代或修订时加 superseded_by / amended_by）+ 1 背景与问题 · 2 决策 · 3 理由 · 4 备选方案 · 5 后果与代价 · 6 对各阶段的影响 · 7 待确认事项 · 8 参考。
>
> 状态口径：Accepted = 已认可并作为 PRD 依据；Proposed = 方向已由产品负责人给出、细则尚未拍板，PRD 引用时须标注（截至 2026-10-07 全部 21 份 ADR 均为 Accepted，无 Proposed）；修订时新建 ADR 并在旧 ADR 的 `supersedes` 反向标注；部分被取代的 ADR 在 front matter 加 `superseded_by: ADR-0xx（部分）`、标题下加说明、被取代条目行首标「【已被 ADR-0xx 取代】」，原文不删；只被修订不被取代的加 `amended_by`。

| 编号 | 标题 | 状态 | 一句话决策 | 关联 PRD 章节 |
|---|---|---|---|---|
| [ADR-001](ADR-001-kun-relationship.md) | Kun 与 Kun 的关系 | Accepted（经 ADR-021 修订，部分被 ADR-023 取代） | Kun 是底座 SDK 而非平台内核；NuGet + CalVer 锁版本消费；不推翻核心设计但改 AOT 承诺、安全默认值与双胞胎 API；S1 必修 Kun 关键缺口，上游 PR 优先、逾期补丁包 | `PRD §02` `§07` `§12` `§15` |
| [ADR-002](ADR-002-plugin-model.md) | 插件模型 | Accepted（部分被 ADR-020 取代） | kind × role × distribution 三轴，kind 七值含 `bundle` 复合包（D2.1 已被取代：`kind` 退为 `runtime.form`）；系统能力也是 `tier: system` 插件；清单从代码派生、静态可索引；两层生命周期（D2.9 / D2.10 已被取代：租户启用 = scope patch）；第三方代码永不进共享进程，S3 不开放第三方 `service` | `PRD §02` `§03` `§07` `§12` `§13` |
| [ADR-003](ADR-003-kernel-boundary-s1-services.md) | 内核边界与 S1 服务拆分 | Accepted（部分被 ADR-020 取代） | 内核只留契约、强制执行点、注册表（D3.1–D3.4 已被取代：内核 → 极小的 `Kun.Runtime`，可部署单元 → profile）；S1 共 5 个可部署服务 + 18 个系统插件（经修订：系统插件 = `platform` profile 的 base 组合包，数量不再是决策）；预装全部官方 module + 按租户开关（已被取代） | `PRD §03` `§07` `§12` |
| [ADR-004](ADR-004-database-tenant-isolation.md) | 数据库与租户隔离 | Accepted | PostgreSQL 16 唯一一等库，本期不支持 MySQL / 国产库；默认共享库 + RLS 双保险，S3 独立库付费档；schema-per-service；租户上下文只来自令牌、fail-closed | `PRD §07` `§09` `§12` `§13` |
| [ADR-005](ADR-005-identity-sso.md) | 身份与 SSO | Accepted | OpenIddict 自建 `kun.identity` 唯一 issuer；Person + Membership；S1 密码 / 短信 / TOTP + 会话中心 + 通用 OIDC 与企业微信连接器；钉钉 / 飞书 S2；SAML / CAS / LDAP 与租户自助 IdP S3；Authentik 退居运维侧 | `PRD §07` `§09` `§13` |
| [ADR-006](ADR-006-authorization-model.md) | 鉴权模型 | Accepted | Kun 只加 `Kun.Authorization` 端口，Kun 自建 `kun.authz`；权限点由清单声明 + 租户域 RBAC + 数据权限编译为谓词叠加 RLS + 字段权限；权限不进令牌；UI / API / MCP 唯一判定入口；高级模式 S3 可选 | `PRD §07` `§10` `§13` |
| [ADR-007](ADR-007-config-center-apollo.md) | 配置中心 Apollo | Accepted | Apollo 作 L1 共享组件（2.5.x，新增 MySQL：staging operator / 生产托管，不与［下游智能体平台］共用）；自研 AOT 友好 provider；只存非敏感配置与 secretRef；租户级配置不进 Apollo；Nacos 收窄为 AI 资产注册 | `PRD §07` `§12` `§13` |
| [ADR-008](ADR-008-events-messaging.md) | 事件与消息 | Accepted | RabbitMQ 上 K3s；修 Outbox 丢消息、消费端至少一次、Redis 幂等、锁默认开、租户回灌；事件信封对齐［下游智能体平台］；事件目录升格为能力目录 | `PRD §07` `§12` |
| [ADR-009](ADR-009-audit.md) | 审计 | Accepted | 只留一套：命令级哈希链落 PostgreSQL + 实体级同事务写入 `AuditLog` 并经 Outbox 发事件；弃用事后拦截器；`actor_type` 含 `agent`，记录 `on_behalf_of` / `capability_id` / 来源通道；实现 `IAuditReader` | `PRD §07` `§13` `§14` |
| [ADR-010](ADR-010-gateway-layers.md) | 网关分层 | Accepted（经 ADR-024 修订） | Traefik（北向，不鉴权）→ `kun.gateway`（Kun.Gateway 加固：强制认证、路由级限流、密钥热轮换、Cookie 换 S2S；签发器收敛一套）→ Higress 只管模型与 MCP 流量；开放接口统一为应用级客户端凭据 | `PRD §07` `§10` `§12` `§13` |
| [ADR-011](ADR-011-metadata-dynamic-data.md) | 元数据与动态数据层 | Accepted | 元数据驱动运行时为主轨；动态表「物理主表 + JSON 列」混合存储、不走 EF 模型；统一 Filter AST S1 定义；正式 Schema Migrator；泛型命令 + 信封事件；代码生成退化为可选薄壳；视图 / 脚本边界 / 功能编码 / SQL 文本模式 / 门户报表子集 / 打印 PDF 的阶段裁决 | `PRD §03` `§08` `§09` `§12` `§13` |
| [ADR-012](ADR-012-workflow-engine.md) | 流程引擎 | Accepted | 自研 .NET 轻量审批内核（Elsa 仅 PoC、Flowable 仅可选 BPMN 适配器）；一套 JSON 定义两种视图，S2 只做纵向节点树设计器；流程整体 S2、S1 只交付前置；子流程与超时催办升为 S2 必做；兜底链、Agent 代办、启用 / 停用命名、自动化与决策阶段裁决 | `PRD §08` `§09` `§10` `§11` |
| [ADR-013](ADR-013-frontend-framework.md) | 前端与［前端框架］ | Accepted（经 ADR-021、ADR-022、ADR-023 修订） | React 19 + Vite + Tailwind v4 + Base UI + shadcn 源码自有化；［前端框架］六层 + 横切，lint 强制依赖方向；一套表单 / 表格 / 弹层引擎；MF2 外壳 + 版本化插槽 S1 必做；Base UI 验证门；S2 只做 PC 响应式；统一一个壳；S1 单一侧栏；私有 npm 分发 | `PRD §07` `§08` `§11` `§12` |
| [ADR-014](ADR-014-marketplace.md) | 应用市场形态 | Accepted（经 ADR-020 修订） | 应用 = bundle（含依赖清单与 id 重映射表；经 ADR-020：应用包格式 = 组件文件夹 + marketplace 条目，OCI 仅代码部分，商业市场叠加）；template / managed 两种分发、默认 managed；S1 定下包格式、升级与冲突处理、授权与权益 API（Entitled 与 Enabled 分开存）；M0–M4 演进；市场兼任私有 MCP registry（S4） | `PRD §04` `§05` `§09` `§15` |
| [ADR-015](ADR-015-model-gateway.md) | 模型服务网关 | Accepted（部分被 ADR-024 取代，经 ADR-024 修订） | 并入团队 Higress / MaaS；GPUStack 作 OpenAI 兼容上游 + Provider Adapter + `model-capabilities`；租户 / 配额 / 计量在平台侧；不自写模型代理；不在 S1 把 SSO 交给 Higress；先 LLM + Embedding | `PRD §10` `§07` `§12` |
| [ADR-016](ADR-016-agent-boundary.md) | 与［下游智能体平台］的边界 | Accepted（经 ADR-024 修订） | Kun = 能力提供方 + 业务主数据权威；［下游智能体平台］ = Agent 运行时 + AI 资产控制面；Kun 不写任何 Agent loop；对齐 S2S claim、事件信封、工具元数据、契约格式；MCP 2026-07-28 目标；租户权威归 Kun；只搬四处［下游智能体平台］代码 | `PRD §10` `§12` `§13` `§17` |
| [ADR-017](ADR-017-deployment.md) | 部署 | Accepted | 沿用 K3s / Argo CD app-of-apps / Kustomize / Harbor / 不可变发布事件约定；Kun 独立 ns + 专属 PG / Redis；default-deny + ResourceQuota + Alertmanager；多租户拓扑三档、不以 per-tenant ns 为默认；插件包 OCI 制品；生产与［下游智能体平台］共用集群但独立节点池 | `PRD §07` `§09` `§12` `§14` |
| [ADR-018](ADR-018-stages-s1-scope.md) | 阶段切分与 S1 范围 | Accepted | 四段顺序认可；每阶段有可验收退出标准与核心交付；S1 起生效的防返工设计清单；补充裁决的阶段归属集中登记；S1 含模型网关接线为可选 | `PRD §01` `§07`–`§10` `§15` `§16` |
| [ADR-019](ADR-019-library-first-packages.md) | 库优先与 Kun 包族 | Accepted（经 ADR-020、ADR-023 修订） | 每个系统组件首先是可独立安装使用的 NuGet 包（`Kun.<Component>.Abstractions` + 实现），其次才经清单成为插件：插件 = 库 + 清单；独立 / 平台两种模式同一份代码；组件库唯一必需的 Kun 依赖是 `Kun.Runtime`（经 ADR-020）；`AddKun<X>()` 为 `Apply` 内部细节；SemVer 锁步、S1 发 GitHub Packages；安装入口 = `kun add` + 目录市场（ADR-020）；许可证 Apache-2.0，S1 GitHub Packages 私有、S2 末或首个外部宿主试用时公开到 nuget.org / npm（§7 已拍板，2026-10-07） | `PRD §02` `§03` `§07` `§12` `§14`（待回填） |
| [ADR-020](ADR-020-component-model-v2.md) | 组件模型 v2 | Accepted（经 ADR-023 修订） | 一切皆插件、没有特权内核（极小的 `Kun.Runtime` / `@kun/runtime`）；插件最小接口 `Inject` + `Apply`，注册皆为可逆副作用；事件五种分发模式；能力按 seam 三角色拆分；作用域两层扁平、租户启用 = scope patch；组件 = 文件夹 + `plugin.json` + 声明式表面 + 可选代码，`kind` 退为 `runtime.form`；profile / 组合包 / patch 分层取代固定可部署单元与 18 个系统插件；`kun add` 一键安装 + `marketplace.json` 目录市场；Agent 原生表面 S1 起；取代 ADR-002 D2.1 / D2.9 / D2.10 与 ADR-003 D3.1–D3.4，修订 ADR-014 / ADR-019；§7 八条待确认项 2026-10-07 全部拍板（TS 运行时 vendor Cordis、JSON 清单、Node CLI、市场仓库 `kun-plugins`、热装卸 S2 spike、Apache-2.0 + GitHub Packages、遥测默认不采集、模板名定稿） | `PRD §02` `§03` `§07`–`§12` `specs/component-model.md` `ROADMAP` |
| [ADR-021](ADR-021-product-family-structure.md) | 产品族结构：Kun / Kun / ［前端框架］ | Accepted（修订 ADR-001 / ADR-013，部分被 ADR-023 取代） | 三层口径：Kun = 框架层（底座 SDK）、Kun = 平台层、［前端框架］ = 前端层，对外说「Kun 基于 Kun 构建」；不建大单仓与 submodule 元仓库，产品族靠一个 GitHub 所有者（`idadawn`，2026-10-07 拍板，Kun 从 CavaiLAB 迁入，S1-PM-003 执行）、一个文档站、一张版本矩阵、一个看板关联；Kun 版本以 `KunVersion` 单点钉死；Kun 文档按锁定版本从 kun 仓库镜像进文档站第 3 部分「Kun 框架」小节并经 DocFX 生成 API，不外链不改写 | `PRD §01` `§07` `specs/docs-site.md §2b` `README` |
| [ADR-022](ADR-022-rspress-unified-component-docs.md) | 统一 Rspress 组件文档与验收 | Accepted（修订 ADR-013） | 现有 Rspress 站点统一产品与组件文档，移除 Storybook；完整 Props、离线演示、独立 Vitest/Playwright/axe 与覆盖迁移作为验收 | `PRD §07` `§14` `specs/frontend.md` `specs/docs-site.md §3.1` |
| [ADR-023](ADR-023-kun-qian-merge-blueprint.md) | 框架合并蓝图 并重新定位 Kun：合并蓝图 | Accepted（2026-11-17；部分取代 ADR-001 / ADR-021，修订 ADR-013 / ADR-019 / ADR-020） | 框架合并蓝图，`Kun.*` 并入 `Kun.*`，一个包族、一条日历版本线；合并时归并两边重叠的实现，不原样搬运；Kun 重新定位为多租户平台框架，内部分内核档与平台档并由门禁守；租户号统一用 Guid；组件 id、库 schema、契约标识等已落库与已冻结的标识与包名脱钩、不改；分导入、构建并轨、按域归并、首个合并版四步做；前端框架由［前端框架］更名为 kun，许可证全部改 MIT | `PRD §01` `§02` `§07` `specs/component-model.md §6` |
| [ADR-024](ADR-024-model-entry-no-gateway.md) | 模型服务：平台不装 Higress，额度用积分 | Accepted（2026-11-27；部分取代 ADR-015，修订 ADR-015、ADR-010、ADR-016；2026-11-27 的《决策表》答复登记在 §10，第二张表的答复登记在 §11） | 平台不装 Higress（带条件：产品负责人说「评估一下，不需要就不安装了吧。你觉得有这个必要吗？因为它安装起来还是挺复杂的。」评估是整理者做的，结论是不需要）；额度的单位用积分，积分系统可以选择启用或不启用，周期可以选择；模型请求由平台自己的模型入口转发、第一版上游只认 OpenAI 兼容、推理服务只当一个上游并放在平台的集群外面，都是提议。2026-11-27 起：整个平台只有一个 Kun 模型服务；平台管理员统一配模型并定开放范围，用户在可用的模型里选、由服务端校验；普通用户、租户管理员和应用都不能自带上游；D24.4 的条件整理时读作得到确认，读法两条与提议一、二、四、五、六转成已定（推理服务放在集群外面是首选），第一版上游只认 OpenAI 兼容与 Agent 调平台能力的路按提议推进 | `PRD §07` `§10` `specs/model-service-interface.md` |
| [ADR-025](ADR-025-connector-delegated-authorization.md) | 连接器代持授权：平台替成员走授权、代持令牌、代发请求 | Accepted（2026-12-03；§2.1 十一条（D25.1 至 D25.5、D25.12 至 D25.17）与 §9 六条后续方向是产品负责人照建议定的，D25.15 至 D25.17 是 2026-12-03 定的，其余是 2026-12-02 定的；§2.2 二十一条是整理者定的技术取舍，读法不随本文变成已定，留下的一条提议与正文里标「提议」的细节没有裁定、实现时可以改，§12.2 的技术问题留着） | 连接器的登录先做平台替用户走一次授权、令牌由平台代持，自动连接排在其后；连接器对租户缺省关，管理员打开后成员各连各的，租户关掉后成员已有的连接收回；连接、断开、收回、刷新失败记审计，每次代发只计数，计数成员看自己的、本租户管理员看合计、平台运营这一步不看，管理员看成员的连接列表时不显示单人的用量和最近一次使用时间，用量合计只按连接器、另给连着的人数，用量计数保留 180 天；内网地址只放行登记里明写的，云元数据地址一律不放行；国密在上生产前补上；成员连接、断开的页面放在登录服务域名下的账号页。整理者定的技术取舍：第三方令牌不出身份服务的边界、请求由 Kun 代发，复用登录连接器的流程，客户端用预登记，令牌进平台密钥库并绑定租户、成员与连接器，登记先用配置，接口分三组，代发兼容旧版 MCP 的形状，每次代发核对成员与租户，访问令牌在身份服务内存里按有效期缓存，地址不放行单列一个 502 错误码，落点没有缺省值，代发成功的请求不逐条记日志、指标只按连接器分，代发不另要调用方的机器身份 | `PRD §03` `§13` `specs/connector-delegated-auth-interface.md` |

## 补充裁决并入位置

| 汇编编号 | 议题 | 并入 ADR |
|---|---|---|
| Q2 账号归属、Q13 租户自助申请审核 | 身份 | ADR-005 |
| Q10 高级权限模式、Q12 配额口径、Q19 数据权限合并语义 | 鉴权 | ADR-006 |
| Q17 视图、Q18 脚本边界、Q20 功能编码、Q29 门户与报表阶段、Q30 报表深度、Q32 SQL 文本模式、Q33 服务端 PDF | 元数据与动态数据 | ADR-011 |
| Q22 设计器形态、Q24 拒绝续流、Q25 兜底、Q26 Agent 代办、Q27 命名与市场、Q28 自动化与决策 | 流程 | ADR-012 |
| Q37 后台壳、Q38 布局偏好、Q39 富文本、Q41 分发渠道 | 前端 | ADR-013 |
| Q20 id 重映射、Q27 流程资产商品、Q31 大屏 | 市场 | ADR-014 |
| Q34 文件预览技术栈 | 文件插件 | ADR-003 |
| Q35 开放接口凭据 | 网关 | ADR-010 |
| Q40 ［下游智能体平台］代码复用 | 边界 | ADR-016 |
| 基线矛盾裁决（IdP 形态、连接器阶段、refresh / 登出、审计路径、Wasm、打印、工作台、短信、公告、DTCG、MF2） | 阶段归属 | ADR-005 / 009 / 013 / 018 |

## PRD 章节编号约定

01 愿景 · 02 设计原则 · 03 核心概念模型 · 04 形态与市场 · 05 差异化 · 06 用户与场景 · 07 S1 技术底座功能规格 · 08 S2 低代码构建 · 09 S3 面向客户 · 10 S4 Agent 与模型服务网关 · 11 体验原则与词表 · 12 能力边界 · 13 权限与安全 · 14 质量与评估 · 15 演进路线 · 16 成功指标 · 17 借鉴声明。引用写成 `PRD §07`。

## 组件模型 v2 修订状态（ADR-020，2026-10-06）

ADR-020 §6 列出了对既有文档的修订清单，分三路并行落实：

| 文档 | 状态 | 说明 |
|---|---|---|
| ADR-002 / ADR-003 | 已回填 | front matter `superseded_by`、标题下说明、被取代条目行首标注，原文保留 |
| ADR-014 / ADR-019 | 已回填 | front matter `amended_by`、标题下修订要点 |
| `decisions/key-decisions-v0.md` | 已回填 | 新增 D20 节与总览行；D2 / D3 / D14 / D19 加指针 |
| PRD §02 原则、§03 概念、§11 词表、§12 边界 | 已回填（本次） | 新增原则 2.7a / 2.7b；概念 3.4 改写 + 3.4a 六个概念 + 3.11 两组易混术语；词表新增 v2 术语并改写「系统插件」「内核」「清单」「形态」；边界新增 C1–C7 与 12.9 待确认；裁决 R27–R31 已落实（N1 收窄、connector / bundle 口径、2.7a / 2.7b 编号、规范术语「平台插件」、可部署单元 ↔ profile 映射） |
| `ROADMAP.md` | 已回填（本次） | S1 目标 / 核心交付 / 退出标准按 ADR-020 §6 第一行更新；S2 / S3 / S4 各加一行；S1 核心交付后附「原可部署单元 ↔ v2 落位」表（R31） |
| PRD §07 S1 功能规格、§08 设计器产出物、§09 市场形态、§10 Agent 表面 | 回填中（另一人同时进行） | §07 的 7.0 与 7.2 重写为运行时 + CLI + 市场 + 表面 + profile；各技术组件小节保留技术结论，落位改为 seam 三角色与 base 组合包 |
| `prd/specs/component-model.md` | 草案 v1 已落盘 | 组件模型 v2 的权威规格；与 ADR-020 不一致处以 ADR-020 为准 |
| `prd/specs/plugin-manifest.md` | 待改标 | 保留为 v1 字段迁移对照（`kind` → `runtime.form`），不再是权威规格 |
| `migration/`、`research/` | 不改 | 迁移方案与研究基线不受 ADR-020 影响 |
| 待确认项 | 2026-10-07 全部拍板（ADR-020 §7、ADR-019 §7） | 产品负责人授权 ADR 作者拍板 ADR-020 §7 八条与 ADR-019 §7 全部事项，两份 ADR 转为 Accepted；结论已传播到 `decisions/key-decisions-v0.md` D19 / D20、PRD §07–§10 / §12 / §17 的「待确认」、`specs/component-model.md` §13 与 `ROADMAP.md` |

ADR-020 §7（八条）与 ADR-019 §7 的待确认项已于 2026-10-07 全部拍板，结论以两份 ADR 的 §7 为准，PRD 各章「待确认」只引用结论不复制论证。

[ADR-026](ADR-026-kun-jiangxin-naming.md) 确立 Kun 与匠心现行命名及既有数据库接管方式。对应裁定为 S1-DEC-057。
