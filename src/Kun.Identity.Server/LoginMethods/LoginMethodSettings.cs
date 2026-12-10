using System.Text.Json;
using Kun.Errors;

namespace Kun.Identity.Server;

/// <summary>登录方式的标识；<see cref="All"/> 的顺序是从没配过时的缺省顺序。</summary>
internal static class LoginMethodIds
{
    internal const string Password = "password", Wechat = "wechat", Sms = "sms", Email = "email", Sso = "sso";
    internal static readonly string[] All = [Password, Wechat, Sms, Email, Sso];
}

/// <summary>登录入口：网页登录页（管理端控制台）与客户端（桌面端这类公开客户端打开的登录窗口）。</summary>
internal static class LoginSurfaces
{
    internal const string Web = "web", Desktop = "desktop";
}

/// <summary>一种登录方式在两个入口上开不开；列表里的顺序就是登录页上的顺序。</summary>
internal sealed record LoginMethodSetting(string Id, bool Web, bool Desktop)
{
    internal bool EnabledOn(string surface) => surface == LoginSurfaces.Desktop ? Desktop : Web;
}

/// <summary>企业单点登录：默认企业域名（即租户号，登录页预填）、域名后缀（只用于显示）、允不允许按企业名称搜索、关联的企业邮箱域名（用于邮箱登录智能分流引导）。</summary>
internal sealed record SsoSetting(
    string? DefaultDomain = null,
    string? DomainSuffix = null,
    bool SearchEnabled = false,
    IReadOnlyList<string>? EmailDomains = null);

/// <summary>邮箱验证码登录策略：是否仅允许指定企业邮箱域名列表登录与注册。</summary>
internal sealed record EmailLoginSetting(bool EnterpriseOnly = false, IReadOnlyList<string>? AllowedDomains = null)
{
    internal bool AllowsEmail(string normalizedEmail)
    {
        if (!EnterpriseOnly) return true;
        var at = normalizedEmail.LastIndexOf('@');
        if (at <= 0 || at == normalizedEmail.Length - 1) return false;
        var domain = normalizedEmail[(at + 1)..].ToLowerInvariant();
        return (AllowedDomains ?? []).Contains(domain, StringComparer.Ordinal);
    }
}

/// <summary>管理端提交的微信小程序登录设置：AppSecret 仅在轮换时传入明文，不回显。</summary>
internal sealed record WechatSettingInput(
    bool Enabled = false,
    string? AppId = null,
    string? AppSecret = null,
    bool ClearAppSecret = false,
    string? EnvironmentVersion = null,
    bool QuickLoginEnabled = true)
{
    public override string ToString() => nameof(WechatSettingInput);
}

/// <summary>库里保存的微信小程序设置：AppSecret 仅保存经 DataProtection 加密后的密文。</summary>
internal sealed record WechatStoredSetting(
    bool Enabled = false,
    string? AppId = null,
    string? ProtectedAppSecret = null,
    string EnvironmentVersion = "release",
    bool QuickLoginEnabled = true)
{
    public override string ToString() => nameof(WechatStoredSetting);
}

/// <summary>登录页上的用户服务协议与隐私政策链接，只收 https；都为空时登录页不显示协议那一行。</summary>
internal sealed record TermsSetting(string? ServiceUrl = null, string? PrivacyUrl = null);

/// <summary>管理接口写入的请求体：带读取时的修订号；扩展的 email 与 wechat 可省略以兼容旧调用方。</summary>
internal sealed record LoginMethodsInput(
    long Revision,
    IReadOnlyList<LoginMethodSetting>? Methods,
    SsoSetting? Sso,
    TermsSetting? Terms,
    EmailLoginSetting? Email = null,
    WechatSettingInput? Wechat = null,
    bool? RegistrationEnabled = null)
{
    public override string ToString() => nameof(LoginMethodsInput);
}

