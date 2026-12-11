# Kun.Identity.Server

身份端口按职责装配。账号与成员开户位于 `Accounts/`，组织与人员目录位于 `Directory/`，连接器登录流程位于 `Connectors/`，连接器代持授权（ADR-025）位于 `Connections/`，会话校验与吊销位于 `Sessions/`。协议处理、HTTP 端点、宿主装配和数据库模型分别位于 `Protocol/`、`Endpoints/`、`Hosting/` 与 `Persistence/`。组件每次挂载独立创建这些服务。

身份 seam 的 Provider：基于 OpenIddict 7.7.2 的协议面（S1-IDP-002）加内置的 Person / Membership 账号模型与统一登录流水线（S1-IDP-003）、会话中心（S1-IDP-004）、连接器登录（S1-IDP-007：统一回调、确认绑定、JIT）与组织目录（S1-IDP-009）。可嵌入独立 ASP.NET Core 宿主，拥有 discovery、JWKS、授权码、token、userinfo、revocation、introspection 和 end_session 协议面，以及账号、凭据、会话与登录审计的持久存储。OpenIddict 是唯一的令牌发行者；Kun 只提供 OIDC 依赖方与 Cookie 原语，不持有业务用户与租户。

## 个人注册和多渠道登录

认证页先请求 `GET /api/identity/login-methods`，读取邮箱注册、邮箱验证码、短信验证码和微信扫码的可用状态，以及按登录方式的后台配置给出的方式列表（见下一节）。从没配过时，网页登录页照旧以账号密码为主。接口使用的字段与返回值见[登录渠道契约](../../contracts/identity/v1/login-channels.openapi.json)，SMTP、短信和小程序凭据配置见[平台宿主说明](../../hosts/Kun.Platform.Host/README.md)。

- **个人注册**。先向邮箱发出注册验证码，再提交用户名、密码、邮箱和验证码。成功后可返回登录。企业成员资格与平台访问权由管理员单独授予。
- **邮件和短信**。验证码发到用户已验证的标识。每次发码绑定客户端、用途和目的地。有效期与重发间隔取响应中的秒数。多副本共享 Redis 和数据保护密钥。
- **微信**。电脑取得小程序码后保留当前浏览器会话。小程序使用 `wx.login` 和用户授权取得的手机号凭证在服务端确认。随后只有发起浏览器能领取结果。微信手机号必须与已有账号的已验证手机号匹配。
- **会话与授权**。各渠道共用账号状态、租户选择、强制改密与审计。桌面写请求均需带防伪令牌；小程序的确认接口独立核验两份微信凭证。浏览器仅在当前流程内存中保留验证码和登录票据。

## 企业组织控制台

- 管理接口挂在 `/api/integrations` 运营路由组。平台超级管理员由授权旁路核验，租户管理员须拥有仍有效的本租户成员身份和管理权限。目录、岗位、成员归属和档案沿用租户作用域与行级安全。
- 邀请链接由发行方地址生成。数据库保存令牌摘要与受数据保护密钥加密的令牌，供运营页面再次复制链接。邀请和审批邮件使用集成中心的 SMTP 连接，验证码优先使用已绑定的注册邮件模板，未绑定时使用同一邮件连接发送。验证码的时效、尝试次数和核销由 Redis 管理。
- 两个公开写接口 `/api/identity/invitations/{token}/send-code` 与 `/apply` 需要防伪令牌。挑战标识、提交申请与登录选择使用现有身份接口的下划线字段名。仅有待审申请时登录返回 `pending_approval` 和不可选择的 `choices`。公开邀请摘要与管理接口使用驼峰字段名。
- `/api/integrations/notifications/stream` 提供管理员 SSE，`/api/identity/invitations/{token}/events` 提供邀请进度 SSE。跨副本通知使用已装配的 Redis Pub/Sub。本地订阅保留进程内通道，通知记录和审批结果可经 HTTP 重读。
- 部署新版本前运行身份库迁移，再启动在线宿主。多副本共享身份数据保护密钥目录和 Redis。


## 企业信息与登录方式的后台配置

S1-IDP-053 / S1-IDP-055。平台超管在集成中心的运营接口下配置当前公司的企业信息档案（`enterprise_profile_config`）以及管理端与客户端两个登录入口的登录方式策略（`login_method_config`），均为单行带修订号的全局文档（修订号 0 表示从没配过）。

- **当前企业信息（`GET` / `PUT /api/integrations/enterprise`）**：保存企业全称、简称、组织代码、所属行业、位图 Logo（只接受 PNG/JPEG/WEBP Data URI 并核对魔数，上限 256 KiB，拒绝 SVG）、管理员联系人与电话、通知邮箱，以及客户端与门户品牌展示名称和欢迎语。公开的 `GET /api/identity/login-methods` 在已配置企业信息时附带脱敏后的 `enterprise` 品牌摘要（不含联系人、电话与通知邮箱）。
- **登录方式与策略设置**：五种方式（`password` 账号密码、`wechat` 微信扫码、`sms` 手机号验证码、`email` 邮箱验证码、`sso` 企业单点登录）的顺序，各自在管理端网页登录页（`web`）与客户端登录窗口（`desktop`）上开不开；邮箱登录后缀策略 `email`（不限制 vs 仅允许指定企业邮箱域名白名单 `allowedDomains`，服务端在发码与验证码登录/注册核验时强制执行）；企业 SSO 的默认企业域名、显示后缀、按企业名称搜索开关与关联企业邮箱域名列表 `sso.emailDomains`（供登录页在邮箱登录识别企业域名后一键分流至 SSO）；微信小程序后台凭据 `wechat`（`enabled`、`appId`、经 DataProtection 加密保存且不回显明文的 `appSecret`、`environmentVersion` 与已绑定微信一键快速登录开关 `quickLoginEnabled`，未在后台配置时自动回退部署配置 `Identity:Channels:Wechat`）；以及用户服务协议与隐私政策的 `https://` 链接。
- **微信小程序快速登录（`wechat_bindings`）**：首次扫码携带 `phone_code` 验证手机号匹配成功后，按 `(app_id, open_id_hash)` 记录单向 SHA-256 摘要（原始 `openid` 不落盘）与已验证手机号标识的绑定；后续扫码在 `quickLoginEnabled` 开启时，小程序仅提交 `scene` 与 `js_code` 即可一键完成确认（未绑定或关闭快登时保留二维码待确认状态并返回 `200 {"status":"phone_required"}` 引导首次授权手机号）。
- **两个入口**：`GET /api/identity/login-methods?client_id=` 按客户端登记的端类型分入口，端类型是 `desktop` 的客户端（平台宿主登记公开客户端时的缺省）用客户端那一列，其余的、不认识的与不给时用网页那一列。代码里不写客户端编号。
- **可用**：账号密码总是可用；微信看部署配置与共享缓存（`WechatSignInHosting.Available`）；手机号、邮箱看集成中心的登录场景有没有绑模板与共享缓存（`CodeAvailabilityAsync(..., "login")`）；企业 SSO 看有没有可用的连接器：对全平台开放的（全局 scope），默认企业域名对应的企业能用的，或者某个能登录的企业自带的（租户 scope）。运行时没有跨 scope 列注册的口子，各企业自带的连接器经租户目录的 `ListAsync` 逐个租户查，结果缓存一分钟，最多看一万个租户。
- **登录页拿到的**：这个入口下可用且打开的方式（`methods`，顺序照设置，第一个是首选），一个都没有时只有 `password`，免得谁都登录不了；`sso` 只在方式里有它时给出，默认企业域名只在它对应的企业能用企业 SSO 时给出；`terms` 只在至少填了一个链接时给出。原来的 `email`、`sms`、`wechat` 三个字段与 `methods` 里有没有对应的方式一致，从没配过时与原来相同；`registration` 不变。
- **开关只管显示**：关掉某种方式只是登录页不显示它，各渠道的接口照旧收请求，不按入口拦。
- **企业名称搜索**：`GET /api/identity/sso/enterprises?q=`。设置里打开了搜索、企业 SSO 在网页或客户端开着时才响应，关着时一律 404，先于限流与参数检查，不区分企业存不存在。关键词去掉首尾空白后 2 到 64 个字；只回名称里含关键词（不区分大小写）、能登录（正常或试用）、自己配了连接器的企业的名称与企业域名，最多 10 个，按名称排序。对全平台开放的连接器不算：登录时各企业照旧看得见它，搜索只认企业自带的，免得有它时打开搜索就能把所有企业的名称试出来。候选来自每分钟扫一遍租户目录记下的「能登录、自带连接器的企业」（最多看一万个企业，与企业 SSO 的可用状态共用这一份），再按名称匹配，名称匹配的企业再多也不漏；返回前按连接器的现状再核一次，企业的停用与改名最多一分钟后反映到搜索里。每个来源地址每分钟 30 次：有 Redis 时各副本共用计数（键里只有地址的摘要），与微信扫码的限流同一写法；Redis 连不上时退回本副本的计数。限流按身份分支看到的来源地址算：放在反向代理后面的部署要配 `Identity:TrustedProxyNetworks` 与 `Identity:ForwardLimit`（见[平台宿主说明](../../hosts/Kun.Platform.Host/README.md)），不然所有人看起来都是代理的地址、共用一份额度，谁都能让搜索对所有人回 429。打开以后，任何打开登录页的人都能搜到自己配了企业 SSO 连接器的企业名称，这是租户目录唯一对匿名调用方的出口。
- **管理接口**：`GET`/`PUT /api/integrations/login-methods`，挂在集成中心的运营端点组里（`MapDeliveryIntegrations`），鉴权、权限点（`kun.identity.server:integration:read` / `write`）与审计都与集成中心相同：只收平台超管，每次放行经 Authz 的超管旁路写一条平台审计（权限点与请求路径，不记设置的内容）。读回设置、每种方式此刻能不能用与不能用的原因（`wechat_not_configured`、`delivery_not_bound`、`cache_unavailable`、`no_connector`），以及默认企业域名对应的企业的状态。写入整份替换，带读取时的 `revision`，对不上回 409 `CONFLICT`（`#/revision`）；不合规回 400 `INPUT_INVALID`，pointer 指到字段。契约是 [login-methods-admin.openapi.json](../../contracts/identity/v1/login-methods-admin.openapi.json)。

## 两种装配方式

- **内置账号模型（默认）**：`new IdentityServerPlugin()`，需要 Data 与 Tenancy 两个组件。身份组件自己提供 `IIdentityAccounts`（账号管理）、`IIdentityDirectory`（组织目录）、`ISignInPipeline`（统一登录流水线）、`IAuthenticatorFactorRegistry`（认证因子注册表），并向 Tenancy 提供 `ITenantMembershipProvisioner`（开通编排第 5 步）与 `ITenantUserCounter`（配额用量）。
- **宿主自带账号服务**：`new IdentityServerPlugin(accounts)`，本组件只承担协议面，账号流水线由宿主负责；此时不提供上面几个端口。

两种方式都只允许 global scope、每环境唯一 issuer；`plugins/kun.identity.server` 的代码字段与配置 Schema 已派生。清单已去掉 `x-skeleton`（R150 ①，R144 ③ 的限定例外）：安装路径是平台镜像预装，平台宿主（`hosts/Kun.Platform.Host`）以 `Identity:InProcess=true` 把本组件并进同一插件树，启动证据是该宿主的装配与同进程集成测试 `PlatformIdentityHostTests`；`kun add identity` 的独立安装验收仍未完成，完整产品入口待外壳接入后再发布。

## 宿主装配顺序（内置账号模型）

1. 注册 Kun 的 `ITenantContext`，`AddKunEventBus(r => r.RegisterIdentityEvents())`、`AddKunMediator(m => m.AddKunIdentityEvents())`、`AddKunEvents()`；登录、锁定、改密事件在账号写入的同一事务里入 Outbox，漏装时保存回滚，不会静默丢事件。
2. 经 `AddKunData` 注册 `IdentityDbContext`（schema `plugin_kun_identity`）。在线角色必须 NOSUPERUSER / NOBYPASSRLS，仅获该 schema 的 DML 权限；迁移由部署迁移任务先运行，在线副本不建表。
3. 建立受信账号 Cookie scheme（默认名 `kun.identity.signin`）和 DataProtection；多副本须共享受保护的密钥。调用 `AddKunIdentityServer(options, environment)`。`options` 里的证书私钥与客户端密钥由宿主从密钥引用加载，不进 profile、日志或仓库。账号策略放在 `options.Accounts`（见下）。
4. 构建应用后先 `UseKunIdentityServer()`，再 `UseAuthentication()`，最后 `MapKunIdentityServer()` 与 `MapKunIdentityAccounts()`。前者含 Kun 错误映射、安全响应头（no-store / nosniff / frame-ancestors none）与组件挂载门禁，卸载后账号接口与协议路径都是 404。托管认证页族时在 `UseKunIdentityServer()` 之后、`UseRouting()` 之前调用 `UseKunIdentityPages(dist)`（S1-YUE-012）：`/login` 下同源托管 `packages/kun-identity-ui` 的构建产物，不带扩展名的页面路由回落入口，HTML `no-store`、`/login/assets/` 带哈希长缓存，全部响应带 `frame-ancestors 'none'`、`Referrer-Policy: no-referrer` 与 `nosniff`；账号 Cookie scheme 的 `LoginPath` 指向 `IdentityPagesHosting.PagesPath`，`Accounts.SelectionPath` 不在 `/login` 下时启动即抛错。生产镜像的接线归 S1-DEP-008。
5. 经 `PluginLoader` 依次挂载 Data、Tenancy，再挂载 `IdentityServerPlugin`；identity 条目的 config 只接收 `issuer`，必须与 `options` 的规范 issuer 一致。
6. 可选：注册 StackExchange.Redis 的 `IConnectionMultiplexer`，会话中心就启用 Redis 索引与吊销墓碑；不注册则完全由 PostgreSQL 承担，行为一致（见「会话中心」）。事件总线配置里再调用 `events.AddKunIdentitySessionHandlers()`，登记 `tenant.suspended.v1` / `tenant.expired.v1` 的处理器。
7. 可选：在 identity 之后挂载连接器组件（如 [Kun.Identity.Connector.Oidc](../Kun.Identity.Connector.Oidc/README.md) 的 `OidcConnectorPlugin`），全局或某个租户的 scope 都可以；它们在自己的上下文里登记到 `Identity.Connectors`，见「连接器登录」。

**与业务宿主同机混合部署**：账号接口在 `/api/identity` 下，协议面在 `/connect`、`/.well-known` 下，登录前没有租户上下文。业务宿主若对 `/api/*` 统一施加「必须已选租户」的边界（Kun 多租户中间件、生产模式拒绝回退租户），须把这三组路由排除在外（单独分支或独立宿主）；CRM 联调测试用 `MapWhen` 分支演示了做法。

## 账号模型

