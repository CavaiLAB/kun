using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kun.Identity.Server;

// 只处理已匹配的成员代发端点。保留宿主对提供者、类别及级别的筛选，也保留故障告警。
internal sealed class ConnectionBrokerLogFilter
{
    internal static readonly ConnectionBrokerLogFilter Metadata = new();

    internal static void Add(IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddOptions<LoggerFilterOptions>().PostConfigure<IHttpContextAccessor>((options, accessor) =>
        {
            options.Rules.Insert(0, new LoggerFilterRule(null, null, options.MinLevel, null));
            for (var index = 0; index < options.Rules.Count; index++)
            {
                var rule = options.Rules[index];
                options.Rules[index] = new LoggerFilterRule(rule.ProviderName, rule.CategoryName, rule.LogLevel, (provider, category, level) =>
                    (level != LogLevel.Information || accessor.HttpContext?.GetEndpoint()?.Metadata.GetMetadata<ConnectionBrokerLogFilter>() is null)
                    && (rule.Filter?.Invoke(provider, category, level) ?? true));
            }
        });
    }
}
