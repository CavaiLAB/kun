using System.Text.Json.Serialization;
using Kun.Security;

namespace Kun.Identity.Client;

/// <summary>同一次校验取得的成员访问令牌和规范主体，只在宿主服务端使用。</summary>
public sealed class ValidatedSessionAccess
{
    internal ValidatedSessionAccess(string accessToken, Principal principal)
    {
        AccessToken = accessToken;
        Principal = principal;
    }

    /// <summary>验证过的准确令牌。只用于向预先明确的受众转发。</summary>
    [JsonIgnore]
    public string AccessToken { get; }

    /// <summary>由同一份已验签令牌解析出的签发者、用户、租户、成员与会话等声明。</summary>
    [JsonIgnore]
    public Principal Principal { get; }

    /// <inheritdoc/>
    public override string ToString() => nameof(ValidatedSessionAccess);
}
