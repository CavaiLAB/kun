using System.Globalization;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using MimeKit;

namespace Kun.Identity.Server;

// 部署文件持续作为凭据来源；管理台只显示连接本身，保留文件轮换语义。
internal sealed class DeploymentChannels(IConfiguration configuration, IHostEnvironment environment)
{
    private readonly IConfigurationSection _email = configuration.GetSection("Identity:Channels:Email");
    private readonly IConfigurationSection _sms = configuration.GetSection("Identity:Channels:Sms");

    internal IReadOnlyList<DeliveryConnection> Connections()
    {
        var result = new List<DeliveryConnection>();
        if (_sms.GetValue<bool>("Enabled") && HasFile(_sms["AccessKeyIdFile"]) && HasFile(_sms["AccessKeySecretFile"]) &&
            !string.IsNullOrWhiteSpace(_sms["SignName"]) && !string.IsNullOrWhiteSpace(_sms["TemplateCode"]))
            result.Add(new(DeliveryDocument.DeploymentSms, "aliyun", "阿里云 · 部署配置", "sms", "身份验证码"));
        if (_email.GetValue<bool>("Enabled") && _email["Host"] is { Length: > 0 } host && MailboxAddress.TryParse(_email["From"] ?? "", out _))
        {
            var security = _email["Security"] ?? "StartTls";
            var user = _email["Username"];
            var port = _email["Port"] ?? (security == "SslOnConnect" ? "465" : "587");
            var plainLocal = security == "Local" && environment.IsDevelopment() && string.IsNullOrEmpty(user) &&
                (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
            if ((security is "StartTls" or "SslOnConnect" || plainLocal) && int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                number is > 0 and <= 65535 && (string.IsNullOrEmpty(user) ? string.IsNullOrEmpty(_email["PasswordFile"]) : HasFile(_email["PasswordFile"])))
                result.Add(new(DeliveryDocument.DeploymentEmail, "smtp", "SMTP · 部署配置", "email", "身份验证码", host, number, security, _email["From"], user));
        }
        return result;
    }

    internal DeliveryCredentials Secrets(Guid id) => id == DeliveryDocument.DeploymentSms
        ? new(Read(_sms["AccessKeyIdFile"]), Read(_sms["AccessKeySecretFile"]))
        : new(null, Read(_email["PasswordFile"]));

    private static bool HasFile(string? path) => !string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path) && File.Exists(path);
    private static string? Read(string? path) => HasFile(path) ? File.ReadAllText(path!).TrimEnd('\r', '\n') : null;

    internal DeliveryDocument Initial()
    {
        var result = new DeliveryDocument();
        var connections = Connections();
        var email = connections.SingleOrDefault(c => c.Kind == "smtp");
        foreach (var (scene, name, id) in new[] {
            ("email-register", "注册邮箱验证", new Guid("00000000-0000-0000-0001-000000000001")),
            ("email-login", "邮箱验证码登录", new Guid("00000000-0000-0000-0001-000000000002")) })
        {
            result.Templates.Add(new(id, name, "email", email?.Id, name,
                "<h2>" + name + "</h2><p>你的验证码为 <strong>{{ .Token }}</strong>，有效期为 {{ .ExpiryMinutes }} 分钟。</p><p>如非本人操作，可忽略此邮件。</p>",
                "你的验证码为 {{ .Token }}，有效期为 {{ .ExpiryMinutes }} 分钟。如非本人操作，可忽略此邮件。"));
            result.Routes[scene] = email is null ? null : id;
        }
        var sms = connections.SingleOrDefault(c => c.Kind == "aliyun");
        result.Routes["sms-login"] = null;
        if (sms is not null)
        {
            var id = new Guid("00000000-0000-0000-0001-000000000003");
            result.Templates.Add(new(id, "短信验证码登录", "sms", sms.Id, Sign: _sms["SignName"], TemplateCode: _sms["TemplateCode"], TokenParameter: _sms["CodeParameter"] ?? "code"));
            result.Routes["sms-login"] = id;
        }
        return result;
    }
}

internal sealed record DeliveryCredentials(string? AccessId, string? Secret)
{
    public override string ToString() => nameof(DeliveryCredentials);
}
