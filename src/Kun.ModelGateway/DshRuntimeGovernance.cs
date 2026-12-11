using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kun.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Kun.ModelGateway;

internal sealed record DshReleaseEntry(
    string Version,
    string Channel,
    string Status,
    string SandboxTemplate,
    string SandboxImage,
    string? DesktopDownloadUrl,
    string? DesktopSha256,
    string ReleaseNotes,
    string PublishedAt);

internal sealed record DshSandboxPolicy(
    string Mode,
    int DshPort,
    int DesktopVerifyPort,
    int IdlePauseMinutes,
    int MaxInstances,
    bool DisableUserPluginInstall);

internal sealed record DshPluginPolicyItem(
    string Id,
    string PackageName,
    string DisplayName,
    string Category,
    string Summary,
    string EntryPath,
    bool PreseededInDistribution,
    bool Mandatory,
    bool DefaultEnabled,
    bool Locked,
    Dictionary<string, JsonElement>? DefaultConfig);

internal sealed record DshRuntimeDocument(
    string DefaultVersion,
    string MinCompatibleVersion,
    string? CanaryVersion,
    Guid[] CanaryTenants,
    string[] CanarySubjects,
    DshReleaseEntry[] Releases,
    DshSandboxPolicy Sandbox,
    DshPluginPolicyItem[] Plugins,
    string TelemetryPrivacyLevel = "L1");

internal sealed record DshRuntimePolicyInput(
    Guid? TenantId,
    string DefaultVersion,
    string MinCompatibleVersion,
    string? CanaryVersion,
    Guid[]? CanaryTenants,
    string[]? CanarySubjects,
    DshReleaseEntry[] Releases,
    DshSandboxPolicy Sandbox,
    DshPluginPolicyItem[] Plugins,
    int Revision,
    string? TelemetryPrivacyLevel = null);

internal static partial class DshRuntimeGovernance
{
    internal const string CurrentPinnedVersion = "0.2.2-rc.5";

    private static readonly string[] AllowedChannels = ["stable-rc", "canary-rc"];
    private static readonly string[] AllowedReleaseStatuses = ["active", "canary", "deprecated"];
    private static readonly string[] AllowedSandboxModes = ["embedded_workstation", "standalone_container", "hybrid"];
    private static readonly string[] AllowedPluginCategories = ["core", "profile", "insights", "app", "connector"];
    internal static readonly string[] AllowedPrivacyLevels = ["L1", "L2", "L3", "disabled"];

    internal static DshRuntimeDocument DefaultDocument() => new(
        DefaultVersion: CurrentPinnedVersion,
        MinCompatibleVersion: CurrentPinnedVersion,
        CanaryVersion: null,
        CanaryTenants: [],
        CanarySubjects: [],
        Releases:
        [
            new DshReleaseEntry(
                Version: CurrentPinnedVersion,
                Channel: "stable-rc",
                Status: "active",
                SandboxTemplate: "jx-sandbox-workstation-dsh-0-2-2-rc5",
                SandboxImage: "jx-sandbox:workstation-dsh-0.2.2-rc.5",
                DesktopDownloadUrl: null,
                DesktopSha256: null,
                ReleaseNotes: "平台基线钉死版本，内置匠心品牌主题、个人资料与零外联上下文洞察插件",
                PublishedAt: "2026-12-10")
        ],
        Sandbox: new DshSandboxPolicy(
            Mode: "embedded_workstation",
            DshPort: 3180,
            DesktopVerifyPort: 6081,
            IdlePauseMinutes: 30,
            MaxInstances: 200,
            DisableUserPluginInstall: true),
        Plugins: StarterPlugins(),
        TelemetryPrivacyLevel: "L1");

