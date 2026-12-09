# Kun.Identity.Client

身份 seam 的依赖方（RP）Provider。它装配身份服务与连接器端口、浏览器端点和组件配置。主体、服务认证和会话复用 Kun.Identity.AspNetCore，授权码交换复用 Kun.Identity。

- **浏览器会话（BFF）**：服务端授权码 + PKCE（S256）换取，校验 `state`（一次性、防重放）、RFC 9207 `iss`、id_token 的签名 / 受众 / `nonce`；会话放在 Cookie `qian.sid`（256 位不透明标识，HttpOnly、Secure、SameSite=Lax），令牌只留在服务端会话存储里。
- **刷新**：访问令牌到期前用 refresh token 换新；同一会话在进程内只发一次刷新请求，跨副本用 Kun 会话注册表的一次性标记互斥（qian-identity 开启了 refresh 轮换与零容忍复用检测，并发复用会吊销整族）；刷新失败即结束会话。
- **discovery 定期刷新**：发现文档按 `DiscoveryRefreshInterval`（缺省 5 分钟）过期重取。OIDC 验签公钥缓存 1 小时，遇到未知签名密钥可提前刷新，两次强制刷新至少间隔 30 秒。
- **下游 S2S 校验**：只信网关签发器的 issuer 与 JWKS，`aud` 必须恰好是本服务（每跳一个受众），载荷按冻结契约（[contracts/v0](../../contracts/v0/README.md) §4）逐条校验；上一跳收到的令牌转发给下一跳、用户访问令牌直接调用下游一律拒绝。Kun 的透传处理器 `PropagateS2sTokenHandler` / `AddKunServiceAuth` 在 BannedSymbols 里禁用。

同一个包进 `platform`、`gateway` 与独立宿主（ADR-019）：独立宿主只装本包即可对接任意 OIDC 发行方，不部署 Qian 平台、不需要 Config 组件（公开客户端）。

本包声明 `IsAotCompatible`，裁剪与 AOT 分析器 0 警告。组件清单的 `x-aot` 以 CI 的 NativeAOT 冒烟为据（S1-IDP-014）。按 S1-DEC-029，开发期 `gateway` 暂用 JIT，网关整体的 NativeAOT 验收归 GW-001 / DEP-008。冒烟的做法是：[tools/Kun.Identity.Client.AotSmoke](../../tools/Kun.Identity.Client.AotSmoke/Program.cs) 按网关的用法装配会话与 S2S 校验，以 ILC 警告即失败发布 linux-x64，原生二进制挂载组件后逐个请求端点。判断兼容性看 ILC 结果。本包引用的 Kun 是仓库根 `src/` 下的项目（`Kun.Identity`、`Kun.Identity.AspNetCore`、`Kun.Security`），与本包一样在各自的项目文件里声明 `IsAotCompatible`，都在仓库根的 AOT 清单里；仓库根的 AOT 冒烟宿主 `tests/Kun.AotSmoke` 把清单里的程序集整体扎根后原生发布，见仓库根 [AGENTS.md](../../AGENTS.md)「项目文件与包」。

## 安装与装配

```bash
dotnet add package Kun.Identity.Client
```

```csharp
builder.Services.AddDataProtection();                       // 多副本须共享受保护的密钥环
builder.Services.AddSingleton<IConnectionMultiplexer>(...); // 会话存储（Redis）；开发可设 UseInMemorySessionStore
builder.Services.AddKunIdentityClient(new IdentityClientOptions
{
    Authority = new Uri("https://id.example.com/"),
    ClientId = "qian-web",
    Scopes = ["openid", "offline_access", "qian.api"],
    Resource = "https://api.example.com",                  // 对接 qian-identity 时配置；任意发行方省略
    RedirectUri = new Uri("https://app.example.com/auth/callback"),
    AllowedReturnPaths = ["/app"]
});
builder.Services.AddAuthorization();

var app = builder.Build();
app.UseRouting();
app.UseKunIdentityClient();   // 错误详情、端点门控与禁缓存头、Kun Cookie 会话（滑动续期 + 防伪校验）
app.UseAuthentication();
app.UseAuthorization();
app.MapKunIdentityClient();   // /auth/login、回调、/auth/logout、/auth/csrf、/auth/backchannel-logout

// 经 PluginLoader 挂载组件；浏览器流程在挂载后才生效，卸载后端点返回 404、Cookie 会话不再被认可。
await loader.MountAsync([new(new PluginEntry("identity", "qian.identity.client", "1.1.0", ScopeKey.Global, 0, config), new IdentityClientComponent(), [IdentityDefinition.Key])], ct);
```

