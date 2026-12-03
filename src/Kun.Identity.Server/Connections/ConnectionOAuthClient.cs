using System.Buffers;
using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Microsoft.Extensions.Logging;

namespace Kun.Identity.Server;

/// <summary>换令牌拿回来的结果（只活在身份服务内存里，不进日志）。</summary>
internal sealed record ConnectionTokenExchange(
    string AccessToken,
    string? RefreshToken,
    string TokenType,
    DateTimeOffset? AccessExpiresAt,
    ImmutableArray<string> Scopes)
{
    public override string ToString() => "ConnectionTokenExchange(redacted)";
}

/// <summary>
/// 连接器代持授权的 OAuth 2.1 客户端：换令牌（authorization_code + PKCE S256 + RFC 8707 resource）与吊销（RFC 7009）。
/// 全部出网走 <see cref="ConnectorEgress"/>，照 D25.13 核地址；不记令牌、授权码、client secret 或对方错误原文。
/// </summary>
internal sealed partial class ConnectionOAuthClient(ConnectorEgress egress, ConnectorMetadataService metadataService, ConnectionSecretVault vault, Func<DateTimeOffset> now, ILogger logger)
{
    private static readonly SearchValues<char> BearerCharacters = SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~+/");
    private const int MaxResponseBytes = 64 * 1024;
    private const int MaxTokenLength = 16 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly long MaxExpiresInSeconds = (long)TimeSpan.FromDays(3650).TotalSeconds;
    private static readonly JsonDocumentOptions Json = new() { MaxDepth = 32, AllowDuplicateProperties = false };

