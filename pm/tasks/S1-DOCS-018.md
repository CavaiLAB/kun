---
id: S1-DOCS-018
title: 安全问题的私下报告入口：仓库根加 SECURITY.md，README 与贡献指南指过去
status: review
stage: S1
area: DOCS
wave: 3
priority: P1
type: doc
owner: "claude"
estimate: 0.5d
depends: []
refs:
  - SECURITY.md
  - README.md
  - CONTRIBUTING.md
updated: 2026-12-02
---

## 背景

仓库已在 GitHub 上开启私下报告漏洞，仓库里却没有写安全问题该怎么报告：README 与贡献指南只讲了怎么提 Issue。在仓库根补一份 `SECURITY.md`，写清私下报告的入口、报告里写什么、我们怎么回应、哪些版本在范围内，以及匠心工业智能体平台的问题去哪里报。只加文档，不改代码。

## 验收

- [x] 仓库根有 `SECURITY.md`：私下报告的入口（仓库页 Security → Report a vulnerability 及其地址）；请不要在公开的 Issue、PR 里写细节；报告里写什么；我们怎么回应，只写做得到的（收到后确认、修好以前不公开细节），不承诺天数。
- [x] 范围内的版本照实际的发布情况写：最近一个正式版本与主干。
- [x] 匠心工业智能体平台的问题指到它自己仓库的私下报告入口。
- [x] README 与贡献指南各加一句指到 `SECURITY.md`；核对本仓库文档里有没有写着安全问题怎么报告「没有写明」的地方，有就照实改。
- [x] `python3 scripts/check_docs.py` 通过，`SECURITY.md` 与 `CONTRIBUTING.md` 不在缺省范围里，另外点名查一遍。

## 进度日志

- 2026-12-02 claude：创建任务
- 2026-12-02 claude：开始
- 2026-12-02 claude：完成，等复核：仓库根加 SECURITY.md（GitHub 私下报告漏洞的入口与地址、报告里写什么、收到后确认与修好以前不公开细节、不承诺期限；范围内是主干与最近一个正式版本连同它的修复版；匠心工业智能体平台的问题指到它自己仓库的私下报告入口），README「源码与版本」与贡献指南「报告问题」各加一句指过去，更新日志记一条。本仓库文档里没有写着安全问题怎么报告「没有写明」的地方，不用改。check_docs（缺省范围，另点名 SECURITY.md、CONTRIBUTING.md、README.md、CHANGELOG.md）与 pm validate 通过。