组件配置（[plugins/qian.identity.client](../../plugins/qian.identity.client/README.md)）：`issuer`、`clientId` 必须与宿主选项一致；`clientSecret` 只接受 `secretRef://platform/…` 或 `secretRef://dev/…`，第一次换码时经 Config 组件的密钥策略解析（清单声明 `identity/*`，宿主审批），密钥不经代码、选项或配置明文传入。公开客户端省略 `clientSecret`，此时不依赖 Config。轮换密钥 = 重新挂载组件。

下游服务只需：

```csharp
builder.Services.AddKunIdentityS2s(new IdentityS2sOptions
{
    Issuer = "https://gateway.example.com/s2s", Audience = "qian-platform", JwksUri = new Uri("http://gateway.internal/.well-known/jwks.json")
});
app.UseKunErrors(); app.UseAuthentication(); app.UseAuthorization();
```

通过校验的请求，`ICurrentUser.Principal` 是令牌载荷的规范快照（与 AZ-004 的 PEP 交叉比对的字段一致）。两种装配可在同一宿主共存，缺省认证方案取先登记者，端点可显式指定方案。

## 选项

| 选项 | 缺省 | 说明 |
|---|---|---|
| `Authority` | 必填 | 发行方 issuer；discovery 的 issuer 必须与之一致。`RequireHttpsMetadata` 为 true 时必须是 HTTPS。 |
| `ClientId` | 必填 | 客户端标识。 |
| `Scopes` | `["openid"]` | 必须含 `openid`；需要刷新时加 `offline_access`。 |
| `Resource` | 空 | 访问令牌的受众（RFC 8707，须是发行方为该客户端登记的资源，照登记原文写）。配置后授权请求带 `resource`，发行方把访问令牌的受众收窄到它，会话主体取自访问令牌的规范身份（见下）；不配置时授权请求不带 `resource`。qian-identity 要求登记了多个资源的客户端必须带。 |
| `RedirectUri` | 空 | 在发行方登记的回调；只来自可信配置，不按请求 Host 推导。为空时不启用浏览器会话（只做 S2S 或只校验令牌的宿主）。 |
| `PathPrefix` | `/auth` | 登录、登出、防伪令牌与后通道登出端点的前缀。 |
| `DefaultReturnPath` / `AllowedReturnPaths` | `/` / 空 | `returnTo` 只接受同源相对路径（解码后不含 `.`、`..` 段，不含反斜杠与控制字符），白名单按路径段前缀匹配；不合法时回缺省落点。 |
| `RequireIssuerParameter` | false | 要求授权响应带 `iss`（RFC 9207）；不论是否要求，带了就与 discovery 的 issuer 比对。qian-identity 总会带。 |
| `DiscoveryRefreshInterval` | 5 分钟 | 5 分钟到 1 天。 |
| `RefreshBeforeExpiry` | 1 分钟 | 访问令牌到期前多久换新，0 到 10 分钟。 |
| `SessionLifetime` | 8 小时 | 会话寿命，经认证的请求滑动续期。 |
| `SessionKeyPrefix` / `UseInMemorySessionStore` | `qian:identity-client:` / false | Redis 会话键前缀（宿主登记 `IConnectionMultiplexer`）；进程内存储只用于单进程开发与测试。 |
| `RequireSecureCookies` | true | 会话、登录事务与防伪 Cookie 只经 HTTPS 发送。Kun 的登录事务 Cookie 恒为 Secure，所以浏览器流程须跑在 HTTPS 上（`localhost` 也一样）。 |
| `RequireHttpsMetadata` | true | 只有本机测试发行方可关闭。 |

发行方访问只经命名 HTTP 客户端 `Kun.Identity.Client`（不跟随跳转、不带 Cookie、超时 10 秒），宿主可为它配置代理或受信根证书。健康检查 `qian.identity.client`（标签 `ready`）在 discovery 与 JWKS 都取得到时才通过。

## 两种会话主体

