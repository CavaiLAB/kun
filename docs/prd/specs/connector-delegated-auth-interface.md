# 连接器代持授权的接口：契约草案（2026-12-03 定稿成 OpenAPI）

状态：2026-12-02 起草；2026-12-03 定稿成 OpenAPI 3.1（[S1-IDP-051](../../../pm/tasks/S1-IDP-051.md)）。接口都还没有实现。决策记录是 [ADR-025](../../adr/ADR-025-connector-delegated-authorization.md)（2026-12-03 起 Accepted），本文写它的接口一层。草案本身是 [S1-IDP-048](../../../pm/tasks/S1-IDP-048.md)。

定稿以后，路径、方法、字段与错误码以两份 OpenAPI 为准：账号页用的接口在 [connections-account.openapi.json](../../../contracts/identity/v1/connections-account.openapi.json)，经网关的接口与代发在 [connections-gateway.openapi.json](../../../contracts/identity/v1/connections-gateway.openapi.json)，七个新错误码在 `Kun.Identity.Abstractions` 的 `IdentityErrors` 里定义与登记。本文留着写理由与做法；定稿时改了的地方已经回写，逐条列在第 14 节。

| 项 | 值 |
|---|---|
| 依据 | ADR-025 §2.1 的十一条（产品负责人照建议定的：2026-12-02 的 D25.1 至 D25.5、D25.12 至 D25.14，2026-12-03 的 D25.15 至 D25.17），§2.2 的二十一条取舍（整理者定的）。产品负责人的答复登记在 [S1-DEC-054](../../../pm/tasks/S1-DEC-054.md)、[S1-DEC-055](../../../pm/tasks/S1-DEC-055.md) |
| 本文不做的事 | 不写实现；不改 ADR 与需求文档的原文；不动 `contracts/` 下已发布的契约；不写产品一侧的页面与实现，产品一侧只写它调的接口（第 8 节） |

本文的标法与 ADR-025 相同，定稿时加了一种：

- **已定（照建议）**：产品负责人答「都按建议」采纳的，标出 ADR-025 的条号（D25.x）。
- **设计选择**：整理者定的技术取舍，标出 ADR-025 §2.2 的取舍号，不是产品负责人的裁定。
- **读法**：整理时的理解，产品负责人没有逐句确认。D25.12 至 D25.17 的读法是整理者的，原文在 ADR-025 §2.1，本文写作「整理者的读法」。标了 D25.x 的地方，只有与 D25.x 原句相同的部分算已定，展开的部分是读法、提议或定稿时定的。
- **定稿时定的**：2026-12-03 写成 OpenAPI 时（S1-IDP-051）照 `AGENTS.md` 的规矩（S1-DEC-049）定的纯技术选择：不改产品行为、不改对外承诺。不是产品负责人的裁定。起草时没有标的路径、方法、字段与错误码，写进了 OpenAPI 的，都按这一种读；起草时标了「提议」、定稿时定下的，在原处改标这一种。改了什么、为什么，见第 14 节。
- **提议**：起草时提的、定稿时没有定的。碰到产品行为或对外承诺的几处集中在第 13 节，其中列给产品负责人的三处他 2026-12-03 已经答了（D25.15 至 D25.17）；另有几处数值写明由实现任务定。
- **没有定**：集中在第 13 节。

本文的用词照 ADR-025 §1：连接器、连接、代持、代发、产品服务。JSON 字段照身份服务现有的接口用小写加下划线。

## 1 一页看完

1. 接口分三组：账号页用的，经网关的，代发（取舍八）。成员连接、断开的页面在登录服务域名下的账号页（D25.5），接口在身份服务的域名下（读法见 ADR-025 §2.3）；发起连接与断开只放在账号页用的那一组。
2. 第三方令牌不出现在任何接口的请求与响应里（取舍一），令牌在密钥库里的引用也不出现。
3. 连接器对租户缺省关（D25.2），本租户的管理员经网关的接口打开（「管理员」的读法见 ADR-025 §2.3）。没打开的连接器，成员在列表里看不到，发起与代发都回 `CONNECTION_NOT_ENABLED`。租户关掉连接器后，成员已有的连接收回（D25.12），接口行为见第 6.5 节。
4. 代发只发往登记的地址，流式转发 MCP 的请求与响应，只带协议需要的头（取舍六）。代发只认这个人的访问令牌（取舍八），同时支持 MCP 2026-07-28 与 2025-03-26 至 2025-11-25 两种 Streamable HTTP 的形状（取舍十）。
5. 内网地址只放行登记里明写的，云元数据地址一律不放行（D25.13）。照整理者的读法，这一条管身份服务连对方的每一处：元数据、令牌端点、吊销端点与代发的资源地址。核对的做法见第 7.7 节。
6. 代发的计数，成员看自己的，本租户管理员看合计，平台运营这一步不看（D25.14）。查询接口按这三种人分开：成员的在第 5.8 节，管理员的在第 6.8 节；平台运营这一步没有查看入口（整理者的读法）。管理员看的用量合计不按成员分，只按连接器合计，另给连着的人数（D25.16）；用量计数保留 180 天（D25.17）。
7. Kun 自己的错误一律是 ErrorDetail（`application/problem+json`）；代发里对方的协议答复原样转回，媒体类型是对方给的。
8. 新增七个错误码：六个业务类（409 或 422，ADR-025 取舍十六），另有地址不放行的一个（502，协议类，定稿时定的），见第 9 节。
9. 字段 snake_case，空值字段省略（定稿时定的，与身份服务现有的账号接口和目录契约相同）：只在有值时才出现的字段，没有值就不出现，不写 `null`。

## 2 名词与标识

| 名字 | 是什么 | 形状 |
|---|---|---|
| 连接器编号 `connector_id` | 登记时定的编号，见 ADR-025 §4.1 | 小写字母开头，小写字母、数字、连字符，至多 40 个字符；`admin` 保留 |
| 流程编号 `flow` | 一次发起连接的流程 | 不透明的字符串，调用方不解析；由 URL 安全的字符（字母、数字、`-`、`_`）组成，至多 64 个（定稿时定的） |
| 授权记录编号 `grant_id` | 一条连接 | UUID |
| 启用状态 `enabled` | 连接器在本租户的启用状态，由本租户的管理员打开、关掉 | 布尔，带修订号 `revision` |
| 成员编号 `membership_id` | 成员在租户里的身份 | UUID，同身份服务现有的 |

## 3 现状

- 已有：身份服务的账号接口在 `/api/identity` 下，认账号 Cookie，写接口要防伪令牌（`GET /api/identity/csrf`）。登录连接器的发起、回调与读流程（`/api/identity/connectors/{id}/begin`、`/connect/callback/{connectorId}`、`/api/identity/connector-flows/{flow}`），本文照它们的写法，见[身份服务说明](../../../src/Kun.Identity.Server/README.md)「HTTP 接口」。
- 已有：网关缺省路由表把 `/api/{**rest}` 转给平台，`/api/directory/**` 这类身份接口由网关换签内部令牌转来。
- 已有：契约（两份 OpenAPI）与七个错误码的定义和登记（S1-IDP-051）。
- 规划：本文的全部接口，由 S1-IDP-049、S1-IDP-050 实现。

## 4 三组接口

