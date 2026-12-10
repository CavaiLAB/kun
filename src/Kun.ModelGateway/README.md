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

首次启用时先运行平台宿主的 `--migrate-only` 和签名修订安装。模型目录的 EF 迁移随本包发布。升级原先离线建表的数据库时，迁移任务使用已配置的 `ConnectionFiles:MigrationAdmin` 比对历史表结构、登记对应版本并将表交给迁移属主。其余版本由迁移属主顺序执行。浏览器经网关调用 `/api/model-gateway`，该前缀应签给 `qian-operations`。所有写入携带 GUID 格式的 `Idempotency-Key`，修改已有记录还需带当前 `revision`。重复请求、版本冲突和发布操作均由服务器处理，成功变更与其审计记录在同一事务保存。每次管理操作还须通过 Kun 的平台超管旁路。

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
| 额度档位与租户策略 | `GET /api/model-gateway/quotas`、`POST`/`PUT`/`DELETE /api/model-gateway/quotas/tiers*`、`PUT /api/model-gateway/quotas/policy` |
| 成员额度指派与用量统计 | `PUT /api/model-gateway/quotas/users/{subject}`、`GET /api/model-gateway/usage/overview`（全员与个人汇总排行）、`GET /api/model-gateway/usage/users/{subject}`（单人 365 天明细） |
| DSH 运行时版本与默认插件 | `GET`/`PUT /api/model-gateway/dsh-runtime`（管理端配置目标版本、灰度名单、Jx-Sandbox 策略及默认启用插件）、`GET /api/model-gateway/dsh-runtime/patch` |
| 用户可选目录与个人账本 | `GET /api/models/available`、`GET /api/models/me/profile`（本人全年 Token/积分热力图、连续天数与当前额度）、`GET /api/models/dsh-runtime/effective`（实例拉取生效的运行时版本与 Cordis 补丁） |

新增、修改上游时，平台超级管理员可在管理端直接填写一组或多组命名的在线 API Key（`apiKeys`，每项含名称与密钥明文，最多 16 组）并选择连接方式（`connectionMode`：`public` 公网直连或 `internal` 内网/自托管直连）。在线密钥由宿主 DataProtection 按上游编号隔离加密落库，读取接口只返回 `hasApiKey` 与带掩码摘要的 `apiKeys`（绝不返回明文），编辑时省略明文但保留密钥 `id` 可在不重填密钥的情况下改名或增删其他密钥，转发与探测时按轮询并在遇到鉴权、额度、限流或上游 5xx 错误时自动切换下一把密钥。在线直填密钥或免密直连的上游保存即生效（`reviewed = true`），同时兼容公网 HTTPS 与内网自托管 HTTP 地址；若显式指定部署挂载凭据引用 `credentialRef`（`secretRef://platform/models/...`），仍须命中部署 `approvedUpstreams` 白名单后才放行。`candidateModels` 可随连接保存最多 4096 个远端模型 ID，每项最长 200 个字符。返回值按首次选择的顺序去重。编辑时省略该字段会保留现有选择，传空数组会清空。升级已有数据库时先运行新版宿主的 `--migrate-only`。

管理员从候选列表登记逻辑模型后，可以向全部租户或指定租户开放。模型可附带输入输出模态、Token 上限、工具调用和思考能力，以及积分倍率、TPM 和备用模型 ID。工作区对话在转发前按成员当前生效的额度档位（内置免费体验档、标准基础档、专业研发档、旗舰无限档、超管免限档 5 个预置档位，并支持管理员自定义档位、发放附加加油包或冻结额度）与自然日/周/月周期校验剩余 Token 与积分（`429 QUOTA_EXCEEDED`），调用完成后按模型统一或峰谷积分倍率自动结算双轨 Token + 积分账本并汇总至日表与明细表。TPM 限流和备用模型自动切换暂不在调用入口执行。

同一事务可以写入供应商和它的模型配置：新建用 `POST /api/model-gateway/upstreams:configure`，修改用 `PUT /api/model-gateway/upstreams/{id}:configure`，正文为 `{ upstream, models }`（最多 256 个模型，模型项传 `enabled: true` 时在连接已生效的前提下同事务自动上线）。`POST /api/model-gateway/models:batch` 按模块覆盖已有模型，`modules` 取 `metadata`、`credits`、`tpm`、`access` 的组合；未列出的模块保持原值。积分倍率取值 0 到 5000，最多三位小数；TPM 单位是百万 Token / 分钟，0 或留空表示不限制。思考档位不能只选择 `none`。

## 工作区对话

普通成员使用同一个网关上的 `/api/models/v1`。目录 `GET /models` 返回当前租户可选的对话模型，`POST /chat/completions` 接受逻辑模型名、文本消息和函数工具，支持普通回复和 SSE。每次发送时重新检查发布状态、租户范围和部署审批。工作区只获得逻辑模型名和回复；平台按照批准的路由解析凭据、转发请求。
