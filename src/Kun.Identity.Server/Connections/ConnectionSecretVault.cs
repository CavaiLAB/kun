using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kun.Configuration;
using Kun.Core.MultiTenancy;
using Kun.Errors;

namespace Kun.Identity.Server;

/// <summary>
/// 连接器代持授权专用的密钥库访问句柄（ADR-025 §5.1）：由宿主通过
/// <see cref="IdentityServerComponent"/> 传入工厂委托；
/// <see cref="ISecretStore"/>、<c>EncryptedSecretStore</c> 与主密钥对象绝不登记进 DI，
/// 也不挂在 <see cref="IdentityServerOptions"/> 或 <c>ctx.Provide</c> 上，防止其他组件读写代持令牌。
/// </summary>
public sealed class ConnectionSecretAccess
{
    private readonly Func<ITenantContext, ISecretStore> createStore;
    private readonly Func<ITenantContext, ISecretResolver> createResolver;

    /// <summary>把身份组件专有的写入和解析端口交给宿主工厂。</summary>
    public ConnectionSecretAccess(Func<ITenantContext, ISecretStore> createStore, Func<ITenantContext, ISecretResolver> createResolver)
    {
        this.createStore = createStore ?? throw new ArgumentNullException(nameof(createStore));
        this.createResolver = createResolver ?? throw new ArgumentNullException(nameof(createResolver));
    }

    internal ISecretStore Store(ITenantContext tenant) => createStore(tenant);
    internal ISecretResolver Resolver(ITenantContext tenant) => createResolver(tenant);
}

/// <summary>整组存入平台密钥库的第三方令牌（ADR-025 §4.2）；绝不直接打印或写入日志、审计、事件与响应。</summary>
internal sealed record ConnectionTokenBundle(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken,
    [property: JsonPropertyName("token_type")] string TokenType,
    [property: JsonPropertyName("expires_at")] DateTimeOffset? ExpiresAt)
{
    public override string ToString() => "ConnectionTokenBundle(redacted)";
}

