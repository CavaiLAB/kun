> For AI agents: the complete documentation index is available at https://kun.zcclaw.cn/llms.txt, the full documentation bundle is available at https://kun.zcclaw.cn/llms-full.txt.

# 在 IDE 中连接 Kun 文档 MCP Server

支持 MCP 标准输入输出（stdio）的客户端可以启动本地文档进程，供助手在写代码时按需查询。工具读取你下载的那份公开指南快照。

## 配置客户端

先按[文档 CLI 指南](https://kun.zcclaw.cn/cli.md)下载 `kun-docs.py` 并核对版本，再准备 Python 3.10 或更高版本及 [uv](https://docs.astral.sh/uv/)。在使用 `mcpServers` 格式的客户端中加入下面这项。把示例路径换成脚本在你电脑上的绝对路径，并确认客户端能找到 `uv` 命令。

```json
{
  "mcpServers": {
    "kun-docs": {
      "command": "uv",
      "args": ["run", "--script", "/path/to/kun-docs.py", "mcp"]
    }
  }
}
```

若客户端分别填写“命令”和“参数”，将 `uv` 填作命令，按示例顺序填写四个参数。第一次运行时 uv 需要联网准备脚本声明的 MCP 依赖。准备好依赖及所需 Python 后，可在 `run` 后加入 `--offline`，使用缓存启动。更新指南时重新下载脚本并重启这个 MCP 服务。

## 验证助手能读到正文

| 工具              | 用途                       |
| --------------- | ------------------------ |
| `list_guides`   | 查看当前版本收录的页面和路由           |
| `search_guides` | 搜索关键词，找到页面及其来源地址         |
| `read_guide`    | 按路由读取同一份快照中的 Markdown 正文 |

配置保存后，打开客户端的 MCP 工具列表，确认出现这三个工具。可以用下面的话验证一次检索和读取。

```text
请使用 Kun 文档工具搜索 NOT_FOUND，读取搜索结果中 /aspnet-core 的完整示例。
告诉我找不到批次时的 HTTP 状态、内容类型和业务错误码，并给出教程链接。
```

依据教程应得到 HTTP `404`、`application/problem+json` 和 `NOT_FOUND`。这三项工具都是只读文档查询。若要查看某个应用已装配的能力，请参考[宿主提供的能力目录](https://kun.zcclaw.cn/for-agents.md#%E6%8C%89%E6%8E%A5%E5%8F%A3%E6%9F%A5%E5%A5%91%E7%BA%A6)。
