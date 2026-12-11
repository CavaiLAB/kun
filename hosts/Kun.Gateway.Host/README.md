# gateway 业务宿主

入口是本目录 `Program.cs`，可执行项目为 `Kun.Gateway.Host.csproj`，是 gateway profile 的业务启动项目。按 DEC-030 组合真实 Apollo、Identity.Client、Redis、NativeData、NativeAudit 与 Gateway；EF Data 留在平台与 Scheduler。网关契约与安全行为以 [Provider 主文档](../../src/Kun.Gateway.Shell/README.md) 为准。

## 启动输入

`appsettings.json` 提供不含凭据的配置结构。部署前把示例地址替换为当前环境的规范 issuer、下游地址与实际 Traefik CIDR；空 CIDR 数组不会信任任何转发头。环境变量前缀为 `KUN_`，也可用命令行覆盖；Apollo 的公共/组件/application namespace 仍按 Config Provider 的固定优先级合成。

内容根固定为程序所在目录（`AppContext.BaseDirectory`），与平台宿主相同，不随启动时的工作目录变（S1-GW-005）：`appsettings.json` 与 `appsettings.<环境名>.json` 从程序目录读，写成相对路径的 `Secrets:Directory`、`Apollo:CacheDir` 与 Kestrel 证书路径也按程序目录解析。命令行的 `--contentRoot` 与环境变量 `ASPNETCORE_CONTENTROOT`、`DOTNET_CONTENTROOT` 不改变内容根；要换配置，改程序目录里的文件，或者用 `KUN_` 环境变量、命令行与 `Secrets:Directory` 覆盖。`Identity:SecretMountRoot`、`Identity:DataProtectionKeysDirectory` 与 `Shell:*` 写成相对路径时按当前工作目录解析，部署时写绝对路径；`Gateway:SigningKeyPath`、`Gateway:PublicKeyPath` 与 `ConnectionFiles:*` 只收绝对路径。