| 组 | 路径 | 调用方 | 怎么认人 | 由谁接 |
|---|---|---|---|---|
| 账号页用的 | `/api/identity/connections…`、`/api/identity/connection-flows/…`、`/connect/grant/callback/{connectorId}` | 身份服务域名下的账号页（页面由产品一侧做） | 账号 Cookie；写接口要防伪令牌 | 身份服务，路径归身份分支 |
| 经网关的 | `/api/connections`、`/api/connections/admin/…` | 产品的管理端、产品服务、桌面端 | 网关的登录会话或这个人的访问令牌，网关换签内部令牌 | 身份服务，像 `/api/directory/**` 一样经网关转来 |
| 代发 | `/api/connections/{connectorId}/mcp` | 产品服务、桌面端 | 只认这个人的访问令牌 | 身份服务，经网关转来 |

拆分部署下，网关要把 `/api/connections/**` 转给身份服务的进程（ADR-025 §12.2 第 2 条）。

## 5 账号页用的接口

### 5.1 端点一览

| 方法与路径 | 作用 |
|---|---|
| `GET /api/identity/connections` | 列出本租户打开了的连接器，和本人在每个上面的连接状态 |
| `POST /api/identity/connections/{connectorId}/begin` | 发起连接，回浏览器要去的对方授权地址 |
| `GET /connect/grant/callback/{connectorId}` | 对方授权以后的回调，处理完 302 到落点 |
| `GET /api/identity/connection-flows/{flow}` | 落点读这次连接的结果 |
| `POST /api/identity/connections/{connectorId}:disconnect` | 断开本人的连接 |
| `GET /api/identity/connections/usage` | 本人的计数（D25.14） |

### 5.2 共同的规矩

照现有的账号接口：

- 响应一律 `no-store`。
- 写接口要 JSON 与防伪令牌，体积上限 16 KB，不认识的字段拒绝；没有请求体的写接口也校验防伪。已登录成员从同一次 `GET /api/identity/csrf` 取标准令牌和 `connection_context`，把后者放在 `X-Connection-Context`。身份服务核验当前人、会话、租户、成员、身份修订和配对的标准令牌。防伪令牌或连接上下文缺失或不符回 400 `INPUT_INVALID`；请求体无法解析或带了不认识的字段回 400 `BAD_REQUEST`，超过上限回 413 `PAYLOAD_TOO_LARGE`，不是 JSON 回 415 `UNSUPPORTED_MEDIA_TYPE`，与现有的账号接口相同（定稿时定的）。
- 没有登录、会话失效回 401 `UNAUTHENTICATED`。
- 人、成员与租户都取自当前的账号会话，请求里不收这几样。平台身份（没有租户）看到的列表是空的，发起回 409 `CONNECTION_NOT_ENABLED`。

### 5.3 列出本人的连接

`GET /api/identity/connections`，响应 200：

```json
{
  "items": [
    {
      "connector": { "id": "example-mcp", "display_name": "示例服务" },
      "status": "connected",
      "connected_at": "2026-12-02T08:00:00Z",
      "scopes": ["read"]
    }
  ]
}
```

| 字段 | 说明 |
|---|---|
| `connector` | 编号与显示名 |
| `status` | `not_connected` 没连接；`connected` 已连接；`reauth_required` 要重新连接；`unavailable` 登记暂时没核对过，现在连不了 |
| `connected_at`、`scopes` | 有授权记录（`connected`、`reauth_required`）时才有；`scopes` 是对方给的授权范围 |
| `reauth_reason` | `status` 是 `reauth_required` 时给：`refresh_rejected` 对方拒绝刷新；`upstream_unauthorized` 对方不认令牌；`registration_changed` 平台改了登记；`token_write_failed` 刷新以后新令牌写不回密钥库。其余时候不出现 |

只列本租户打开了的连接器，按登记的顺序。`unavailable` 取最近一次核对的结果，列表本身不去对方取元数据。

定稿时定的：

- `status` 先看本人的授权记录：有记录就是 `connected` 或 `reauth_required`；没有记录时，登记最近一次核对没通过的是 `unavailable`，否则是 `not_connected`。本人断开以后密钥库没删掉、后台还在重试删除的那条（第 5.7 节），按 `not_connected` 显示。
- `reauth_reason` 加上 `token_write_failed`，与 ADR-025 §4.2 授权记录的四个原因对齐（第 7.4 节刷新以后写不回密钥库，就置为这个原因）。
- 起草时写成 `null` 的字段改为没有值就不出现（第 1 节第 9 条）。

### 5.4 发起连接

`POST /api/identity/connections/{connectorId}/begin`

```json
{ "return_url": "/account" }
```

- `return_url` 可选，只收身份服务域名下的站内路径，连接完成以后落点用它带人回去。不合规回 400 `INPUT_INVALID`，`pointer` 是 `#/return_url`。站内路径的写法与登录连接器的发起接口相同：以单个 `/` 开头，不含反斜杠、`#` 与控制字符，至多 2048 个字符（定稿时定的）。

响应 200：

```json
{
  "flow": "0193a4c2-6a1f-7c3e-8d2b-5e9f0a1b2c3d",
  "redirect_uri": "https://auth.example.com/authorize?response_type=code&client_id=…&state=…&code_challenge=…&code_challenge_method=S256&resource=…",
  "expires_at": "2026-12-02T08:10:00Z"
}
```

- `redirect_uri` 是浏览器接着要去的地址，即对方的授权地址连同全部参数，字段名照登录连接器的发起接口。授权请求带什么，见 ADR-025 §3.2。
- 流程 10 分钟过期，只认发起它的浏览器（取舍二）。

| 情形 | 回什么 |
|---|---|
| 连接器没登记 | 404 `NOT_FOUND` |
| 本租户没打开，或是平台身份 | 409 `CONNECTION_NOT_ENABLED` |
| 登记没核对过（取不到对方元数据、`resource` 或 `issuer` 不一致、没有 S256、端点不是 HTTPS） | 502 `BAD_GATEWAY`，原因只进服务端日志 |
| 对方的资源地址、授权服务器或它的端点解析到没有放行的地址（D25.13，第 7.7 节） | 502 `CONNECTION_ADDRESS_NOT_ALLOWED` |
| 发起得太频繁 | 429 `RATE_LIMITED`，带 `Retry-After` |

已经连接的再发起，就是重连：成功以后换掉旧的连接，旧令牌先到对方吊销（ADR-025 §3.2）。

限流的阈值不写进契约，由 S1-IDP-049 定、写进身份服务说明（定稿时定的）；起草时提议同一会话每分钟 10 次。

### 5.5 回调

`GET /connect/grant/callback/{connectorId}`，对方带来 `code`、`state`、`iss`；出错时带 `error`、`error_description`、`error_uri`、`state`、`iss`。这个地址要由部署方登记在对方那边，完整的形式是 `{身份服务的 issuer}/connect/grant/callback/{connectorId}`。它不在 `/api/identity` 下，与登录连接器的回调 `/connect/callback/{connectorId}` 分开（ADR-025 取舍九）。

