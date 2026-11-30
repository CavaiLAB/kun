using Kun.Capabilities;
using Kun.Capabilities.AspNetCore;
using Kun.Core.MultiTenancy;
using Kun.Errors;
using Kun.Runtime;

namespace Kun.Platform.Host;

internal sealed class CapabilitiesHostModule : IPlatformHostModule
{
    public PlatformComponent Component { get; } = new("qian.capabilities", "Kun.Capabilities.CapabilitiesComponent, Kun.Capabilities", _ => new CapabilitiesComponent(), services =>
    {
        services.AddAppData<CapabilitiesDbContext>(CapabilitiesDbContext.Schema);
        services.Services.AddKunCapabilities();
    });

    public void Configure(PlatformHostComposition composition)
    {
        composition.MapEndpoints((routes, runtime) =>
        {
            routes.MapKunCapabilities(http => PlatformHost.Scoped(http, "capabilities"));
            routes.MapKunPlatformConsole(http => Console(http, runtime));
        });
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
