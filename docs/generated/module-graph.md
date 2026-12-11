# 模块图

由 `kun docs generate` 派生；profile：` platform `。请修改输入后重新生成。

这是经过依赖校验的静态挂载计划，不是运行实例的就绪状态。

| 条目 | 组件 | 来源层 | 状态 |
|---|---|---|---|
| ` global/registry ` | ` kun.registry@1.2.1 ` | 0（bundle） | 已解析，尚未执行 |
| ` global/lifecycle ` | ` kun.lifecycle@1.1.1 ` | 0（bundle） | 已解析，尚未执行 |
| ` global/capabilities ` | ` kun.capabilities@1.1.1 ` | 0（bundle） | 已解析，尚未执行 |
| ` global/hooks ` | ` kun.hooks@1.0.1 ` | 0（bundle） | 配置骨架 |
| ` global/tenancy ` | ` kun.tenancy@2.3.1 ` | 0（bundle） | 已解析，尚未执行 |
| ` global/identity ` | ` kun.identity.client@1.2.1 ` | 0（bundle） | 已解析，尚未执行 |
| ` global/authz ` | ` kun.authz@1.2.0 ` | 0（bundle） | 已解析，尚未执行 |
| ` global/data ` | ` kun.data@1.2.1 ` | 0（bundle） | 已解析，尚未执行 |
| ` global/files ` | ` kun.files@2.1.1 ` | 0（bundle） | 已解析，尚未执行 |
| ` global/config ` | ` kun.config.apollo@1.0.1 ` | 0（bundle） | 配置骨架 |
| ` global/events ` | ` kun.events@1.2.1 ` | 0（bundle） | 已解析，尚未执行 |
| ` global/audit ` | ` kun.audit@1.1.1 ` | 0（bundle） | 已解析，尚未执行 |
| ` global/observability ` | ` kun.observability@1.0.1 ` | 0（bundle） | 配置骨架 |
| ` global/notify ` | ` kun.notify@1.0.1 ` | 0（bundle） | 配置骨架 |
| ` global/notify.inbox ` | ` kun.notify.channel.inbox@1.0.1 ` | 0（bundle） | 配置骨架 |
| ` global/notify.email ` | ` kun.notify.channel.email@1.0.1 ` | 0（bundle） | 配置骨架 |
| ` global/notify.sms ` | ` kun.notify.channel.sms@1.0.1 ` | 0（bundle） | 配置骨架 |
| ` global/scheduler ` | ` kun.scheduler@1.1.1 ` | 0（bundle） | 配置骨架 |
| ` global/realtime ` | ` kun.realtime@1.0.1 ` | 0（bundle） | 配置骨架 |
| ` global/entitlement ` | ` kun.entitlement@1.0.1 ` | 0（bundle） | 配置骨架 |
| ` global/shell ` | ` kun.shell@1.0.1 ` | 1（bundle） | 配置骨架 |

挂载顺序：` global/data ` → ` global/registry ` → ` global/config ` → ` global/audit ` → ` global/authz ` → ` global/lifecycle ` → ` global/tenancy ` → ` global/capabilities ` → ` global/hooks ` → ` global/identity ` → ` global/files ` → ` global/events ` → ` global/observability ` → ` global/notify ` → ` global/notify.inbox ` → ` global/notify.email ` → ` global/notify.sms ` → ` global/scheduler ` → ` global/realtime ` → ` global/entitlement ` → ` global/shell `

```mermaid
flowchart LR
  n0["global/registry"]
  n1["global/lifecycle"]
  n2["global/capabilities"]
  n3["global/hooks"]
  n4["global/tenancy"]
  n5["global/identity"]
  n6["global/authz"]
  n7["global/data"]
  n8["global/files"]
  n9["global/config"]
  n10["global/events"]
  n11["global/audit"]
  n12["global/observability"]
  n13["global/notify"]
  n14["global/notify.inbox"]
  n15["global/notify.email"]
  n16["global/notify.sms"]
  n17["global/scheduler"]
  n18["global/realtime"]
  n19["global/entitlement"]
  n20["global/shell"]
  n7 -->|"Data"| n0
  n9 -->|"Config"| n1
  n7 -->|"Data"| n1
  n0 -->|"Registry"| n1
  n11 -->|"Audit"| n2
  n11 -->|"CommandAudit"| n2
  n6 -->|"CommandAuthorization"| n2
  n4 -->|"CommandTenancy"| n2
  n7 -->|"Data"| n2
  n0 -->|"Registry"| n2
  n4 -->|"Tenancy"| n2
  n7 -->|"Data"| n4
  n7 -->|"Data"| n6
  n7 -->|"Data"| n8
  n7 -->|"Data"| n11
  n7 -->|"Data"| n17
  n4 -->|"Tenancy"| n17
  n11 -.->|"Audit"| n1
  n6 -.->|"AuthzSuperadminBypass"| n1
  n6 -.->|"AuthzSuperadminCheck"| n2
```

