using System.Net;
using System.Text.Json;
using Kun.Errors;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

internal sealed record SystemBasicParams(
    string SystemName = "匠心工业智能体平台",
    string SystemVersion = "v1.0.0",
    string Copyright = "© 2026 匠心工业智能体平台",
    string? CompanyAddress = null,
    string? SystemDescription = null,
    bool StandingSwitch = true,
    int OrgLevel = 9,
    int PositionLevel = 9,
    string DefaultPositionName = "员工");

internal sealed record SystemScheduleSettings(
    string DefaultView = "dayGridMonth",
    bool ShowLunarCalendar = true,
    int FirstDay = 1,
    int DefaultDurationMinutes = 60);

internal sealed record SystemLogSettings(
    bool RecordOperateLog = true,
    bool RecordErrorLog = true,
    bool AutoCleanEnabled = false,
    int CleanPeriodDays = 30);

internal sealed record SystemLoginPolicy(
    string SingleLoginMode = "concurrent",
    int MaxConcurrentSessions = 5,
    int SessionTimeoutMinutes = 480,
    int MaxFailedAttempts = 5,
    string LockoutMode = "lock",
    int LockoutMinutes = 15,
    bool EnableCaptcha = false,
    string CaptchaTrigger = "after_failures",
    int CaptchaLength = 4,
    bool LastLoginPromptEnabled = false,
    bool IpWhitelistEnabled = false,
    IReadOnlyList<string>? IpWhitelist = null);

internal sealed record SystemPasswordPolicy(
    bool PeriodicUpdateEnabled = false,
    int UpdateCycleDays = 90,
    int RemindAdvanceDays = 7,
    bool StrengthLimitEnabled = true,
    bool MinLengthEnabled = true,
    int MinLength = 8,
    bool RequireDigit = true,
    bool RequireLowercase = true,
    bool RequireUppercase = false,
    bool RequireSymbol = false,
    bool DisallowOldPasswords = true,
    int OldPasswordCount = 5,
    bool ForceChangeInitialPassword = true,
    string NewUserDefaultPassword = "Jx@123456")
{
    public override string ToString() => nameof(SystemPasswordPolicy);
}

internal sealed record SystemSettingsInput(
    long Revision,
    SystemBasicParams? Basic,
    SystemScheduleSettings? Schedule,
    SystemLogSettings? Log,
    SystemLoginPolicy? LoginPolicy,
    SystemPasswordPolicy? PasswordPolicy)
{
    public override string ToString() => nameof(SystemSettingsInput);
}

internal sealed record SystemSettingsView(
    long Revision,
    SystemBasicParams Basic,
    SystemScheduleSettings Schedule,
    SystemLogSettings Log,
    SystemLoginPolicy LoginPolicy,
    SystemPasswordPolicy PasswordPolicy,
    DateTimeOffset? UpdatedAt);

