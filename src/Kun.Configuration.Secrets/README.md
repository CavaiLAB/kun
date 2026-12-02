# 密钥解析与可写密钥库

本目录是 Config seam 的密钥 Provider，Definition 在 `Kun.Configuration.Abstractions`。表面包含文件存储、公开引用解析、声明与审批策略、访问审计端口，以及可写密钥库的服务端（S1-CFG-010 的第一步：写入、轮换、删除端口，缺省的加密表后端，访问审计，见下面「可写密钥库」）；不包含模型可调用的明文读取工具，也还没有管理接口。默认随 `platform` 的 `qian.config` / `qian.config.apollo` 装配，也可在独立宿主使用。完整代码安装和私有 NuGet 锁步发布仍由 SDK/CLI 任务交付；当前不能声称 `qian add` 已完成代码安装。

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

S1-CFG-010 的服务端一半（已有）：按引用写入、轮换、删除，缺省后端是平台自带的加密表，每次访问记审计。`Kun.Platform.Host` 还没有装配它，平台上现在还不能用。管理接口、写侧的授权、国密 SM4 与企业版后端（[S1-CFG-011](../../pm/tasks/S1-CFG-011.md)）、密钥管理服务的对接都还没有做（规划）；复核留下的加固在 [S1-CFG-012](../../pm/tasks/S1-CFG-012.md)，上线前的审计压力在 [S1-CFG-013](../../pm/tasks/S1-CFG-013.md)。依据是 [ADR-007](../../docs/adr/ADR-007-config-center-apollo.md) §11 与需求文档 13.7 节。

### 端口

写入端口是 Definition 里的 `ISecretStore`，调用方只拿到引用与版本号（`SecretVersion`），拿值要显式经解析器 `ResolveAsync`：

- `WriteAsync`：引用还没有值时写入版本 1，已有值报 `CONFLICT`。
- `RotateAsync`：删掉原来的行、写入新版本（版本号加一），库里每个引用只有当前一行；可带 `expectedVersion`，与当前版本不符报 `CONFLICT`；引用没有值报 `SECRET_NOT_FOUND`。旧版本不保留，需求文档 13.7 节说的旧版本过渡窗口这一步没有做。
- `DeleteAsync`：删掉这个引用（硬删除），返回是否删了东西。

`EncryptedSecretStore.ForHost(caller, tenantContext)` 返回绑定调用方与租户的端口。`caller` 只作审计里的主体，不授予权限：这是可信宿主 API，不能绑定为 HTTP 或模型入口。租户取自 `tenantContext` 的当前值：有租户时只能写本租户的引用（`secretRef://tenant/db/token`，完整写法里的租户 id 必须是当前租户），没有租户时只能写平台与开发引用；开发引用另要 `AllowDevelopmentReferences`。单个值 1 字节到 64 KiB，路径最长 512 个字符。

`EncryptedSecretStore` 与 `ISecretMasterKey` 的实例都不能登记进组件看得见的服务：拿到写入端口就能轮换同一租户里任意路径的密钥，拿到主密钥对象就等于拿到解包的口子。写侧的授权（谁能写哪个引用）、按用户隔离与审计里的「代谁做」，由调用它的可信组件负责，这一步都没有做。

### 加密

一张表 `plugin_qian_config_secrets.secret_versions`，每个引用一行：平台与开发引用的 `tenant_id` 为空，租户引用写租户 id。信封加密：每个版本一把随机数据密钥，用选定的算法加密值；数据密钥由主密钥（`ISecretMasterKey`）包裹后存进同一行，行里记着主密钥编号与算法名，主密钥不进库。值与数据密钥两层都把租户、scope、路径、版本号与算法作关联数据：把行挪到别的租户、路径或版本，或者换成别的行的材料，都解不开，报 `SECRET_INTEGRITY_FAILED`；行里的算法名或主密钥编号不是已配置的，报 `SECRET_UNAVAILABLE`。库被整个拿走而主密钥不在时读不出明文。

