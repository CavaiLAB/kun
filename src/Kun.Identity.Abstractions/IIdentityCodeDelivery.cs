namespace Kun.Identity.Abstractions;

/// <summary>宿主为身份服务提供的验证码投递端口，渠道为 email 或 sms。</summary>
public interface IIdentityCodeDelivery
{
    /// <summary>当前宿主是否已配置该渠道。</summary>
    bool IsAvailable(string channel);

    /// <summary>向规范化后的目的地投递短期验证码。服务商未接受投递时抛出异常。</summary>
    Task SendAsync(string channel, string destination, string code, CancellationToken ct);
}
