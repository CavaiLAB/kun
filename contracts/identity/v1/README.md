# 身份契约 v1

## 个人注册与登录

[注册与登录渠道 OpenAPI](login-channels.openapi.json) 描述登录方式发现、邮件与短信验证码、邮箱注册，以及微信桌面扫码和小程序确认。登录接口复用既有工作空间选择、强制改密和会话结果。

1.1.0（S1-IDP-053）加了登录方式的后台配置用到的两处，都是匿名 GET：

- `GET /api/identity/login-methods` 收可选的 `client_id`，按客户端登记的端类型分网页与客户端两个登录入口，多回登录入口 `surface`、这个入口下可用且打开的方式 `methods`（顺序就是登录页上的顺序，第一个是首选；一个都没有时只有 `password`）、企业 SSO 的设置 `sso`（只在方式里有它时给出）与协议链接 `terms`（至少填了一个时给出）。原来的四个字段照旧；`email`、`sms`、`wechat` 与 `methods` 里有没有对应的方式一致。
- `GET /api/identity/sso/enterprises?q=` 按企业名称搜索自己配了企业单点登录连接器的企业（平台级的连接器不算），回名称与企业域名（即租户号），最多 10 个；后台配置里没打开搜索时一律 404。

## 登录方式的平台级设置（运营接口）

[login-methods-admin.openapi.json](login-methods-admin.openapi.json) 是 `GET`/`PUT /api/integrations/login-methods` 的契约（S1-IDP-053）：五种登录方式的顺序与在网页登录页、客户端上开不开，企业单点登录的默认企业域名、域名后缀与按企业名称搜索，协议链接。挂在集成中心的运营接口下，经网关进来（运营受众 `qian-operations`），只收平台超管，权限点与审计与集成中心相同；字段 camelCase，与集成中心其余的运营接口一致。

- **读**：设置加每种方式此刻能不能用、不能用的原因，以及默认企业域名对应的企业的状态；从没配过时 `revision` 为 0、内容是缺省值。
- **写**：整份替换，带读取时的 `revision`，对不上回 409 `CONFLICT`（`#/revision`）；字段不合规回 400 `INPUT_INVALID`，pointer 指到字段。
- **错误**：一律是 ErrorDetail；没登录 401，不是平台超管 403，身份组件没用内置账号模型挂载 404。

`Kun.Identity.Server.Tests` 的 `LoginMethodContractTests` 核对两份契约登记的路径与方法同实际端点一致、取值（方式、入口、原因、默认企业域名的状态）与代码里的常量一致、管理接口的响应按平台宿主的 JSON 选项序列化后符合 Schema 且字段逐个对得上、写入示例读得进来，以及各示例符合 Schema；`LoginMethodTests` 里公开接口的真实响应按契约 Schema 校验，管理接口经网关的整条路在 `PlatformIdentityHostTests` 里验。

## 带密钥的客户端结束账号会话

[session-end.openapi.json](session-end.openapi.json) 是 `POST /connect/session/end` 的 OpenAPI 3.1 契约（S1-IDP-046）：依赖方的服务端（比如网关）在人点「退出登录」时不靠浏览器结束身份服务里的那次登录。这是 Kun 私有的端点，不是 OIDC 标准的一部分；标准的结束会话端点 `/connect/logout`（浏览器里的确认表单）照旧保留，不在本契约里。

- **地址的发现**：发现文档以私有元数据 `kun_session_end_endpoint` 公布端点地址（契约里的 `x-qian-discovery-metadata`）。没有这一项的身份服务没有这条路，依赖方只结束自己的会话。
- **请求**：表单，必填 `sub` 与 `sid`（客户端登录时验过签的 id_token 里的两项），不带任何令牌。客户端用登记的密钥认证：`Authorization: Basic`，或者表单里的 `client_id` 加 `client_secret`，只能用一种。
- **响应**：204 表示会话已经结束，此前已经结束的也是 204。
- **错误**：一律是 ErrorDetail。客户端认证没过 401 `UNAUTHENTICATED`（公开客户端也是）；没有结束会话端点的权限 403 `AUTHZ_DENIED`；这个客户端名下没有这个会话 404 `NOT_FOUND`（不存在与只签给别的客户端答复相同）；请求不合规 400 `INPUT_INVALID`；请求体不是表单 415 `UNSUPPORTED_MEDIA_TYPE`。

