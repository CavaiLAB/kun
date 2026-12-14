# platform 生产宿主

入口是本目录 `Program.cs`，可执行项目为 `Kun.Platform.Host.csproj`，是 platform profile 的生产启动项目（S1-DEP-009），随 jiangxin-platform 镜像发布。它按仓库交付的 platform profile 装配平台插件树，只认网关签发的 S2S，承载面向用户的平台表面（能力目录、导航、外壳目录、平台控制台目录、有效权限）与平台运营接口（租户运营）。组件的契约与安全行为以各组件的主文档为准，本宿主只做组合。staging 首次部署（S1-DEP-011，R143 / R150）用同一宿主并入身份分支：配置 `Identity:InProcess=true` 后，身份服务与开通申请组件进同一插件树，见下文「同进程身份分支」；不配置时宿主保持 S1-DEP-009 的形状。

## 装配

`Program.cs` 只调用 `PlatformHost.RunAsync`。装配拆成可组合的四步，后续宿主任务经扩展登记复用，不改 `Program.cs`：

1. `CreateBuilder`：配置源依次是 `appsettings.json`（及环境名文件）、`KUN_` 前缀环境变量、命令行；内容根是程序目录。
2. `AddKunPlatform`：读设置、收扩展登记、合成 profile、登记宿主 DI 与插件树运行时。
3. `UseKunPlatform`：ErrorDetail → 网关 S2S 认证 → 按令牌 `tenant_id` 进入租户 scope（平台身份不进任何租户）→ 授权 → 插件端点可见性 → 授权 PEP（生产模式）。
4. `MapKunPlatform`：健康端点、平台表面、运营接口与扩展端点。

profile 的合成顺序是：platform profile 的组合包（base / shell / model-gateway）→ 宿主 overlay [`platform.overlay.yml`](platform.overlay.yml) → 扩展 overlay → 环境 overlay（`--patch <文件>`，可重复，或 `Profile:Patches`）。宿主 overlay 只做两件与环境无关的事：关掉本宿主没有 Provider 的条目，以及让 data 条目不带 `connection`（本宿主按登录分别绑定数据上下文）。config 条目暂用读宿主配置根的 `kun.config`，Apollo 联调归 S1-DEP-005。

合成后的每个启用条目都必须在宿主目录里有 Provider（内置目录见 `PlatformComponents.BuiltIn`，扩展经 `AddComponent` 登记），且组件清单的 `runtime.entry` 与目录项一致；没有 Provider 的启用条目让宿主拒绝启动，不会静默跳过。每个条目的组件文件夹就是它的预装制品：

- 第一遍按清单声明校验组件文件夹，用 metadata 编译权限目录，交给 Authz 的 Provider。
- 第二遍用实际 Provider 再校验一次（清单 `inject` 必须等于 Provider 的依赖，清单 `provides` 必须都在定义里），得到交给 Registry 的预装绑定。命令型工具的绑定只认组件代码派生的能力（入口程序集里 SDK 生成的元数据），不在其中即拒绝。
- 声明了 UI 清单的条目包上导航包装：清单 `scopes` 只含 `global` 的平台组件（如 `kun.tenancy`）进平台控制台目录，其余进租户的外壳目录与菜单。

全部条目 Ready、Registry 启动监听之后 `/readyz` 才返回 `ready`。停机先停 HTTP，再逆序卸载插件树。

### 扩展登记

`PlatformHost.RunAsync(args, extend, configure)` 的 `extend` 拿到 `PlatformHostComposition`，可以：

| 方法 | 用途 |
|---|---|
| `AddComponent` | 登记目录项（module 应用或扩展组件）：组件 ID、清单 `runtime.entry`、实例工厂与宿主 DI 登记（数据上下文用 `AddAppData` / `AddData`）。 |
| `AddComponentDirectory` / `AddPatch` | 额外的组件根目录与扩展 overlay（例如把 module 应用的条目加进全局 scope）。 |
| `AddEvents` / `AddMediator` | 并进同一次 `AddKunEventBus` / `AddKunMediator`（Kun 的事件类型表只认第一次；中介者的登记可以叠加，这里收在一处）。module 应用的能力处理器经 `PlatformRuntime.Tenant(id)` 取租户视角的上下文。 |
| `AddLifecycleHooks` | Lifecycle 的 module 钩子。 |
| `AddOperations` | 运营接口：`map` 映射到运营端点组，组里的端点只收受众 `jiangxin-operations`；`prefix` 声明这组端点所在的路径范围（与网关路由表里指向运营簇的前缀对应，不以斜杠结尾）。S1-DEP-011 用它挂开通申请的运营接口。 |
| `MapEndpoints` | 其它端点（走平台受众），不能放在运营前缀下。 |

运营端点组与声明的运营前缀在启动时核对：组里的端点必须在某个运营前缀下，运营前缀下的端点必须都在组里（与路由一样不区分大小写），不一致即拒绝启动。

集成测试 `PlatformHostTests` 就是这样把参考应用作为 module 应用并进插件树的。

