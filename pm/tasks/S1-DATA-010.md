---
id: S1-DATA-010
title: 迁移已部署数据库标识和加密配置
status: done
stage: S1
area: DATA
wave: 4
priority: P0
type: infra
owner: "cody"
estimate: 1d
depends: [S1-DEC-057]
refs:
  - docs/adr/ADR-026-kun-jiangxin-naming.md
updated: 2026-12-11
---

## 背景

已部署的 PostgreSQL 对象、授权、客户端和加密绑定需随命名升级接管。

## 验收

- [x] 旧数据库事务内改名并保留迁移历史、租户、系统修订和账号。
- [x] 升级验证现有运营账号、有效授权、旧密文可解和迁移可重跑。
- [x] 旧库快照与新库安装均通过宿主验收。

## 进度日志

- 2026-12-11 cody：创建任务
- 2026-12-11 cody：开始核对旧库、加密用途和已发布的迁移历史
- 2026-12-11 cody：旧库接管已通过 PostgreSQL 回归，包含外键保持、权限改名、密文重保护、缺密钥回滚和重跑。实网快照与登录仍待验收。
- 2026-12-11 cody：PR #241 覆盖已填充权限目录的外键接管、缺密钥回滚及重跑。已恢复 Spark 2 实网快照和 K3s 一致快照，保留人员、成员、OIDC 主键、上游及历史用量，旧密钥环可恢复 GPUWorks 绑定。两套环境各有真实登录及推理对账。