    internal static DshPluginPolicyItem[] StarterPlugins() =>
    [
        new(
            Id: "jx-brand-theme",
            PackageName: "@jx/brand-theme",
            DisplayName: "匠心品牌主题",
            Category: "core",
            Summary: "替换界面品牌名称、标识、主题配色与系统提示词身份说明",
            EntryPath: "../node_modules/@jx/brand-theme/lib/index.js",
            PreseededInDistribution: true,
            Mandatory: true,
            DefaultEnabled: true,
            Locked: true,
            DefaultConfig: null),
        new(
            Id: "jx-desktop-account",
            PackageName: "@jx/desktop-account",
            DisplayName: "客户端账号与额度栏",
            Category: "core",
            Summary: "侧栏底部展示已登录成员、所属工作空间、额度概览与退出入口",
            EntryPath: "../node_modules/@jx/desktop-account/lib/index.js",
            PreseededInDistribution: true,
            Mandatory: true,
            DefaultEnabled: true,
            Locked: true,
            DefaultConfig: null),
        new(
            Id: "jx-user-profile",
            PackageName: "@jx/user-profile",
            DisplayName: "个人资料与上下文洞察大盘",
            Category: "profile",
            Summary: "在单一侧栏入口免配置整合展示个人累计 Token、使用峰值、最长任务用时、连续天数、精选作品、全年圆点热力图、热门插件、推理/技能洞察及跨会话上下文组成大盘",
            EntryPath: "../node_modules/@jx/user-profile/lib/index.js",
            PreseededInDistribution: true,
            Mandatory: false,
            DefaultEnabled: true,
            Locked: true,
            DefaultConfig: ParseConfig("""{"visibilityDefault":"private","showQuotaCard":true,"enableFeaturedWorks":true}""")),
        new(
            Id: "jx-context-insights",
            PackageName: "@jx/context-insights",
            DisplayName: "单会话上下文与编队页签（dsh-context 净化版）",
            Category: "insights",
            Summary: "基于 dsh-context 剥离外联与商业推广后内置集成，默认在单会话顶栏提供「上下文 / 编队」页签（全局大盘已整合至个人资料页）",
            EntryPath: "../node_modules/@jx/context-insights/lib/index.js",
            PreseededInDistribution: true,
            Mandatory: false,
            DefaultEnabled: true,
            Locked: true,
            DefaultConfig: ParseConfig("""{"defaultPlacement":"tab","showOverviewPanel":false,"showFleetTab":true,"defaultRangeDays":30}""")),
        new(
            Id: "jx-telemetry-reporter",
            PackageName: "@jx/telemetry-reporter",
            DisplayName: "会话遥测与用量归因上报",
            Category: "insights",
            Summary: "基于 DSH 官方 sessionTelemetry 与脱敏瀑布流，零公网外联向企业平台网关上报会话、8 类上下文构成及插件/MCP/技能归因指标",
            EntryPath: "../node_modules/@jx/telemetry-reporter/lib/index.js",
            PreseededInDistribution: true,
            Mandatory: false,
            DefaultEnabled: true,
            Locked: true,
            DefaultConfig: ParseConfig("""{"privacyLevel":"L1","batchIntervalSeconds":15}""")),
        new(
            Id: "jx-enterprise-workbench",
            PackageName: "@jx/enterprise-workbench",
            DisplayName: "设备台账工作台（样板）",
            Category: "app",
            Summary: "演示带后端接口与 CSV 导出的企业台账整页面板样板",
            EntryPath: "../node_modules/@jx/enterprise-workbench/lib/index.js",
            PreseededInDistribution: true,
            Mandatory: false,
            DefaultEnabled: false,
            Locked: true,
            DefaultConfig: null)
    ];

    private static Dictionary<string, JsonElement> ParseConfig(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, JsonSerializerOptions.Web)!;

    private static DshRuntimeDocument DeserializeOrDefault(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return DefaultDocument();
        var doc = JsonSerializer.Deserialize<DshRuntimeDocument>(json, JsonSerializerOptions.Web);
        if (doc is null || doc.Releases is not { Length: > 0 } || doc.Plugins is not { Length: > 0 })
            return DefaultDocument();
        // 自动补齐后续版本新增的内置标准插件，保留管理员已有配置
        var privacy = AllowedPrivacyLevels.Contains(doc.TelemetryPrivacyLevel, StringComparer.Ordinal)
            ? doc.TelemetryPrivacyLevel
            : "L1";
        var existingIds = doc.Plugins.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var missing = StarterPlugins().Where(p => !existingIds.Contains(p.Id)).ToArray();
        return doc with
        {
            TelemetryPrivacyLevel = privacy,
            Plugins = missing.Length == 0 ? doc.Plugins : [.. doc.Plugins, .. missing]
        };
    }

