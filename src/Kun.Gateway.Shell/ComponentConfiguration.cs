namespace Kun.Gateway.Shell;

internal static class ComponentConfiguration
{
    internal const string Schema = """
    {
      "$schema": "https://json-schema.org/draft/2020-12/schema",
      "type": "object",
      "additionalProperties": false,
      "required": ["identityIssuer", "identityAudience", "issuer", "signingKeyPath", "publicKeyPath", "trustedProxyNetworks", "routes", "clusters"],
      "properties": {
        "identityIssuer": {"type":"string","minLength":1,"description":"唯一受信任身份发行方的规范 issuer。"},
        "identityAudience": {"type":"string","minLength":1,"maxLength":255},
        "issuer": {"type":"string","minLength":1,"description":"本环境 S2S 的规范 issuer。"},
        "signingKeyPath": {"type":"string","minLength":1,"description":"宿主 Secret 投射的 RSA 私钥绝对路径，不是密钥值。"},
        "publicKeyPath": {"type":"string","minLength":1,"description":"Kun 兼容公钥文件路径；公开 JWKS 使用热轮换环。"},
        "trustedProxyNetworks": {"type":"array","uniqueItems":true,"items":{"type":"string"},"description":"仅部署环境实际 Traefik CIDR，空数组不信任任何转发头。"},
        "routes": {"type":"array","minItems":1,"items":{"type":"object","additionalProperties":false,"required":["id","path","cluster","rateLimiterPolicy"],"properties":{"id":{"type":"string","minLength":1},"path":{"type":"string","pattern":"^/"},"cluster":{"type":"string","minLength":1},"rateLimiterPolicy":{"enum":["kun-default","tenant","user"]},
          "credential":{"enum":["access-token"],"description":"本路由只收的入站凭据；省略时访问令牌与登录会话都收。access-token：只收 Authorization 头里的访问令牌，只带登录会话的请求回 401。"},
          "streaming":{"type":"boolean","default":false,"description":"长连接的流式路由：响应不缓冲，活动超时缺省 600 秒，cluster 上配得更长时取 cluster 的。"},
          "activityTimeoutSeconds":{"type":"integer","minimum":1,"maximum":3600,"description":"本路由转发的活动超时秒数，写了就只用它；省略时流式路由按 streaming 的缺省，别的路由沿用 cluster 的。"}}}},
        "rateLimits": {"type":"object","additionalProperties":false,"properties":{
          "keyPrefix":{"type":"string","minLength":1,"maxLength":128,"pattern":"^[A-Za-z0-9:_-]+$","default":"qian:gateway:rate"},
          "windowSeconds":{"type":"integer","minimum":1,"maximum":86400,"default":60},
          "ipPermitLimit":{"type":"integer","minimum":1,"maximum":1000000,"default":100},
          "tenantPermitLimit":{"type":"integer","minimum":1,"maximum":1000000,"default":100},
          "userPermitLimit":{"type":"integer","minimum":1,"maximum":1000000,"default":100}}},
        "clusters": {"type":"array","minItems":1,"items":{"type":"object","additionalProperties":false,"required":["id","address"],"properties":{"id":{"type":"string","minLength":1,"maxLength":255},"address":{"type":"string","minLength":1}}}}
      }
    }
    """;
}