| 情形 | 处理 |
|---|---|
| state 未知、过期、已用，属于别的连接器，或不是发起它的浏览器（同名参数重复出现也算） | 直接回 422 `CONNECTION_FLOW_STATE_INVALID`，不跳转，流程不受影响 |
| state 对得上，`iss` 对不上；或对方声明支持 `iss` 而回调里没有 | 流程置失败，错误码同上；回调里的 `error` 一类参数一概不看；302 到落点 |
| 带了 `error` | 流程置失败，错误码 `CONNECTION_DENIED`；对方的说明文字不用作文案；302 到落点 |
| 会话已结束、本租户已关、成员已停用 | 流程置失败，错误码分别是 `UNAUTHENTICATED`、`CONNECTION_NOT_ENABLED`、`UNAUTHENTICATED`；不换令牌；302 到落点 |
| 换令牌失败，或答复不合规（没有访问令牌、类型不是 Bearer） | 流程置失败，错误码 `BAD_GATEWAY`；302 到落点 |
| 令牌端点解析到没有放行的地址（D25.13） | 不去换令牌；流程置失败，错误码 `CONNECTION_ADDRESS_NOT_ALLOWED`；302 到落点 |
| 密钥库写不进去 | 流程置失败，错误码 `UNAVAILABLE`；刚拿到的令牌到对方吊销；302 到落点 |
| 成功 | 写入令牌与授权记录，记审计「连接」；302 到落点 |

- 只有处于等待中、没过期的流程会被条件更新抢下来处理。重放与并发的同一回调只回到落点，换令牌只做一次。
- 落点是 `Identity:Connections:LandingPath` 配的站内路径，身份服务在后面加 `?flow=<流程编号>`。页面在产品一侧。
- 连接器没登记（包括发起以后从配置里拿掉）回 404 `NOT_FOUND`，与登录连接器的回调相同（定稿时定的）。
- 落点没有缺省值：登记了连接器而没有配 `Identity:Connections:LandingPath`，身份服务启动校验失败，由 S1-IDP-049 落实；`return_url` 没给时带人去哪里，由落点页面自己定（定稿时定的，ADR-025 取舍十九）。Kun 不替产品猜页面在哪里，也不在文档里写产品的页面名。

### 5.6 读流程结果

`GET /api/identity/connection-flows/{flow}`，只认发起它的浏览器，否则 404。响应 200：

```json
{
  "status": "failed",
  "connector": { "id": "example-mcp", "display_name": "示例服务" },
  "error": {
    "type": "https://kun.zcclaw.cn/problems/business/CONNECTION_DENIED",
    "title": "连接未完成",
    "status": 422,
    "detail": "对方拒绝或取消了这次授权，请返回重试。",
    "code": "CONNECTION_DENIED",
    "message": "对方拒绝或取消了这次授权，请返回重试。",
    "trace_id": "4bf92f3577b34da6a3ce929d0e0e4736"
  },
  "return_url": "/account"
}
```

- `status`：`pending` 还在对方那边；`completed` 成功；`failed` 失败，`error` 是 ErrorDetail。
- `return_url` 是发起时给的；没给就不出现。
- 错误码的标题与说明以 `IdentityErrors` 为准（定稿时定的），上面的示例就是定稿的文案。

定稿时定的：

- 除了浏览器，还要当前账号会话的成员是发起它的那个成员，否则同样 404；没有登录回 401。
- `error` 的错误码只会是回调那一节里出现的几个：`CONNECTION_FLOW_STATE_INVALID`、`CONNECTION_DENIED`、`CONNECTION_NOT_ENABLED`、`CONNECTION_ADDRESS_NOT_ALLOWED`、`UNAUTHENTICATED`、`BAD_GATEWAY`、`UNAVAILABLE`，以及下面的 `GATEWAY_TIMEOUT`。
- 等待中的流程过了 10 分钟，读到的是 `failed`、`CONNECTION_FLOW_STATE_INVALID`；处理中断（进程中途退出）超过时限一分钟，读到的是 `failed`、`GATEWAY_TIMEOUT`，与登录连接器相同。

### 5.7 断开

`POST /api/identity/connections/{connectorId}:disconnect`，没有请求体，要防伪令牌。响应 200：

```json
{ "upstream_revocation": "revoked" }
```

- `upstream_revocation`：`revoked` 对方已吊销；`failed` 吊销失败；`unsupported` 对方没有标准的吊销端点。后两种本地照样删了，页面要告诉成员去对方那边自己撤（ADR-025 §3.4）。
- 本人在这个连接器上没有连接，回 404 `NOT_FOUND`。密钥库删不掉，回 503 `UNAVAILABLE`，连接停在断开中，代发一直拒绝，后台重试删除。这时再调，照同样的步骤接着做（定稿时定的）。
- 对方的吊销端点解析到没有放行的地址（D25.13）时不去吊销，本地照样删，`upstream_revocation` 是 `failed`。
- 记审计「断开」，带吊销的结果。

### 5.8 本人的计数

`GET /api/identity/connections/usage?from=&to=`，只回当前账号会话这个成员自己的计数（D25.14）。响应 200：

```json
{
  "from": "2026-11-03",
  "to": "2026-12-02",
  "items": [
    { "connector_id": "example-mcp", "date": "2026-12-02", "requests": 42, "refused": 1, "upstream_errors": 0 }
  ]
}
```

- `from`、`to` 是 UTC 日期，含两头；不给就是最近 30 天；一次至多查 90 天，超了回 400 `INPUT_INVALID`。只给一头时：`to` 缺省是今天，`from` 缺省是 `to` 往前推 29 天；`from` 晚于 `to` 同样回 400（定稿时定的）。
- 每行是一个连接器一天的三个数（ADR-025 取舍十五）：`requests` 代发的请求数，`refused` 被 Kun 拒绝的数，`upstream_errors` 对方出错的数。没有代发的日子不出行。
- 定稿时定的：`requests` 是计入的总数，`refused` 与 `upstream_errors` 是其中的两部分；认人没过（401、403）与连接器没登记（404）的代发不计数，与 ADR-025 §3.5 的表一致。行按 `date` 升序，同一天按 `connector_id` 升序。
- 成员与租户取自账号会话，请求里不收；平台身份得到空的 `items`。
- 用量计数保留 180 天（D25.17）。照整理者的读法，180 天是保留期，过了保留期的日子查不到，契约里就是这些日子没有行；按 UTC 日算（取舍十五）；清理怎么做、什么时候清由实现定（S1-IDP-050）。

## 6 经网关的接口

### 6.1 端点一览

| 方法与路径 | 作用 | 谁能调 | 权限点 |
|---|---|---|---|
| `GET /api/connections` | 本人的连接，形状同第 5.3 节 | 本人 | 不要 |
| `GET /api/connections/admin/connectors` | 本租户可用的连接器与启用状态 | 本租户的管理员 | `qian.identity.server:connection:read` |
| `PUT /api/connections/admin/connectors/{connectorId}` | 给本租户打开或关掉 | 本租户的管理员 | `qian.identity.server:connection:manage` |
| `GET /api/connections/admin/grants` | 本租户成员的连接 | 本租户的管理员 | `qian.identity.server:connection:read` |
| `POST /api/connections/admin/grants/{grantId}:revoke` | 收回一个成员的连接 | 本租户的管理员 | `qian.identity.server:connection:manage` |
| `GET /api/connections/admin/usage` | 本租户的计数合计（D25.14），只按连接器合计（D25.16） | 本租户的管理员 | `qian.identity.server:connection:read` |

两个权限点在身份服务的清单里声明，授给 `tenant.owner` 与 `tenant.admin`（ADR-025 取舍十三；「管理员」的读法见 ADR-025 §2.3）。

计数的查询按三种人分开，依据是 D25.14：成员看自己的，在账号页用的那组（第 5.8 节）；本租户的管理员看合计（第 6.8 节）；平台运营这一步不看。平台运营没有查看入口、以后要加另行定，是整理者的读法；落到这里，运营受众（`qian-operations`）下不挂任何计数接口。

