using System.Text.RegularExpressions;
using Kun.Errors;
using MimeKit;

namespace Kun.Identity.Server;

internal sealed record DeliveryConnection(Guid Id, string Kind, string Name, string Usage, string Purpose = "",
    string? Host = null, int Port = 587, string? Security = null, string? Sender = null, string? Username = null);

internal sealed record ConnectionInput(long Revision, DeliveryConnection Connection, string? AccessId = null, string? Secret = null)
{
    public override string ToString() => nameof(ConnectionInput);
}

internal sealed record DeliveryTemplate(Guid Id, string Name, string Channel, Guid? ConnectionId,
    string? Subject = null, string? Html = null, string? Text = null, string? Sign = null, string? TemplateCode = null,
    string? TokenParameter = null, string? MinutesParameter = null, string? AppId = null, string? Region = null, string? ParameterOrder = null);
internal sealed record TemplateInput(long Revision, DeliveryTemplate Template);
internal sealed record RouteInput(long Revision, Guid? TemplateId);
internal sealed record RevisionInput(long Revision);
internal sealed record TestEmailInput(string Recipient, Guid? ConnectionId = null, DeliveryConnection? Connection = null,
    string? Secret = null, Guid? TemplateId = null, string? Subject = null, string? Html = null, string? Text = null)
{
    public override string ToString() => nameof(TestEmailInput);
}
internal sealed record TestEmailResult(bool Ok, string? Code = null, string? Error = null);

internal sealed class DeliveryDocument
{
    internal static readonly Guid DeploymentSms = new("00000000-0000-0000-0000-000000000001");
    internal static readonly Guid DeploymentEmail = new("00000000-0000-0000-0000-000000000002");
    internal static readonly string[] Scenes = ["sms-login", "email-login", "email-register"];
    public List<DeliveryConnection> Connections { get; init; } = [];
    public List<DeliveryTemplate> Templates { get; init; } = [];
    public Dictionary<string, Guid?> Routes { get; init; } = [];
    // 仅存放受数据保护密钥保护的账户凭据，此字典始终不进入运营端点投影。
    public Dictionary<Guid, string> Credentials { get; init; } = [];
    internal static bool FromDeployment(Guid id) => id == DeploymentSms || id == DeploymentEmail;

    internal static ErrorException Invalid(string field) => new(new Error(PlatformErrors.InputInvalid) { Pointer = "#/" + field });
    internal static ErrorException Conflict(string field) => new(new Error(PlatformErrors.Conflict) { Pointer = "#/" + field });
    internal static bool Label(string? value, int max = 120) => !string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl);

    internal static void Check(DeliveryConnection c)
    {
        if (c.Id == Guid.Empty || FromDeployment(c.Id) || !Label(c.Name) || c.Purpose is null || c.Purpose.Length > 200 || c.Purpose.Any(char.IsControl))
            throw Invalid("connection");
        if (c.Kind is "aliyun" or "tencent")
        {
            if (c.Usage is not ("sms" or "other")) throw Invalid("usage");
            return;
        }
        if (c.Kind != "smtp" || c.Usage != "email" || !Label(c.Host, 253) || Uri.CheckHostName(c.Host) == UriHostNameType.Unknown ||
            c.Port is < 1 or > 65535 || c.Security is not ("StartTls" or "SslOnConnect") || !Label(c.Username, 254) ||
            !Label(c.Sender, 320) || !MailboxAddress.TryParse(c.Sender, out _)) throw Invalid("smtp");
    }

    internal static void Check(DeliveryTemplate t, DeliveryConnection? c)
    {
        if (t.Id == Guid.Empty || !Label(t.Name) || c is null || t.Channel != c.Usage || t.Channel is not ("email" or "sms")) throw Invalid("templateConnection");
        if (t.Channel == "email")
        {
            if (!Label(t.Subject, 160) || string.IsNullOrWhiteSpace(t.Html) || t.Html.Length > 49152 || t.Text?.Length > 16384) throw Invalid("emailTemplate");
            DeliveryMail.Validate(t.Subject!, false);
            DeliveryMail.Validate(t.Html, true);
            if (!string.IsNullOrEmpty(t.Text)) DeliveryMail.Validate(t.Text, true);
            return;
        }
        if (!Label(t.Sign, 100) || !Label(t.TemplateCode, 100)) throw Invalid("smsTemplate");
        if (c.Kind == "aliyun" && (!Variable(t.TokenParameter) || !string.IsNullOrEmpty(t.MinutesParameter) &&
                (!Variable(t.MinutesParameter) || t.MinutesParameter == t.TokenParameter))) throw Invalid("smsParameters");
        if (c.Kind == "tencent" && (!Digits(t.AppId) || !Digits(t.TemplateCode) || !Label(t.Region, 40) ||
                !Regex.IsMatch(t.Region!, "^[a-z]+-[a-z0-9-]+$") || t.ParameterOrder is not ("token" or "token,minutes" or "minutes,token")))
            throw Invalid("smsParameters");
    }

    private static bool Digits(string? value) => Label(value, 32) && value!.All(char.IsAsciiDigit);
    private static bool Variable(string? value) => Label(value, 32) && Regex.IsMatch(value!, "^[a-zA-Z_][a-zA-Z0-9_]*$");
}

internal static partial class DeliveryMail
{
    [GeneratedRegex(@"\{\{\s*\.(Token|Email|ExpiryMinutes)\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Variable();

    internal static void Validate(string source, bool requiresToken)
    {
        var remainder = Variable().Replace(source, "");
        if (remainder.Contains("{{", StringComparison.Ordinal) ||
            requiresToken && !Variable().Matches(source).Any(m => m.Groups[1].Value == "Token")) throw DeliveryDocument.Invalid("variables");
    }

    internal static string Render(string source, string email, string token, bool html) => Variable().Replace(source, m =>
    {
        var value = m.Groups[1].Value switch { "Token" => token, "Email" => email, _ => Minutes };
        return html ? System.Net.WebUtility.HtmlEncode(value) : value;
    });

    internal static string Minutes => (IdentityCodeStore.LifetimeSeconds / 60).ToString(System.Globalization.CultureInfo.InvariantCulture);
}