    internal static async Task<object> ReadPolicyAsync(IDataService data, Guid? tenantId, CancellationToken ct)
    {
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        var scopeKey = tenantId.HasValue ? tenantId.Value.ToString("D") : "platform";
        var rows = await db.DshRuntimePolicies.AsNoTracking()
            .Where(x => x.ScopeKey == scopeKey || x.ScopeKey == "platform")
            .ToListAsync(ct).ConfigureAwait(false);
        var exact = rows.FirstOrDefault(x => x.ScopeKey == scopeKey);
        var platform = rows.FirstOrDefault(x => x.ScopeKey == "platform");
        var doc = DeserializeOrDefault(exact?.DocumentJson ?? platform?.DocumentJson);
        var patchYaml = RenderCordisPatchYaml(doc, doc.DefaultVersion);

        return new
        {
            ScopeKey = scopeKey,
            TenantId = tenantId,
            InheritedFromPlatform = tenantId.HasValue && exact is null,
            Revision = exact?.Revision ?? 0,
            UpdatedAt = exact?.UpdatedAt ?? platform?.UpdatedAt,
            Policy = doc,
            PatchYaml = patchYaml
        };
    }

    internal static async Task<string> ReadPatchYamlAsync(IDataService data, Guid? tenantId, CancellationToken ct)
    {
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        var scopeKey = tenantId.HasValue ? tenantId.Value.ToString("D") : "platform";
        var rows = await db.DshRuntimePolicies.AsNoTracking()
            .Where(x => x.ScopeKey == scopeKey || x.ScopeKey == "platform")
            .ToListAsync(ct).ConfigureAwait(false);
        var exact = rows.FirstOrDefault(x => x.ScopeKey == scopeKey);
        var platform = rows.FirstOrDefault(x => x.ScopeKey == "platform");
        var doc = DeserializeOrDefault(exact?.DocumentJson ?? platform?.DocumentJson);
        return RenderCordisPatchYaml(doc, doc.DefaultVersion);
    }

    internal static async Task<object> ResolveEffectiveForMemberAsync(IDataService data, Guid tenant, string subject, CancellationToken ct)
    {
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        var scopeKey = tenant.ToString("D");
        var rows = await db.DshRuntimePolicies.AsNoTracking()
            .Where(x => x.ScopeKey == scopeKey || x.ScopeKey == "platform")
            .ToListAsync(ct).ConfigureAwait(false);
        var exact = rows.FirstOrDefault(x => x.ScopeKey == scopeKey);
        var platform = rows.FirstOrDefault(x => x.ScopeKey == "platform");
        var doc = DeserializeOrDefault(exact?.DocumentJson ?? platform?.DocumentJson);

        var useCanary = !string.IsNullOrWhiteSpace(doc.CanaryVersion) &&
            ((doc.CanarySubjects?.Contains(subject, StringComparer.Ordinal) ?? false) ||
             (doc.CanaryTenants?.Contains(tenant) ?? false));
        var targetVersion = useCanary ? doc.CanaryVersion! : doc.DefaultVersion;
        var release = doc.Releases.FirstOrDefault(r => r.Version == targetVersion)
            ?? doc.Releases.FirstOrDefault(r => r.Version == doc.DefaultVersion)
            ?? doc.Releases[0];

        return new
        {
            TenantId = tenant,
            Subject = subject,
            TargetVersion = release.Version,
            Channel = useCanary ? "canary" : "default",
            doc.MinCompatibleVersion,
            release.SandboxTemplate,
            release.SandboxImage,
            release.DesktopDownloadUrl,
            release.DesktopSha256,
            doc.Sandbox,
            doc.TelemetryPrivacyLevel,
            EnabledPluginIds = doc.Plugins.Where(p => IsPluginEffectiveEnabled(doc, p)).Select(p => p.Id).ToArray(),
            DisabledPluginIds = doc.Plugins.Where(p => !IsPluginEffectiveEnabled(doc, p)).Select(p => p.Id).ToArray(),
            Plugins = doc.Plugins.Select(p => new
            {
                p.Id,
                p.PackageName,
                p.DisplayName,
                p.Category,
                Enabled = IsPluginEffectiveEnabled(doc, p),
                p.Locked,
                DefaultConfig = ResolvePluginEffectiveConfig(doc, p)
            }).ToArray(),
            PatchYaml = RenderCordisPatchYaml(doc, release.Version)
        };
    }

