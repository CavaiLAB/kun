using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kun.Errors;

namespace Kun.Identity.Server;

internal sealed record ApiMcpParamDefinition(
    string Name,
    string In,
    string Type,
    bool Required,
    string Description);

internal sealed record ApiMcpToolDefinition(
    bool Enabled,
    string Name,
    string Description,
    string Method,
    string Path,
    bool ConfirmRequired,
    string? ResponseJsonPath,
    int MaxResponseBytes,
    IReadOnlyList<ApiMcpParamDefinition> Parameters);

internal sealed record ApiMcpSpec(
    string BaseUrl = "",
    string AuthType = "none",
    string? AuthHeaderName = null,
    string? AuthQueryName = null,
    string? AuthPrefix = null,
    IReadOnlyList<ApiMcpToolDefinition>? Tools = null);

internal sealed record ApiMcpParseInput(
    string? Content,
    string? Format = null);

internal sealed record ApiMcpParseResultView(
    string SourceFormat,
    string? SuggestedName,
    string? SuggestedBaseUrl,
    string SuggestedAuthType,
    string? SuggestedAuthHeaderName,
    string? SuggestedAuthQueryName,
    IReadOnlyList<ApiMcpToolDefinition> Tools);

internal sealed record ApiMcpTestCallInput(
    string ToolName,
    JsonElement? Arguments = null,
    ApiMcpSpec? DraftSpec = null,
    string? DraftSecret = null,
    IReadOnlyList<string>? AllowedInternalIps = null);

internal sealed record ApiMcpTestCallResultView(
    int HttpStatus,
    bool IsError,
    long DurationMs,
    string RequestMethod,
    string RequestPath,
    string OutputText);

/// <summary>
/// 进程内零容器开销的 HTTP API 转 MCP 虚拟协议引擎：
/// 支持从 OpenAPI 3.x / Swagger 2.0 或 <c>curl</c> 命令导入接口定义，并在内存中直接响应 MCP JSON-RPC
/// （<c>initialize</c> / <c>tools/list</c> / <c>tools/call</c>），经 <see cref="ConnectorEgress"/> 受控出网调用存量 REST 接口。
/// </summary>
internal static partial class HttpApiToMcpEngine
{
    private const int DefaultMaxResponseBytes = 32 * 1024;
    private const int HardMaxResponseBytes = 256 * 1024;

