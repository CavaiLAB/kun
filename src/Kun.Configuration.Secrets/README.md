# 密钥解析与可写密钥库

本目录是 Config seam 的密钥 Provider，Definition 在 `Kun.Configuration.Abstractions`。表面包含文件存储、公开引用解析、声明与审批策略、访问审计端口，以及可写密钥库的服务端（S1-CFG-010 的第一步：写入、轮换、删除端口，缺省的加密表后端，访问审计，见下面「可写密钥库」）；不包含模型可调用的明文读取工具，也还没有管理接口。默认随 `platform` 的 `kun.config` / `kun.config.apollo` 装配，也可在独立宿主使用。完整代码安装和私有 NuGet 锁步发布仍由 SDK/CLI 任务交付；当前不能声称 `kun add` 已完成代码安装。

## 引用与存储

公开引用遵循组件模型 v2：`secretRef://platform/pg/password`、`secretRef://tenant/t-001/db/token`、`secretRef://tenant/db/token`、`secretRef://dev/app/token`。租户相对引用按调用时真实 `ITenantContext` 解析，完整引用也必须匹配同一租户。`dev` 默认关闭，需开发宿主显式开启。

可信引导通过 `SecretBinding` 把公开引用映射到 `KubernetesSecretLocation`。低层兼容 `secretRef://k8s/namespace/name#key` 定位，文件布局为 `<MountRoot>/<namespace>/<Secret>/<key>`；该形式不能作为组件公开引用绕过权限。缺文件返回 `SECRET_NOT_FOUND`，无授权返回 `SECRET_ACCESS_DENIED`，读取或审计失败返回 `SECRET_UNAVAILABLE`，均不携带原值或物理路径。

每次使用重新打开文件，支持 Kubernetes 投射卷的 `..data` 原子符号链接轮换。不缓存密钥值，不使用 `subPath` 挂载。根目录不能自身为符号链接，所有解析后的目标必须留在受信任根内。根应由宿主只读挂载：这不是对拥有挂载写权限或同进程任意代码执行能力的隔离沙箱。单文件最大 1 MiB，空文件拒绝；二进制凭据可使用字节接口。

## 权限与生命周期

`policy.permissions.secrets` 的条目是 `{ "name": "oss/*", "scope": "platform" }`。`name` 支持精确路径或末尾 `/*` 前缀，`scope` 为 platform、tenant、dev。可信宿主分别提供从清单取得的 `Declared` 和审批记录中的 `Approved`，两者取交集，声明本身不授予权限。tenant 的匹配路径不含租户 id；租户身份另外检查，不能以通配符跨租户。

`AddKunSecrets(options)` 登记工厂，宿主必须显式登记 `ISecretAccessObserver`。没有审计接收端时不能解析；写入失败时不返回已读值。访问记录只含调用方、规范引用、租户、是否放行、结果、操作与版本号；生产接收端由审计 Provider 持久化，不以空日志器冒充审计链。解析前后及审计完成后均检查插件仍活动、Config 服务仍可见、租户未变化。缓存的解析器不能跨插件卸载继续使用。

插件使用 `ctx.ResolveSecretAsync(reference)`；独立可信宿主可用工厂 `ForHost(policyId, tenantContext)`。工厂、策略和文件存储均属可信宿主 API，不能绑定为 HTTP/模型入口，不能让请求选择 policyId。原生同进程插件本身不是安全沙箱；受限插件须经平台执行边界调用。策略与绑定在工厂构造时复制，审批变更需重新装配工厂；不从运行中请求扩大授权。

`SecretValue` 默认打印脱敏，JSON 序列化拒绝。使用 `using` 及时释放；对象自有字节缓冲会归零。`RevealUtf8()` 是给真实客户端调用的显式出口，调用方创建的字符串无法保证清零，禁止写入配置导出、日志、事件、模型消息或数据库。异步消费者必须在使用结束后再释放值。

## 可写密钥库

S1-CFG-010 的服务端一半（已有）：按引用写入、轮换、删除，缺省后端是平台自带的加密表，每次访问记审计。`Kun.Platform.Host` 还没有装配它，平台上现在还不能用。管理接口、写侧的授权、国密 SM4 与企业版后端（[S1-CFG-011](../../pm/tasks/S1-CFG-011.md)）、密钥管理服务的对接都还没有做（规划）；版本保护、主密钥登记与挂载互斥见 [S1-CFG-012](../../pm/tasks/S1-CFG-012.md)，上线前的审计压力在 [S1-CFG-013](../../pm/tasks/S1-CFG-013.md)。依据是 [ADR-007](../../docs/adr/ADR-007-config-center-apollo.md) §11 与需求文档 13.7 节。