- **规范模式**（配置了 `Resource`，对接 qian-identity）：缺省认证方案是 `qian.session`。每个请求在 Kun 验证过的 Cookie 会话之上取访问令牌（必要时刷新），按发行方 JWKS 验签（`typ` 必须 `at+jwt`、受众 `Resource`、寿命），投影出规范身份：`sub`、`principal_kind`、恰好一个 `tenant_id`（平台身份为 JSON null）、`membership_id`、`identity_revision`、`session_id`（取发行方的 `sid`；不透明的 `qian.sid` 永不当作会话标识）、`scope`、`amr`、`acr`，并核对与登录时的 id_token 同一主体、同一租户。投影出的主体正好是 Kun 网关签发器 `S2sTokenIssuer` 的输入，网关可直接为下游受众铸 S2S。访问令牌校验失败的请求按匿名处理。
- **任意发行方模式**（不配置 `Resource`）：会话主体只取自 id_token（`ICurrentUser.UserId` 为 `sub`，`ClaimTypes.Email` / `Name` 可读），`ICurrentUser.Principal` 为空——没有 Qian 的规范身份声明，授权 PEP 会一律拒绝。

`IdentitySessionTokens.GetAccessTokenAsync(HttpContext)` 给服务端代码取当前会话的有效访问令牌（必要时刷新）。需要绑定成员的服务器转发使用 `GetValidatedAccessAsync(HttpContext)`。该方法按已配置的 `Resource` 验证同一份令牌的签名、受众、类型和寿命，核对用户、租户、发行方和发行方会话，并在返回前重新读取当前会话。调用方用返回的 `Principal` 核对预留的成员、会话与身份修订，只将 `AccessToken` 发往已配置的接收方。缺少发行方会话信息的旧会话须重新登录。两种方法都仅供服务端使用。平台用户的规范主体没有成员，限定成员的调用方须拒绝。存储故障或请求取消向上抛出，转发方须结束请求和已打开的流。内置 Redis 和内存会话库在撤销与刷新写回之间做原子比较。自定义会话库需要实现 `ISessionRefreshRegistry` 才能换发访问令牌。

## 端点

| 端点 | 说明 |
|---|---|
| `GET {PathPrefix}/login?returnTo=&prompt=` | 生成 PKCE verifier、state、nonce（存在 Data Protection 保护的一次性 Cookie 里，5 分钟），302 到授权端点；规范模式另带 `resource`。`prompt` 只透传白名单里的 `select_account`（外壳切换租户：qian-identity 跳同源选择页后签新授权码，回调重建会话），其余值不转发。 |
| `GET {RedirectUri 的路径}` | 校验并一次性消费匹配的登录事务，再查 `iss`、`error`，然后带原始 verifier 与 nonce 换码；规范模式下会话建立前先确认访问令牌可投影；成功则建立新会话（旧会话作废），302 回 `returnTo`。 |
| `POST {PathPrefix}/logout` | 退出登录，204。有会话时必须带防伪请求头 `X-CSRF-TOKEN`，否则 400。规范模式缺省连身份服务里的那次登录一起结束，身份服务连不上时回 502 `BAD_GATEWAY`、本地会话保留，见下文「退出登录」；任意发行方模式只删除本地会话与 Cookie。 |
| `GET {PathPrefix}/csrf` | 已认证时返回 `{ headerName, token }`。 |
| `GET {PathPrefix}/session` | 当前会话的规范身份快照 `{ subject, kind, tenantId, membershipId, identityRevision, displayName }`（displayName 取 id_token 的 `name`）；不含令牌、会话标识或 Cookie 值；没有会话或令牌校验失败即 401 `UNAUTHENTICATED`。外壳据此渲染用户菜单并决定是否发起登录。 |
| `POST {PathPrefix}/session/refresh` | 强制单飞刷新服务端访问令牌（与到期前刷新共用同一队列），成功回新快照；刷新失败即会话结束：401 且 Cookie 删除。必须带防伪请求头。供外壳在 API 401 后探测一次、权限变更后换新修订（S1-YUE-002：浏览器侧并发 401 由 `@cavailab/qian-sdk` 的 `sessionProvider` 合并成一次调用）。 |
| `{PathPrefix}/identity/*` | 规范模式下的管理端同源首次初始化与登录 BFF 端点（`/csrf`、`/setup`、`/login-methods`、`/captcha`、`/connectors`、`/sso/enterprises`、`/codes`、`/codes/login`、`/register/verify`、`/wechat/start`、`/wechat/status`、`/login`、`/login/select`、`/login/password`）。所有写操作先校验本源防伪令牌、限制 16 KiB 请求体并强制改写为本客户端标识；当上游认证返回 `authenticated` 时，在当次请求内以瞬时 Cookie 走完标准 OIDC 授权码 + PKCE（S256）换取与令牌投影，直接写入 `qian.sid` 会话，不发生跨源顶层跳转，浏览器保持零令牌。 |
| `POST {PathPrefix}/backchannel-logout` | OIDC 后通道登出：验签 `logout_token` 后按 issuer + sid 吊销本地会话（发行方须登记该地址）。 |

