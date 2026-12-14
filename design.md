> For AI agents: the complete documentation index is available at https://kun.zcclaw.cn/llms.txt, the full documentation bundle is available at https://kun.zcclaw.cn/llms-full.txt.

# Kun 指南的设计约定

这份 `design.md` 供需要生成 Kun 示例或延伸文档站界面的助手使用。若任务是设计匠心的工作区、表单或管理界面，请使用[匠心产品设计规范](https://jiangxin.zcclaw.cn/16-design.html)。

## 编写框架示例

- 先写出读者想完成的操作和预期结果。比如查到批次 `B-17` 时展示质检结果，查不到时验证 HTTP 状态和错误码。用[可运行的 Web API 示例](https://kun.zcclaw.cn/aspnet-core.md)核对实际响应。
- 按代码所在层选包。业务逻辑用 `Result<T>` 表达业务成败，HTTP 宿主用 `Kun.Errors.AspNetCore` 写出错误，把查询组织在[请求处理程序](https://kun.zcclaw.cn/requests.md)中。只引入例子用到的包。
- 安装命令、源代码、执行命令和观察到的输出分开写。使用虚构的业务数据和本机示例地址。标明示例使用的包版本，让读者能够复现。

## 为指南设计界面

正文和代码是页面的主要内容。顶部导航选择阅读入口，侧栏查找主题，页内标题说明当前步骤。复用站点已有 CSS 变量可以让同一个组件跟随明暗主题切换。

| 变量                  | 浅色主题      | 深色主题      | 指南中的用途           |
| ------------------- | --------- | --------- | ---------------- |
| `--rp-c-brand`      | `#1b6758` | `#80d7b2` | 品牌色及键盘焦点轮廓       |
| `--rp-c-brand-tint` | `#e8f3ee` | `#19382f` | 需要浅强调的表面         |
| `--rp-c-bg-soft`    | `#f3f6f4` | `#1e2522` | 柔和背景，例如工具按钮的悬停状态 |

正文使用系统无衬线字体，中文依次回退到 PingFang SC、Microsoft YaHei。代码使用系统等宽字体，随后回退到 SFMono-Regular、Consolas。正文行高为 `1.82`，一级标题行高为 `1.22`。用代码块承载多行命令，包名、路由和短标识符在正文里使用行内代码。

仅有图标的按钮需要可读名称。比如主题切换按钮的可访问名称是“切换主题”，其点击区域为 36 × 36 像素。使用键盘聚焦时，按钮显示 2 像素宽、向外偏移 2 像素的品牌色轮廓。生成界面后，用 Tab 定位按钮，用 Enter 或空格切换，并分别检查两种主题下的可读性。
