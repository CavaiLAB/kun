namespace Kun.Identity.Server;

// 进程日志和外部日志共用投影。结构化载荷按字段放行，疑似凭据的整段消息不做部分回显。
internal static class ConsoleLogProjection
{
    private static readonly string[] Credentials =
    [
        "Authorization", "Bearer ", "Basic ", "cookie", "token", "secret", "password", "passwd", "pwd=", "pwd =",
        "access_key", "accesskey", "api_key", "api-key", "apikey", "private key", "connectionstring", "signature=",
        "client_assertion", "ticket=", "code=", "eyJ", "密码", "密钥"
    ];

    internal static string Message(string text) =>
        Credentials.Any(key => text.Contains(key, StringComparison.OrdinalIgnoreCase)) ||
        text.Contains("://", StringComparison.Ordinal) && (text.Contains('@') || text.Contains('?'))
            ? "[redacted]" : text;

    internal static IReadOnlyDictionary<string, string> Attributes(IReadOnlyDictionary<string, string> attributes) =>
        attributes.Where(pair => pair.Key is "env" or "deployment.environment" or "http.response.status_code" or
            "http.request.method" or "http.status_code" or "StatusCode" or "EventId" or "ElapsedMilliseconds" or "Duration")
            .ToDictionary(pair => pair.Key, pair => Message(pair.Value), StringComparer.Ordinal);
}
