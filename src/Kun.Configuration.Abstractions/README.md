# Kun.Configuration.Abstractions

Config seam 的 Definition，提供服务键、只读端口、规则解析和统一错误词汇，直接依赖 Kun.Runtime、Kun.Core 与标准配置抽象。宿主配置源位于 Kun.Configuration.Apollo，平台组件在 Kun.Configuration.Platform，组件库不依赖 Registry、Lifecycle 或 Capabilities。

ConfigDefinition.Key 对应 Config，ctx.Config() 按当前 scope 解析 IConfigService。GetValue / GetRequiredValue 读取层次键，ReadSection 返回只读快照，GetReloadToken 提供变更通知；监听句柄由消费者交给 ctx.Effect。缺失必需值使用 CONFIG_REQUIRED_MISSING，引导项不合法使用 CONFIG_BOOTSTRAP_INVALID，均走 ErrorDetail。

S1-CFG-003 增加的契约：错误码 CONFIG_RELOAD_REJECTED（强类型配置候选值未通过校验、已保留旧值）；进程内事件 `ConfigRuntimeEvents.ReloadFailed`（`config/reload-failed`，载荷 `ConfigReloadFailed` 不含配置值）与先保留名称的集成事件 `ConfigEvents.ReloadFailedType`（`config.reload.failed.v1`）；Apollo 发布审计的能力 ID `ConfigEvents.ReleaseAppliedCapabilityId` / `ReleaseRejectedCapabilityId`；配置值读取权限点 `ConfigDefinition.ValuesReadPermission`（`qian.config:values:read`）。强类型配置监视器在 Kun.Configuration，发布审计在 Kun.Configuration.Platform，HTTP 接口在 Kun.Configuration.AspNetCore。

S1-CFG-010 增加的契约：可写密钥库的写入端口 `ISecretStore`（`WriteAsync`、`RotateAsync`、`DeleteAsync`），只返回引用与版本号 `SecretVersion`，不回传值，读值仍只经 `ISecretResolver`；`SecretAccessEvent` 加 `Operation`（`SecretOperations` 里的 resolve、write、rotate、delete、rewrap，缺省 resolve）与 `Version`；错误码 SECRET_INTEGRITY_FAILED（密文、包裹或绑定的上下文校验不过）；审计能力 ID `ConfigEvents.SecretResolveCapabilityId` 等五个（`qian.config:secret:*`，后缀同上面五种操作）。缺省实现在 Kun.Configuration.Secrets，进审计链在 Kun.Configuration.Platform。`IConfigService` 仍然只读。

适用于全部 .NET profile。标准 qian.config 适配宿主 IConfiguration，qian.config.apollo 适配实际 Apollo 源；代码字段生成与 qian add 安装仍由 SDK/CLI 任务交付。独立宿主可直接注入 IConfigService，无需平台组件。

## 模型体验

本端口用于受信任代码读取，不自动向模型公开原始配置值；秘密权限校验与脱敏读取由专属配置任务交付。

## 已知限制与延期项

IFeatureFlags 经 IConfigService.Flags 提供只读灰度求值。可选 FeatureFlagDrafts 管理端口与 Config 读取分开，FeatureFlagDraft / FeatureFlagPolicy / FeatureFlagDraftResult 是固定草稿输入输出；不公开任意键、地址、Token 或发布操作。这里不实现租户设置、秘密存储、灰度算法或发布审批；实现与审计写入都在 Provider。配置源顺序、引导及降级矩阵见 Provider README。