- 算法：`ISecretCipher`，缺省 `SecretCiphers.Aes256Gcm`（AES-256-GCM，32 字节密钥、12 字节随机数、16 字节标签）。`EncryptedSecretStoreOptions.Cipher` 选新写入与轮换用的算法，读时按行里的算法名取，AES-256-GCM 始终能读；SM4 等别的算法按这个接口另加，本包不带。
- 包裹格式（格式 1）：格式字节、算法名（带长度）、32 字节随机盐、随机数、密文、标签。包裹密钥每次用 HKDF-SHA256 从主密钥、随机盐与「固定标签、格式头、上下文」派生，只用一次，不直接拿主密钥加密；格式头与上下文同时作认证加密的附加数据。解包按格式字节与算法名取实现，不认识的一律报 `SECRET_INTEGRITY_FAILED`；以后换包裹算法加新的格式，旧行照旧能读。
- 主密钥：缺省实现 `FileSecretMasterKey(currentKeyId, keyFiles)` 从文件读，集群里是投射成文件的 Kubernetes Secret，单机版是部署者私有目录里的文件。每个编号一个文件（绝对路径），内容只能是 32 字节随机数的 Base64 文本（首尾空白不算），原始字节、口令、十六进制与全零都拒绝；没有缺省值，也不读环境变量。文件要只有属主能读：集群里投射卷设 `defaultMode: 0400`，单机版文件权限只给属主读；代码不查权限位。缺文件、格式不对在构造时报 `CONFIG_BOOTSTRAP_INVALID`。
- 用过的编号内容永远不改，换主密钥只能加新编号。构造时给每个编号记一个校验值（HMAC-SHA256 截断，推不出主密钥），之后每次使用都重新读文件、核对校验值、用完清零；同一编号的内容在运行中变了，这个编号的包裹与解包都报 `SECRET_UNAVAILABLE`，不会悄悄分成两套。进程重启以后以文件当时的内容为准，所以这条规矩要靠运维守住。
- 以后接密钥管理服务，实现 `ISecretMasterKey` 的包裹与解包即可，表不用改。

### 换主密钥

1. 生成新的 32 字节随机数，写成 Base64，挂成新编号的文件，旧编号的文件留着。先把新编号作为非当前编号（只加进 `keyFiles`，`currentKeyId` 不动）发到全部副本；不这样做，滚动重启期间老副本读到新副本用新编号写的行会报 `SECRET_UNAVAILABLE`。
2. 全部副本都认得新编号以后，再把 `currentKeyId` 改成新编号、重新装配。之后的写入与轮换用新主密钥，旧记录仍按行里的编号用旧主密钥解。
3. 调 `RewrapAsync(caller)` 处理平台与开发引用；租户的行受 RLS 限制，要在每个租户的上下文里各调一次 `RewrapAsync(caller, tenantContext)`。它只把数据密钥改用新主密钥包裹，密文不动、值不经手；每把密钥一个事务，成功、失败各记审计。某一把解不开时记失败审计、跳过它接着处理，返回 `SecretRewrapResult`（重新包裹与失败的个数）；失败的修好以后重跑。
4. 撤下旧编号以前，用迁移连接调 `SecretStoreStorage.CountRowsByKeyIdAsync(connection)` 确认旧编号的行数为 0。它跨租户数整张表，要求连接能绕过行级安全（超级用户或 BYPASSRLS），不能时直接报错、不返回 0；只看各租户的 `RewrapAsync` 返回值不够。

### 并发、审计与错误

- 同一引用的写入、轮换、删除与重新包裹按引用串行（PostgreSQL 事务级 advisory lock），唯一索引兜底；多个副本共用一个库时版本连续、不重不漏。不同引用互不等待。
- 写入、轮换、删除、重新包裹各记一笔审计，失败也记（结果是错误码）；解析由解析器记。审计先于提交：审计写不进去时整笔回滚，报 `SECRET_UNAVAILABLE`。事务里的活做完以后，审计与提交不再受调用方取消影响。记录不含值与密钥。引用解析得了就记规范引用（被拒的也记，事后看得出想动哪一把），解析不了或路径超长才记占位符 `[invalid-reference]`。进现有审计链用 `Kun.Configuration.Platform` 的 `SecretAuditChainObserver`：带租户的进该租户的链，平台与开发引用进平台链。
- 错误只带错误码：`SECRET_REFERENCE_INVALID`、`SECRET_ACCESS_DENIED`、`SECRET_NOT_FOUND`、`SECRET_UNAVAILABLE`、`SECRET_INTEGRITY_FAILED`、`CONFLICT`、`INPUT_INVALID`。数据库与密码学异常的原文（可能含 SQL 片段）不带出来。本库不记日志；`SecretValue`、`WrappedSecretKey`、`FileSecretMasterKey` 打印出来都是脱敏的形式。

### 已知限制