### 端口

写入端口是 Definition 里的 `ISecretStore`，调用方只拿到引用与版本号（`SecretVersion`），拿值要显式经解析器 `ResolveAsync`：

- `WriteAsync` 第一次写入版本 1。删除后重建使用更高的版本，已有值返回 `CONFLICT`。
- `RotateAsync` 校验可选的 `expectedVersion`，新值生效时删除旧值。连接器代持令牌一律使用此入口。
- 管理凭据的 `RotateWithGraceAsync` 可为上一版本指定大于零、至多 24 小时的交接期限。只有 `ResolveVersionAsync` 能按版本读取仍在窗口内的值。普通解析始终只取当前版。期限按数据库时钟计算，精度一微秒。过期即收回读取权限，下一次轮换或删除时清除对应密文。
- `DeleteAsync` 删除本引用所有版本的密文并保留受保护的版本水位，返回是否实际删除。

`EncryptedSecretStore.ForHost(caller, tenantContext)` 返回绑定调用方与租户的端口。`caller` 只作审计里的主体，不授予权限：这是可信宿主 API，不能绑定为 HTTP 或模型入口。租户取自 `tenantContext` 的当前值：有租户时只能写本租户的引用（`secretRef://tenant/db/token`，完整写法里的租户 id 必须是当前租户），没有租户时只能写平台与开发引用；开发引用另要 `AllowDevelopmentReferences`。单个值 1 字节到 64 KiB，路径最长 512 个字符。

`EncryptedSecretStore` 与 `ISecretMasterKey` 的实例都不能登记进组件看得见的服务：拿到写入端口就能轮换同一租户里任意路径的密钥，拿到主密钥对象就等于拿到解包的口子。写侧的授权（谁能写哪个引用）、按用户隔离与审计里的「代谁做」，由调用它的可信组件负责，这一步都没有做。

### 加密

密文表 `plugin_kun_config_secrets.secret_versions` 保存当前版本与显式保留的上一版本：平台与开发引用的 `tenant_id` 为空，租户引用写租户 id。信封加密：每个版本一把随机数据密钥，用选定的算法加密值；数据密钥由主密钥（`ISecretMasterKey`）包裹后存进同一行，行里记着主密钥编号与算法名，主密钥不进库。值与数据密钥两层都把租户、scope、路径、版本号与算法作关联数据：把行挪到别的租户、路径或版本，或者换成别的行的材料，都解不开，报 `SECRET_INTEGRITY_FAILED`；行里的算法名或主密钥编号不是已配置的，报 `SECRET_UNAVAILABLE`。库被整个拿走而主密钥不在时读不出明文。

- 算法：`ISecretCipher`，缺省 `SecretCiphers.Aes256Gcm`（AES-256-GCM，32 字节密钥、12 字节随机数、16 字节标签）。`EncryptedSecretStoreOptions.Cipher` 选新写入与轮换用的算法，读时按行里的算法名取，AES-256-GCM 始终能读；SM4 等别的算法按这个接口另加，本包不带。
- 包裹格式（格式 1）：格式字节、算法名（带长度）、32 字节随机盐、随机数、密文、标签。包裹密钥每次用 HKDF-SHA256 从主密钥、随机盐与「固定标签、格式头、上下文」派生，只用一次，不直接拿主密钥加密；格式头与上下文同时作认证加密的附加数据。解包按格式字节与算法名取实现，格式损坏报 `SECRET_INTEGRITY_FAILED`，合法但本副本未配置的算法报 `SECRET_UNAVAILABLE`；以后换包裹算法加新的格式，旧行照旧能读。
- 主密钥：缺省实现 `FileSecretMasterKey(currentKeyId, keyFiles)` 从文件读，集群里是投射成文件的 Kubernetes Secret，单机版是部署者私有目录里的文件。每个编号一个文件（绝对路径），内容只能是 32 字节随机数的 Base64 文本（首尾空白不算），原始字节、口令、十六进制与全零都拒绝；没有缺省值，也不读环境变量。文件要只有属主能读：集群里投射卷设 `defaultMode: 0400`，集群通过 `FileSecretMasterKey.FromProjectedVolume` 强制 0400，单机接受 0400、0600。每次校验已打开的文件句柄，支持投射卷原子换链。Windows 单机检查属主和文件读取 ACL。缺文件、格式不对在构造时报 `CONFIG_BOOTSTRAP_INVALID`。
- 主密钥编号不可复用。文件在同一进程内每次使用时重新打开并比对。跨重启由迁移角色持久登记加密检查值，在线角色只有读取权限。每次加密、解密和重新包裹均核验编号，引用全部删除后登记仍保留。
- 以后接密钥管理服务，实现 `ISecretMasterKey` 的包裹与解包即可，表不用改。