浏览器在首次设置或账号登录页停留超过五分钟后，原授权码会被丢弃。发起登录时，依赖方用受保护的 HttpOnly Cookie 暂存原页面和选账号意图八小时；同一浏览器携带匹配记录返回时，网关只重新发起一次完整授权。新事务有独立的 state、nonce 和 PKCE，验证通过后回到原页面。没有匹配记录或再次过期时，浏览器显示「继续登录」入口。

### 退出登录

规范模式（配置了 `Resource`，对接 Kun 的身份服务）下，`POST {PathPrefix}/logout` 缺省连身份服务里的那次登录（账号会话）一起结束：一次请求完成，不需要部署里另配东西（已定）。网关先服务端对服务端地调身份服务的 `POST /connect/session/end`，成了再删本地会话与 Cookie。浏览器不离开页面，任何令牌都不进浏览器地址。

- 请求只带登录时验过签的 `sub` 与 `sid`（本地会话里本来就记着），客户端用自己的密钥认证，方式与令牌端点相同。不带任何令牌，所以访问令牌过期以后照样能退；登出请求本身也不取访问令牌，不会为一个马上要结束的会话去刷新。端点地址取自发现文档的 `kun_session_end_endpoint`（Kun 私有的元数据），契约见 [session-end.openapi.json](../../contracts/identity/v1/session-end.openapi.json)。
- 身份服务答复已经结束（此前已经结束的也是这个答复），或者答复这个客户端名下没有这个会话：那边没有可结束的了，照常清本地，204。
- 身份服务连不上、超时或答复异常（含客户端凭据被拒）：那次登录结束了没有不知道，回 502 `BAD_GATEWAY`，本地会话与 Cookie 原样保留。页面应当提示重试，不要显示成已经退出。
- 走不了这条路时只结束本地会话，日志记一条警告：身份服务的发现文档没有公布这个端点（没有这项行为的旧版本），或者本客户端是没有密钥的公开客户端。发现文档按 `DiscoveryRefreshInterval` 缓存，身份服务升级以后最迟过这么久生效。
- 任意发行方模式（没配 `Resource`）不假定对面是 Kun 的身份服务，保持只删除本地会话与 Cookie，发行方的 SSO 会话仍在。

账号会话结束以后，同一次登录下的其他依赖方随之失效：它们的 refresh 被拒，登记了后通道登出地址的收到 `logout_token`（身份服务一侧的行为，见 [Kun.Identity.Server](../Kun.Identity.Server/README.md) 的「登出、密钥与日志」）。

API 回调失败返回 ErrorDetail：`AUTH_CONNECTOR_STATE_INVALID`（422，state 缺失 / 不匹配 / 过期 / 重放，或缺 code）、`OIDC_ISSUER_MISMATCH`（400）、`AUTH_CONNECTOR_DENIED`（422，发行方以 OAuth 错误结束授权；`error` 只记进日志，协议定义之外的值记为 `server_error`，不进文案）、`OIDC_TOKEN_INVALID`（401，换码失败或令牌校验未过，含 nonce 不符）、`BAD_GATEWAY`（502，发行方不可达）。state 失效与发行方拒绝和身份服务的连接器回调（S1-IDP-007）共用同一组 `AUTH_CONNECTOR_*` 码，外壳回调页只需识别一套。日志只记拒绝类别、错误类型与 sid 的 SHA-256，不记令牌、授权码、state、口令或原始会话标识；回调地址的查询串会被 ASP.NET Core 的请求日志打印，所以本包把 `Microsoft.AspNetCore.Hosting.Diagnostics` 限到 Warning（与身份服务一致）。

外壳 SPA 直接换码、令牌留在前端内存的方案（`TokenProvider.getAccessToken / refreshAccessToken` 一类的外壳令牌端点）是 auth-pages 规格 D5 的待定选项，本包**不提供**，等 D5 裁定（提案、待 D5）。

## Identity seam

清单入口 `IdentityClientComponent` 委托现有 `IdentityClientPlugin`，以 `IdentityDefinition.Key` 提供依赖方的 `IIdentityService`：`CurrentPrincipal` 是当前请求已验证的规范快照；人员、成员、会话管理与连接器注册属于身份服务，调用一律返回 `IDENTITY_OPERATION_UNSUPPORTED`（501），不伪造空结果。只允许 global scope，同一宿主只允许一个 Client。

## 清单与依赖闭包

