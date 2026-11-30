# Kun.ModelGateway.Abstractions

平台档契约包。组件通过 `ModelGatewayDefinition.Key` 取得模型目录、聊天路由和已批准的上游绑定。目录与路由要求当前租户上下文匹配，绑定只包含部署批准的地址和凭据引用。平台管理员统一配置上游、凭据与开放模型，工作区通过模型逻辑名访问。

数据库、管理端点与上游请求由 [Kun.ModelGateway](../Kun.ModelGateway/README.md) 提供。
