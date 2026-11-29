namespace Kun.Identity.Abstractions;

/// <summary>宿主为身份服务提供的验证码投递端口，渠道为 email 或 sms。</summary>
public interface IIdentityCodeDelivery
{
    /// <summary>当前宿主是否已配置该渠道。</summary>
    bool IsAvailable(string channel);

    /// <summary>读取指定登录或注册场景的当前路由。未按场景配置的宿主沿用渠道开关。</summary>
    Task<bool> IsAvailableAsync(string channel, string purpose, CancellationToken ct) => Task.FromResult(IsAvailable(channel));

    /// <summary>按场景投递，已有宿主继续使用常规投递入口。</summary>
    Task SendAsync(string channel, string purpose, string destination, string code, CancellationToken ct) => SendAsync(channel, destination, code, ct);

    /// <summary>向规范化后的目的地投递短期验证码。服务商未接受投递时抛出异常。</summary>
    Task SendAsync(string channel, string destination, string code, CancellationToken ct);
}