全局表（不适用 RLS；其中 `sessions`、`login_audits`、`login_tickets`、`connector_flows`、`consent_requests` 只带可空的 `tenant_id` 作记录）：`persons`、`person_identifiers`、`password_history`、`clients`、`sessions`、`login_audits`、`login_tickets`、`login_captchas`、`connector_flows`、`consent_requests`（公开客户端的授权确认记录，见「协议与客户端边界」）。租户表（`tenant_id` 列，强制 RLS，只能在对应租户上下文中读写）：`memberships`、`external_identities` 及目录的七张表（见下）。

- **Person** 是全局自然人，`Id` 即令牌的 `sub`，创建后永不改写；换绑标识不改 `sub`。`sub` 用 UUID v7 生成，主键冲突时换号重试，绝不覆盖既有账号；并发创建同一标识只有一个成功。
- **标识**：手机（规范化为 E.164，缺省国家码取 `DefaultPhoneCountryCode`）、邮箱（小写）、用户名（字母开头 3–32 位，不会形似手机或邮箱，所以按语法即可判定类型，无需用户选择）。同一标识同一时刻只属于一个有效 Person（唯一索引加软删除，解绑后释放）。
- **绑定守卫**：解绑最后一个已验证标识、或让账号没有任何标识，返回结构化的 `LAST_VERIFIED_IDENTIFIER`（422）；解绑外部身份若这是账号仅剩的登录方式，返回 `LAST_LOGIN_METHOD`。对外投影只含掩码，手机、邮箱原值不出身份组件。
- **凭据**只存 Argon2id（纯托管实现，PHC 串，成本可调）；密码先 NFKC 规范化，比较常量时间，参数越界或格式残缺的哈希一律视为不匹配；历史保留最近 N 条哈希（含当前），新密码不得与其中任何一条相同；成本参数调高后旧哈希在下一次成功登录时顺带升级。
- **Membership**（person × tenant）：显示名、`is_tenant_administrator`、状态、`profile` 预留（S1 不启用）、成员级修订；租户内账号唯一且创建后不可改。`persons.tenant_ids` 是登录前用的租户索引（登录时无租户上下文，靠它逐租户进入作用域读取），只由建立成员的同一事务维护，不是授权依据。
- **ExternalIdentity** 绑定：同租户 connector × subject 唯一，须显式确认，软删除；连接器登录与确认绑定见下文「连接器登录」。
- **Client** 是宿主可信注册配置的镜像（类型 confidential / public / machine、端类型 `DeviceType`），OpenIddict 应用仍是协议侧事实来源。
- **身份修订**：令牌里的 `identity_revision` = Person 修订 + 成员修订，二者只增不减。任一侧递增之后，带旧修订的令牌都被服务端拒绝（userinfo 与会话校验比对库里的当前值），refresh 换到带新修订的令牌（见「会话中心」）。已建立的会话是否同时吊销，按引起递增的写入分两类：
  - **递增并吊销会话**：本人改密与首次改密、运营重置、本人认领、Person 停用或管理员锁定，在同一事务里递增 Person 修订、吊销该 Person 的全部会话，并作废他未用完的登录票据；运营重置带解除外部身份绑定时，解除了绑定的那个租户事务同样递增并吊销他的全部会话（原因 `password_reset`）。成员停用或锁定递增成员修订，只吊销该成员身份下的会话。
  - **只递增、会话照常**：换绑标识、单个解除外部身份绑定（`UnlinkExternalIdentityAsync`）、Person 或成员恢复为 `active`、目录里恢复已删除的成员、成员归属变更、租户管理员标志变化、授权变更（`BumpIdentityRevisionAsync`）。已建立的会话不吊销：旧令牌失效，refresh 之后照常使用。
  - Person 修订同时是登录流程的依据（成员修订不是）：认证之后 Person 修订变了，不论属于哪一类，建立会话与兑现登录票据都要求重新认证（见「会话中心」）。

## 组织目录

目录作为本组件子模块进入 `identity` profile，无第二个 issuer 或独立插件；`ctx.IdentityDirectory()` 解析 Definition 的 `IdentityDirectory` 服务键。目录表、HTTP 面与操作描述随 Identity Server 同装同卸，`kun add identity` 的完整安装仍沿用文末验收门。

- 表 `organizations`、`org_types`、`positions`、`groups`、`member_relations`、`user_profiles` 与目录修订 `directory_revisions` 全部启用 FORCE RLS 与严格租户守卫。关联外键包含 `tenant_id`，受限应用角色即使知道其他租户的 UUID 也不能建立跨租户关联；迁移新增成员 `(tenant_id, id)` 唯一键，不改已有成员 ID。
- **组织树**：每个租户至多一个根，根深度 1，最大深度 9；类型编码来自本租户字典，名称可修改，已被使用的类型不能删除。组织保存主管成员与责任岗位，责任岗位必须属于该组织并标为责任岗位。更新 `parent_id` 即移动，同一事务内更新整棵子树的 `path` 和深度；把节点放入其后代或导致任一后代超过深度上限时拒绝。
- **岗位树**：同一租户内可维护跨组织父子岗位及责任人，每个组织至多一个默认岗位。移动维护完整岗位子树；更改一个岗位的组织不隐式改变其后代的组织，迁出责任岗位前须先解除原组织的责任岗位引用。删除组织时，若其岗位仍被其他组织的子岗位引用，要求先调整父链，不能级联误删其他组织的岗位。组织/岗位删除检查全部后代的组织归属、岗位归属及主管/责任人，有任何成员就返回 `DIRECTORY_HAS_MEMBERS`（409）。空子树按深度逆序删除，事务失败全部回滚。
- **多归属**：一个成员可加入多个组织、岗位、用户组；每种目标类型至多一个 `is_primary`。`PUT /members/{id}/relations` 原子替换集合，先校验全部目标属于本租户，再替换，不会因其中一项错误丢失旧归属。每次变更递增成员修订。用户组是纯集合，只有空组可删除。所有目录写入使用同一把租户事务锁，删除与归属、互相移动并发时不能形成悬空引用或环。
- **档案**：`user_profiles` 与 Membership 一对一，姓名同步成员显示名，拼音、联系方式、扩展 JSON 与 Person 凭据分开；更新联系方式不修改登录标识和验证状态。电话和邮箱对外仅返回掩码，扩展限 16 KiB JSON 对象，档案接口只向租户管理员开放；不得在扩展里存密码或令牌。普通成员列表只有现有 Membership 投影，不返回档案扩展。
- **状态与删除**：目录入口允许 `active ⇄ disabled → locked`（同态幂等）；锁定后只能经受信任的账号管理端口先解除锁定。目录入口拒绝停用或删除租户管理员，逐项返回 `DIRECTORY_ADMINISTRATOR_PROTECTED`。删除是 `status=disabled` 加 `directory_deleted=true`，账号、档案和历史归属仍保留；普通列表不显示已标记成员，也不计入用户配额（R163）；账号开户或状态入口不能将其意外恢复，只有新增成员按标识恢复原成员（见下一条）。管理员仍可将已标记成员的归属替换为空，解除引用后才能删除空组织。
- **新增成员（S1-IDP-017，R145 / R158 / R163）**：租户管理员经 `POST /members` 或标准能力 `directory.member.add` 给本租户加人。标识只收手机号或用户名，按语法判定，邮箱与其他格式报 `#/identifier`。`initial_password` 必填（缺了报 `REQUIRED`），按密码策略校验，在拿锁之前完成。
  - **名额**：拿到成员计数锁与目录锁（顺序与开户相同）之后按用户配额判定，满额返回 422 `CARDINALITY_USER_LIMIT`，什么都不写。
  - **只新建自然人**：标识没被占用时新建自然人，以初始密码为密码，首次登录必须改密；用户名标识记为已验证，手机号标识不记验证。账号取请求里的 `account`，没给就取用户名（本租户未被占用时）或随机生成；指定的 `account` 已被本租户别的成员占用时返回 409 `ACCOUNT_IN_USE`（`#/account`），先于标识判定（恢复原成员时指定他自己的账号照常放行）。同一事务内发 `directory.member.created.v1`。
  - **标识已被占用**：返回 409 `IDENTIFIER_IN_USE`（位置 `#/identifier`），什么都不写。已有账号的人加入别的租户，等 S3 的邀请链接；这条取代 R145 的「绑定已有自然人」（R163）。
  - **恢复原成员**：唯一的例外是本租户从目录删除的成员，且他的自然人仍可登录（启用、不具备平台资格）。这时按标识恢复原成员：成员 id 与账号不变（请求里给了别的 `account` 返回 400 `VALUE_NOT_ALLOWED`），状态回到 `active`，显示名取这次的值，身份修订递增。他沿用自己的凭据，`initial_password` 不使用、不保存。结果的 `restored` 为 true、`person_created` 为 false，同一事务内发 `directory.member.status_changed.v1`（`deleted` 由 true 变为 false）。恢复后只保留 `tenant.user`（R163）：拿锁之前先经 `ITenantRoleGrant` 撤销他在本租户的其他内置角色（`tenant.owner`、`tenant.admin`、`tenant.developer`），删除前另授的角色由管理员在授权页重新授予；撤销按授权组件的规则（防自锁同样适用）。恢复重新占用名额，满额同样先被拒绝。
  - **初始授权（R158）**：提交身份事务前，身份组件经 `ITenantRoleGrant`（`TenantRoleGrant.Key`，由 `kun.authz` 提供）给成员授予内置角色 `tenant.user`，新建与恢复两条路径相同（恢复时已有的绑定幂等复用）。结果的 `granted_roles` 列出本次授予的角色；授予失败则整笔回滚，可以重试。宿主没装 `kun.authz` 时不授予，`granted_roles` 为空。其他角色由租户管理员在授权页授予（S1-AZ-005）。
