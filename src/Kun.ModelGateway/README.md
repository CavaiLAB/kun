# 模型服务管理面

平台 profile 按需挂载 `qian.model-gateway`。组件依赖 Data 和 Config，提供 `ModelCatalog`。平台宿主负责绑定独立 PostgreSQL schema 与 HTTP 客户端。组件清单及权限点在 [插件目录](../../plugins/qian.model-gateway/README.md)。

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

需要凭据时，在平台宿主设置 `ModelGateway:SecretKeys` 为批准的键名数组，凭据文件以只读方式挂至 `<Secrets:MountRoot>/qian/model-upstreams/<键名>`。凭据只在发往已批准 HTTPS 地址时由 Kun 解析。无凭据的内网上游也可使用 HTTP。GPUWorks 的 OpenAI 兼容地址使用 `provider: gpuworks`，基地址以 GPUWorks 的 `/v1` 结尾，凭据引用指向限定部署范围的推理 key。GPUStack 的供应商取值为 `gpustack`。

GPUWorks 管理适配固定为 v26.12。管理端创建或编辑 `gpuworks` 上游时，可一并保存 `managementBaseUrl`、`managementToken` 和推理 `apiKeys`。内网模式允许 HTTP，公网模式的管理地址须使用 HTTPS。Kun 用 DataProtection 加密管理令牌，读取只返回地址和 `managementTokenMask`。编辑时省略令牌可继续使用同一地址的已保存凭据，更换地址时提供该地址的令牌。空字符串地址清除在线管理绑定。

已有部署也可继续通过批准条目的 `managementBaseUrl` 与 `managementCredentialRef` 装配管理连接。部署绑定的管理地址使用 HTTPS，管理与推理凭据引用分开列入 `ModelGateway:SecretKeys`。在线管理绑定优先使用，推理请求只使用推理凭据。

- \`GET /api/model-gateway/upstreams/{id}/deployments\` 以 \`servedName\` 匹配路由，使用 GPUWorks 的就绪副本数判断健康。
- \`GET /api/model-gateway/upstreams/{id}/usage?day=YYYY-MM-DD\` 按 GPUWorks 统计时区对账当前推理 key 的请求与 Token 数。Kun 的推理用量记录保存响应中的 \`X-Request-ID\`。缺少上游 Token 数的请求在 \`noUsage\` 单列。

首次启用时先运行平台宿主的 `--migrate-only` 和签名修订安装。模型目录的 EF 迁移随本包发布。升级原先离线建表的数据库时，迁移任务使用已配置的 `ConnectionFiles:MigrationAdmin` 比对历史表结构、登记对应版本并将表交给迁移属主。其余版本由迁移属主顺序执行。浏览器经网关调用 `/api/model-gateway`，该前缀应签给 `qian-operations`。所有写入携带 GUID 格式的 `Idempotency-Key`，修改已有记录还需带当前 `revision`。重复请求、版本冲突和发布操作均由服务器处理，成功变更与其审计记录在同一事务保存。管理操作按 Kun 的平台角色授予对应权限点，平台超管保留兜底权限。

| 用途 | 接口 |
|---|---|
| 管理目录 | `GET /api/model-gateway/upstreams` 与 `GET /api/model-gateway/models` |
| 新增、修改上游 | `POST /api/model-gateway/upstreams` 与 `PUT /api/model-gateway/upstreams/{id}` |
| 检查并发现模型 | `POST /api/model-gateway/upstreams/{id}:sync`，读取已评审出口的 `GET /models` |
| 查询供应商参考目录 | `GET /api/model-gateway/provider-catalog/{provider}`，返回 Models.dev 模型规格、价格、缓存时间和过期状态。来源提供 OpenAI 兼容地址时返回 `baseUrl`，其余为 `null`。 |
| 测试指定模型 | `POST /api/model-gateway/upstreams/{id}:test-model`，提交 remoteName、kind 和 revision，读取供应商记录的 probe 得到耗时及结果。请求通过已批准的凭据发送。 |
| 新增、修改逻辑模型 | `POST /api/model-gateway/models` 与 `PUT /api/model-gateway/models/{name}` |
| 上线、下线 | `POST /api/model-gateway/models/{name}:enable` 与 `:disable` |
| 移除 | `DELETE /api/model-gateway/models/{name}` 与 `DELETE /api/model-gateway/upstreams/{id}`，先下线模型并解除引用 |
| 用户可选目录 | `GET /api/models/available`，平台受众，从已认证租户上下文选择已上线模型，仅返回名称、用途和容量 |

新增、修改上游时，平台超级管理员可在管理端直接填写一组或多组命名的在线 API Key（`apiKeys`，每项含名称与密钥明文，最多 16 组）并选择连接方式（`connectionMode`：`public` 公网直连或 `internal` 内网/自托管直连）。在线密钥由宿主 DataProtection 按上游编号隔离加密落库，读取接口只返回 `hasApiKey` 与带掩码摘要的 `apiKeys`（绝不返回明文），编辑时省略明文但保留密钥 `id` 可在不重填密钥的情况下改名或增删其他密钥，转发与探测时按轮询并在遇到鉴权、额度、限流或上游 5xx 错误时自动切换下一把密钥。在线直填密钥或免密直连的上游保存即生效（`reviewed = true`），同时兼容公网 HTTPS 与内网自托管 HTTP 地址；若显式指定部署挂载凭据引用 `credentialRef`（`secretRef://platform/models/...`），仍须命中部署 `approvedUpstreams` 白名单后才放行。`candidateModels` 可随连接保存最多 4096 个远端模型 ID，每项最长 200 个字符。返回值按首次选择的顺序去重。编辑时省略该字段会保留现有选择，传空数组会清空。升级已有数据库时先运行新版宿主的 `--migrate-only`。