`Kun.Identity.Server.Tests` 的 `ClientSessionEndContractTests` 核对契约登记的路径与方法、表单字段与长度上限、响应与元数据名同实际端点一致，示例符合 Schema；`ClientSessionEndTests` 在真实的协议面上验行为。依赖方一侧的调用是 `Kun.Identity` 的 `KunOidcClient.EndSessionAsync`。

## 身份事件 payload

五份 `identity.*.v1` Schema 对应 `IdentityEventIds` 和类型上的稳定 `[IntegrationEventId]`，由 `Kun.Identity.Abstractions` 嵌入分发。外层信封沿用 `contracts/v0/event-envelope.schema.json`；UUID 直接引用冻结 S2S Schema 的定义，不再抄写另一份规则。

事件为登录、退出、改密、锁定和会话吊销。只发送身份投影与修订信息，不发送密码、哈希、OTP 或令牌。会话标识是内部失效关联字段，日志只允许哈希或脱敏标识。

## 目录变更事件 payload

十二份 `directory.*.v1` Schema 对应 `DirectoryEventIds`（S1-IDP-010），同样由 `Kun.Identity.Abstractions` 嵌入分发，并随 `RegisterIdentityEvents` 一起登记，嵌入内置账号的宿主不需要另外接线：

| 事件 | 何时发出 |
|---|---|
| `directory.org.created.v1` / `updated.v1` / `moved.v1` / `deleted.v1` | 组织新建；名称、类型、主管或责任岗位变化；换父组织（只为被移动的子树根发一条，带新旧 path）；删除（子树里每个组织各一条，连带删除的岗位各发一条 `directory.position.deleted.v1`） |
| `directory.position.created.v1` / `updated.v1` / `moved.v1` / `deleted.v1` | 岗位的同类变化，规则同组织；被删的岗位若是某组织的责任岗位，该组织另发一条 `directory.org.updated.v1` |
| `directory.member.created.v1` | 成员加入租户 |
| `directory.member.relations_changed.v1` | 成员的组织、岗位、用户组归属集合变化（集合不变不发），同时带替换前后的完整归属（含主归属标记） |
| `directory.member.status_changed.v1` | 成员启用、停用、锁定、从目录删除或重新启用；新增成员恢复本租户删过的成员时同样发这一种，`deleted` 由 true 变为 false（R163） |
| `directory.member.profile_updated.v1` | 档案内容变化（内容不变不发）；载荷只有成员标识，消费方按需回读 |

载荷只带 id 与结构字段（path、depth、父节点、责任岗位、主管、状态、归属），不带组织名、岗位名、姓名、账号与联系方式；消费方需要名称时经目录查询回读。每条载荷都带 `directory_revision`：本租户目录修订号，每次目录写入加一，同一次写入发出的多条事件共用一个修订号，消费方据此排序、去重。事件与目录写入在同一事务进入 Outbox，写入失败不留事件。平台账号的停用、锁定（运营经 `SetPersonStatusAsync` 改账号层状态）不改成员状态，也不发目录事件（R156）；派生查询仍把这样的人算作不在任（R154）。需要知道责任人是否在任的消费方（如 S2 的审批派单）在用时调用派生查询，不靠目录事件缓存。

## 目录查询契约（Agent 契约）

[directory.openapi.json](directory.openapi.json) 是目录只读接口的 OpenAPI 3.1 契约：组织类型、组织树、岗位、用户组、成员检索与按 id 批量、部门成员、岗位任职、成员归属、成员档案，以及派生查询——按岗位链的上级责任人、直属主管、部门负责人、我的下属（S1-IDP-010）。每个查询带意图式 description（回答什么问题、什么时候用、什么时候改用别的查询）与请求 / 响应示例，供 Agent 选用查询。

