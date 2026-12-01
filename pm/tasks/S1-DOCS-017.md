---
id: S1-DOCS-017
title: 重写 Kun 公开使用指南并收紧发布范围
status: done
stage: S1
area: DOCS
wave: 3
priority: P1
type: doc
owner: "cody"
estimate: 1d
depends: []
refs: []
updated: 2026-12-02
---

## 背景

面向外部 .NET 开发者重新组织公开网站，使用可复现的示例说明框架用法，移出历史平台设计与部署信息。

## 验收

- [x] 从公开包运行使用指南中的示例。
- [x] 公开页面、搜索和机器索引只收录新的使用指南。
- [x] 验证生产发布机制会替换旧站点并保留有效入门书签。

## 进度日志

- 2026-12-02 cody：创建任务
- 2026-12-02 cody：核对发布包并重写公开站点
- 2026-12-02 cody：四篇教程在隔离项目中从 nuget.org 安装并运行，覆盖控制台和 HTTP 200/404。复核人 integrations 比对七篇 HTML、Markdown、搜索、知识库哈希和站点地图，检查外站入口，并在种入旧页与预览的本地裸仓验证正式发布会完整替换。Chromium 验证入门书签跳转及已下线页面 404。
