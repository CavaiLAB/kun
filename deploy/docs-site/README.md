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

需要从本机重复 CI 发布时，使用已验收的主干检出，运行下列命令。脚本会写入远端产物分支。

```bash
pnpm --filter website build
deploy/docs-site/publish.sh main website/doc_build
```
