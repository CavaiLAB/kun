> For AI agents: the complete documentation index is available at https://kun.zcclaw.cn/llms.txt, the full documentation bundle is available at https://kun.zcclaw.cn/llms-full.txt.

# 接入已有 ASP.NET Core 项目

假设手上已经有一个 Web API，客户端通过批次编号查询质检结果。批次存在时，端点继续返回自己的业务对象。找不到批次时，通过 Kun 返回 HTTP 404 和机器可读的 `NOT_FOUND`。

## 安装和装配

如果已有 .NET 10 Web 项目，进入项目目录，直接执行下面的装包命令。如果想单独试跑，从空目录开始执行这三行。

```bash
dotnet new web -n InspectionApi --framework net10.0
cd InspectionApi
dotnet add package Kun.Errors.AspNetCore --version 2026.12.2
```

在宿主调用 `builder.Build()` 前加入 `builder.Services.AddKunErrors()`。把 `app.UseKunErrors()` 放在需要它覆盖的中间件和端点之前。如果宿主已经设置了异常处理或状态码页，核对它们的顺序，让预期的处理程序先接住错误。

下面是新项目可以直接运行的完整 `Program.cs`。接入已有应用时，保留项目现有的启动代码和路由，把这两处装配和需要的端点加进去。

```csharp
using Kun.Errors;
using Kun.Errors.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddKunErrors();

var app = builder.Build();
app.UseKunErrors();
app.MapGet("/batches/{id}", FindBatch);
app.Run();

static IResult FindBatch(string id)
{
    if (id == "B-17")
    {
        return Results.Ok(new { id, inspected = 50, accepted = 45 });
    }

    return KunResults.Error(new Error(PlatformErrors.NotFound));
}
```

## 检查成功和失败

在项目目录启动服务。该地址只供本机示例使用。

```bash
dotnet run --no-launch-profile -- --urls http://localhost:5078
```

另开一个终端，在项目目录用 curl 请求两个编号。第二条命令显示 HTTP 状态和内容类型，把完整响应保存到 `batch-error.json`。第三条用 jq 读取这次错误的类型、状态和错误码。

```bash
curl -i http://localhost:5078/batches/B-17
curl -sS -o batch-error.json -w '%{http_code} %{content_type}\n' http://localhost:5078/batches/B-99
jq '{type, status, code}' batch-error.json
```

第一个请求返回 `200` 和 `{"id":"B-17","inspected":50,"accepted":45}`。第二个请求返回 `404`，内容类型是 `application/problem+json`。jq 的输出如下。

```json
{
  "type": "https://kun.zcclaw.cn/problems/protocol/NOT_FOUND",
  "status": 404,
  "code": "NOT_FOUND"
}
```

完整响应保存在 `batch-error.json`。

| 字段         | 客户端怎么用                       |
| ---------- | ---------------------------- |
| `type`     | 标识问题类型的 URI。同一种错误的不同请求使用相同的值 |
| `status`   | 与 HTTP 状态码对应，本例为 `404`       |
| `code`     | 用于程序分支判断，本例为 `NOT_FOUND`     |
| `message`  | 向使用者展示的文案，可以随语言而变化           |
| `trace_id` | 报告问题时附上这个值，便于关联本次请求          |

在服务终端按 `Ctrl+C` 停止程序。查询需要访问数据库、调用其他服务或单独做单元测试时，可以把它移到一个处理程序，通过构造函数传入依赖。[编写请求处理程序](https://kun.zcclaw.cn/requests.md)
