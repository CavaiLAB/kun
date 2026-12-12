# 模型服务管理面

平台 profile 按需挂载 `kun.model-gateway`。组件依赖 Data 和 Config，提供 `ModelCatalog`。平台宿主负责绑定独立 PostgreSQL schema 与 HTTP 客户端。组件清单及权限点在 [插件目录](../../plugins/kun.model-gateway/README.md)。

部署的环境 overlay 可启用组件并登记经评审的出口。数组里的每一项固定上游编号、适配类型、规范化基础地址和可选的凭据引用。配置受部署方控制。修改表单会保存提案；重新装配后使用部署已批准的绑定。替换提案期间，已获批的旧绑定继续工作。撤销部署绑定会立即从重新装配后的用户目录撤下该上游的所有模型。

```yaml
- id: model-gateway
  disabled: false
  config:
    approvedUpstreams:
      - id: enterprise
        provider: openai-compatible
        baseUrl: https://models.example.com/v1
        credentialRef: secretRef://platform/models/enterprise-key
```

需要凭据时，在平台宿主设置 `ModelGateway:SecretKeys` 为批准的键名数组，凭据文件以只读方式挂至 `<Secrets:MountRoot>/kun/model-upstreams/<键名>`。凭据只在发往已批准 HTTPS 地址时由 Kun 解析。无凭据的内网上游也可使用 HTTP。GPUWorks 的 OpenAI 兼容地址使用 `provider: gpuworks`，基地址以 GPUWorks 的 `/v1` 结尾，凭据引用指向限定部署范围的推理 key。GPUStack 的供应商取值为 `gpustack`。

GPUWorks 管理适配固定为 v26.12。管理端创建或编辑 `gpuworks` 上游时，可一并保存 `managementBaseUrl`、`managementToken` 和推理 `apiKeys`。内网模式允许 HTTP，公网模式的管理地址须使用 HTTPS。Kun 用 DataProtection 加密管理令牌，读取只返回地址和 `managementTokenMask`。编辑时省略令牌可继续使用同一地址的已保存凭据，更换地址时提供该地址的令牌。空字符串地址清除在线管理绑定。

已有部署也可继续通过批准条目的 `managementBaseUrl` 与 `managementCredentialRef` 装配管理连接。部署绑定的管理地址使用 HTTPS，管理与推理凭据引用分开列入 `ModelGateway:SecretKeys`。在线管理绑定优先使用，推理请求只使用推理凭据。

