using System.Text.Json.Serialization;

namespace Kun.Identity.Implementations;

/// <summary>
/// Source-generated JSON contract for the OIDC discovery + token
/// documents. Explicit context keeps <see cref="KunOidcClient"/>
/// reflection-free and AOT-analyzer clean.
/// </summary>
[JsonSerializable(typeof(OidcDiscoveryDocument))]
[JsonSerializable(typeof(OidcTokenDocument))]
internal sealed partial class OidcJsonContext : JsonSerializerContext
{
}

internal sealed class OidcDiscoveryDocument
{
    [JsonPropertyName("issuer")] public string Issuer { get; set; } = string.Empty;
    [JsonPropertyName("authorization_endpoint")] public string AuthorizationEndpoint { get; set; } = string.Empty;
    [JsonPropertyName("token_endpoint")] public string TokenEndpoint { get; set; } = string.Empty;
    [JsonPropertyName("userinfo_endpoint")] public string? UserInfoEndpoint { get; set; }
    [JsonPropertyName("code_challenge_methods_supported")] public string[]? ChallengeMethods { get; set; }
    [JsonPropertyName("token_endpoint_auth_methods_supported")] public string[]? AuthenticationMethods { get; set; }
    [JsonPropertyName("authorization_response_iss_parameter_supported")] public bool RequiresIssuerParameter { get; set; }
    [JsonPropertyName("jwks_uri")] public string JwksUri { get; set; } = string.Empty;
    // Kun 身份服务私有的元数据：带密钥的客户端结束账号会话的端点。别的发行方没有这一项。
    [JsonPropertyName("kun_session_end_endpoint")] public string? SessionEndEndpoint { get; set; }
}

internal sealed class OidcTokenDocument
{
    [JsonPropertyName("access_token")] public string AccessToken { get; set; } = string.Empty;
    [JsonPropertyName("id_token")] public string? IdToken { get; set; }
    [JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }
    [JsonPropertyName("token_type")] public string? TokenType { get; set; }
    [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
}