### 同进程身份分支（S1-DEP-011）

`Program.cs` 把 [`PlatformIdentity`](PlatformIdentity.cs) 的 `Extend` 与 `Configure` 交给 `RunAsync`。两者只在 `Identity:InProcess=true` 时生效（R150 ①）：

- `Extend`：经 `AddComponent` 登记 `kun.identity.server` 与 `kun.tenancy.signup` 的目录项与数据上下文；内置扩展 overlay [`identity.overlay.yml`](identity.overlay.yml) 把 `identity` 条目由 `kun.identity.client` 换成 `kun.identity.server`、启用它，并加 `tenancy.signup` 条目，issuer 由环境 overlay 给；身份事件并进同一次 `AddEvents` / `AddMediator`；开通申请的运营接口经 `AddOperations` 挂在 `/api/signup/applications`、`/api/signup/meta` 两个运营前缀下（受众 `jiangxin-operations`）。
- `Configure`：身份分支以 `IStartupFilter` 排在平台管线之前，按路径接手 `/api/identity/**`、`/connect/**`、`/.well-known/**`、认证页族 `/login`、申请人接口（`/api/signup/verifications`、`/session`、`/code-availability`、`/me/**`），给出公开页构建产物时还有 `/signup/**`。这些请求不经平台管线（网关 S2S、租户 scope、授权 PEP），各自用身份服务与开通申请组件的认证。目录接口 `/api/directory/**` 不在分支里，由网关以 S2S 转来、走平台管线。

同进程后，经本宿主做的授权变更由 Authz 经进程内的身份账号端口递增该成员在租户内的身份修订，并抬高 PEP 的修订下限（S1-DEC-027 / S1-AZ-009）：旧令牌经网关调平台表面一律 401，网关换令牌后恢复。本宿主不登记身份侧的授权事件订阅，避免双递增。

身份分支要求 HTTPS issuer 与 RSA 签名、加密证书（含私钥）。`Identity:AllowLoopbackHttp` 只在 Development 且 issuer 是回环地址时生效，只给集成测试用。TLS 在反向代理上终止时（staging 是边缘主机 → WireGuard → Traefik），配置 `Identity:TrustedProxyNetworks` 与 `Identity:ForwardLimit`，分支从可信代理的 `X-Forwarded-Proto` 恢复 HTTPS、从 `X-Forwarded-For` 恢复客户端地址；不配置时不采信任何转发头。转发头只在身份分支里处理，平台管线只认网关 S2S，不需要它们。

## 认证

只装网关 S2S 的两个 JWT 方案，共用网关的签发方与 JWKS（`S2S:JwksUri`，网关的 `/.well-known/jwks.json`，未知 kid 时刷新）：

- 受众按路由实际匹配到的端点选，不按路径写法（R144）：运营端点组（租户运营接口，以及经 `AddOperations` 挂上的端点）只收受众 `jiangxin-operations`，其余端点只收 `jiangxin-platform`。端点路由不区分大小写、忽略结尾斜杠，所以 `/api/Tenancy/tenants/` 与 `/api/tenancy/tenants` 是同一个端点、受众相同；认证排在路由之后。受众错配、多受众、签发方不符、过期或未生效、非 RS256、签名不符都是 401。
- 没有匹配到端点的请求（404，方法不符的 405）不执行任何处理器，按声明的运营前缀（`/api/tenancy` 与经 `AddOperations` 声明的前缀，不区分大小写）选运营受众，其余选平台受众：网关签运营受众转来的这类请求得到 404 / 405，不会被外壳当成会话失效的 401。
- 兜底授权策略要求已认证：没有声明授权要求的扩展端点也拒绝匿名；带组件端点绑定却没有声明权限点的端点由 PEP 按生产模式缺省拒绝（已认证也 403）。
- 不认浏览器 Cookie，也不认身份服务签发的外部访问令牌；载荷即主体快照，接受 user / service / agent 主体。
- 带 `act` 的委托主体由能力目录、执行入口、有效权限、运营接口与命令管道各自拒绝（执行入口与不存在一样 404），与参考宿主相同；S1 不开放委托。
- 平台身份（没有租户）访问租户表面 401；平台控制台目录只给平台身份，带租户的请求 404。

宿主根容器里只有一个身份适配器，平台表面、运营接口与同进程 module 应用的命令管道读同一份已验证快照（S1-YUE-015 裁决 ④）。

## 启动输入

`appsettings.json` 给出不含凭据的配置结构，部署前把示例地址换成当前环境的值。