### 换主密钥

1. 生成新的 32 字节随机数，写成 Base64，挂成新编号的文件，旧编号的文件留着。先把新编号作为非当前编号（只加进 `keyFiles`，`currentKeyId` 不动）发到全部副本；不这样做，滚动重启期间老副本读到新副本用新编号写的行会报 `SECRET_UNAVAILABLE`。
2. 部署侧先用 `RegisterMasterKeyAsync` 核验并登记新编号。全部副本都认得新编号以后，再把 `currentKeyId` 改成新编号、重新装配。之后的写入与轮换用新主密钥，旧记录仍按行里的编号用旧主密钥解。
3. 调 `RewrapAsync(caller)` 处理平台与开发引用；租户的行受 RLS 限制，要在每个租户的上下文里各调一次 `RewrapAsync(caller, tenantContext)`。它只把数据密钥改用新主密钥包裹，密文不动、值不经手；每把密钥一个事务，成功、失败各记审计。某一把解不开时记失败审计、跳过它接着处理，返回 `SecretRewrapResult`（重新包裹与失败的个数）；失败的修好以后重跑。
4. 撤下旧编号以前，用迁移连接调 `SecretStoreStorage.CountRowsByKeyIdAsync(connection)` 确认旧编号的行数为 0。它跨租户数整张表，要求连接能绕过行级安全（超级用户或 BYPASSRLS），不能时直接报错、不返回 0；只看各租户的 `RewrapAsync` 返回值不够。

### 并发、审计与错误

- 同一引用的写入、轮换、删除与重新包裹按引用串行（PostgreSQL 事务级 advisory lock），唯一索引兜底；多个副本共用一个库时版本连续、不重不漏。不同引用互不等待。
- 写入、轮换、删除、重新包裹各记一笔审计，失败也记（结果是错误码）；解析由解析器记。审计先于提交：审计写不进去时整笔回滚，报 `SECRET_UNAVAILABLE`。事务里的活做完以后，审计与提交不再受调用方取消影响。记录不含值与密钥。引用解析得了就记规范引用（被拒的也记，事后看得出想动哪一把），解析不了或路径超长才记占位符 `[invalid-reference]`。进现有审计链用 `Kun.Configuration.Platform` 的 `SecretAuditChainObserver`：带租户的进该租户的链，平台与开发引用进平台链。
- 错误只带错误码：`SECRET_REFERENCE_INVALID`、`SECRET_ACCESS_DENIED`、`SECRET_NOT_FOUND`、`SECRET_UNAVAILABLE`、`SECRET_INTEGRITY_FAILED`、`CONFLICT`、`INPUT_INVALID`。数据库与密码学异常的原文（可能含 SQL 片段）不带出来。本库不记日志；`SecretValue`、`WrappedSecretKey`、`FileSecretMasterKey` 打印出来都是脱敏的形式。

### 升级与边界

- 首次升级先排空旧版本写副本。迁移为旧库中当前密文登记水位，旧行仍用原有关联数据解密。之后的写入只接受第二版信封，从旧库删除过的第一版密文不能重新作为新密文读出。升级前已经硬删除且没有外部历史的引用无法从旧库还原历史版本号。受限数据库角色不能改写水位、主密钥检查值或挂载登记；整库和备份的回滚需要部署方另行校验。
- 数据库行中不规范的路径在重新包裹时记为 `[invalid-reference]` 并跳过。绑定租户与环境租户不一致时，实际租户（没有租户时为平台）的审计链记录拒绝和占位符，不包含另一租户的引用。
- 切换挂载先从旧后端迁移并删除引用。用 `ConfigureMountedReferencesAsync` 设置完整挂载引用集合，有密文冲突时回滚。所有副本在使用对应后端时核验数据库中的配置指纹。旧配置会返回 `SECRET_UNAVAILABLE`。使用同一份挂载清单装配 `EncryptedSecretStoreOptions.MountedReferences` 与解析器的 `Bindings`。

### 宿主装配

