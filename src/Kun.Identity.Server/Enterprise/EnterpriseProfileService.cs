using System.Text.Json;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

/// <summary>
/// 当前公司的企业信息档案（S1-IDP-055）：运营接口读写完整资料，公开登录方式接口只读取脱敏后的品牌展示摘要。
/// </summary>
internal sealed record EnterpriseProfileInput(
    long Revision,
    string? Name,
    string? ShortName,
    string? Code = null,
    string? Industry = null,
    string? LogoDataUrl = null,
    string? ContactName = null,
    string? ContactPhone = null,
    string? ContactEmail = null,
    string? PortalTitle = null,
    string? WelcomeMessage = null)
{
    public override string ToString() => nameof(EnterpriseProfileInput);
}

/// <summary>公开登录页与客户端登录窗口展示的品牌摘要（不含联系人、电话与通知邮箱等内部联系信息）。</summary>
internal sealed record EnterpriseBranding(
    string Name,
    string ShortName,
    string? Code,
    string? LogoDataUrl,
    string PortalTitle,
    string? WelcomeMessage);

/// <summary>管理端读取的完整企业信息视图；<c>Revision == 0</c> 且 <c>Configured == false</c> 表示尚未设置。</summary>
internal sealed record EnterpriseProfileView(
    long Revision,
    bool Configured,
    string Name,
    string ShortName,
    string? Code,
    string? Industry,
    string? LogoDataUrl,
    string ContactName,
    string ContactPhone,
    string ContactEmail,
    string PortalTitle,
    string? WelcomeMessage,
    DateTimeOffset? UpdatedAt);

internal sealed record EnterpriseProfileDocument(
    string Name,
    string ShortName,
    string? Code,
    string? Industry,
    string? LogoDataUrl,
    string ContactName,
    string ContactPhone,
    string ContactEmail,
    string PortalTitle,
    string? WelcomeMessage,
    DateTimeOffset? UpdatedAt)
{
    internal const int MaxLogoBytes = 256 * 1024;
    private static readonly JsonSerializerOptions Storage = new(JsonSerializerDefaults.Web);

    internal static EnterpriseProfileDocument Empty { get; } = new("", "", null, null, null, "", "", "", "", null, null);

    internal static string Serialize(EnterpriseProfileDocument document) => JsonSerializer.Serialize(document, Storage);

    internal static EnterpriseProfileDocument Parse(string json) =>
        JsonSerializer.Deserialize<EnterpriseProfileDocument>(json, Storage) ?? Empty;

    internal static EnterpriseProfileDocument Normalize(EnterpriseProfileInput input, string defaultCountryCode, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(input);
        var name = RequiredText(input.Name, 2, 120, "name");
        var shortName = RequiredText(input.ShortName, 1, 40, "shortName");
        var code = OptionalCode(input.Code, "code");
        var industry = OptionalText(input.Industry, 64, "industry");
        var logo = OptionalLogo(input.LogoDataUrl, "logoDataUrl");
        var contactName = RequiredText(input.ContactName, 1, 80, "contactName");
        var contactPhone = RequiredPhone(input.ContactPhone, "contactPhone");
        var contactEmail = RequiredEmail(input.ContactEmail, defaultCountryCode, "contactEmail");
        var portalTitle = RequiredText(input.PortalTitle, 1, 80, "portalTitle");
        var welcomeMessage = OptionalText(input.WelcomeMessage, 200, "welcomeMessage");
        return new(name, shortName, code, industry, logo, contactName, contactPhone, contactEmail, portalTitle, welcomeMessage, now);
    }

    private static ErrorException Invalid(string field) => new(new Error(PlatformErrors.InputInvalid) { Pointer = "#/" + field });

    private static bool HasControl(string text) => text.Any(char.IsControl);

    private static string RequiredText(string? value, int min, int max, string field)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length < min || trimmed.Length > max || HasControl(trimmed)) throw Invalid(field);
        return trimmed;
    }

    private static string? OptionalText(string? value, int max, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Length > max || HasControl(trimmed)) throw Invalid(field);
        return trimmed;
    }

    // 组织代码 / 企业标识：2–64 个小写字母、数字或连字符，首尾必须是字母或数字。
    private static string? OptionalCode(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var code = value.Trim().ToLowerInvariant();
        if (code.Length is < 2 or > 64 || code[0] == '-' || code[^1] == '-' ||
            !code.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
            throw Invalid(field);
        return code;
    }

    private static string RequiredPhone(string? value, string field)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length is < 4 or > 32 || HasControl(trimmed)) throw Invalid(field);
        var digits = 0;
        foreach (var ch in trimmed)
        {
            if (char.IsAsciiDigit(ch)) digits++;
            else if (ch is not ('+' or '-' or ' ' or '(' or ')')) throw Invalid(field);
        }
        if (digits is < 4 or > 20) throw Invalid(field);
        return trimmed;
    }

    private static string RequiredEmail(string? value, string defaultCountryCode, string field) =>
        IdentifierRules.Normalize(IdentifierKind.Email, value, defaultCountryCode) ?? throw Invalid(field);

    // 只允许 PNG / JPEG / WEBP 位图 Data URI 并核对文件魔数，拒绝 SVG 等可执行矢量资源，解码后不超过 256 KiB。
    private static string? OptionalLogo(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Length > 400_000 || trimmed.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))) throw Invalid(field);
        const string prefix = "data:image/";
        var semi = trimmed.IndexOf(";base64,", StringComparison.Ordinal);
        if (!trimmed.StartsWith(prefix, StringComparison.Ordinal) || semi <= prefix.Length) throw Invalid(field);
        var subtype = trimmed[prefix.Length..semi];
        if (subtype is not ("png" or "jpeg" or "webp")) throw Invalid(field);
        var payload = trimmed[(semi + ";base64,".Length)..];
        byte[] bytes;
        try { bytes = Convert.FromBase64String(payload); }
        catch (FormatException) { throw Invalid(field); }
        if (bytes.Length is 0 or > MaxLogoBytes) throw Invalid(field);
        var span = bytes.AsSpan();
        var validMagic = subtype switch
        {
            "png" => span.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
            "jpeg" => span.StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8, 0xff]),
            "webp" => span.Length >= 12 && span[..4].SequenceEqual("RIFF"u8) && span[8..12].SequenceEqual("WEBP"u8),
            _ => false
        };
        if (!validMagic) throw Invalid(field);
        return "data:image/" + subtype + ";base64," + Convert.ToBase64String(bytes);
    }
}

