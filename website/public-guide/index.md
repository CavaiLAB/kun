---
title: Kun 框架使用指南
description: 为 .NET 应用选用 Kun 包，运行第一个示例，并接入已有的 ASP.NET Core 项目。
updated: 2026-12-02
---

# Kun 框架使用指南

Kun 是一组面向 .NET 应用的库。以质检应用为例，计算批次合格率时可以用 `Kun.Core` 返回结果，开放查询接口时用 `Kun.Errors.AspNetCore` 统一错误响应。查询逻辑变多后，再用 `Kun.Mediator` 把它们拆成独立的处理程序。每一步都可以在自己的项目里单独采用。

**第一次使用 Kun，可以从一个控制台项目开始。** 准备 .NET 10 SDK，用一组有效数据和一组无效数据调用同一个函数，确认两种返回值都处理正确。[运行第一个示例](/getting-started)

## 按手头的任务阅读

| 我想做什么 | 从哪里开始 |
| --- | --- |
| 给已有 Web API 加上统一的错误响应 | [接入 ASP.NET Core](/aspnet-core) |
| 让查询逻辑独立于 HTTP 端点，便于测试 | [编写请求处理程序](/requests) |
| 将一项可装卸的能力交给宿主管理 | [编写运行时组件](/components) |
| 选择身份、权限、数据或事件相关的包 | [选择模块与包](/modules) |
| 让 AI 编程助手查契约、找示例并验证结果 | [给 AI 编程助手](/for-agents) |
| 排查装包失败、错误响应或组件启动问题 | [排查常见问题](/troubleshooting) |

文中的可运行示例使用 [Kun 2026.12.2](https://github.com/CavaiLAB/kun/releases/tag/v2026.12.2 "当前验证版本")，从 nuget.org 安装，示例数据都在进程内。其他版本的包清单和依赖关系见相应的发布记录。[Kun 发布记录](https://github.com/CavaiLAB/kun/releases)
