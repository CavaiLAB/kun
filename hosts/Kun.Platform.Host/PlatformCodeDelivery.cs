using System.Globalization;
using System.Net;
using System.Text.Json;
using AlibabaCloud.SDK.Dysmsapi20170525.Models;
using Kun.Errors;
using Kun.Identity.Abstractions;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using AliyunClient = AlibabaCloud.SDK.Dysmsapi20170525.Client;

namespace Kun.Platform.Host;

// 投递放在宿主；身份组件只持有验证码生命周期和因子校验。发送时重新读取凭据文件，便于轮换。
internal sealed class PlatformCodeDelivery(IConfiguration configuration, IHostEnvironment environment) : IIdentityCodeDelivery
{
    private readonly IConfigurationSection _email = configuration.GetSection("Identity:Channels:Email");
    private readonly IConfigurationSection _sms = configuration.GetSection("Identity:Channels:Sms");

    public bool IsAvailable(string channel) => channel switch
    {
        "email" => EmailSettings() is not null,
        "sms" => Enabled(_sms) && !string.IsNullOrWhiteSpace(_sms["SignName"]) && !string.IsNullOrWhiteSpace(_sms["TemplateCode"])
            && SecretExists(_sms["AccessKeyIdFile"]) && SecretExists(_sms["AccessKeySecretFile"]),
        _ => false
    };

    public async Task SendAsync(string channel, string destination, string code, CancellationToken ct)
    {
        try
        {
            if (channel == "email" && EmailSettings() is { } mail)
                await SendMailAsync(mail, destination, code, ct).ConfigureAwait(false);
            else if (channel == "sms" && IsAvailable(channel))
                await SendSmsAsync(destination, code, ct).ConfigureAwait(false);
            else throw new InvalidOperationException("登录渠道不可用。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        // 上游异常可能包含手机号、邮箱、模板变量或握手明细。只返回统一的渠道状态。
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new ErrorException(new Error(PlatformErrors.Unavailable));
        }
    }

    private static bool Enabled(IConfigurationSection section) => bool.TryParse(section["Enabled"], out var enabled) && enabled;
    private static bool SecretExists(string? file) => !string.IsNullOrWhiteSpace(file) && Path.IsPathFullyQualified(file) && File.Exists(file);

    private sealed record MailSettings(string Host, int Port, SecureSocketOptions Security, MailboxAddress From, string? User, string? PasswordFile);

    private MailSettings? EmailSettings()
    {
        if (!Enabled(_email) || _email["Host"] is not { Length: > 0 } host || _email["From"] is not { Length: > 0 } sender
            || !MailboxAddress.TryParse(sender, out var from)) return null;
        var security = _email["Security"] ?? "StartTls";
        var user = _email["Username"];
        var passwordFile = _email["PasswordFile"];
        if (string.IsNullOrEmpty(user) != string.IsNullOrEmpty(passwordFile) || passwordFile is not null && !SecretExists(passwordFile)) return null;
        var socket = security switch
        {
            "StartTls" => SecureSocketOptions.StartTls,
            "SslOnConnect" => SecureSocketOptions.SslOnConnect,
            "Local" when environment.IsDevelopment() && string.IsNullOrEmpty(user) &&
                (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip))
                => SecureSocketOptions.None,
            _ => (SecureSocketOptions?)null
        };
        var defaultPort = socket == SecureSocketOptions.SslOnConnect ? "465" : "587";
        return socket.HasValue && int.TryParse(_email["Port"] ?? defaultPort, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535
            ? new MailSettings(host, port, socket.Value, from, user, passwordFile) : null;
    }

    private static async Task SendMailAsync(MailSettings settings, string destination, string code, CancellationToken ct)
    {
        using var message = new MimeMessage();
        message.From.Add(settings.From);
        message.To.Add(MailboxAddress.Parse(destination));
        message.Subject = "账号验证码";
        message.Body = new TextPart("plain") { Text = $"你的验证码为 {code}。如非本人操作，可忽略此邮件。" };
        using var client = new SmtpClient { Timeout = 10000 };
        await client.ConnectAsync(settings.Host, settings.Port, settings.Security, ct).ConfigureAwait(false);
        if (settings.PasswordFile is { } file)
            await client.AuthenticateAsync(settings.User!, PlatformHostSettings.ReadSecret(file), ct).ConfigureAwait(false);
        await client.SendAsync(message, ct).ConfigureAwait(false);
        // SMTP 已确认接收。客户端释放连接即可，QUIT/断开失败不应使已投递的验证码失效。
    }

    private async Task SendSmsAsync(string destination, string code, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var client = new AliyunClient(new AlibabaCloud.OpenApiClient.Models.Config
        {
            AccessKeyId = PlatformHostSettings.ReadSecret(_sms["AccessKeyIdFile"]!),
            AccessKeySecret = PlatformHostSettings.ReadSecret(_sms["AccessKeySecretFile"]!),
            Endpoint = "dysmsapi.aliyuncs.com",
            Protocol = "HTTPS"
        });
        var request = new SendSmsRequest
        {
            PhoneNumbers = destination.StartsWith("+86", StringComparison.Ordinal) ? destination[3..] : destination.TrimStart('+'),
            SignName = _sms["SignName"],
            TemplateCode = _sms["TemplateCode"],
            TemplateParam = JsonSerializer.Serialize(new Dictionary<string, string> { [_sms["CodeParameter"] ?? "code"] = code })
        };
        var runtime = new AlibabaCloud.TeaUtil.Models.RuntimeOptions { Autoretry = false, MaxAttempts = 1, ConnectTimeout = 5000, ReadTimeout = 10000 };
        var result = await client.SendSmsWithOptionsAsync(request, runtime).ConfigureAwait(false);
        if (result.Body?.Code != "OK") throw new InvalidOperationException("短信服务未接受投递。");
    }
}