- \`GET /api/model-gateway/upstreams/{id}/deployments\` 以 \`servedName\` 匹配路由，使用 GPUWorks 的就绪副本数判断健康。
- \`GET /api/model-gateway/upstreams/{id}/usage?day=YYYY-MM-DD\` 按 GPUWorks 统计时区对账当前推理 key 的请求与 Token 数。Kun 的推理用量记录保存响应中的 \`X-Request-ID\`。缺少上游 Token 数的请求在 \`noUsage\` 单列。

首次启用时先运行平台宿主的 `--migrate-only` 和签名修订安装。模型目录的 EF 迁移随本包发布。升级原先离线建表的数据库时，迁移任务使用已配置的 `ConnectionFiles:MigrationAdmin` 比对历史表结构、登记对应版本并将表交给迁移属主。其余版本由迁移属主顺序执行。浏览器经网关调用 `/api/model-gateway`，该前缀应签给 `jiangxin-operations`。所有写入携带 GUID 格式的 `Idempotency-Key`，修改已有记录还需带当前 `revision`。重复请求、版本冲突和发布操作均由服务器处理，成功变更与其审计记录在同一事务保存。管理操作按 Kun 的平台角色授予对应权限点，平台超管保留兜底权限。

| 用途 | 接口 |
|---|---|
| 管理目录 | `GET /api/model-gateway/upstreams` 与 `GET /api/model-gateway/models` |
| 新增、修改上游 | `POST /api/model-gateway/upstreams` 与 `PUT /api/model-gateway/upstreams/{id}` |
| 检查并发现模型 | `POST /api/model-gateway/upstreams/{id}:sync` 读取已保存出口的 `GET /models`；`POST /api/model-gateway/upstreams:discover-preview` 支持在添加或编辑供应商保存前按直填密钥、已存连接密钥或保险库凭据实时探测上游 `GET /models`（及 GPUWorks 部署列表） |
| 查询与刷新供应商参考目录 | `GET /api/model-gateway/provider-catalog` 返回 Models.dev 全量兼容供应商清单与模型计数；`GET /api/model-gateway/provider-catalog/{provider}` 返回指定供应商模型规格与参考报价（首次读取限时等待实时同步并将压缩快照落库持久化，支持 `?refresh=true`）；`POST /api/model-gateway/provider-catalog:refresh` 强制立即联网同步最新目录并更新数据库缓存 |
| 配置与密钥保险库 | `GET /api/model-gateway/vault/items`、`GET /api/model-gateway/vault/upstream-options`、`POST`/`PUT`/`DELETE /api/model-gateway/vault/items*`、`GET /api/model-gateway/vault/items/{id}/versions`、`POST /api/model-gateway/vault/items/{id}:rollback`（按历史版本一键回滚并即时对关联供应商生效）、`POST /api/model-gateway/vault/items/{id}:reveal`（仅限平台超管，显式审计后返回指定条目明文） |
| 测试指定模型 | `POST /api/model-gateway/upstreams/{id}:test-model`，提交 remoteName、kind 和 revision，读取供应商记录的 probe 得到耗时及结果。请求通过已批准的凭据发送。 |
| 新增、修改逻辑模型 | `POST /api/model-gateway/models` 与 `PUT /api/model-gateway/models/{name}` |
| 上线、下线 | `POST /api/model-gateway/models/{name}:enable` 与 `:disable` |
| 移除 | `DELETE /api/model-gateway/models/{name}` 与 `DELETE /api/model-gateway/upstreams/{id}`，先下线模型并解除引用 |
| 额度档位与租户策略 | `GET /api/model-gateway/quotas`、`POST`/`PUT`/`DELETE /api/model-gateway/quotas/tiers*`、`PUT /api/model-gateway/quotas/policy` |
| 成员额度指派与用量统计 | `PUT /api/model-gateway/quotas/users/{subject}`、`GET /api/model-gateway/usage/overview`（全员与个人汇总排行）、`GET /api/model-gateway/usage/users/{subject}`（单人 365 天明细） |
| 数据报表与 AI 用量深度分析 | `GET /api/model-gateway/reports/overview`（员工激活与留存、会话与编队、插件生态、MCP 与技能、工作区与 Jx-Sandbox 容器活跃时长及行内趋势火花线）、`GET /api/model-gateway/analytics/ai-usage`（支持 `granularity=auto|1d|1h|1m` 多粒度分桶与按模型/载体/状态码切片，输出 8 类上下文 Token 构成、提示缓存读写复用倍数与失效诊断、TPM 峰值水位与 429 双源归因、DSH 上下文压缩与推理裁剪分析、HTTP 错误状态码分布与多上游服务健康度及成员周期配额水位）、`GET /api/model-gateway/analytics/users/{subject}/credits-ledger`（按日与任务会话聚合的积分收支历史）、`GET /api/model-gateway/analytics/calls`（支持日期区间与 HTTP 状态码的多维筛选分页调用日志）、`GET /api/model-gateway/analytics/sessions/{sessionId}/trajectory`（会话轨迹时间线、上下文演变与多智能体编队拓扑） |
| DSH 运行时版本与默认插件 | `GET`/`PUT /api/model-gateway/dsh-runtime`（管理端配置目标版本、灰度名单、Jx-Sandbox 策略、默认启用插件与 L1/L2/L3 轨迹隐私脱敏等级）、`GET /api/model-gateway/dsh-runtime/patch` |
| 用户可选目录与个人账本 | `GET /api/models/available`、`GET /api/models/me/profile`（本人全年 Token/积分热力图、连续天数与当前额度）、`GET /api/models/me/credits-ledger`（本人按日与会话聚合的积分历史）、`GET /api/models/me/sessions/{sessionId}/trajectory`（本人单会话调用与轨迹详情）、`POST /api/models/telemetry/batches`（客户端零公网外联遥测批量幂等上报）、`GET /api/models/dsh-runtime/effective`（实例拉取生效的运行时版本与 Cordis 补丁） |

新增、修改上游时，平台超级管理员既可从平台配置保险库绑定已有凭据项目（`vaultItemId`，支持多密钥自动轮询与故障切换，在保险库中轮换或回滚密钥后所有引用上游即时生效，被引用中的保险库项目拒绝误删），也可直接填写一组或多组命名的在线 API Key（`apiKeys`，每项含名称与密钥明文，最多 16 组，并可通过 `saveToVault` 在同一事务中自动创建或同步写入配置保险库）并选择连接方式（`connectionMode`：`public` 公网直连或 `internal` 内网/自托管直连）。在线密钥与配置保险库加密条目均由宿主 DataProtection 按资源与版本隔离加密落库，列表与详情读取接口只返回掩码摘要（绝不返回明文），编辑时省略明文但保留密钥标识可在不重填密钥的情况下改名或增删其他条目，转发与探测时按轮询并在遇到鉴权、额度、限流或上游 5xx 错误时自动切换下一把密钥。在线直填密钥、绑定保险库凭据或免密直连的上游保存即生效（`reviewed = true`），同时兼容公网 HTTPS 与内网自托管 HTTP 地址；若显式指定部署挂载凭据引用 `credentialRef`（`secretRef://platform/models/...`），仍须命中部署 `approvedUpstreams` 白名单后才放行。`candidateModels` 可随连接保存最多 4096 个远端模型 ID，每项最长 200 个字符。返回值按首次选择的顺序去重。编辑时省略该字段会保留现有选择，传空数组会清空。升级已有数据库时先运行新版宿主的 `--migrate-only`。