| 键 | 说明 |
|---|---|
| `Root`（环境变量 `KUN_Root`，镜像里是 `/app/kun`） | profile 与组件目录的根，必须是绝对路径。 |
| `S2S:Issuer` / `S2S:JwksUri` | 网关的 S2S 签发方与 JWKS 地址。JWKS 必须是 https；集群内走网关的 HTTP 端口时显式设 `S2S:AllowHttpJwks=true`。`S2S:ClockSkewSeconds` 0–60，缺省 0。 |
| `ConnectionFiles:App` | 应用登录（受限角色，按租户 RLS）的连接串 Secret 文件；Tenancy、Authz、Audit、Registry、Capabilities、Lifecycle 与 module 应用都用它。 |
| `ConnectionFiles:PlatformAuthz` / `ConnectionFiles:PlatformAudit` | authz 条目配置了 `platformRole`、audit 条目配置了 `chain.platformRole` 时，两个平台登录的连接串文件。 |
| `ConnectionFiles:Migrations` | 迁移属主的连接串文件，只在 `--migrate-only` 时读。 |
| `ConnectionFiles:Redis` / `ConnectionFiles:EventsBroker` | events 按 Outbox、broker 配置读取。身份服务启用验证码或微信扫码时也使用 `ConnectionFiles:Redis` 共享挑战和限流状态。 |
| `Secrets:MountRoot`、`Trust:PlatformKeys` | 平台信任根公钥的 Secret 挂载点与引用（Lifecycle 核验系统制品签名时解析，每次解析写平台审计链）。宿主固定把 `secretRef://platform/trust/platform` 绑到 `<MountRoot>/kun/trust-platform/public-key`，配置写 `Trust:PlatformKeys:0:PublicKey: secretRef://platform/trust/platform`。 |
| `Profile:Patches`、`Profile:ComponentDirectories`、`Profile:HostOverlay` | 环境 overlay、额外组件目录、宿主 overlay 路径（缺省为程序目录下的 `platform.overlay.yml`）。 |
| `ConnectionFiles:MigrationAdmin`、`Migrations:AppRole`、`Migrations:AuditWriterRole`、`Migrations:GatewayAudit:{TenantRole,PlatformRole,FunctionOwner}` | 只在 `--migrate-only` 时读：数据库管理员连接（离线 DDL 与授权，见下文「Job」）、应用登录的角色名、审计同事务函数属主（独立 NOLOGIN 角色）、网关原生审计的三个角色。不给 `MigrationAdmin` 时只执行包内迁移。 |
| `Identity:InProcess` | 为 `true` 时并入身份分支（S1-DEP-011）。 |
| `Identity:Channels:Registration` | 设为 `true` 并开通邮箱渠道后，允许使用邮箱验证码注册个人账号。企业成员和平台身份另行授权。 |
| `Identity:Channels:Email` | 配置 `Enabled`、`Host`、`From`。默认 `Security=StartTls`、端口 587；隐式 TLS 用 `SslOnConnect`，默认端口 465。需要认证时同时配置 `Username` 和 `PasswordFile`。本地 SMTP 收件箱可在 Development 使用 `Security=Local`、回环地址和显式端口。 |
| `Identity:Channels:Sms` | 配置 `Enabled`、`AccessKeyIdFile`、`AccessKeySecretFile`、`SignName` 和 `TemplateCode`，通过阿里云发送短信。模板验证码变量由 `CodeParameter` 指定，默认 `code`。 |
| `Identity:Channels:Wechat` | 配置 `Enabled`、`AppId` 和 `AppSecretFile`。小程序配置与发布说明见产品仓库，`EnvironmentVersion` 默认 `release`。 |
| `Identity:PagesRoot`、`Identity:SignupPagesRoot` | 认证页族与开通申请公开页的构建产物目录（必须带 `index.html`；镜像里在 `/app/web` 下）。认证页族必填，公开页可省。 |
| `Identity:SigningCertificate` / `Identity:SigningKey`、`Identity:EncryptionCertificate` / `Identity:EncryptionKey` | 身份服务签名与加密证书、私钥的 PEM Secret 文件（RSA，绝对路径）。 |
| `Identity:Clients:N:{ClientId,ClientType,SecretFile,RedirectUri,Resource,DisplayName,DeviceType,Scopes}` | 官方客户端：授权码 + PKCE 与 refresh，不开客户端凭据，回调与 resource 精确登记。可选的 `DeviceType` 是端类型（会话列表与单端模式按它算；小写字母开头，最长 16 位，只含小写字母、数字、`_` 与 `-`）：不写时机密客户端是 `pc`，公开客户端是 `desktop`。端类型是 `desktop` 的客户端发起的登录用登录方式里「客户端」那一列，其余用「网页」那一列（见[身份服务说明](../../src/Kun.Identity.Server/README.md)「登录方式的后台配置」）。`ClientType` 缺省为 `confidential`（网关 BFF）：密钥只从 Secret 文件读，可选的同级字段 `PostLogoutRedirectUri` 精确登记退出后的回跳地址。`ClientType` 为 `public` 时登记不带密钥的公开客户端，见下文「登记桌面端这样的公开客户端」。 |
| `Identity:ServiceClients:N:{ClientId,TenantId,SecretFile,Resource}` | 登记单一租户的服务身份。它通过 `client_credentials` 请求 `kun.api` 与指定的资源，密钥从 Secret 文件读取。 |
| `Identity:Connections:EgressProxy` | 连接器生产独立出口的地址。远端用 HTTPS，本机出口可用回环 IP 的 HTTP。未配置时生产连接器拒绝出网。 |
| `Identity:Connections:Connectors:N:{Id,DisplayName,Resource,Issuer,ClientId,ClientSecretRef,TokenEndpointAuthMethod,Scopes,AllowedInternalAddresses}` | 连接器代持授权（ADR-025）的连接器登记，连接器是第三方的 MCP 服务。启动时只校验字段、不访问对方，不合规宿主起不来。`Resource` 与 `Issuer` 要是 HTTPS；对方解析到回环、链路本地、私有网段等内网地址时，只有逐个 IP 写在这一项的 `AllowedInternalAddresses` 里才连；云元数据地址一律不连，写进名单启动失败。字段与规则见[身份服务说明](../../src/Kun.Identity.Server/README.md)「连接器代持授权：登记、出网与核对」。现在只有登记、出网与元数据核对，授权流程与接口还没有做，登记了也没有人去连。 |
| `Identity:DataProtectionKeysDirectory` | 账号 Cookie 与防伪令牌的数据保护密钥目录。只读根文件系统下必须给出可写目录；多副本时须共享。 |
| `Identity:TrustedProxyNetworks`、`Identity:ForwardLimit` | 身份分支信任的反向代理网段（CIDR 数组，前缀长度不能为 0）与从右往左回溯的跳数上限（1–5，缺省 1；每回溯一跳，上一跳都必须在这些网段里）。恢复出的 scheme 与客户端地址供 OIDC 的 HTTPS 要求、Secure Cookie、登录审计、会话与申请人限流、企业名称搜索的限流使用；在反向代理后面却没配时，这些看到的都是代理的地址，企业名称搜索的额度会被所有人共用。staging 的取值与理由见[运维手册](../../docs/ops/staging-first-deploy.md)。 |
| `Identity:Overlay` | 替换内置扩展 overlay 的路径（缺省为程序目录下的 `identity.overlay.yml`）。 |
| `Bootstrap:SetupKeyFile` | 可选的远端首次设置密钥文件（绝对路径，32–256 字符）。未指定时，经 HTTPS 首次访问会在持久化的 `Identity:DataProtectionKeysDirectory` 中创建 `first-run.key`，由部署者从安装机读取。多副本共用同一密钥目录或挂载同一 Secret。 |
| `Bootstrap:Username`、`Bootstrap:DisplayName`、`Bootstrap:PasswordFile` | 只在 `--bootstrap-operator` 时读：首个平台运营账号的用户名、显示名与初始密码 Secret 文件。 |
| `SystemRevisions:SignaturesFile` | 只在 `--install-system-revisions` 时读：系统组件修订的签名清单（ConfigMap 挂载）。 |

