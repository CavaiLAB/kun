# Kun.Tenancy

租户主档目录与严格上下文传播 Provider；Definition 为 Kun.Tenancy.Abstractions。权威设计为 ADR-004、PRD §7.3；主档、开通、运营接口、状态、配置与配额分别按 S1-TEN-001/003/006/002/004 验收。

## 组件与表面

本包提供主档上下文与持久化实现。租户入口与传播器位于 Kun.MultiTenancy，gRPC 适配器位于 Kun.Grpc。TenancyPlugin 消费 Data、提供 Tenancy 服务键，目录挂在 global scope，供 Identity 等可信服务读取最小投影；不把联系方式、管理员、连接凭据或完整租户列表暴露给匿名调用方。按名称分页列出主档的 `ListAsync` 同样只给可信服务；身份服务的企业名称搜索（缺省关闭，只回自己配了企业单点登录连接器的企业的名称与租户号，见 [Identity Server](../Kun.Identity.Server/README.md)「登录方式的后台配置」）是它对匿名调用方唯一的出口。物理 schema 遵循 Data 的插件命名规则，使用 plugin_qian_tenancy。

默认目标为 platform profile。管理员维护已由 S1-TEN-010 交付（见下文）；权益授予（S1-TEN-015）、拆分部署下的 Identity 联调（S1-IDP-012）和 qian add tenancy（S1-RT-040）尚未完成（包已随 0.1.0 发到 GitHub Packages，R93）。plugins/qian.tenancy 已去掉 x-skeleton（R144 ③）：平台镜像预装、经[平台生产宿主](../../hosts/Kun.Platform.Host/README.md)装配是它的安装与启动路径（S1-DEP-009），独立宿主经 qian add 安装仍待 S1-RT-040。主档目录先提供稳定端口，避免 Identity 登录前查目录依赖尚未创建的 Membership。

## 主档存储

租户 UUID 由服务端生成，code 为 1 至 64 位小写 ASCII 字母数字；name 非空且最多 200 字符。当前只允许 row 隔离，新建状态为 pending；不会在创建目录记录时冒充已完成管理员开户或激活。code 与 isolation 不在编辑 DTO 中，EF 持久化后也拒绝变更。唯一索引处理跨宿主同号竞争，过期编辑由 Data/Kun 的 xmin 并发令牌拒绝。

主档是租户控制面全局目录，不承载业务行。内部写入由平台运营服务与 HTTP 门面消费，运营入口须经过真实平台超管旁路与审计。tenant_admins 只保存 Membership UUID 指针，一租户一行，继承 Data 强制租户过滤与 RLS；Membership、密码和自然人内容归 Identity。管理员指针的开户编排属于 S1-TEN-003，不在目录写入时跨插件直写身份表。

## 上下文与传播

只复用 Kun.Core.MultiTenancy.ITenantContext，默认实现为已修复并正式发布的 Kun AsyncLocalTenantContext；Provider 不安装第二个上下文，也不改变宿主已有选择。

TenantRequestBoundary 在宿主完成令牌认证后读取主身份中唯一的 tenant_id，并校验 D 格式的非空 UUID；缺失、重复、非法值、与现有范围冲突均返回 UNAUTHENTICATED，X-Tenant-Id 不参与解析。调用结束或异常时释放范围。平台运营主体没有租户，必须走独立的运营授权入口，不能由本边界回退为 default 租户。

TenantContextPropagator 从当前上下文写入 JSON 信封/作业参数或文本元数据。消费端显式传入从认证令牌或受保护调度记录获得的 authorizedTenantId，传播字段必须与之相同，且不得覆盖当前不同租户范围。该参数不能取自同一未受信消息，集成事件消费端是唯一的例外（见下文）。传播器本身不认证消息来源，不代替完整事件信封校验，也不允许缺失/null 平台消息进入租户业务入口。重复 tenant_id 保留并拒绝，不能先转字典而丢掉重复项。

集成事件消费端的例外（R122）：消费端没有独立于消息的令牌，S1 也不签名信封。Kun.EventBus.RabbitMQ 订阅器传入的 carrier 是信封原文，authorizedTenantId 是解析、校验后且与 AMQP 头 tenant_id 核对一致的信封租户，只能近似满足「不能取自同一输入」。传播器在这里提供缺失、重复、不一致与租户冲突的 fail-closed 判定，不提供独立授权；订阅器在它返回后再核对当前租户等于信封租户，不等即拒绝。信任根是 broker 的连接认证与发布端 Outbox 写入端：发布端的 tenant_id 由 Kun.EventBus 的信封写入端取自 Kun ITenantContext，不经传播器 Write。残余风险是持有 broker 发布凭据的服务能伪造任意租户的事件，是否签名信封另行决定。

