namespace Kun.Identity;

/// <summary>会话刷新结果的条件写回。用于需要刷新成员访问令牌的宿主。</summary>
public interface ISessionRefreshRegistry : ISessionRegistry
{
    /// <summary>只有仍存在且匹配原身份和凭据的会话才可以更新。updated 为 null 时原子撤销，否则只替换令牌和到期时间并续期索引。</summary>
    Task<bool> TryFinishRefreshAsync(string sessionId, SessionData expected, SessionData? updated, TimeSpan ttl, CancellationToken cancellationToken = default);
}
