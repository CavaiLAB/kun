# 网关 Definition

本包定义 `Gateway` 服务键、只读 `IGatewayService` 及静态路由与 `GatewayRateLimits` 配置词汇，不依赖 Provider。`GatewayDefinition.Gateway()` 从当前插件上下文解析服务；`AudienceFor(clusterId)` 只接受已登记的下游，返回该 cluster 的唯一 S2S 受众。

`GatewayRoute.RateLimiterPolicy` 必须显式设置为 `kun-default` / `tenant` / `user`，缺失时 Provider 在宿主装配前拒绝；`GatewayConfiguration.RateLimits` 缺省为三种策略各 100 次/分钟，副本间共享 Redis。

`GatewayRoute` 另有三个可选属性（S1-GW-006）：`Credential` 省略时访问令牌与登录会话都收，`access-token` 只收访问令牌；`Streaming` 标流式路由，响应不缓冲，活动超时缺省 600 秒（cluster 上配得更长时取 cluster 的）；`ActivityTimeoutSeconds` 是本路由转发的活动超时（1–3600 秒）。取值不对时 Provider 在宿主装配前拒绝，行为见 [Provider 主文档](../Kun.Gateway.Shell/README.md#按路由的凭据与流式转发s1-gw-006)。

默认 Provider 为 `Kun.Gateway`，进入 gateway profile。组件文件夹、配置 Schema、安装边界与验证见 [Provider 主文档](../Kun.Gateway.Shell/README.md)。

## 模型体验

该 seam 不公开模型工具，不接收请求中的 issuer、audience、路由地址或凭据。消费方只能读取当前挂载状态和构建宿主时确定的下游受众。

## 已知限制与延期项

静态配置不代表已通过 NativeAOT 或私有源安装验收。动态路由、能力聚合与可见性由 GW-003 接续。