平台级事件（信封 tenant_id 为 null，如 lifecycle.plugin.activated.v1）不经传播器，也不另设通道。它们与租户事件同走 qian.events，按 subject 进各订阅队列。订阅默认拒绝，转入死信（原因 platform_event）；只有显式 acceptPlatformEvents 的订阅派发，派发时不开租户作用域，handler 内 ITenantContext 为空。不另建平台 exchange 的理由：exchange 或队列不是信任边界，持有 broker 发布凭据的服务能发往任何 exchange，真正的闸门是订阅级显式放行与不开租户作用域。这一口径由 S1-EVT-004 定，产品负责人 2026-10-23 确认。

profile 宿主是否登记传播器（S1-EVT-004，产品负责人 2026-10-23 确认）：组合包含 qian.tenancy 的 profile 宿主接事件订阅器时登记 ITenantContextPropagator（Kun.MultiTenancy 的 TenantContextPropagator），与参考宿主一致，生产宿主与 gRPC、作业共用同一份判定。目前装 qian.events 的只有 platform 与 identity，两者都含 qian.tenancy。不装 qian.tenancy 的订阅宿主走订阅器的 Kun ITenantContext.BeginScope 回退分支，判定与传播器相同，见 [Kun.EventBus.EntityFrameworkCore「租户回灌」](../Kun.EventBus.EntityFrameworkCore/README.md#租户回灌)。

TenantGrpcClientInterceptor 从当前上下文为四类 RPC 写入 tenant_id，不覆盖调用方已有的冲突或重复字段，也不修改可复用的原始 Metadata。TenantGrpcServerInterceptor 在宿主 JWT 验签后比较 claim 与元数据，再进入业务处理器；unary、服务端流、客户端流和双向流都使用同一边界。拒绝时返回 gRPC Unauthenticated，并在 qian-error-bin 二进制 trailer 中附带由 ErrorCatalog 生成的冻结 ErrorDetail JSON。宿主仍须配置认证和标准 HTTP 错误管道，适配器不自行签发令牌。

独立模式可以使用宿主实现的 ITenantContext，但必须支持可释放的 BeginScope；多租户入口没有 SingleTenant/default 隐式回退。

## 验证与剩余验收

使用共用 PostgreSQL 16 fixture 和受限应用角色验证真实目录写入、两宿主同号竞争、编辑冲突、租户过滤与原生 SQL RLS；通过真实 Data/Runtime/Tenancy 插件装载验证目录生命周期。HTTP 边界单元测试使用已认证 ClaimsPrincipal 测试宿主管道；另有真实 Kestrel、JwtBearer 验签与受 RLS 约束的应用角色集成测试：A 的令牌请求 B 的记录 id 与不存在的 id 一样返回 404，X-Tenant-Id 不能切换租户，无令牌、缺 tenant_id 或签名被篡改的请求在处理器之前被拒。两类测试都不代表真实 Kun.Identity.Server 的签发或管理员登录。JSON/元数据序列化往返验证通用传播逻辑；另外已用真实 Kestrel HTTP/2 与 gRPC 客户端验证四种 RPC、双租户并发、24 组非法入口和错误详情。测试令牌由临时 RSA 密钥签发并经 JwtBearer 完整验签，这是传输适配器集成测试，不代表已完成真实 Kun.Identity.Server 的签发/管理员登录验收。事件消费端已由 Kun.EventBus.RabbitMQ 订阅器接通（S1-EVT-002，口径见上文 R122）；作业执行器尚未接通。

按裁决 R81，TEN-001 的验收收口为上述 HTTP 租户边界、gRPC 对端传播与「目标租户不经请求体」：运营后台页面归 TEN-005，管理员登录归 IDP-003，事件消费端回灌归 EVT-002，作业执行器归 SCH-002。HTTP 运营接口已由 S1-TEN-006 发布：Kun.Tenancy.AspNetCore.MapKunTenancy(source) 提供 GET/POST /api/tenancy/tenants、PUT /api/tenancy/tenants/{id}，source 返回 global qian.tenancy 的实际上下文；宿主须排除这组路由的 TenantRequestBoundary，并配置 JwtBearer、ICurrentUser 与 ErrorDetail 管道。平台主体经 ISuperadminBypass 放行后写平台审计链 bypass=superadmin；租户主体 403，无凭据 401。状态迁移、开户编排、租户设置分别归 TEN-002/003/004；不以目录基础实现关闭这些任务。

## 命令执行入口

TenancyPlugin 已在 SDK 的真实 command/dispatching 上登记租户策略，按已验证主体的租户 UUID 查询主档，只有 active/trial 可进入业务；pending/grace/suspended 和未知租户拒绝。此处不实施租户激活或到期调度，不代替尚未完成的生命周期和身份会话吊销。真实 CRM 命令已覆盖冻结拒绝及双租户并发。

能力目录可经 ITenantDirectory.GetByIdAsync 读取已验证主体的租户主档，复用命令策略的 active/trial 状态边界；该内部端口未增加匿名查询或管理写接口。

## 开通编排（S1-TEN-003）

TenancyPlugin 额外提供 `TenantProvisioning.Key` 的 `ITenantProvisioning`。`ProvisionAsync(CreateTenant, TenantAdministrator, actor)` 以租户号和不可变输入判定同一请求；不同输入返回 CONFLICT。可信运营面授权后可调用 `RetryAsync(id, actor)` 续跑，或 `GetStepsAsync` 读取诊断；这些内部端口只接受无租户上下文，不能直接映射无授权 HTTP。目录基础功能仍只依赖 Data；开通运行时必须能解析 Registry、Lifecycle 与 Authz 的授予端口，缺失即失败。

`tenant_provision_steps` 受租户过滤和 RLS 保护。步骤为主档（同事务保存输入和成功标记）、Kun Shared 开户器与 GUC/RLS 校验、逐组件 Lifecycle.ProvisionAsync、tenant/provisioned、Membership、管理员指针、tenant.owner 授予、通知。每步独立提交，同一租户由 PostgreSQL 会话锁串行化，进程退出后锁释放；成功步骤不再执行，running/failed 按稳定幂等键重试。组件级仍使用 Lifecycle 的独立步骤表。步骤原因只保存稳定码，不保存上游异常内容。

管理员输入含已有或待 Identity 确认的 Membership UUID 与主体 ID；指针存在不代表成员已能登录。Identity/Notify 通过 `TenantProvisioning.MembershipKey` / `NotificationKey` 的可选端口提供适配器，缺席时分别保存 skipped 和 identity_unavailable / notify_unavailable；后续续跑重新解析端口，仅补未成功步骤。初始授权通过 `Kun.Authorization.Rbac.Abstractions.ITenantRoleGrant`，不引用 Authz Provider 或跨插件写表。

真库用例验证第三步失败后的续跑、平台组件和参考应用的 lifecycle_runs、管理员指针与初始授权、缺席端口的 skipped，以及重复请求的幂等。

S1-DEC-023 经产品负责人批准：全局组件配置 `initializationCapabilities` 是初始化能力精确许可清单，缺省为空、不接受通配符，不能由请求体或租户 patch 增加。只有真实开通编排在派发 tenant/provisioned 时签发进程内作用域凭据（寿命等于本次事件派发，没有按时间自动过期），绑定生产方上下文、目标租户、真实操作者和能力清单；SDK 的实际 hook 适配器只消费一次，每次调用再绑定请求类型与权限点。普通 Invoke/Send 不签发凭据；嵌套重入、重复消费、越租户及派发结束后逃逸的异步任务均拒绝。只接受 read/write 能力，拒绝 destructive/external。业务入口继续拒绝 pending，开户初始化通过专用凭据判定，Kun PermissionBehavior 与三项 command/dispatching 策略仍执行，初始化的身份及权限判定来自绑定凭据，不查询普通 RBAC；业务事务与同事务审计仍执行，审计 channel=hook、actor 为真实平台操作者。该执行快照不是登录令牌或 Membership，不写入 Identity。

## 平台运营 HTTP（S1-TEN-006）

POST 复用 CreateTenant，Administrator 为必填管理员指针，id 由服务端生成；调用真实开通编排，返回 201、pending 与当前 Revision。GET 返回按 code 排序的分页 items（skip 默认 0、take 默认 50、最多 100）。PUT 复用 UpdateTenant，只按路径目标写主档，过期 expectedRevision 返回 409 CONFLICT，未知目标 404 NOT_FOUND；tenantId、tenant_id、id 及不可编辑的 code/isolation 字段均在反序列化时拒绝为 400 BAD_REQUEST。运营 DTO 不包含联系方式或数据库凭据。

权限目录位于 plugins/qian.tenancy/metadata/permissions.json，Authz 必须实际登记该目录且配置专用平台登录，Audit 必须配置独立平台链角色。运营端点使用 PlatformHttpContract 标注构建契约归属，不走只接受租户的 PluginEnabledMiddleware；每次请求仍核对实际 qian.tenancy 上下文与超管旁路。IHttpContractSource 从实际端点生成 contracts/http-v1.openapi.json，经真实 oasdiff 与 OpenApiContractPlugin 准入；该构建描述不会出现在租户可见契约聚合里。TEN-005 页面与 S1-GW-001 探针可消费上述已发布接口，尚不表示相关任务已验收。

## 状态机与到期扫描（S1-TEN-002）

pending 可激活为 trial/active；有效期到期由扫描迁移到 grace；suspend 记录当前 S1 状态，resume 恢复原状态。重复同目标操作不重写状态或再发集成事件；非法迁移返回 409 TENANCY_STATE_CONFLICT。POST /api/tenancy/tenants/{id}:activate、:suspend、:resume 与 GET /api/tenancy/meta/state-machine 复用运营超管旁路。审批使用 TenantLifecycle.Approving 的进程内 serial 事件，无监听器放行、任一 false 否决，不加入 hooks.json 矩阵。监听器不得递归请求同一租户迁移。purge 只在元数据保留 S3 的 destructive + humanOnly 描述，不发布执行入口；humanOnly 按 R52 是 agent.expose=false。

主档创建、激活、冻结、恢复、到期分别在同一数据库事务发出 tenant.created/activated/suspended/resumed/expired.v1；宿主必须在唯一的 Kun 事件登记与 Mediator 登记中调用 RegisterTenancyEvents、AddKunTenancyEvents，并装配 AddKunEvents。缺少领域事件处理器时保存回滚，不会留无事件的状态。状态迁移端点的审计口径为授权旁路的平台链记录 + 同事务 Outbox 事件，不另写租户链状态审计；meta/state-machine 也仅允许平台主体通过同一超管授权读取。tenant.created.v1 与开通的进程内 tenant/provisioned 分工不变。

qian.tenancy/tenant.scan-expired 是真实运行时能力（幂等，按 R107 设置 agent.expose=false，不派生为模型工具；服务主体不受 humanOnly 限制），只接受 global qian.tenancy 或 qian.scheduler 的可信调用，输入为 idempotencyKey 与 limit（1–1000，默认100），拒绝请求体租户字段；扫描平台审计以 job 通道记录服务操作者；每次尝试以同一 attempt、idempotencyKey、TraceId 关联 started 与 success/failure/cancelled 记录，成功记录含 expired 数量。失败可能已完成部分租户迁移，未完成的租户可安全重扫，失败记录不虚报 expired=0。开始审计失败时扫描不执行；收尾审计使用独立 5 秒期限，审计服务本身故障时记录结构化错误日志，不覆盖扫描原异常或已完成结果。每次只处理 active/trial 且 valid_until 已过的租户；重复扫描不新增状态事件。到期业务命令立即403，能力目录按现有过滤语义返回空集合。调度器准点触发、登录与会话吊销仍归 SCH-002、IDP-003/004。

## 设置读模型与配额（S1-TEN-004）

ITenantSettings.Get<T>(pluginId, key) 返回 ValueTask，读取当前可信租户的实际 Registry 合成配置；key 支持点或冒号路径。租户配置是 scope_patches 的 config 整体替换，不建立 TenantSetting 表、不逐字段混入旧租户配置。没有覆盖时读取全局条目；缺失键经 Config seam 按 pluginId:key 回退平台配置源（可由 Apollo 提供），仍缺失返回 default。缓存键含租户前缀、最长1秒且有容量上限；真实 registry/entry-mounted 事件立即失效当前宿主缓存，跨宿主通过数据库监听与有界缓存收敛，源宿主退出不影响持久值。

GET/PUT /api/tenancy/tenants/{id}/settings/{plugin} 使用同一平台超管授权与旁路审计。PUT 仅接受 scopes 含 tenant 且已挂载的唯一组件条目，复用 IRegistryService.MountAsync：同一 configSchema、JSON Pointer 错误、expectedRevision 并发与 registry.scope.mounted.v1 事务；应用成功后追加 settings.write 成功审计，只有配置哈希、组件、条目和修订，不记录配置原文。若这条补充审计追加失败，写入和 registry.scope.mounted.v1 已提交，仍返回 200 与已保存修订，结构化日志 Kun.Tenancy.AuditCompletion / 1002 告警（仅能力、租户、资源、结果、TraceId、AuditId、异常类型）。客户端以返回修订继续编辑，旧 expectedRevision 的重试仍返回 409；不能将补充审计故障当成业务写入失败。前置超管授权审计失败仍拒绝操作；配置提交前的校验和并发冲突照常返回错误。读取与注册表授权管理视图中的 config 来自同一合成器。发布 OpenAPI 对 JsonElement 的布尔 Schema 做等价对象展开，以兼容锁定的读取器，default/examples 的实例值保持原样。

主档 quotas 保存 TenantQuotas（users=null 为无限额），CreateTenant/UpdateTenant 支持设置，GET /api/tenancy/tenants/{id}/quota 返回 limits、usersUsed、usageAvailable。Identity 未提供 TenantSettings.UserCounterKey 的 ITenantUserCounter 时，usersUsed=null、usageAvailable=false，不报告成零。ITenantQuota.EnsureCanAddUserAsync 接受服务端统计与已验证成员类别，普通成员和租户管理员计入，平台超管不计；满额复用既有 AuthzErrors.CardinalityUserLimit 原对象（422 CARDINALITY_USER_LIMIT，参数 limit），不重定义全局错误码。计数锁、成员写入同事务与登录消费分别归 IDP-003/006。

真实验收使用两个独立宿主、两个 Runtime 和受限 PG 角色，写实际 Audit 组件配置后另一宿主在5秒内读到，并与 GET /api/registry/scopes/{scopeKey}/entries 的 config 相同；也验证非法值指针、过期修订、global-only 组件拒绝、Config 默认值回退与配额规则。Identity 尚缺，因此用真实可挂载组件验证通用配置链路，不伪造 Identity、登录或成员统计。完整租户可用六步见 TEN-004 的测试与任务日志。

## 开户部署配置与诊断（S1-TEN-007）

`qian.tenancy` 只挂载在 global；租户配置读写是它提供的服务，不意味着把 Tenancy Provider 再挂到 tenant scope。base 组合包同时声明 `resolver` 与 `initializationCapabilities`。`resolver` 确认当前实现的严格生产边界：`mode` 只接受 `production`，`allowHeaderFallback` 只接受 `false`，省略时保持同样的行为；其它值在 Schema 与 Apply 拒绝，不提供开发模式或请求头兜底。租户仍只来自验签后的 `tenant_id`。

在部署的 tenancy 条目 config 中填写 `initializationCapabilities: ["qian.sample.crm/customer.list"]` 可为具体开户 hook 授权，默认是空数组。参考 CRM 宿主从 `Tenancy:InitializationCapabilities` 配置节传入相同清单；配置生效不需要测试代码卸载重挂载。声明式 profile 仍经共同合成器传递该 config，派生配置目录与实际 Apply 一致。

生产装配前置：所有 `policy.tier=system` 组件必须已有 Lifecycle 的 Active 修订；缺少修订会在 `03:components` 及对应 `03:component:<id>` 子步失败，补齐制品后重试。`qian.authz` 的默认角色监听优先级为 1000，组件 hook 桥接为 0，角色先于组件 hook 创建，不依赖挂载先后。

一次派发中每个初始化能力只能被消费一次；若两组 hooks 引用同一能力，第二次会返回 `AUTHZ_DENIED`，步骤停在 `04:provisioned`。排查时检查该事件的所有 matcher 命中组及 handler 到能力的映射，合并重复引用后再重试；反复重试不会改变一次性语义。并发消费、嵌套 Begin/Enter、重复 Claim、作用域关闭后的逃逸执行均拒绝。

按 R105，九个单例服务键为 `TenancyProvisioning`、`TenancyMembershipProvisioner`、`TenancyProvisionedNotifier`、`TenancyOperations`、`TenancyLifecycle`、`TenancySettings`、`TenancySettingsOperations`、`TenancyQuota`、`TenancyUserCounter`；S1-TEN-010 按同一命名规则新增 `TenancyAdministration`（管理员维护）。消费者使用 Definition 的现有静态字段，字段签名没有改变；未发布旧键不保留别名。`AuthzTenantRoleGrant` 也已按 S1-RT-033 改为单段键，开户编排继续通过 `TenantRoleGrant.Key` 解析。

standalone 组合包移除从未被运行时消费的 `resolver.mode: single-tenant` 占位配置；独立宿主仍显式选择自己的 `ITenantContext` / SingleTenant 实现，不能以配置字符串切换可信租户边界。各 profile 的现有 Tenancy 配置均经实际 Apply 回归。

## 运营 HTTP 契约与宿主（S1-TEN-008）

`POST /api/tenancy/tenants` 的 Location 指向同一平台授权路径下的 `GET /api/tenancy/tenants/{id}`；未知目标统一404。创建请求的 administrator 必填且不可为null，isolation本期只接受row；列表skip≥0，take为1..100（默认50）。实际端点发布上述约束及400/401/403/404/409的ErrorDetail响应，快照使用缩进JSON。

运营入口的组装样例是 [TenantOperationsHost](../../samples/Kun.Sample.Crm/TenantOperationsHost.cs)，由真实Kestrel/JwtBearer托管，复用已经装配的Runtime、Data、Authz和Audit。它与CRM业务入口是独立宿主，不装TenantRequestBoundary；平台主体没有tenant_id，不能经过业务边界再回退成平台。JwtBearer设置MapInboundClaims=false，ICurrentUser只从验签后的SecurityToken建立快照，使用Kun的PrincipalClaims读取并比对sub、tenant_id和principal_kind；请求体、请求头和令牌角色不能授予平台权限。

S1-GW-001探针应接入这个运营宿主的监听地址和平台issuer/audience/签名公钥，使用真实平台超管令牌；不能把只开放机器业务请求的CrmCommandApplication地址当作运营入口。生产启动方提供每次解析global qian.tenancy的source函数和完整TokenValidationParameters，装齐Registry/Lifecycle的实际制品、Authz权限目录/专用平台登录及Audit平台链后，再运行TenantOperationsHost.Build(...).RunAsync()。集成测试直接启动同一Host工厂；本任务不声称Identity签发或集群部署已交付。

匿名、租户主体、非超管及请求绑定/创建必填项/隔离值/分页校验的400/401/403不写成功旁路审计；成功授权的每次调用恰有一条bypass=superadmin，payload.permission为本次权限点。按R97，授权后的业务校验仍可失败（例如设置configSchema不合格），已发生的授权审计保留，不能删除审计链记录或伪装为业务写入成功。运营旁路拒绝原因只进入结构化日志（Reason、Subject、Permission），响应仍是统一AUTHZ_DENIED。

OpenAPI请求租户字段门禁放在契约测试：解析全部本地$ref并遍历所有请求schema（含PUT），按RT-020的tenant-field词表拒绝任意层级tenant/tenantId/tenant_id/tenant-id；变异用例对4个请求体分别注入字段，保证不是只检查引用文本。真实oasdiff/OpenApiContractPlugin对删除PUT、改响应字段类型分别拒绝且Pointer指向该契约。PlatformHttpContract端点不进入租户GetDocumentAsync，即使额外携带业务绑定也先排除。x-qian-permission仍按R105等S1-AZ-004的生成器交付。

## 契约首次发布收口（S1-TEN-011）

R113 的处理顺序固定为：认证及平台主体检查 → 请求绑定与输入校验 → 组件上下文核对 → 超管旁路与审计 → 执行。绑定与入口校验失败不进入审计；非超管平台主体也可能先收到 400，因为这一步不读取租户数据。授权后的业务校验仍按 R97 保留已有授权审计。DTO 的 JsonRequired/DisallowNull/AllowedValues/Range 是导出契约的声明，不能假定 ASP.NET 自动运行所有标注；创建必填项由入口检查，分页与筛选调用同一参数标注校验，主档名称和租户号由 Provider 校验。tenant_principal、context_mismatch 与旁路拒绝原因只进结构化日志，不暴露在响应里。

列表增加可选 status（五种租户状态）和 keyword（租户号或名称，最长 200），按 code、id 稳定排序；total 与当前页在同一 RepeatableRead 快照读取，空页仍保留总数。百分号、下划线和反斜杠按字面量搜索。状态机元数据的实际 Document 不变，响应 Schema 来自 Definition 嵌入资源；主档校验失败保持 INPUT_INVALID/400，补逐字段错误码与 JSON Pointer。名称长度的服务端历史口径是 UTF-16 单元数（String.Length），标准 maxLength 声明是其 Unicode 字符数上界，超出服务端单元数的补充字符输入仍由同一 400/pointer 拒绝；本次不改变接受范围。

运营列表（S1-TEN-018）由 `ITenantOperations.OverviewAsync` 提供，`GET /api/tenancy/tenants` 改用它，响应只增不减。
- 每行在主档字段之外带 createdAt、validUntil、usersLimit（来自配额）、usersUsed 与 administratorName。
- 用量经身份侧 `TenancyUserCounter` 在目标租户上下文里统计；管理员名取当前指针所指成员的显示名。
- 身份组件缺席、没有指针或成员已清除时，这两列为 null，不报 0，也不让整页失败。
- counts 给出全部与五种状态的条数，随 keyword 收窄、不随 status 变化，与当前页、total 读自同一 RepeatableRead 快照。
- 用量与管理员名逐行取，单页至多 100 行。

契约门禁的词表、递归遍历和示例跳过规则统一由 TenantInputContract 提供，能力编译器与 HTTP 契约测试共用。请求体嵌套字段、参数名称及参数 schema 都纳入扫描，本地引用有循环守卫；example/examples/default/const/enum 中的实例数据不当成字段定义。输入的非空写入约束不再改变响应的可空读取类型。

开户失败先通过 ITenantProvisioning.GetStepsAsync 或步骤表查看 04:provisioned 的 Reason，再核对配置清单与实际能力元数据。二次 Enter、能力不在 initializationCapabilities、destructive/external 三种拒绝对外都是 AUTHZ_DENIED，分别核对本次已消费能力、清单的精确能力 ID、sideEffect。高风险能力在消费一次性槽位之前被拒；改为合法元数据后同一派发仍只能成功消费一次。

契约发布前必须带齐已有服务端校验约束并通过真实端点与快照一致性测试。S1-DEC-025 只允许在 qian.tenancy 从未进入平台契约仓库时纠偏一次；后续 v1 收窄必须走 v2，并提供 R33 的别名、Deprecation 和 successor-version Link。TEN-005 消费 TEN-011 统一快照，不再另改同一 v1 基线。

## 管理员维护（S1-TEN-010）

运营入口新增五个操作，同在 `MapKunTenancy` 里，沿用 R113 的处理顺序与超管旁路审计，权限点为 `qian.tenancy:admin:<action>`（read / create / assign / reset-credential）：

- `POST /api/tenancy/admin-accounts:lookup`：按手机号、邮箱或用户名查找可任管理员的账号。标识放请求体，不进 URL 与访问日志；不存在、已清除、具备平台访问资格或只靠外部身份登录（见下文）的都是 404。
- `POST /api/tenancy/admin-accounts`：经 `IIdentityAccounts.CreatePersonAsync` 新建自然人，一个登录标识加初始密码，下次登录强制改密，不建成员。运营新建账号的手机号、邮箱按未验证保存，用这样的账号开户或更换管理员时要带初始密码（见下文「指定账号的初始密码」）。
- `GET/PUT /api/tenancy/tenants/{id}/admins`：读取与替换租户管理员。S1 单管理员（Q12），`items` 恰好一项，契约写明 `minItems` / `maxItems` 为 1；多管理员属于以后放宽。
- `POST /api/tenancy/tenants/{id}/admins/{membershipId}:reset-password`：重置当前管理员的密码。

**指定账号的初始密码（R163）**：开户请求的 `administrator` 与更换管理员请求的 `items[0]` 都有可选字段 `initialPassword`，按账号的情况处理（位置分别是 `#/administrator/…` 与 `#/items/0/…`）：

- 账号有手机号或邮箱且全部经本人验证：不重置，也不收初始密码，给了返回 400 `INPUT_INVALID`（`VALUE_NOT_ALLOWED`，位置 `initialPassword`）。
- 账号设有密码、但联系方式没有全部经本人验证（例如运营新建的账号）：初始密码必填，缺了返回 400（`REQUIRED`）。给了就先经 `IIdentityAccounts.ResetPasswordAsync` 把密码重置为它，并解除该账号在各租户的全部外部身份绑定（`PasswordReset.UnlinkExternalIdentities`）：下次登录强制改密，既有会话与此前发出的登录票据失效。之后才建成员、授 `tenant.owner`。
- 只靠外部身份登录、没有密码也没有经本人验证的联系方式的账号（连接器首登建出的）不能被指定：查找返回 404，开户与更换返回 400（位置 `subjectId`）。
- 重置写审计并带上账号：更换管理员时记在该租户的链上（`qian.tenancy/admin.reset-password`，载荷带 `subjectId` 与 `designation: true`），开户时记在平台链上（租户还没建成）。
- 开户时这一步由 `ITenantAdministration.PrepareAdministratorAsync(request, actor)` 在开通编排之前做：先做开户请求的校验，租户号已被别的开户占用时返回 409（同一开户请求的重试照常放行）；再判账号资格，平台身份、停用或锁定的账号返回 400；都通过才重置。账号不存在或身份组件缺席时不判定，交给开通编排。
- 初始密码按密码策略校验，错误位置换成上面两个字段。它只在运营入口用掉：开通编排不接受它（给了返回 400），保存的开户输入里也没有它。
- 重置先于建成员。之后的步骤失败（如满额）时重置不回退，用同一个初始密码重试即可收敛。
- 运营页面在这样的账号上多出初始密码一栏，提示写明外部身份登录的绑定一并解除；抽屉里刚新建的账号沿用刚设的初始密码，不再询问。

**设定凭据的权限（R165）**：运营端为已有账号设定凭据的入口统一要求 `qian.tenancy:admin:reset-credential`。重置管理员密码本就用这个权限点；开户与更换管理员的请求带 `initialPassword` 时，同样要它：

- 本操作的权限点（`tenant:create` / `admin:assign`）放行之后，再经同一个超管旁路判定 reset-credential，两项都放行才执行。旁路资源分别是 `tenancy/tenants` 与 `tenancy/tenants/{id}/admins`。
- 缺这项权限返回 403 `AUTHZ_DENIED`，`pointer` 指向请求里的初始密码字段（`#/administrator/initialPassword` 或 `#/items/0/initialPassword`）。此时什么都还没执行：不设密码、不解除绑定、不建租户、不换管理员。开户入口的这次判定在 `PrepareAdministratorAsync` 之前。
- 放行与其它旁路放行一样，在平台链上留一条 `bypass=superadmin` 记录，`payload.permission` 为 reset-credential；拒绝原因只进结构化日志。
- 不带 `initialPassword` 的请求不受影响。新建账号（`admin:create`）设的是新账号的初始密码，不在此列。
- 运营页面收到这种 403 时，在开户与更换管理员的抽屉里提示还需要这项权限。

账号、成员与凭据都经 qian.identity 的端口读写，本组件只改 `tenant_admins` 指针。`ITenantAdministration` 由 TenancyPlugin 提供（服务键 `TenancyAdministration`）；身份组件缺席时这组接口返回 404。响应只有掩码标识，原值与密码不出身份组件。身份组件给出的错误位置换成运营请求体的字段，例如 `#/initialPassword`、`#/newPassword`、`#/identifier`。

替换按「新管理员成员 → 新 tenant.owner → 撤销原管理员的 tenant.owner 与管理员标志 → 改指针 → 租户链补 admin.assign」的顺序执行。每步幂等、指针最后才改，中途失败用同一请求重试即可收敛。它与开通续跑共用同一把租户会话锁；开通第 05–07 步没有全部成功时返回 409，先续跑开通。

- 新成员经身份组件的计数锁与配额判定，满额返回 422 `CARDINALITY_USER_LIMIT`，此时成员、授权与指针都没改（需要初始密码时，账号的密码已按上文重置）；已是成员的人不占新名额。
- 建立或绑定成员用 `IIdentityAccounts.CreateMembershipAsync`，不用开户的 `ITenantMembershipProvisioner`：后者要求调用方先给成员 ID，替换为已在租户内的成员会冲突。两者走同一把计数锁与配额判定。
- 原管理员保留成员身份与其它角色，会话不吊销；授权变更照常递增 identity_revision（PRD 13.3.3）。
- 平台身份、停用或锁定的账号与只靠外部身份登录的账号不能被指定，返回 400，pointer `#/items/0/subjectId`。

重置只对当前管理员：路径里的成员 ID 须等于指针，否则 404，免得借任一租户的路径重置任意自然人的密码。重置经 `IIdentityAccounts.ResetPasswordAsync`：旧密码立即失效，下次登录强制改密，该自然人的全部会话吊销。自然人全局唯一，他在其它租户的登录也随之改变。租户链补 admin.reset-password，只记成员指针，不含密码。

权限风险表里重置的动作叫 `reset-credential`：组件表面的明文扫描把以 password 结尾的键当敏感字段，`risk` 里不能出现 `reset-password` 键。路由与审计能力名仍用 reset-password。状态机元数据新增 assign-admin、reset-admin-password 两个动作：`agent.expose=false` 即 humanOnly，`requiresConfirmation=true`（R52）。运营入口本就只收人类平台用户，页面据元数据二次确认。

超管旁路审计记的是放行决定：放行后才得出的 404、409、422 同样在平台链上留有记录（R97）；入口校验失败的 400 没有。

## 本租户摘要（S1-TEN-021）

`GET /api/tenancy/tenants/{id}/summary` 是本组件唯一给租户主体用的接口，供外壳首页显示试用提示、开通引导与企业信息。它同在 `MapKunTenancy` 里，但不走超管旁路：

- 只收同一租户的人类用户：令牌里的租户须与路径一致，主体类型为 user 且不带 Agent 委托。
- 平台主体（超管与否）读租户仍走上面的运营接口，有旁路审计，这里一律 403。
- 其它租户的成员、Agent 与服务主体也是 403，且不区分目标租户是否存在。无凭据 401。
- 拒绝原因只写结构化日志 Kun.Tenancy.Summary / 1002，不进响应。

处理器按已验证令牌进入该租户上下文，再调 `ITenantSummaries.CurrentAsync`（服务键 `TenancySummary`）。端口只认当前租户上下文，没有就是未认证，不能按参数读别的租户。

返回 id、code、name、status、validUntil、usersLimit、usersUsed 与 administratorName，口径与运营列表的同名列一致：

- 用量经身份侧计数端口统计，端口缺席为 null。
- 管理员名取指针所指成员的显示名。

令牌与路径一致但主档不存在时 404。响应 `Cache-Control: private, no-store`。

## 清单入口与代码派生

`plugins/qian.tenancy/.qian-plugin/plugin.json` 的稳定入口是 `TenancyComponent`，允许 global scope，依赖 `Data`，提供 租户目录、设置、运营、管理员维护、本租户摘要、配额、状态机、开户与 `CommandTenancy`。固定委托无参 `TenancyPlugin`。扫描到期租户的工具由实现共用的静态 `TenantExpiryCapability.Definition` 派生；可执行绑定属于 SDK 能力协议，不伪装成普通服务键。

入口的 `Inject`、独立服务声明与 `ComponentConfiguration.Schema` 是清单代码字段及配置 Schema 的来源；通过 `qian-plugin sync` 更新组件目录，再用 `check` 验证漂移。元数据补齐不替代 `qian add` 的真实安装验收：清单已去掉 `x-skeleton`（R144 ③），安装路径是平台镜像预装，启动证据是[平台生产宿主](../../hosts/Kun.Platform.Host/README.md)的 profile 装配与集成测试；`qian add` 独立安装另见 S1-RT-040。