管理员从候选列表登记逻辑模型后，可以向全部租户或指定租户开放。模型可附带输入输出模态、Token 上限、工具调用和思考能力，以及积分倍率、TPM、模型组 `quotaGroup` 和备用模型 ID。模型组留空时使用逻辑模型名。管理端还可按内置 5 档或自定义额度档位为成员指派周期 Token + 积分双轨额度、发放加油包与查看 365 天活动明细，并统一配置面向客户端、托管实例与 `Jx-Sandbox` 的 DSH 运行时版本与默认插件策略补丁。

同一事务可以写入供应商和它的模型配置：新建用 `POST /api/model-gateway/upstreams:configure`，修改用 `PUT /api/model-gateway/upstreams/{id}:configure`，正文为 `{ upstream, models }`（最多 256 个模型，模型项传 `enabled: true` 时在连接已生效的前提下同事务自动上线）。`POST /api/model-gateway/models:batch` 按模块覆盖已有模型，`modules` 取 `metadata`、`credits`、`tpm`、`access` 的组合；未列出的模块保持原值。积分倍率取值 0 到 5000，最多三位小数；TPM 单位是百万 Token / 分钟，0 或留空表示不限制。思考档位不能只选择 `none`。

## 推理管理

管理接口使用 v26.12 管理令牌。需要写入时，运维为该平台令牌配置写权限。页面用 \`GET /api/model-gateway/inference/access\` 查询平台角色授予的权限点和已绑定的推理上游。每个管理操作再次核对同一授权来源并记录审计。平台超管经 `GET /api/model-gateway/platform-roles` 和 `PUT /api/model-gateway/platform-roles/{code}` 配置模型管理的平台角色权限与成员，租户角色仍只管理租户范围。写请求使用 \`Idempotency-Key\` 并保存操作与资源编号。

在 \`/api/model-gateway/upstreams/{id}\` 下，\`/nodes\` 与 \`/accelerators\` 提供算力清单，\`/overview\` 和 \`/metrics\` 提供监控读数。部署向导用 \`/deployment-models\`、\`/templates\` 与 \`/deployments:evaluate\` 选择和检查资源，再发起部署。调整副本数为 0 时停止底层部署并保留配置，恢复正数时重新启动。停止或删除后已发布的同名候选仍保留，目录实时读取该部署的健康状态。

\`/api/model-gateway/inference/usage\` 提供按日、工作空间、成员和模型聚合的请求数、Token 与已结算积分。旧版只有 GPUWorks 对账记录的历史数据仍可查询，未结算积分返回空值。

模型文件支持从 Hugging Face、ModelScope 下载和登记目标节点的本地目录。调度接口提供加速卡上的平台部署与外部进程，以及部署的候选节点。请求记录可按日查询，通过 Kun 记录的请求编号定位 GPUWorks 的追踪阶段。工作区的试验场走下节同一个推理入口。

只读资源投影提供模型、引擎与镜像、实际运行节点、实例容器与显存限额、节点驱动和运行时、加速卡显存构成及温度功耗。可选字段缺失时返回空值，旧版返回字段继续可读。加速卡负载仅保留展示指标，部署详情省略启动环境和凭据。模型文件保留模态、上下文与副本统计，资源预检保留权重、KV 池、预留、单卡估算及容量供管理端展示。

## 工作区对话

普通成员使用同一个网关上的 `/api/models/v1`。目录 `GET /models` 返回当前租户可选的对话模型，`POST /chat/completions` 接受逻辑模型名、文本消息和函数工具，支持普通回复和 SSE。每次发送时重新检查发布状态、租户范围和部署审批。工作区只获得逻辑模型名和回复；平台按照批准的路由解析凭据、转发请求。

## 用量、积分和额度

对话和 `POST /api/models/v1/embeddings` 按已验签的租户和主体记入 `meter_events`。结算优先采用上游报告的输入、缓存命中与输出 Token。流中断或上游未报告时，按可观测的内容估算并标记来源。模型按每百万 Token 配置输入、输出及缓存兑换积分的倍率，峰谷窗口以北京时间计算。

平台以 `GET /api/model-gateway/limits` 查看策略，用 `PUT /api/model-gateway/limits/{scope}` 设置平台默认或指定租户的开关、周期、封顶、成员默认额度和 TPM。提交成员标识和模型组可设置单独额度。应用主体的标识使用 `service/{subject}`，与成员分桶。有租户级 `kun.model-gateway:limit:assign` 权限的管理员可通过 `/api/models/limits` 分配本租户成员或应用额度，租户封顶由平台侧设置。

调用方从 `GET /me/quota` 或 `GET /api/models/me/quota` 查询可用模型组的已用积分、可用余额及重置时间。自定义网关路由的部署将 `/me/quota` 指向平台受众。日、周、月按北京时间零点重置，缺省每周一。关掉积分拦截仍照常结算，独立的 TPM 限额仍生效。

超额度返回 HTTP 429 `insufficient_quota`，TPM 超过限制时返回 `rate_limit_exceeded`。两个结果都带 `Retry-After` 和 `X-Quota-Reset`。入口以 PostgreSQL 共用请求预留和结算，多副本使用同一计数。实际 Token 由上游响应确认，因此调用未申报的输出或估算偏差会在结算时计入。额度用尽后可由调用方选择其他已获授权、有余量的模型组。
