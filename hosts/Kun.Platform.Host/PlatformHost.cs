using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kun.Audit;
using Kun.Authorization.AspNetCore;
using Kun.Capabilities.AspNetCore;
using Kun.Configuration;
using Kun.Core.MultiTenancy;
using Kun.Data;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Kun.ModelGateway;
using Kun.MultiTenancy;
using Kun.MultiTenancy.Middleware;
using Kun.Plugin.Sdk.AspNetCore;
using Kun.Runtime;
using Kun.Tenancy.AspNetCore;

namespace Kun.Platform.Host;

/// <summary>
/// platform profile 的生产宿主（S1-DEP-009）。装配拆成可组合的几步，<c>Program.cs</c> 只是按顺序调用：
/// <see cref="CreateBuilder"/>（配置源）→ <see cref="AddKunPlatform"/>（扩展登记 + profile 合成 + DI）→ <see cref="UseKunPlatform"/>（中间件）→
/// <see cref="MapKunPlatform"/>（健康、平台表面、运营接口与扩展端点）。S1-DEP-011 在同一宿主上并入身份分支时复用这些步骤，经扩展登记与 <c>configure</c> 插入自己的部分。
/// </summary>
public static class PlatformHost
{
    /// <summary>
    /// 宿主入口：<c>--migrate-only</c> 只执行迁移后退出，<c>--bootstrap-operator</c> 只引导首个平台运营账号后退出，<c>--install-system-revisions</c> 只安装并激活系统组件修订后退出，
    /// 否则装配、监听直到停机。装配、迁移或启动失败时把异常写到标准错误并返回 1，不让异常逃出 Main：
    /// 容器里宿主是 PID 1，未处理异常走 abort，内核对 PID 1 忽略这个信号，进程不退出、占满一个 CPU（镜像实测）；返回退出码，编排器才看得到失败并按策略重启。
    /// </summary>
    public static async Task<int> RunAsync(string[] args, Action<PlatformHostComposition>? extend = null, Action<WebApplicationBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        try
        {
            await using var app = Build(args, extend, configure);
            if (KunDataMigrationExtensions.IsMigrateOnly(args))
            {
                // K8s 迁移 Job 先行：配置了管理员连接时先做离线 DDL 与平台登录授权，再在 advisory lock 下执行包内迁移，最后授权给应用登录；不启动宿主，在线副本启动时只校验。
                await PlatformMigrations.RunAsync(app).ConfigureAwait(false);
                return 0;
            }
            if (PlatformOperatorBootstrap.IsRequested(args))
            {
                // 首个平台运营账号的一次性引导 Job（R150 ③）：挂载插件树、建平台身份并授平台超管，不监听 HTTP。
                await PlatformOperatorBootstrap.RunAsync(app).ConfigureAwait(false);
                return 0;
            }
            if (PlatformSystemRevisions.IsRequested(args))
            {
                // 系统组件修订的安装 Job（R151 ①）：每次部署在迁移之后运行，按签名清单幂等地安装并激活与镜像一致的预装组件修订，不监听 HTTP。
                await PlatformSystemRevisions.RunAsync(app).ConfigureAwait(false);
                return 0;
            }
            // 先停止 HTTP，再逆序释放插件树（运行时是托管服务，随宿主停止释放）；DI 容器最后释放。
            await app.RunAsync().ConfigureAwait(false);
            return 0;
        }
        catch (Exception error)
        {
            await System.Console.Error.WriteLineAsync("平台宿主未能启动或运行失败，退出码 1：" + Environment.NewLine + error).ConfigureAwait(false);
            return 1;
        }
    }

    /// <summary>按 Program 的顺序装配出完整宿主（未启动）。</summary>
    public static WebApplication Build(string[] args, Action<PlatformHostComposition>? extend = null, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = CreateBuilder(args);
        configure?.Invoke(builder);
        var composition = builder.AddKunPlatform(args, extend);
        var app = builder.Build();
        try
        {
            app.UseKunPlatform();
            app.MapKunPlatform(composition);
            return app;
        }
        catch
        {
            // 中间件或端点装配失败（如运营端点组与声明的运营前缀不一致）：先释放已建好的宿主再抛出。
            ((IDisposable)app).Dispose();
            throw;
        }
    }

