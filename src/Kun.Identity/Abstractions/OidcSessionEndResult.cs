namespace Kun.Identity;

/// <summary>
/// 带密钥的客户端请发行方结束一个会话（<see cref="Implementations.KunOidcClient.EndSessionAsync"/>）得到的答复。
/// 发行方不可达、凭据被拒这类故障不在这里，按异常抛出：会话有没有结束不知道，由调用方决定怎么办。
/// </summary>
public enum OidcSessionEndResult
{
    /// <summary>发行方已经结束这个会话；此前已经结束的也是这个答复。</summary>
    Ended = 0,

    /// <summary>发行方答复：这个客户端名下没有这个会话。发行方那里没有可结束的东西。</summary>
    NotFound = 1,

    /// <summary>走不了这条路，没有发出请求：发行方的发现文档没有公布这个端点，或者本客户端没有密钥（公开客户端）。</summary>
    NotSupported = 2
}