`Kun.Identity.Server.Tests` 的 `DirectoryAgentContractTests` 核对契约登记的路径与 Identity Server 实际的 GET 端点逐一对应、每个查询都有描述与示例、示例符合 Schema、Schema 与目录记录的序列化逐字段一致，以及前端框架业务组件包的契约（`@cavailab/qian-biz` 的 `contracts/biz.openapi.json`，测试读钉住的仓库根的副本 `tests/Kun.Identity.Server.Tests/Contracts/biz.openapi.json`）的目录部分与本契约逐字段一致；`DirectoryQueryTests` 用真实会话调遍每个端点与查询参数，响应都要通过契约 Schema 的严格校验。

## 成员管理契约

[directory-members.openapi.json](directory-members.openapi.json) 是「新增成员」的 OpenAPI 3.1 契约（S1-IDP-017）：
- **操作**：`POST /api/directory/members`，标 `x-qian-side-effect: write`；`x-qian-capability` 指向规则相同的标准能力 `qian.identity.server/directory.member.add`。
- **请求**：标识、显示名、初始密码（必填，writeOnly）与可选账号，不允许多余字段，所以也没有租户字段。
- **响应**：`membership`、`person_created`、`restored`、`granted_roles`。`membership` 与目录查询契约的 `Membership` 是同一份定义。`restored` 为 true 表示恢复了本租户从目录删除的原成员，恢复后角色只保留 `tenant.user`（R163）。
- **错误**：一律是 ErrorDetail，字段错误的位置用请求字段名。满额返回 422 `CARDINALITY_USER_LIMIT`；标识已被占用返回 409 `IDENTIFIER_IN_USE`；指定的账号已被本租户别的成员占用返回 409 `ACCOUNT_IN_USE`，先于标识判定（R163）。

`Kun.Identity.Server.Tests` 的 `DirectoryMemberContractTests` 核对以下几项：契约登记的操作与实际端点一致；请求 Schema 与服务端绑定的请求体逐字段一致；响应 Schema 与新增结果的序列化逐字段一致；`Membership` 与查询契约结构相同；示例符合 Schema。`DirectoryMemberAddTests` 里的真实响应同样按契约 Schema 校验。

## 连接器代持授权契约

[connections-account.openapi.json](connections-account.openapi.json) 与 [connections-gateway.openapi.json](connections-gateway.openapi.json) 是连接器代持授权的 OpenAPI 3.1 契约（S1-IDP-051，依据 [ADR-025](../../../docs/adr/ADR-025-connector-delegated-authorization.md)）。连接器是第三方的 MCP 服务；成员授权一次以后，第三方令牌由身份服务代持，连接器的请求由身份服务代发。理由与做法见[契约草案](../../../docs/prd/specs/connector-delegated-auth-interface.md)，它的第 14 节列了定稿时定的技术选择，第 13 节列了没有定的。

现状：契约已定稿，接口还没有实现（规划）。身份服务还没有映射这些路径，查询、管理与连接由 S1-IDP-049 实现，代发与计数由 S1-IDP-050 实现，网关的两条路由由 S1-GW-006 加。