管理员从候选列表登记逻辑模型后，可以向全部租户或指定租户开放。模型可附带输入输出模态、Token 上限、工具调用和思考能力，以及积分倍率、TPM 和备用模型 ID。这些值随模型保存；积分结算、TPM 限流和失败后的自动切换不在本次调用入口执行。

同一事务可以写入供应商和它的模型配置：新建用 `POST /api/model-gateway/upstreams:configure`，修改用 `PUT /api/model-gateway/upstreams/{id}:configure`，正文为 `{ upstream, models }`（最多 256 个模型，模型项传 `enabled: true` 时在连接已生效的前提下同事务自动上线）。`POST /api/model-gateway/models:batch` 按模块覆盖已有模型，`modules` 取 `metadata`、`credits`、`tpm`、`access` 的组合；未列出的模块保持原值。积分倍率取值 0 到 5000，最多三位小数；TPM 单位是百万 Token / 分钟，0 或留空表示不限制。思考档位不能只选择 `none`。

## 推理管理

管理接口使用 v26.12 管理令牌。需要写入时，运维为该平台令牌配置写权限。页面用 \`GET /api/model-gateway/inference/access\` 查询平台角色授予的权限点和已绑定的推理上游。每个管理操作再次核对同一授权来源并记录审计。平台超管经 `GET /api/model-gateway/platform-roles` 和 `PUT /api/model-gateway/platform-roles/{code}` 配置模型管理的平台角色权限与成员，租户角色仍只管理租户范围。写请求使用 \`Idempotency-Key\` 并保存操作与资源编号。

在 \`/api/model-gateway/upstreams/{id}\` 下，\`/nodes\` 与 \`/accelerators\` 提供算力清单，\`/overview\` 和 \`/metrics\` 提供监控读数。部署向导用 \`/deployment-models\`、\`/templates\` 与 \`/deployments:evaluate\` 选择和检查资源，再发起部署。调整副本数为 0 时停止底层部署并保留配置，恢复正数时重新启动。停止或删除后已发布的同名候选仍保留，目录实时读取该部署的健康状态。

\`/api/model-gateway/inference/usage\` 提供按日、工作空间、成员和模型聚合的请求数与 Token 数。积分由计量组件提供，未计量时返回空值。

模型文件支持从 Hugging Face、ModelScope 下载和登记目标节点的本地目录。调度接口提供加速卡上的平台部署与外部进程，以及部署的候选节点。请求记录可按日查询，通过 Kun 记录的请求编号定位 GPUWorks 的追踪阶段。工作区的试验场走下节同一个推理入口。

## 工作区对话

普通成员使用同一个网关上的 `/api/models/v1`。目录 `GET /models` 返回当前租户可选的对话模型，`POST /chat/completions` 接受逻辑模型名、文本消息和函数工具，支持普通回复和 SSE。每次发送时重新检查发布状态、租户范围和部署审批。工作区只获得逻辑模型名和回复；平台按照批准的路由解析凭据、转发请求。