- **目录事件（S1-IDP-010）**：组织、岗位的新建 / 修改 / 移动 / 删除与成员的加入、归属变化、状态变化、档案变化发出十二种 `directory.*.v1`（Schema 与发出规则见 `contracts/identity/v1/README.md`），由 `RegisterIdentityEvents` / `AddKunIdentityEvents` 一并登记，嵌入内置账号的宿主不需另外接线。事件挂在每租户一行的目录修订 `directory_revisions` 上：每次有事件的目录写入在同一事务里原子递增修订（行锁持有到提交，并发写入按修订排队），载荷带 `directory_revision`。会递增修订的入口（目录写入、成员状态变更、成员建立与重新启用）都先取同一把租户目录咨询锁，再锁业务行、最后递增修订，修订行只在持有这把锁时被锁住，同租户的这些写入因此整体串行、不会死锁；成员建立先取成员计数锁再取目录锁。事件随会话保存经领域通知写进同一事务的 Outbox；宿主漏装事件处理器时写入回滚而不是静默丢事件。载荷只有 id 与结构字段，不带名称、姓名、账号与联系方式。
- **派生查询（S1-IDP-010，口径由产品负责人 2026-11-11 确认）**：上级链从主岗位（或 `position_id` 指定的本人岗位，不是本人岗位 404）起算，没有主岗位时从主组织起算，都没有则为空；先沿岗位父链向上（不含起点，父岗位在别的组织也照走），每个责任岗位算一级；到顶后从最上层岗位所属组织起逐级取各组织的责任岗位，已出现的岗位跳过。在任指成员启用、未从目录删除，且自然人的平台账号也启用：运营在账号层停用或锁定的人（`SetPersonStatusAsync`），成员状态虽仍是 `active`，也不在任（R154）；错误次数触发的限时锁定不影响在任。责任岗位没有责任人或责任人不在任时照样占一级并给出 `vacancy`（`unassigned` / `inactive`），不返回人。直属主管取主组织（没有时取主岗位所属组织）的主管字段，本人就是主管、未设或主管不在任时逐级向上。部门负责人是责任岗位的现任责任人加组织主管。下属是上级链的反查：`depth=1` 为以我为第 1 级的成员，`depth=n` 为前 n 级，缺省为任一级；只有在任的责任人才有下属。派生查询一次读出本租户的组织与岗位结构在内存里推导，不逐级往返查询。
- **成员检索（S1-IDP-010）**：`q` 去掉首尾空白后 1–64 字，按显示名、账号与档案拼音做忽略大小写的包含匹配，`%`、`_`、`\` 按字面处理，不检索手机号与邮箱；`ids` / `person_ids` 按目录成员 id / 自然人 id 批量查询（可重复，1–100 个且不重复），查不到、别的租户或已删除的 id 直接省略；三者至多给一个。结果仍是 `{items:[DirectoryMember]}`，按账号、成员 id 排序；按 id 批量不分页，这批 id 里的可见成员全部返回（至多 100 条），同时带 `offset` / `limit` 时 400 `INPUT_INVALID`，免得调用方分不清被截断还是查不到；其余检索照常分页。
- **Agent 契约与 SCIM**：目录全部 GET 查询的 OpenAPI 3.1 契约在 `contracts/identity/v1/directory.openapi.json`，每个查询带意图式描述与示例；SCIM 2.0 核心 Schema 与目录映射在 `contracts/scim/v2`（服务由 S3 实现）。
- **会话与事件**：成员状态变更沿用账号服务的事务内吊销 `RevokeSessionRowsAsync`；只吊销该租户成员的会话，同一 Person 在其他租户的会话继续有效。现有会话中心负责在原租户作用域发布 `identity.session_revoked.v1`，HTTP 调用者写入事件 actor。

`MapKunIdentityAccounts()` 同时映射 `/api/directory`。目录读接口要求数据库实时校验通过的本租户成员会话；写入和档案读取要求本租户管理员。平台 Cookie 没有租户 Membership，不能以 `tenant_id` 参数获得目录权限，也不会被合成为租户成员。请求中的租户字段拒绝；租户上下文只由当前会话恢复。写入沿用 JSON 类型、16 KiB 请求体上限和防伪校验；所有响应 no-store，组件卸载后 404。下表路径均相对于 `/api/directory`，字段使用 snake_case。

| 方法与路径 | 作用 |
| --- | --- |
| `GET /org-types`、`PUT /org-types`、`DELETE /org-types/{code}` | 本租户组织类型字典；写入 `{code,name}` |
| `GET /orgs/tree`、`POST /orgs`、`PUT /orgs/{id}`、`DELETE /orgs/{id}` | 组织树（`items[]` 含 parent_id/path/depth）及维护；写入 `{name,type_code,parent_id?,manager_membership_id?,responsible_position_id?}` |
| `GET /positions`、`POST /positions`、`PUT /positions/{id}`、`DELETE /positions/{id}` | 岗位树及维护；写入 `{name,organization_id,parent_id?,is_default?,is_responsible?,responsible_membership_id?}` |
| `GET /groups`、`POST /groups`、`DELETE /groups/{id}` | 纯成员集合；创建 `{name}` |
| `GET /members`、`GET /orgs/{id}/members`、`GET /positions/{id}/holders` | 真实租户成员列表（`items[].membership`）；分页 offset 默认 0、limit 默认 50 且上限 200；组织成员支持 `descendants=true`；`/members` 与组织成员支持关键字 `q`，`/members` 另支持 `ids` / `person_ids` 批量（批量不分页，不能带 `offset` / `limit`） |
| `GET /members/{id}/superiors`、`GET /members/{id}/manager` | 按岗位链的上级责任人序列 `{membership_id,start_position_id?,start_organization_id?,items:[{level,position_id,organization_id,responsible?,vacancy?}]}`（可带 `position_id`）；直属主管 `{membership_id,manager?,source_organization_id?}` |
| `GET /orgs/{id}/head` | 部门负责人 `{organization_id,responsible_position_id?,responsible?,vacancy?,manager?}` |
| `GET /me/subordinates` | 当前成员的下属（上级链反查），`depth` 为正整数、缺省为任一级，分页同成员列表 |
| `GET /members/{id}/relations`、`PUT /members/{id}/relations` | 读取/原子替换 `{items:[{target_type,target_id,is_primary}]}`，目标类型 organization/position/group，最多 100 项 |
| `GET /members/{id}/profile`、`PUT /members/{id}/profile` | 管理员读写档案 `{name,pinyin?,phone?,email?,extensions?}`，读取返回联系方式掩码 |
| `POST /members` | 新增成员 `{identifier,display_name,initial_password,account?}`，回 `{membership,person_created,restored,granted_roles}`；契约见 `contracts/identity/v1/directory-members.openapi.json` |
| `POST /members/{id}/status`、`DELETE /members/{id}` | 按 `{status,reason}` 改状态；删除为禁用+标记，无物理清除路由 |
| `POST /members:disable` | `{membership_ids:[...],reason}`，1–100 个不同成员；逐项独立事务，回 `{status,items[]}`，状态 SUCCESS/PARTIAL_SUCCESS/FAILED，单项带 membership_id/succeeded/error_code |

**标准禁用能力**：`DirectoryDisableCapability` 的真实绑定与静态 `CapabilityContract` 经 `[CapabilitySource]` 派生 `tools/directory.member.disable.json`，权限点同时派生到 `metadata/permissions.json`。目录不会维护另一套可执行操作清单。标准契约为 `write`、`policyHint=confirm`、`idempotent=true`、`agent.expose=true`、`agent.requiresConfirmation=true`，输入 `{idempotencyKey,membershipIds,reason}`，reason 标敏感；输出为同一批量三态结果。`idempotencyKey` 是必填 UUID，主体/租户/会话不属于输入。

通用入口通过既有 `ICapabilityService` 执行和持久回执：相同主体、能力与 Idempotency-Key 的成功响应保留 24 小时，同键同输入直接回放、改输入返回 409，不再次进入业务或写吊销事件。绑定还会重验运行态可见性、当前租户、宿主认证后的 `ICurrentUser`、实际服务端会话与身份修订、真实 `kun.identity.server:member:disable` 权限和租户管理员资格；只有权限而不是 Identity 管理员的用户仍被拒绝。S1 暂不执行 Agent/委托主体，Agent 字段为已冻结的后续调用安全契约。

能力的 audit=true 由已有 Audit 定义端口落实：开始记录失败不执行，收尾有界写完成或失败记录，reason 在计算输入哈希前脱敏；通用入口重放发生在绑定之前，不重复记录审计。执行宿主须提供标准能力目录、受信当前用户、授权与租户审计端口，Identity 不引用这些 Provider。原 `/api/directory/members:disable` Cookie 接口仍由实时管理员校验与防伪保护，复用相同 `DisableMembersAsync` 业务规则，但不是通用回执入口，不宣称有 24 小时重放。

**标准新增能力（S1-IDP-017）**：`DirectoryAddCapability` 同样经 `[CapabilitySource]` 派生 `tools/directory.member.add.json`，权限点 `kun.identity.server:member:create`（中风险）一并派生到 `metadata/permissions.json`；`roles.json` 把它与 `member:disable` 一起给 `tenant.owner` / `tenant.admin`。
- **契约**：`write`、`policyHint=confirm`、`idempotent=true`、`dataClassification=pii`、`agent.expose=false`、`agent.requiresConfirmation=true`。输入含初始密码，按 7.4.1「危险操作 humanOnly」不对 Agent 暴露。
- **输入输出**：输入 `{idempotencyKey,identifier,displayName,initialPassword?,account?}`，initialPassword 标敏感；输出 `{membershipId,personId,account,status,personCreated,grantedRoles}`。错误位置换成能力输入的字段名。
- **回执**：分级为 pii，通用入口的回执不存响应体。同键同输入返回 409 `CAPABILITY_REPLAY_UNAVAILABLE`，不再执行；同键改输入返回 409 `CONFLICT`。
- **守卫**：与禁用能力相同（`DirectoryCapabilityGuard`），依次校验租户作用域、宿主认证后的用户主体、真实权限点、服务端会话与身份修订、租户管理员资格。
- **审计**：HTTP 入口与能力共用 `DirectoryMemberAddition`，在目标租户的审计链写开始、成功或失败记录。actor 是操作人；载荷带成员 id、自然人 id、是否新建与本次授予的角色，不含标识原值、姓名与密码；输入只留脱敏投影的哈希；开始记录写不进去就不执行。能力入口必须有审计端口；HTTP 入口在宿主没挂 Audit 组件时不写审计。
- **平台超管**：没有旁路入口（R158）。平台会话调目录接口照旧被拒，不写入。

物理清除仅在 Definition 的 `DirectoryOperations` 保留 `destructive`、AgentExpose=false（humanOnly）、Executable=false 的安全边界；没有对应 HTTP 操作目录、执行路由、`ExecutableCapabilities` 注册或可调用工具。

## 统一登录流水线

所有登录方式构造同一个 `LoginInput`，走同一条「验证码 → 账号查找 → 限流占位 → 因子验证 → 状态检查 → 身份选择 → 会话签发 → 审计」路径；`FactorId` 缺省为 `password`，其他因子（短信、TOTP）由各自组件经 `IAuthenticatorFactorRegistry` 注册后复用同一条限流、审计与签发路径（同名独占，释放句柄交给 `ctx.Effect`）。

- **一次调用恰好一条 `LoginAudit`**：成功、失败、需要选择、需要改密都是一条；标识只记类型与掩码，sid 只记哈希，不记凭据、验证码或令牌。账号不存在、密码错误、标识格式非法对外是同一个 `INVALID_CREDENTIALS`；账号状态（停用、租户不可登录、无可用身份、MFA 不可用）只在凭据验证通过之后才暴露。账号不存在时也做一次等价成本的哈希，响应时间不泄露账号是否存在。
- **限流占位在先、验证在后**：每次验证前在行锁内先占用一次尝试，所以并发猜测不会在计数落库前各自验证一遍；达到阈值那次尝试起账号进入锁定（`Lock`，固定时长）或累进延时（`Delay`，起始延时每越线一次翻倍，封顶）；锁定期间连正确密码也不验证，`Retry-After` 给出剩余秒数。阈值那次尝试若密码输对，账号不被锁定，失败计数清零，不发锁定事件；`identity.locked.v1` 只在越过阈值且验证确认失败之后发一次。管理员置为 `locked` 的账号只能由管理员解锁。
- **强制改密**：初始密码（或运营重置，默认）账号登录后得到 5 分钟的一次性改密票据，改密成功前没有任何会话；改密令牌不能当选择令牌用，弱密码与复用被拒时票据保留可重试；改密成功后继续同一登录流程（多个身份仍会进入租户选择），改密递增的身份修订就是之后选择与建立会话所依据的修订。
- **租户选择与切换**：可选身份只含此刻可登录的 Membership（成员 `active`，租户状态 `trial` / `active`；`pending` / `grace` / `suspended` 的租户被拒，全部不可用返回 `TENANT_NOT_ACTIVE`，没有任何成员返回 `NO_AVAILABLE_TENANT`）。多个身份发 5 分钟一次性 `selection_token`（库里只存 SHA-256，兑换在建立会话的同一事务内消费，选择集合以签发时确认的为准，兑换时逐项重新校验）。登录时可指定 `tenant_id` 只在该租户内选。具备平台资格的 Person 另有平台身份（令牌 `tenant_id` 为 JSON null、无 `membership_id`，不计租户配额）。在外壳切换租户 = 以当前会话换一枚新的选择令牌再兑换：新会话沿用最初的认证时刻、方式与绝对寿命，旧会话在同一事务内吊销（原因 `switch`），不提升认证强度。兑换时发起切换的会话必须仍然有效（没有登出、被强制下线或被挤下线），否则按票据失效处理（`LOGIN_TICKET_INVALID`，审计原因 `session_invalid`）。
- **第二因子不降级**：已登记第二因子的账号一律返回 `MFA_UNAVAILABLE`，在认证因子任务（IDP-006）把挑战与校验接入流水线之前绝不退化成单因子。
- **图形验证码**按策略开关：`Off` / `Always`（先于账号查找校验）/ `AfterFailures`（该账号近期连续失败达到次数后要求）。缺失是 `CAPTCHA_REQUIRED`（428），错误或过期是 `CAPTCHA_INVALID`（400），都不消耗密码尝试；挑战是 2 分钟、单次有效（答对答错都消耗）的 SVG，库里只存加盐哈希。它只挡最廉价的脚本，不是反机器人的终点。
- **会话有效性**每次授权前对照数据库：会话行未吊销且未过绝对寿命，Person 与成员 `active`，租户 `trial` / `active`，平台身份仍具平台资格；协议端点在 authorize、换码、refresh、登出时都校验，任何一项失效都不再签发，旧 refresh 返回 `invalid_grant`。

令牌 claim：`sub / tenant_id / membership_id / scope / identity_revision / sid / amr / acr`（后两者按需），不含权限；`principal_kind` 为 `user`。授权码与 refresh token 的序列化会把平台身份的 JSON null `tenant_id` 退化成空串，兑换时由协议端点恢复。

## 会话中心

会话的唯一事实来源是 PostgreSQL 的 `sessions` 表；Redis 索引只是派生数据，任何时候都不据它放行。

- **吊销分两段**：① 即时生效——改密、停用、锁定、成员停用、租户冻结、强制下线、登出、并发挤下线，都与引起它的变更同事务写 `sessions.revoked_at / revoke_reason / revoked_by`；此后账号 Cookie、授权码、换码、refresh 与 userinfo 的校验都读库，立刻拒绝。② 旁路——后台处理器 `IdentitySessionProcessor` 对每个「已吊销、未处理」的会话收尾（进程内的吊销写入后经信号立即唤醒，另有 1 秒轮询兜底）：吊销协议授权族与令牌（与登出端点共用 `IdentityProtocolSessions`）、为登记了后通道登出地址且确实持有该会话授权的客户端登记投递、清除 Redis 索引并写墓碑，最后在会话所属租户的作用域内把集成事件与 `revocation_processed_at` 标记写进同一事务。旁路每一步幂等，失败按指数退避重试且不挡住后面的会话；多副本用 `FOR UPDATE SKIP LOCKED` 分担，同一会话的事件恰好一条——登出是 `identity.logout.v1`，其余是 `identity.session_revoked.v1`，信封的行为主体是动手的人或服务（后台触发的是 `service:kun.identity`），租户是会话所属租户。
- **吊销的来源与原因**：改密（`password_changed`，含运营重置 `password_reset`、本人认领 `account_claimed`）、Person 停用 / 管理员锁定（`disabled` / `locked`）、成员停用 / 锁定（`member_disabled` / `member_locked`，只吊销该成员身份下的会话）、租户冻结 / 到期 / 目录里消失（`tenant_*`）、强制下线（`admin_revoke`、`admin_revoke_all`、本人 `user_revoke`、`user_revoke_all`）、登出（`logout`）、切换租户（`switch`）、并发上限与单端（`concurrency_limit`、`single_device`）。登录限流产生的临时锁定**不**吊销已有会话——否则任何人故意输错密码就能把受害者踢下线。权限变更不吊销会话，而是递增身份修订（见「身份修订」）。
- **整人吊销时登录票据一并作废**：改密、运营重置、本人认领、Person 停用或锁定，以及不限会话的强制下线，同事务把该 Person 未用完的登录票据（改密、选择、连接器）标为已用，并取消他已认证但还没确认绑定的连接器流程。只吊销某个会话、某个成员或某个租户的会话时，票据不动（兑换时仍逐项复核可选身份）。
- **建立会话与兑现票据时复核身份修订**：登录状态记下认证所依据的 Person 身份修订（第一因子取查找账号时读到的值，早于凭据验证；切换取校验当前会话之前读到的值），改密、选择、连接器三种票据记下签发所依据的修订（`login_tickets.person_revision`）。直接建立会话、兑换选择或连接器票据、用改密票据改密，都先锁 Person 再消费票据（与改密、重置、认领、解除外部身份绑定同一加锁顺序），在行锁内比对：修订变了就按票据失效处理，返回 `LOGIN_TICKET_INVALID`（审计原因 `identity_changed`），重新认证即可；账号状态先于修订核对，停用的账号仍是 `ACCOUNT_DISABLED`。没有记下修订的票据（加列之前签发的）不兑换。
- **后通道登出（双向）**：身份服务 → 依赖方（RP）：任何吊销来源（不只是登出）都向「登记了后通道登出地址、且持有该会话授权」的客户端投递 `logout_token`（持久队列、逐步退避重试、接收方按 issuer / client / sid 幂等）；依赖方 → 身份服务：RP 经 `end_session` 登出，或者带密钥的客户端经 `POST /connect/session/end` 不靠浏览器结束会话（见下文「登出、密钥与日志」），身份服务吊销该会话后向其余持有授权的 RP 扇出。RP 侧的接收与验签用 Kun 的 `ValidateLogoutTokenAsync`（测试里用的就是已发布的 Kun 客户端），外壳 RP 的接入属于 IDP-005。
- **Redis 索引（可选）**：`kun:identity:sessions:{person}` 是有序集合（成员为 `N` 格式的会话标识，分值为绝对到期的 Unix 秒）；`kun:identity:revoked:{sid}` 是吊销墓碑，只在 PG 已提交吊销之后才写、TTL 到会话自然到期，所以「有墓碑 ⇒ 已吊销」恒成立，校验先看墓碑可省一次查询，没有墓碑不代表有效。会话列表读 PG，并顺带以 PG 为准修复索引（补缺、去多）。Redis 的任何故障都吞掉并退回 PG，同时熔断 5 秒，只记一条不含标识的降级告警。
- **并发上限与单端模式**：`SessionPolicy.MaxConcurrentSessions`（缺省 5，跨租户跨端合计）；新登录在建会话的同一事务里（已锁定 Person 行，同一人的并发登录因此串行，上限不会被击穿）踢掉最早建立的会话，原因 `concurrency_limit`。开启 `SingleSessionPerDeviceType` 后，同一端类型（客户端登记的 `DeviceType`，如 pc、mobile）后登录的会话踢掉先登录的，原因 `single_device`，不影响其他端；并发上限仍然适用。
- **公开客户端自己的会话**（S1-IDP-047）：公开客户端（桌面端这类装在用户电脑上、存不住密钥的程序）登录成功后，在 `sessions` 表里有它自己的一行，令牌里的 `sid` 是这一行，不是浏览器那份账号会话。按客户端类型判，没有配置开关；带密钥的客户端不变，它的授权一直挂在浏览器的账号会话上（`sid` 是浏览器会话）。宿主自带账号服务时没有这一步。
  - 什么时候建：人在确认页点「允许」时不建。授权端点只把这次批准记在协议授权记录上（由哪份浏览器会话批准、何时批准、批准所依据的 Person 身份修订），并定下那份会话的标识；授权记录与授权码里的 `sid` 从这时起就是它。授权码换成令牌时，统一流水线才建会话行：先锁 Person，核对账号状态，在行锁内比对批准时依据的身份修订（批准以后改过密码、换过标识等，拒绝，审计原因 `identity_changed`），锁住并重读批准它的浏览器会话（换码以前它已被吊销或过期，拒绝，审计原因 `session_invalid`），再核对成员与租户。被拒的换码回 `invalid_grant`，不留会话。没有换成令牌的授权不在会话表里留行。同一个授权码并发换码或重试，只建一份。
  - 内容：人、成员、租户、认证方式（`amr` / `acr`）与认证时刻照搬批准它的浏览器会话，令牌里的 `auth_time` 仍是浏览器那次认证的时刻；身份修订取换码时的；`client_id` 与端类型（登记的 `DeviceType`）是这个客户端自己的；地址与 User-Agent 取换码请求的。绝对寿命从人点「允许」的时刻起算一个 `AbsoluteLifetime`，不是从浏览器最初认证的时刻。
  - 来历：`sessions.origin_session_id` 记批准它的浏览器会话，`sessions.authorization_id` 记它对应的协议授权记录；浏览器的账号会话这两列为空。这只是来历，不是从属。
  - 各管各的：浏览器里登出、切换工作空间、单独吊销浏览器那份会话，都不影响它；它被吊销也不影响浏览器。改密、重置、认领、Person 停用或锁定、成员停用、租户冻结或到期、全部下线，照旧把它一起吊销。会话列表里它单独一行（`kind` 为 `client`），本人和管理员可以用 `POST /sessions/{sid}:revoke` 单独让它下线，下线后它的刷新立刻失败。
  - 退出：公开客户端经 `/connect/revocation` 吊销自己的刷新令牌时，身份服务先结束它自己那份会话（原因 `logout`，行为主体是本人），授权族、其余令牌与 `identity.logout.v1` 由旁路照常收尾。只认这个客户端自己的会话：令牌指向的是浏览器会话或别的客户端的会话时，照旧只吊销令牌本身。带密钥的客户端吊销令牌的行为不变。
  - 并发上限与单端模式：它占一个并发名额，照上一条的规则算。单端模式下它按自己登记的端类型算，后登录的那台挤掉先登录的那台；批准它的那份浏览器会话不被这次建会话按单端规则挤掉（两份的端类型相同也并存）。并发名额不够时照旧挤最早建立的会话，挤到的若正是批准它的那份浏览器会话也照挤：这时它已经建成，授权挂在它自己这份会话上，不随浏览器会话的吊销收尾而失效。
  - 没有令牌可用的会话：授权码或刷新令牌被重放时，协议库把这次授权名下的令牌整族吊销，这条路不经过会话中心。后台对账（与租户状态对账同一个周期）把授权记录已失效、或名下已没有一枚有效令牌的客户端会话结束，原因 `grant_revoked`；建立不到一分钟的会话不碰。
  - 审计与事件：建立时记一条登录审计，阶段 `client_session`（与认证的 `authenticate`、确认的 `consent` 分开），成功时发 `identity.login.v1`（`session_id` 是它自己，`client_id` 是这个客户端）；换码被拒也留一条，带原因。
  - 升级以前签出的授权码与令牌没有记下批准，照旧挂在浏览器会话上，一直工作到它们结束：能换码、能刷新，浏览器登出时跟着失效，吊销它不结束浏览器会话。
- **全部下线先锁 Person**：不限定某一个会话的吊销（`POST /persons/{id}:revoke-all`、`IIdentityService.RevokeSessionsAsync` 不带会话标识）先锁 Person 再动会话，与建立会话同一加锁顺序。正在建立的会话（切换工作空间换出来的、公开客户端换码时建的）要么先提交、随后被这次吊销看到，要么排在后面、发现它依据的那份会话已被吊销而放弃。
- **租户冻结 / 到期（R95）**：每次会话校验都读租户目录，租户不再是 Active / Trial，会话立即失效（账号接口 401，refresh 返回 `invalid_grant`）。失效的持久化与事件有两条路径：事件处理器 `TenantSuspendedSessionHandler` / `TenantExpiredSessionHandler`（订阅 `tenant.suspended.v1` / `tenant.expired.v1`，到达即吊销该租户的全部会话，原因 `tenant_suspended` / `tenant_expired`）；以及后台对账（每 `ReconcileInterval` 一次，缺省且至多 30 秒：核对仍有有效会话的租户在目录里的状态，非 Active / Trial 或目录里已不存在的租户，其会话一律吊销，原因 `tenant_<状态>` / `tenant_missing`）。事件投递由消费端（S1-EVT-002）接线；即使事件丢失、迟到或尚未接线，对账也保证会话在一个对账间隔加旁路时间内失效，远小于 60 秒。租户恢复后已吊销的会话不会复活，用户重新登录即可。
- **身份修订**：`IIdentityAccounts.BumpIdentityRevisionAsync(personId, reason)` 递增该 Person 在**当前租户**的成员修订（行级安全把更新限在当前租户，同一 Person 在别的租户的成员身份不变），返回新的 `identity_revision`（Person 修订 + 成员修订）；该租户没有这个成员返回 `NOT_FOUND`。同进程宿主里，授权组件在授予的增、改、撤提交后直接调用它，并用返回值抬高 PEP 的修订下限（S1-AZ-009，S1-DEC-027）；拆分部署（platform / identity 两个 Pod）由本组件订阅 `authz.grant.changed.v1` 后调用，随 S1-EVT-002 交付（S1-IDP-012）。旧令牌随即被服务端拒绝：userinfo 与会话校验比较令牌里的 `identity_revision` 与库里的当前值，更低就是 `invalid_token`；会话本身不吊销，refresh 换到的新令牌带新修订。网关须把 `identity_revision` 放进 `ForwardedClaimTypes` 白名单，供 7.5 的 PEP 比对缓存的权限快照。
- **管理面**（见下表）：本人管自己的会话；平台身份（平台资格 + 平台会话，租户身份下不继承）管任何人，可按租户缩小；租户管理员只管本租户内的会话（传别的租户的参数也越不了权）。无权限时单个会话按不存在（404）处理，不泄露它是否存在，列表类 403。这是授权引擎的权限点（`kun.identity:session:*`）接入 PEP 之前的内置判定，接入后改为权限点加数据范围。
- **在线用户**：窗口内（`OnlineWindow`，缺省 15 分钟，即访问令牌寿命）有活动的有效会话，按 Person × 租户聚合；平台视角含平台身份会话。活动指会话校验（授权、换码、刷新、userinfo、账号接口），`last_seen_at` 最多每分钟刷新一次。
- **组件卸载**：后台工作（旁路、对账）互斥运行，卸载时先排空再放行 Data 释放会话；`ctx.Effect` 按登记的逆序执行，所以服务先于 Data 关闭，不会让正在执行的命令撞上被释放的连接。

## 连接器登录

上游身份源（企业 IdP、Authentik、企业微信……）以连接器组件接入：连接器在自己的 Apply 里 `ctx.IdentityConnectors().Register(name, connector)`，登记成运行时注册表的具名服务键 `Identity.Connectors:<name>`（R38），卸载即撤销。连接器只做「跳转 → 拿回外部断言」，其余都在这里（PRD 7.4.2、ADR-005 D5.6 / D5.11）。

- **可见性按租户 scope**：发起时必须给租户号（绑定键是 tenant × connector × subject），一律在该租户的 scope 里解析连接器：租户 scope 的同名注册遮蔽全局项，restriction 过滤掉的、没挂载的与不存在的同样是 404，响应不可区分；列表接口按同一规则只列可见的。
- **发起**：建一条 `connector_flows` 流程（10 分钟），库里只存 state 与浏览器密钥的 SHA-256。浏览器密钥放在 `kun.identity.browser` Cookie（HttpOnly、SameSite=Lax，同一浏览器的流程共用）；PKCE `code_verifier` 由浏览器密钥与流程号 HMAC 派生，库里没有，偷到授权码也换不出令牌。连接器拿到 `ConnectorContext`（state、nonce、verifier、回调地址），回调地址取自受信的 issuer，不取请求的 Host 头。连接器调用在流程租户的上下文里执行（租户 scope 挂载的连接器解析 `secretRef://tenant/…` 时按它核对），限时 30 秒，与请求是否断开无关。
- **统一回调 `/connect/callback/{connectorId}`**：state 未知、属于别的连接器、或不是发起它的浏览器（含同名参数重复出现）一律 422 `AUTH_CONNECTOR_STATE_INVALID`，流程不受影响；发起之后连接器被卸载或过滤则 404。回调幂等：只有 pending 且未过期的流程会被条件更新抢占为 processing 并交给连接器，重放与并发的同一回调只回到落点，连接器只被调用一次，不签第二个会话。上游带 `error` 时记 `AUTH_CONNECTOR_DENIED`；`error_description` 是不可信数据，去掉控制字符、截断到 200 字，只作技术详情，文案一律取错误码目录。连接器校验断言失败时：nonce 不符 `AUTH_CONNECTOR_STATE_INVALID`，上游响应无效或签名不符 `BAD_GATEWAY`，超时 `GATEWAY_TIMEOUT`。处理完 302 到界面落点 `LandingPath?flow=<流程号>`（缺省 `/login/connector/{connectorId}`），界面按流程的 `next`（`wait` / `bind` / `done` / `error` / `restart`）驱动下一步；处理中的流程过了时限再一分钟仍未结束（进程中途退出），读取时按 `GATEWAY_TIMEOUT` 失败呈现，界面不会一直等待。每次回调恰好一条登录审计（stage `connector`）。
- **已绑定**直接签发会话；**未绑定**进入确认绑定（绑定票据 10 分钟，过期后任何一步都是 `AUTH_BINDING_EXPIRED`）。界面只拿到上游资料的掩码（名称、邮箱、用户名），原值只在服务端。第一步在流程的租户里登录已有账号：新鲜的一因子认证，与密码登录同一条验证码、限流与审计，且必须是该租户的 active 成员。第二步显式确认：`link` 须在认证后 5 分钟内，且认证之后账号的身份修订没有变过（改密、运营重置、认领、换绑标识、解除外部身份绑定等；第一步认证时的修订记在 `connector_flows.person_revision`，在 Person 行的共享锁内核对），否则 401 `UNAUTHENTICATED`，重新认证即可；在同一事务里写入 ExternalIdentity；该外部身份在本租户已绑到别的账号时返回 409 `AUTH_BINDING_CONFLICT`，不透露对方是谁。`create` 是 JIT 建号，`cancel` 作废流程。流程先被抢占再落库，重复确认不会签出第二个会话。
- **JIT 建号缺省关闭**：只有本组件在该租户的设置 `connectors:jitProvisioning` 为 true 时才允许（经 `ITenantSettings` 读取；没装租户设置、未配置或读取失败一律视为关闭）。先过租户用户配额（满额 `CARDINALITY_USER_LIMIT`），再以上游邮箱（未验证）为标识建 Person；没有邮箱就用由绑定键派生的用户名 `ext-<20 位十六进制>`，不设密码；然后建成员并绑定。
- **会话签发走统一流水线**：绑定已存在或刚确认后，服务端发一张 1 分钟、一次性的连接器票据（`login_tickets.purpose = connector`），再以 `ConnectorId` + 票据构造同一个 `LoginInput` 走 `SignInAsync`，审计、单端与并发策略、登录事件与密码登录完全一致；外部拿不到这张票据，伪造的一律 `LOGIN_TICKET_INVALID`。票据记下这次登录所依据的身份修订：已绑定时取查到绑定时的值（与绑定在同一条语句里读出），确认绑定时取第一步认证时的值，JIT 取新建 Person 的值；签发会话时照「会话中心」的规则比对。会话 `amr` 含 `fed`（确认绑定时前面还有那次认证用的因子，如 `pwd`）。连接器登录不要求修改初始密码；已登记第二因子的账号与密码登录一样 `MFA_UNAVAILABLE`，不降级。
- **参数** `IdentityAccountOptions.Connectors`（`ConnectorPolicy`）：流程寿命与绑定票据寿命（缺省都是 10 分钟，取值 1 分钟–1 小时）、重新认证窗口（缺省 5 分钟，不超过绑定票据寿命）、界面落点（站内路径，须含 `{connectorId}`）。