- **账号页用的**（`connections-account`）：成员在身份服务域名下的账号页列出本人的连接、发起连接、读连接的结果、断开，看本人的代发计数；回调 `/connect/grant/callback/{connectorId}` 与登录连接器的回调分开。认身份服务的账号 Cookie，写接口要 JSON 与防伪令牌（先 `GET /api/identity/csrf`），规矩与现有的账号接口相同。
- **经网关的**（`connections-gateway`）：成员查本人的连接；本租户的管理员看、开关本租户的连接器，看、收回本租户成员的连接，看本租户的计数合计；代发 `/api/connections/{connectorId}/mcp`。都经网关的平台受众进来，认网关的登录会话或这个人的访问令牌，代发只认访问令牌（`security` 里只有 `bearerAuth`）。管理接口的权限点写在 `x-qian-permission`：读是 `qian.identity.server:connection:read`，写是 `qian.identity.server:connection:manage`。
- **代发**只写路径、方法、认人与 Kun 自己的错误。MCP 的消息体不给 Schema，对方的答复写成 `default`、不描述内容；转发哪些头写在路径的说明里。
- **错误**：Kun 自己的错误一律是 ErrorDetail。新增的七个码在 `Kun.Identity.Abstractions` 的 `IdentityErrors` 里定义，归 `qian.identity`，随 `IdentityErrors.Register` 登记：业务类 `CONNECTION_NOT_ENABLED`、`CONNECTION_REQUIRED`、`CONNECTION_REAUTH_REQUIRED`、`CONNECTION_SCOPE_INSUFFICIENT`（都是 409），`CONNECTION_FLOW_STATE_INVALID`、`CONNECTION_DENIED`（都是 422），协议类 `CONNECTION_ADDRESS_NOT_ALLOWED`（502，不可原样重试，错误体里不写地址）。导出样例在 `contracts/v0/fixtures/error-catalog.valid.json`。
- **三条已定的裁定落在哪里**：租户关掉连接器后成员已有的连接收回（D25.12），在启用状态的 `PUT` 说明里，答复带 `revoking`，收回进行中的连接在管理员的列表里是 `disconnecting`，审计原因是 `tenant_disabled`；内网地址只放行登记里明写的、云元数据地址一律不放行（D25.13），落到 `CONNECTION_ADDRESS_NOT_ALLOWED`，出现在发起、回调、读结果与代发里，断开与收回遇到时不去吊销、本地照删、结果是 `failed`；代发的计数成员看自己的、本租户管理员看合计、平台运营这一步不看（D25.14），计数的查询只有账号页的本人计数与经网关的本租户合计两个，运营受众下没有计数接口。2026-12-03 又定了三条：管理员看成员的连接列表时，不显示单人的用量和最近一次使用时间（D25.15）；管理员看的用量合计不按成员分，只按连接器合计，另给连着的人数（D25.16），人数照整理者的读法就是连接器列表里的 `connected_members`；用量计数保留 180 天（D25.17）。见契约草案第 5.8、6.4、6.6、6.8 节。
- **令牌**：第三方令牌与它在密钥库里的引用不出现在任何请求与响应里。

`Kun.Identity.Server.Tests` 的 `ConnectionContractTests` 核对：两份都是 OpenAPI 3.1，路径与方法是上面这些，`operationId` 唯一；请求与响应的示例符合 Schema，多一个字段、少一个必填字段都被拒；ErrorDetail 的示例与错误码目录渲染的文案一致；错误响应一律是 ErrorDetail，说明里点到的错误码都已登记；两份共用的定义逐字相同；代发只认访问令牌、管理接口写了权限点、不出现令牌与引用；上面三条裁定落在契约里的几处，包括两份契约的路径都不在网关缺省路由表的运营受众下。`Kun.Identity.Abstractions.Tests` 的 `ConnectionErrorsTests` 核对七个码的类别、状态码与归属，以及导出与 fixture 逐项一致。接口实现以后，由实现任务补上路径与实际端点一致的核对。

## 共同约定

载荷不含信封字段（[S1-DEC-020](../../../pm/tasks/S1-DEC-020.md)）：`event_id`、`occurred_at` 由 Kun.EventBus 的写入端入队时生成，`tenant_id` 取发布时的租户上下文，三者只在信封上，消费端从信封读取。生产方在事件所属租户的作用域内入队；平台级身份事件在租户作用域外入队，信封 `tenant_id` 为 null。目录事件一律在所属租户作用域内入队。

字段、属性标记和源生成 JSON 由 `Kun.Identity.Abstractions.Tests` 逐一校验。自首个发布版本起，破坏性变化新增 v2 类型与 Schema，不覆盖 v1；发布前去掉信封字段这一次就地修正由 S1-DEC-020 裁决。

SCIM 2.0 核心 Schema 不在本目录，见 [contracts/scim/v2](../../scim/v2/README.md)。
