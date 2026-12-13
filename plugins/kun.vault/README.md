# kun.vault

保险箱是平台宿主的独立全局组件。目录位于 `plugin_kun_vault`，只存名称、用途、键、固定掩码、发布版本、引用、使用记录和操作元数据。`plugin_kun_config_secrets` 按键加密。第三方成员令牌继续使用身份专库，绝不能把两类库指向同一数据库。

## 部署

1. 使用已有的 `Secrets:MountRoot`，开启 `Vault:Enabled`，部署插件目录、`vault.overlay.yml` 和 `Kun.Configuration.Secrets`。不启用时保留原有挂载文件解析，保留路径 `vault/` 一律拒绝。配置来自部署方，不能由用户表单写入。
2. 分别建立 `SecretTenant`、`SecretPlatform`、`DirectoryTenant`、`DirectoryPlatform` 四个独立登录。每个登录只授予目标库的 CONNECT，禁止继承、角色成员关系、创建对象、超级用户、复制和绕过 RLS。配置 `Vault:<名称>Role` 及 `Vault:<名称>ConnectionFile`。四条连接同库，目录和密文不得相互读取。连接文件使用绝对路径，按宿主私有文件规则挂载。
3. `Vault:CurrentKeyId` 指向 `Vault:KeyFiles:<编号>` 下某个绝对文件路径对应的编号。每个文件存 32 随机字节的 Base64 文本，生产使用投射卷。轮换只增新编号，保留所有旧编号直到密文重新包裹。迁移 Job 另挂 `Vault:MigrationConnectionFile`，独立的离线管理员执行 `--migrate-only`。先核验库域、登记主密钥再授权。在线副本不挂迁移凭据。引导材料和日志不得含明文业务密钥。
4. 插件清单 `policy.permissions.secrets` 逐用途声明，部署方 `Vault:Approved:<组件 ID>:<序号>:{Name,Scope}` 另批，优先批精确路径。业务端只取 `context.Config().Secrets.ForPlugin(context)`。还需运营端登记实际引用。连接器只向 `kun.identity.server` 逐个开放预登记 `ClientSecretRef` 对应的 `vault/connector/...`，不得登记代持令牌。通用密钥、成员令牌和原挂载文件之间没有回退读取。
5. 旧条目按用途拆出非秘密参数，在受控迁移进程内逐键写入新条目，核对已发布版本、审批与引用，验证业务可解析后切换配置。旧引用在切换窗口结束前保留。不要导出明文或把配置 JSON 原封装进一个键。

## 运营端口

同进程身份宿主经网关运营受众和管理员复核提供 `/api/integrations/vault`。平台域使用独立运营身份，租户域仅接受当前租户管理员，租户取自受信上下文。读取仅返回元数据。所有 POST 必须携带 GUID 格式的 `Idempotency-Key`，一次操作固定一个键。

| 方法及相对路径 | 语义 |
| --- | --- |
| `GET entries` | 本域可见条目元数据，无明文读、复制密文和任意回滚端口 |
| `POST entries/{entryId}` | 请求含 `purpose, displayName, reason, changes[{key,expectedVersion,value}]`。新增键版本为 0，其他键带当前发布版本。返回本次版本表 |
| `POST entries/{entryId}/recover` | 原操作号核对持久回执。202 表示仍缺值，使用原操作号和原输入重试。已收齐则原子发布 |
| `PUT bindings` | `reference, consumer, slot, bound` 登记或解除已审批引用。平台路径 `secretRef://platform/vault/<purpose>/<entryId>/<KEY>`，租户域用 `secretRef://tenant/vault/...` 相对引用。调用前先登记，业务切换完成后再解绑旧键 |
| `POST entries/{entryId}/delete` | 带 `reason`。有引用拒绝，零引用才进入 Deleting，逐键删除后保留 Deleted 墓碑 |

目录先在锁内记录 Pending 意图。此阶段用主密钥保护整批输入的校验值，重试须保持经办人、原因、键、版本和值一致。发布时清除校验值，已完成的操作号只返回原回执。退役旧主密钥前先完成对应的在途操作。每次密文变更与其操作回执同事务，按域、路径、操作号和期望版本复核。全部回执就绪后同一目录事务切到 Active。未完成时按已发布版本读，不能从密文最新版本推断结果。轮换后上一版最多可用 24 小时，下一次轮换会提前结束交接。挂载或审批缺失、回执冲突、超时、审计不可用时拒绝越权或过期读取。

实现见 `src/Kun.Configuration.Secrets/Vault*.cs` 和 `hosts/Kun.Platform.Host/PlatformVault*.cs`。真实数据库测试见 `VaultDirectoryTests`，生产宿主、网关、登录和脱敏验证见 `PlatformVaultTests`。
