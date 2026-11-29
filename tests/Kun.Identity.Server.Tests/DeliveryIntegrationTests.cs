using System.Text.Json;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Kun.Testing.Containers;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server.Tests;

public sealed class DeliveryIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task 配置持久化且按实例和场景选择_凭据只写_旧修订与占用项被拒绝()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await AccountsHost.Start(postgres, configure: b => b.Services.AddDeliveryIntegrations());
        var store = host.Services.GetRequiredService<IntegrationStore>();
        var delivery = host.Services.GetRequiredService<IIdentityCodeDelivery>();
        var a = new DeliveryConnection(Guid.NewGuid(), "aliyun", "生产 A", "sms");
        var b = a with { Id = Guid.NewGuid(), Name = "生产 B" };
        var key = Guid.NewGuid().ToString("N");
        var secret = Guid.NewGuid().ToString("N");
        var t = new DeliveryTemplate(Guid.NewGuid(), "登录验证", "sms", b.Id, Sign: "测试", TemplateCode: "SMS_TEST", TokenParameter: "pin");
        await store.EditAsync(0, d => store.SaveConnection(d, a.Id, new(0, a, key, secret)), ct);
        await store.EditAsync(1, d => store.SaveConnection(d, b.Id, new(1, b, key, secret)), ct);
        await store.EditAsync(2, d => store.SaveTemplate(d, t.Id, t), ct);
        await store.EditAsync(3, d => store.Bind(d, "sms-login", t.Id), ct);
        Assert.True(await delivery.IsAvailableAsync("sms", "login", ct));
        Assert.False(await delivery.IsAvailableAsync("email", "register", ct));
        var (_, doc) = await store.ReadAsync(ct);
        Assert.Equal(b.Id, store.Resolve(doc, "sms", "login")!.Value.Connection.Id);
        var view = JsonSerializer.Serialize(await store.ViewAsync(ct));
        Assert.DoesNotContain(key, view, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, view, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(doc), StringComparison.Ordinal);
        Assert.Equal(secret, store.Credentials(doc, b.Id).Secret);
        await Assert.ThrowsAsync<ErrorException>(() => store.EditAsync(2, d => store.Bind(d, "sms-login", null), ct));
        await Assert.ThrowsAsync<ErrorException>(() => store.EditAsync(4, d => IntegrationStore.Remove(d, "connections", b.Id), ct));
        await Assert.ThrowsAsync<ErrorException>(() => store.EditAsync(4, d => IntegrationStore.Remove(d, "templates", t.Id), ct));
        await Assert.ThrowsAsync<ErrorException>(() => store.EditAsync(4, d => store.Bind(d, "email-login", t.Id), ct));
        await store.EditAsync(4, d => store.Bind(d, "sms-login", null), ct);
        Assert.False(await delivery.IsAvailableAsync("sms", "login", ct));
    }

    [Fact]
    public void 厂商参数与邮件生成使用已保存的模板()
    {
        var t = new DeliveryTemplate(Guid.NewGuid(), "登录", "sms", null, Sign: "应用", TemplateCode: "12345",
            TokenParameter: "pin", MinutesParameter: "ttl", AppId: "1400123456", Region: "ap-guangzhou", ParameterOrder: "minutes,token");
        var ali = ConfiguredDelivery.AliyunRequest(t, "+8613900000000", "654321");
        Assert.Equal("13900000000", ali.PhoneNumbers);
        Assert.Equal("654321", JsonDocument.Parse(ali.TemplateParam).RootElement.GetProperty("pin").GetString());
        Assert.Equal("5", JsonDocument.Parse(ali.TemplateParam).RootElement.GetProperty("ttl").GetString());
        var qq = ConfiguredDelivery.TencentRequest(t, "+8613900000000", "654321");
        Assert.Equal(["+8613900000000"], qq.PhoneNumberSet);
        Assert.Equal(["5", "654321"], qq.TemplateParamSet);
        Assert.Equal(t.AppId, qq.SmsSdkAppId);
        var mail = t with { Channel = "email", Subject = "验证 {{ .Email }}", Html = "<b>{{ .Token }}</b>", Text = "验证码 {{ .Token }}" };
        using var message = ConfiguredDelivery.Mail(mail, "notice@example.test", "reader@example.test", "654321");
        Assert.Equal("验证 reader@example.test", message.Subject);
        Assert.Equal("<b>654321</b>", message.HtmlBody);
        Assert.Equal("验证码 654321", message.TextBody);
        DeliveryMail.Validate("<style>@media screen{p{color:black}}</style>{{ .Token }}", true);
        Assert.Throws<ErrorException>(() => DeliveryMail.Validate("{{ .Other }} {{ .Token }}", true));
        Assert.Throws<ErrorException>(() => DeliveryMail.Validate("缺少验证码", true));
    }
}