    /// <summary>用授权码换令牌；地址不放行原样抛 <c>CONNECTION_ADDRESS_NOT_ALLOWED</c>，其余失败抛 <c>BAD_GATEWAY</c>。</summary>
    internal async Task<ConnectionTokenExchange> ExchangeCodeAsync(ConnectorRegistration connector, ConnectorMetadata metadata,
        string code, string codeVerifier, Uri callbackUri, IReadOnlyList<string> requestedScopes, CancellationToken ct)
    {
        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "authorization_code"),
            new("code", code),
            new("redirect_uri", callbackUri.AbsoluteUri),
            new("code_verifier", codeVerifier),
            new("resource", connector.Resource)
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, metadata.TokenEndpoint);
        request.Headers.Accept.ParseAdd("application/json");
        await AttachClientAuthAsync(connector, metadata.TokenEndpointAuthMethod, request, form, ct).ConfigureAwait(false);
        request.Content = new FormUrlEncodedContent(form);

        EgressReply reply;
        try
        {
            reply = await egress.FetchAsync(connector, request, MaxResponseBytes, RequestTimeout, ct).ConfigureAwait(false);
        }
        catch (ErrorException error) when (error.Error.Code == IdentityErrors.ConnectionAddressNotAllowed) { throw; }
        catch (ErrorException error)
        {
            TokenExchangeFailed(logger, connector.Id, ConnectorEgress.ReasonOf(error) ?? EgressReasons.UpstreamFailed);
            throw new ErrorException(new Error(PlatformErrors.BadGateway));
        }

        if (reply.Status != HttpStatusCode.OK)
        {
            TokenExchangeFailed(logger, connector.Id, "http_" + ((int)reply.Status).ToString(System.Globalization.CultureInfo.InvariantCulture));
            throw new ErrorException(new Error(PlatformErrors.BadGateway));
        }

        return ParseTokenResponse(connector.Id, reply.Body, requestedScopes);
    }

    internal sealed class RefreshRejected(string code) : Exception("连接器刷新被拒绝。")
    {
        internal string OAuthError { get; } = ConnectionAudit.SanitizeOAuthError(code);
    }

    internal sealed class RefreshOutcomeUnknown : Exception;

    // 首次写正文时才可能把一次性刷新凭据交给对方；DNS、出口核验和建连失败均发生在此之前。
    private sealed class RefreshForm(IEnumerable<KeyValuePair<string, string>> values) : FormUrlEncodedContent(values)
    {
        internal bool Started { get; private set; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            Started = true;
            return base.SerializeToStreamAsync(stream, context, ct);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            Started = true;
            return base.SerializeToStreamAsync(stream, context);
        }
    }

    internal async Task<ConnectionTokenExchange> RefreshAsync(ConnectorRegistration connector, string refreshToken, IReadOnlyList<string> scopes, Func<CancellationToken, Task> mark, CancellationToken ct)
    {
        var metadata = await metadataService.GetAsync(connector, ct).ConfigureAwait(false);
        var form = new List<KeyValuePair<string, string>> { new("grant_type", "refresh_token"), new("refresh_token", refreshToken), new("resource", connector.Resource) };
        using var request = new HttpRequestMessage(HttpMethod.Post, metadata.TokenEndpoint);
        request.Headers.Accept.ParseAdd("application/json");
        await AttachClientAuthAsync(connector, metadata.TokenEndpointAuthMethod, request, form, ct).ConfigureAwait(false);
        var content = new RefreshForm(form);
        request.Content = content;
        request.Headers.ConnectionClose = true;
        await mark(ct).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        HttpResponseMessage response;
        try { response = await egress.SendAsync(connector, request, timeout.Token).ConfigureAwait(false); }
        catch (Exception error) when (content.Started && error is ErrorException or OperationCanceledException) { throw new RefreshOutcomeUnknown(); }
        using var received = response;
        var status = response.StatusCode;
        if ((int)status >= 500 || status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout)
            throw IdentityAccountContext.Error(PlatformErrors.BadGateway);
        byte[] bytes;
        try { bytes = await ConnectorEgress.ReadBodyAsync(response, MaxResponseBytes, timeout.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is ErrorException or OperationCanceledException) { throw new RefreshOutcomeUnknown(); }
        try { return await ParseRefreshAsync(status, bytes).ConfigureAwait(false); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }

        async Task<ConnectionTokenExchange> ParseRefreshAsync(HttpStatusCode responseStatus, byte[] bodyBytes)
        {
            if (responseStatus == HttpStatusCode.OK)
            {
                ConnectionTokenExchange result;
                try { result = ParseTokenResponse(connector.Id, bodyBytes, scopes); }
                catch (ErrorException) { throw new RefreshOutcomeUnknown(); }
                if (result.Scopes.Except(scopes, StringComparer.Ordinal).Any())
                {
                    await CompensateRefreshAsync(connector, new(result.AccessToken, result.RefreshToken ?? refreshToken, result.TokenType, result.AccessExpiresAt)).ConfigureAwait(false);
                    throw new RefreshRejected("invalid_scope");
                }
                return result;
            }
            if ((int)responseStatus is >= 400 and < 500)
            {
                string? error = null;
                try
                {
                    using var body = JsonDocument.Parse(bodyBytes, Json);
                    if (body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("error", out var field) && field.ValueKind == JsonValueKind.String)
                        error = field.GetString();
                }
                catch (JsonException) { }
                if (error is not ("server_error" or "temporarily_unavailable")) throw new RefreshRejected(error ?? "other");
                throw IdentityAccountContext.Error(PlatformErrors.BadGateway);
            }
            throw new RefreshOutcomeUnknown();
        }
    }

    internal async Task CompensateRefreshAsync(ConnectorRegistration connector, ConnectionTokenBundle bundle)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await RevokeUpstreamAsync(connector, bundle, cleanup.Token).ConfigureAwait(false); }
        catch (Exception) { TokenRevocationFailed(logger, connector.Id, "compensation_failed"); }
    }

    /// <summary>
    /// 按 RFC 7009 到对方吊销令牌：先吊销刷新令牌、再吊销访问令牌（ADR-025 §3.4）。
    /// 对方没有标准吊销端点返回 <c>unsupported</c>；地址不放行时不去吊销直接返回 <c>failed</c>；
    /// 任一尝试非 200 或出错返回 <c>failed</c>；全部返回 200 返回 <c>revoked</c>。绝不抛出。
    /// </summary>
    internal async Task<string> RevokeUpstreamAsync(ConnectorRegistration connector, ConnectionTokenBundle? tokens, CancellationToken ct)
    {
        ConnectorMetadata metadata;
        try
        {
            metadata = await metadataService.GetAsync(connector, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return UpstreamRevocationResults.Failed;
        }
        if (metadata.RevocationEndpoint is null) return UpstreamRevocationResults.Unsupported;
        if (tokens is null || string.IsNullOrEmpty(tokens.AccessToken)) return UpstreamRevocationResults.Failed;

        var allOk = true;
        if (!string.IsNullOrEmpty(tokens.RefreshToken))
        {
            var outcome = await RevokeSingleAsync(connector, metadata, tokens.RefreshToken, "refresh_token", ct).ConfigureAwait(false);
            if (outcome == RevokeOutcome.AddressRefused) return UpstreamRevocationResults.Failed;
            if (outcome != RevokeOutcome.Ok) allOk = false;
        }
        {
            var outcome = await RevokeSingleAsync(connector, metadata, tokens.AccessToken, "access_token", ct).ConfigureAwait(false);
            if (outcome == RevokeOutcome.AddressRefused || outcome != RevokeOutcome.Ok) allOk = false;
        }
        return allOk ? UpstreamRevocationResults.Revoked : UpstreamRevocationResults.Failed;
    }

    private enum RevokeOutcome { Ok, Failed, AddressRefused }

    private async Task<RevokeOutcome> RevokeSingleAsync(ConnectorRegistration connector, ConnectorMetadata metadata, string token, string hint, CancellationToken ct)
    {
        try
        {
            var form = new List<KeyValuePair<string, string>>
            {
                new("token", token),
                new("token_type_hint", hint)
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, metadata.RevocationEndpoint);
            await AttachClientAuthAsync(connector, metadata.TokenEndpointAuthMethod, request, form, ct).ConfigureAwait(false);
            request.Content = new FormUrlEncodedContent(form);
            var reply = await egress.FetchAsync(connector, request, MaxResponseBytes, RequestTimeout, ct).ConfigureAwait(false);
            if (reply.Status == HttpStatusCode.OK) return RevokeOutcome.Ok;
            TokenRevocationFailed(logger, connector.Id, "http_" + ((int)reply.Status).ToString(System.Globalization.CultureInfo.InvariantCulture));
            return RevokeOutcome.Failed;
        }
        catch (ErrorException error) when (error.Error.Code == IdentityErrors.ConnectionAddressNotAllowed)
        {
            TokenRevocationFailed(logger, connector.Id, ConnectorEgress.ReasonOf(error) ?? EgressReasons.InternalAddress);
            return RevokeOutcome.AddressRefused;
        }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            TokenRevocationFailed(logger, connector.Id, ConnectorEgress.ReasonOf(error) ?? error.GetType().Name);
            return RevokeOutcome.Failed;
        }
    }

    private async Task AttachClientAuthAsync(ConnectorRegistration connector, string method, HttpRequestMessage request, List<KeyValuePair<string, string>> form, CancellationToken ct)
    {
        switch (method)
        {
            case "none":
                form.Add(new("client_id", connector.ClientId));
                return;
            case "client_secret_basic":
                {
                    using var secret = await vault.ResolveClientSecretAsync(connector, ct).ConfigureAwait(false)
                        ?? throw new ErrorException(new Error(PlatformErrors.Unavailable));
                    var credentials = FormUrlEncode(connector.ClientId) + ":" + FormUrlEncode(secret.RevealUtf8());
                    request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(credentials)));
                    return;
                }
            case "client_secret_post":
                {
                    using var secret = await vault.ResolveClientSecretAsync(connector, ct).ConfigureAwait(false)
                        ?? throw new ErrorException(new Error(PlatformErrors.Unavailable));
                    form.Add(new("client_id", connector.ClientId));
                    form.Add(new("client_secret", secret.RevealUtf8()));
                    return;
                }
            default:
                throw new ErrorException(new Error(PlatformErrors.BadGateway));
        }
    }

    // RFC 6749 §2.3.1：application/x-www-form-urlencoded 编码后再拼冒号做 Base64。
    private static string FormUrlEncode(string value) => Uri.EscapeDataString(value).Replace("%20", "+", StringComparison.Ordinal);

    private ConnectionTokenExchange ParseTokenResponse(string connectorId, byte[] body, IReadOnlyList<string> requestedScopes)
    {
        try
        {
            using var document = JsonDocument.Parse(body, Json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw InvalidToken(connectorId, "not_object");

            if (!root.TryGetProperty("access_token", out var accessNode) || accessNode.ValueKind != JsonValueKind.String ||
                !IsValidToken(accessNode.GetString(), out var accessToken) || !IsBearerCredential(accessToken))
                throw InvalidToken(connectorId, "access_token_invalid");

            if (!root.TryGetProperty("token_type", out var typeNode) || typeNode.ValueKind != JsonValueKind.String ||
                !string.Equals(typeNode.GetString(), "Bearer", StringComparison.OrdinalIgnoreCase))
                throw InvalidToken(connectorId, "token_type_invalid");

            string? refreshToken = null;
            if (root.TryGetProperty("refresh_token", out var refreshNode) && refreshNode.ValueKind != JsonValueKind.Null)
            {
                if (refreshNode.ValueKind != JsonValueKind.String) throw InvalidToken(connectorId, "refresh_token_invalid");
                var raw = refreshNode.GetString();
                if (!string.IsNullOrEmpty(raw))
                {
                    if (!IsValidToken(raw, out var validRefresh)) throw InvalidToken(connectorId, "refresh_token_invalid");
                    refreshToken = validRefresh;
                }
            }

            DateTimeOffset? expiresAt = null;
            if (root.TryGetProperty("expires_in", out var expiresNode) && expiresNode.ValueKind != JsonValueKind.Null)
            {
                if (expiresNode.ValueKind != JsonValueKind.Number || !expiresNode.TryGetInt64(out var seconds) || seconds <= 0)
                    throw InvalidToken(connectorId, "expires_in_invalid");
                expiresAt = now().AddSeconds(Math.Min(seconds, MaxExpiresInSeconds));
            }

            var scopes = ParseScopes(root, requestedScopes, connectorId);
            return new ConnectionTokenExchange(accessToken, refreshToken, "Bearer", expiresAt, scopes);
        }
        catch (ErrorException) { throw; }
        catch (JsonException)
        {
            throw InvalidToken(connectorId, "invalid_json");
        }
    }

    private ImmutableArray<string> ParseScopes(JsonElement root, IReadOnlyList<string> fallback, string connectorId)
    {
        if (!root.TryGetProperty("scope", out var scopeNode) || scopeNode.ValueKind == JsonValueKind.Null)
            return [.. fallback];
        if (scopeNode.ValueKind != JsonValueKind.String) throw InvalidToken(connectorId, "scope_invalid");
        var raw = scopeNode.GetString() ?? "";
        if (string.IsNullOrWhiteSpace(raw)) return [.. fallback];
        var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 64 || !parts.All(ConnectorRegistry.IsScopeToken)) throw InvalidToken(connectorId, "scope_invalid");
        return [.. parts.Distinct(StringComparer.Ordinal)];
    }

    // RFC 6750 §2.1，接受不透明的 b64token 和 JWT，填充只能出现在末尾。
    private static bool IsBearerCredential(string token)
    {
        var body = token.AsSpan().TrimEnd('=');
        return !body.IsEmpty && !body.ContainsAnyExcept(BearerCharacters);
    }

    private static bool IsValidToken(string? raw, out string token)
    {
        token = raw ?? "";
        return token.Length is > 0 and <= MaxTokenLength && !token.Any(char.IsControl);
    }

    private ErrorException InvalidToken(string connectorId, string reason)
    {
        TokenExchangeFailed(logger, connectorId, reason);
        return new ErrorException(new Error(PlatformErrors.BadGateway));
    }

    [LoggerMessage(EventId = 2404, Level = LogLevel.Warning, Message = "连接器 {ConnectorId} 换令牌失败；Reason={Reason}")]
    private static partial void TokenExchangeFailed(ILogger logger, string connectorId, string reason);

    [LoggerMessage(EventId = 2405, Level = LogLevel.Warning, Message = "连接器 {ConnectorId} 上游吊销未成功，本地仍照常删除；Reason={Reason}")]
    private static partial void TokenRevocationFailed(ILogger logger, string connectorId, string reason);
}
