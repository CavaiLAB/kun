using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kun.Errors;

namespace Kun.Identity.Server;

internal sealed record StoredMcpConfig(
    string ServerKey = "",
    string? Command = null,
    IReadOnlyList<string>? Args = null,
    IReadOnlyDictionary<string, string>? Env = null,
    string? TransportType = null,
    IReadOnlyDictionary<string, string>? Headers = null,
    IReadOnlyDictionary<string, string>? QueryParams = null);

internal sealed record ParsedMcpConfigResult(
    string DerivedId,
    string InstallKind,
    string ResourceUrl,
    StoredMcpConfig SanitizedConfig,
    Dictionary<string, string> SecretBundle);

/// <summary>
/// 解析标准 <c>mcpServers</c> JSON 配置：执行 <c>npx</c>/<c>uvx</c> 命令与包名白名单校验，
/// 自动剥离 <c>env</c>、<c>headers</c> 与 URL 查询参数中的敏感密钥存入加密密钥包，并生成掩码回显 JSON。
/// </summary>
internal static partial class McpConfigParser
{
    internal const string MaskPlaceholder = "******";
    private const string SecretPrefix = "${secret:";

    private static readonly JsonSerializerOptions PrettyMaskJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly HashSet<string> ForbiddenFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "-e", "--eval", "-c", "--call", "-p", "--print", "-r", "--require",
        "--import", "--loader", "--inspect", "--inspect-brk", "--experimental-loader"
    };

    private static readonly HashSet<string> AllowedSafeFlags = new(StringComparer.Ordinal)
    {
        "-y", "--yes", "--no-install", "--quiet", "-q", "--offline", "--prefer-offline"
    };

    private static readonly HashSet<string> ForbiddenEnvKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "HOME", "USER", "LOGNAME", "SHELL",
        "LD_PRELOAD", "LD_LIBRARY_PATH", "DYLD_INSERT_LIBRARIES", "DYLD_LIBRARY_PATH", "DYLD_FRAMEWORK_PATH",
        "NODE_OPTIONS", "NODE_PATH", "NPM_CONFIG_SCRIPT_SHELL", "NPM_CONFIG_INIT_MODULE",
        "PYTHONPATH", "PYTHONSTARTUP", "PYTHONHOME", "UV_PYTHON", "BASH_ENV", "ENV"
    };

    [GeneratedRegex(@"\A(@[a-z0-9._-]+/)?[a-z0-9._-]+(@[A-Za-z0-9._+-]+)?\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PackageNameRegex();

    [GeneratedRegex(@"\A--[a-z0-9-]+(=[A-Za-z0-9._:-]+)?\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SafeLongOptionRegex();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex EnvKeyRegex();

    [GeneratedRegex(@"[;&|`$<>\\\r\n\0]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ShellMetaRegex();

    internal static StoredMcpConfig ParseStoredConfig(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return JsonSerializer.Deserialize<StoredMcpConfig>(json, OrgConsoleService.Json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    internal static string NormalizeConnectorId(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey)) return "";
        var sb = new StringBuilder(rawKey.Length);
        var prevHyphen = false;
        foreach (var ch in rawKey.Trim().ToLowerInvariant())
        {
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                sb.Append(ch);
                prevHyphen = false;
            }
            else if (!prevHyphen && sb.Length > 0)
            {
                sb.Append('-');
                prevHyphen = true;
            }
        }
        var cleaned = sb.ToString().Trim('-');
        if (cleaned.Length == 0) return "";
        if (cleaned[0] is >= '0' and <= '9') cleaned = "mcp-" + cleaned;
        if (cleaned == "admin") cleaned = "mcp-admin";
        if (cleaned.Length > 40) cleaned = cleaned[..40].TrimEnd('-');
        return ConnectorRegistry.IsValidId(cleaned) ? cleaned : "";
    }

    internal static ParsedMcpConfigResult ParseAndSanitize(
        string rawJson,
        string requestedInstallKind,
        string? explicitId,
        IReadOnlyDictionary<string, string>? existingSecrets)
    {
        if (string.IsNullOrWhiteSpace(rawJson) || rawJson.Length > 65536)
            throw InputError("#/mcpServersJson");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawJson, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 16
            });
        }
        catch (JsonException)
        {
            throw InputError("#/mcpServersJson");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw InputError("#/mcpServersJson");

            var serverKey = explicitId ?? "";
            var serverObj = root;

            if (root.TryGetProperty("mcpServers", out var serversEl))
            {
                if (serversEl.ValueKind != JsonValueKind.Object)
                    throw InputError("#/mcpServersJson");
                using var enumerator = serversEl.EnumerateObject();
                if (!enumerator.MoveNext())
                    throw InputError("#/mcpServersJson");
                var first = enumerator.Current;
                serverKey = first.Name;
                serverObj = first.Value;
                if (serverObj.ValueKind != JsonValueKind.Object)
                    throw InputError("#/mcpServersJson");
            }

            var derivedId = !string.IsNullOrWhiteSpace(explicitId)
                ? explicitId.Trim()
                : NormalizeConnectorId(serverKey);
            if (!ConnectorRegistry.IsValidId(derivedId))
                derivedId = "mcp-" + Guid.NewGuid().ToString("N")[..8];

            var kind = requestedInstallKind?.Trim().ToLowerInvariant() ?? "";
            if (kind is not ("npx" or "uvx" or "http"))
            {
                kind = serverObj.TryGetProperty("url", out _)
                    ? "http"
                    : (serverObj.TryGetProperty("command", out var cmdGuess) && cmdGuess.GetString() == "uvx" ? "uvx" : "npx");
            }

            return kind == "http"
                ? ParseHttpServer(derivedId, serverKey, serverObj, existingSecrets)
                : ParseStdioServer(derivedId, serverKey, kind, serverObj, existingSecrets);
        }
    }

    private static ParsedMcpConfigResult ParseStdioServer(
        string derivedId,
        string serverKey,
        string installKind,
        JsonElement serverObj,
        IReadOnlyDictionary<string, string>? existingSecrets)
    {
        if (!serverObj.TryGetProperty("command", out var cmdEl) || cmdEl.ValueKind != JsonValueKind.String)
            throw InputError("#/command");
        var command = cmdEl.GetString()?.Trim() ?? "";
        if (!string.Equals(command, installKind, StringComparison.Ordinal))
            throw InputError("#/command");

        if (!serverObj.TryGetProperty("args", out var argsEl) || argsEl.ValueKind != JsonValueKind.Array)
            throw InputError("#/args");

        var args = new List<string>();
        var packageFound = false;
        foreach (var item in argsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw InputError("#/args");
            var arg = item.GetString()?.Trim() ?? "";
            if (arg.Length is 0 or > 256 || arg.Any(char.IsControl) || ShellMetaRegex().IsMatch(arg))
                throw InputError("#/args");

            var flagName = arg.Split('=', 2)[0];
            if (ForbiddenFlags.Contains(flagName))
                throw InputError("#/args");

            if (arg.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith("git+", StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith("git://", StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ||
                arg.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ||
                arg.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
            {
                throw InputError("#/args");
            }

            if (arg.StartsWith('-'))
            {
                if (!AllowedSafeFlags.Contains(arg) && !SafeLongOptionRegex().IsMatch(arg))
                    throw InputError("#/args");
            }
            else
            {
                if (arg.Contains("..", StringComparison.Ordinal) ||
                    arg.StartsWith('/') ||
                    arg.StartsWith("./", StringComparison.Ordinal) ||
                    arg.StartsWith('~'))
                {
                    throw InputError("#/args");
                }
                if (!packageFound && PackageNameRegex().IsMatch(arg))
                    packageFound = true;
            }
            args.Add(arg);
        }

        if (args.Count is 0 or > 16 || !packageFound)
            throw InputError("#/args");

        var sanitizedEnv = new Dictionary<string, string>(StringComparer.Ordinal);
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);

        if (serverObj.TryGetProperty("env", out var envEl) && envEl.ValueKind != JsonValueKind.Null)
        {
            if (envEl.ValueKind != JsonValueKind.Object)
                throw InputError("#/env");

            foreach (var prop in envEl.EnumerateObject())
            {
                if (sanitizedEnv.Count >= 32)
                    throw InputError("#/env");
                var key = prop.Name.Trim();
                if (!EnvKeyRegex().IsMatch(key) || ForbiddenEnvKeys.Contains(key))
                    throw InputError("#/env");

                var rawVal = prop.Value.ValueKind == JsonValueKind.String
                    ? prop.Value.GetString() ?? ""
                    : prop.Value.GetRawText();
                if (rawVal.Length > 4096 || rawVal.Contains('\0'))
                    throw InputError("#/env");

                if (rawVal.Length == 0)
                {
                    sanitizedEnv[key] = "";
                    continue;
                }

                var secretKey = "ENV:" + key;
                var resolved = ResolveSubmittedSecret(rawVal, secretKey, existingSecrets);
                secrets[secretKey] = resolved;
                sanitizedEnv[key] = SecretPrefix + secretKey + "}";
            }
        }

        var syntheticUrl = $"https://stdio-runner.qian.internal/{derivedId}";
        var stored = new StoredMcpConfig(
            ServerKey: string.IsNullOrWhiteSpace(serverKey) ? derivedId : serverKey,
            Command: command,
            Args: args,
            Env: sanitizedEnv);

        return new ParsedMcpConfigResult(derivedId, installKind, syntheticUrl, stored, secrets);
    }

    private static ParsedMcpConfigResult ParseHttpServer(
        string derivedId,
        string serverKey,
        JsonElement serverObj,
        IReadOnlyDictionary<string, string>? existingSecrets)
    {
        if (!serverObj.TryGetProperty("url", out var urlEl) || urlEl.ValueKind != JsonValueKind.String)
            throw InputError("#/url");
        var rawUrl = urlEl.GetString()?.Trim() ?? "";
        if (rawUrl.Length is 0 or > 2048 || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var parsedUri))
            throw InputError("#/url");
        if (!string.IsNullOrEmpty(parsedUri.Fragment) || ConnectorRegistry.HasUserInfo(parsedUri))
            throw InputError("#/url");

        var baseUriBuilder = new UriBuilder(parsedUri) { Query = "", Fragment = "" };
        var cleanBaseUrl = baseUriBuilder.Uri.GetLeftPart(UriPartial.Path);

        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        var sanitizedQuery = new Dictionary<string, string>(StringComparer.Ordinal);

        if (!string.IsNullOrEmpty(parsedUri.Query))
        {
            var querySpan = parsedUri.Query.TrimStart('?');
            foreach (var segment in querySpan.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                if (sanitizedQuery.Count >= 32) throw InputError("#/url");
                var parts = segment.Split('=', 2);
                var qKey = Uri.UnescapeDataString(parts[0]).Trim();
                var qVal = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "";
                if (string.IsNullOrEmpty(qKey) || qKey.Length > 128) throw InputError("#/url");

                if (IsSensitiveKey(qKey) && qVal.Length > 0)
                {
                    var secretKey = "QUERY:" + qKey;
                    secrets[secretKey] = ResolveSubmittedSecret(qVal, secretKey, existingSecrets);
                    sanitizedQuery[qKey] = SecretPrefix + secretKey + "}";
                }
                else
                {
                    sanitizedQuery[qKey] = qVal;
                }
            }
        }

        var transportType = "streamableHttp";
        if (serverObj.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String)
        {
            var rawType = typeEl.GetString()?.Trim() ?? "";
            if (rawType.Equals("sse", StringComparison.OrdinalIgnoreCase))
                transportType = "sse";
            else
                transportType = "streamableHttp";
        }

        var sanitizedHeaders = new Dictionary<string, string>(StringComparer.Ordinal);
        if (serverObj.TryGetProperty("headers", out var headersEl) && headersEl.ValueKind != JsonValueKind.Null)
        {
            if (headersEl.ValueKind != JsonValueKind.Object)
                throw InputError("#/headers");

            foreach (var prop in headersEl.EnumerateObject())
            {
                if (sanitizedHeaders.Count >= 32) throw InputError("#/headers");
                var hName = prop.Name.Trim();
                if (!OrgConsoleMcpServices.IsValidHeaderName(hName) || prop.Value.ValueKind != JsonValueKind.String)
                    throw InputError("#/headers");

                var hVal = prop.Value.GetString() ?? "";
                if (hVal.Length > 4096 || hVal.Any(char.IsControl))
                    throw InputError("#/headers");

                if (IsSensitiveHeader(hName) && hVal.Length > 0)
                {
                    var secretKey = "HEADER:" + hName;
                    secrets[secretKey] = ResolveSubmittedSecret(hVal, secretKey, existingSecrets);
                    sanitizedHeaders[hName] = SecretPrefix + secretKey + "}";
                }
                else
                {
                    sanitizedHeaders[hName] = hVal;
                }
            }
        }

        var stored = new StoredMcpConfig(
            ServerKey: string.IsNullOrWhiteSpace(serverKey) ? derivedId : serverKey,
            TransportType: transportType,
            Headers: sanitizedHeaders.Count > 0 ? sanitizedHeaders : null,
            QueryParams: sanitizedQuery.Count > 0 ? sanitizedQuery : null);

        return new ParsedMcpConfigResult(derivedId, "http", cleanBaseUrl, stored, secrets);
    }

    internal static string RenderMaskedMcpServersJson(string connectorId, string installKind, string resourceUrl, StoredMcpConfig config)
    {
        var key = string.IsNullOrWhiteSpace(config.ServerKey) ? connectorId : config.ServerKey;
        if (installKind is "npx" or "uvx")
        {
            var maskedEnv = new Dictionary<string, string>(StringComparer.Ordinal);
            if (config.Env is not null)
            {
                foreach (var (k, v) in config.Env)
                    maskedEnv[k] = IsSecretPlaceholder(v) ? MaskPlaceholder : v;
            }
            var payload = new Dictionary<string, object?>
            {
                ["mcpServers"] = new Dictionary<string, object?>
                {
                    [key] = new Dictionary<string, object?>
                    {
                        ["command"] = config.Command ?? installKind,
                        ["args"] = config.Args ?? [],
                        ["env"] = maskedEnv
                    }
                }
            };
            return JsonSerializer.Serialize(payload, PrettyMaskJson);
        }

        var displayUrl = resourceUrl;
        if (config.QueryParams is { Count: > 0 })
        {
            var pairs = config.QueryParams.Select(kv =>
                $"{Uri.EscapeDataString(kv.Key)}={(IsSecretPlaceholder(kv.Value) ? MaskPlaceholder : Uri.EscapeDataString(kv.Value))}");
            displayUrl = $"{resourceUrl}?{string.Join("&", pairs)}";
        }

        var serverEntry = new Dictionary<string, object?>
        {
            ["url"] = displayUrl,
            ["type"] = string.IsNullOrWhiteSpace(config.TransportType) ? "streamableHttp" : config.TransportType
        };

        if (config.Headers is { Count: > 0 })
        {
            var maskedHeaders = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (k, v) in config.Headers)
                maskedHeaders[k] = IsSecretPlaceholder(v) ? MaskPlaceholder : v;
            serverEntry["headers"] = maskedHeaders;
        }

        var httpPayload = new Dictionary<string, object?>
        {
            ["mcpServers"] = new Dictionary<string, object?> { [key] = serverEntry }
        };
        return JsonSerializer.Serialize(httpPayload, PrettyMaskJson);
    }

    internal static Uri BuildOutboundHttpUri(Uri baseResourceUri, StoredMcpConfig config, IReadOnlyDictionary<string, string> secrets)
    {
        if (config.QueryParams is not { Count: > 0 })
            return baseResourceUri;

        var pairs = new List<string>(config.QueryParams.Count);
        foreach (var (k, v) in config.QueryParams)
        {
            var resolved = ResolvePlaceholder(v, secrets);
            pairs.Add($"{Uri.EscapeDataString(k)}={Uri.EscapeDataString(resolved)}");
        }
        var builder = new UriBuilder(baseResourceUri) { Query = string.Join("&", pairs) };
        return builder.Uri;
    }

    internal static Dictionary<string, string> ResolveOutboundHeaders(StoredMcpConfig config, IReadOnlyDictionary<string, string> secrets)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (config.Headers is null) return result;
        foreach (var (k, v) in config.Headers)
            result[k] = ResolvePlaceholder(v, secrets);
        return result;
    }

    internal static Dictionary<string, string> ResolveStdioEnv(StoredMcpConfig config, IReadOnlyDictionary<string, string> secrets)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (config.Env is null) return result;
        foreach (var (k, v) in config.Env)
            result[k] = ResolvePlaceholder(v, secrets);
        return result;
    }

    internal static bool IsSecretPlaceholder(string? value) =>
        value is not null && value.StartsWith(SecretPrefix, StringComparison.Ordinal) && value.EndsWith('}');

    private static string ResolvePlaceholder(string template, IReadOnlyDictionary<string, string> secrets)
    {
        if (!IsSecretPlaceholder(template)) return template;
        var secretKey = template[SecretPrefix.Length..^1];
        return secrets.TryGetValue(secretKey, out var secretVal) ? secretVal : "";
    }

    private static string ResolveSubmittedSecret(
        string submitted,
        string secretKey,
        IReadOnlyDictionary<string, string>? existingSecrets)
    {
        var trimmed = submitted.Trim();
        if ((trimmed == MaskPlaceholder || trimmed == "Bearer " + MaskPlaceholder) &&
            existingSecrets is not null &&
            existingSecrets.TryGetValue(secretKey, out var previous) &&
            !string.IsNullOrEmpty(previous))
        {
            return previous;
        }
        if (trimmed == MaskPlaceholder)
            throw InputError("#/secret");
        return submitted;
    }

    private static bool IsSensitiveKey(string key)
    {
        var lower = key.ToLowerInvariant();
        return lower is "key" or "apikey" or "api_key" or "token" or "access_token" or "secret" or "password" or "auth" or "sig" or "signature"
            || lower.Contains("key", StringComparison.Ordinal)
            || lower.Contains("token", StringComparison.Ordinal)
            || lower.Contains("secret", StringComparison.Ordinal);
    }

    private static bool IsSensitiveHeader(string headerName)
    {
        var lower = headerName.ToLowerInvariant();
        return lower is "authorization" or "proxy-authorization" or "cookie"
            || lower.Contains("key", StringComparison.Ordinal)
            || lower.Contains("token", StringComparison.Ordinal)
            || lower.Contains("secret", StringComparison.Ordinal)
            || lower.Contains("auth", StringComparison.Ordinal);
    }

    private static ErrorException InputError(string pointer) =>
        new(new Error(PlatformErrors.InputInvalid) { Pointer = pointer });
}
