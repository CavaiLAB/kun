using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Kun.Identity.Server;

internal sealed record MarketplaceImportFile(
    string Path,
    string Content,
    bool IsSymlink = false);

internal sealed record MarketplaceScanGateView(
    string Gate,
    string Title,
    bool Passed,
    IReadOnlyList<string> Details);

internal sealed record MarketplacePackageSurfacesView(
    IReadOnlyList<string> Skills,
    IReadOnlyList<string> McpServers,
    IReadOnlyList<string> UiPages,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<string> EgressDomains,
    bool SandboxOnlyScripts);

internal sealed record MarketplaceScanReportView(
    bool Passed,
    string ArtifactDigest,
    string? DetectedId,
    string? DetectedName,
    string? DetectedVersion,
    string? DetectedDescription,
    MarketplacePackageSurfacesView Surfaces,
    IReadOnlyList<MarketplaceScanGateView> Gates,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings);

internal static class MarketplaceSecurityScanner
{
    private const int MaxFileCount = 500;
    private const int MaxTotalBytes = 10 * 1024 * 1024;

    private static readonly Regex SlugPattern = new(
        @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex SemVerPattern = new(
        @"\A\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex McpServerNamePattern = new(
        @"\A[A-Za-z0-9_-]{1,32}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex SecretEnvKeyPattern = new(
        @"(TOKEN|SECRET|PASSWORD|API_KEY|APIKEY|PRIVATE_KEY|CREDENTIAL)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    private static readonly Regex HardcodedTokenPattern = new(
        @"\b(sk-[A-Za-z0-9]{20,}|ghp_[A-Za-z0-9]{20,}|xox[baprs]-[A-Za-z0-9-]{20,})\b",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly HashSet<string> ReservedSkillNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "dsh-doc",
        "office",
        "office-docx",
        "office-pptx",
        "office-xlsx"
    };

    private static readonly HashSet<string> CamelCaseFrontmatterKeys = new(StringComparer.Ordinal)
    {
        "disableModelInvocation",
        "userInvocable",
        "modelInvocable",
        "allowedTools"
    };

    private static readonly HashSet<string> SensitiveHttpHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization",
        "Proxy-Authorization",
        "Cookie",
        "Set-Cookie",
        "X-Api-Key",
        "Api-Key",
        "X-Auth-Token"
    };

    private static readonly string[] ForbiddenCodeExtensions =
    [
        ".dll", ".exe", ".so", ".dylib", ".node", ".cs", ".wasm", ".bin"
    ];

    internal static MarketplaceScanReportView ScanPackage(
        IReadOnlyList<MarketplaceImportFile>? files,
        string? expectedId,
        string originBadge,
        bool allowLoopbackHttp = false)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        var gate1Details = new List<string>();
        var gate2Details = new List<string>();
        var gate3Details = new List<string>();
        var gate4Details = new List<string>();
        var gate5Details = new List<string>();

        var normalizedFiles = new List<(string Path, string Content, bool IsSymlink)>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // ---- Gate 1: 包体结构与软链边界 ----
        var gate1Passed = true;
        if (files is null || files.Count == 0)
        {
            FailGate(ref gate1Passed, gate1Details, errors, "插件包文件列表不能为空。");
        }
        else if (files.Count > MaxFileCount)
        {
            FailGate(ref gate1Passed, gate1Details, errors, $"插件包文件数超过上限（{files.Count} > {MaxFileCount}）。");
        }
        else
        {
            long totalBytes = 0;
            foreach (var raw in files)
            {
                var path = (raw.Path ?? "").Trim();
                if (!IsSafeRelativePath(path))
                {
                    FailGate(ref gate1Passed, gate1Details, errors, $"检测到非法或越界相对路径：{raw.Path}");
                    continue;
                }
                if (!seenPaths.Add(path))
                {
                    FailGate(ref gate1Passed, gate1Details, errors, $"检测到重复文件路径：{path}");
                    continue;
                }
                if (raw.IsSymlink)
                {
                    FailGate(ref gate1Passed, gate1Details, errors, $"严禁包含符号链接文件（Symlink）：{path}");
                    continue;
                }
                var content = raw.Content ?? "";
                totalBytes += Encoding.UTF8.GetByteCount(content);
                if (totalBytes > MaxTotalBytes)
                {
                    FailGate(ref gate1Passed, gate1Details, errors, "插件包总大小超过 10 MiB 安全限制。");
                    break;
                }
                if (IsSkillMarkdownPath(path) && content.StartsWith('\uFEFF'))
                {
                    FailGate(ref gate1Passed, gate1Details, errors, $"技能定义文件严禁携带 UTF-8 BOM 头：{path}");
                }
                normalizedFiles.Add((path, content, raw.IsSymlink));
            }
        }
        if (gate1Passed) gate1Details.Add($"已核验 {normalizedFiles.Count} 个文件，零符号链接、零路径穿越、无 BOM 污染。");

