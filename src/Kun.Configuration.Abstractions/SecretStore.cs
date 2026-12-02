namespace Kun.Configuration;

/// <summary>
/// 可写密钥库的写入端口：受信任代码按 <c>secretRef://</c> 引用写入、轮换、删除密钥。只回规范引用与版本，不回值；
/// 值只经 <see cref="ISecretResolver"/> 在使用点解析。实现绑定调用方与租户上下文，每次操作都记访问审计，审计不含值。
/// 这是可信宿主 API，不能绑定为 HTTP 或模型入口，也不能让请求选择调用方或租户。
/// </summary>
public interface ISecretStore
{
    /// <summary>写入还不存在的密钥，第一次版本从 1 起，删除后重建继续递增；已存在时报 CONFLICT，改值用 <see cref="RotateAsync"/>。<paramref name="value"/> 仍由调用方持有和释放。</summary>
    ValueTask<SecretVersion> WriteAsync(string reference, SecretValue value, CancellationToken cancellationToken = default);
    /// <summary>
    /// 以新值替换已有的密钥，版本加一；给了 <paramref name="expectedVersion"/> 时只在当前版本与它相同时替换，否则报 CONFLICT。
    /// 旧版本不保留，替换以后只能解析到新值。
    /// </summary>
    ValueTask<SecretVersion> RotateAsync(string reference, SecretValue value, long? expectedVersion = null, CancellationToken cancellationToken = default);
    /// <summary>管理凭据轮换可为上一版指定正数、至多 24 小时的窗口。上一版只能显式按版本读取。普通轮换仍立即撤下旧值。</summary>
    ValueTask<SecretVersion> RotateWithGraceAsync(string reference, SecretValue value, TimeSpan previousLifetime,
        long? expectedVersion = null, CancellationToken cancellationToken = default) =>
        ValueTask.FromException<SecretVersion>(new Kun.Errors.ErrorException(new Kun.Errors.Error(SecretErrors.Unavailable)));
    /// <summary>删除密钥；本来就没有时返回 false。</summary>
    ValueTask<bool> DeleteAsync(string reference, CancellationToken cancellationToken = default);
}

/// <summary>写入或轮换后的回执：规范引用（租户引用写成带租户编号的完整形式）与当前版本，不含值。</summary>
public sealed record SecretVersion(string Reference, long Version);

/// <summary>访问审计里的操作名。</summary>
public static class SecretOperations
{
    /// <summary>在使用点解析出值。</summary>
    public const string Resolve = "resolve";
    /// <summary>写入新密钥。</summary>
    public const string Write = "write";
    /// <summary>以新值替换，版本加一。</summary>
    public const string Rotate = "rotate";
    /// <summary>删除密钥。</summary>
    public const string Delete = "delete";
    /// <summary>换主密钥时用新主密钥重新包裹数据密钥，值不变。</summary>
    public const string Rewrap = "rewrap";
}