    internal static async Task SavePolicyAsync(ModelCatalogDbContext db, DshRuntimePolicyInput input, CancellationToken ct)
    {
        var validated = ValidateInput(input);
        var scopeKey = input.TenantId.HasValue ? input.TenantId.Value.ToString("D") : "platform";
        var row = await db.DshRuntimePolicies.FindAsync([scopeKey], ct).ConfigureAwait(false);
        if (input.Revision != (row?.Revision ?? 0)) throw CatalogRules.Conflict("revision");
        if (row is null)
        {
            row = new DshRuntimePolicyRow { ScopeKey = scopeKey };
            db.DshRuntimePolicies.Add(row);
        }
        row.DocumentJson = JsonSerializer.Serialize(validated, JsonSerializerOptions.Web);
        row.UpdatedAt = DateTimeOffset.UtcNow;
        row.Revision++;
    }

    internal static DshRuntimeDocument ValidateInput(DshRuntimePolicyInput input)
    {
        if (input.TenantId == Guid.Empty) throw CatalogRules.Invalid("tenantId");
        var defaultVer = ValidateSemver(input.DefaultVersion, "defaultVersion");
        var minVer = ValidateSemver(input.MinCompatibleVersion, "minCompatibleVersion");
        var canaryVer = string.IsNullOrWhiteSpace(input.CanaryVersion) ? null : ValidateSemver(input.CanaryVersion, "canaryVersion");

        if (input.Releases is not { Length: > 0 and <= 32 }) throw CatalogRules.Invalid("releases");
        var seenVersions = new HashSet<string>(StringComparer.Ordinal);
        var releases = new List<DshReleaseEntry>(input.Releases.Length);
        foreach (var rel in input.Releases)
        {
            if (rel is null) throw CatalogRules.Invalid("releases");
            var v = ValidateSemver(rel.Version, "releases");
            if (!seenVersions.Add(v)) throw CatalogRules.Invalid("releases");
            if (!AllowedChannels.Contains(rel.Channel, StringComparer.Ordinal)) throw CatalogRules.Invalid("releases");
            if (!AllowedReleaseStatuses.Contains(rel.Status, StringComparer.Ordinal)) throw CatalogRules.Invalid("releases");
            var tpl = CatalogRules.Id(rel.SandboxTemplate);
            var img = ValidateImageTag(rel.SandboxImage);
            var url = ValidateHttpsUrlOrNull(rel.DesktopDownloadUrl, "desktopDownloadUrl");
            var sha = ValidateSha256OrNull(rel.DesktopSha256);
            var notes = CleanLine(rel.ReleaseNotes, 400, "releaseNotes");
            var pub = CleanLine(rel.PublishedAt, 32, "publishedAt");
            releases.Add(new DshReleaseEntry(v, rel.Channel, rel.Status, tpl, img, url, sha, notes, pub));
        }

        if (!seenVersions.Contains(defaultVer)) throw CatalogRules.Invalid("defaultVersion");
        if (canaryVer is not null && !seenVersions.Contains(canaryVer)) throw CatalogRules.Invalid("canaryVersion");

        var sbx = input.Sandbox ?? throw CatalogRules.Invalid("sandbox");
        if (!AllowedSandboxModes.Contains(sbx.Mode, StringComparer.Ordinal) ||
            sbx.DshPort is < 1024 or > 65535 ||
            sbx.DesktopVerifyPort is < 1024 or > 65535 ||
            sbx.IdlePauseMinutes is < 5 or > 1440 ||
            sbx.MaxInstances is < 1 or > 100_000)
            throw CatalogRules.Invalid("sandbox");

        if (input.Plugins is not { Length: > 0 and <= 64 }) throw CatalogRules.Invalid("plugins");
        var seenPluginIds = new HashSet<string>(StringComparer.Ordinal);
        var plugins = new List<DshPluginPolicyItem>(input.Plugins.Length);
        foreach (var item in input.Plugins)
        {
            if (item is null) throw CatalogRules.Invalid("plugins");
            var pid = CatalogRules.Id(item.Id);
            if (!seenPluginIds.Add(pid)) throw CatalogRules.Invalid("plugins");
            var pkg = ValidatePackageName(item.PackageName);
            var display = CatalogRules.Label(item.DisplayName);
            if (!AllowedPluginCategories.Contains(item.Category, StringComparer.Ordinal)) throw CatalogRules.Invalid("plugins");
            var summary = CleanLine(item.Summary, 300, "plugins");
            var entryPath = ValidateSafeEntryPath(item.EntryPath);
            var enabled = item.Mandatory || item.DefaultEnabled;
            Dictionary<string, JsonElement>? cfg = null;
            if (item.DefaultConfig is { Count: > 0 })
            {
                if (item.DefaultConfig.Count > 32) throw CatalogRules.Invalid("plugins");
                cfg = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var (k, val) in item.DefaultConfig)
                {
                    if (!ConfigKeyRegex().IsMatch(k)) throw CatalogRules.Invalid("plugins");
                    ValidateScalarOrSimpleJson(val);
                    cfg[k] = val.Clone();
                }
            }
            plugins.Add(new DshPluginPolicyItem(
                pid, pkg, display, item.Category, summary, entryPath,
                item.PreseededInDistribution, item.Mandatory, enabled, item.Locked || item.Mandatory, cfg));
        }