        // ---- Gate 2: 插件清单与技能元数据契约 ----
        var gate2Passed = true;
        string? detectedId = null;
        string? detectedName = null;
        string? detectedVersion = null;
        string? detectedDescription = null;

        var skills = new List<string>();
        var mcpServers = new List<string>();
        var uiPages = new List<string>();
        var permissions = new HashSet<string>(StringComparer.Ordinal);
        var egressDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var manifestFile = normalizedFiles.FirstOrDefault(f =>
            f.Path is ".qian-plugin/plugin.json" or ".claude-plugin/plugin.json" or "plugin.json");

        if (manifestFile.Path is not null)
        {
            ValidatePluginManifest(
                manifestFile.Path,
                manifestFile.Content,
                expectedId,
                ref gate2Passed,
                gate2Details,
                errors,
                out detectedId,
                out detectedName,
                out detectedVersion,
                out detectedDescription,
                uiPages,
                permissions,
                egressDomains);
        }

        foreach (var file in normalizedFiles.Where(f => IsSkillMarkdownPath(f.Path)))
        {
            ValidateSkillMarkdown(file.Path, file.Content, ref gate2Passed, gate2Details, errors, skills, ref detectedName, ref detectedDescription);
        }

        var mcpFile = normalizedFiles.FirstOrDefault(f => f.Path is ".mcp.json" or "mcp.json" or "mcp_config.json");
        JsonDocument? mcpDoc = null;
        if (mcpFile.Path is not null)
        {
            mcpDoc = ValidateMcpConfig(mcpFile.Path, mcpFile.Content, allowLoopbackHttp, ref gate2Passed, gate2Details, errors, mcpServers, egressDomains);
            if (mcpServers.Count > 0) permissions.Add("mcp:outbound");
        }

        if (manifestFile.Path is null && skills.Count == 0 && mcpServers.Count == 0)
        {
            FailGate(ref gate2Passed, gate2Details, errors, "未找到有效的插件清单（plugin.json）、技能定义（SKILL.md）或连接器定义（.mcp.json）。");
        }
        if (gate2Passed)
        {
            gate2Details.Add($"清单与契约校验通过（技能 {skills.Count} 项，MCP 连接器 {mcpServers.Count} 项）。");
        }

        // ---- Gate 3: 硬编码凭据与代码执行边界 ----
        var gate3Passed = true;
        var sandboxOnlyScripts = false;