上述渠道默认关闭。凭据项以 `File` 结尾时填写 Secret 文件的绝对路径。多副本须共用 Redis 与数据保护密钥目录。部署后可用 `GET /api/identity/login-methods` 检查渠道配置，实际投递和微信授权需分别联调。登录页显示哪些方式、排什么顺序、企业 SSO 的默认企业域名与按企业名称搜索，由平台超管在集成中心的运营接口 `/api/integrations/login-methods` 里配，存在身份数据库里，不是部署配置；网关的 `/api/integrations/{**rest}` 路由已经覆盖它。

连接串只从 Secret 文件读，每次建上下文时现读，便于轮换。角色名（authz 的 `platformRole`、audit 的 `chain.platformRole`）与 events 的 broker、Outbox 领取方式写在环境 overlay，例如：

```yaml
- id: authz
  config: { advancedMode: false, platformRole: kun_platform_authz }
- id: audit
  config: { chain: { store: pg, platformRole: kun_platform_audit } }
```

```bash
dotnet run --project hosts/Kun.Platform.Host -c Release -- --urls http://0.0.0.0:8080 --patch /etc/kun/platform/environment.yml
```

### 登记桌面端这样的公开客户端

装在用户电脑上的程序（比如桌面端）存不住密钥，在 `Identity:Clients:N` 里登记成公开客户端（S1-IDP-044）：

- `ClientType` 写 `public`（不区分大小写）。不给 `SecretFile`，也不给 `PostLogoutRedirectUri`，给了宿主拒绝启动。
- 宿主把它登记成本机应用。`RedirectUri` 只能是 `http://127.0.0.1` 或 `http://[::1]` 上的地址，不接受 `localhost`，不带用户信息、查询串与片段。
  - 登记时不写端口（如 `http://127.0.0.1/callback`），授权请求里的回调可以带任意端口（RFC 8252 §7.3），桌面端用系统临时分配的端口即可；scheme、主机与路径照原样比对，也不能带查询串。
  - 写了端口就只认这个端口。每个客户端只登记一个回调。