## 连接器代持授权

连接器代持授权（[ADR-025](../../docs/adr/ADR-025-connector-delegated-authorization.md)）让平台代成员连第三方的 MCP 服务：成员在对方授权一次，令牌由身份服务代持，请求由 Kun 代发。这里的连接器是第三方的 MCP 服务，与上一节登录用的连接器不是一回事。

本组件已完成 [S1-IDP-049](../../pm/tasks/S1-IDP-049.md)：连接器的登记与启动校验、出网组件与地址核对、对方元数据核对、授权流程（PKCE S256 / `resource` / `iss`）、令牌写入平台密钥库与写入端口隔离、账号页与经网关的全部查询和管理接口、断开与收回、租户启用状态与关掉即收回（D25.12）、成员删除连带收回、权限点与租户审计。成员代发、个人用量与租户用量见下文。

### 登记与回调地址

连接器登记在宿主配置的 `Identity:Connections:Connectors` 下，写成数组，每项一个连接器（ADR-025 取舍五：这一步用配置，管理界面以后做）；登记了至少一个连接器时必须配置 `Identity:Connections:LandingPath`（不含查询串与片段的同源站内路径，没有缺省值；缺了启动失败，ADR-025 取舍十九）：

| 字段 | 必填 | 规则 |
|---|---|---|
| `Id` | 是 | 小写字母开头，只含小写字母、数字与连字符，至多 40 个字符；`admin` 保留不用；不能重复 |
| `DisplayName` | 是 | 1–64 个字符，不含控制字符 |
| `Resource` | 是 | 对方 MCP 服务的规范地址（RFC 8707 的资源标识）。绝对地址，HTTPS，不带用户信息、查询串与片段，至多 2048 个字符。照原文保存，与对方资源元数据的 `resource` 逐字节比，结尾斜杠与大小写都要和对方一致 |
| `Issuer` | 是 | 预登记客户端所在的授权服务器的 issuer。形状规则同 `Resource`，同样逐字节比 |
| `ClientId` | 是 | 在对方预登记得到的 client id：1–256 个可见的 ASCII 字符，首尾不带空格 |
| `ClientSecretRef` | 否 | client secret 的引用，只收平台的 `secretRef://platform/…`，不收租户的引用；不填表示公开客户端。换令牌与吊销时在使用点按无租户作用域解析，引用本身也不进日志与响应 |
| `TokenEndpointAuthMethod` | 否 | `client_secret_basic`、`client_secret_post` 或 `none`。配了 `ClientSecretRef` 就不能是 `none`，没配就只能是 `none`；不填按对方元数据选 |
| `Scopes` | 否 | 授权范围（RFC 6749 的 scope-token），不重复，至多 32 项；不填时取对方资源元数据的 `scopes_supported`，对方支持 `offline_access` 时自动补上 |
| `AllowedInternalAddresses` | 否 | 这个连接器明写放行的内网地址（D25.13），见下文「地址规则」 |