        // 确保核心必需插件不可被移除或停用
        foreach (var requiredId in new[] { "jx-brand-theme", "jx-desktop-account" })
        {
            var found = plugins.FirstOrDefault(p => p.Id == requiredId);
            if (found is null || !found.DefaultEnabled) throw CatalogRules.Invalid("plugins");
        }

        var canaryTenants = (input.CanaryTenants ?? []).Where(x => x != Guid.Empty).Distinct().Order().ToArray();
        var canarySubjects = (input.CanarySubjects ?? [])
            .Select(x => x?.Trim() ?? "")
            .Where(x => x.Length > 0)
            .Select(x => x.Length <= 128 && !x.Any(char.IsControl) ? x : throw CatalogRules.Invalid("canarySubjects"))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var privacyLevel = string.IsNullOrWhiteSpace(input.TelemetryPrivacyLevel)
            ? "L1"
            : input.TelemetryPrivacyLevel.Trim();
        if (!AllowedPrivacyLevels.Contains(privacyLevel, StringComparer.Ordinal))
            throw CatalogRules.Invalid("telemetryPrivacyLevel");

        return new DshRuntimeDocument(
            defaultVer,
            minVer,
            canaryVer,
            canaryTenants,
            canarySubjects,
            [.. releases],
            sbx,
            [.. plugins],
            privacyLevel);
    }

    internal static string RenderCordisPatchYaml(DshRuntimeDocument doc, string targetVersion)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 由匠心平台后端自动生成的锁定层配置补丁（cordis.patch.yml），请勿手工编辑。");
        sb.AppendLine("# 目标 DSH 版本：" + targetVersion + " · 沙箱运行模式：" + doc.Sandbox.Mode);

        if (doc.Sandbox.DisableUserPluginInstall)
        {
            sb.AppendLine("- id: tool-plugin-manager");
            sb.AppendLine("  disabled: true");
            sb.AppendLine("- id: plugin-manager");
            sb.AppendLine("  disabled: true");
            sb.AppendLine("- id: ui-plugin-manager");
            sb.AppendLine("  disabled: true");
        }

        var inserts = new List<DshPluginPolicyItem>();
        foreach (var plugin in doc.Plugins)
        {
            var enabled = IsPluginEffectiveEnabled(doc, plugin);
            var effectiveConfig = ResolvePluginEffectiveConfig(doc, plugin);
            if (plugin.PreseededInDistribution)
            {
                if (!enabled)
                {
                    sb.AppendLine("- id: " + plugin.Id);
                    sb.AppendLine("  disabled: true");
                }
                else if (effectiveConfig is { Count: > 0 })
                {
                    sb.AppendLine("- id: " + plugin.Id);
                    sb.AppendLine("  disabled: false");
                    AppendYamlConfig(sb, "  ", effectiveConfig);
                }
            }
            else if (enabled)
            {
                inserts.Add(plugin with { DefaultConfig = effectiveConfig });
            }
        }

        if (inserts.Count > 0)
        {
            sb.AppendLine("- insert:");
            foreach (var plugin in inserts)
            {
                sb.AppendLine("    - id: " + plugin.Id);
                sb.AppendLine("      name: " + SingleQuoteYaml(plugin.EntryPath));
                if (plugin.DefaultConfig is { Count: > 0 })
                    AppendYamlConfig(sb, "      ", plugin.DefaultConfig);
            }
        }

        return sb.ToString();
    }

    internal static async Task<string> ResolveTelemetryPrivacyLevelAsync(IDataService data, Guid tenant, CancellationToken ct)
    {
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        var scopeKey = tenant.ToString("D");
        var rows = await db.DshRuntimePolicies.AsNoTracking()
            .Where(x => x.ScopeKey == scopeKey || x.ScopeKey == "platform")
            .ToListAsync(ct).ConfigureAwait(false);
        var exact = rows.FirstOrDefault(x => x.ScopeKey == scopeKey);
        var platform = rows.FirstOrDefault(x => x.ScopeKey == "platform");
        var doc = DeserializeOrDefault(exact?.DocumentJson ?? platform?.DocumentJson);
        return doc.TelemetryPrivacyLevel;
    }

    private static bool IsPluginEffectiveEnabled(DshRuntimeDocument doc, DshPluginPolicyItem plugin)
    {
        if (plugin.Id == "jx-telemetry-reporter" && doc.TelemetryPrivacyLevel == "disabled")
            return false;
        return plugin.Mandatory || plugin.DefaultEnabled;
    }

    private static Dictionary<string, JsonElement>? ResolvePluginEffectiveConfig(DshRuntimeDocument doc, DshPluginPolicyItem plugin)
    {
        if (plugin.Id != "jx-telemetry-reporter") return plugin.DefaultConfig;
        var clone = plugin.DefaultConfig is not null
            ? new Dictionary<string, JsonElement>(plugin.DefaultConfig, StringComparer.Ordinal)
            : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        clone["privacyLevel"] = JsonSerializer.SerializeToElement(doc.TelemetryPrivacyLevel);
        return clone;
    }

    private static void AppendYamlConfig(StringBuilder sb, string indent, Dictionary<string, JsonElement> config)
    {
        sb.AppendLine(indent + "config:");
        foreach (var (key, val) in config.OrderBy(x => x.Key, StringComparer.Ordinal))
            sb.AppendLine(indent + "  " + key + ": " + FormatYamlValue(val));
    }

    private static string FormatYamlValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Number => element.GetRawText(),
        JsonValueKind.String => SingleQuoteYaml(element.GetString() ?? ""),
        JsonValueKind.Null => "null",
        _ => element.GetRawText()
    };

    private static string SingleQuoteYaml(string value) =>
        "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string ValidateSemver(string? value, string field) =>
        value is not null && SemverRegex().IsMatch(value) ? value : throw CatalogRules.Invalid(field);

    private static string ValidatePackageName(string? value) =>
        value is not null && PackageNameRegex().IsMatch(value) ? value : throw CatalogRules.Invalid("plugins");

    private static string ValidateSafeEntryPath(string? value) =>
        value is not null && SafeEntryPathRegex().IsMatch(value) && !value.Contains("../..", StringComparison.Ordinal)
            ? value
            : throw CatalogRules.Invalid("plugins");

    private static string ValidateImageTag(string? value) =>
        value is not null && ImageTagRegex().IsMatch(value) ? value : throw CatalogRules.Invalid("releases");

    private static string? ValidateHttpsUrlOrNull(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Length > 512 || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.UserInfo.Length != 0)
            throw CatalogRules.Invalid(field);
        return uri.AbsoluteUri;
    }

    private static string? ValidateSha256OrNull(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim().ToLowerInvariant();
        if (trimmed.Length != 64 || !trimmed.All(Uri.IsHexDigit)) throw CatalogRules.Invalid("desktopSha256");
        return trimmed;
    }

    private static string CleanLine(string? value, int maxLen, string field)
    {
        var trimmed = (value ?? "").Trim();
        if (trimmed.Length > maxLen || trimmed.Any(char.IsControl)) throw CatalogRules.Invalid(field);
        return trimmed;
    }

    private static void ValidateScalarOrSimpleJson(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Number:
            case JsonValueKind.Null:
                return;
            case JsonValueKind.String:
                var s = element.GetString() ?? "";
                if (s.Length > 256 || s.Any(char.IsControl)) throw CatalogRules.Invalid("plugins");
                return;
            default:
                throw CatalogRules.Invalid("plugins");
        }
    }

    [GeneratedRegex(@"\A\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]{1,40})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex SemverRegex();

    [GeneratedRegex(@"\A(?:@[a-z0-9][a-z0-9._-]{0,60}/)?[a-z0-9][a-z0-9._-]{0,80}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PackageNameRegex();

    [GeneratedRegex(@"\A\.\./node_modules/(?:@[a-z0-9._-]+/)?[a-z0-9._-]+/[A-Za-z0-9._/-]+\.m?js\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafeEntryPathRegex();

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._/-]{0,120}:[A-Za-z0-9._-]{1,80}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ImageTagRegex();

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]{0,47}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ConfigKeyRegex();
}