internal sealed record SystemSettingsDocument(
    SystemBasicParams Basic,
    SystemScheduleSettings Schedule,
    SystemLogSettings Log,
    SystemLoginPolicy LoginPolicy,
    SystemPasswordPolicy PasswordPolicy,
    DateTimeOffset? UpdatedAt)
{
    internal const int ConfigRowId = 2;
    internal const int MaxIpEntries = 64;
    private static readonly JsonSerializerOptions Storage = new(JsonSerializerDefaults.Web);
    private static readonly int[] AllowedDurations = [30, 60, 90, 120, 180];
    private static readonly int[] AllowedCleanDays = [7, 15, 30, 90, 180];

    internal static SystemSettingsDocument Default { get; } = new(
        new SystemBasicParams(),
        new SystemScheduleSettings(),
        new SystemLogSettings(),
        new SystemLoginPolicy(IpWhitelist: []),
        new SystemPasswordPolicy(),
        null);

    internal static string Serialize(SystemSettingsDocument document) => JsonSerializer.Serialize(document, Storage);

    internal static SystemSettingsDocument Parse(string json)
    {
        var parsed = JsonSerializer.Deserialize<SystemSettingsDocument>(json, Storage);
        if (parsed is null) return Default;
        var basic = parsed.Basic ?? Default.Basic;
        var schedule = parsed.Schedule ?? Default.Schedule;
        var log = parsed.Log ?? Default.Log;
        var login = parsed.LoginPolicy is { } lp
            ? lp with { IpWhitelist = lp.IpWhitelist ?? [] }
            : Default.LoginPolicy;
        var password = parsed.PasswordPolicy ?? Default.PasswordPolicy;
        return new(basic, schedule, log, login, password, parsed.UpdatedAt);
    }

    internal static SystemSettingsDocument Normalize(SystemSettingsInput input, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Basic is not { } rawBasic) throw Invalid("basic");
        if (input.Schedule is not { } rawSchedule) throw Invalid("schedule");
        if (input.Log is not { } rawLog) throw Invalid("log");
        if (input.LoginPolicy is not { } rawLogin) throw Invalid("loginPolicy");
        if (input.PasswordPolicy is not { } rawPassword) throw Invalid("passwordPolicy");

        var sysName = RequiredText(rawBasic.SystemName, 1, 80, "basic/systemName");
        var sysVersion = RequiredText(rawBasic.SystemVersion, 1, 40, "basic/systemVersion");
        var copyright = OptionalText(rawBasic.Copyright, 160, "basic/copyright") ?? "";
        var address = OptionalText(rawBasic.CompanyAddress, 200, "basic/companyAddress");
        var description = OptionalText(rawBasic.SystemDescription, 500, "basic/systemDescription");
        if (rawBasic.OrgLevel is < 1 or > 9) throw Invalid("basic/orgLevel");
        if (rawBasic.PositionLevel is < 1 or > 9) throw Invalid("basic/positionLevel");
        var defaultPos = RequiredText(rawBasic.DefaultPositionName, 1, 64, "basic/defaultPositionName");
        var basic = new SystemBasicParams(
            sysName,
            sysVersion,
            copyright,
            address,
            description,
            rawBasic.StandingSwitch,
            rawBasic.OrgLevel,
            rawBasic.PositionLevel,
            defaultPos);

        if (rawSchedule.DefaultView is not ("dayGridMonth" or "timeGridWeek" or "timeGridDay"))
            throw Invalid("schedule/defaultView");
        if (rawSchedule.FirstDay is < 0 or > 6)
            throw Invalid("schedule/firstDay");
        if (!AllowedDurations.Contains(rawSchedule.DefaultDurationMinutes))
            throw Invalid("schedule/defaultDurationMinutes");
        var schedule = new SystemScheduleSettings(
            rawSchedule.DefaultView,
            rawSchedule.ShowLunarCalendar,
            rawSchedule.FirstDay,
            rawSchedule.DefaultDurationMinutes);

        if (!AllowedCleanDays.Contains(rawLog.CleanPeriodDays))
            throw Invalid("log/cleanPeriodDays");
        var log = new SystemLogSettings(
            rawLog.RecordOperateLog,
            rawLog.RecordErrorLog,
            rawLog.AutoCleanEnabled,
            rawLog.CleanPeriodDays);

        if (rawLogin.SingleLoginMode is not ("single" or "concurrent"))
            throw Invalid("loginPolicy/singleLoginMode");
        if (rawLogin.MaxConcurrentSessions is < 1 or > 100)
            throw Invalid("loginPolicy/maxConcurrentSessions");
        if (rawLogin.SessionTimeoutMinutes is < 5 or > 43200)
            throw Invalid("loginPolicy/sessionTimeoutMinutes");
        if (rawLogin.MaxFailedAttempts != 0 && rawLogin.MaxFailedAttempts is < 3 or > 100)
            throw Invalid("loginPolicy/maxFailedAttempts");
        if (rawLogin.LockoutMode is not ("lock" or "delay"))
            throw Invalid("loginPolicy/lockoutMode");
        if (rawLogin.LockoutMinutes is < 1 or > 1440)
            throw Invalid("loginPolicy/lockoutMinutes");
        if (rawLogin.CaptchaTrigger is not ("after_failures" or "always"))
            throw Invalid("loginPolicy/captchaTrigger");
        if (rawLogin.CaptchaLength is < 3 or > 6)
            throw Invalid("loginPolicy/captchaLength");
        var whitelist = NormalizeIpList(rawLogin.IpWhitelist, "loginPolicy/ipWhitelist");
        if (rawLogin.IpWhitelistEnabled && whitelist.Length == 0)
            throw Invalid("loginPolicy/ipWhitelist");
        var login = new SystemLoginPolicy(
            rawLogin.SingleLoginMode,
            rawLogin.MaxConcurrentSessions,
            rawLogin.SessionTimeoutMinutes,
            rawLogin.MaxFailedAttempts,
            rawLogin.LockoutMode,
            rawLogin.LockoutMinutes,
            rawLogin.EnableCaptcha,
            rawLogin.CaptchaTrigger,
            rawLogin.CaptchaLength,
            rawLogin.LastLoginPromptEnabled,
            rawLogin.IpWhitelistEnabled,
            whitelist);

        if (rawPassword.UpdateCycleDays is < 1 or > 365)
            throw Invalid("passwordPolicy/updateCycleDays");
        if (rawPassword.RemindAdvanceDays is < 1 or > 90 ||
            (rawPassword.PeriodicUpdateEnabled && rawPassword.RemindAdvanceDays > rawPassword.UpdateCycleDays))
            throw Invalid("passwordPolicy/remindAdvanceDays");
        if (rawPassword.MinLength is < 8 or > 128)
            throw Invalid("passwordPolicy/minLength");
        if (rawPassword.OldPasswordCount is < 1 or > 24)
            throw Invalid("passwordPolicy/oldPasswordCount");

        var defaultPwd = rawPassword.NewUserDefaultPassword;
        if (string.IsNullOrEmpty(defaultPwd) ||
            defaultPwd.Length is < 8 or > 128 ||
            char.IsWhiteSpace(defaultPwd[0]) ||
            char.IsWhiteSpace(defaultPwd[^1]) ||
            HasControl(defaultPwd))
        {
            throw Invalid("passwordPolicy/newUserDefaultPassword");
        }

        var password = new SystemPasswordPolicy(
            rawPassword.PeriodicUpdateEnabled,
            rawPassword.UpdateCycleDays,
            rawPassword.RemindAdvanceDays,
            rawPassword.StrengthLimitEnabled,
            rawPassword.MinLengthEnabled,
            rawPassword.MinLength,
            rawPassword.RequireDigit,
            rawPassword.RequireLowercase,
            rawPassword.RequireUppercase,
            rawPassword.RequireSymbol,
            rawPassword.DisallowOldPasswords,
            rawPassword.OldPasswordCount,
            rawPassword.ForceChangeInitialPassword,
            defaultPwd);

        if (ViolationForText(defaultPwd, password) is not null)
            throw Invalid("passwordPolicy/newUserDefaultPassword");

        return new(basic, schedule, log, login, password, now);
    }

    internal static string? ViolationForText(string text, SystemPasswordPolicy policy)
    {
        var minLen = policy.StrengthLimitEnabled && policy.MinLengthEnabled ? Math.Max(8, policy.MinLength) : 8;
        if (text.Length < minLen) return "minLength=" + minLen;
        if (text.Length > 128) return "maxLength=128";
        if (!policy.StrengthLimitEnabled) return null;
        if (policy.RequireDigit && !text.Any(char.IsAsciiDigit)) return "requireDigit";
        if (policy.RequireLowercase && !text.Any(char.IsAsciiLetterLower)) return "requireLowercase";
        if (policy.RequireUppercase && !text.Any(char.IsAsciiLetterUpper)) return "requireUppercase";
        if (policy.RequireSymbol && !text.Any(IsSymbolChar)) return "requireSymbol";
        return null;
    }

    internal static bool IsSymbolChar(char ch) =>
        !char.IsLetterOrDigit(ch) && !char.IsWhiteSpace(ch) && !char.IsControl(ch);

    internal static bool AllowsIp(IReadOnlyList<string>? entries, string? remoteAddress)
    {
        if (entries is null || entries.Count == 0) return true;
        if (string.IsNullOrWhiteSpace(remoteAddress)) return false;
        if (!IPAddress.TryParse(remoteAddress.Trim(), out var candidate)) return false;
        if (candidate.IsIPv4MappedToIPv6) candidate = candidate.MapToIPv4();
        // 本机回环始终允许，防止管理员误锁本机控制台。
        if (IPAddress.IsLoopback(candidate)) return true;

        foreach (var entry in entries)
        {
            if (entry.Contains('/', StringComparison.Ordinal))
            {
                if (IPNetwork.TryParse(entry, out var network) && network.Contains(candidate))
                    return true;
            }
            else if (IPAddress.TryParse(entry, out var allowed))
            {
                if (allowed.IsIPv4MappedToIPv6) allowed = allowed.MapToIPv4();
                if (allowed.Equals(candidate)) return true;
            }
        }
        return false;
    }

    private static string[] NormalizeIpList(IReadOnlyList<string>? values, string field)
    {
        if (values is null || values.Count == 0) return [];
        if (values.Count > MaxIpEntries) throw Invalid(field);
        var result = new List<string>();
        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var trimmed = raw.Trim();
            string canonical;
            if (trimmed.Contains('/', StringComparison.Ordinal))
            {
                if (!IPNetwork.TryParse(trimmed, out var network)) throw Invalid(field);
                canonical = $"{network.BaseAddress}/{network.PrefixLength}";
            }
            else
            {
                if (!IPAddress.TryParse(trimmed, out var ip)) throw Invalid(field);
                if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
                canonical = ip.ToString();
            }
            if (!result.Contains(canonical, StringComparer.OrdinalIgnoreCase))
                result.Add(canonical);
        }
        if (result.Count > MaxIpEntries) throw Invalid(field);
        return [.. result];
    }

    private static ErrorException Invalid(string field) => new(new Error(PlatformErrors.InputInvalid) { Pointer = "#/" + field });

    private static bool HasControl(string text) => text.Any(char.IsControl);

    private static string RequiredText(string? value, int min, int max, string field)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length < min || trimmed.Length > max || HasControl(trimmed))
            throw Invalid(field);
        return trimmed;
    }

    private static string? OptionalText(string? value, int max, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Length > max || HasControl(trimmed)) throw Invalid(field);
        return trimmed;
    }
}