```json
{
  "Identity": {
    "Connections": {
      "LandingPath": "/account/connections",
      "Connectors": [
        {
          "Id": "example-mcp",
          "DisplayName": "示例服务",
          "Resource": "https://mcp.example.com/mcp",
          "Issuer": "https://auth.example.com",
          "ClientId": "kun-platform",
          "ClientSecretRef": "secretRef://platform/connectors/example-mcp"
        }
      ]
    }
  }
}
```

- **对方登记的回调地址**：每个连接器在第三方授权服务器预登记的 Redirect URI 为 `{身份服务的 issuer}/connect/grant/callback/{Id}`（例如 `https://id.example.com/connect/grant/callback/example-mcp`），与登录连接器的 `/connect/callback/{connectorId}` 分开。
- 启动时只校验字段与 `LandingPath`：不访问对方，也不解析域名，对方连不上不会让身份服务起不来。不合规时宿主起不来（`InvalidOperationException`），消息只写配置路径，不回显值。没有这个配置节就是一个连接器也没有，原来的宿主不受影响。
- 未知字段与写错形状（该写数组的写成字符串等）都拒绝。
- `AllowedInternalAddresses` 每项只收单个 IP 地址的标准写法：IPv4 是不带前导零的四段十进制，IPv6 只有十六进制数字与冒号。网段、主机名、端口、zone、十六进制或八进制或缩写的 IPv4、内嵌点分 IPv4 的 IPv6 写法都不收。下面三类也不收：云元数据地址（写了也不放行，D25.13）；不能作为连接目标的地址（`0.0.0.0/8`、组播、`240.0.0.0/4`、`::`）；IPv6 的过渡写法（IPv4 映射、IPv4 兼容、NAT64、6to4、Teredo），要放行就写它代表的 IPv4。
- `Resource` 与 `Issuer` 的主机写成 IP 字面量时，启动就按这个连接器的地址规则核：云元数据地址、没放行的内网地址都起不来。
- 回环地址上的 HTTP 只在身份服务的 `AllowLoopbackHttp` 生效时收（Development 且 issuer 是回环地址，见「协议与客户端边界」）。它只放宽 scheme，不放宽地址：回环地址照样要写进 `AllowedInternalAddresses` 才连。生产只有 HTTPS，没写进名单的回环地址一律不连。

### 地址规则

规则是 D25.13：内网地址只放行登记里明写的，云元数据地址一律不放行。落到实现的细节照契约草案第 7.7 节：

- **缺省拒绝**：IPv4 的 `127.0.0.0/8`、`169.254.0.0/16`、`10.0.0.0/8`、`172.16.0.0/12`、`192.168.0.0/16`、`0.0.0.0/8`、`100.64.0.0/10`、`224.0.0.0/4`、`240.0.0.0/4`（含 `255.255.255.255`）；IPv6 的 `::/96`（含 `::1`、`::` 与 IPv4 兼容写法）、`fe80::/10`、`fc00::/7`、`fec0::/10`、`ff00::/8`。IPv4 映射（`::ffff:a.b.c.d`）与 NAT64 知名前缀 `64:ff9b::/96` 按里面的 IPv4 判；其余过渡写法（`::ffff:0:0:0/96`、`64:ff9b:1::/48`、Teredo `2001::/32`、6to4 `2002::/16`）整段当内网。解析到这些地址，只有写在这个连接器的 `AllowedInternalAddresses` 里才连。放行名单只对登记它的连接器有效，别的连接器用不上。
- 其他默认拒绝范围包括 IPv4 的 `192.0.0.0/24`、`192.88.99.0/24`、`198.18.0.0/15` 和 IPv6 的 `100::/64`、`2001:2::/48`、`2001:10::/28`、`2001:20::/28`。ISATAP 接口标识的地址和上面的受限过渡格式都不能登记。
- **云元数据地址**：`169.254.169.254`、`fd00:ec2::254`、`100.100.100.200`，另加几家云的凭据与宿主通信地址 `169.254.170.2`、`169.254.170.23`、`fd00:ec2::23`、`169.254.0.23`、`168.63.129.16`、`192.0.0.192`、`100.96.0.96`。一律不连，换成映射或 NAT64 写法也认得出；写进放行名单，启动失败。
- **什么时候核**：每次要新建连接时，在建连回调里自己解析主机，核这一次解析出的每个地址，再只连核过的地址，HTTP 栈不再解析一次。一个名字解析出多个地址，有一个不放行就整个不连；连不上时只换下一个核过的地址，不重新解析。复用的连接在建立时已经核过，一条连接最多用 5 分钟。主机是 IP 字面量时直接核；十进制、八进制、十六进制与缩写的 IPv4 写法在地址解析时就规范成了点分四段，绕不过去。
- **不放行时**：502 `CONNECTION_ADDRESS_NOT_ALLOWED`，错误体与日志里都没有地址。服务端日志（类别 `Kun.Identity.Server.Connections`，事件 2401）只记连接器编号与原因类别（`internal_address` 或 `cloud_metadata`）。

### 出网组件

`ConnectorEgress`：身份服务为连接器连对方的每一处都走它。今天用到它的只有元数据核对；换令牌、刷新、吊销与代发的调用点是规划，做的时候都走这一个组件。

- 每个连接器一个连接池，池不跨连接器：靠 A 的放行名单连上的连接，B 的请求用不上，哪怕主机相同。
- 生产必须配置 `Identity:Connections:EgressProxy`。远程出口使用 HTTPS，本机独立出口可使用逐字 IP 的 HTTP 回环地址，例如 `http://127.0.0.1:3128`。身份服务只向该出口申请到核过的 IP 和端口的 CONNECT 隧道，在隧道内按原主机名做 TLS 校验。环境变量和系统代理不参与选择。出口未配置或不可用时停止出网，只有开发配置可以直连逐个放行的本机回环。不跟随重定向，不带 Cookie，不发 `Accept-Encoding`、也不解压，不往外带追踪头（`traceparent` 等），User-Agent 固定为 `Kun-Identity-Connector`，只说 HTTP/1.1。
- 建连（含解析、核对、TCP 与 TLS 握手）10 秒。小响应（元数据，以后的换令牌、刷新、吊销）整段读进来：调用方给全程时限与大小上限，声明的长度超了即关闭连接。限量请求与探测均使用一次性连接。对方提供完整证书链，中间证书不会在线补取。
- 错误：地址不放行是 502 `CONNECTION_ADDRESS_NOT_ALLOWED`；地址的 scheme 或形状不合规、连不上、TLS 失败、对方答复不合规或过大是 502 `BAD_GATEWAY`；超时是 504 `GATEWAY_TIMEOUT`。原因类别只在服务端。

### 核对对方的元数据

`ConnectorMetadataService`，照 ADR-025 §4.1，全程经出网组件：

1. 资源元数据（RFC 9728）：先发一个不带令牌的 MCP `initialize` 请求，取 401 质询里的 `resource_metadata`。这个地址同样要合 HTTPS 规则，取它时照样核地址。没有这个参数，就依次取路径插入式与根上的 `/.well-known/oauth-protected-resource`。`resource` 要与登记的 `Resource` 逐字节相同。
2. 登记的 `Issuer` 要在 `authorization_servers` 里。照 MCP 2026-07-28 的顺序取授权服务器元数据（RFC 8414 与 OIDC 发现；issuer 带路径时依次三个地址），`issuer` 要与登记的逐字节相同。
3. `code_challenge_methods_supported` 里要有 `S256`。授权、令牌、吊销端点都要合 HTTPS 规则（回环地址上的 HTTP 同上），不带用户信息与片段。登记写了 `TokenEndpointAuthMethod`、对方又列了支持的方式时，要在里面。没写时，公开客户端用 `none`，带密钥的优先 `client_secret_basic`、其次 `client_secret_post`。
4. 记下 `authorization_response_iss_parameter_supported`、有没有吊销端点、对方支不支持 `offline_access`，以及资源元数据的 `scopes_supported`。
5. 三个端点的主机照地址规则核，只解析、不连。授权端点由浏览器去连，身份服务不连它。

每份元数据至多 64 KiB，每次取 10 秒，整次核对 30 秒。3xx 不跟随，算没通过。JSON 里同名字段重复出现，按不合规处理。

结果缓存：通过的缓存一小时，过期以后在下一次要用时重取；没通过的缓存 30 秒，这段时间里再要用直接回同一个错误，不去对方取。同一个连接器同一时间只核一次，别的调用等它的结果；调用方断开不中止核对。启动时不核。

没通过时是 502：地址不放行是 `CONNECTION_ADDRESS_NOT_ALLOWED`，其余是 `BAD_GATEWAY`。连接器的状态记为不可用，原因类别只进服务端日志（事件 2403），不带地址，也不带对方答复的原文；成员与管理员列表按最近一次核对结果显示 `unavailable`，发起连接时回这个 502。

### 授权流程、令牌存储与生命周期