/// <summary>
/// 令牌与连接器客户端密钥的读写封装：
/// <list type="bullet">
/// <item>令牌引用由核验过的租户、连接器、成员与授权记录编号拼出，绝不接受请求传入的路径。</item>
/// <item>写令牌时原始 UTF-8 字节与 <see cref="SecretValue"/> 立即清零释放；失败统一折成 503 <c>UNAVAILABLE</c>，不带引用或明文。</item>
/// <item>连接器的 <c>ClientSecretRef</c>（<c>secretRef://platform/…</c>）在无租户作用域下按需解析，调用方即用即释。</item>
/// </list>
/// </summary>
internal sealed class ConnectionSecretVault(IdentityAccountContext context, ConnectionSecretAccess? access)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>拼出规范的租户令牌引用：密文绑定租户与路径（含连接器、成员与授权记录编号）。</summary>
    internal static string BuildTokenRef(Guid tenantId, string connectorId, Guid membershipId, Guid grantId) =>
        $"secretRef://tenant/{tenantId:D}/connections/{connectorId}/{membershipId:D}/{grantId:D}";

    /// <summary>把整组令牌写入当前租户的密钥库；失败统一抛 503 <c>UNAVAILABLE</c>。</summary>
    internal async ValueTask<SecretVersion> WriteTokensAsync(Guid tenantId, string tokenRef, ConnectionTokenBundle bundle, CancellationToken ct)
    {
        if (access is null) throw Unavailable();
        using var scope = context.TenantScope(tenantId);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(bundle, Json);
        try
        {
            using var secret = new SecretValue(bytes);
            var store = access.Store(context.Tenant);
            return await store.WriteAsync(tokenRef, secret, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { throw Unavailable(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>按引用读取本租户的令牌组；密钥不存在时返回 null，其他故障抛 503 <c>UNAVAILABLE</c>。</summary>
    internal async ValueTask<ConnectionTokenBundle?> ResolveTokensAsync(Guid tenantId, string tokenRef, CancellationToken ct, long? version = null)
    {
        using var scope = context.TenantScope(tenantId);
        var resolver = access?.Resolver(context.Tenant);
        if (resolver is null) throw Unavailable();
        try
        {
            using var secret = version is { } expected ? await resolver.ResolveVersionAsync(tokenRef, expected, ct).ConfigureAwait(false) :
                await resolver.ResolveAsync(tokenRef, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize<ConnectionTokenBundle>(secret.Bytes.Span, Json);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ErrorException error) when (error.Error.Code.Code == SecretErrors.NotFound.Code) { return null; }
        catch (Exception) { throw Unavailable(); }
    }

    internal async ValueTask<long> RotateTokensAsync(Guid tenantId, string tokenRef, ConnectionTokenBundle bundle, long expectedVersion, CancellationToken ct)
    {
        if (access is null) throw Unavailable();
        using var scope = context.TenantScope(tenantId);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(bundle, Json);
        try
        {
            using var value = new SecretValue(bytes);
            var version = await access.Store(context.Tenant).RotateAsync(tokenRef, value, expectedVersion, ct).ConfigureAwait(false);
            if (!string.Equals(version.Reference, tokenRef, StringComparison.Ordinal) || version.Version <= expectedVersion) throw Unavailable();
            return version.Version;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>从当前租户的密钥库删除令牌；本来就不存在返回 false，删除失败抛 503 <c>UNAVAILABLE</c>。</summary>
    internal async ValueTask<bool> DeleteTokensAsync(Guid tenantId, string tokenRef, CancellationToken ct)
    {
        if (access is null) throw Unavailable();
        using var scope = context.TenantScope(tenantId);
        try
        {
            var store = access.Store(context.Tenant);
            return await store.DeleteAsync(tokenRef, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { throw Unavailable(); }
    }

    /// <summary>在无租户作用域下解析连接器预登记的 <c>ClientSecretRef</c>（<c>secretRef://platform/…</c>）；公开客户端返回 null。</summary>
    internal async ValueTask<SecretValue?> ResolveClientSecretAsync(ConnectorRegistration connector, CancellationToken ct)
    {
        if (connector.ClientSecretRef is not { } reference) return null;
        return await ResolvePlatformSecretAsync(reference, ct).ConfigureAwait(false);
    }

    internal bool HasPlatformVault => access is not null;

    internal static string BuildPlatformConnectorSecretRef(string connectorId, string kind) =>
        $"secretRef://platform/mcp-connectors/{connectorId}/{kind}";

    internal async ValueTask<string> WritePlatformSecretAsync(string reference, string plaintext, CancellationToken ct)
    {
        if (access is null) throw Unavailable();
        using var neutral = context.TenantScope(null);
        var bytes = System.Text.Encoding.UTF8.GetBytes(plaintext);
        try
        {
            using var secret = new SecretValue(bytes);
            var store = access.Store(context.Tenant);
            try
            {
                var version = await store.WriteAsync(reference, secret, ct).ConfigureAwait(false);
                return version.Reference;
            }
            catch (ErrorException conflict) when (conflict.Error.Code.Code == PlatformErrors.Conflict.Code)
            {
                var rotated = await store.RotateAsync(reference, secret, expectedVersion: null, ct).ConfigureAwait(false);
                return rotated.Reference;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { throw Unavailable(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal async ValueTask<SecretValue?> ResolvePlatformSecretAsync(string? reference, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(reference)) return null;
        using var neutral = context.TenantScope(null);
        var resolver = access?.Resolver(context.Tenant);
        if (resolver is null) throw Unavailable();
        try
        {
            return await resolver.ResolveAsync(reference, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ErrorException error) when (error.Error.Code.Code == SecretErrors.NotFound.Code) { return null; }
        catch (Exception) { throw Unavailable(); }
    }

    internal async ValueTask DeletePlatformSecretAsync(string? reference, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(reference) || access is null) return;
        using var neutral = context.TenantScope(null);
        try { await access.Store(context.Tenant).DeleteAsync(reference, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { /* 删除失败不泄露路径 */ }
    }

    private static ErrorException Unavailable() => new(new Error(PlatformErrors.Unavailable));
}