- 某个引用登记了挂载绑定时，往库里写或轮换同一个引用会成功，但解析仍读挂载文件。
- 平台引用放在库里时，带租户的请求里读不到（库按会话收窄到当前租户或平台）；挂载绑定的平台引用不受这个限制。
- 有库写权限的人可以把保存过的旧行放回去：关联数据相同、主密钥还配着就解得开。解析审计带版本号，事后看得出来，这一步没有防；删了重写的引用版本号也会从 1 重新起。

### 宿主装配

1. 迁移：部署时用有建 schema 权限的独立连接调 `SecretStoreStorage.MigrateAsync(connection, tenantRole, platformRole)`，可以重复执行。它建 schema、表、索引与 RLS 策略，只给两个登录授权（SELECT、INSERT、DELETE 与 `key_id`、`wrapped_key` 两列的 UPDATE，重新包裹用）；两个受限登录（LOGIN、NOINHERIT、不属于任何角色）与口令由部署方建和管，在线的密钥库不执行 DDL。
2. NativeData：登记两条绑定，租户绑定用租户登录，平台绑定用平台登录；表声明写 `SecretStoreStorage.Schema`、`Table`，守卫策略 `GuardPolicy`，期望表达式 `ExpectedGuard(tenantRole, platformRole)`，NativeData 挂载与开会话时逐字核对。
3. 构造 `EncryptedSecretStore(owner, options, masterKey, observer)`：`owner` 返回挂在 global、能注入 NativeData 的可信组件上下文（平台会话以它作调用方）；`observer` 用 `SecretAuditChainObserver`，没有审计不能写。
4. 交给解析器：`SecretResolverOptions.Store = store`。挂载文件与密钥库并存：同一引用登记了 `SecretBinding` 时从挂载文件读，没有登记时才查密钥库，权限（声明与审批取交集、租户、开发引用开关）与审计照旧。不配 `Store` 时行为与以前相同，没有绑定的引用一律拒绝。只用密钥库时 `MountRoot` 仍要指向一个存在的目录，空目录即可。

## 配置扫描

`SecretSafety` 同时用于 Apollo 候选快照与 [CI 工具](../../tools/Kun.Configuration.Secrets.Tool/README.md)。Schema 的 `x-qian-sensitive: true`（兼容旧 `sensitive: true`）只接受合法公开引用。支持本地 `$ref`、属性、模式属性、数组和组合/条件分支；各分支敏感标记保守取并集。外部或无法解释的 Schema 引用报错，不静默跳过。它不是完整 JSON Schema 验证器。

模式属性的键按 ECMA-262 不带标志的语义解释，即 JSON Schema 2020-12 的规定：`\d`、`\w` 只认 ASCII，`\s` 为 ECMA-262 的空白与行终止符。判定与配置键一样不区分大小写：与键名相等（OrdinalIgnoreCase）的任一写法能匹配就算匹配，所以 `Endpoints:Legacy_billing` 同样落在 `^legacy_` 下。只接受各方言含义相同的写法，规则见 [共享内部源文件](../Common/README.md)。词边界、内联选项、Unicode 属性、环视、反向引用等不支持的写法，以及语法错误、超出规模上限的写法和匹配超时，都报 `CONFIG_SECRET_SCHEMA_INVALID`，不会跳过敏感标记。

键名含各方言判断不同的字符（换行、只有 ECMA-262 算作空白的字符、U+0130、代理项），且所在对象声明了模式属性时，不按模式取舍，整体按敏感处理，只接受合法引用。匹配用 .NET NonBacktracking 引擎，线性时间；同一模式在进程内复用编译实例，最多缓存 128 个，超出时清空重建，失败的模式不进缓存。单次匹配超时 1 秒。

即使没有 Schema，敏感键名、JWT/私钥形状、含凭据的 URL/连接字符串、疑似高熵值也会拒绝；诊断仅含规则与位置。启发式扫描不能证明任意字符串都不含秘密，插件仍须正确标注敏感属性。普通参数、无凭据 URL、规范引用和带 `sha256:` 前缀的摘要可以通过。Apollo 的默认检查不能由额外宿主校验回调关闭；K8s Secret 文件作为高优先级秘密来源，不纳入 Apollo 非敏感快照。

配置分工见 [配置开发与运行手册](../../docs/ops/configuration-runbook.md)。本任务不替代后续审计链、审批持久化、Schema 自动收集或完整 platform 的联调验收。