- 身份服务登记 `Identity:ClientId`、精确的 `Identity:RedirectUri` 与 `Gateway:IdentityAudience`。回调在服务端 `/auth/callback`，与外壳未来页面的最终路径须按身份产品决定配置。
- RSA 私钥投射到 `Gateway:SigningKeyPath`，以原子文件替换完成轮换；不会在生产缺钥时自动生成密钥。
- `ConnectionFiles:Audit`、`ConnectionFiles:PlatformAudit`、`ConnectionFiles:Redis` 指向宿主 Secret 文件。数据库使用独立的 NOINHERIT 受限登录，分别对应 `Audit:TenantRole` / `Audit:PlatformRole`；`Audit:FunctionOwner` 是离线迁移配置的专用 NOLOGIN 函数 owner。宿主登记 `audit_tenant` / `audit_platform` 两个 NativeData 绑定，表与精确保护策略来自 NativeAudit 的固定源码声明。
- `Identity:SecretMountRoot` 下的 `kun/identity/client-secret` 通过固定 `secretRef://platform/identity/client-secret` 解析。生产接收端把这次解析记入真实平台审计链，写失败不会返回密钥，不使用空审计接收端。
- 交付的路由表按簇转发（R144）：`/api/capabilities/**`、`/api/authz/**` 与其余 `/api/**` 进 `jiangxin-platform`，`/api/tenancy/**` 与开通申请的运营接口 `/api/signup/applications/**`、`/api/signup/meta/**`（S1-DEP-011）进 `jiangxin-operations`；网关按簇 id 签不同受众的 S2S，两个簇都指向[平台生产宿主](../Kun.Platform.Host/README.md)的同一服务地址，以后要拆只改簇地址。
- 连接器的两条路由（S1-GW-006，见 [ADR-025](../../docs/adr/ADR-025-connector-delegated-authorization.md) §3.1）：代发 `/api/connections/{connectorId}/mcp`（路由 id `connections-mcp`）与 `/api/connections/{**rest}`（本人的连接与 `/api/connections/admin/…` 管理接口，路由 id `connections`），都进 `jiangxin-platform`、限流策略 `user`，排在兜底的 `/api/{**rest}` 之前。代发那条写了 `"Credential":"access-token"` 与 `"Streaming":true`，行为见下文「路由的凭据与流式转发」。两组端点由身份服务提供，归 S1-IDP-049、S1-IDP-050，还没有实现；同进程的形状里身份服务与平台在同一个进程，所以簇照旧是 `jiangxin-platform`。拆分部署（ADR-017 的目标形状，还没有实现）时，把这两条的 `Cluster` 换成指向身份服务进程的簇。
- **自己维护 `Gateway:Routes` 的部署，要照样加上这两条**，代发那条的 `Credential` 与 `Streaming` 一个不少，与缺省配置一样放在兜底的 `/api/{**rest}` 之前。漏了代发那条，代发请求落到 `connections` 或兜底路由上：登录会话也能进，转发照 cluster 的活动超时（没配就是转发组件缺省的 100 秒）没有字节就断。宿主配置按下标合并数组：在 `appsettings.<环境名>.json`、Apollo 或 `KUN_` 环境变量里只覆盖其中几项时，没写的键从交付表同一下标的那一项继承（落在代发路由下标上的项会带上它的 `Credential` 与 `Streaming`），条数比交付表少时多出来的交付项也还在。所以要么整张表每项的键写全，要么换掉整个 `appsettings.json`；按下标单独覆盖某一项的（比如 `KUN_Gateway__Routes__7__Cluster`），核对下标，兜底路由的下标从 7 变成了 9。
- 配置源 `Config:Source`（R150 ①）：缺省 `apollo`，按上文合成 Apollo 配置并挂 `kun.config.apollo`；`host` 只读宿主配置（JSON、Secret 目录、`KUN_` 环境变量、命令行），挂只读宿主配置根的 `kun.config`，不连 Apollo、不需要 `Apollo:*`。`host` 是 staging 首次部署在 Apollo 联调（S1-DEP-005）之前的过渡形状；其它取值启动前拒绝。
- 外壳托管（S1-DEP-011，R144 ②）：给出 `Shell:Root`（外壳 `dist/host` 构建产物目录，必须有 `index.html`）时网关托管外壳与远程制品：`UseKunShell` / `MapKunShell` 提供页面、`/app-config.json`（`Shell:ConfigFile`，ConfigMap 挂载）与 `/remotes/<组件>/**`（`Shell:Remotes:<组件>` 指向该组件 MF 远程的构建产物目录，如 `kun.tenancy`、`kun.tenancy.signup`），`MapKunShellBootstrap` 提供 `/api/shell/bootstrap`。不给 `Shell:Root` 时不托管，行为与之前相同。
- 每条 `Gateway:Routes` 必填 `RateLimiterPolicy`（`kun-default` / `tenant` / `user`）；缺失时启动前拒绝。可用 `Gateway:RateLimits:KeyPrefix`、`WindowSeconds`、`IpPermitLimit`、`TenantPermitLimit`、`UserPermitLimit` 覆盖限额；配置含义与缺省值见 [Provider 主文档](../../src/Kun.Gateway.Shell/README.md#路由限流s1-gw-002)。所有副本使用相同前缀与配置，共享现有 Redis 连接。
- `Identity:DataProtectionKeysDirectory` 是各副本共享的持久密钥目录，Redis 会话使用稳定前缀。
- Apollo 启用 AccessKey 时，配置值为 `secretRef://platform/apollo/access-key`，`ConnectionFiles:ApolloAccessKey` 指向引导 Secret 文件。宿主先按 JSON → Secret 文件 → `KUN_` 环境变量 → CLI 构造独立引导快照，冻结路径；签名回调每次读取该文件以支持原子轮换，不反向读取尚在装配的 Apollo 配置根。`KUN_Secrets__Directory` 与 CLI 的 `--Secrets:Directory` 均可指定挂载配置目录。

数据库 schema、函数和 RLS 策略由离线迁移连接调用 `NativeAuditStorage.MigrateAsync` 预先完成；在线宿主没有管理员连接，只校验，不建表、不迁移。全部真实组件挂载为 Ready 后才开始监听；任一依赖失败会阻止启动。启动日志记录动态代码能力；这个开关不是原生产物的独立证明，仍必须核验严格发布及真实二进制运行。停机先停止 HTTP、再逆序卸载 Runtime，最后释放 DI 容器。

```bash
dotnet run --project hosts/Kun.Gateway.Host -c Release -- --urls http://0.0.0.0:8080
```

此命令需要上述真实依赖和 Secret 文件，不会以测试替身自动补齐。用 `dotnet run` 时程序目录是构建输出目录（如 `bin/Release/net10.0/`），读的是构建时复制过去的 `appsettings.json`。开发诊断可使用 `ASPNETCORE_ENVIRONMENT=Development` 连接回环 HTTP 身份发行方；生产要求 HTTPS metadata。

## 当前验证与接续

宿主的 Release 编译与共享生产 Gateway / Identity.Client 的安全专项分别验收。完整原生门是 [生产宿主 driver](../../tests/Kun.Gateway.Host.AotTests/README.md)：直接运行本项目发布产物，连接真实 Apollo、受限 PostgreSQL、Redis 与身份服务，并读回实际生产进程写入的审计链。`Dockerfile.acceptance` 保留测试编排所需 SDK，只用于固定 Linux 验收环境。

2026-10-23 使用正式 Kun `2026.10.23` 完成固定 Linux arm64 严格发布，零 IL 诊断；同一生产二进制通过 ELF/noDLL 与完整 driver，实际 Cookie/Bearer 换签、3 条平台审计的回读验链及 SIGTERM 正常停机均通过。默认 profile 据此恢复 `build.aot: true`。Kun JWKS 修复在上游交付并正式发包，Kun 只通过 KunVersion 消费。Linux x64 的相同持续门由 `gateway-host-aot` CI 执行。

`plugins/kun.bundle.gateway/config/kun.patch.yml` 声明与本宿主一致的 NativeData / NativeAudit 绑定及网关默认值。CLI 当前负责 profile 合成/校验，不提供通用进程启动命令；启动本宿主的命令如上，发布入口为 `dotnet publish hosts/Kun.Gateway.Host`，实际运行文件为 `Kun.Gateway.Host`。业务镜像、签名、非 root / 只读根文件系统、distroless 与部署证据属于 DEP-008。

### 转发空闲超时

在对应的 `Gateway:Clusters` 项上设置可选的 `ActivityTimeoutSeconds`，允许范围为 1 到 3600 秒。省略时使用 YARP 的默认值。长上下文模型生成首个 token 前可能长时间没有响应字节，工作区部署应让模型调用链路上的边缘代理和网关覆盖模型服务的等待时间。

单条路由也能设（S1-GW-006）：`Gateway:Routes` 项上的 `ActivityTimeoutSeconds`，同样 1 到 3600 秒，写了就只用它，不看 cluster 上的值；不写时，`Streaming` 为 `true` 的路由取 600 秒与 cluster 上的值里大的那个，别的路由沿用 cluster 的。同一 cluster 上的其他路由不受影响，S2S 受众照旧按 cluster 签。

### 路由的凭据与流式转发

`Gateway:Routes` 的每一项除了必填的 `Id`、`Path`、`Cluster`、`RateLimiterPolicy`，还有三个可选键（S1-GW-006），对应组件配置的 `credential`、`streaming`、`activityTimeoutSeconds`：

| 键 | 取值 | 作用 |
|---|---|---|
| `Credential` | 省略，或 `access-token` | 省略时访问令牌与登录会话都收。`access-token`：只收 `Authorization` 头里的访问令牌；只带登录会话的请求回 401 `UNAUTHENTICATED`（带 `WWW-Authenticate: Bearer`），不转发；会话 Cookie 不参与认证，写请求也不要防伪令牌 |
| `Streaming` | `true` / `false`，缺省 `false` | 流式路由（SSE 一类）：上游的响应头一到就发给调用方，响应体不缓冲、逐块转回；活动超时按上一节 |
| `ActivityTimeoutSeconds` | 1 到 3600 的整数 | 本路由转发的活动超时，见上一节 |

`Credential` 写成别的值（包括大小写不同的 `Access-Token`）、`Streaming` 不是 `true` / `false`、`ActivityTimeoutSeconds` 超出范围，启动前拒绝。

`Credential` 要求宿主先调 `UseRouting` 再调 `UseKunGateway`，本宿主的 `Program.cs` 就是这样组合的；自己组合宿主的照 [Provider 主文档](../../src/Kun.Gateway.Shell/README.md#宿主调用顺序)「宿主调用顺序」，顺序配错时写了 `access-token` 的路由一律 401、不转发，带有效访问令牌也一样。

活动超时是网关等上游下一批字节的上限，不是整条流的时长上限；网关不往流里插保活。网关前面的边缘代理（入口、负载均衡）有自己的空闲超时，代发要的长连接需要它们同样放得下：比如缺省 60 秒没有字节就断的反向代理，要为 `/api/connections/` 调长。
