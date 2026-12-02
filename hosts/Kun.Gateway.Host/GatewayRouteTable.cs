using System.Globalization;

namespace Kun.Gateway.Host;

// 从宿主配置读路由表（Gateway:Routes）。本文件也编进网关集成测试，测试照交付的 appsettings.json 起网关、核对缺省路由表的行为。
// 这里只把配置串转成类型，转不了的启动前拒绝；取值合不合法由 GatewayHosting.ReadConfiguration 统一核对。
// 类型写全名：集成测试项目没有 Web SDK 的隐式命名空间。
internal static class GatewayRouteTable
{
    internal static GatewayRoute[] Read(Microsoft.Extensions.Configuration.IConfiguration routes) =>
        routes.GetChildren().Select(item => new GatewayRoute(item["Id"] ?? "", item["Path"] ?? "", item["Cluster"] ?? "")
        {
            RateLimiterPolicy = item["RateLimiterPolicy"] ?? "",
            Credential = item["Credential"],
            Streaming = item["Streaming"] is { } streaming && (bool.TryParse(streaming, out var flag) ? flag : throw Invalid(item, "Streaming", "true 或 false")),
            ActivityTimeoutSeconds = item["ActivityTimeoutSeconds"] is not { } seconds ? null
                : int.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : throw Invalid(item, "ActivityTimeoutSeconds", "1 到 3600 的整数")
        }).ToArray();

    private static InvalidOperationException Invalid(Microsoft.Extensions.Configuration.IConfigurationSection item, string key, string expected) =>
        new(item.Path + ":" + key + " 必须是 " + expected + "。");
}