- 授权码一律带 PKCE（S256）；换码与刷新只带 `client_id`，不带密钥；不能用客户端凭据。
- 每次登录都要人在浏览器里确认（RFC 8252 §8.6，S1-IDP-045）。公开客户端的每一次授权请求，身份服务都先把人带到同源的确认页 `/login/consent`，点了「允许」才签发授权码；浏览器里已经登录也一样，不记住上次的选择。
  - 没有配置项能关掉：宿主把公开客户端的同意类型登记为 `explicit`，机密客户端照旧是 `implicit`、不出确认页。
  - 确认页上显示的应用名字是这里登记的 `DisplayName`（没给就显示 `ClientId`），所以给公开客户端写一个人看得懂的名字。
  - 确认页由 `Identity:PagesRoot` 指向的认证页构建产物提供。产物里要有这一页；本仓库里冻结的认证页（`packages/kun-identity-ui`）没有，用它时公开客户端登录不了。
  - `prompt=none` 的请求不会静默通过，回 `consent_required`。接口与记录的细节见[身份服务说明](../../src/Kun.Identity.Server/README.md)「协议与客户端边界」。
- 登录后它在身份服务里有自己的一份账号会话（S1-IDP-047），不挂在浏览器那次登录的会话上。
  - 浏览器里退出、切换工作空间，不影响它；它退出登录（吊销自己的刷新令牌）时只结束自己这一份，不动浏览器里的登录。
  - 会话列表（`GET /api/identity/sessions`）里它单独一行：`client_id` 是它自己，`device_type` 是这里登记的 `DeviceType`（不写是 `desktop`），`kind` 是 `client`。本人和管理员可以单独让它下线，下线后它的刷新立刻失败。
  - 改密码、重置密码、停用账号、成员停用、租户冻结或到期、全部下线，照旧把它一起下线。
  - 它占一个并发名额（`MaxConcurrentSessions`）。开了单端模式（`SingleSessionPerDeviceType`）时按端类型算：同一个人第二台电脑上的桌面端登录，挤掉第一台的；不挤浏览器里的登录。
  - 由它发起的登录（登录页带的 `client_id` 是它），浏览器那份账号会话的端类型也取这里登记的 `DeviceType`。
  - 细节见[身份服务说明](../../src/Kun.Identity.Server/README.md)「会话中心」的「公开客户端自己的会话」。
- 令牌规则与网关 BFF 相同。访问令牌 15 分钟，受众是登记的 `Resource`。刷新令牌 14 天，每次刷新都换新的；复用换过的旧刷新令牌，整个授权族一起吊销。会话被吊销、账号停用以后，刷新失败。

配置样例，与网关 BFF 并列（客户端编号由部署定，`jiangxin-desktop` 只是例子）：

```json
{
  "Identity": {
    "Clients": [
      { "ClientId": "jiangxin-gateway", "SecretFile": "/var/run/secrets/kun/platform/gateway-client-secret", "RedirectUri": "https://console.example.com/auth/callback", "Resource": "https://api.example.com" },
      { "ClientId": "jiangxin-desktop", "ClientType": "public", "DisplayName": "桌面端", "RedirectUri": "http://127.0.0.1/callback", "Resource": "https://api.example.com" }
    ]
  }
}
```

用环境变量时写成 `KUN_Identity__Clients__1__ClientType=public`，其余各项同理。

### Job

三个 Job 与在线副本用同一镜像、同一份配置与 Secret，只多一个开关；跑完退出（成功 0，失败 1），不监听 HTTP。部署顺序是迁移 → 系统组件修订 → （首次）引导首个平台运营账号 → 在线副本。

```bash
dotnet run --project hosts/Kun.Platform.Host -c Release -- --migrate-only --patch /etc/kun/platform/environment.yml
dotnet run --project hosts/Kun.Platform.Host -c Release -- --install-system-revisions --patch /etc/kun/platform/environment.yml
dotnet run --project hosts/Kun.Platform.Host -c Release -- --bootstrap-operator --patch /etc/kun/platform/environment.yml
```

- `--migrate-only` 由受限迁移属主执行各业务包随附的 EF Core 迁移。配置 `ConnectionFiles:MigrationAdmin` 时，管理员先比对历史离线库的表、约束、索引与 RLS 状态，为已知版本登记基线并移交属主。结构未知会终止迁移。包内迁移完成后，管理员授予应用登录业务表与序列权限，迁移历史表只读，并执行平台登录、审计函数属主和网关原生审计的授权脚本。重跑保留已安装的原生审计守卫。[宿主迁移入口](PlatformMigrations.cs)
- `--install-system-revisions`（[`PlatformSystemRevisions`](PlatformSystemRevisions.cs)，R151 ①）：开户编排第 03 步把宿主预装的 system 级组件逐个开通进租户，Lifecycle 要求每个组件有已激活、经信任根验签、摘要等于预装组件文件夹的修订。这个 Job 按签名清单（[`scripts/sign-system-revisions.py`](../../scripts/sign-system-revisions.py) 在构建机上对同一镜像生成，私钥不进集群）幂等地安装并激活这些修订：同摘要已激活则不动，新摘要安装后激活；清单缺任何一项即失败并列出缺项。安装与激活写平台审计链。
- 认证页构建产物含 `assets/first-run-v1.json` 时开启网页引导。浏览器首次设置从管理端发起登录。新安装进入 `/login/setup`，自行填写用户名和密码，创建后回到正常账号登录。安装机直连回环发行方时直接创建，经过代理或远端访问要用 HTTPS 和安装密钥。已有过平台超管的安装直接登录，撤销最后一份授权也不会重开引导。网页与部署 Job 共用平台角色锁。
- `--bootstrap-operator`（[`PlatformOperatorBootstrap`](PlatformOperatorBootstrap.cs)，R150 ③）：要求身份分支在进程内。库里已有平台超管时拒绝执行（退出码 1），不能拿它二次提权；否则经身份账号端口建平台身份（要求首登改密），在平台角色锁里授平台超管，写一条平台审计链记录。同名平台身份已存在（上次在授权之前失败）时沿用、不重置密码。跑完删除初始密码的 Secret。