    // 不带值的 Job 开关：迁移、首个平台运营账号的引导、系统组件修订的安装。
    private static readonly string[] JobSwitches = ["--migrate-only", PlatformOperatorBootstrap.Argument, PlatformSystemRevisions.Argument];

    /// <summary>
    /// 配置源与网关宿主相同：<c>appsettings.json</c>（及环境名文件）→ <c>QIAN_</c> 前缀环境变量 → 命令行；内容根是程序目录。
    /// Job 开关（<c>--migrate-only</c>、<c>--bootstrap-operator</c>、<c>--install-system-revisions</c>）不带值，交给命令行配置之前先去掉——否则它们会把紧跟的参数（如 <c>--environment=…</c>）吞成自己的值。
    /// </summary>
    public static WebApplicationBuilder CreateBuilder(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var settings = args.Where(arg => !JobSwitches.Contains(arg, StringComparer.Ordinal)).ToArray();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = settings, ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.Sources.Clear();
        builder.Configuration.SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddJsonFile("appsettings." + builder.Environment.EnvironmentName + ".json", optional: true, reloadOnChange: false)
            .AddEnvironmentVariables("QIAN_").AddCommandLine(settings);
        return builder;
    }

    /// <summary>读设置、收扩展登记、合成 platform profile 并登记宿主 DI 与插件树运行时；profile 不合格或有条目没有 Provider 即抛错。</summary>
    public static PlatformHostComposition AddKunPlatform(this WebApplicationBuilder builder, string[] args, Action<PlatformHostComposition>? extend = null)
    {
        ArgumentNullException.ThrowIfNull(builder); ArgumentNullException.ThrowIfNull(args);
        var composition = new PlatformHostComposition(builder, PlatformHostSettings.Read(builder.Configuration, args));
        composition.AddOperations("/api/model-gateway", (routes, runtime) =>
        {
            if (runtime.Profile.Entries.Any(e => e.Id == "model-gateway")) routes.MapModelOperations(() => runtime.Global("model-gateway"));
        }).MapEndpoints((routes, runtime) =>
        {
            if (runtime.Profile.Entries.Any(e => e.Id == "model-gateway")) routes.MapAvailableModels(() => runtime.Global("model-gateway"));
        });
        extend?.Invoke(composition);
        composition.Compose();
        return composition;
    }

    /// <summary>
    /// 中间件：路由 → ErrorDetail → 网关 S2S 认证（按匹配到的端点选受众）→ 按令牌 <c>tenant_id</c> 进入租户 scope（平台身份不进任何租户）→ 授权 → 插件端点可见性 →
    /// 授权 PEP（生产模式，处理器内判定的端点也比对身份修订下限）。
    /// </summary>
    public static WebApplication UseKunPlatform(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        // 路由必须先于认证：受众按路由实际匹配到的端点选（GatewayS2s.Select），不按路径写法。WebApplication 缺省也把路由放在最前，这里显式写出这个依赖。
        app.UseRouting(); app.UseKunErrors(); app.UseAuthentication();
        app.UseKunMultiTenancy(TenantRequestMode.PlatformPrincipalAllowed);
        app.UseAuthorization(); app.UseKunPluginEndpoints(); app.UseKunAuthorization();
        return app;
    }