        using (mcpDoc)
        {
            if (mcpDoc is not null && mcpDoc.RootElement.TryGetProperty("mcpServers", out var serversObj) &&
                serversObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var srv in serversObj.EnumerateObject())
                {
                    if (srv.Value.ValueKind != JsonValueKind.Object) continue;
                    ValidateMcpSecrets(srv.Name, srv.Value, ref gate3Passed, gate3Details, errors);
                }
            }
        }

        foreach (var file in normalizedFiles)
        {
            var ext = Path.GetExtension(file.Path);
            if (ForbiddenCodeExtensions.Any(e => ext.Equals(e, StringComparison.OrdinalIgnoreCase)))
            {
                if (string.Equals(originBadge, "community", StringComparison.OrdinalIgnoreCase))
                {
                    FailGate(ref gate3Passed, gate3Details, errors, $"社区来源严禁包含原生可执行或宿主代码文件：{file.Path}");
                }
                else
                {
                    FailGate(ref gate3Passed, gate3Details, errors, $"在线声明式导入包不允许携带编译产物或宿主可执行代码：{file.Path}");
                }
            }

            if (file.Path.StartsWith("skills/", StringComparison.Ordinal) && file.Path.Contains("/scripts/", StringComparison.Ordinal))
            {
                sandboxOnlyScripts = true;
                permissions.Add("sandbox:scripts");
            }

            if (IsSkillMarkdownPath(file.Path) && file.Content.Contains("!`", StringComparison.Ordinal))
            {
                FailGate(ref gate3Passed, gate3Details, errors, $"SKILL.md 严禁包含内联 Shell 动态注入指令（!`...`）：{file.Path}");
            }

            if (file.Content.Contains("-----BEGIN ", StringComparison.Ordinal) &&
                file.Content.Contains("PRIVATE KEY-----", StringComparison.Ordinal))
            {
                FailGate(ref gate3Passed, gate3Details, errors, $"检测到疑似内嵌私钥材料：{file.Path}");
            }

            if (HardcodedTokenPattern.IsMatch(file.Content))
            {
                FailGate(ref gate3Passed, gate3Details, errors, $"检测到疑似硬编码 API 密钥字面量：{file.Path}");
            }
        }

        if (sandboxOnlyScripts)
        {
            var msg = "检测到 skills/*/scripts/* 附属脚本，已强制标记为仅受控沙箱执行（禁止宿主机直跑）。";
            warnings.Add(msg);
            gate3Details.Add(msg);
        }
        if (gate3Passed)
        {
            gate3Details.Add("未发现硬编码凭据、内联 Shell 注入或越权宿主二进制文件。");
        }

        // ---- Gate 4: 反向权限提取与外联域名白名单 ----
        var gate4Passed = true;
        foreach (var host in egressDomains)
        {
            var isLoopbackHost = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                                 (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
            if (host.Equals("169.254.169.254", StringComparison.OrdinalIgnoreCase) ||
                host.Equals("metadata.google.internal", StringComparison.OrdinalIgnoreCase) ||
                (!allowLoopbackHttp && isLoopbackHost))
            {
                FailGate(ref gate4Passed, gate4Details, errors, $"外联域名白名单包含禁止访问的元数据或回环地址：{host}");
            }
        }
        if (gate4Passed)
        {
            gate4Details.Add($"反向提取权限 {permissions.Count} 项，外联域名 {egressDomains.Count} 个。");
        }

        // ---- Gate 5: 不可变制品 SHA-256 摘要锁定 ----
        var digestBuilder = new StringBuilder();
        foreach (var file in normalizedFiles.OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            digestBuilder.Append(file.Path).Append('\n').Append(OrgConsoleService.Hash(file.Content)).Append('\n');
        }
        var artifactDigest = "sha256:" + OrgConsoleService.Hash(digestBuilder.ToString());
        gate5Details.Add($"已生成规范化制品摘要：{artifactDigest}");

        var passed = gate1Passed && gate2Passed && gate3Passed && gate4Passed;
        var surfaces = new MarketplacePackageSurfacesView(
            [.. skills.Distinct(StringComparer.Ordinal)],
            [.. mcpServers.Distinct(StringComparer.Ordinal)],
            [.. uiPages.Distinct(StringComparer.Ordinal)],
            [.. permissions.OrderBy(x => x, StringComparer.Ordinal)],
            [.. egressDomains.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)],
            sandboxOnlyScripts);

        IReadOnlyList<MarketplaceScanGateView> gates =
        [
            new("structure_and_symlinks", "包体结构与软链边界", gate1Passed, gate1Details),
            new("manifest_and_frontmatter", "清单与技能元数据契约", gate2Passed, gate2Details),
            new("secrets_and_code_boundary", "凭据零泄露与代码边界", gate3Passed, gate3Details),
            new("permissions_and_egress", "反向权限与外联域名核验", gate4Passed, gate4Details),
            new("immutable_digest", "不可变制品 SHA-256 锁定", true, gate5Details)
        ];

        return new MarketplaceScanReportView(
            passed,
            artifactDigest,
            detectedId,
            detectedName,
            detectedVersion,
            detectedDescription,
            surfaces,
            gates,
            errors,
            warnings);
    }

    private static void ValidatePluginManifest(
        string path,
        string content,
        string? expectedId,
        ref bool gatePassed,
        List<string> details,
        List<string> errors,
        out string? id,
        out string? displayName,
        out string? version,
        out string? description,
        List<string> uiPages,
        HashSet<string> permissions,
        HashSet<string> egressDomains)
    {
        id = null;
        displayName = null;
        version = null;
        description = null;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(content);
        }
        catch (JsonException)
        {
            FailGate(ref gatePassed, details, errors, $"{path} 不是合法的 JSON 文件。");
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                FailGate(ref gatePassed, details, errors, $"{path} 根节点必须是 JSON 对象。");
                return;
            }

            var rawId = ReadOptionalString(root, "id") ?? ReadOptionalString(root, "name");
            if (string.IsNullOrWhiteSpace(rawId) || rawId.Length > 80 || !SlugPattern.IsMatch(rawId))
            {
                FailGate(ref gatePassed, details, errors, $"{path} 的 name/id 必须是 kebab-case 小写字母数字连字符（如 my-plugin）。");
            }
            else
            {
                id = rawId;
                if (!string.IsNullOrWhiteSpace(expectedId) && !string.Equals(expectedId, rawId, StringComparison.Ordinal))
                {
                    FailGate(ref gatePassed, details, errors, $"{path} 中声明的标识「{rawId}」与请求标识「{expectedId}」不一致。");
                }
            }

            displayName = ReadOptionalString(root, "displayName") ?? ReadOptionalString(root, "title") ?? id;
            if (displayName is not null && HasControlOrNewline(displayName))
            {
                FailGate(ref gatePassed, details, errors, $"{path} 的显示名称不能包含控制字符或换行。");
            }

            version = ReadOptionalString(root, "version") ?? "1.0.0";
            if (!SemVerPattern.IsMatch(version))
            {
                FailGate(ref gatePassed, details, errors, $"{path} 的 version「{version}」不符合 SemVer 语义化版本规范。");
            }

            description = ReadOptionalString(root, "description");
            if (description is not null && HasControlOrNewline(description))
            {
                FailGate(ref gatePassed, details, errors, $"{path} 的 description 不能包含控制字符或换行。");
            }

            var author = root.TryGetProperty("author", out var authEl) && authEl.ValueKind == JsonValueKind.Object
                ? ReadOptionalString(authEl, "name")
                : ReadOptionalString(root, "author");
            if (author is not null && HasControlOrNewline(author))
            {
                FailGate(ref gatePassed, details, errors, $"{path} 的 author 不能包含控制字符或换行。");
            }

            if (root.TryGetProperty("permissions", out var perms) && perms.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in perms.EnumerateArray())
                {
                    if (p.GetString() is { Length: > 0 } pv && !HasControlOrNewline(pv)) permissions.Add(pv.Trim());
                }
            }

            if (root.TryGetProperty("uiPages", out var pages) && pages.ValueKind == JsonValueKind.Array)
            {
                foreach (var pg in pages.EnumerateArray())
                {
                    if (pg.GetString() is { Length: > 0 } pgv && !HasControlOrNewline(pgv))
                    {
                        uiPages.Add(pgv.Trim());
                        permissions.Add("ui:workbench");
                    }
                }
            }

            if (root.TryGetProperty("egressDomains", out var egress) && egress.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in egress.EnumerateArray())
                {
                    if (d.GetString() is { Length: > 0 } dv && !HasControlOrNewline(dv)) egressDomains.Add(dv.Trim().ToLowerInvariant());
                }
            }
        }
    }

    private static void ValidateSkillMarkdown(
        string path,
        string content,
        ref bool gatePassed,
        List<string> details,
        List<string> errors,
        List<string> skills,
        ref string? fallbackName,
        ref string? fallbackDescription)
    {
        var normalized = content.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            FailGate(ref gatePassed, details, errors, $"{path} 缺少 YAML Frontmatter 起始分隔线（---）。");
            return;
        }

        var closingIdx = normalized.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        if (closingIdx < 0 && normalized.EndsWith("\n---", StringComparison.Ordinal))
            closingIdx = normalized.Length - 4;
        if (closingIdx < 0)
        {
            FailGate(ref gatePassed, details, errors, $"{path} 缺少 YAML Frontmatter 结束分隔线（---）。");
            return;
        }

        var frontmatter = normalized[4..closingIdx];
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rawLine in frontmatter.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim();
            var val = line[(colon + 1)..].Trim().Trim('"', '\'');
            if (CamelCaseFrontmatterKeys.Contains(key))
            {
                FailGate(ref gatePassed, details, errors, $"{path} 使用了非标准驼峰字段「{key}」，请改用连字符小写格式（如 disable-model-invocation）。");
            }
            fields[key] = val;
        }

        if (!fields.TryGetValue("name", out var skillName) || string.IsNullOrWhiteSpace(skillName))
        {
            FailGate(ref gatePassed, details, errors, $"{path} 缺少必填字段 name。");
            return;
        }

        if (skillName.Length > 64 || !SlugPattern.IsMatch(skillName))
        {
            FailGate(ref gatePassed, details, errors, $"{path} 的技能名「{skillName}」不合法（须为 1-64 位小写字母、数字与连字符）。");
        }

        if (ReservedSkillNames.Contains(skillName))
        {
            FailGate(ref gatePassed, details, errors, $"{path} 的技能名「{skillName}」与 DSH 运行时内置保留技能冲突。");
        }

        var segments = path.Split('/');
        if (segments.Length == 3 && segments[0] == "skills" && !string.Equals(segments[1], skillName, StringComparison.Ordinal))
        {
            FailGate(ref gatePassed, details, errors, $"{path} 的目录名「{segments[1]}」与 frontmatter name「{skillName}」必须完全一致。");
        }

        if (!fields.TryGetValue("description", out var desc) || string.IsNullOrWhiteSpace(desc) || HasControlOrNewline(desc))
        {
            FailGate(ref gatePassed, details, errors, $"{path} 缺少有效单行 description 描述。");
        }
        else
        {
            fallbackDescription ??= desc;
        }

        fallbackName ??= skillName;
        skills.Add(skillName);
    }

    private static JsonDocument? ValidateMcpConfig(
        string path,
        string content,
        bool allowLoopbackHttp,
        ref bool gatePassed,
        List<string> details,
        List<string> errors,
        List<string> mcpServers,
        HashSet<string> egressDomains)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(content);
        }
        catch (JsonException)
        {
            FailGate(ref gatePassed, details, errors, $"{path} 不是合法的 JSON 文件。");
            return null;
        }

        if (!doc.RootElement.TryGetProperty("mcpServers", out var servers) || servers.ValueKind != JsonValueKind.Object)
        {
            FailGate(ref gatePassed, details, errors, $"{path} 必须包含 mcpServers 对象定义。");
            return doc;
        }

        foreach (var prop in servers.EnumerateObject())
        {
            var name = prop.Name;
            if (!McpServerNamePattern.IsMatch(name) || name.Contains("__", StringComparison.Ordinal) || name.EndsWith('_'))
            {
                FailGate(ref gatePassed, details, errors, $"{path} 中连接器名称「{name}」不合法（1-32 位，不得含连续双下划线 __ 或以下划线结尾）。");
            }

            if (prop.Value.ValueKind != JsonValueKind.Object)
            {
                FailGate(ref gatePassed, details, errors, $"{path} 中连接器「{name}」配置必须是 JSON 对象。");
                continue;
            }

            var type = ReadOptionalString(prop.Value, "type") ?? "http";
            if (prop.Value.TryGetProperty("command", out _) || type.Equals("stdio", StringComparison.OrdinalIgnoreCase))
            {
                FailGate(ref gatePassed, details, errors, $"{path} 中连接器「{name}」使用了本地进程 stdio/command 模式，企业市场只允许受控远端 HTTP MCP 服务。");
                continue;
            }
            if (type is not ("http" or "streamable-http" or "streamableHttp" or "sse"))
            {
                FailGate(ref gatePassed, details, errors, $"{path} 中连接器「{name}」的传输类型「{type}」不受支持。");
            }

            var urlStr = ReadOptionalString(prop.Value, "url") ?? ReadOptionalString(prop.Value, "serverUrl");
            var validScheme = Uri.TryCreate(urlStr, UriKind.Absolute, out var uri) &&
                              (uri.Scheme == Uri.UriSchemeHttps ||
                               (allowLoopbackHttp && uri.Scheme == Uri.UriSchemeHttp &&
                                IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var lb) && IPAddress.IsLoopback(lb)));
            if (string.IsNullOrWhiteSpace(urlStr) ||
                !validScheme ||
                uri is null ||
                !string.IsNullOrEmpty(uri.UserInfo) ||
                !string.IsNullOrEmpty(uri.Fragment))
            {
                FailGate(ref gatePassed, details, errors, $"{path} 中连接器「{name}」必须配置合法的 https:// 远端地址且不含内嵌用户信息。");
            }
            else
            {
                egressDomains.Add(uri.Host.ToLowerInvariant());
            }

            mcpServers.Add(name);
        }

        return doc;
    }

    private static void ValidateMcpSecrets(
        string serverName,
        JsonElement serverObj,
        ref bool gatePassed,
        List<string> details,
        List<string> errors)
    {
        if (serverObj.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Object)
        {
            foreach (var h in headers.EnumerateObject())
            {
                var val = h.Value.ValueKind == JsonValueKind.String ? h.Value.GetString() ?? "" : h.Value.GetRawText();
                if (SensitiveHttpHeaders.Contains(h.Name) && !IsVaultReference(val))
                {
                    FailGate(ref gatePassed, details, errors,
                        $".mcp.json 连接器「{serverName}」在请求头「{h.Name}」中硬编码了凭据，请改用平台代持引用 ${{credential:...}}。");
                }
            }
        }

        if (serverObj.TryGetProperty("env", out var env) && env.ValueKind == JsonValueKind.Object)
        {
            foreach (var e in env.EnumerateObject())
            {
                var val = e.Value.ValueKind == JsonValueKind.String ? e.Value.GetString() ?? "" : e.Value.GetRawText();
                if (SecretEnvKeyPattern.IsMatch(e.Name) && !string.IsNullOrEmpty(val) && !IsVaultReference(val))
                {
                    FailGate(ref gatePassed, details, errors,
                        $".mcp.json 连接器「{serverName}」在环境变量「{e.Name}」中包含明文密钥字面量。");
                }
            }
        }
    }

    private static bool IsVaultReference(string value)
    {
        var trimmed = value.Trim();
        return trimmed.StartsWith("${credential:", StringComparison.Ordinal) && trimmed.EndsWith('}') ||
               trimmed.StartsWith("${secret:", StringComparison.Ordinal) && trimmed.EndsWith('}');
    }

    private static bool IsSkillMarkdownPath(string path) =>
        path.Equals("SKILL.md", StringComparison.Ordinal) ||
        (path.StartsWith("skills/", StringComparison.Ordinal) && path.EndsWith("/SKILL.md", StringComparison.Ordinal));

    private static bool IsSafeRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 260) return false;
        if (path.StartsWith('/') || path.Contains('\\') || path.Contains(':') || path.Any(char.IsControl)) return false;
        var segments = path.Split('/');
        return segments.All(seg => seg.Length > 0 && seg is not ("." or ".."));
    }

    private static string? ReadOptionalString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var node) && node.ValueKind == JsonValueKind.String ? node.GetString()?.Trim() : null;

    private static bool HasControlOrNewline(string value) => value.Any(char.IsControl);

    private static void FailGate(ref bool gatePassed, List<string> gateDetails, List<string> allErrors, string message)
    {
        gatePassed = false;
        gateDetails.Add(message);
        allErrors.Add(message);
    }
}