/// <summary>
/// 平台级系统参数与安全策略服务（<c>/api/integrations/system-settings</c>）：
/// 复用全局配置表行（<c>Id = 2</c>）以修订号乐观并发保存基础参数、日程设置、日志设置、登录策略与密码策略，并向认证与会话流水线提供运行期策略快照。
/// </summary>
internal sealed class SystemSettingsService(IdentityAccountContext context)
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);
    private Snapshot? _cached;

    private sealed record Snapshot(long Revision, SystemSettingsDocument Document, DateTimeOffset ExpiresAt);

    internal SystemSettingsDocument? ActiveCached()
    {
        var snap = Volatile.Read(ref _cached);
        return snap is { Revision: > 0 } ? snap.Document : null;
    }

    internal async ValueTask<SystemSettingsDocument?> ActiveAsync(CancellationToken ct)
    {
        var now = context.Now;
        var snap = Volatile.Read(ref _cached);
        if (snap is not null && snap.ExpiresAt > now)
            return snap.Revision > 0 ? snap.Document : null;

        var (revision, doc) = await ReadAsync(ct).ConfigureAwait(false);
        Volatile.Write(ref _cached, new Snapshot(revision, doc, now + CacheTtl));
        return revision > 0 ? doc : null;
    }

    internal async Task<(long Revision, SystemSettingsDocument Document)> ReadAsync(CancellationToken ct)
    {
        using var platform = context.TenantScope(null);
        await using var session = await context.OpenAsync(ct).ConfigureAwait(false);
        var row = await session.Context.EnterpriseProfileConfig.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == SystemSettingsDocument.ConfigRowId, ct)
            .ConfigureAwait(false);
        if (row is null || row.Revision == 0)
            return (0L, SystemSettingsDocument.Default);
        return (row.Revision, SystemSettingsDocument.Parse(row.Document));
    }

    internal async Task<SystemSettingsView> ViewAsync(CancellationToken ct)
    {
        var (revision, doc) = await ReadAsync(ct).ConfigureAwait(false);
        Volatile.Write(ref _cached, new Snapshot(revision, doc, context.Now + CacheTtl));
        return new(revision, doc.Basic, doc.Schedule, doc.Log, doc.LoginPolicy, doc.PasswordPolicy, doc.UpdatedAt);
    }

    internal async Task EditAsync(SystemSettingsInput input, CancellationToken ct)
    {
        var now = context.Now;
        var document = SystemSettingsDocument.Normalize(input, now);
        var serialized = SystemSettingsDocument.Serialize(document);

        using var platform = context.TenantScope(null);
        await using var session = await context.OpenAsync(ct).ConfigureAwait(false);
        var db = session.Context;
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync(
            "SELECT pg_advisory_xact_lock(hashtextextended('qian.identity:system_settings', 0))", ct)
            .ConfigureAwait(false);

        var row = await db.EnterpriseProfileConfig
            .SingleOrDefaultAsync(x => x.Id == SystemSettingsDocument.ConfigRowId, ct)
            .ConfigureAwait(false);

        long nextRevision;
        if (row is null)
        {
            if (input.Revision != 0)
                throw new ErrorException(new Error(PlatformErrors.Conflict) { Pointer = "#/revision" });
            nextRevision = 1;
            db.EnterpriseProfileConfig.Add(new EnterpriseProfileConfigRow
            {
                Id = SystemSettingsDocument.ConfigRowId,
                Revision = nextRevision,
                Document = serialized
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        else
        {
            if (row.Revision != input.Revision)
                throw new ErrorException(new Error(PlatformErrors.Conflict) { Pointer = "#/revision" });
            nextRevision = input.Revision + 1;
            var changed = await db.EnterpriseProfileConfig
                .Where(x => x.Id == SystemSettingsDocument.ConfigRowId && x.Revision == input.Revision)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(x => x.Document, serialized)
                    .SetProperty(x => x.Revision, nextRevision), ct)
                .ConfigureAwait(false);
            if (changed != 1)
                throw new ErrorException(new Error(PlatformErrors.Conflict) { Pointer = "#/revision" });
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        Volatile.Write(ref _cached, new Snapshot(nextRevision, document, now + CacheTtl));
    }
}