三个开关都不带值，宿主把它们从命令行配置里去掉再交给配置源，紧跟其后的参数（如 `--environment=…`）不会被吞掉。

装配、迁移或启动失败时，异常写到标准错误，进程以退出码 1 结束。入口不让异常逃出 Main：容器里宿主是 PID 1，未处理异常走 abort 时内核忽略这个信号，进程不退出、占满一个 CPU。

在线副本启动时只校验（受限角色、模型、没有待执行的迁移），不建表、不迁移。

## 端点

| 路径 | 受众 | 说明 |
|---|---|---|
| `GET /healthz`、`GET /readyz` | 匿名 | 存活与就绪探针，不回显组件细节。 |
| `/api/capabilities/**` | `jiangxin-platform` | 能力目录、通用执行入口、导航、外壳目录（`MapKunCapabilities`）。 |
| `GET /api/capabilities/console` | `jiangxin-platform` | 平台控制台目录（`MapKunPlatformConsole`），只给平台身份。 |
| `/api/authz/**` | `jiangxin-platform` | 有效权限（`MapKunAuthz`）。 |
| `/api/tenancy/**` | `jiangxin-operations` | 租户运营接口（`MapKunTenancy`，在运营端点组里），平台超管显式旁路，放行写平台审计链。 |
| `/api/signup/applications/**`、`/api/signup/meta/**` | `jiangxin-operations` | 开通申请的运营接口（身份分支并入时，`MapKunTenancySignupOperations`），同样经超管旁路、写平台审计链。 |
| `/api/identity/**`、`/connect/**`、`/.well-known/**`、`/login`、申请人接口、`/signup/**` | 身份分支自己的认证 | 身份分支并入时：OIDC 协议面、账号接口、认证页族、申请人接口与公开页（见上文）。 |

表里的受众是对端点说的：路径的大小写与结尾斜杠变体路由到同一个端点，受众也相同。