### 6.2 认人

- 网关的登录会话或这个人的访问令牌都可以，网关照现行规矩换签内部令牌。经登录会话来的写请求，照网关现行的规矩带防伪令牌（请求头 `X-CSRF-TOKEN`，令牌从网关的防伪令牌端点取），并把同次返回的 `connection_context` 放在 `X-Connection-Context`。网关按当前会话的身份修订核验这对值，再在转发前移除这两个请求头。
- 只收用户主体，而且要有成员身份；服务主体、带 `act` 的委托主体回 403 `AUTHZ_DENIED`。平台身份调 `GET /api/connections` 得到空列表，调管理接口回 403 `AUTHZ_DENIED`。
- 租户取自内部令牌。请求体与查询串里不收租户；管理员只能看、改本租户的。
- 判定走 `Kun.Authorization`，权限不进令牌（ADR-006）。

### 6.3 本人的连接

`GET /api/connections`，响应与第 5.3 节相同。产品服务用它判断要不要提示成员去连接；去哪里连，产品自己知道。

### 6.4 本租户的连接器与启用状态

`GET /api/connections/admin/connectors`，响应 200：

```json
{
  "items": [
    {
      "connector": { "id": "example-mcp", "display_name": "示例服务" },
      "enabled": false,
      "revision": 0,
      "status": "available",
      "connected_members": 0
    }
  ]
}
```

- 列出平台登记的全部连接器，按登记的顺序。`enabled` 缺省是 `false`（D25.2）；`revision` 是启用状态的修订号，从没改过是 0。
- `status`：`available` 或 `unavailable`，取最近一次核对的结果。
- `connected_members` 是本租户里连着它的成员数，只有数。定稿时定的：算的是有这个连接器授权记录的成员，不算正在断开或收回（`disconnecting`）的。它就是 D25.16 说的「连着的人数」，这是整理者的读法；「用过的人数」不给。

### 6.5 打开或关掉

`PUT /api/connections/admin/connectors/{connectorId}`

```json
{ "enabled": true, "expected_revision": 0 }
```

打开的响应 200：

```json
{ "enabled": true, "revision": 1, "revoking": 0 }
```

关掉的响应 200：

```json
{ "enabled": false, "revision": 2, "revoking": 12 }
```

- 修订号对不上，回 409 `CONFLICT`，读最新的再改。连接器没登记，回 404 `NOT_FOUND`。
- 定稿时定的：`enabled` 与 `expected_revision` 都必填；状态没变时不改修订号、不记审计，`revoking` 是 0。
- 关掉以后，发起连接与代发马上拒绝，刷新停止；本租户成员在这个连接器上的连接收回（D25.12）。做法照整理者的读法：与成员主动断开一样，到对方吊销、删掉代持的令牌、记审计；对方吊销失败不挡本地删除；再打开以后成员要重新连接。
- 落到接口上：关掉的同一个事务里，这些连接都置为断开中，代发马上拒绝；`revoking` 是这次进入收回的连接数；吊销与删除在后台逐条做，每条记审计「收回」，原因 `tenant_disabled`。收回进行中，`GET /api/connections/admin/grants` 里这些连接的 `status` 是 `disconnecting`，删完就不再列出。
- 收回没做完又打开，还没删的那些照样删完；打开以后成员各自重新连接，不会接着用被收回的令牌。
- 开与关都记审计（ADR-025 取舍十四）。

### 6.6 本租户成员的连接

`GET /api/connections/admin/grants?connector=&limit=&offset=`

- `connector` 可选，按连接器筛；`limit` 1 至 200，缺省 50；`offset` 缺省 0。
- 定稿时定的：按连接时间从新到旧，同一时间按 `id`；`connector` 写的是没登记的编号，得到空列表；`total` 是筛选以后的总数。

响应 200：

```json
{
  "items": [
    {
      "id": "0193a4c2-5d1e-7b3a-9c41-2f6e8d0a7b55",
      "member": { "membership_id": "0193a4c2-0000-7000-8000-000000000001", "display_name": "示例成员" },
      "connector_id": "example-mcp",
      "status": "connected",
      "connected_at": "2026-12-02T08:00:00Z"
    }
  ],
  "total": 1
}
```

- `status`：`connected`、`reauth_required` 或 `disconnecting`。
- 不带令牌与引用，也不带对方的任何信息。定稿的契约照上面的示例只有五个字段，授权范围没有带。要不要显示授权范围，列给产品负责人的句子里没有，所以没有定（整理者对 D25.15 的读法）；契约现在不带，照旧是提议，以后要加是增量。
- 管理员看成员的连接列表时，不显示单人的用量和最近一次使用时间。管理员看得到谁连着、什么时候连的，够他收回用（D25.15）。所以列表里没有单个成员的计数，也没有最近一次使用的时间；合计见第 6.8 节。

### 6.7 收回一个成员的连接

`POST /api/connections/admin/grants/{grantId}:revoke`，没有请求体。响应与第 5.7 节相同。

- 记录不在本租户，回 404 `NOT_FOUND`，与不存在答复相同。
- 记审计「收回」，主体是管理员，带被收回的成员与吊销结果。

### 6.8 本租户的计数合计

`GET /api/connections/admin/usage?from=&to=&connector=`，本租户的管理员看合计（D25.14）。响应 200：

```json
{
  "from": "2026-11-03",
  "to": "2026-12-02",
  "items": [
    { "connector_id": "example-mcp", "date": "2026-12-02", "requests": 420, "refused": 3, "upstream_errors": 1 }
  ]
}
```

- 每行是本租户一个连接器一天的三个数之和，字段同第 5.8 节。管理员看的用量合计不按成员分，只按连接器合计，另给连着的人数（D25.16）：所以这里没有成员这一维；连着的人数是第 6.4 节的 `connected_members`，「用过的人数」不给（整理者的读法）。
- `connector` 可选，按连接器筛；`from`、`to` 的规矩同第 5.8 节。
- 租户取自内部令牌；查不到别的租户的。平台身份、服务主体、委托主体回 403 `AUTHZ_DENIED`。

## 7 代发接口

### 7.1 路径与方法

`/api/connections/{connectorId}/mcp`，对着登记里的 `Resource`，一个连接器一个地址。

| 方法 | 什么时候用 | 处理 |
|---|---|---|
| `POST` | MCP 的每一条消息，各修订都有 | 转发 |
| `GET` | 2025-03-26 至 2025-11-25 的修订里打开服务端的流 | 转发；说 2026-07-28 的服务会回 405，原样转回 |
| `DELETE` | 2025-03-26 至 2025-11-25 的修订里结束会话 | 同上 |
| 其他 | | 405 `METHOD_NOT_ALLOWED` |

- 带查询串的请求回 400 `INPUT_INVALID`。调用方给的路径与查询串都不拼到登记的地址上（取舍六）。
- 2024-11-05 那种 HTTP 加 SSE 的旧传输不支持。

### 7.2 认人

- 只认这个人的访问令牌：`Authorization: Bearer <访问令牌>`，受众要是网关，与经网关调平台别的接口一样。网关换签内部令牌转给身份服务。这条路由在网关上不收登录会话（S1-GW-006）。
- 只收用户主体，而且要有成员身份；服务主体、委托主体回 403 `AUTHZ_DENIED`；平台身份回 409 `CONNECTION_NOT_ENABLED`。
- 不另要调用方的机器身份。桌面端这类公开客户端没有机器身份；Kun 也不认运行时实例的任何凭据（定稿时定的，ADR-025 取舍二十一）。
- 每次代发都对着身份库核对成员与租户的状态、启用状态与授权记录（ADR-025 §3.3）。