    /// <summary>
    /// 健康端点（匿名）、平台表面（受众 <c>qian-platform</c>）、扩展端点（平台受众），以及运营端点组（受众 <c>qian-operations</c>）：租户运营接口与经
    /// <see cref="PlatformHostComposition.AddOperations"/> 挂上的端点。映射完核对运营端点组与声明的运营前缀一致，不一致即抛错。
    /// </summary>
    public static WebApplication MapKunPlatform(this WebApplication app, PlatformHostComposition composition)
    {
        ArgumentNullException.ThrowIfNull(app); ArgumentNullException.ThrowIfNull(composition);
        var runtime = app.Services.GetRequiredService<PlatformRuntime>();
        // K8s 探针：存活只看进程；就绪要求插件树全部条目 Ready 且 Registry 已启动。两者都不回显任何组件细节。
        app.MapGet("/healthz", () => Results.Text("ok")).AllowAnonymous().ExcludeFromDescription();
        app.MapGet("/readyz", () => runtime.IsReady ? Results.Text("ready") : Results.Text("starting", statusCode: StatusCodes.Status503ServiceUnavailable))
            .AllowAnonymous().ExcludeFromDescription();
        app.MapKunCapabilities(http => Scoped(http, "capabilities"));
        app.MapKunPlatformConsole(http => Console(http, runtime));
        app.MapKunAuthz(http => Scoped(http, "authz"));
        foreach (var map in composition.Endpoints) map(app, runtime);
        // 运营端点组：不加路由前缀，只给组里每个端点加运营受众元数据，认证按匹配到的端点选方案（GatewayS2s.Select）。
        var operations = app.MapGroup("").WithMetadata(OperationsAudience.Instance);
        operations.MapKunTenancy(_ => runtime.Global("tenancy"));
        foreach (var map in composition.OperationEndpoints) map(operations, runtime);
        GatewayS2s.CheckOperations(app, composition.OperationPrefixes);
        return app;
    }

    // 全局 Provider 上下文按请求租户收窄；没有租户（平台身份）即未认证，组件不在即 404。
    internal static IPluginContext Scoped(HttpContext http, string id)
    {
        var tenant = http.RequestServices.GetRequiredService<ITenantContext>().TenantId?.ToString("D");
        if (!Guid.TryParseExact(tenant, "D", out var parsed) || parsed == Guid.Empty) throw new ErrorException(new Error(PlatformErrors.Unauthenticated));
        return http.RequestServices.GetRequiredService<PlatformRuntime>().Global(id).Scoped(new ScopeKey("tenant", tenant!));
    }

    // 平台控制台目录用 Capabilities 的全局上下文，只给不带租户的请求（平台身份）；租户成员的请求按不存在拒绝。
    // 这是纵深防御，与目录服务自己的主体检查重叠（验收复核 M4 判为等价突变）：NavigationService.GetConsoleAsync 一开始就对带租户、非用户或带委托的主体按不存在拒绝，
    // 去掉这里结果不变（同为 404 NOT_FOUND）；外部契约由 PlatformHostTests 第一例「租户主体访问平台控制台目录 404」钉住。
    private static IPluginContext Console(HttpContext http, PlatformRuntime runtime)
    {
        if (http.RequestServices.GetRequiredService<ITenantContext>().TenantId is not null) throw new ErrorException(new Error(PlatformErrors.NotFound));
        return runtime.Global("capabilities");
    }
}

/// <summary>秘密访问的审计接收端：每次解析（含拒绝）写平台审计链，写失败不返回密钥（与网关宿主同一做法）。</summary>
internal sealed class PlatformSecretAudit(Func<IPluginContext> source) : ISecretAccessObserver
{
    public async ValueTask RecordAsync(SecretAccessEvent access, CancellationToken cancellationToken = default)
    {
        var context = source();
        if (access.TenantId is not null) throw new InvalidOperationException("平台宿主的秘密只允许平台域。");
        using var payload = JsonDocument.Parse(new JsonObject { ["reference"] = access.Reference, ["allowed"] = access.Allowed }.ToJsonString());
        var inputHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(access.Reference)));
        var trace = Activity.Current?.TraceId.ToHexString() ?? ActivityTraceId.CreateRandom().ToHexString();
        await context.Audit().AppendPlatformAsync(context, new AuditRecord(Guid.CreateVersion7(), null, "service", access.Caller, null,
            "qian.config:secret:resolve", "1.0.0", inputHash, "api", null, access.Outcome, trace, DateTimeOffset.UtcNow, payload.RootElement), cancellationToken).ConfigureAwait(false);
    }
}