- **授权流程**：复用 `connector_flows` 并以 `purpose = 'connection'` 与登录连接器完全隔离；state 只存 SHA-256、一次性、绑定浏览器密钥（`kun.identity.browser` Cookie，与登录连接器共用），流程 10 分钟过期；PKCE S256 verifier 由浏览器密钥与流程编号派生、不入库；授权请求与换令牌均带 `resource`（RFC 8707）；同一账号会话发起连接限流缺省每分钟 10 次（超限回 429 `RATE_LIMITED` + `Retry-After`）。
- **回调核对**：`GET /connect/grant/callback/{connectorId}` 拒绝重复同名参数、未知/过期/跨浏览器/跨连接器 state（直接回 422 不跳转）；重放与并发回调靠原子条件更新保证只换一次令牌；先照 MCP 2026-07-28 核对 `iss` 再检查 `error`（`iss` 不符或缺失时一律判 `CONNECTION_FLOW_STATE_INVALID`，不看 `error`）；对方拒绝记 `CONNECTION_DENIED`，不存储、不显示 `error_description` / `error_uri`；换令牌前复核账号会话、成员状态与本租户启用状态。一旦领取流程，由服务在有界期限内完成换码。登记、租户启用修订及身份修订均与发起时快照核对，发布前锁定会话、自然人和成员并复查有效期。处理完 302 到 `{LandingPath}?flow={flowId}`。
- **令牌写入与写入端口隔离（ADR-025 §5.1）**：令牌整组（访问令牌、刷新令牌、类型、到期时间）以密文存进平台密钥库，授权记录表 `connection_grants`（强制 RLS）只存 `token_ref`，引用路径固定由核验过的身份和登记拼出（`secretRef://tenant/{tenantId}/connections/{connectorId}/{membershipId}/{grantId}`），请求不可选。宿主构造 `IdentityServerComponent` 时传入私有工厂；专库数据库连接、解析工厂、主密钥和写端口只由该实例持有。程序化宿主可使用 `IdentityServerPlugin` 的同一工厂形式。标准宿主配置见[平台宿主说明](../../hosts/Kun.Platform.Host/README.md#连接器凭据专库)。同一租户、成员与连接器至多一条非 `disconnecting` 记录，重连先吊销旧令牌并删除旧密钥；密钥库写不进去时立即到对方吊销刚拿到的令牌、不落库，流程失败 `UNAVAILABLE`。国密（SM4，D25.4）随 [S1-CFG-011](../../pm/tasks/S1-CFG-011.md) 在上生产前接入平台密钥库，本组件不另存密文。
- 新授权写入前先持久登记清理任务，暂存条目对成员和管理员不可见。接管回调后，后台排队与同步收回以同一授权互斥。完成流程、启用授权与连接审计在同一事务提交。撤权完成后保存 24 小时的结果供同一操作的并发处理读取。
- 成员和管理员的浏览器写请求从同一次防伪响应取标准令牌和 `connection_context`，分送标准头与 `X-Connection-Context`。签名绑定当前人、会话、租户、成员和身份修订。产品页面在身份变化后重新获取这一对值。

- **断开、收回与连带清理**：本人断开（`POST /api/identity/connections/{connectorId}:disconnect`）与管理员收回（`POST /api/connections/admin/grants/{grantId}:revoke`）先置为 `disconnecting`，再按 RFC 7009 先吊销刷新令牌、再吊销访问令牌（吊销端点地址不放行时不去吊销、直接记 `failed`），不论上游吊销成败或不支持都删除密钥与授权记录并返回 `upstream_revocation`（`revoked` / `failed` / `unsupported`）。密钥库删不掉时回 503 `UNAVAILABLE` 并停在 `disconnecting`，由后台 `ConnectionRevocationWorker` 经全局队列 `connection_revocations`（`FOR UPDATE SKIP LOCKED`）退避重试，成员列表在此期间按 `not_connected` 显示，`connected_members` 不计入。
- **租户启用状态与关掉即收回（D25.12）**：启用状态存 `tenant_connector_settings`（强制 RLS，缺省关，带乐观并发修订号 `revision`；状态未变不涨修订、不写审计）。关掉的同一事务内把本租户在该连接器上的授权记录全部置为 `disconnecting` 并入后台收回队列，答复带 `revoking`；后台逐条吊销、删除并记审计 `kun.identity.server/connection.revoke`（主体 `service:kun.identity.server`，原因 `tenant_disabled`）。收回途中重新打开不影响旧记录删完，成员可立即重新连接。
- **成员删除与登记变更**：成员从目录删除时同事务将其授权记录置为 `disconnecting` 并由后台连带收回（原因 `member_removed`）；成员停用或锁定不动授权记录，仅拒绝访问。连接器登记的 `Issuer`、`Resource` 或 `ClientId` 变化时，已有连接显示为 `reauth_required`（原因 `registration_changed`）。
- **接口、权限与审计**：账号页 6 个接口随 `MapKunIdentityAccounts()` 映射；经网关的成员、代发、用量与管理接口由 `MapKunConnections(requirePermission)` 映射（平台宿主已接入 `RequireKunPermission`），只收用户主体（服务主体、委托主体一律 403；平台身份查本人连接回空列表，调管理接口 403）。权限点 `kun.identity.server:connection:read`（低风险）与 `kun.identity.server:connection:manage`（高风险）声明在组件清单中并授给 `tenant.owner` 与 `tenant.admin`。管理员成员连接列表严格只返回 5 个字段（D25.15），不含单人用量、最近使用时间或授权范围。连接、断开、收回、启用与关闭均经租户 `IAuditService` 记入目标租户审计链（代成员操作带 `on_behalf_of = membershipId`），日志、审计、事件与响应均不含令牌、授权码、state、verifier、client secret、`token_ref` 或对方错误原文。

### 成员代发与用量

成员访问令牌经网关换签后才能调用 `/api/connections/{connectorId}/mcp`。每次实际发送前都从身份库核对会话、成员、租户、开关、授权和当前凭据版本。目的地址始终取登记的 `Resource`，生产连接经独立出口建立。POST、GET、DELETE 支持两代 Streamable HTTP。身份服务只转契约第 7.3 节允许的字段，授权头使用该成员的第三方凭据。请求体保持原字节，最多 4 MiB，供上游 401 后重试一次。响应逐块刷新，客户端断开同时取消上游读取。

| 限制 | 实现 |
|---|---|
| 网络等待 | 建连最多 10 秒、等响应头最多 60 秒，流连续 5 分钟没有字节时断开。网关交付路由的活动时限为 600 秒。 |
| 同一成员并发 | 每个租户成员跨副本共 8 个在途请求。PostgreSQL 分配 90 秒租约，25 秒续一次，断开即释放。额度耗尽返回 429 和 `Retry-After`。 |
| 刷新 | 访问凭据剩余 60 秒或收到上游 401 即刷新。其他副本同一授权最多等 10 秒。明确的上游故障冷却 30 秒。上游可能已经轮换而回包中断、成功答复不完整、写库失败或持锁进程中断时要求成员重新连接。 |
| 进程内缓存 | 每个身份实例最多 1,024 个访问凭据，以授权编号和密钥版本为键。只缓存有明确到期时间的访问凭据。过期即不可读取，后台移除空闲条目。断开、收回、关闭连接器及移出成员时失效。 |
| 用量与清理 | 以 UTC 日按租户、成员和连接器加总请求、被拒、对方出错三项。总数包含后两项，认人失败与未登记的连接器不计入。保留今天及前 179 天，查询立即按界限过滤。后台每批最多清理 64 个过期租户日，未扫完下次继续。 |
| 查询 | 账号页 `GET /api/identity/connections/usage` 只给当前成员，`GET /api/connections/admin/usage` 只按当天与连接器给本租户管理员合计。默认最近 30 天，每次最多 90 天，起止均包含。已连接人数来自管理员连接器列表。 |
| 观测 | 成功代发只加计数，三个指标的唯一业务标签是连接器编号。身份宿主按已匹配的代发端点过滤信息级日志，交付平台宿主的 ASP.NET 请求诊断设为 Warning。自定义前置访问日志在其宿主配置中控制。请求和响应内容、工具名、参数均不写日志、指标或业务审计。缓存未命中的凭据读取通过凭据专库追加访问审计。 |

**单租户审计追加基线（2026-12-03）。** 测量从生产凭据观察器调用正式审计组件，事务提交到 PostgreSQL 16.14，使用受 RLS 约束的角色。在 Apple M5 Max / ARM64、18 核、Docker 29.5.2、.NET 10 Release 上，以同一租户、同一成员串行预热 16 次，再连续测三批，每批 128 条。三批分别耗时 534.38、503.46、664.42 毫秒，合计 384 条耗时 1.702 秒，平均 **225.6 条/秒**。各批 p95 为 5.36、5.08、6.65 毫秒。测后验证完整审计链的 400 条成员归属记录。该测量从审计追加开始计时，生产容量还需计入密钥解析、网络和租户并发。复测可在独立 PostgreSQL 库里用上述规模调用 `ConnectionVaultObserver` 的解析审计入口，并用 `IAuditService.VerifyAsync` 核对链。

### 限制

- 网络使用自定义 NAT64 前缀时，部署方应在独立出口按翻译后的目标约束地址。浏览器跳转到授权端点时使用浏览器自己的 DNS。
- 测试通过本机的独立假出口验证数字目标、出口和原服务两次 TLS 握手各自的主机名与证书校验，以及 IPv4/IPv6 套接字。覆盖的系统名称解析为 localhost，第三方服务由本机替身提供。
- 国密随 S1-CFG-011。

## HTTP 接口

`MapKunIdentityAccounts()` 映射（均在 `/api/identity` 下，响应一律 no-store）：

| 方法与路径 | 作用 |
| --- | --- |
| `GET /csrf` | 取防伪令牌（响应给出请求头名与令牌）。令牌绑定当前登录身份，**登录、切换、改密之后要重新取** |
| `GET /captcha` | 签发验证码挑战（`id`、`image` 为 data URL、`expires_at`）；策略为 Off 时 404 |
| `POST /login` | `client_id`、`identifier`、`password`、`tenant_id?`、`captcha?` → `authenticated` / `selection_required` / `password_change_required` |
| `POST /login/select` | `ticket`、`membership_id?`（空表示平台身份）→ `authenticated` |
| `POST /login/password` | `ticket`、`new_password` → 改密并继续登录流程 |
| `POST /session/switch` | 已登录用户发起租户切换 → `selection_required` |
| `GET /me` | 当前会话的身份投影（按数据库校验，失效为 401） |
| `POST /me/password` | `current_password`、`new_password`；成功后该 Person 的全部会话失效，Cookie 清除，204 |
| `GET /sessions?person=&tenant_id=` | 会话列表，缺省本人，当前会话带 `current`；每行带 `kind`：`browser` 是浏览器的账号会话，`client` 是公开客户端自己的会话；平台可看任何人并按租户缩小，租户管理员只看本租户内的会话 |
| `POST /sessions/{sid}:revoke` | 吊销一个会话，返回 `{revoked}`；无权限或不存在一律 404；吊销的是当前会话时同时清除 Cookie |
| `POST /persons/{id}:revoke-all` | 吊销某人的全部会话（平台可加 `tenant_id` 缩小范围，租户管理员固定在本租户）；本人吊销连当前会话一并吊销并清除 Cookie |
| `GET /online-users?tenant_id=&limit=&offset=` | 在线用户（平台视角可按租户过滤，租户管理员固定在本租户，普通成员 403）；`limit` 1–200，缺省 50 |
| `GET /login-methods?client_id=` | 登录页显示哪些方式：原来的四个可用状态，加登录入口 `surface`、方式列表 `methods`、企业 SSO 的设置 `sso` 与协议链接 `terms`，见「登录方式的后台配置」 |
| `GET /sso/enterprises?q=` | 按企业名称搜索自己配了企业 SSO 连接器的企业 `{items: [{name, domain}]}`；平台级的连接器不算；搜索没打开时 404，见「登录方式的后台配置」 |
| `GET /connectors?tenant=` | 该租户可见的连接器 `{items: [{id, display_name, protocol, terminals}]}`；租户号未知或缺省时列全局项 |
| `GET /connectors/{id}?tenant=` | 连接器详情即清单：`protocol`、`terminals`、`config_schema`、`callback_template` 与本环境的 `callback_uri`（供在上游登记）；不含任何配置值，密钥与 secretRef 都不回传 |
| `POST /connectors/{id}/begin` | `client_id`、`tenant`、`return_url?`（只接受站内路径）→ `{flow, redirect_uri, expires_at}`，浏览器随后跳往 `redirect_uri` |
| `GET /connector-flows/{flow}` | 界面落点读取流程：`status`、`next`、连接器与租户、`binding`（上游资料掩码、`allow_jit`、`verified` 与已认证的账号）、`error`（ErrorDetail）、`upstream_error_description`、完成后的 `return_url`；只认发起它的浏览器，否则 404 |
| `POST /connector-flows/{flow}/signin` | 确认绑定第一步：`identifier`、`password`、`captcha?` → 更新后的流程，不建立会话 |
| `POST /connector-flows/{flow}/bind` | 确认绑定第二步：`mode` 为 `link` / `create` / `cancel` → `authenticated`（写账号 Cookie，带 `return_url`）或 204 |

统一回调 `GET /connect/callback/{connectorId}` 不在 `/api/identity` 下（处理后 302，见上文「连接器登录」）。写接口要求 JSON、防伪令牌、16 KB 体积上限（声明长度超限直接 `Connection: close` 返回 413，不读取请求体）、未知字段拒绝；两个吊销接口没有请求体，只要求防伪令牌。成功登录写入服务端账号 Cookie（只来自流水线，从不接受请求体里的主体），随后 `/connect/authorize` 据此签发授权码。错误是 `ErrorDetail`；`423 ACCOUNT_LOCKED` 带 `Retry-After`。

## 登录策略与参数

`IdentityServerOptions.Accounts`（`IdentityAccountOptions`）：Argon2id 成本（缺省 19 MiB、2 次迭代、1 并行度）、密码策略（最小长度 ≥ 8、历史条数 1–24）、登录策略（失败阈值 ≥ 3、锁定时长、延时起点与上限、失败计数窗口、验证码模式、选择令牌寿命 ≤ 5 分钟、改密令牌寿命）、会话策略（绝对寿命缺省 30 天；并发上限 1–1000，缺省 5；单端模式缺省关闭；租户对账间隔 1–30 秒，缺省 30 秒；在线窗口 1 分钟–1 天，缺省 15 分钟）。选项校验拒绝放宽这些安全底线。租户级覆盖（登录策略与密码策略 Schema，经 `ITenantSettings`）由 IDP-006 接入，在此之前全平台共用这里的取值。

## 协议与客户端边界

- 每环境一个规范 issuer；生产只接受 HTTPS。`AllowLoopbackHttp` 只有 Development 且 loopback issuer 时有效，不能用于生产反向代理。代理须正确恢复原始 HTTPS scheme。
- 授权码一律 PKCE S256；openid 请求必须有 nonce。access token 为 15 分钟，授权码为 5 分钟，refresh 为 14 天并逐次轮换。复用旧 refresh 会吊销同授权族。关闭实体缓存，跨副本从数据库读取当前吊销状态。
- 客户端从宿主可信注册配置持久化，注册过程用数据库锁协调副本。同意类型跟着客户端类型走，不是可以另配的选项：机密客户端是宿主确认过的官方客户端，登记为 implicit，不出确认页；公开客户端登记为 explicit，每一次授权请求都要人确认（见下一条）。登记成别的，启动校验失败。grant、scope 与 redirect URI 仍由 OpenIddict 检查。服务主体 sub=client_id，tenant 与 plugin 来自注册配置。
- 公开客户端（不带密钥，`ClientType = public`）同样走授权码 + PKCE，换码与刷新只带 `client_id`，带了密钥按客户端认证失败处理；不能用 client_credentials（启动校验不许给它这项权限，协议库也拒绝）。令牌规则与机密客户端相同。
- 公开客户端的每一次授权请求都先要人在浏览器里确认（RFC 8252 §8.6，S1-IDP-045）。公开客户端存不住密钥，身份服务认不出发起请求的程序，所以授权端点按客户端类型判：没有「这一次请求对应的、还没用过的允许」就不签发授权码，浏览器里已经登录也一样，不记住上次的选择；没有配置项能关掉。机密客户端不经过这一步。
  - 流程：`/connect/authorize` 记一条等待确认的记录，302 到同源的确认页 `ConsentPath`（缺省 `/login/consent`），附 `flow`（流程编号）与 `return_url`（授权请求原地址，同源相对路径）。页面调 `GET /connect/consent?flow=` 读要显示的内容，`POST /connect/consent` 提交 `{flow, decision}`（`decision` 为 `allow` 或 `deny`；JSON、防伪令牌、同源），然后回到 return_url：允许则签发；拒绝则由协议库带 `error=access_denied`、原 `state` 与 `iss` 回到它已校验的回调地址。决定只在服务端的记录里，不进任何地址。
  - `GET /connect/consent?flow=` 回 `client {id, name}`、`account {display_name}`、`tenant {id, name}`（平台身份没有这一项，`platform` 为 true）、`redirect {host, loopback}` 与 `expires_at`。客户端的名字取登记的 `DisplayName`（没给就是 `ClientId`），账号与租户取当前会话的事实，回调取这一次请求里协议库已校验过的地址；请求里自报的文字都不显示。宿主自带账号服务时没有显示名与租户名。
  - 记录绑定这一次请求：全部请求参数（客户端、完整的回调地址含端口、PKCE 的 challenge、scope、state、nonce 等；`prompt` 不算，回去的授权地址不带它）加发起它的账号、账号会话、租户与成员，合成一个 SHA-256 作主键。换一个端口、换一个 challenge 的请求是另一条记录，沾不到别的请求得到的允许；切换工作空间以后是新的会话，原来的允许不作数。记录只有发起它的那个会话读得到、决定得了，别的会话一律 404。
  - 记录存在 `consent_requests`（PostgreSQL，多副本共用），只存哈希与要显示的几项，不存请求参数与流程编号的原文。等人确认的时限 5 分钟，过了按没有同意处理；决定以后要在 1 分钟内回到授权请求用掉。授权端点读走决定的同时删掉记录，一个决定只用一次；同一个请求再来一遍，换一个流程编号重新问。过期的记录在下一次建记录时清掉。
  - `prompt=none` 的公开客户端请求不能让人确认，已登录时回 `consent_required`（OIDC Core 3.1.2.6），不静默签发；没登录时照旧是 `login_required`。
  - 允许与拒绝各留一条登录审计（`login_audits`，阶段 `consent`，结果 `allowed` / `denied`），记客户端、账号、成员、租户与会话的哈希。超时不留审计。
  - 两个接口在 `/connect` 下，随 `MapKunIdentityServer()` 映射，不依赖内置账号模型：宿主自带账号服务时一样强制确认，确认页与防伪令牌的发放由宿主自己出。内置账号模型下，接口每次都对照数据库校验账号会话。这两个接口没有进 `contracts/` 下的公开契约，与 `/api/identity` 下的账号接口相同。
  - 确认页由认证页的构建产物提供。本仓库里冻结的认证页（`packages/kun-identity-ui`）没有这一页；用它托管时，公开客户端的登录会停在它的无效入口上。
- 公开客户端登录后有自己的一份账号会话（S1-IDP-047）：授权码换成令牌时建立，令牌里的 `sid` 是它，不是浏览器那份会话；浏览器里登出、切换工作空间不影响它，它吊销自己的刷新令牌时只结束自己这一份。怎么建、怎么吊销，见「会话中心」的「公开客户端自己的会话」。
- 本机回环回调（RFC 8252 §7.3）只给标为本机应用（`ApplicationType = native`）的公开客户端。这类客户端登记不带端口的回环回调（如 `http://127.0.0.1/callback`），授权请求里的回调可以带任意端口；scheme、主机、路径与查询串仍须与登记的一致，登记时写了端口就只认这个端口。
  - OpenIddict 7.7.2 对 native 应用这样比对。它把 `localhost` 也当回环，机密客户端标了 native 也一样放宽。
  - 所以启动校验只许公开客户端标 native，它的回调与退出回跳只能是 `http://127.0.0.1` 或 `http://[::1]` 上不带用户信息、查询串与片段的地址。别的客户端与地址照旧逐字比对。
  - 桌面端这样的客户端在平台宿主里怎么登记、配置样例，见[平台宿主说明](../../hosts/Kun.Platform.Host/README.md)「登记桌面端这样的公开客户端」。自己装配时，描述符写法如下：

  ```csharp
  var desktop = new OpenIddictApplicationDescriptor
  {
      ClientId = "jiangxin-desktop", ClientType = ClientTypes.Public, ApplicationType = ApplicationTypes.Native, ConsentType = ConsentTypes.Explicit,
      DisplayName = "桌面端"
  };
  desktop.RedirectUris.Add(new Uri("http://127.0.0.1/callback"));
  desktop.Permissions.UnionWith([Permissions.Endpoints.Authorization, Permissions.Endpoints.Token, Permissions.GrantTypes.AuthorizationCode,
      Permissions.GrantTypes.RefreshToken, Permissions.ResponseTypes.Code, Permissions.Prefixes.Scope + "kun.api"]);
  var registration = new IdentityClientRegistration { Application = desktop, Resources = ["https://api.example.com"] };
  ```
- `resource`（RFC 8707）按客户端登记的 `Resources` 收窄访问令牌受众，有两层检查：
  - 第一层：请求里的每一项都须逐字命中该客户端的白名单，否则整个请求 `invalid_target`，含别的客户端登记的资源；令牌端点先认证客户端再查这一层。OpenIddict 自带的同名检查按规范化 URI 比较，只有主机的标识（如 `https://api.example`）永远对不上，所以用 `DisableResourceValidation` 关掉，由本组件在同一位置接管；资源标识照配置原文使用，不补结尾斜杠。
  - 第二层：OpenIddict 的客户端 `rsrc:` 权限，由 `Resources` 推导、随客户端镜像写入，宿主不要另写；写了白名单之外的 `rsrc:` 权限，启动校验失败。
  - 不带 `resource` 时，单资源客户端按登记缺省；多资源客户端必须指定，否则 `invalid_target`，免得一张令牌带上全部受众、在资源服务器之间重放。显式请求多个资源时令牌带多个受众。
  - 换码与 refresh 可以用 `resource` 在原授权内收窄，不能扩大；收窄后的集合也是新 refresh token 的上限。被拒的 refresh 请求不消耗 refresh token。
- client_credentials 签发身份 access token，内部调用仍经 Kun.Gateway 的 S2sTokenIssuer 换成冻结的短期 S2S 契约；不把 15 分钟外部令牌直接当作 S2S。令牌不携带权限码；业务授权仍由 Authz 判断。
- 默认交互、prompt=none 与 prompt=select_account 受支持。`select_account`（外壳切换租户，S1-YUE-002）：账号 Cookie 仍有效时 302 到同源选择页 `Accounts.SelectionPath`（缺省 `/login/select-tenant`），附 `return_url` = 去掉 prompt 的授权请求原地址（同源相对路径，不是开放重定向）；页面经 `POST /api/identity/session/switch` 与 `/login/select` 换会话后回到 return_url 签新授权码。没有 Cookie 时仍是登录挑战，ReturnUrl 同样去掉 prompt，登录完成后不会再要求选一次；没有内置账号模型的宿主没有选择页，按 interaction_required 拒绝。`none` 不得与 `select_account` 并用（invalid_request）。明确要求重新认证（login）或同意（consent）时返回 interaction_required，不能静默复用旧 Cookie；要不要确认由客户端类型决定，不由请求指定，所以发现文档的 `prompt_values_supported` 不列 `consent`。公开客户端带 `none` 且已登录时回 consent_required（见上文公开客户端的确认）。max_age 缺少可信 auth_time 或已过期时拒绝。
- id_token 带标准 `name` claim：成员显示名，平台身份取自然人显示名；换码与刷新时按账号会话校验的当下事实覆盖。访问令牌与用户信息端点不带 name，资源服务器不该依赖显示名。
- OAuth/OIDC 协议错误由 OpenIddict 按协议输出；宿主自己的 CSRF 等错误使用 ErrorDetail。

## 登出、密钥与日志

GET /connect/logout 只展示确认表单；POST 必须通过 antiforgery 检查。会话对应的授权族吊销、账号会话行吊销（原因 `logout`）与后通道待投递记录在同一数据库事务提交，再撤销浏览器 Cookie。后台投递使用 FOR UPDATE SKIP LOCKED 协调副本，每秒检查，HTTP 最长 5 秒，失败逐步退避至 60 秒后继续重试。接收方按 issuer/client/sid 幂等吊销；重试会重新签发短期 logout_token。已从可信配置移除的客户端不会继续发送到旧地址。后通道只向登记的精确 HTTPS 地址发送，禁止自动重定向；Development 的 loopback 接收器仅用于本机验收。登出与会话中心的旁路共用同一处协议收尾（`IdentityProtocolSessions`），登出发的是 `identity.logout.v1`；Redis 索引、强制下线、并发控制与修订见上文「会话中心」。

带密钥的客户端结束账号会话：`POST /connect/session/end`（S1-IDP-046）。依赖方（比如网关）在人点「退出登录」时服务端对服务端地调它，连身份服务里的那次登录一起结束，浏览器不离开页面，任何令牌都不进地址。这是 Kun 私有的端点，不是 OIDC 标准的一部分：标准的结束会话端点是浏览器流程，没有客户端认证这一步；上面的 `/connect/logout` 确认表单照旧保留。契约是 [session-end.openapi.json](../../contracts/identity/v1/session-end.openapi.json)。

- **请求**：表单，只带 `sub` 与 `sid`（客户端登录时验过签的 id_token 里的两项）。不带令牌，访问令牌与身份令牌过期以后照样能用；依赖方不用为此多存任何东西。请求不读也不写 Cookie。
- **客户端认证**：登记的密钥，`Authorization: Basic` 或表单里的 `client_id` 加 `client_secret`，只能用一种（并用是 400 `INPUT_INVALID`）。客户端不存在、不在宿主登记的客户端里、是公开客户端、密钥不对，都是 401 `UNAUTHENTICATED`，答复相同。客户端还要有结束会话端点的权限（`ept:end_session`，平台宿主登记的官方客户端都有），没有是 403 `AUTHZ_DENIED`。公开客户端没有密钥，不能用。
- **只能结束签给自己的会话**：这个客户端在这个会话上持有过授权才行（授权登记时记着它所属的账号会话）。会话不存在、只签给了别的客户端，都是 404 `NOT_FOUND`，不透露会话存不存在。
- **幂等**：会话已经结束时照样 204。重复调用、并发调用、与浏览器里的 `/connect/logout` 同时进行，都不出错，后通道登出每个客户端只登记一次，登出事件每个会话一条。
- **结束以后**：与浏览器里的登出是同一处（`IdentityProtocolSessions.EndAsync`）。账号会话行即时吊销（原因 `logout`），旧的账号 Cookie 换不到授权码；这个会话名下各客户端的授权与令牌吊销，响应返回时它们的 refresh 已经被拒；登记了后通道登出地址的客户端收到 `logout_token`（调用方自己也收到）；发 `identity.logout.v1`。宿主自带账号服务时没有内置的会话表，只做协议侧的收尾。
- **发现文档**：端点地址以私有元数据 `kun_session_end_endpoint` 公布，依赖方读到它才走这条路。
- **公开客户端不受牵连**：公开客户端（桌面端这类）登录后有自己的一份账号会话（见「会话中心」），带密钥的客户端在它那份会话上没有授权，结束不了它；浏览器那次登录结束，它的 refresh 与 userinfo 照常。只有升级以前签出、还挂在浏览器会话上的旧令牌会随那次登录一起失效。

签名与加密均使用 RSA 证书，允许同时配置多张证书。轮换时先向所有副本配置新旧密钥的重叠集合，再启用新密钥；旧解密密钥须保留到相关授权码、refresh 等材料到期，旧公钥保留到依赖方缓存与令牌有效期结束。证书变更通过配置及进程重启生效，不宣称文件监听或自动轮换已交付。

OpenIddict 的低级日志及 ASP.NET Hosting 的请求日志可能包含令牌或 id_token_hint，因此宿主装配将这两个类别限制为 Warning 及以上；不要用更具体的类别设置放开它们。账号服务的日志与审计不含密码、验证码、票据、原始标识与原始 sid：全部日志点都是 `[LoggerMessage]`，参数与模板里没有会话标识（测试用源码扫描加反射把关），登录审计只留 sid 的哈希。`POST /sessions/{sid}:revoke` 的路径含会话标识：宿主的 ASP.NET 请求日志已限制在 Warning，但网关与入口控制器的访问日志不在本组件控制范围，部署须对该路径脱敏。

## 错误码

`IdentityErrors` 在挂载时登记到 `ErrorCatalog`，卸载即撤销：`INVALID_CREDENTIALS` 401、`ACCOUNT_LOCKED` 423（可重试）、`ACCOUNT_DISABLED` 403、`LOGIN_TICKET_INVALID` 401、`TENANT_NOT_ACTIVE` 403、`NO_AVAILABLE_TENANT` 403、`CAPTCHA_REQUIRED` 428、`CAPTCHA_INVALID` 400、`MFA_UNAVAILABLE` 503；业务类 `PASSWORD_POLICY_VIOLATION`（参数 `rule`）、`PASSWORD_REUSED`（参数 `count`）、`CURRENT_PASSWORD_INVALID`、`IDENTIFIER_IN_USE` 409、`LAST_VERIFIED_IDENTIFIER` 422、`LAST_LOGIN_METHOD` 422、`ACCOUNT_IN_USE` 409；连接器登录（业务类）`AUTH_CONNECTOR_STATE_INVALID` 422、`AUTH_CONNECTOR_DENIED` 422、`AUTH_BINDING_CONFLICT` 409、`AUTH_BINDING_EXPIRED` 422，这四个码沿用认证页族规格的 `AUTH_` 前缀，与上面不带前缀的登录码命名不同；新增成员遇到已被占用的标识复用 `IDENTIFIER_IN_USE`（S1-IDP-017，R163）；配额满额复用 Tenancy 的 `CARDINALITY_USER_LIMIT`（422，参数 `limit`）。这些码都归本组件（owner `kun.identity`），不进平台内置目录 `contracts/v0/error-codes.json`；连接器四个码的导出样例在 `contracts/v0/fixtures/error-catalog.valid.json`，测试比对防漂移。连接器代持授权（ADR-025，连接器是第三方的 MCP 服务）的七个码也在 `IdentityErrors` 里，随挂载一起登记（S1-IDP-051）：业务类 `CONNECTION_NOT_ENABLED`、`CONNECTION_REQUIRED`、`CONNECTION_REAUTH_REQUIRED`、`CONNECTION_SCOPE_INSUFFICIENT`（都是 409）、`CONNECTION_FLOW_STATE_INVALID`、`CONNECTION_DENIED`（都是 422），协议类 `CONNECTION_ADDRESS_NOT_ALLOWED`（502）。账号页与经网关的查询和管理接口已由 S1-IDP-049 实现（见上文「连接器代持授权」）；代发与用量计数接口归 S1-IDP-050，契约在 `contracts/identity/v1/connections-account.openapi.json` 与 `connections-gateway.openapi.json`，导出样例同在上面那个 fixture 里。

## 对其他任务登记的接口

- **S1-TEN-003**：`ITenantMembershipProvisioner`（服务键 `TenantProvisioning.MembershipKey`）按 (成员 ID, Person) 幂等建立租户管理员 Membership；`TenantAdministrator.SubjectId` 即 Person 的 `sub`，必须是已存在的 Person，也是开通第 7 步授予 `tenant.owner` 的主体。组件就位后第 5 步由 `skipped` 变为 `succeeded`。
- **S1-TEN-004**：成员创建经 `ITenantQuota.EnsureCanAddUserAsync(currentUsers, kind)`，在同一事务内持租户级计数锁；租户管理员计入，具备平台资格的 Person 不计；`ITenantUserCounter`（`TenantSettings.UserCounterKey`）给出真实人数。
- **开户与自助开通（R163）**：`IIdentityAccounts.IsIdentifierVerifiedAsync(identifier)` 按原值精确回答手机号或邮箱是否经本人验证（掩码不够精确；用户名返回 false）。`ClaimPersonAsync(PersonClaim)` 是自助开通的认领端口：申请人已用验证码证明持有这个手机号或邮箱，而它在该自然人上还没有经本人验证时，一个事务里换成申请人的密码与显示名、把标识标为已验证，与改密一样使既有会话失效并递增身份修订；自然人不可用、具备平台资格、已加入任何租户（登录索引非空）、标识不属于他或已经验证过时返回 `CONFLICT`。两者在接口上有缺省实现（未验证 / 不支持），宿主自带账号服务时可不实现。
- **S1-TEN-010**（R110）：`IIdentityAccounts.ResetPasswordAsync` 是运营重置密码的端口——旧凭据立即失效、默认下次登录强制改密、使既有会话失效、发布不含密码的改密事件。`PasswordReset.UnlinkExternalIdentities` 为 true 时，提交后再逐个租户解除该 Person 的全部外部身份绑定（软删除），解除了绑定的那个租户事务同时递增身份修订并吊销该 Person 的全部会话（原因 `password_reset`），运营指定租户管理员时的重置用它（R163）；缺省 false，本人忘记密码时的重置不动绑定。单个解除 `UnlinkExternalIdentityAsync` 同事务递增身份修订，已建立的会话不吊销。`Person.HasPassword` 表示是否设有密码，只靠外部身份登录的账号（JIT 建出的）为 false。运营替换租户管理员时，新管理员经 `CreateMembershipAsync` 建立或补齐管理员成员；原管理员的管理员标志经本任务新增的 `SetTenantAdministratorAsync(membershipId, false)` 撤销。它与成员创建持同一把计数锁、不做配额判定，标志变化才递增成员修订；已清除或已从目录删除的成员返回 `NOT_FOUND`。
- **S1-IDP-004**（本任务）：会话中心已就位，见上文「会话中心」。对其他任务登记的接口见下面三条。
- **授权任务（S1-AZ-004 / S1-AZ-009）**：同进程宿主里，`kun.authz` 在授予变更提交后，对受影响的 user 主体在其租户作用域内调用 `IIdentityAccounts.BumpIdentityRevisionAsync`。主体不是 GUID 或返回 `NOT_FOUND` 时跳过。之后用返回值抬高 PEP 的修订下限。PEP 比对令牌 `identity_revision` 与缓存快照由授权侧负责，陈旧令牌回 401。拆分部署下，本组件对 `authz.grant.changed.v1` 的订阅处理器由 S1-IDP-012 交付；同进程宿主不登记它。
- **S1-EVT-002（事件消费端）**：宿主在事件总线配置里调用 `AddKunIdentitySessionHandlers()`；订阅投递由消费端接线，在此之前租户冻结 / 到期靠后台对账兜底。
- **S1-GW-001（网关）**：`ForwardedClaimTypes` 白名单须包含 `identity_revision`。
- **S1-IDP-006**：`IAuthenticatorFactorRegistry` 与 `MFA_UNAVAILABLE` 的不降级行为；租户级登录策略覆盖。
- **S1-IDP-007**（本任务）：连接器登录已就位，见上文「连接器登录」。`LoginInput.ConnectorId` 只接受服务端自己签发的连接器票据；该租户看不见的连接器仍是 `#/connector_id`。
- **S1-IDP-008（企业微信）**：实现 `IIdentityConnector`（工作台免登另实现 `IImplicitIdentityConnector`），在自己的 Apply 里 `ctx.IdentityConnectors().Register("wecom", …)`；回调、绑定与会话签发都复用这里，不另起回调路由。
- **yue / 外壳（S1-YUE-002 / S1-YUE-012）**：认证页族作为本宿主同源的静态制品（工作区包 `packages/kun-identity-ui`，经 `UseKunIdentityPages` 托管，账号 Cookie scheme 的 `LoginPath` 指到 `/login`，选择页为 `Accounts.SelectionPath`）：登录页按 `GET /connectors?tenant=` 渲染连接器按钮；界面落点路由 `/login/connector/{connectorId}?flow=` 读流程并按 `next` 驱动确认绑定页；选择页 `/login/select-tenant?return_url=` 调 `POST /session/switch` → `/login/select` 后回到 return_url。外壳本身只经依赖方（Identity.Client / 网关 BFF）的 `/auth/login?prompt=select_account` 发起切换，浏览器零令牌。
- **S1-IDP-006**：JIT 的租户策略目前读本组件在租户设置里的 `connectors:jitProvisioning`；租户级设置 Schema 与运营界面随 IDP-006 一起接入。
- **S1-IDP-018（成员管理页）/ S1-AZ-005（授权页）**（S1-IDP-017）：新增成员走 `POST /api/directory/members`，契约在 `contracts/identity/v1/directory-members.openapi.json`。字段错误的位置是 `#/identifier`、`#/display_name`、`#/initial_password`、`#/account`，可以直接落到表单项上；标识已被占用返回 409 `IDENTIFIER_IN_USE`。结果的 `restored` 为 true 时是恢复了本租户删过的成员，他沿用原有密码，页面不要提示「初始密码」。新成员已有 `tenant.user`（R158），授权页只管其他角色。外壳经网关调目录接口的方式待 S1-IDP-021。

## 验收

`DirectoryTests` 使用实际 PostgreSQL 16、受限角色、生产迁移与 Kestrel：覆盖组织/岗位移动、循环和深度拒绝、含成员拒删、租户类型字典、责任人、多归属/主归属、档案 1:1、直连 RLS 与跨租户复合外键、10 人含 2 管理员的批量三态、同租户会话吊销且其他租户不受影响、软删除不复活、平台超管不出现在成员列表、CSRF/未知字段/卸载 404、并发归属与删除及互相移动。`CustomerCommandTests.DirectoryCapability.cs` 在真实 Identity/Registry/Authz/Capabilities/PostgreSQL 装配下验证实际生成 tool 与冻结目录 Schema、同键回放/变更冲突、重新启用后重放不再次禁用、吊销事件与审计不重复、非管理员/跨 scope/已吊销会话/卸载拒绝；测试使用真实生成表面组装独立测试制品，产品 x-skeleton 不变。`DirectoryContractTests` 覆盖深度与状态机及物理清除安全边界，迁移测试校验模型无漂移及九张租户表的 FORCE RLS。S1-IDP-010：`DirectoryQueryTests` 在同样的真实环境里验证上级链（空缺占位、跨组织父链、组织回溯去重、主岗位变化后随之变化）、直属主管与部门负责人、下属与子孙是上级链的反查、成员检索与按 id 批量（不搜联系方式、通配符按字面、只回本租户可见成员），以及用真实会话调遍目录契约的每个 GET 端点与查询参数、响应按契约 Schema 严格校验；`DirectoryEventTests` 验证目录写入同事务发出 `directory.*.v1`（载荷符合 Schema、不含名称姓名、失败写入不留事件）、账号入口的状态变化与重新启用同样发事件、修订行受 RLS 保护；`DirectoryAgentContractTests` 核对 Agent 契约与实际 GET 端点逐一对应、示例符合 Schema、Schema 与目录记录序列化逐字段一致、前端业务组件（`@cavailab/kun-biz`）契约的目录部分逐字段一致（读钉住的副本 `tests/Kun.Identity.Server.Tests/Contracts/biz.openapi.json`，它与安装的包逐字节相同由根 `pnpm ui:test` 核对）。

S1-IDP-017 的用例同样跑在真实环境里：
- `DirectoryMemberAddTests`：新建自然人，新成员登录本租户、首登改密并拿到授权码；响应、Outbox 与日志不含密码；标识已被占用返回 409、指定的账号已被占用时报账号、字段错误带位置，都无写入；配额满额、并发争抢最后一个名额、与账号端口建成员对撞、成员计数锁被占用时等待；从目录删除释放名额，重新新增恢复原成员；非管理员、平台会话、匿名、缺防伪与多余字段都无写入；跨租户不可见；两个租户并发加同一个新号码。
- `DirectoryMemberContractTests`：成员管理契约与实际端点、请求体和响应逐字段一致。
- `CustomerCommandTests.DirectoryMemberAdd.cs`：在真实 Authz、Audit 与能力目录下验证初始角色 `tenant.user` 的实际判定、能力元数据（write、confirm、pii、不对 Agent 暴露）、回执口径、标识已被占用时不授予角色、恢复原成员后只留 `tenant.user`，以及标准入口与 HTTP 入口审计记录的操作人、成员与条数。

真实 PostgreSQL（受限应用角色、强制 RLS）、真实 Redis、Kestrel、OpenIddict 与已发布 Kun 2026.10.14 客户端：协议面（PKCE、nonce、refresh 轮换与跨宿主整族吊销、机器身份、受众、撤销与内省、CSRF 与后通道验签；RFC 8707 resource 的白名单、两层检查、多资源客户端必须指定与收窄见 `ResourceIndicatorTests`；公开客户端不带密钥换码与刷新、本机回环回调的端口、不带 PKCE 与客户端凭据被拒、会话吊销与账号停用后刷新失败见 `PublicClientTests`；带密钥的客户端不靠浏览器结束账号会话见 `ClientSessionEndTests`（旧账号 Cookie 要重新登录、同会话其他客户端的 refresh 失效并收到后通道登出、跨客户端与不存在的会话同样被拒、公开客户端与没有权限的客户端被拒、重复与并发调用及与浏览器登出并发）与 `ClientSessionEndContractTests`（契约与端点一致）；公开客户端每次授权都要人确认见 `PublicClientConsentTests`：已登录也不静默签发、允许只对这一次请求且只用一次、换端口或换 challenge 的请求沾不到、切换工作空间后不作数、拒绝回 `access_denied`、超时作废、决定只能带防伪令牌 POST、`prompt=none` 回 `consent_required`、机密客户端不问、审计与日志）；账号模型（并发创建不碰撞、绑定守卫的结构化错误、历史不可复用、状态与修订、外部身份）；登录流水线（审计、限流与并发、强制改密、选择与切换、租户状态、平台身份、MFA 不降级、其他因子、验证码、会话有效性；`LoginRevisionTests`：包一层真实的密码因子，在密码验证通过之后、建立会话或签发票据之前改变身份修订，以及在票据签发之后、兑换之前改变，覆盖直接建立会话、选择、切换与首次改密，兑换与重置并发不死锁；没有记下修订的票据一律不兑换，修订仍为 0 的账号也一样）；账号 HTTP 面端到端（登录 → 选择 → 授权码 → 令牌 → 切换 → 旧刷新被拒）；会话中心（改密 / 强制下线 / 登出后即时失效与旁路送达、并发上限含并发登录、单端模式、修订递增与旧令牌被拒、租户冻结的处理器与对账、Redis 索引的登记 / 墓碑 / 修复 / 宕机降级、管理面三种视角、两个副本竞争同一批吊销时事件恰好一条、日志卫生）；连接器登录（`ConnectorFlowTests`：假连接器 TCK 的清单校验、state 篡改拒绝、回调幂等含并发，确认绑定、冲突不泄露、过期与重新认证窗口、取消、重置密码后待确认的流程作废与可选解除绑定、解除绑定与签发会话的先后（测试宿主的语句闸门停在查找绑定的语句执行完之后、或连接器票据写入之前，其间解除绑定；会话写入停住、建立会话的事务持有 Person 行锁时发起逐租户解除，解除在它提交之后完成并吊销这个新会话）、逐租户解除之后旁路收尾照常送达且立即唤醒会话中心的处理器、确认绑定以认证时的身份修订为准、JIT 与配额、租户 scope 过滤与遮蔽、详情不回传密钥；`AuthentikConnectorTests`：容器里的真实 Authentik 经通用 OIDC 连接器走完首次绑定、再次登录与同租户重复绑定被拒）。CRM 联调把本组件挂进真实的 Tenancy 宿主：开通编排第 5 步、用户配额 5 的第 6 个成员被拒、真实租户目录对 pending 租户拒绝登录，以及租户管理员登录后只看到本租户数据、以 A 的令牌请求 B 的记录是 404，以及真实 Tenancy 状态机冻结租户后该租户会话立即失效、refresh 被拒、对账持久吊销并发出事件，恢复后可重新登录。

S1-IDP-047 的用例（`ClientSessionTests`）同样跑在真实环境里，验证公开客户端自己的会话：令牌的 `sid` 是自己那份、换码时才建、内容照搬浏览器会话、绝对寿命从点「允许」起算；会话列表里单独一行、可单独下线；浏览器登出与切换工作空间以后刷新仍成功；吊销刷新令牌只结束自己那份，机密客户端吊销令牌不结束会话；改密、重置、停用、成员停用、租户冻结、全部下线照旧覆盖；批准以后身份修订变了或浏览器会话没了，换码被拒、不留会话；校验串不对时不建会话；授权码重放与并发换码不多建会话，没有令牌可用的会话随对账结束；换码与全部下线并发时不漏会话；单端模式与并发上限；平台身份；机密客户端全程不变；升级前签出的授权码与令牌照旧工作；迁移在已有数据上直接跑。平台宿主里的同一条流程在 `PlatformIdentityHostTests` 第十二步。

## 模型体验

协议与账号端点不派生登录、刷新或密码相关 capability；模型不会由本组件获得签发、重置密码或登录能力。目录禁用是经 SDK 从实际绑定派生的标准写能力，带 confirm 和人工确认元数据，实际 S1 执行只接受已认证并仍有效的租户管理员。新增成员同样是标准写能力，但输入含初始密码，不对 Agent 暴露（humanOnly）。

## 已知限制与延期项

- MFA 的登记、挑战与校验（TOTP、短信）属于 IDP-006；此前已登记第二因子的账号一律拒绝登录，没有降级路径。
- 已吊销 / 已过期会话行的历史清理（保留期与归档）不在本任务内；订阅投递的接线（S1-EVT-002）未交付，接线前租户冻结靠对账兜底；授权变更触发修订递增在同进程宿主已由 `kun.authz` 直接调用（S1-AZ-009），拆分部署的订阅处理器归 S1-IDP-012。
- 管理面的权限判定是内置规则（本人 / 平台身份 / 租户管理员），待授权引擎的 PEP 接入后改为权限点加数据范围。
- 账号合并不在 S1。JIT 建号是先建 Person、再建成员并绑定的几步操作（Person 与成员分属全局与租户作用域）；配额已预先检查，但若建成员时并发撞上配额或数据库出错，会留下一个只带上游邮箱标识的 Person，需要运营清理。一个成员在同一连接器下可以绑定多个外部身份，是否限制为一个待产品裁决。RP/外壳接入属于 IDP-005 与 yue 任务。
- 连接器流程表的过期行在每次发起时顺带清理（结束超过一天的），没有独立的后台清理任务。
- 新增成员的初始角色授予与身份事务不是同一个数据库事务。授予成功后、身份事务提交失败时，会留下一条 `tenant.user` 绑定：新建时它指向一个没落库的自然人 id，恢复时指向仍处于删除状态的成员，都登录不了本租户，所以它不起作用；重试新建会另起自然人 id、另行授予，重试恢复复用这条绑定。租户的内置角色由开通时的授权步骤建立，没建内置角色的租户（例如挂 Authz 之前开通的）新增成员时授予报 `NOT_FOUND`，整笔回滚。
- 恢复原成员时不使用这次给的初始密码，他沿用自己的凭据；从没登录过的账号恢复后仍须用第一次的初始密码首登。要改，须连同「租户管理员重置成员密码」另行设计（R163）。
- 从目录删除的成员不计入名额，自然人与标识保留以便恢复，所以删掉的成员仍占用他的手机号或用户名；注销账号、释放标识另行设计（R163）。
- 登录失败的 IP 维度限流与设备指纹不在本任务内（账号维度的限流、锁定与验证码已交付）。
- identity profile 的完整宿主组装与 `kun add` 产品入口仍待上述组件接入；本任务没有发布 NuGet 制品或部署到集群。

## 清单入口与代码派生

`plugins/kun.identity.server/.kun-plugin/plugin.json` 的稳定入口是 `IdentityServerComponent`，允许 global scope，依赖 `Data` 与 `Tenancy`，提供 身份服务、账号、登录流水线、因子、成员开户与用户计数及组织目录七个 Definition 服务键。固定使用内置账号模型 `new IdentityServerPlugin()`；接收外部账号实现的构造器仍是宿主适配构件，其不同依赖与输出不混入此清单。

入口的 `Inject`、独立服务声明与 `ComponentConfiguration.Schema` 是清单代码字段及配置 Schema 的来源；通过 `kun-plugin sync` 更新组件目录，再用 `check` 验证漂移。元数据补齐不替代真实安装验收；清单去掉 `x-skeleton` 只依据平台宿主预装这一条路径（R150 ①），`kun add` 独立安装另行验收。

## 集成中心

平台宿主在身份分支中装配集成中心，管理端经网关的运营受众访问 `/api/integrations/`。读写均要求平台超级管理员，网关会话写入需附防伪令牌。连接、模板与场景绑定带修订号存入身份数据库。写冲突返回 409，读取最新修订后再提交。

短信模板选择一个标为短信用途的云账号。阿里云填写签名、审核模板编号和变量名，腾讯云填写签名、应用 SDK AppID、地域、模板编号和参数顺序。邮件模板选择一个发件邮箱，可设置主题、HTML 正文与纯文本正文。验证码变量是 `{{ .Token }}`，收件人和有效分钟数分别为 `{{ .Email }}`、`{{ .ExpiryMinutes }}`。

登录方式的设置也在这组运营接口下（`/api/integrations/login-methods`），见「登录方式的后台配置」。

已有部署提供的短信和邮件连接在集成中心以只读来源显示，仍从部署挂载的文件读取凭据。管理端新增的凭据经 ASP.NET Core Data Protection 加密后保存。各副本应共享并持久化 `Identity:DataProtectionKeysDirectory`，备份和还原数据库时一并保留密钥环。升级先运行迁移，再启动新版本。登录和注册的模板分别配置；注册仍须开启部署的自助注册开关。

### 原生应用清单

宿主可在可执行文件旁的 `applications/` 放置 `<code>.json`，重启后读取。该目录仅由部署管理员写入。随包提供的兼容清单见 `OrgConsole/Applications/`，同编码的部署清单优先。由应用发行包交付清单，前后端使用同一版本。清单不接收后端地址或凭据来配置代理。

第一版使用 `schemaVersion=1`。应用声明编码、名称、图标、排序、默认开通状态、默认入口与有序页面，每页声明菜单编码和操作列表。路由在清单之间唯一。加载时拒绝入口缺失、重复权限点和重复路由。只在缺少应用、菜单或动作时补充，已有空间的开通状态、打开方式和按钮标识保持不变。移除或重命名权限点需要单独迁移旧授权。
