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
                kind = serverObj.TryGetProperty("url", out _) || serverObj.TryGetProperty("serverUrl", out _)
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
        if ((!serverObj.TryGetProperty("url", out var urlEl) && !serverObj.TryGetProperty("serverUrl", out urlEl)) ||
            urlEl.ValueKind != JsonValueKind.String)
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

    internal static string NormalizeAnyMcpInputToJson(string? rawInput, string? preferredKey = null)
    {
        var trimmed = rawInput?.Trim() ?? "";
        if (trimmed.Length is 0 or > 65536)
            throw InputError("#/rawInput");

        // 1. JSON 输入（支持标准 mcpServers 或单个服务对象，自动将 serverUrl 规范为 url）
        if (trimmed.StartsWith('{'))
        {
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(trimmed, new JsonDocumentOptions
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

                if (root.TryGetProperty("mcpServers", out _))
                    return trimmed;

                if (root.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String)
                {
                    var key = !string.IsNullOrWhiteSpace(preferredKey) ? preferredKey.Trim() : DeriveKeyFromUrl(uEl.GetString() ?? "");
                    return BuildSingleHttpServerJson(key, uEl.GetString() ?? "");
                }
                if (root.TryGetProperty("serverUrl", out var suEl) && suEl.ValueKind == JsonValueKind.String)
                {
                    var key = !string.IsNullOrWhiteSpace(preferredKey) ? preferredKey.Trim() : DeriveKeyFromUrl(suEl.GetString() ?? "");
                    return BuildSingleHttpServerJson(key, suEl.GetString() ?? "");
                }
                if (root.TryGetProperty("command", out var cEl) && cEl.ValueKind == JsonValueKind.String)
                {
                    var key = !string.IsNullOrWhiteSpace(preferredKey) ? preferredKey.Trim() : "custom-mcp";
                    var wrapped = new Dictionary<string, object?>
                    {
                        ["mcpServers"] = new Dictionary<string, JsonElement> { [key] = root }
                    };
                    return JsonSerializer.Serialize(wrapped, PrettyMaskJson);
                }
            }
            throw InputError("#/mcpServersJson");
        }

        // 2. 单行 HTTP/HTTPS 地址（例如 https://mcp.notion.com/mcp）
        if ((trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) &&
            !trimmed.Any(char.IsWhiteSpace) &&
            Uri.TryCreate(trimmed, UriKind.Absolute, out _))
        {
            var key = !string.IsNullOrWhiteSpace(preferredKey) ? preferredKey.Trim() : DeriveKeyFromUrl(trimmed);
            return BuildSingleHttpServerJson(key, trimmed);
        }

        // 3. TOML 配置片段（例如 [mcp_servers.notion]\nurl = "https://mcp.notion.com/mcp"）
        var tomlHeader = Regex.Match(trimmed, @"\[mcp_servers\.([A-Za-z0-9_-]+)\]", RegexOptions.CultureInvariant);
        var tomlUrl = Regex.Match(trimmed, @"url\s*=\s*[""']([^""']+)[""']", RegexOptions.CultureInvariant);
        if (tomlUrl.Success && Uri.TryCreate(tomlUrl.Groups[1].Value.Trim(), UriKind.Absolute, out _))
        {
            var urlVal = tomlUrl.Groups[1].Value.Trim();
            var key = !string.IsNullOrWhiteSpace(preferredKey)
                ? preferredKey.Trim()
                : (tomlHeader.Success ? NormalizeConnectorId(tomlHeader.Groups[1].Value) : DeriveKeyFromUrl(urlVal));
            return BuildSingleHttpServerJson(string.IsNullOrEmpty(key) ? DeriveKeyFromUrl(urlVal) : key, urlVal);
        }

        // 4. 命令行片段（例如 mcp add --transport http notion https://mcp.notion.com/mcp 或 npx -y @scope/pkg）
        var tokens = SplitCliTokens(trimmed);
        if (tokens.Count > 0)
        {
            var urlToken = tokens.LastOrDefault(t =>
                (t.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                 t.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) &&
                Uri.TryCreate(t, UriKind.Absolute, out _));
            if (urlToken is not null)
            {
                var urlIdx = tokens.LastIndexOf(urlToken);
                string? candidateName = null;
                for (var i = urlIdx - 1; i >= 0; i--)
                {
                    var prev = tokens[i];
                    if (prev.StartsWith('-') || prev is "http" or "sse" or "add" or "mcp") continue;
                    if (i > 0 && tokens[i - 1] is "--transport" or "-t" or "--scope" or "-s") continue;
                    candidateName = NormalizeConnectorId(prev);
                    if (!string.IsNullOrEmpty(candidateName)) break;
                }
                var key = !string.IsNullOrWhiteSpace(preferredKey)
                    ? preferredKey.Trim()
                    : (!string.IsNullOrEmpty(candidateName) ? candidateName : DeriveKeyFromUrl(urlToken));
                return BuildSingleHttpServerJson(key, urlToken);
            }

            var cmdIdx = tokens.FindIndex(t => t is "npx" or "uvx");
            if (cmdIdx >= 0 && cmdIdx + 1 < tokens.Count)
            {
                var cmd = tokens[cmdIdx];
                var args = tokens.Skip(cmdIdx + 1).ToArray();
                var pkgToken = args.FirstOrDefault(a => !a.StartsWith('-')) ?? "custom-pkg";
                var cleanPkg = pkgToken.Split('/').Last().Split('@')[0];
                var key = !string.IsNullOrWhiteSpace(preferredKey)
                    ? preferredKey.Trim()
                    : (NormalizeConnectorId(cleanPkg) is { Length: > 0 } k ? k : "stdio-mcp");
                var stdioPayload = new Dictionary<string, object?>
                {
                    ["mcpServers"] = new Dictionary<string, object?>
                    {
                        [key] = new Dictionary<string, object?>
                        {
                            ["command"] = cmd,
                            ["args"] = args
                        }
                    }
                };
                return JsonSerializer.Serialize(stdioPayload, PrettyMaskJson);
            }
        }

        throw InputError("#/rawInput");
    }

    internal static string DeriveKeyFromUrl(string rawUrl)
    {
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
            return "remote-mcp";

        var host = uri.IdnHost.ToLowerInvariant();
        if (host.Contains("notion.", StringComparison.Ordinal)) return "notion";
        if (host.Contains("github", StringComparison.Ordinal)) return "github";
        if (host.Contains("linear.", StringComparison.Ordinal)) return "linear";
        if (host.Contains("figma.", StringComparison.Ordinal)) return "figma";
        if (host.Contains("sentry.", StringComparison.Ordinal)) return "sentry";
        if (host.Contains("atlassian.", StringComparison.Ordinal)) return "atlassian";

        if (IPAddressCheck(host))
        {
            var pathSeg = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(s => !s.Equals("mcp", StringComparison.OrdinalIgnoreCase) && !s.Equals("sse", StringComparison.OrdinalIgnoreCase));
            var fromPath = NormalizeConnectorId(pathSeg);
            return string.IsNullOrEmpty(fromPath) ? "internal-mcp" : fromPath;
        }

        var labels = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        foreach (var label in labels)
        {
            if (label is "mcp" or "api" or "www" or "app" or "cloud" or "com" or "cn" or "net" or "org" or "io" or "dev" or "internal")
                continue;
            var candidate = NormalizeConnectorId(label);
            if (!string.IsNullOrEmpty(candidate) && candidate.Length >= 2)
                return candidate;
        }
        return "remote-mcp";

        static bool IPAddressCheck(string h) => System.Net.IPAddress.TryParse(h.Trim('[', ']'), out _);
    }

    private static string BuildSingleHttpServerJson(string key, string url)
    {
        var safeKey = NormalizeConnectorId(key);
        if (string.IsNullOrEmpty(safeKey)) safeKey = "remote-mcp";
        var payload = new Dictionary<string, object?>
        {
            ["mcpServers"] = new Dictionary<string, object?>
            {
                [safeKey] = new Dictionary<string, object?>
                {
                    ["url"] = url,
                    ["type"] = url.EndsWith("/sse", StringComparison.OrdinalIgnoreCase) ? "sse" : "streamableHttp"
                }
            }
        };
        return JsonSerializer.Serialize(payload, PrettyMaskJson);
    }

    private static List<string> SplitCliTokens(string input)
    {
        var list = new List<string>();
        var current = new StringBuilder();
        char quote = '\0';
        foreach (var ch in input)
        {
            if (quote != '\0')
            {
                if (ch == quote) quote = '\0';
                else current.Append(ch);
            }
            else if (ch is '\'' or '"')
            {
                quote = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    list.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }
        if (current.Length > 0) list.Add(current.ToString());
        return list;
    }

    private static ErrorException InputError(string pointer) =>
        new(new Error(PlatformErrors.InputInvalid) { Pointer = pointer });
}
