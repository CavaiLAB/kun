> For AI agents: the complete documentation index is available at https://kun.zcclaw.cn/llms.txt, the full documentation bundle is available at https://kun.zcclaw.cn/llms-full.txt.

# 通过 LLMs.txt 读取 Kun 指南

查一个 API 时，先读 <a href="./llms.txt">llms.txt</a>，按标题和摘要选择一篇，再读取它列出的 Markdown 地址。要把全套指南导入知识库时，可以直接取 <a href="./llms-full.txt">llms-full.txt</a>；其中每篇正文前的 `url` 是其来源地址。

## 按版本和内容更新缓存

<a href="./kb-index.json">kb-index.json</a> 的 `kunVersion` 对应教程所验证的 Kun 发行版。一次发行之后，文章仍可能修订。按 `pages[].route` 找到同一篇文章，再比较 `sha256`，即可决定是否需要重新下载。散列计算的对象是 `md` 地址返回的原始字节。

将以下脚本保存为 `fetch-guide.py`。它在读取 Web API 教程后核对散列，只打印通过验证的版本、文章路由和 SHA-256。

```python
import hashlib
import json
import sys
from urllib.parse import urljoin
from urllib.request import Request, urlopen

def fetch(url):
    request = Request(url, headers={"User-Agent": "KunGuideReader/1.0"})
    with urlopen(request, timeout=15) as response:
        return response.read()

index_url = sys.argv[1]
index = json.loads(fetch(index_url))
page = next(item for item in index["pages"] if item["route"] == "/aspnet-core")
markdown = fetch(urljoin(index_url, page["md"]))
digest = hashlib.sha256(markdown).hexdigest()
if digest != page["sha256"]:
    raise SystemExit("文章在抓取期间已更新，请重新读取索引后重试")
print(index["kunVersion"], page["route"], digest)
```

```bash
python3 fetch-guide.py https://kun.zcclaw.cn/kb-index.json
```

缓存正文时，同时保存来源地址、版本和散列。下次读取索引时，只需取回新增页面与散列有变化的页面，并移除索引中已经消失的路由。需要在离线开发机上按关键词检索时，可以直接使用[文档 CLI](https://kun.zcclaw.cn/cli.md)。