1. 迁移：部署时用有建 schema 权限并能绕过行级安全的独立迁移连接调 `SecretStoreStorage.MigrateAsync(connection, tenantRole, platformRole)`，可以重复执行。它建 schema、表、索引与 RLS 策略，只给两个登录授权（SELECT、INSERT、DELETE 与 `key_id`、`wrapped_key` 两列的 UPDATE，重新包裹用）；两个受限登录（LOGIN、NOINHERIT、不属于任何角色）与口令由部署方建和管，在线的密钥库不执行 DDL。用 `RegisterMasterKeysAsync` 登记或核验所有仍有密文的主密钥编号以及当前编号；每个输入以相应编号为当前编号。缺少任一现存编号或核验失败，保持停写，修正后重跑。旧库首次登记会逐条在内存中验证包裹的数据密钥并清零。
2. NativeData：登记两条绑定，租户绑定用租户登录，平台绑定用平台登录；在 `SecretStoreStorage.Schema` 下声明密文表 `Table`、水位表 `secret_heads` 与操作回执表 `operation_receipts`，守卫策略 `GuardPolicy`，期望表达式 `ExpectedGuard(tenantRole, platformRole)`，NativeData 挂载与开会话时逐字核对。
3. 构造 `EncryptedSecretStore(owner, options, masterKey, observer)`：`owner` 返回挂在 global、能注入 NativeData 的可信组件上下文（平台会话以它作调用方）；`observer` 用 `SecretAuditChainObserver`，没有审计不能写。
4. 交给解析器：`SecretResolverOptions.Store = store`。挂载文件与密钥库并存：离线登记、写端与解析端的挂载清单必须一致，已登记的引用只能从挂载文件读，权限（声明与审批取交集、租户、开发引用开关）与审计照旧。不配 `Store` 时行为与以前相同，没有绑定的引用一律拒绝。只用密钥库时 `MountRoot` 仍要指向一个存在的目录，空目录即可。

## 配置扫描

`SecretSafety` 同时用于 Apollo 候选快照与 [CI 工具](../../tools/Kun.Configuration.Secrets.Tool/README.md)。Schema 的 `x-kun-sensitive: true`（兼容旧 `sensitive: true`）只接受合法公开引用。支持本地 `$ref`、属性、模式属性、数组和组合/条件分支；各分支敏感标记保守取并集。外部或无法解释的 Schema 引用报错，不静默跳过。它不是完整 JSON Schema 验证器。

模式属性的键按 ECMA-262 不带标志的语义解释，即 JSON Schema 2020-12 的规定：`\d`、`\w` 只认 ASCII，`\s` 为 ECMA-262 的空白与行终止符。判定与配置键一样不区分大小写：与键名相等（OrdinalIgnoreCase）的任一写法能匹配就算匹配，所以 `Endpoints:Legacy_billing` 同样落在 `^legacy_` 下。只接受各方言含义相同的写法，规则见 [共享内部源文件](../Common/README.md)。词边界、内联选项、Unicode 属性、环视、反向引用等不支持的写法，以及语法错误、超出规模上限的写法和匹配超时，都报 `CONFIG_SECRET_SCHEMA_INVALID`，不会跳过敏感标记。

键名含各方言判断不同的字符（换行、只有 ECMA-262 算作空白的字符、U+0130、代理项），且所在对象声明了模式属性时，不按模式取舍，整体按敏感处理，只接受合法引用。匹配用 .NET NonBacktracking 引擎，线性时间；同一模式在进程内复用编译实例，最多缓存 128 个，超出时清空重建，失败的模式不进缓存。单次匹配超时 1 秒。

即使没有 Schema，敏感键名、JWT/私钥形状、含凭据的 URL/连接字符串、疑似高熵值也会拒绝；诊断仅含规则与位置。启发式扫描不能证明任意字符串都不含秘密，插件仍须正确标注敏感属性。普通参数、无凭据 URL、规范引用和带 `sha256:` 前缀的摘要可以通过。Apollo 的默认检查不能由额外宿主校验回调关闭；K8s Secret 文件作为高优先级秘密来源，不纳入 Apollo 非敏感快照。

配置分工见 [配置开发与运行手册](../../docs/ops/configuration-runbook.md)。本任务不替代后续审计链、审批持久化、Schema 自动收集或完整 platform 的联调验收。

独立保险箱的部署、审批、受控引用与跨故障恢复见 [kun.vault](../../plugins/kun.vault/README.md)。
