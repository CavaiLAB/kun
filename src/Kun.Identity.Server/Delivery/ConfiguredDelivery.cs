using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Kun.Errors;
using Kun.Identity.Abstractions;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using TencentCloud.Common;
using TencentCloud.Common.Profile;
using TencentCloud.Sms.V20210111;
using AliSms = AlibabaCloud.SDK.Dysmsapi20170525;
using Tencent = TencentCloud.Sms.V20210111.Models;

namespace Kun.Identity.Server;

internal sealed class ConfiguredDelivery(IntegrationStore store) : IIdentityCodeDelivery
{
    public bool IsAvailable(string channel) => IsAvailableAsync(channel, "login", CancellationToken.None).GetAwaiter().GetResult();
    public async Task<bool> IsAvailableAsync(string channel, string purpose, CancellationToken ct)
    {
        var (_, doc) = await store.ReadAsync(ct).ConfigureAwait(false);
        return store.Resolve(doc, channel, purpose) is not null;
    }
    public Task SendAsync(string channel, string destination, string code, CancellationToken ct) => SendAsync(channel, "login", destination, code, ct);
    public async Task SendAsync(string channel, string purpose, string destination, string code, CancellationToken ct)
    {
        try
        {
            var (_, doc) = await store.ReadAsync(ct).ConfigureAwait(false);
            var (c, t) = store.Resolve(doc, channel, purpose) ?? throw new InvalidOperationException();
            var credentials = store.Credentials(doc, c.Id);
            ct.ThrowIfCancellationRequested();
            switch (c.Kind)
            {
                case "smtp":
                    await SendMailAsync(c, t, credentials, destination, code, ct).ConfigureAwait(false);
                    break;
                case "aliyun":
                    var aliyun = new AliSms.Client(new AlibabaCloud.OpenApiClient.Models.Config
                    {
                        AccessKeyId = credentials.AccessId,
                        AccessKeySecret = credentials.Secret,
                        Endpoint = "dysmsapi.aliyuncs.com",
                        Protocol = "HTTPS"
                    });
                    var runtime = new AlibabaCloud.TeaUtil.Models.RuntimeOptions { Autoretry = false, MaxAttempts = 1, ConnectTimeout = 5000, ReadTimeout = 10000 };
                    var receipt = await aliyun.SendSmsWithOptionsAsync(AliyunRequest(t, destination, code), runtime).ConfigureAwait(false);
                    if (receipt.Body?.Code != "OK") throw new InvalidOperationException();
                    break;
                case "tencent":
                    var tencent = new SmsClient(new Credential { SecretId = credentials.AccessId, SecretKey = credentials.Secret }, t.Region,
                        new ClientProfile { HttpProfile = new HttpProfile { Timeout = 10 } });
                    var result = await tencent.SendSms(TencentRequest(t, destination, code)).ConfigureAwait(false);
                    if (result.SendStatusSet is not [{ Code: "Ok" }]) throw new InvalidOperationException();
                    break;
                default: throw new InvalidOperationException();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { throw new ErrorException(new Error(PlatformErrors.Unavailable)); }
    }

    internal static AliSms.Models.SendSmsRequest AliyunRequest(DeliveryTemplate t, string destination, string code)
    {
        var values = new Dictionary<string, string> { [t.TokenParameter!] = code };
        if (!string.IsNullOrEmpty(t.MinutesParameter)) values[t.MinutesParameter] = DeliveryMail.Minutes;
        return new()
        {
            PhoneNumbers = destination.StartsWith("+86", StringComparison.Ordinal) ? destination[3..] : destination.TrimStart('+'),
            SignName = t.Sign,
            TemplateCode = t.TemplateCode,
            TemplateParam = JsonSerializer.Serialize(values)
        };
    }
    internal static Tencent.SendSmsRequest TencentRequest(DeliveryTemplate t, string destination, string code) => new()
    {
        PhoneNumberSet = [destination],
        SignName = t.Sign,
        TemplateId = t.TemplateCode,
        SmsSdkAppId = t.AppId,
        TemplateParamSet = t.ParameterOrder switch { "token,minutes" => [code, DeliveryMail.Minutes], "minutes,token" => [DeliveryMail.Minutes, code], _ => [code] }
    };

    internal static MailboxAddress ResolveSender(string sender, string? username = null)
    {
        var trimmed = sender.Trim();
        if (!trimmed.Contains('@', StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(username) &&
            MailboxAddress.TryParse(username.Trim(), out var account) &&
            account.Address.Contains('@', StringComparison.Ordinal))
        {
            return new MailboxAddress(trimmed, account.Address);
        }

        return MailboxAddress.Parse(trimmed);
    }

    internal static MimeMessage Mail(DeliveryTemplate t, string sender, string destination, string code, string? username = null)
    {
        var message = new MimeMessage();
        message.From.Add(ResolveSender(sender, username));
        message.To.Add(MailboxAddress.Parse(destination));
        message.Subject = DeliveryMail.Render(t.Subject!, destination, code, false);
        var body = new BodyBuilder { HtmlBody = DeliveryMail.Render(t.Html!, destination, code, true) };
        if (!string.IsNullOrEmpty(t.Text)) body.TextBody = DeliveryMail.Render(t.Text, destination, code, false);
        message.Body = body.ToMessageBody();
        return message;
    }

    private static async Task SendMailAsync(DeliveryConnection c, DeliveryTemplate t, DeliveryCredentials credentials, string destination, string code, CancellationToken ct)
    {
        using var message = Mail(t, c.Sender!, destination, code, c.Username);
        using var client = new SmtpClient { Timeout = 10000 };
        var tls = c.Security switch
        {
            "SslOnConnect" => SecureSocketOptions.SslOnConnect,
            "StartTls" => SecureSocketOptions.StartTls,
            "Local" when c.Id == DeliveryDocument.DeploymentEmail => SecureSocketOptions.None,
            _ => throw new InvalidOperationException()
        };
        await client.ConnectAsync(c.Host!, c.Port, tls, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(c.Username))
        {
            var secret = credentials.Secret?.Trim();
            if (string.IsNullOrEmpty(secret)) throw new InvalidOperationException();
            await client.AuthenticateAsync(c.Username.Trim(), secret, ct).ConfigureAwait(false);
        }

        await client.SendAsync(message, ct).ConfigureAwait(false);
        await client.DisconnectAsync(true, ct).ConfigureAwait(false);
    }

    internal async Task<bool> SendOrganizationMailAsync(string destination, string subject, string html, string? code, CancellationToken ct)
    {
        var (_, doc) = await store.ReadAsync(ct).ConfigureAwait(false);
        if (code is not null && store.Resolve(doc, "email", "register") is { } bound)
        {
            await SendMailAsync(bound.Connection, bound.Template, store.Credentials(doc, bound.Connection.Id), destination, code, ct).ConfigureAwait(false);
            return true;
        }
        // 优先使用运营配置中已保存的邮箱连接；独立宿主也可使用部署配置中的邮箱通道。
        var connection = doc.Connections.Concat(store.Connections(doc).Where(x => DeliveryDocument.FromDeployment(x.Id)))
            .FirstOrDefault(x => x.Kind == "smtp" && x.Usage == "email");
        if (connection is null) return false;
        await SendMailAsync(connection, new DeliveryTemplate(Guid.Empty, "组织邀请", "email", connection.Id, subject, html),
            store.Credentials(doc, connection.Id), destination, code ?? "", ct).ConfigureAwait(false);
        return true;
    }

    internal async Task<TestEmailResult> SendTestEmailAsync(TestEmailInput input, CancellationToken ct)
    {
        if (input is null || !DeliveryDocument.Label(input.Recipient, 320) ||
            !MailboxAddress.TryParse(input.Recipient.Trim(), out var recipient) || !recipient.Address.Contains('@', StringComparison.Ordinal))
            throw DeliveryDocument.Invalid("recipient");

        var (_, doc) = await store.ReadAsync(ct).ConfigureAwait(false);
        var (connection, credentials, template) = ResolveTestEmail(doc, input);
        var code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString(CultureInfo.InvariantCulture);

        try
        {
            await SendMailAsync(connection, template, credentials, recipient.Address, code, ct).ConfigureAwait(false);
            return new(true, code);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (AuthenticationException) { return new(false, Error: DescribeAuthFailure(connection)); }
        catch (SslHandshakeException) { return new(false, Error: "TLS/SSL 握手失败，请检查端口与传输加密方式（TLS 465 / STARTTLS 587）是否匹配。"); }
        catch (SmtpCommandException ex) { return new(false, Error: $"SMTP 服务器拒绝请求（{(int)ex.StatusCode}）：{CleanError(ex.Message, credentials.Secret)}"); }
        catch (SmtpProtocolException) { return new(false, Error: "SMTP 协议异常，请检查主机地址、端口和加密方式是否正确。"); }
        catch (SocketException) { return new(false, Error: "无法连接到 SMTP 服务器，请检查主机地址与端口是否正确。"); }
        catch (TimeoutException) { return new(false, Error: "连接 SMTP 服务器超时，请检查主机地址、端口及网络连通性。"); }
        catch (OperationCanceledException) { return new(false, Error: "连接 SMTP 服务器超时，请检查主机地址、端口及网络连通性。"); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new(false, Error: $"测试邮件发送失败：{CleanError(ex.Message, credentials.Secret)}");
        }
    }

    private (DeliveryConnection Connection, DeliveryCredentials Credentials, DeliveryTemplate Template) ResolveTestEmail(DeliveryDocument doc, TestEmailInput input)
    {
        var savedTemplate = input.TemplateId.HasValue
            ? doc.Templates.Find(x => x.Id == input.TemplateId.Value && x.Channel == "email") ?? throw DeliveryDocument.Invalid("template")
            : null;

        DeliveryConnection connection;
        DeliveryCredentials credentials;
        if (input.Connection is { } draft)
        {
            var normalized = draft.Id == Guid.Empty ? draft with { Id = Guid.NewGuid() } : draft;
            if (normalized.Kind != "smtp" || normalized.Usage != "email") throw DeliveryDocument.Invalid("smtp");
            DeliveryDocument.Check(normalized);
            connection = normalized;
            if (!string.IsNullOrEmpty(input.Secret))
            {
                if (input.Secret.Length > 2048) throw DeliveryDocument.Invalid("credentials");
                credentials = new(null, input.Secret);
            }
            else
            {
                var savedId = input.ConnectionId ?? (draft.Id == Guid.Empty ? (Guid?)null : draft.Id);
                var saved = savedId.HasValue ? store.Connections(doc).FirstOrDefault(x => x.Id == savedId.Value && x.Kind == "smtp" && x.Usage == "email") : null;
                if (saved is null || saved.Host != normalized.Host || saved.Port != normalized.Port ||
                    saved.Username != normalized.Username || saved.Security != normalized.Security)
                    throw DeliveryDocument.Invalid("credentials");
                credentials = store.Credentials(doc, saved.Id);
            }
        }
        else
        {
            var connectionId = input.ConnectionId ?? savedTemplate?.ConnectionId;
            connection = connectionId.HasValue
                ? store.Connections(doc).FirstOrDefault(x => x.Id == connectionId.Value && x.Kind == "smtp" && x.Usage == "email") ?? throw DeliveryDocument.Invalid("connectionId")
                : throw DeliveryDocument.Invalid("connectionId");
            credentials = store.Credentials(doc, connection.Id);
        }

        DeliveryTemplate template;
        if (!string.IsNullOrWhiteSpace(input.Subject) || !string.IsNullOrWhiteSpace(input.Html))
        {
            var draftTemplate = new DeliveryTemplate(Guid.NewGuid(), "测试邮件", "email", connection.Id, input.Subject, input.Html, input.Text);
            DeliveryDocument.Check(draftTemplate, connection);
            template = draftTemplate;
        }
        else if (savedTemplate is not null)
        {
            template = savedTemplate;
        }
        else
        {
            template = new DeliveryTemplate(
                Guid.NewGuid(),
                "连通性测试",
                "email",
                connection.Id,
                "SMTP 邮件服务连通性测试",
                "<h2>SMTP 邮件服务测试成功</h2><p>这是一封来自管理控制台的测试邮件，测试验证码为 <strong>{{ .Token }}</strong>，有效期为 {{ .ExpiryMinutes }} 分钟。</p><p>收件邮箱：{{ .Email }}</p>",
                "这是一封来自管理控制台的测试邮件，测试验证码为 {{ .Token }}，有效期为 {{ .ExpiryMinutes }} 分钟。");
        }

        return (connection, credentials, template);
    }

    internal static string DescribeAuthFailure(DeliveryConnection c)
    {
        var host = c.Host?.Trim().ToLowerInvariant() ?? "";
        var user = c.Username?.Trim() ?? "";
        var at = user.LastIndexOf('@');
        var domain = at > 0 ? user[(at + 1)..].ToLowerInvariant() : "";
        if (!string.IsNullOrEmpty(domain))
        {
            if (host is "smtp.163.com" or "smtp.126.com" or "smtp.yeah.net" &&
                domain is not ("163.com" or "126.com" or "yeah.net"))
            {
                return $"SMTP 身份认证失败：当前主机 {c.Host} 仅支持个人邮箱，企业域名账号（{user}）请将 SMTP 主机改为网易企业邮 smtp.qiye.163.com，并确认填写了正确的密码或客户端授权密码。";
            }

            if (host == "smtp.qq.com" && domain is not ("qq.com" or "foxmail.com" or "vip.qq.com"))
            {
                return $"SMTP 身份认证失败：当前主机 smtp.qq.com 仅支持个人 QQ 邮箱，企业域名账号（{user}）请改用腾讯企业邮 smtp.exmail.qq.com，并确认填写了密码或客户端专用密码。";
            }
        }

        return "SMTP 身份认证失败，请检查用户名与密码或客户端授权码是否正确。";
    }

    private static string CleanError(string? raw, string? secret)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "请核对 SMTP 配置后重试。";
        var cleaned = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (!string.IsNullOrEmpty(secret)) cleaned = cleaned.Replace(secret, "***", StringComparison.Ordinal);
        return cleaned.Length > 200 ? cleaned[..200] + "…" : cleaned;
    }
}
