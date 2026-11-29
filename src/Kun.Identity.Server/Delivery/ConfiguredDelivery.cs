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

    internal static MimeMessage Mail(DeliveryTemplate t, string sender, string destination, string code)
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(sender));
        message.To.Add(MailboxAddress.Parse(destination));
        message.Subject = DeliveryMail.Render(t.Subject!, destination, code, false);
        var body = new BodyBuilder { HtmlBody = DeliveryMail.Render(t.Html!, destination, code, true) };
        if (!string.IsNullOrEmpty(t.Text)) body.TextBody = DeliveryMail.Render(t.Text, destination, code, false);
        message.Body = body.ToMessageBody();
        return message;
    }

    private static async Task SendMailAsync(DeliveryConnection c, DeliveryTemplate t, DeliveryCredentials credentials, string destination, string code, CancellationToken ct)
    {
        using var message = Mail(t, c.Sender!, destination, code);
        using var client = new SmtpClient { Timeout = 10000 };
        var tls = c.Security switch
        {
            "SslOnConnect" => SecureSocketOptions.SslOnConnect,
            "StartTls" => SecureSocketOptions.StartTls,
            "Local" when c.Id == DeliveryDocument.DeploymentEmail => SecureSocketOptions.None,
            _ => throw new InvalidOperationException()
        };
        await client.ConnectAsync(c.Host!, c.Port, tls, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(c.Username)) await client.AuthenticateAsync(c.Username, credentials.Secret ?? throw new InvalidOperationException(), ct).ConfigureAwait(false);
        await client.SendAsync(message, ct).ConfigureAwait(false);
    }
}