网关宿主的路由表（[`hosts/Kun.Gateway.Host/appsettings.json`](https://github.com/CavaiLAB/kun/blob/main/hosts/Kun.Gateway.Host/appsettings.json)）按簇转发：能力与有效权限进 `jiangxin-platform`，租户运营进 `jiangxin-operations`，两个簇指向本宿主的同一个服务地址；以后要拆只改簇地址。

## 与参考宿主的差异

联调环境（[tools/Kun.Dev.Shell](../../tools/Kun.Dev.Shell/README.md)）与大部分集成测试仍用参考宿主：平台表面参考宿主 `PlatformSurfaceHost` 与运营参考宿主 `TenantOperationsHost`（[samples/Kun.Sample.Crm](../../samples/Kun.Sample.Crm/README.md)）。本宿主与它们的差异：

| 方面 | 参考宿主 | 本宿主 |
|---|---|---|
| 插件树 | 借用 CRM 参考宿主已装配的运行时（测试里手工挂载的 Provider 与临时组件文件夹） | 按仓库交付的 platform profile 与组件文件夹自行装配，条目缺 Provider 即拒绝启动 |
| 进程与受众 | 平台表面与运营各成一个宿主，各认一个受众 | 同一进程、同一插件树、同一端口，按匹配到的端点分两个受众（R144） |
| 验签 | 测试直接给签名公钥 | 取网关公开的 JWKS，钥轮换时按 kid 刷新 |
| 身份适配器 | 平台表面验签后把快照交给参考应用的适配器（依赖 HttpContextAccessor 的静态 AsyncLocal） | 根容器里只有一个适配器，平台表面、运营接口与 module 应用共用 |
| 数据库登录 | 测试里的应用角色 | 应用登录与两个平台登录分别绑定，连接串只从 Secret 文件读，迁移属主只给迁移 Job |
| 身份服务 | 同进程（内置账号模型） | `Identity:InProcess=true` 时同进程（S1-DEP-011），否则不在进程内 |
| 开发期内容 | 开发路由、种子与开发期发件箱 | 没有 |

## 已知限制与接续

- 不并入身份分支时，经本宿主自己的接口做的授权变更不会递增身份修订（身份端口只有同进程实现），旧令牌在会话刷新前仍有效，开通申请的运营接口也不挂。同进程形状（S1-DEP-011）的集成测试 `PlatformIdentityHostTests` 覆盖递增与 401。
- Tenancy、Authz、Audit、Registry 没有随包迁移，由迁移 Job 的离线 DDL 首装；跨版本的表结构升级归 S1-DEP-005 的正式迁移链。
- 系统组件修订的签名用 staging 专用钥（R151 ①），正式的发布链签名与信任根轮换归 S1-DEP-005。
- 数据保护密钥在 staging 放在 Pod 的临时卷：重启即需重新登录；多副本前须改为共享目录。
- 镜像上的实测与供应链检查归 S1-DEP-008。
- 没有装配 OpenAPI 与 proto 的兼容检查器：组件升级时的契约兼容判定会拒绝执行（fail-closed），在镜像带上检查器之前不能在本宿主上做跨版本升级。
- 平台组件以平台镜像预装为安装路径（R144 ③）；`kun add` 独立安装 tenancy / authz / audit 另见 S1-RT-040。

## 连接器凭据专库

登记了 `Identity:Connections:Connectors` 的身份宿主从 `Identity:Connections:Vault` 读取下表。在线副本使用单独的 PostgreSQL database，可以与平台共用 PostgreSQL 实例。该库仅容纳身份的加密凭据表。预建两个不同的受限 LOGIN，关闭超级用户、绕过 RLS、建库及建角色权限。公共配置服务、网关、工作区与运行时均无需挂载这些数据库凭据或主密钥。

| 字段 | 用途 |
| --- | --- |
| `TenantRole`、`PlatformRole` | 专库两个受限在线登录的角色名。两套连接使用相同的主机、端口与数据库名称。 |
| `TenantConnectionFile`、`PlatformConnectionFile` | 在线副本可见的连接串文件绝对路径。位置独立于公共 `ConnectionFiles`。 |
| `MigrationConnectionFile` | 仅挂给 `--migrate-only` 作业的专库迁移登录文件。首次迁移只认领空库，写入绑定数据库名及两种登录的用途标记，再建表、设置守卫、登记主密钥与挂载绑定。重复迁移和在线启动均核对标记。已有未标记的通用密钥库会被拒绝。 |
| `CurrentKeyId`、`KeyFiles:<编号>` | 当前主密钥编号与各编号的绝对文件路径。文件内容按凭据库格式，生产投射卷使用 0400，本机 Development 接受 0400 或 0600。 |
| `MountRoot` | 身份私有的只读投射目录绝对路径。 |
| `Bindings:<序号>:Reference`、`Bindings:<序号>:Locator` | 平台配置的精确客户端密钥引用及底层 `secretRef://k8s/<namespace>/<secret>#<key>`。文件位于 `MountRoot/<namespace>/<secret>/<key>`。仅允许绑定已登记的客户端密钥。 |

身份组件把令牌写入专库，读取或轮换时带经过核验的成员。访问审计记录操作、结果、版本和代办成员，连接器客户端密钥与令牌组的引用均不写入审计。数据库迁移和运行时验证失败会阻止该身份部署启动。替换旧副本、登记密钥材料与版本兼容的步骤见[凭据库说明](../../src/Kun.Configuration.Secrets/README.md)。

## 首次设置与单企业部署

发布认证页时带上 `assets/first-run-v1.json`，或设置绝对路径 `Bootstrap:Directory` 使用无库安装。两者默认启用单企业模式。保留多企业部署需在首次配置时显式设置 `Identity:SingleEnterprise=false`。已绑定实例保留原配置，不要用改配置迁移数据。

安装者从回环直连，或经 HTTPS 用仅部署人可读的安装密钥登录。未配置 `Bootstrap:DataRoots` 时，安装者可浏览服务进程可读的本机目录，在选中的目录内新建子目录。桌面默认使用 `~/.jiangxin/data`，Linux 系统服务默认使用 `/var/lib/jiangxin/data`。可用 `Bootstrap:DefaultDataDirectory` 指定推荐位置。容器或受限部署请显式设置 `Bootstrap:DataRoots`，可填绝对路径或含 `Path`、`Label` 的对象。仅可选这些根及其子目录，首根为默认值，无有效根时拒绝访问。选择器隐藏无关点目录，拒绝系统伪文件树和越界链接。冷启先向 `/api/identity/setup/probe` 实测 PostgreSQL 与开启的 Redis，五分钟内带同源 HttpOnly 凭证提交相同参数，服务端再次探测。提交遇到 409 时重取 setup 状态，只有 complete 才算完成。

空目录使用租户状态机创建企业。存量仅认领唯一有效企业，多个候选需明确给出 `Identity:DefaultEnterpriseId`。引导在平台角色锁与部署绑定锁内保存企业、首管和成员 ID，依次建立空间、成员、根组织岗位，最后提交平台角色。中断时使用原账号凭据重试。已有角色时沿持久检查点续做，完成后不会复活已撤销成员。普通登录只进入该企业。独立平台入口在密码登录请求中显式提交 `platform_login: true`，不接受同时指定租户。账号须有平台资格，强制改密后仍核实资格，不要求持有企业成员会话。已登录者也可以通过 `session/switch` 取得选择票据后显式选择平台身份。运营权限另行核验。

## 功能项部署与执行

交付文件由部署方在镜像或只读卷中维护。启动前一起设置 `Features:DeliveryFile` 绝对路径和 `Features:Deployment` 修订标识。宿主在启动时校验文件、真实装载的 Provider 修订与操作映射，进程中只保存只读视图。替换文件需要重新部署。两者都缺省时，同进程身份使用 [PlatformFeatures.cs](PlatformFeatures.cs) 内置的连接操作上限。缺少身份组件又没有功能声明的旧部署仍按原权限执行。

下例是该身份版本的完整外部声明。`meaning` 是跨版本稳定的语义标识。`allowed` 只能收窄声明。必选项必须交付、默认开启且不可改。普通操作绑定可以带权限点，远程操作还要指定唯一服务主体。可调用能力把完整能力 ID 放进 `capabilities`，在组件代码中使用 `ProvideCapability<TRequest,TResponse>("功能项 ID")`。预装项必须与真实 Provider 同 ID 同版本。受生命周期管理的扩展将 `preinstalled` 置为 `false` 并声明宿主提供的运行组件，必须另有有效安装、健康修订与批准。声明多版本时每个普通操作只有一个生效目标。

```json
{
  "deployment": "identity-v1",
  "components": [
    {
      "pluginId": "kun.identity.server",
      "version": "1.3.0",
      "provider": "kun.identity.server",
      "providerVersion": "1.3.0",
      "preinstalled": true,
      "allowed": [
        "connect",
        "view",
        "manage"
      ],
      "features": {
        "connect": {
          "meaning": "connections.create",
          "required": false,
          "default": true,
          "configurableBy": [
            "platform",
            "tenant"
          ],
          "capabilities": []
        },
        "view": {
          "meaning": "connections.self",
          "required": true,
          "default": true,
          "configurableBy": [],
          "capabilities": []
        },
        "manage": {
          "meaning": "connections.configure",
          "required": false,
          "default": true,
          "configurableBy": [
            "platform"
          ],
          "capabilities": []
        }
      },
      "operations": {
        "connections.connect": {
          "featureId": "connect"
        },
        "connections.view": {
          "featureId": "view"
        },
        "connections.manage": {
          "featureId": "manage",
          "permission": "kun.identity.server:connection:manage"
        }
      }
    }
  ]
}
```

平台管理员和租户管理员分别使用 `/api/registry/features/platform/{pluginId}/{version}/{featureId}` 与 `/api/registry/features/tenant/{pluginId}/{version}/{featureId}`。GET 读取 `revision` 与 `enabled`，PUT 提交同样两字段，首次修订为 0，清空覆盖值传 `null`。平台使用显式运营身份，租户管理要求当前租户的 `kun.registry:scope:read` 或 `kun.registry:scope:write`。追加 `/status/{revision}` 查询提交进度。收窄从主库读回修订后保守计时，放宽没有逐实例证据时返回 `unconfirmed`。执行每次核对主库，离线、过期、已见新修订后迟到的旧证明都拒绝。部署必须让策略库与即时截止操作使用同一个 PostgreSQL 主库锁域。主从切换前必须保证已确认提交全部保留，否则先隔离流量，核对回执和审计后再恢复。

安装决策由当前租户授权用户向 `PUT /api/lifecycle/features/{pluginId}/{version}` 提交 `featureId`、`approved`、`basis` 和 `expectedSequence`。GET 在同一路径后加 `/{featureId}` 查询。首次开通的交付范围与开通审计同事务写入，开关另算。安装升级、回切、卸载和清除的行为见[策略规范](../../docs/prd/specs/feature-policy.md)。审批和策略的迁移与现有 Registry、Lifecycle 迁移一并执行，先完成迁移和受限登录的授权再滚动启动副本。

普通路由在原有权限点及归属检查外追加 `RequireKunFeature`。独立服务在可信网络中直接调用宿主 `POST /api/authz/features/check`，用 `RemoteFeatureClient` 从自身凭据提供器取得网关签给平台受众的用户断言和同租户服务断言。两份凭据仅走受保护的服务通道，禁止浏览器转交服务凭据或记录请求头。正文只有 `operation`、`target`、`resourceId` 和单次 `nonce`。客户端前后核验本地资源归属，3 秒内无有效答复即拒绝。不得将内部修订和诊断透传给普通用户。连接器兑换与授权发布前各自重检，停用后成员仍可经 `POST /api/identity/recovery/connections/{connectorId}:disconnect` 撤销本人授权。

真实宿主例子见[跨端验证](../../tests/Kun.Platform.Host.Tests/PlatformHostTests.Features.cs)。授权回调与恢复的中断测试见[连接器测试](../../tests/Kun.Identity.Server.Tests/ConnectionAuthorizationTests.cs)。