### 7.3 转发的规矩

请求体原样转发，不解析，不记录；上限 4 MiB，在身份服务里留一份，供刷新以后重试一次用。

转给对方的请求头只有这些（名字不分大小写）：

| 头 | 哪个修订用 | 说明 |
|---|---|---|
| `Content-Type` | 各修订 | |
| `Accept` | 各修订 | |
| `MCP-Protocol-Version` | 2025-06-18 起 | |
| `Mcp-Method`、`Mcp-Name` | 2026-07-28 | 请求体里字段的镜像 |
| `Mcp-Param-*` | 2026-07-28 | 工具参数镜像出来的头；规范要求中间人认不得也要转 |
| `Mcp-Session-Id` | 2025-03-26 至 2025-11-25 | |
| `Last-Event-ID` | 2025-03-26 至 2025-11-25 | |

身份服务自己加的：`Authorization: Bearer <第三方的访问令牌>`；`Host` 取登记的地址；固定的 `User-Agent`；分帧需要的长度类的头。

其余一概不转，尤其是：来路上的 `Authorization`（Kun 的令牌）、`Cookie`、`Origin`、`Referer`、`Forwarded`、`X-Forwarded-*`、`traceparent` 与 `tracestate`、`Accept-Encoding`，以及网关与平台内部的头。

转回调用方的响应头只有这些：

| 头 | 说明 |
|---|---|
| `Content-Type` | `application/json` 或 `text/event-stream`，对方给什么转什么 |
| `Mcp-Session-Id` | 2025-03-26 至 2025-11-25 的修订里对方发的会话编号 |
| `Retry-After` | 对方回 429、503 时转合法值。上游 503 映射为本地 502 时，退避时间仍可用。 |

身份服务自己加的：`Cache-Control: no-store`；对方回 SSE 时加 `X-Accel-Buffering: no`。对方的 `Set-Cookie` 与 `WWW-Authenticate` 去掉（取舍六）；`Location` 与表外其余的头也不转。

- 响应逐块转回，不缓冲。
- 调用方断开时，中止发往对方的请求。MCP 2026-07-28 里，关掉响应流就是取消那一个请求。
- 对方回 3xx 时不跟随，见第 7.5 节。

### 7.4 刷新与重试