internal sealed class EnterpriseProfileService(IdentityAccountContext context)
{
    internal async Task<(long Revision, EnterpriseProfileDocument Document)> ReadAsync(CancellationToken ct)
    {
        using var platform = context.TenantScope(null);
        await using var session = await context.OpenAsync(ct).ConfigureAwait(false);
        var row = await session.Context.EnterpriseProfileConfig.AsNoTracking().SingleAsync(x => x.Id == 1, ct).ConfigureAwait(false);
        return (row.Revision, row.Revision == 0 ? EnterpriseProfileDocument.Empty : EnterpriseProfileDocument.Parse(row.Document));
    }

    internal async Task<EnterpriseProfileView> ViewAsync(CancellationToken ct)
    {
        var (revision, doc) = await ReadAsync(ct).ConfigureAwait(false);
        var configured = revision > 0 && doc.Name.Length > 0;
        return new(revision, configured, doc.Name, doc.ShortName, doc.Code, doc.Industry, doc.LogoDataUrl,
            doc.ContactName, doc.ContactPhone, doc.ContactEmail, doc.PortalTitle, doc.WelcomeMessage, doc.UpdatedAt);
    }

    internal async Task<EnterpriseBranding?> PublicBrandingAsync(CancellationToken ct)
    {
        var (revision, doc) = await ReadAsync(ct).ConfigureAwait(false);
        if (revision == 0 || doc.Name.Length == 0) return null;
        return new(doc.Name, doc.ShortName, doc.Code, doc.LogoDataUrl, doc.PortalTitle, doc.WelcomeMessage);
    }

    internal async Task EditAsync(EnterpriseProfileInput input, CancellationToken ct)
    {
        var document = EnterpriseProfileDocument.Normalize(input, context.AccountOptions.DefaultPhoneCountryCode, context.Now);
        var serialized = EnterpriseProfileDocument.Serialize(document);
        using var platform = context.TenantScope(null);
        await using var session = await context.OpenAsync(ct).ConfigureAwait(false);
        var changed = await session.Context.EnterpriseProfileConfig
            .Where(x => x.Id == 1 && x.Revision == input.Revision)
            .ExecuteUpdateAsync(update => update
                .SetProperty(x => x.Document, serialized)
                .SetProperty(x => x.Revision, input.Revision + 1), ct)
            .ConfigureAwait(false);
        if (changed != 1) throw new ErrorException(new Error(PlatformErrors.Conflict) { Pointer = "#/revision" });
    }
}
