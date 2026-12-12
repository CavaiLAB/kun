> For AI agents: the complete documentation index is available at https://kun.zcclaw.cn/llms.txt, the full documentation bundle is available at https://kun.zcclaw.cn/llms-full.txt.

# 第一次使用 Kun

给质检批次计算合格率时，`45 / 50` 是有效输入，`51 / 50` 则应由调用者处理。这里用 `Result<decimal>` 同时表达这两种结果。你只需要 .NET 10 SDK 和 nuget.org 的网络访问权限。

## 创建控制台项目

运行 `dotnet --list-sdks`，确认输出中有 `10.0` 开头的 SDK。然后在一个空的工作目录中创建项目并安装依赖。

```bash
dotnet new console -n InspectionDemo --framework net10.0
cd InspectionDemo
dotnet add package Kun.Core --version 2026.12.2
```

`Kun.Core` 会一并还原 `Kun.Errors`。前者提供结果类型，后者提供能在不同调用层之间传递的错误。

## 返回一次计算的结果

将项目里的 `Program.cs` 替换为以下代码。

```csharp
using Kun.Core.Results;
using Kun.Errors;

PrintRate(CalculateRate(accepted: 45, inspected: 50));
PrintRate(CalculateRate(accepted: 51, inspected: 50));

static Result<decimal> CalculateRate(int accepted, int inspected)
{
    if (inspected <= 0 || accepted < 0 || accepted > inspected)
    {
        return Result<decimal>.Fail(new Error(PlatformErrors.BusinessRuleViolated));
    }

    return Result<decimal>.Ok(accepted * 100m / inspected);
}

static void PrintRate(Result<decimal> result)
{
    if (result.IsSuccess)
    {
        Console.WriteLine($"合格率 {result.Value:0.##}%");
    }
    else
    {
        Console.WriteLine($"无法计算 {result.Error.Code.Code}");
    }
}
```

## 验证输出

```bash
dotnet run
```

```text
合格率 90%
无法计算 BUSINESS_RULE_VIOLATED
```

`Result<T>.Ok(value)` 保存计算值，`Result<T>.Fail(error)` 保存失败原因。先判断 `IsSuccess`，再读取对应分支的 `Value` 或 `Error`。你可以把第二次调用改成 `CalculateRate(0, 50)` 并再次运行，此时输出应为 `合格率 0%`。这样就能区分合格率为零和输入无效。

如果调用者是一个 HTTP 客户端，下一步可以让 ASP.NET Core 把失败原因写成带状态码的 JSON 响应。[接入 ASP.NET Core](https://kun.zcclaw.cn/aspnet-core.md)