/// <summary>平台级的登录方式设置（身份数据库 <c>login_method_config</c> 的一行文档）。</summary>
internal sealed record LoginMethodDocument(
    IReadOnlyList<LoginMethodSetting> Methods,
    SsoSetting Sso,
    TermsSetting Terms,
    EmailLoginSetting Email,
    WechatStoredSetting Wechat,
    bool? RegistrationEnabled = null)
{
    internal const int MaxDomains = 32;
    private static readonly JsonSerializerOptions Storage = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// 从没配过时的缺省值，等于配置以前的行为：网页登录页账号密码在前，其余照可用状态显示；客户端不显示账号密码，
    /// 第一个可用的（缺省是微信扫码）就是首选。企业 SSO 不填默认企业域名、不开搜索；邮箱不限制后缀；微信默认开启已绑定快速登录。
    /// </summary>
    internal static LoginMethodDocument Default { get; } = new(
        [new(LoginMethodIds.Password, true, false), new(LoginMethodIds.Wechat, true, true), new(LoginMethodIds.Sms, true, true),
            new(LoginMethodIds.Email, true, true), new(LoginMethodIds.Sso, true, true)],
        new SsoSetting(null, null, false, []),
        new TermsSetting(),
        new EmailLoginSetting(false, []),
        new WechatStoredSetting(false, null, null, "release", true));

    private sealed record Stored(
        List<LoginMethodSetting>? Methods,
        SsoSetting? Sso,
        TermsSetting? Terms,
        EmailLoginSetting? Email = null,
        WechatStoredSetting? Wechat = null,
        bool? RegistrationEnabled = null);

    internal static string Serialize(LoginMethodDocument document) =>
        JsonSerializer.Serialize(new Stored([.. document.Methods], document.Sso, document.Terms, document.Email, document.Wechat, document.RegistrationEnabled), Storage);

    // 读回存着的文档：不认识或重复的方式丢掉，缺了的按缺省值补在后面；老文档没有 Email / Wechat 字段时按缺省值补齐。
    internal static LoginMethodDocument Parse(string json)
    {
        var stored = JsonSerializer.Deserialize<Stored>(json, Storage);
        var methods = new List<LoginMethodSetting>();
        foreach (var method in stored?.Methods ?? [])
            if (method is not null && LoginMethodIds.All.Contains(method.Id) && methods.TrueForAll(item => item.Id != method.Id)) methods.Add(method);
        foreach (var method in Default.Methods)
            if (methods.TrueForAll(item => item.Id != method.Id)) methods.Add(method);
        var sso = stored?.Sso is { } rawSso
            ? rawSso with { EmailDomains = rawSso.EmailDomains ?? [] }
            : Default.Sso;
        var email = stored?.Email is { } rawEmail
            ? new EmailLoginSetting(rawEmail.EnterpriseOnly, rawEmail.AllowedDomains ?? [])
            : Default.Email;
        var wechat = stored?.Wechat is { } rawWechat
            ? rawWechat with { EnvironmentVersion = rawWechat.EnvironmentVersion is "release" or "trial" or "develop" ? rawWechat.EnvironmentVersion : "release" }
            : Default.Wechat;
        return new(methods, sso, stored?.Terms ?? new TermsSetting(), email, wechat, stored?.RegistrationEnabled);
    }

    /// <summary>核对并规整管理接口写入的设置；不合规时抛 INPUT_INVALID，pointer 指到出错的字段。</summary>
    internal static LoginMethodDocument Normalize(
        LoginMethodsInput input,
        WechatStoredSetting? existingWechat = null,
        Func<string, string>? protectSecret = null,
        WechatChannelOptions? deploymentWechat = null,
        bool? existingRegistrationEnabled = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        var methods = input.Methods;
        if (methods is null || methods.Count != LoginMethodIds.All.Length || methods.Any(method => method is null || !LoginMethodIds.All.Contains(method.Id)) ||
            methods.Select(method => method.Id).Distinct(StringComparer.Ordinal).Count() != methods.Count) throw Invalid("methods");
        if (input.Sso is not { } sso) throw Invalid("sso");
        var domain = Optional(sso.DefaultDomain)?.ToLowerInvariant();
        if (domain is not null && !TenantCode(domain)) throw Invalid("sso/defaultDomain");
        var suffix = Optional(sso.DomainSuffix)?.ToLowerInvariant();
        if (suffix is not null && !DomainSuffix(suffix)) throw Invalid("sso/domainSuffix");
        var ssoEmailDomains = NormalizeDomains(sso.EmailDomains, "sso/emailDomains");
        if (input.Terms is not { } terms) throw Invalid("terms");
        var service = HttpsUrl(Optional(terms.ServiceUrl), "terms/serviceUrl");
        var privacy = HttpsUrl(Optional(terms.PrivacyUrl), "terms/privacyUrl");

        var emailInput = input.Email ?? new EmailLoginSetting(false, []);
        var allowedDomains = NormalizeDomains(emailInput.AllowedDomains, "email/allowedDomains");
        if (emailInput.EnterpriseOnly && allowedDomains.Length == 0) throw Invalid("email/allowedDomains");
        var normalizedEmail = new EmailLoginSetting(emailInput.EnterpriseOnly, allowedDomains);

        var previousWechat = existingWechat ?? Default.Wechat;
        WechatStoredSetting normalizedWechat;
        if (input.Wechat is not { } wechat)
        {
            normalizedWechat = previousWechat;
        }
        else
        {
            var env = Optional(wechat.EnvironmentVersion)?.ToLowerInvariant() ?? "release";
            if (env is not ("release" or "trial" or "develop")) throw Invalid("wechat/environmentVersion");
            var appId = Optional(wechat.AppId);
            if (appId is not null && (appId.Length > 64 || !appId.All(char.IsAsciiLetterOrDigit))) throw Invalid("wechat/appId");
            var rawSecret = string.IsNullOrWhiteSpace(wechat.AppSecret) ? null : wechat.AppSecret.Trim();
            if (rawSecret is not null && (rawSecret.Length > 512 || rawSecret.Any(char.IsControl))) throw Invalid("wechat/appSecret");
            var protectedSecret = wechat.ClearAppSecret
                ? null
                : rawSecret is not null
                    ? (protectSecret ?? (static s => s))(rawSecret)
                    : previousWechat.ProtectedAppSecret;
            var deploymentReady = deploymentWechat?.IsConfigured == true;
            if (wechat.Enabled && !deploymentReady)
            {
                if (appId is null) throw Invalid("wechat/appId");
                if (protectedSecret is null) throw Invalid("wechat/appSecret");
            }
            if (wechat.Enabled && deploymentReady && appId is not null && !string.Equals(appId, deploymentWechat!.AppId, StringComparison.Ordinal) && protectedSecret is null)
                throw Invalid("wechat/appSecret");
            normalizedWechat = new(wechat.Enabled, appId, protectedSecret, env, wechat.QuickLoginEnabled);
        }

        return new([.. methods.Select(method => new LoginMethodSetting(method.Id, method.Web, method.Desktop))],
            new SsoSetting(domain, suffix, sso.SearchEnabled, ssoEmailDomains),
            new TermsSetting(service, privacy),
            normalizedEmail,
            normalizedWechat,
            input.RegistrationEnabled ?? existingRegistrationEnabled);
    }

    internal static ErrorException Invalid(string field) => new(new Error(PlatformErrors.InputInvalid) { Pointer = "#/" + field });

    private static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // 与租户号同一条规则：小写字母与数字，最长 64。
    private static bool TenantCode(string value) => value.Length <= 64 && value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9');

    // 企业邮箱域名列表：允许带可选前导 @，规整为纯小写域名（至少两段如 company.com），去重后最多 32 个。
    private static string[] NormalizeDomains(IReadOnlyList<string>? values, string field)
    {
        if (values is null || values.Count == 0) return [];
        if (values.Count > MaxDomains) throw Invalid(field);
        var result = new List<string>();
        foreach (var item in values)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            var trimmed = item.Trim().ToLowerInvariant();
            if (trimmed.StartsWith('@')) trimmed = trimmed[1..];
            if (!EmailDomain(trimmed)) throw Invalid(field);
            if (!result.Contains(trimmed, StringComparer.Ordinal)) result.Add(trimmed);
        }
        return [.. result];
    }

    // 邮箱域名：至少两段（含点），总长不超过 253，每段 1–63 个小写字母、数字或连字符，不以连字符开头或结尾。
    internal static bool EmailDomain(string value)
    {
        if (value.Length is 0 or > 253 || !value.Contains('.')) return false;
        var labels = value.Split('.');
        if (labels.Length < 2 || labels[^1].All(char.IsAsciiDigit)) return false;
        foreach (var label in labels)
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-' || !label.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
                return false;
        return true;
    }

    // 只用于显示的域名后缀：可以带开头的点；按点分段，每段 1–63 个小写字母、数字或连字符，不以连字符开头或结尾；总长不超过 253。
    private static bool DomainSuffix(string value)
    {
        var body = value.StartsWith('.') ? value[1..] : value;
        if (body.Length is 0 or > 253) return false;
        foreach (var label in body.Split('.'))
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-' || !label.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')) return false;
        return true;
    }

    // 协议链接：以 https:// 开头、带主机的绝对地址，不带用户信息，不含空白与控制字符；存规范化后的写法（Uri.AbsoluteUri），规范化前后都不超过 2048。
    private static string? HttpsUrl(string? value, string field)
    {
        if (value is null) return null;
        if (value.Length > 2048 || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0 || uri.Host.Length == 0 ||
            uri.AbsoluteUri.Length > 2048) throw Invalid(field);
        return uri.AbsoluteUri;
    }
}
