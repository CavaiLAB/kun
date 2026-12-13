using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kun.Plugin.Sdk.AspNetCore;

/// <summary>独立服务的受控凭据。只从服务端的受信通道取得，不反序列化业务输入。</summary>
public sealed class FeatureCredentials(string userAssertion, string serviceAssertion)
{
    internal string User { get; } = userAssertion;
    internal string Service { get; } = serviceAssertion;
    /// <inheritdoc />
    public override string ToString() => "FeatureCredentials(redacted)";
}

/// <summary>独立服务在执行前逐次复核。服务本地仍须按已验证主体和租户查验资源归属。</summary>
public sealed class RemoteFeatureClient : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 8,
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly HttpClient _client;
    private readonly Func<CancellationToken, ValueTask<FeatureCredentials>> _credentials;
    private readonly TimeProvider _time;
    private sealed record Reply(string Nonce, FeatureBinding Target, FeatureDecision Decision);

    /// <summary>地址固定到受信服务根。禁止重定向和 Cookie，明文仅允许回环开发环境。</summary>
    public RemoteFeatureClient(Uri authority, Func<CancellationToken, ValueTask<FeatureCredentials>> credentials, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(authority);
        if (!authority.IsAbsoluteUri || (authority.Scheme != Uri.UriSchemeHttps && !(authority.IsLoopback && authority.Scheme == Uri.UriSchemeHttp)) ||
            authority.UserInfo.Length != 0 || authority.PathAndQuery != "/" || authority.Fragment.Length != 0)
            throw new ArgumentException("复核地址必须是受信服务根。", nameof(authority));
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _time = time ?? TimeProvider.System;
        _client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        { BaseAddress = authority, MaxResponseContentBufferSize = 16384, Timeout = Limit };
    }

    /// <summary>不重用判定。远端结果不能替代资源所有服务在本地进行的归属检查。</summary>
    public async ValueTask<FeatureDecision> CheckAsync(string operation, FeatureBinding target, string resourceId,
        Func<string, CancellationToken, ValueTask<bool>> ownsResource, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(ownsResource);
        cancellationToken.ThrowIfCancellationRequested();
        static FeatureDecision Reject() => new(false, "unavailable", "", null, null, ActivityTraceId.CreateRandom().ToHexString());
        if (string.IsNullOrWhiteSpace(operation) || string.IsNullOrWhiteSpace(resourceId)) return Reject();
        var started = _time.GetTimestamp();
        var wall = _time.GetUtcNow();
        using var timeout = new CancellationTokenSource(Limit, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        var ct = linked.Token;
        try
        {
            if (!await ownsResource(resourceId, ct).ConfigureAwait(false)) return Reject();
            var credentials = await _credentials(ct).ConfigureAwait(false);
            var nonce = Guid.NewGuid().ToString("N");
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/authz/features/check")
            {
                Content = JsonContent.Create(new { operation, target, resourceId, nonce })
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.User);
            request.Headers.Add("X-Kun-Service-Token", credentials.Service);
            using var response = await _client.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode != System.Net.HttpStatusCode.OK) return Reject();
            var result = await response.Content.ReadFromJsonAsync<Reply>(Json, ct).ConfigureAwait(false);
            if (result is null || result.Nonce != nonce || result.Target != target ||
                result.Decision is not { TraceId.Length: 32, Deployment.Length: > 0 } decision ||
                !decision.TraceId.All(char.IsAsciiHexDigit) || decision.PlatformRevision < 0 || decision.TenantRevision < 0 ||
                decision.Allowed != (decision.Reason == "allowed") || !await ownsResource(resourceId, ct).ConfigureAwait(false))
                return Reject();
            var elapsed = _time.GetElapsedTime(started);
            var age = _time.GetUtcNow() - wall;
            if (ct.IsCancellationRequested || elapsed < TimeSpan.Zero || age < TimeSpan.Zero || elapsed >= Limit || age >= Limit) return Reject();
            return decision;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return Reject(); }
    }

    /// <inheritdoc />
    public void Dispose() => _client.Dispose();
}
