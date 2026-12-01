# 在 K3s 发布 Kun 使用指南

读者通过 [Kun 使用指南](https://kun.zcclaw.cn/) 访问正式站。网站源码与本地构建方式见 [website/README.md](../../website/README.md)。

## 发布过程

主干的站点工作流运行示例、构建页面并完成浏览器检查。通过后，CI 将本次产物写入 `docs-site` 分支。K3s 内的 git-sync 每 60 秒检查该分支，nginx 从同步目录提供静态文件。Cloudflare Tunnel 将正式域名的请求转发到站点服务。

正式发布完整替换分支内容，旧页面、索引和预览随之清除。发布脚本使用 Git 租约处理并发更新。PR 的构建产物供验收，正式域名只跟踪主干发布。

## 核对上线版本

```bash
curl -fsS https://kun.zcclaw.cn/build-info.json
curl -fsS https://kun.zcclaw.cn/kb-index.json
```

`build-info.json` 的 `commit` 应对应已通过站点构建的主干提交。检查 [第一次使用 Kun](https://kun.zcclaw.cn/getting-started) 的正文，再确认已撤下文章的地址返回 HTTP 404。

## 运维入口

`kustomization.yaml` 组合了 Deployment、Service、Ingress、nginx 配置和网络策略。可以用 `kubectl kustomize deploy/docs-site` 在本地检查清单。实际集群由已有的部署配置同步。

需要重试文档更新时，在仓库根运行以下命令。工作流会按当前主干和最新正式包重新验收，成功后更新 K3s 跟踪的分支。

```bash
gh workflow run kun-docs-site.yml --ref main
```

正式发布作业共用一个并发组。推送前再次核对主干提交、正式 Release 和在服知识库版本。如果构建期间主干或版本已变化，工作流重新构建。如果最新公开版本低于在服版本，工作流报错并保留现网。站点构建失败时可以单独重试。
