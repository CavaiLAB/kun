using System.Text.Json;
using Kun.Errors;

namespace Kun.Identity.Server;

/// <summary>登录方式的标识；<see cref="All"/> 的顺序是从没配过时的缺省顺序。</summary>
internal static class LoginMethodIds
{
    internal const string Password = "password", Wechat = "wechat", Sms = "sms", Email = "email", Sso = "sso";
    internal static readonly string[] All = [Password, Wechat, Sms, Email, Sso];
}

/// <summary>登录入口：网页登录页与客户端（桌面端这类公开客户端打开的登录窗口）。</summary>
internal static class LoginSurfaces
{
    internal const string Web = "web", Desktop = "desktop";
}

/// <summary>一种登录方式在两个入口上开不开；列表里的顺序就是登录页上的顺序。</summary>
internal sealed record LoginMethodSetting(string Id, bool Web, bool Desktop)
{
    internal bool EnabledOn(string surface) => surface == LoginSurfaces.Desktop ? Desktop : Web;
}

/// <summary>企业单点登录：默认企业域名（即租户号，登录页预填）、域名后缀（只用于显示）、允不允许按企业名称搜索。</summary>
internal sealed record SsoSetting(string? DefaultDomain = null, string? DomainSuffix = null, bool SearchEnabled = false);

/// <summary>登录页上的用户服务协议与隐私政策链接，只收 https；都为空时登录页不显示协议那一行。</summary>
internal sealed record TermsSetting(string? ServiceUrl = null, string? PrivacyUrl = null);

/// <summary>管理接口写入的请求体：带读取时的修订号。</summary>
internal sealed record LoginMethodsInput(long Revision, IReadOnlyList<LoginMethodSetting>? Methods, SsoSetting? Sso, TermsSetting? Terms)
{
    public override string ToString() => nameof(LoginMethodsInput);
}

/// <summary>平台级的登录方式设置（身份数据库 <c>login_method_config</c> 的一行文档）。</summary>
internal sealed record LoginMethodDocument(IReadOnlyList<LoginMethodSetting> Methods, SsoSetting Sso, TermsSetting Terms)
{
    private static readonly JsonSerializerOptions Storage = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// 从没配过时的缺省值，等于配置以前的行为：网页登录页账号密码在前，其余照可用状态显示；客户端不显示账号密码，
    /// 第一个可用的（缺省是微信扫码）就是首选。企业 SSO 不填默认企业域名、不开搜索；没有协议链接。
    /// </summary>
    internal static LoginMethodDocument Default { get; } = new(
        [new(LoginMethodIds.Password, true, false), new(LoginMethodIds.Wechat, true, true), new(LoginMethodIds.Sms, true, true),
            new(LoginMethodIds.Email, true, true), new(LoginMethodIds.Sso, true, true)],
        new SsoSetting(), new TermsSetting());

    private sealed record Stored(List<LoginMethodSetting>? Methods, SsoSetting? Sso, TermsSetting? Terms);

    internal static string Serialize(LoginMethodDocument document) => JsonSerializer.Serialize(new Stored([.. document.Methods], document.Sso, document.Terms), Storage);

    // 读回存着的文档：不认识或重复的方式丢掉，缺了的按缺省值补在后面；以后加了方式，老文档照样能读。
    internal static LoginMethodDocument Parse(string json)
    {
        var stored = JsonSerializer.Deserialize<Stored>(json, Storage);
        var methods = new List<LoginMethodSetting>();
        foreach (var method in stored?.Methods ?? [])
            if (method is not null && LoginMethodIds.All.Contains(method.Id) && methods.TrueForAll(item => item.Id != method.Id)) methods.Add(method);
        foreach (var method in Default.Methods)
            if (methods.TrueForAll(item => item.Id != method.Id)) methods.Add(method);
        return new(methods, stored?.Sso ?? new SsoSetting(), stored?.Terms ?? new TermsSetting());
    }

    /// <summary>核对并规整管理接口写入的设置；不合规时抛 INPUT_INVALID，pointer 指到出错的字段。</summary>
    internal static LoginMethodDocument Normalize(LoginMethodsInput input)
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
        if (input.Terms is not { } terms) throw Invalid("terms");
        var service = HttpsUrl(Optional(terms.ServiceUrl), "terms/serviceUrl");
        var privacy = HttpsUrl(Optional(terms.PrivacyUrl), "terms/privacyUrl");
        return new([.. methods.Select(method => new LoginMethodSetting(method.Id, method.Web, method.Desktop))],
            new SsoSetting(domain, suffix, sso.SearchEnabled), new TermsSetting(service, privacy));
    }

    internal static ErrorException Invalid(string field) => new(new Error(PlatformErrors.InputInvalid) { Pointer = "#/" + field });

    private static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // 与租户号同一条规则：小写字母与数字，最长 64。
    private static bool TenantCode(string value) => value.Length <= 64 && value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9');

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
    // 只认 https:// 开头，Uri 也能解析的 https:example.com、https:/example.com 不收，与管理端、登录页的口径一致。
    private static string? HttpsUrl(string? value, string field)
    {
        if (value is null) return null;
        if (value.Length > 2048 || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0 || uri.Host.Length == 0 ||
            uri.AbsoluteUri.Length > 2048) throw Invalid(field);
        return uri.AbsoluteUri;
    }
}