    private static readonly HashSet<string> SupportedMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "GET", "POST", "PUT", "DELETE", "PATCH"
    };

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_-]{0,63}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ToolNameRegex();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_.-]{0,63}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ParamNameRegex();

    [GeneratedRegex(@"\{([A-Za-z_][A-Za-z0-9_.-]{0,63})\}", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PathPlaceholderRegex();

    internal static bool IsWriteMethod(string? method) =>
        method is not null && !method.Equals("GET", StringComparison.OrdinalIgnoreCase);

    internal static ApiMcpSpec ParseStoredSpec(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return JsonSerializer.Deserialize<ApiMcpSpec>(json, OrgConsoleService.Json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    internal static ApiMcpSpec ValidateAndNormalizeSpec(
        ApiMcpSpec? raw,
        bool allowLoopbackHttp,
        ConnectorAddressPolicy addressPolicy)
    {
        if (raw is null) throw InputError("#/apiSpec");
        var baseUrl = raw.BaseUrl?.Trim().TrimEnd('/') ?? "";
        if (!ConnectorRegistry.TryValidateManagedUrl(baseUrl, allowLoopbackHttp, addressPolicy, out _))
            throw InputError("#/apiSpec/baseUrl");

        var authType = (raw.AuthType?.Trim().ToLowerInvariant() ?? "none") switch
        {
            "none" => "none",
            "bearer" => "bearer",
            "api_key_header" => "api_key_header",
            "api_key_query" => "api_key_query",
            "basic" => "basic",
            _ => throw InputError("#/apiSpec/authType")
        };

        string? authHeader = null, authQuery = null, authPrefix = null;
        if (authType == "api_key_header")
        {
            authHeader = string.IsNullOrWhiteSpace(raw.AuthHeaderName) ? "X-Api-Key" : raw.AuthHeaderName.Trim();
            if (!OrgConsoleMcpServices.IsValidHeaderName(authHeader))
                throw InputError("#/apiSpec/authHeaderName");
            authPrefix = raw.AuthPrefix ?? "";
            if (authPrefix.Length > 32 || authPrefix.Any(char.IsControl))
                throw InputError("#/apiSpec/authPrefix");
        }
        else if (authType == "api_key_query")
        {
            authQuery = string.IsNullOrWhiteSpace(raw.AuthQueryName) ? "api_key" : raw.AuthQueryName.Trim();
            if (!ParamNameRegex().IsMatch(authQuery))
                throw InputError("#/apiSpec/authQueryName");
        }

        if (raw.Tools is not { Count: > 0 } rawTools || rawTools.Count > 128)
            throw InputError("#/apiSpec/tools");

        var tools = new List<ApiMcpToolDefinition>(rawTools.Count);
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in rawTools)
        {
            var name = t.Name?.Trim() ?? "";
            if (!ToolNameRegex().IsMatch(name) || !seenNames.Add(name))
                throw InputError("#/apiSpec/tools/name");

            var method = t.Method?.Trim().ToUpperInvariant() ?? "";
            if (!SupportedMethods.Contains(method))
                throw InputError("#/apiSpec/tools/method");

            var path = t.Path?.Trim() ?? "";
            if (string.IsNullOrEmpty(path)) path = "/";
            if (!path.StartsWith('/') || path.Length > 512 || path.Contains('?') || path.Contains('#') || path.Contains("..", StringComparison.Ordinal))
                throw InputError("#/apiSpec/tools/path");

            var desc = string.IsNullOrWhiteSpace(t.Description) ? $"{method} {path}" : t.Description.Trim();
            if (desc.Length > 1024) desc = desc[..1024];

            var maxBytes = t.MaxResponseBytes <= 0
                ? DefaultMaxResponseBytes
                : Math.Clamp(t.MaxResponseBytes, 1024, HardMaxResponseBytes);

            var jsonPath = string.IsNullOrWhiteSpace(t.ResponseJsonPath) ? null : t.ResponseJsonPath.Trim();
            if (jsonPath is not null && (jsonPath.Length > 128 || jsonPath.Any(char.IsControl)))
                throw InputError("#/apiSpec/tools/responseJsonPath");

            var normalizedParams = new List<ApiMcpParamDefinition>();
            var seenParams = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in t.Parameters ?? [])
            {
                var pName = p.Name?.Trim() ?? "";
                if (!ParamNameRegex().IsMatch(pName) || !seenParams.Add(pName))
                    throw InputError("#/apiSpec/tools/parameters");
                var pIn = (p.In?.Trim().ToLowerInvariant() ?? "query") switch
                {
                    "path" => "path",
                    "query" => "query",
                    "header" => "header",
                    "body" => "body",
                    _ => throw InputError("#/apiSpec/tools/parameters")
                };
                if (pIn == "header" && !OrgConsoleMcpServices.IsValidHeaderName(pName))
                    throw InputError("#/apiSpec/tools/parameters");

                var pType = NormalizeSchemaType(p.Type);
                var pDesc = string.IsNullOrWhiteSpace(p.Description) ? "" : p.Description.Trim();
                if (pDesc.Length > 512) pDesc = pDesc[..512];
                normalizedParams.Add(new ApiMcpParamDefinition(pName, pIn, pType, pIn == "path" || p.Required, pDesc));
            }

            // 自动补齐路径模板中的占位参数，防止遗漏导致调用失败
            foreach (Match m in PathPlaceholderRegex().Matches(path))
            {
                var ph = m.Groups[1].Value;
                if (seenParams.Add(ph))
                    normalizedParams.Insert(0, new ApiMcpParamDefinition(ph, "path", "string", true, $"路径参数 {ph}"));
            }

            tools.Add(new ApiMcpToolDefinition(
                Enabled: t.Enabled,
                Name: name,
                Description: desc,
                Method: method,
                Path: path,
                ConfirmRequired: t.ConfirmRequired,
                ResponseJsonPath: jsonPath,
                MaxResponseBytes: maxBytes,
                Parameters: normalizedParams));
        }

        if (!tools.Any(t => t.Enabled))
            throw InputError("#/apiSpec/tools");

        return new ApiMcpSpec(baseUrl, authType, authHeader, authQuery, authPrefix, tools);
    }

    internal static List<McpToolPolicyView> BuildMcpToolPolicies(ApiMcpSpec spec)
    {
        var result = new List<McpToolPolicyView>();
        foreach (var tool in spec.Tools ?? [])
        {
            if (!tool.Enabled) continue;
            var props = new Dictionary<string, object>(StringComparer.Ordinal);
            var required = new List<string>();
            foreach (var p in tool.Parameters)
            {
                var propObj = new Dictionary<string, object>(StringComparer.Ordinal) { ["type"] = p.Type };
                if (!string.IsNullOrWhiteSpace(p.Description))
                    propObj["description"] = p.Description;
                props[p.Name] = propObj;
                if (p.Required) required.Add(p.Name);
            }

            var schemaObj = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["type"] = "object",
                ["properties"] = props
            };
            if (required.Count > 0)
                schemaObj["required"] = required;

            var schemaElement = JsonSerializer.SerializeToElement(schemaObj, OrgConsoleService.Json);
            result.Add(new McpToolPolicyView(
                Name: tool.Name,
                Description: tool.Description,
                InputSchema: schemaElement,
                UiResourceUri: null,
                Visibility: ["model"],
                ModelEnabled: true,
                AppAllowed: false,
                ConfirmRequired: tool.ConfirmRequired));
        }
        return result;
    }

    internal static ApiMcpParseResultView ParseExternalDefinition(ApiMcpParseInput input)
    {
        var content = input?.Content?.Trim() ?? "";
        if (string.IsNullOrEmpty(content) || content.Length > 512 * 1024)
            throw InputError("#/content");

        var fmt = input?.Format?.Trim().ToLowerInvariant();
        if (fmt == "curl" || (fmt != "openapi" && content.StartsWith("curl", StringComparison.OrdinalIgnoreCase) &&
            (content.Length == 4 || char.IsWhiteSpace(content[4]))))
        {
            return ParseCurlCommand(content);
        }
        return ParseOpenApiJson(content);
    }

    private static ApiMcpParseResultView ParseOpenApiJson(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 32
            });
        }
        catch (JsonException)
        {
            throw InputError("#/content");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw InputError("#/content");

            string? title = null;
            if (root.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object &&
                info.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String)
            {
                title = titleEl.GetString()?.Trim();
            }

            string? baseUrl = null;
            if (root.TryGetProperty("servers", out var servers) && servers.ValueKind == JsonValueKind.Array)
            {
                foreach (var srv in servers.EnumerateArray())
                {
                    if (srv.ValueKind == JsonValueKind.Object && srv.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
                    {
                        var candidate = u.GetString()?.Trim().TrimEnd('/');
                        if (!string.IsNullOrEmpty(candidate) && Uri.TryCreate(candidate, UriKind.Absolute, out var abs))
                        {
                            baseUrl = new UriBuilder(abs) { Query = "", Fragment = "" }.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
                            break;
                        }
                    }
                }
            }
            else if (root.TryGetProperty("host", out var hostEl) && hostEl.ValueKind == JsonValueKind.String)
            {
                var scheme = "https";
                if (root.TryGetProperty("schemes", out var schemesEl) && schemesEl.ValueKind == JsonValueKind.Array)
                {
                    var firstScheme = schemesEl.EnumerateArray().FirstOrDefault();
                    if (firstScheme.ValueKind == JsonValueKind.String && firstScheme.GetString() is { Length: > 0 } s)
                        scheme = s;
                }
                var basePath = root.TryGetProperty("basePath", out var bp) && bp.ValueKind == JsonValueKind.String
                    ? bp.GetString()?.Trim() ?? ""
                    : "";
                baseUrl = $"{scheme}://{hostEl.GetString()?.Trim()}{(basePath == "/" ? "" : basePath.TrimEnd('/'))}";
            }

            var (authType, authHeader, authQuery) = DetectOpenApiAuth(root);

            if (!root.TryGetProperty("paths", out var pathsEl) || pathsEl.ValueKind != JsonValueKind.Object)
                throw InputError("#/paths");

            var tools = new List<ApiMcpToolDefinition>();
            var usedNames = new HashSet<string>(StringComparer.Ordinal);

            foreach (var pathProp in pathsEl.EnumerateObject())
            {
                if (tools.Count >= 128) break;
                var rawPath = pathProp.Name.Split('?', 2)[0].Trim();
                if (!rawPath.StartsWith('/')) rawPath = "/" + rawPath;
                if (pathProp.Value.ValueKind != JsonValueKind.Object) continue;

                var pathLevelParams = ReadOpenApiParameters(root, pathProp.Value);
                foreach (var opProp in pathProp.Value.EnumerateObject())
                {
                    if (tools.Count >= 128) break;
                    var methodUpper = opProp.Name.ToUpperInvariant();
                    if (!SupportedMethods.Contains(methodUpper) || opProp.Value.ValueKind != JsonValueKind.Object)
                        continue;

                    var op = opProp.Value;
                    var opId = op.TryGetProperty("operationId", out var opIdEl) && opIdEl.ValueKind == JsonValueKind.String
                        ? opIdEl.GetString()
                        : null;
                    var toolName = MakeUniqueToolName(DeriveToolName(opId, methodUpper, rawPath), usedNames);

                    var summary = op.TryGetProperty("summary", out var sumEl) && sumEl.ValueKind == JsonValueKind.String
                        ? sumEl.GetString()?.Trim()
                        : null;
                    var description = op.TryGetProperty("description", out var descEl) && descEl.ValueKind == JsonValueKind.String
                        ? descEl.GetString()?.Trim()
                        : null;
                    var finalDesc = !string.IsNullOrWhiteSpace(summary)
                        ? summary!
                        : (!string.IsNullOrWhiteSpace(description) ? description! : $"{methodUpper} {rawPath}");
                    if (finalDesc.Length > 512) finalDesc = finalDesc[..512];

                    var mergedParams = new Dictionary<string, ApiMcpParamDefinition>(StringComparer.Ordinal);
                    foreach (var p in pathLevelParams) mergedParams[p.Name] = p;
                    foreach (var p in ReadOpenApiParameters(root, op)) mergedParams[p.Name] = p;
                    foreach (var p in ReadOpenApiRequestBody(root, op))
                    {
                        if (!mergedParams.ContainsKey(p.Name))
                            mergedParams[p.Name] = p;
                    }
                    foreach (Match m in PathPlaceholderRegex().Matches(rawPath))
                    {
                        var ph = m.Groups[1].Value;
                        if (!mergedParams.ContainsKey(ph))
                            mergedParams[ph] = new ApiMcpParamDefinition(ph, "path", "string", true, $"路径参数 {ph}");
                    }

                    tools.Add(new ApiMcpToolDefinition(
                        Enabled: true,
                        Name: toolName,
                        Description: finalDesc,
                        Method: methodUpper,
                        Path: rawPath,
                        ConfirmRequired: IsWriteMethod(methodUpper),
                        ResponseJsonPath: null,
                        MaxResponseBytes: DefaultMaxResponseBytes,
                        Parameters: [.. mergedParams.Values]));
                }
            }

            if (tools.Count == 0)
                throw InputError("#/paths");

            return new ApiMcpParseResultView(
                SourceFormat: "openapi",
                SuggestedName: title,
                SuggestedBaseUrl: baseUrl,
                SuggestedAuthType: authType,
                SuggestedAuthHeaderName: authHeader,
                SuggestedAuthQueryName: authQuery,
                Tools: tools);
        }
    }

    private static (string AuthType, string? HeaderName, string? QueryName) DetectOpenApiAuth(JsonElement root)
    {
        JsonElement schemes = default;
        var found = (root.TryGetProperty("components", out var comp) && comp.ValueKind == JsonValueKind.Object &&
                     comp.TryGetProperty("securitySchemes", out schemes) && schemes.ValueKind == JsonValueKind.Object) ||
                    (root.TryGetProperty("securityDefinitions", out schemes) && schemes.ValueKind == JsonValueKind.Object);
        if (!found) return ("none", null, null);

        foreach (var prop in schemes.EnumerateObject())
        {
            var s = prop.Value;
            if (s.ValueKind != JsonValueKind.Object) continue;
            var type = s.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()?.ToLowerInvariant() : "";
            if (type == "http")
            {
                var scheme = s.TryGetProperty("scheme", out var sc) && sc.ValueKind == JsonValueKind.String ? sc.GetString()?.ToLowerInvariant() : "";
                if (scheme == "basic") return ("basic", null, null);
                return ("bearer", null, null);
            }
            if (type == "basic") return ("basic", null, null);
            if (type == "apikey")
            {
                var loc = s.TryGetProperty("in", out var inEl) && inEl.ValueKind == JsonValueKind.String ? inEl.GetString()?.ToLowerInvariant() : "header";
                var name = s.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString()?.Trim() : null;
                return loc == "query"
                    ? ("api_key_query", null, string.IsNullOrWhiteSpace(name) ? "api_key" : name)
                    : ("api_key_header", string.IsNullOrWhiteSpace(name) ? "X-Api-Key" : name, null);
            }
        }
        return ("none", null, null);
    }

    private static List<ApiMcpParamDefinition> ReadOpenApiParameters(JsonElement root, JsonElement container)
    {
        var list = new List<ApiMcpParamDefinition>();
        if (!container.TryGetProperty("parameters", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var item in arr.EnumerateArray())
        {
            var resolved = ResolveRef(root, item, 0);
            if (resolved.ValueKind != JsonValueKind.Object) continue;
            var loc = resolved.TryGetProperty("in", out var inEl) && inEl.ValueKind == JsonValueKind.String
                ? inEl.GetString()?.Trim().ToLowerInvariant() ?? ""
                : "";
            if (loc == "body" && resolved.TryGetProperty("schema", out var swaggerBodySchema))
            {
                list.AddRange(ExtractBodyProperties(root, swaggerBodySchema));
                continue;
            }
            if (loc is not ("path" or "query" or "header")) continue;

            var name = resolved.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String
                ? nEl.GetString()?.Trim() ?? ""
                : "";
            if (!ParamNameRegex().IsMatch(name)) continue;

            var req = loc == "path" || (resolved.TryGetProperty("required", out var reqEl) && reqEl.ValueKind == JsonValueKind.True);
            var desc = resolved.TryGetProperty("description", out var dEl) && dEl.ValueKind == JsonValueKind.String
                ? dEl.GetString()?.Trim() ?? ""
                : "";

            var type = "string";
            if (resolved.TryGetProperty("schema", out var schemaEl))
            {
                var resolvedSchema = ResolveRef(root, schemaEl, 0);
                if (resolvedSchema.ValueKind == JsonValueKind.Object && resolvedSchema.TryGetProperty("type", out var st) && st.ValueKind == JsonValueKind.String)
                    type = NormalizeSchemaType(st.GetString());
            }
            else if (resolved.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String)
            {
                type = NormalizeSchemaType(tEl.GetString());
            }

            list.Add(new ApiMcpParamDefinition(name, loc, type, req, desc));
        }
        return list;
    }

    private static List<ApiMcpParamDefinition> ReadOpenApiRequestBody(JsonElement root, JsonElement op)
    {
        if (!op.TryGetProperty("requestBody", out var rb)) return [];
        var resolvedRb = ResolveRef(root, rb, 0);
        if (resolvedRb.ValueKind != JsonValueKind.Object ||
            !resolvedRb.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        foreach (var media in content.EnumerateObject())
        {
            if (!media.Name.Contains("json", StringComparison.OrdinalIgnoreCase) || media.Value.ValueKind != JsonValueKind.Object)
                continue;
            if (media.Value.TryGetProperty("schema", out var schema))
                return ExtractBodyProperties(root, schema);
        }
        return [];
    }

    private static List<ApiMcpParamDefinition> ExtractBodyProperties(JsonElement root, JsonElement schemaEl)
    {
        var resolved = ResolveRef(root, schemaEl, 0);
        if (resolved.ValueKind != JsonValueKind.Object) return [];

        var requiredSet = new HashSet<string>(StringComparer.Ordinal);
        if (resolved.TryGetProperty("required", out var reqArr) && reqArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in reqArr.EnumerateArray())
                if (r.ValueKind == JsonValueKind.String && r.GetString() is { } rs) requiredSet.Add(rs);
        }

        var list = new List<ApiMcpParamDefinition>();
        if (resolved.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in props.EnumerateObject())
            {
                if (!ParamNameRegex().IsMatch(prop.Name)) continue;
                var pVal = ResolveRef(root, prop.Value, 1);
                var pType = pVal.ValueKind == JsonValueKind.Object && pVal.TryGetProperty("type", out var pt) && pt.ValueKind == JsonValueKind.String
                    ? NormalizeSchemaType(pt.GetString())
                    : "string";
                var pDesc = pVal.ValueKind == JsonValueKind.Object && pVal.TryGetProperty("description", out var pd) && pd.ValueKind == JsonValueKind.String
                    ? pd.GetString()?.Trim() ?? ""
                    : "";
                list.Add(new ApiMcpParamDefinition(prop.Name, "body", pType, requiredSet.Contains(prop.Name), pDesc));
            }
        }
        return list;
    }

    private static JsonElement ResolveRef(JsonElement root, JsonElement element, int depth)
    {
        if (depth > 5 || element.ValueKind != JsonValueKind.Object) return element;
        if (!element.TryGetProperty("$ref", out var refEl) || refEl.ValueKind != JsonValueKind.String)
            return element;

        var refStr = refEl.GetString() ?? "";
        if (!refStr.StartsWith("#/", StringComparison.Ordinal)) return element;

        var current = root;
        foreach (var part in refStr[2..].Split('/'))
        {
            var key = part.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(key, out var next))
                return element;
            current = next;
        }
        return ResolveRef(root, current, depth + 1);
    }

    private static ApiMcpParseResultView ParseCurlCommand(string curlText)
    {
        var normalized = curlText.Replace("\\\r\n", " ", StringComparison.Ordinal).Replace("\\\n", " ", StringComparison.Ordinal);
        var tokens = TokenizeCommandLine(normalized);
        if (tokens.Count < 2) throw InputError("#/content");

        string? method = null;
        string? rawUrl = null;
        string? bodyJson = null;
        var authType = "none";
        string? authHeader = null;
        var extraHeaders = new List<string>();

        for (var i = 1; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (tok is "-X" or "--request" && i + 1 < tokens.Count)
            {
                method = tokens[++i].ToUpperInvariant();
            }
            else if (tok is "-H" or "--header" && i + 1 < tokens.Count)
            {
                var hdr = tokens[++i];
                var colon = hdr.IndexOf(':');
                if (colon > 0)
                {
                    var hName = hdr[..colon].Trim();
                    var hVal = hdr[(colon + 1)..].Trim();
                    if (hName.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                    {
                        authType = hVal.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase) ? "basic" : "bearer";
                    }
                    else if (hName.Contains("key", StringComparison.OrdinalIgnoreCase) || hName.Contains("token", StringComparison.OrdinalIgnoreCase))
                    {
                        authType = "api_key_header";
                        authHeader = hName;
                    }
                    else if (!hName.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) &&
                             !hName.Equals("Accept", StringComparison.OrdinalIgnoreCase) &&
                             ParamNameRegex().IsMatch(hName))
                    {
                        extraHeaders.Add(hName);
                    }
                }
            }
            else if (tok is "-d" or "--data" or "--data-raw" or "--data-binary" or "--json" && i + 1 < tokens.Count)
            {
                bodyJson = tokens[++i];
            }
            else if (tok.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     tok.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                rawUrl ??= tok;
            }
            else if (!tok.StartsWith('-') && rawUrl is null && (tok.Contains('/') || tok.Contains('.')))
            {
                rawUrl = "https://" + tok;
            }
        }

        if (string.IsNullOrEmpty(rawUrl) || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
            throw InputError("#/content");

        var resolvedMethod = method ?? (bodyJson is not null ? "POST" : "GET");
        if (!SupportedMethods.Contains(resolvedMethod)) resolvedMethod = "GET";

        var baseUrl = $"{uri.Scheme}://{uri.Authority}";
        var path = string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;
        var parameters = new List<ApiMcpParamDefinition>();

        if (!string.IsNullOrEmpty(uri.Query))
        {
            foreach (var seg in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = seg.Split('=', 2);
                var qName = Uri.UnescapeDataString(kv[0]).Trim();
                if (ParamNameRegex().IsMatch(qName))
                    parameters.Add(new ApiMcpParamDefinition(qName, "query", "string", false, $"查询参数 {qName}"));
            }
        }

        foreach (var h in extraHeaders)
            parameters.Add(new ApiMcpParamDefinition(h, "header", "string", false, $"请求头 {h}"));

        if (!string.IsNullOrWhiteSpace(bodyJson))
        {
            try
            {
                using var bDoc = JsonDocument.Parse(bodyJson);
                if (bDoc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in bDoc.RootElement.EnumerateObject())
                    {
                        if (!ParamNameRegex().IsMatch(prop.Name)) continue;
                        var pType = prop.Value.ValueKind switch
                        {
                            JsonValueKind.Number => prop.Value.TryGetInt64(out _) ? "integer" : "number",
                            JsonValueKind.True or JsonValueKind.False => "boolean",
                            JsonValueKind.Array => "array",
                            JsonValueKind.Object => "object",
                            _ => "string"
                        };
                        parameters.Add(new ApiMcpParamDefinition(prop.Name, "body", pType, true, $"请求体字段 {prop.Name}"));
                    }
                }
            }
            catch (JsonException)
            {
                // 非 JSON 请求体忽略自动拆字段
            }
        }

        var toolName = DeriveToolName(null, resolvedMethod, path);
        var tool = new ApiMcpToolDefinition(
            Enabled: true,
            Name: toolName,
            Description: $"由 curl 导入：{resolvedMethod} {path}",
            Method: resolvedMethod,
            Path: path,
            ConfirmRequired: IsWriteMethod(resolvedMethod),
            ResponseJsonPath: null,
            MaxResponseBytes: DefaultMaxResponseBytes,
            Parameters: parameters);

        return new ApiMcpParseResultView(
            SourceFormat: "curl",
            SuggestedName: $"{uri.Host} API 服务",
            SuggestedBaseUrl: baseUrl,
            SuggestedAuthType: authType,
            SuggestedAuthHeaderName: authHeader,
            SuggestedAuthQueryName: null,
            Tools: [tool]);
    }

    internal static async Task<(HttpStatusCode Status, byte[] Body)> ExecuteRpcAsync(
        ConnectorRegistration connector,
        ConnectorEgress egress,
        ApiMcpSpec spec,
        string? downstreamSecret,
        IReadOnlyList<McpToolPolicyView>? approvedPolicies,
        byte[] rpcBody,
        CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rpcBody);
        }
        catch (JsonException)
        {
            throw IdentityAccountContext.Error(PlatformErrors.InputInvalid);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw IdentityAccountContext.Error(PlatformErrors.InputInvalid);

            var hasId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Undefined;
            var method = root.TryGetProperty("method", out var mEl) && mEl.ValueKind == JsonValueKind.String
                ? mEl.GetString() ?? ""
                : "";

            if (!hasId)
            {
                return (HttpStatusCode.Accepted, []);
            }

            var idClone = idEl.Clone();
            switch (method)
            {
                case "initialize":
                    return JsonRpcOk(idClone, new
                    {
                        protocolVersion = "2025-06-18",
                        capabilities = new { tools = new { } },
                        serverInfo = new { name = connector.Id, version = "1.0.0" }
                    });

                case "ping":
                    return JsonRpcOk(idClone, new { });

                case "tools/list":
                    {
                        var allTools = BuildMcpToolPolicies(spec);
                        if (approvedPolicies is { Count: > 0 })
                        {
                            var allowedMap = approvedPolicies.ToDictionary(p => p.Name, StringComparer.Ordinal);
                            allTools = allTools
                                .Where(t => !allowedMap.TryGetValue(t.Name, out var pol) || pol.ModelEnabled)
                                .ToList();
                        }

                        var wireTools = allTools.Select(t => new
                        {
                            name = t.Name,
                            description = t.Description,
                            inputSchema = t.InputSchema
                        }).ToArray();
                        return JsonRpcOk(idClone, new { tools = wireTools });
                    }

                case "tools/call":
                    {
                        if (!root.TryGetProperty("params", out var paramsEl) || paramsEl.ValueKind != JsonValueKind.Object ||
                            !paramsEl.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
                        {
                            return JsonRpcError(idClone, -32602, "缺少工具名称参数 name。");
                        }

                        var toolName = nameEl.GetString() ?? "";
                        var tool = (spec.Tools ?? []).FirstOrDefault(t => t.Enabled && t.Name == toolName);
                        if (tool is null)
                            return JsonRpcError(idClone, -32602, $"工具 {toolName} 不存在或未启用。");

                        if (approvedPolicies is { Count: > 0 } &&
                            approvedPolicies.FirstOrDefault(p => p.Name == toolName) is { ModelEnabled: false })
                        {
                            return JsonRpcError(idClone, -32602, $"工具 {toolName} 已被管理员禁止向模型开放。");
                        }

                        JsonElement? argsEl = paramsEl.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object
                            ? a
                            : null;

                        ApiMcpTestCallResultView callResult;
                        try
                        {
                            callResult = await InvokeHttpToolAsync(connector, egress, spec, tool, argsEl, downstreamSecret, ct).ConfigureAwait(false);
                        }
                        catch (ArgumentException ex)
                        {
                            return JsonRpcError(idClone, -32602, ex.Message);
                        }

                        return JsonRpcOk(idClone, new
                        {
                            content = new[]
                            {
                            new { type = "text", text = callResult.OutputText }
                        },
                            isError = callResult.IsError
                        });
                    }

                default:
                    return JsonRpcError(idClone, -32601, $"不支持的 MCP 方法：{method}");
            }
        }
    }

    internal static async Task<ApiMcpTestCallResultView> InvokeHttpToolAsync(
        ConnectorRegistration connector,
        ConnectorEgress egress,
        ApiMcpSpec spec,
        ApiMcpToolDefinition tool,
        JsonElement? arguments,
        string? downstreamSecret,
        CancellationToken ct)
    {
        var resolvedPath = tool.Path;
        var queryPairs = new List<string>();
        var customHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var bodyProperties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        foreach (var param in tool.Parameters)
        {
            var hasArg = arguments is { ValueKind: JsonValueKind.Object } obj &&
                         obj.TryGetProperty(param.Name, out var valEl) &&
                         valEl.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

            if (!hasArg)
            {
                if (param.Required)
                    throw new ArgumentException($"缺少必填参数：{param.Name}");
                continue;
            }

            var rawVal = arguments!.Value.GetProperty(param.Name);
            switch (param.In)
            {
                case "path":
                    {
                        var str = JsonScalarToString(rawVal);
                        if (string.IsNullOrWhiteSpace(str) || str is "." or ".." || str.Contains('/') || str.Contains('\\'))
                            throw new ArgumentException($"路径参数 {param.Name} 包含非法字符。");
                        resolvedPath = resolvedPath.Replace("{" + param.Name + "}", Uri.EscapeDataString(str), StringComparison.Ordinal);
                        break;
                    }
                case "query":
                    queryPairs.Add($"{Uri.EscapeDataString(param.Name)}={Uri.EscapeDataString(JsonScalarToString(rawVal))}");
                    break;
                case "header":
                    {
                        var str = JsonScalarToString(rawVal);
                        if (!str.Any(char.IsControl) && OrgConsoleMcpServices.IsValidHeaderName(param.Name))
                            customHeaders[param.Name] = str;
                        break;
                    }
                case "body":
                    bodyProperties[param.Name] = rawVal.Clone();
                    break;
            }
        }

        if (PathPlaceholderRegex().IsMatch(resolvedPath))
            throw new ArgumentException("仍有未提供的必填路径占位参数。");

        if (spec.AuthType == "api_key_query" && !string.IsNullOrEmpty(downstreamSecret))
        {
            var qName = string.IsNullOrWhiteSpace(spec.AuthQueryName) ? "api_key" : spec.AuthQueryName;
            queryPairs.Add($"{Uri.EscapeDataString(qName)}={Uri.EscapeDataString(downstreamSecret)}");
        }

        var fullUrl = spec.BaseUrl.TrimEnd('/') + "/" + resolvedPath.TrimStart('/');
        if (queryPairs.Count > 0)
            fullUrl += "?" + string.Join("&", queryPairs);

        if (!Uri.TryCreate(fullUrl, UriKind.Absolute, out var targetUri))
            throw new ArgumentException("合成的目标请求地址不合法。");

        using var req = new HttpRequestMessage(new HttpMethod(tool.Method), targetUri);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/plain", 0.8));

        foreach (var (hk, hv) in customHeaders)
            req.Headers.TryAddWithoutValidation(hk, hv);

        ApplyDownstreamAuth(req, spec, downstreamSecret);

        if (bodyProperties.Count > 0 || (IsWriteMethod(tool.Method) && tool.Method != "DELETE"))
        {
            if (bodyProperties.Count > 0)
            {
                var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(bodyProperties, OrgConsoleService.Json);
                req.Content = new ByteArrayContent(bodyBytes);
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var maxFetchBytes = Math.Min(HardMaxResponseBytes * 2, Math.Max(65536, tool.MaxResponseBytes * 4));
        var reply = await egress.FetchAsync(connector, req, maxFetchBytes, TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);
        sw.Stop();

        var rawText = Encoding.UTF8.GetString(reply.Body);
        var processed = ExtractAndTruncateResponse(rawText, tool.ResponseJsonPath, tool.MaxResponseBytes);
        var isError = (int)reply.Status >= 400;

        return new ApiMcpTestCallResultView(
            HttpStatus: (int)reply.Status,
            IsError: isError,
            DurationMs: sw.ElapsedMilliseconds,
            RequestMethod: tool.Method,
            RequestPath: targetUri.AbsolutePath,
            OutputText: isError ? $"[HTTP {(int)reply.Status}] {processed}" : processed);
    }

    private static void ApplyDownstreamAuth(HttpRequestMessage req, ApiMcpSpec spec, string? secret)
    {
        if (string.IsNullOrEmpty(secret) || spec.AuthType is "none" or "api_key_query")
            return;

        switch (spec.AuthType)
        {
            case "bearer":
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
                break;
            case "basic":
                {
                    var encoded = secret.Contains(':')
                        ? Convert.ToBase64String(Encoding.UTF8.GetBytes(secret))
                        : secret;
                    req.Headers.Authorization = new AuthenticationHeaderValue("Basic", encoded);
                    break;
                }
            case "api_key_header":
                {
                    var headerName = string.IsNullOrWhiteSpace(spec.AuthHeaderName) ? "X-Api-Key" : spec.AuthHeaderName;
                    req.Headers.Remove(headerName);
                    req.Headers.TryAddWithoutValidation(headerName, (spec.AuthPrefix ?? "") + secret);
                    break;
                }
        }
    }

    private static string ExtractAndTruncateResponse(string rawText, string? jsonPath, int maxBytes)
    {
        var text = rawText;
        if (!string.IsNullOrWhiteSpace(jsonPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(rawText);
                var current = doc.RootElement;
                var matched = true;
                foreach (var seg in jsonPath.Split('.', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(seg, out var next))
                    {
                        current = next;
                    }
                    else
                    {
                        matched = false;
                        break;
                    }
                }
                if (matched)
                    text = current.ValueKind == JsonValueKind.String ? current.GetString() ?? "" : current.GetRawText();
            }
            catch (JsonException)
            {
                // 非 JSON 响应保持原样截断
            }
        }

        var utf8 = Encoding.UTF8.GetBytes(text);
        if (utf8.Length <= maxBytes) return text;

        var safeLen = maxBytes;
        while (safeLen > 0 && (utf8[safeLen] & 0b1100_0000) == 0b1000_0000)
            safeLen--;
        return Encoding.UTF8.GetString(utf8, 0, safeLen) + "\n...[响应超过上限已截断]";
    }

    private static string JsonScalarToString(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString() ?? "",
        JsonValueKind.Number => el.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => el.GetRawText()
    };

    private static string NormalizeSchemaType(string? raw) => (raw?.Trim().ToLowerInvariant()) switch
    {
        "integer" or "int" or "int32" or "int64" => "integer",
        "number" or "float" or "double" or "decimal" => "number",
        "boolean" or "bool" => "boolean",
        "array" => "array",
        "object" => "object",
        _ => "string"
    };

    private static string DeriveToolName(string? operationId, string method, string path)
    {
        var source = !string.IsNullOrWhiteSpace(operationId)
            ? operationId!
            : $"{method.ToLowerInvariant()}_{path}";

        var sb = new StringBuilder(source.Length + 4);
        var prevUnderscore = false;
        for (var i = 0; i < source.Length; i++)
        {
            var ch = source[i];
            if (char.IsAsciiLetterOrDigit(ch))
            {
                if (char.IsUpper(ch) && i > 0 && !prevUnderscore && char.IsLower(source[i - 1]))
                    sb.Append('_');
                sb.Append(char.ToLowerInvariant(ch));
                prevUnderscore = false;
            }
            else if (!prevUnderscore && sb.Length > 0)
            {
                sb.Append('_');
                prevUnderscore = true;
            }
        }
        var cleaned = sb.ToString().Trim('_');
        if (cleaned.Length == 0 || !char.IsAsciiLetter(cleaned[0]))
            cleaned = "api_" + cleaned;
        if (cleaned.Length > 60)
            cleaned = cleaned[..60].TrimEnd('_');
        return cleaned;
    }

    private static string MakeUniqueToolName(string baseName, HashSet<string> used)
    {
        if (used.Add(baseName)) return baseName;
        for (var i = 2; i < 1000; i++)
        {
            var candidate = $"{baseName}_{i}";
            if (used.Add(candidate)) return candidate;
        }
        return baseName + "_" + Guid.NewGuid().ToString("N")[..4];
    }

    private static List<string> TokenizeCommandLine(string input)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (quote is not null)
            {
                if (c == '\\' && quote == '"' && i + 1 < input.Length)
                {
                    current.Append(input[++i]);
                }
                else if (c == quote)
                {
                    quote = null;
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c is '\'' or '"')
            {
                quote = c;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
            }
            else if (c == '\\' && i + 1 < input.Length)
            {
                current.Append(input[++i]);
            }
            else
            {
                current.Append(c);
            }
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }

    private static (HttpStatusCode Status, byte[] Body) JsonRpcOk(JsonElement id, object result) =>
        (HttpStatusCode.OK, JsonSerializer.SerializeToUtf8Bytes(new
        {
            jsonrpc = "2.0",
            id,
            result
        }, OrgConsoleService.Json));

    private static (HttpStatusCode Status, byte[] Body) JsonRpcError(JsonElement id, int code, string message) =>
        (HttpStatusCode.OK, JsonSerializer.SerializeToUtf8Bytes(new
        {
            jsonrpc = "2.0",
            id,
            error = new { code, message }
        }, OrgConsoleService.Json));

    private static ErrorException InputError(string pointer) =>
        new(new Error(PlatformErrors.InputInvalid) { Pointer = pointer });
}
