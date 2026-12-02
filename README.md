# Kun

Kun 是面向 .NET 10 的模块化应用框架。你可以在现有应用中采用一个包处理业务错误，也可以用请求处理程序组织业务逻辑，或把一组能力封装成由宿主管理生命周期的组件。

## 开始使用

第一次使用可以从一个控制台项目开始。安装 .NET 10 SDK，然后创建项目并从 nuget.org 添加 `Kun.Core`。

```bash
dotnet new console -n InspectionDemo --framework net10.0
cd InspectionDemo
dotnet add package Kun.Core --version 2026.12.2
```

打开[第一次使用 Kun](https://kun.zcclaw.cn/getting-started)，把示例复制到 `Program.cs`，运行 `dotnet run`。你将看到同一个质检函数如何返回合格率，以及调用者如何识别无效输入。

## 按任务阅读

| 要完成的任务 | 使用指南 |
| --- | --- |
| 在已有的 Web API 中统一返回业务错误 | [接入 ASP.NET Core](https://kun.zcclaw.cn/aspnet-core) |
| 将查询与端点分开，按请求调用处理程序 | [编写请求处理程序](https://kun.zcclaw.cn/requests) |
| 在宿主中注册、启动和停止组件 | [编写运行时组件](https://kun.zcclaw.cn/components) |
| 按能力选择包和包源 | [选择模块与包](https://kun.zcclaw.cn/modules) |
| 让 AI 编程助手查接口、读示例并核验结果 | [给 AI 编程助手](https://kun.zcclaw.cn/for-agents) |
| 排查包还原、Web 响应和组件启动问题 | [常见问题](https://kun.zcclaw.cn/troubleshooting) |

## 源码与版本

内核和平台组件的 .NET 实现在 [src](src/)，可运行项目在 [samples](samples/)。指南示例固定到公开发行版。查找某个版本的变更和发布附件，请查看 [Kun Releases](https://github.com/CavaiLAB/kun/releases)。

参与开发前请阅读[贡献指南](CONTRIBUTING.md)。发现安全问题请按[安全策略](SECURITY.md)私下报告，不要提公开的 Issue。本项目采用 [MIT 许可证](LICENSE)。
