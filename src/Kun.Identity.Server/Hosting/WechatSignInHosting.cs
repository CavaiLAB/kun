using Kun.Errors;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Kun.Identity.Server;

// 只依赖微信官方 API 的固定主机；带 appsecret / access_token 的查询串不进入 HttpClient 的日志。
internal static class WechatSignInHosting
{
    internal const string Client = "Kun.Identity.Wechat";

    internal static void Add(IServiceCollection services)
    {
        services.AddHttpClient(Client, client =>
        {
            client.BaseAddress = new Uri("https://api.weixin.qq.com/");
            client.Timeout = TimeSpan.FromSeconds(8);
            client.MaxResponseContentBufferSize = 1024 * 1024;
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddSingleton(sp =>
        {
            var section = sp.GetService<IConfiguration>()?.GetSection("Identity:Channels:Wechat");
            return new WechatChannelOptions(section?.GetValue<bool>("Enabled") == true, section?["AppId"], section?["AppSecretFile"], section?["EnvironmentVersion"] ?? "release");
        });
        services.AddSingleton<WechatPlatformClient>();
        // 未启用扫码的宿主可以不登记 Redis；只有通过能力检查的请求才创建共享状态存储。
        services.AddSingleton(sp => new WechatScanStore(sp.GetRequiredService<IConnectionMultiplexer>(),
            sp.GetRequiredService<WechatChannelOptions>(), sp.GetRequiredService<IdentityServerOptions>()));
    }

    internal static bool Enabled(IServiceProvider services) => services.GetService<WechatChannelOptions>()?.Enabled == true;

    internal static bool Available(IServiceProvider services)
    {
        if (services.GetService<WechatChannelOptions>()?.IsConfigured != true) return false;
        try { return services.GetService<IConnectionMultiplexer>()?.IsConnected == true; }
        catch (RedisException) { return false; }
    }
}

/// <summary>当前生效的微信小程序运行凭据（来自管理后台配置或部署只读配置）。</summary>
internal sealed record ActiveWechatConfig(
    string AppId,
    Func<CancellationToken, Task<string>> SecretAsync,
    string EnvironmentVersion,
    bool QuickLoginEnabled)
{
    public override string ToString() => nameof(ActiveWechatConfig);
}

internal sealed record WechatChannelOptions(bool Enabled, string? AppId, string? AppSecretFile, string EnvironmentVersion)
{
    internal bool IsConfigured => Enabled && !string.IsNullOrWhiteSpace(AppId) && AppId.Length <= 64
        && AppId.All(char.IsAsciiLetterOrDigit) && EnvironmentVersion is "release" or "trial" or "develop"
        && !string.IsNullOrWhiteSpace(AppSecretFile) && Path.IsPathFullyQualified(AppSecretFile) && File.Exists(AppSecretFile);

    internal async Task<string> SecretAsync(CancellationToken ct)
    {
        if (!IsConfigured) throw new ErrorException(new Error(PlatformErrors.Unavailable));
        var secret = (await File.ReadAllTextAsync(AppSecretFile!, ct).ConfigureAwait(false)).Trim();
        return secret.Length is > 0 and <= 512 ? secret : throw new ErrorException(new Error(PlatformErrors.Unavailable));
    }
}
