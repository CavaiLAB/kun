# Kun 使用指南网站

站点服务于正在采用 Kun 的 .NET 开发者，从[第一次使用](https://kun.zcclaw.cn/getting-started)到接入 Web API、编写请求处理程序和运行时组件。公开文章的源文件在 [public-guide](public-guide/)。

## 编辑文章

编辑 `public-guide/*.md`，在 `_meta.json` 中登记页面，在 `_nav.json` 中维护顶部导航。文章围绕开发者要完成的任务，写明所用版本、命令、输入与可观察的输出。示例使用可公开获取的包、虚构的业务数据以及本机地址。

## 给编程助手提供同一份指南

[For Agents](https://kun.zcclaw.cn/for-agents) 集中提供设计约定、机器可读目录、文档 CLI 和本地 MCP 用法。面向助手的页面在 frontmatter 声明 `section: agents`，构建后单列在 `llms.txt` 中。下载的 `kun-docs.py` 包含同一次构建的公开 Markdown，`python3 kun-docs.py --version` 可查看对应的 Kun 版本。

## 发包后自动更新

PR 按入门页 frontmatter 中声明的版本验证四个教程。正式站构建时，CI 从 Kun 已公开的 GitHub Releases 选取最新正式版或 hotfix，在临时检出中更新安装命令、入门页版本和标有标题 `当前验证版本` 的 Release 链接，再用 nuget.org 的包运行文中示例。历史升级说明可保留固定版本。编辑会随发包更新的版本引用时，一起维护 `deploy/docs-site/guide_release.py` 中的文章清单。

真实发包和发布后示例全部通过时，发布流程会从当前主干重新构建同一个站点。演练和 beta 跳过刷新。源码中提交的版本也是文章适用的最低正式版，本地检查默认使用该版本。

## 本地运行

在仓库根目录使用 Node.js 24、项目指定的 pnpm 和 .NET 10 SDK。示例验收还会调用 bash、curl 和 jq。首次在仓库内安装前端依赖时，按[贡献指南](../CONTRIBUTING.md#前端依赖与包源)配置工作区锁文件需要的包源访问权限。

```bash
pnpm --filter website install --frozen-lockfile
pnpm --filter website dev
```

浏览开发服务器在终端打印的地址。修改完毕后，在仓库根运行以下检查。

```bash
python3 scripts/check_docs.py website/public-guide
python3 scripts/check_public_guide_examples.py
pnpm --filter website typecheck
pnpm --filter website test
pnpm --filter website build
uv run --script website/agent/check.py website/doc_build/kun-docs.py
```

示例检查在临时目录中按文章内容创建项目并运行。构建会校验 HTML、Markdown、搜索索引、站点地图和供工具读取的全文。最后一条命令需要 uv，它会用官方 MCP 客户端连接构建好的下载文件，并将工具读出的正文与站点逐页比对。Chromium 安装好后，运行 `pnpm --filter website e2e` 可验证读者看到的页面。

正式网址为 [kun.zcclaw.cn](https://kun.zcclaw.cn/)。主干 CI 将通过检查的静态文件发布到 K3s 所跟踪的分支。[部署说明](../deploy/docs-site/README.md)