- 访问令牌解析出来以后在身份服务的内存里按有效期缓存，只在缓存没命中或刷新以后去密钥库解析（ADR-025 取舍十七）。接口上看不出缓存，每次代发照样核对成员、租户、启用状态与授权记录。
- 访问令牌在一分钟以内到期，或已经过期，先刷新再转发。
- 同一条授权记录同一时间只有一个刷新在做，多副本时也一样，其余的请求等它的结果，最多等 10 秒。
- 对方轮换了刷新令牌，新的两枚带期望版本整组写回密钥库，成功以后才用。写回失败，授权记录置为要重新连接，这次回 409 `CONNECTION_REAUTH_REQUIRED`，记审计「刷新失败」：密钥库轮换不留上一版本，没有旧值可退。对方没回新的刷新令牌，留着旧的。
- 对方回 401：有刷新令牌就刷新一次，再用留下的请求体重试一次；还是 401，授权记录置为要重新连接。
- 刷新被对方拒绝（`invalid_grant` 一类），授权记录置为要重新连接，记审计「刷新失败」。刷新时对方连不上或回 5xx，记录不变，记审计「刷新失败」，这条记录 30 秒内不再刷新。
- 定稿时定的：等这条记录正在做的刷新超过上限，这次回 504 `GATEWAY_TIMEOUT`；30 秒不再刷新的那段时间里，要刷新才能转发的请求回 502 `BAD_GATEWAY`。具体运行值见[身份服务说明](../../../src/Kun.Identity.Server/README.md#成员代发与用量)。如果轮换请求已经交给对方，成功答复中断或不能验证完整的新令牌组，该次轮换的结果无法确定。服务要求成员重新连接，后续不再发送旧刷新令牌。

### 7.5 错误与对方答复的映射

Kun 自己回的错误是 ErrorDetail（`application/problem+json`）；对方的协议答复原样转回，媒体类型是对方给的。调用方靠媒体类型分得开这两种。对方自己也回 `application/problem+json` 时，看 `type`：Kun 的以 `https://kun.zcclaw.cn/problems/` 开头，`code` 在错误码目录里（定稿时定的）。

| 情形 | 状态码 | 错误码 | 调用方该怎么办 |
|---|---|---|---|
| 访问令牌缺失、无效、过期 | 401 | `UNAUTHENTICATED`（网关回） | 换令牌 |
| 成员已不在本租户、被停用，租户冻结或到期 | 401 | `UNAUTHENTICATED` | 当作已退出 |
| 服务主体、委托主体 | 403 | `AUTHZ_DENIED` | 不重试 |
| 连接器没登记 | 404 | `NOT_FOUND` | 不重试 |
| 方法不对 | 405 | `METHOD_NOT_ALLOWED` | 不重试 |
| 带查询串 | 400 | `INPUT_INVALID` | 改请求 |
| 请求体超过上限 | 413 | `PAYLOAD_TOO_LARGE` | 改请求 |
| 本租户没打开，或是平台身份 | 409 | `CONNECTION_NOT_ENABLED` | 找本租户的管理员 |
| 本人还没连接 | 409 | `CONNECTION_REQUIRED` | 提示成员去账号页连接 |
| 连接已失效（刷新被拒、对方刷新后仍回 401、刷新以后写不回密钥库、登记变了） | 409 | `CONNECTION_REAUTH_REQUIRED` | 提示成员去账号页重新连接 |
| 对方回 403，质询里是 `insufficient_scope` | 409 | `CONNECTION_SCOPE_INSUFFICIENT` | 平台改登记的授权范围以后，成员重新连接 |
| 同一成员同时打开的代发连接太多 | 429 | `RATE_LIMITED` | 照 `Retry-After` 退避 |
| 密钥库不可用 | 503 | `UNAVAILABLE` | 可重试 |
| 对方的资源地址或令牌端点解析到没有放行的地址（D25.13，第 7.7 节） | 502 | `CONNECTION_ADDRESS_NOT_ALLOWED` | 不重试；找平台核对登记 |
| 刷新时对方连不上或回 5xx；刷新失败以后 30 秒内要刷新的请求 | 502 | `BAD_GATEWAY` | 可重试 |
| 对方回 3xx（不跟随）、5xx，连不上，答复不合规 | 502 | `BAD_GATEWAY` | 可重试；不带对方的原文 |
| 对方迟迟不回响应头；等这条记录正在做的刷新超过上限 | 504 | `GATEWAY_TIMEOUT` | 可重试 |
| 对方回的其他 4xx，比如 400、404、405、406、409、413、415、422、429，也包括质询不是 `insufficient_scope` 的 403 | 对方的 | 没有，原样转回状态码与体 | 照 MCP 处理：比如 405 说明对方是 2026-07-28 的服务，400 可能是头和体对不上 |
| 成功 | 对方的 | 没有 | |

定稿时定的：表里「对方回的其他 4xx」不限于列出的几个。起草时这一行只列了九个码，ADR-025 §3.5 写的是「对方回其他 4xx（……）」；定稿照 ADR 的写法，除了另有处理的 401 与 `insufficient_scope` 的 403，对方回的 4xx 一律原样转回，响应头照样只转白名单里的。列出的是 MCP 里常见的几个。「刷新失败以后 30 秒内」与「等刷新超过上限」两种情形是定稿时补的。

### 7.6 超时、上限与计数

数值是提议，实现任务定；契约里只写超了回什么（504、413、429），不写数值（定稿时定的）：

- 建连 10 秒；等对方的响应头 60 秒；SSE 流 5 分钟没有任何字节就断开。保活由对方发（MCP 2026-07-28 建议对方定期发 SSE 注释行），身份服务不替它发。
- 同一成员同时打开的代发连接有上限，超了回 429。
- 网关上这条路由的活动超时不能短于 SSE 的空闲上限（S1-GW-006）。
- 计数：每次代发按租户、成员、连接器、UTC 日累计请求数，Kun 拒绝的计入「被拒」（包括第 7.7 节的地址不放行），第 7.5 节里对方的 502、504 计入「对方出错」（ADR-025 取舍十五）。不记内容（D25.3）；方法名、工具名与参数也不记（读法见 ADR-025 §2.3）。谁看得到照 D25.14，查询接口见第 5.8、6.8 节。

### 7.7 出网与地址放行

规则是 D25.13：内网地址只放行登记里明写的，云元数据地址一律不放行。怎么核照整理者的读法（见 ADR-025 §2.1），落到实现的细节起草时是提议，ADR-025 §4.1 写了全文。定稿时定的：下面几条照做，都是加固的技术细节，S1-IDP-049 的验收已经照它们写；契约里能看到的只有错误码 `CONNECTION_ADDRESS_NOT_ALLOWED` 与它在各接口里的位置（第 5.4、5.5、5.7、6.7、7.5 节），错误体里不写地址。

2026-12-03 产品负责人确认生产必须经过独立受控出口。部署方配置 `Identity:Connections:EgressProxy`。生产缺省拒绝出网，出口故障也停止。出口只收到这次核过的数字 IP 与端口，身份服务通过隧道按原主机名验证 TLS。本机开发可以直连已经逐个登记的回环。每个登记拥有自己的连接池与元数据缓存，成功缓存一小时，失败缓存 30 秒。

登记拒绝未知字段，资源标识不带查询串。一个名称的全部地址均须放行。完整的额外保留地址、过渡格式、云元数据清单与网络翻译约束见 [ADR-025 §4.1](../../adr/ADR-025-connector-delegated-authorization.md#41-连接器的登记配置)。

- **管哪些出网**：身份服务为连接器连对方的每一处，即取资源元数据与授权服务器元数据、换令牌、刷新、吊销与代发，走同一个出网组件。授权端点由浏览器去连，核对登记时同样看它的主机解析到哪里。
- **放行名单**：登记里的 `AllowedInternalAddresses`，逐个 IP 地址，不收网段与主机名。启动时校验：名单里有云元数据地址，或写的不是 IP，启动失败。
- **缺省拒绝**：回环、链路本地、私有网段（整理者读法里的三类），另加 `0.0.0.0/8`、共享地址段 `100.64.0.0/10`、组播与广播；IPv4 映射的 IPv6 写法与 NAT64 前缀里嵌的 IPv4，按里面的 IPv4 判。解析到这些地址，只有在放行名单里才连。
- **云元数据地址**：至少 `169.254.169.254`、`fd00:ec2::254`、`100.100.100.200`，写进放行名单也不连。名单可以加，不能减。
- **每次发请求前核**：请求要新建连接时，按这一次解析出的地址核，并且只连核过的那个地址，防解析结果后来变了；复用的连接在建立时已经核过。
- **不放行时**：回 502 `CONNECTION_ADDRESS_NOT_ALLOWED`，错误体里不写是哪个地址；服务端日志记连接器编号与原因类别。发生在刷新时另记审计「刷新失败」；发生在吊销时不去吊销，本地照样删。

## 8 产品一侧怎么调

本节只写接口，不写哪个产品怎么实现。

- 产品服务代人调代发：`POST /api/connections/{connectorId}/mcp`，经网关，带这个人的访问令牌（第 7.2 节）。Kun 只认这把访问令牌，不认运行时实例的凭据，也不管调用方是哪个程序。
- 运行时实例怎么调到这个接口，产品的插件怎么对应到连接器编号，由产品定。Kun 的建议是：这个人的 Kun 访问令牌也不要交给运行时实例，理由与第三方令牌一样，挡不住 Agent 的工具进程（提议）。这是给产品一侧的建议，不进契约，定稿时没有定，见第 13 节。
- 回来的是 `application/problem+json`，就是 Kun 的错误：409 的几个码要提示成员去账号页（D25.5 的页面）连接或重新连接；其余的媒体类型是连接器自己的协议答复。
- 要知道该不该提示成员去连接，调 `GET /api/connections`（第 6.3 节）。
- 账号页与管理页在产品一侧，分别调第 5 节与第 6 节的接口。

## 9 错误码

新增七个，在 `Kun.Identity.Abstractions` 的 `IdentityErrors` 里定义，随 `IdentityErrors.Register` 经 `Kun.Errors` 登记（S1-IDP-051，已有）。前六个是业务类，是 ADR-025 取舍十六；业务类的状态码只能是 409 或 422，见 [ErrorDetail](../../../contracts/v0/error-detail.schema.json)。最后一个是地址不放行，起草时是提议，定稿时定的（ADR-025 取舍十八）：名字 `CONNECTION_ADDRESS_NOT_ALLOWED`，协议类，502，不可原样重试。理由：调用方改不了，不当业务错误；出在身份服务替调用方连对方的那一段，与登记没核对过时的 502 `BAD_GATEWAY` 同一类，单列一个码好让平台一眼看出是地址规则挡的，而 `BAD_GATEWAY` 可重试、这个重试也没用。七个码都归 `qian.identity`，文案里没有占位符，标题与文案以 `IdentityErrors` 为准，导出样例在 `contracts/v0/fixtures/error-catalog.valid.json`。

| 码 | 状态 | 什么时候 | 调用方该怎么办 |
|---|---|---|---|
| `CONNECTION_NOT_ENABLED` | 409 | 本租户没打开这个连接器，或调用方是平台身份 | 找本租户的管理员 |
| `CONNECTION_REQUIRED` | 409 | 本人还没连接这个连接器 | 去账号页连接 |
| `CONNECTION_REAUTH_REQUIRED` | 409 | 连接已失效：刷新被拒，对方刷新后仍回 401，刷新以后写不回密钥库，或平台改了登记 | 去账号页重新连接 |
| `CONNECTION_SCOPE_INSUFFICIENT` | 409 | 对方说授权范围不够 | 平台改登记的范围以后重新连接 |
| `CONNECTION_FLOW_STATE_INVALID` | 422 | 回调的 state 对不上，或 `iss` 对不上 | 重新发起 |
| `CONNECTION_DENIED` | 422 | 成员在对方取消，或对方拒绝 | 重新发起 |
| `CONNECTION_ADDRESS_NOT_ALLOWED` | 502 | 对方的地址解析到没有放行的内网地址或云元数据地址（D25.13） | 不重试；找平台核对登记 |

沿用的：`UNAUTHENTICATED` 401、`INPUT_INVALID` 400、`AUTHZ_DENIED` 403、`NOT_FOUND` 404、`METHOD_NOT_ALLOWED` 405、`CONFLICT` 409、`PAYLOAD_TOO_LARGE` 413、`RATE_LIMITED` 429、`BAD_GATEWAY` 502、`UNAVAILABLE` 503、`GATEWAY_TIMEOUT` 504。

名字和登录连接器的 `AUTH_CONNECTOR_*` 分开，免得在审计与日志里把登录和连接混在一起。

## 10 审计与计数

连接、断开、收回、刷新失败记进审计（D25.3），经审计组件记进租户的审计；启用状态的开与关一项是 ADR-025 取舍十四。动作名与带的字段起草时是提议，写的是 `identity.connection.connected` 这样的事件式名字。定稿时定的：照身份服务现有审计的写法对齐，即审计记录的能力编号写成 `qian.identity.server/<名字>`（现有的如 `qian.identity.server/directory.member.add`），结果写在记录的 `result` 里，补充的字段放在 `payload`，字段名照现有审计用小驼峰：

| 能力编号 | `result` | 什么时候 | 主体 | `payload` 带什么 |
|---|---|---|---|---|
| `qian.identity.server/connection.connect` | `success` | 连接成功，包括重连 | 成员本人 | `connectorId`、`grantId`、`scopes` |
| `qian.identity.server/connection.disconnect` | `success` | 本人断开，本地删完 | 成员本人 | `connectorId`、`grantId`、`upstreamRevocation` |
| `qian.identity.server/connection.revoke` | `success` | 管理员收回；租户关掉连接器、成员从目录删除时的连带收回，本地删完 | 管理员；连带收回是身份组件自己（`service`） | `connectorId`、`grantId`、`membershipId`（被收回的成员）、`reason`（`admin`、`tenant_disabled`、`member_removed`）、`upstreamRevocation` |
| `qian.identity.server/connection.refresh` | `failure` | 一次刷新没成功；刷新成功不记 | 身份组件自己（`service`），代这个成员（记录的 `on_behalf_of`） | `connectorId`、`grantId`、`cause`（`oauth_error`、`upstream_unavailable`、`address_not_allowed`、`token_write_failed`），`cause` 是 `oauth_error` 时另带 `oauthError` |
| `qian.identity.server/connection.enable`、`qian.identity.server/connection.disable` | `success` | 管理员打开、关掉；状态没变不记 | 管理员 | `connectorId`、`revisionBefore`、`revisionAfter`，关掉时另带 `revoking` |

`oauthError` 只收 OAuth 规范里列的错误码，其余一律记成 `other`（ADR-025 §5.2 的提议，定稿时定的）。`reason` 与 `upstreamRevocation` 的取值与契约里的同名取值相同（`tenant_disabled` 见第 6.5 节，吊销结果见第 5.7 节）。

审计、日志与计数里都没有令牌、授权码、state、verifier、client secret、引用与 MCP 的内容，清单见 ADR-025 §5.2。计数见第 7.6 节；谁看得到照 D25.14，查询接口按三种人分开，见第 5.8、6.8 节，平台运营这一步没有查看入口（整理者的读法）。身份服务自己的日志与指标怎么不变成平台运营看计数的入口，见 ADR-025 §5.2；定稿时定的：照它做（代发成功的请求不逐条记信息级以上的日志，指标只按连接器分，不带租户与成员），由 S1-IDP-050 落实，代价是平台运营从指标里看不出哪个租户用得多。这一条后来在 ADR-025 里写成了取舍二十。

密钥库自己每解析一次令牌记一条访问审计，记的是「身份服务取了几次令牌」；代发的用量看上面的计数。访问令牌在内存里按有效期缓存，两个口径不冲突（ADR-025 取舍十七）。审计里要看得出是代哪个成员做的：密钥库的访问审计现在没有这一栏，由代持组件自己的审计带上，或给密钥库的审计事件加这一栏（ADR-025 §5.1）。

## 11 与现行决策的出入

- `contracts/identity/v1/` 新增两份 OpenAPI（S1-IDP-051），已发布的契约不变；`contracts/v0/fixtures` 里追加了七个码的导出样例与三个错误体样例，只加不改。
- 网关的缺省路由表要在 `/api/{**rest}` 以前加两条（S1-GW-006）。代发那一条要流式与长超时，网关宿主现在配不了（ADR-010 §9、ADR-024 §3.3）。
- 代发只认本人的访问令牌，和 ADR-010 §10.1 给远程授权接口提的「调用方的机器身份加本人的令牌」不同，理由见第 7.2 节。
- 需求文档 13 章「出网与 SSRF」写着连接器出网要阻断私网与云元数据地址；D25.13 在这上面留了一个口，登记里明写的内网地址放行，云元数据地址照旧一律不放行。需求文档的原文本次不改。生产按第 7.7 节经独立受控出口。
- ADR-016 D16.4 的目标版本是 MCP 2026-07-28；代发另外支持之前那一版的形状（ADR-025 取舍十）。

## 12 任务清单

| 任务 | 做什么 | 依赖 |
|---|---|---|
| [S1-IDP-048](../../../pm/tasks/S1-IDP-048.md) | ADR-025 与本文 | 无 |
| [S1-IDP-051](../../../pm/tasks/S1-IDP-051.md) | 本文定稿成 OpenAPI，七个新错误码登记进 `Kun.Errors` | S1-IDP-048 |
| [S1-IDP-049](../../../pm/tasks/S1-IDP-049.md) | 组件：登记与核对、授权流程、令牌存进密钥库、断开与收回、启用状态与关掉即收回、出网组件与地址放行、审计；第 5、6 节里除计数以外的接口 | S1-CFG-010、S1-IDP-051 |
| [S1-IDP-050](../../../pm/tasks/S1-IDP-050.md) | 代发：第 7 节；计数与两个查询接口（第 5.8、6.8 节） | S1-IDP-049 |
| [S1-GW-006](../../../pm/tasks/S1-GW-006.md) | 网关：`/api/connections/**` 的两条路由 | S1-IDP-048 |
| [S1-QA-035](../../../pm/tasks/S1-QA-035.md) | 测试：进程内的假授权服务器与假 MCP 服务，安全用例，跨租户 | S1-IDP-050、S1-GW-006 |

令牌要存进可写的密钥库，所以 S1-IDP-049 依赖 [S1-CFG-010](../../../pm/tasks/S1-CFG-010.md)；国密随 [S1-CFG-011](../../../pm/tasks/S1-CFG-011.md)，要在上生产以前（D25.4）。

## 13 没有定的

原来列给产品负责人的三件，他 2026-12-02 已经答了：租户关掉连接器以后的连接，已定，见 D25.12（第 6.5 节）；内网地址，已定，见 D25.13（第 7.7 节）；计数给谁看，已定，见 D25.14（第 5.8、6.8 节）。

定稿时碰到产品行为或对外承诺的四条，前三条列给了产品负责人，他 2026-12-03 答了（登记在 [S1-DEC-055](../../../pm/tasks/S1-DEC-055.md)）：

1. 管理员看的成员连接列表（第 6.6 节）带不带单个成员的计数与最近一次使用的时间：已定，见 D25.15。要不要显示授权范围，列给他的句子里没有，没有定（整理者的读法）；契约现在不带，照旧是提议。
2. 管理员看的计数合计（第 6.8 节）要不要有成员这一维，给不给人数：已定，见 D25.16（第 6.4、6.8 节）。
3. 计数保留多久（第 5.8 节）：已定，见 D25.17。
4. 第 8 节给产品一侧的建议：这个人的 Kun 访问令牌也不交给运行时实例（提议）。这是产品一侧怎么接的事，不进契约，没有列给产品负责人。

本文自己没有定的（技术上的）：

1. 经网关的管理写操作要不要只收登录会话、不收访问令牌，随 S1-GW-004 那一类区分定；这一步不限。它决定拿着管理员访问令牌的程序能不能开关连接器、收回成员的连接，S1-GW-004 定的时候留意这一层。
2. 第 7.6 节的各个数值、第 7.3 节请求体上限 4 MiB 够不够、第 5.4 节发起的限流阈值、第 7.4 节的等待与退避时长，由 S1-IDP-049、S1-IDP-050 定，写进身份服务说明。
3. MCP 以后的修订加了新的头，第 7.3 节的白名单跟着改；改的时候同时改 S1-QA-035 的用例与 `connections-gateway.openapi.json` 代发那一节的说明。

原来的第 2 条（`Identity:Connections:LandingPath` 有没有缺省值，`return_url` 没给时落点带人去哪里）定稿时定了，见第 5.5 节。

## 14 定稿时定的（S1-IDP-051）

下表都是纯技术的选择，照 `AGENTS.md` 的规矩（S1-DEC-049）在定稿时定下，不是产品负责人的裁定。碰到产品行为的几处没有在这里定，见第 13 节，其中三处他 2026-12-03 答了（D25.15 至 D25.17）。正文里对应的地方标了「定稿时定的」。其中四条在 ADR-025 里原来标着提议，2026-12-03 转成了它 §2.2 的设计选择：第七个错误码是取舍十八，落点的缺省值是取舍十九，日志与指标是取舍二十，代发不另要调用方的机器身份（第 7.2 节，下表没有单列）是取舍二十一。

| 条目 | 起草时怎么写 | 定稿时定成 | 理由 |
|---|---|---|---|
| 契约分几份 | 三组接口（取舍八） | 账号页用的一份；经网关的与代发合成一份 | S1-IDP-051 的验收要两份；代发与经网关的接口在同一个路径前缀下，同一套网关换签 |
| 空值字段 | `reauth_reason`、`return_url` 没有值时写 `null` | 没有值就不出现（第 1 节第 9 条） | 与身份服务现有的账号接口、目录契约相同；Schema 能写死哪种状态下出现哪些字段 |
| 流程编号的形状 | 不透明的字符串 | 不透明，URL 安全的字符，至多 64 个（第 2 节） | 要放进路径与查询串；沿用登录连接器的流程记录时，它的编号也合这个写法 |
| `reauth_reason` 的取值 | 三个 | 加 `token_write_failed`（第 5.3 节） | 与 ADR-025 §4.2 授权记录的四个原因对齐，第 7.4 节写回失败就置成它 |
| 本人连接的 `status` | `unavailable` 是登记暂时没核对过 | 先看授权记录，没有记录才看核对结果；断开中的按 `not_connected`（第 5.3 节） | 连着的连接不因为元数据一时取不到就显示成连不了；断开中的对本人来说已经断了 |
| 账号页写接口的错误 | 只写了防伪令牌的 400 | 补上 `BAD_REQUEST`、413、415（第 5.2 节） | 现有的账号接口就是这样回的 |
| 发起的限流阈值 | 同一会话每分钟 10 次 | 契约只写 429 与 `Retry-After`，阈值由 S1-IDP-049 定（第 5.4 节） | 阈值是运维参数，钉进契约以后不好调 |
| 回调时连接器没登记 | 没写 | 404 `NOT_FOUND`（第 5.5 节） | 与登录连接器的回调相同 |
| 落点的缺省值，`return_url` 没给时去哪里 | 第 13 节没定 | 没有缺省值，登记了连接器而没配落点就启动失败；没给 `return_url` 时由落点页面定（第 5.5 节） | 落点在产品一侧，Kun 不知道页面在哪里，也不在文档里写产品的页面名 |
| 谁能读流程结果 | 只认发起它的浏览器 | 另要当前成员是发起它的成员，否则 404（第 5.6 节） | 同一个浏览器换了账号，也读不到前一个人的结果；流程里本来就记着发起的成员 |
| 流程过期与中断 | 没写 | 等待中过期读到 `CONNECTION_FLOW_STATE_INVALID`，处理中断读到 `GATEWAY_TIMEOUT`（第 5.6 节） | 落点页面要知道显示什么；与登录连接器相同 |
| 断开中再调断开 | 没写 | 照同样的步骤接着做（第 5.7 节） | 回了 503 以后成员可以重试 |
| 计数查询的区间与排序 | 不给就是最近 30 天 | 只给一头时的缺省、`from` 晚于 `to` 回 400、行的顺序（第 5.8 节） | 边界写清楚，实现与页面不用各猜一套 |
| 计数里算哪些请求 | 没写全 | `requests` 是总数，另两个是它的两部分；401、403、404 不计数（第 5.8 节） | 与 ADR-025 §3.5 的表一致 |
| `connected_members` 算谁 | 连着它的成员数 | 不算正在断开或收回的（第 6.4 节）；它就是 D25.16 说的「连着的人数」（整理者的读法） | 收回进行中的连接已经不能用 |
| 改启用状态 | 示例里带 `expected_revision` | 两个字段都必填；状态没变不改修订号、不记审计、`revoking` 为 0（第 6.5 节） | 乐观并发要带修订号；重复提交不该多出审计 |
| 成员连接列表的顺序与筛选 | 没写 | 按连接时间从新到旧；没登记的编号得到空列表（第 6.6 节） | 分页要有固定的顺序 |
| 代发里对方回的 4xx | 列了九个码；ADR-025 §3.5 写的是「其他 4xx（……）」 | 除了另有处理的 401 与 `insufficient_scope` 的 403，一律原样转回（第 7.5 节） | 照 ADR 的写法；对方的 403 这类答复调用方看得懂，改成 502 反而误导成可以重试 |
| 等刷新超时、刷新以后的退避期 | 没写回什么 | 504 `GATEWAY_TIMEOUT`；502 `BAD_GATEWAY`（第 7.4、7.5 节） | 与对方超时、对方出错同一类 |
| 怎么分 Kun 的错误与对方的答复 | 看媒体类型 | 对方也回 `application/problem+json` 时看 `type` 与 `code`（第 7.5 节） | 对方的 MCP 服务也可能用这个媒体类型 |
| 第 7.4、7.6 节的数值 | 提议，实现任务定 | 不写进契约，由 S1-IDP-050 定 | ADR-025 §12.2 第 5 条已经这样写 |
| 第 7.7 节地址核对的细节 | 提议 | 照做 | 都是加固的技术细节，S1-IDP-049 的验收已经照它们写 |
| 第七个错误码 | `CONNECTION_ADDRESS_NOT_ALLOWED`，502，提议 | 名字与状态码照提议，协议类，不可原样重试（第 9 节） | 调用方改不了；单列一个码，平台一眼看出是地址规则挡的 |
| 审计的动作名与字段 | `identity.connection.*`，提议 | 能力编号 `qian.identity.server/connection.*`，结果写在 `result`，字段用小驼峰（第 10 节） | 照身份服务现有审计的写法 |
| 日志与指标（ADR-025 §5.2） | 提议 | 照做，由 S1-IDP-050 落实（第 10 节） | 平台运营这一步不看计数（D25.14），日志与指标不能变成看计数的入口 |
