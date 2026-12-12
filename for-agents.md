> For AI agents: the complete documentation index is available at https://kun.zcclaw.cn/llms.txt, the full documentation bundle is available at https://kun.zcclaw.cn/llms-full.txt.

# 给 AI 编程助手使用 Kun

要让助手把 Kun 接入已有项目，先告诉它目标、项目引用的 Kun 版本和一个能验收的结果。比如“接入统一错误响应”可以用一次找不到批次的请求验收。

## 可以直接复制的提示词

```text
请帮我给 .NET 10 的批次查询接口接入 Kun 的错误响应。先检查项目实际引用的 Kun 包和版本，再从 https://kun.zcclaw.cn/llms.txt 找到 ASP.NET Core 教程，读取它的 Markdown。
对照当前版本确认注册方法和中间件的顺序。保留已有的成功响应，给出最小改动，测试一个存在的批次和一个不存在的批次。报告实际 HTTP 状态、内容类型、错误码，并附上所依据的教程链接。
```

换成自己的任务时，保留项目版本和验收条件。四篇教程都可以在空项目运行：[处理业务结果](https://kun.zcclaw.cn/getting-started.md)、[接入 Web API](https://kun.zcclaw.cn/aspnet-core.md)、[编写请求处理程序](https://kun.zcclaw.cn/requests.md)和[编写运行时组件](https://kun.zcclaw.cn/components.md)。

## 按助手的读法选入口

| 我想让助手做什么           | 从哪里开始                                                                                                                                   |
| ------------------ | --------------------------------------------------------------------------------------------------------------------------------------- |
| 通过网址查一项用法          | 打开 <a href="./llms.txt">LLMs.txt 文档目录</a>，跟随其中的链接只读所需页面。增量抓取见[按 SHA-256 更新缓存](https://kun.zcclaw.cn/llms.md)                            |
| 一次读取全套指南           | 取 <a href="./llms-full.txt">Markdown 全文</a>。需要识别版本或缓存更新时，<a href="./kb-index.json">JSON 索引</a> 给出 `kunVersion`、每页的 Markdown 地址和 SHA-256 |
| 编写 Kun 示例或设计文档界面   | 阅读[设计约定](https://kun.zcclaw.cn/design.md)，也可直接获取 <a href="./design.md">design.md 原文</a>                                                 |
| 从终端离线检索并读取一篇教程     | [使用文档 CLI](https://kun.zcclaw.cn/cli.md)，按主题搜索，然后用返回的路由读正文                                                                              |
| 让 IDE 中的助手按需调用文档工具 | [配置本地 MCP Server](https://kun.zcclaw.cn/mcp.md)，用同一份指南列目录、检索、读取                                                                         |

## 按接口查契约

公开仓库的[契约目录](https://github.com/CavaiLAB/kun/tree/main/contracts)按领域组织。下表链接到主干；修改已有项目时，在 GitHub 的版本选择器切换到项目所用的发行标签。包名和包源见[选择模块与包](https://kun.zcclaw.cn/modules.md)。

| 需要确认的内容                      | 契约                                                                                                                                                                                                              |
| ---------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 业务错误有哪些字段，错误码如何登记            | [错误响应 Schema](https://github.com/CavaiLAB/kun/blob/main/contracts/v0/error-detail.schema.json)、[内置错误码目录](https://github.com/CavaiLAB/kun/blob/main/contracts/v0/error-codes.json)                               |
| 集成事件有哪些信封字段                  | [事件信封 Schema](https://github.com/CavaiLAB/kun/blob/main/contracts/v0/event-envelope.schema.json)                                                                                                                |
| 个人注册与登录渠道、结束会话、组织与成员的接口      | [身份服务 OpenAPI 目录](https://github.com/CavaiLAB/kun/tree/main/contracts/identity/v1)                                                                                                                              |
| 权限的数据范围、数据过滤和用户目录同步          | [数据范围](https://github.com/CavaiLAB/kun/tree/main/contracts/authz/v1)、[数据契约](https://github.com/CavaiLAB/kun/tree/main/contracts/data/v1)、[SCIM 契约](https://github.com/CavaiLAB/kun/tree/main/contracts/scim/v2) |
| 租户管理、租户注册与组件注册表各自提供的 HTTP 接口 | 在[组件源码目录](https://github.com/CavaiLAB/kun/tree/main/plugins)中查看对应组件的 `contracts/http-v1.openapi.json`                                                                                                           |
| 能力目录如何表示已安装组件的能力             | [能力目录 Schema](https://github.com/CavaiLAB/kun/blob/main/contracts/v0/capability-catalog.schema.json)                                                                                                            |

要看自己的应用实际提供哪些能力，宿主须已装配能力目录组件并映射 `MapKunCapabilities`。用已认证的调用方访问该宿主的 `GET /api/capabilities` 可查看当前范围内可见的能力，`GET /api/capabilities/openapi.json` 可取得相应的 OpenAPI 描述。两者的结果取决于已安装的组件及调用方权限。

在匠心中开发业务组件时，先参照[匠心组件模型](https://jiangxin.zcclaw.cn/05-plugin-model.html)核对组件的组成和装配方式，再按[匠心开发指南](https://jiangxin.zcclaw.cn/11-development.html)接入产品。
