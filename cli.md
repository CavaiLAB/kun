> For AI agents: the complete documentation index is available at https://kun.zcclaw.cn/llms.txt, the full documentation bundle is available at https://kun.zcclaw.cn/llms-full.txt.

# 用命令行离线查 Kun 文档

文档 CLI 是一个自带指南内容的 Python 文件。可以先在有网络的机器下载，再复制到开发环境中离线查询。准备 Python 3.10 或更高版本。

## 下载并核对版本

<a href="./kun-docs.py" download="kun-docs.py">下载 kun-docs.py</a>，或在准备保存工具的目录运行以下命令。

```bash
curl -fL https://kun.zcclaw.cn/kun-docs.py -o kun-docs.py
python3 kun-docs.py --version
```

输出是这份快照对应的 Kun 版本。需要跟随新版教程时，重新下载文件，再对照项目所引用的包版本。

## 查找一个 HTTP 错误示例

```bash
python3 kun-docs.py list
python3 kun-docs.py search NOT_FOUND
python3 kun-docs.py read /aspnet-core
```

前两条命令输出 JSON。`version` 表示文档快照的版本，`pages` 中每条结果都给出 `route`、`title`、`description`、`url`。在搜索结果中找到路由 `/aspnet-core`，将它传给 `read`，便会得到整篇 Markdown，其中包括批次查询的示例和预期的 `404` 响应。需要其他主题时，同样从 `list` 或 `search` 的结果取路由。

让 IDE 里的助手直接调用这些操作，见[配置本地 MCP Server](https://kun.zcclaw.cn/mcp.md)。