`[KunPlugin]` 的稳定入口、空 `inject` 和 `Identity` 提供项经 SDK 生成，配置 Schema 以 `ComponentConfiguration.Schema` 为代码真相源，由 `qian-plugin sync` 更新组件文件夹。构造模式、密钥延迟解析和卸载语义保持在现有实现中；公开客户端不需要 Config 或 Data Provider。

`Kun.Plugin.Sdk` 是实际运行依赖，其 Data / Authz / Events / Surfaces Definition 包随闭包进入；它们只提供契约，不安装或启动对应 Provider。`Kun.Plugin.Sdk.Generators` 只作为构建期分析器。独立宿主测试维护 Runtime / SDK / Definition 的精确程序集白名单，并用其它 Provider 的反例验证拒绝；外部 Dex 登录验证宿主仍只需安装 Client。

## 已知限制

- 任意发行方模式不做 RP 发起的发行方登出（end_session），也不调用撤销端点：本地登出只结束本地会话，发行方的 SSO 会话仍在；发行方侧的吊销经后通道登出同步到本地。规范模式的退出连身份服务里的账号会话一起结束，见上文「退出登录」。
- 身份服务连不上、会话里的访问令牌又已过期时，登出以外的请求照旧因刷新失败结束本地会话（见上文「刷新」），身份服务里的那次登录这时还在。
- 本地登出与正在进行的刷新并发时，刷新的结果只续写仍存活的会话，已登出的会话不会复活。任意发行方模式下，刷新已经换到的令牌族要等发行方侧过期；规范模式下账号会话已经结束，换到的令牌族随之失效。
- `resource` 只在授权请求里带：Kun 的 `OidcCodeExchange` 与刷新都不能追加参数，所以换码与刷新请求不带。qian-identity 的授权码与 refresh token 已绑定授权时请求的资源，换码、刷新沿用，受众不变。对接要求令牌请求也带 `resource` 的发行方（MCP 授权规范对客户端的要求），要等 Kun 支持追加参数。
- 授权参数只透传 `prompt=select_account`；`login_hint`、租户提示等尚未透传。
- 清单已由 SDK 派生稳定入口与 configSchema，并声明了 `x-aot`（依据见上文的 NativeAOT 冒烟）。S1-IDP-015 已完成包族 0.3.0 发布、`runtime.nuget` 精确版本与归档摘要钉定、真实 `qian add identity` 安装和移除验收，骨架标记已移除；安装准备与声明式配置见[组件 README](../../plugins/qian.identity.client/README.md#安装)。按 S1-DEC-029，开发期 gateway 使用 JIT，gateway 整体的 NativeAOT 门仍由 GW-001 / DEP-008 验收。
- `Kun.Plugin.Sdk` 经 `Kun.Data.Abstractions` 把 EF Core 带进依赖闭包。NativeAOT 发布时这部分不可达，会被裁掉；JIT 宿主的输出目录里会多出这些程序集。

## 测试

`tests/Kun.Identity.Client.Tests`：真实 qian-identity（内置账号模型、强制 PKCE）上的服务端换码、篡改 nonce / iss / state 重放、刷新单飞与轮换、登出防伪、卸载、后通道登出、退出登录连账号会话一起结束（访问令牌过期时不先刷新、并发与重复退出、身份服务连不上或答复异常时报错并保留本地会话、身份服务答复查无此会话时照常清本地、身份服务没有公布端点与任意发行方模式只退本地），以及会话主体经 Kun 网关签发器铸 S2S 后下游接受、透传被拒；S2S 契约逐条违约。`tests/Kun.Identity.Client.Standalone.Tests`：只引用本包的独立宿主对接 Dex（独立实现的 CNCF OIDC 发行方，见 [tests/README.md](../../tests/README.md) 的 `DexFixture`）完成登录与登出，并断言依赖闭包里没有其他 Qian 组件。`ClientManifestTests` 核对清单与生成元数据、配置 Schema 一致，公开客户端能挂载和卸载，并确认清单声明了 `x-aot`；NativeAOT 冒烟见上文。选 Dex 而不是第二个 qian-identity，是因为后者证明不了「任意 OIDC 发行方」。

S1-IDP-015 的私有源安装门在 `packages/qian-cli/test/private-feed.e2e.mjs`：从干净 ASP.NET Core 项目执行 `qian add identity`，核对版本、实际包源与归档摘要，由清单入口挂载已发布的 Provider；匿名 `/auth/session` 返回 401，卸载后同端点返回 404，旧上下文无法再取得 Identity 服务。最后经 `qian remove identity --purge` 撤销包引用、组件文件与 patch。完整登录协议仍由上述身份客户端测试覆盖。
