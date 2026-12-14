using System.Net;
using System.Net.Sockets;
using System.Text;
using Kun.Testing.Containers;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;

namespace Kun.Identity.Server.Tests;

public sealed class IntegrationMailTransportTests(PostgresFixture postgres, RedisFixture redis) : IClassFixture<PostgresFixture>, IClassFixture<RedisFixture>
{
    [Fact]
    public async Task 注册入口通过选定模板发送真实SMTP消息_登录场景可以单独停用()
    {
        var ct = TestContext.Current.CancellationToken;
        using var smtp = new TcpListener(IPAddress.Loopback, 0);
        smtp.Start();
        await using var host = await AccountsHost.Start(postgres, redis: redis.ConnectionString, configure: b =>
        {
            b.Services.AddDeliveryIntegrations();
            b.Configuration["Identity:Channels:Registration"] = "true";
            b.Configuration["Identity:Channels:Email:Enabled"] = "true";
            b.Configuration["Identity:Channels:Email:Host"] = "127.0.0.1";
            b.Configuration["Identity:Channels:Email:Port"] = ((IPEndPoint)smtp.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            b.Configuration["Identity:Channels:Email:Security"] = "Local";
            b.Configuration["Identity:Channels:Email:From"] = "notice@example.test";
        });
        var store = host.Services.GetRequiredService<IntegrationStore>();
        var t = new DeliveryTemplate(Guid.NewGuid(), "注册专用", "email", DeliveryDocument.DeploymentEmail, "注册 {{ .Email }}",
            "<b>{{ .Token }}</b>", "本次注册验证码为 {{ .Token }}，{{ .ExpiryMinutes }} 分钟内有效。");
        await store.EditAsync(0, doc => store.SaveTemplate(doc, t.Id, t), ct);
        await store.EditAsync(1, doc => store.Bind(doc, "email-register", t.Id), ct);
        await store.EditAsync(2, doc => store.Bind(doc, "email-login", null), ct);
        // 本用例需要实际可用的共享缓存。先等待一次往返，排除临时 Redis 首次握手尚未就绪的窗口。
        await host.Redis!.GetDatabase().PingAsync().WaitAsync(ct);
        Assert.True(host.Redis.IsConnected);
        Assert.True(await host.Services.GetRequiredService<ConfiguredDelivery>().IsAvailableAsync("email", "register", ct));
        var browser = host.NewBrowser();
        var methods = await browser.Json(HttpMethod.Get, "api/identity/login-methods");
        Assert.True(methods.Body.GetProperty("registration").GetBoolean());
        Assert.False(methods.Body.GetProperty("email").GetBoolean());
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var receipt = ReceiveAsync(smtp, deadline.Token);
        var sent = await browser.Json(HttpMethod.Post, "api/identity/codes",
            new { client_id = "web", purpose = "register", channel = "email", identifier = "reader@example.test" });
        Assert.Equal(HttpStatusCode.OK, sent.Status);
        Assert.False(sent.Body.TryGetProperty("code", out _));
        using var message = await receipt;
        Assert.Equal("注册 reader@example.test", message.Subject);
        Assert.Matches(@"^本次注册验证码为 \d{6}，5 分钟内有效。", message.TextBody);
        Assert.Matches(@"<b>\d{6}</b>", message.HtmlBody);
    }

    [Fact]
    public async Task 测试发件接口支持真实SMTP投递与草稿模板渲染_不可达服务器返回可读错误()
    {
        var ct = TestContext.Current.CancellationToken;
        using var smtp = new TcpListener(IPAddress.Loopback, 0);
        smtp.Start();
        await using var host = await AccountsHost.Start(postgres, redis: redis.ConnectionString, configure: b =>
        {
            b.Services.AddDeliveryIntegrations();
            b.Configuration["Identity:Channels:Email:Enabled"] = "true";
            b.Configuration["Identity:Channels:Email:Host"] = "127.0.0.1";
            b.Configuration["Identity:Channels:Email:Port"] = ((IPEndPoint)smtp.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            b.Configuration["Identity:Channels:Email:Security"] = "Local";
            b.Configuration["Identity:Channels:Email:From"] = "notice@example.test";
        });
        var delivery = host.Services.GetRequiredService<ConfiguredDelivery>();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));

        var receipt = ReceiveAsync(smtp, deadline.Token);
        var result = await delivery.SendTestEmailAsync(new TestEmailInput(
            "reader@example.test",
            ConnectionId: DeliveryDocument.DeploymentEmail,
            Subject: "Infini验证码",
            Html: "<div style=\"background:#4AC866\"><h2>您好！</h2><div>{{ .Token }}</div></div>"), deadline.Token);
        Assert.True(result.Ok);
        Assert.Matches(@"^\d{6}$", result.Code);
        using var message = await receipt;
        Assert.Equal("Infini验证码", message.Subject);
        Assert.Contains(result.Code!, message.HtmlBody, StringComparison.Ordinal);

        await Assert.ThrowsAsync<Kun.Errors.ErrorException>(() => delivery.SendTestEmailAsync(
            new TestEmailInput("not-an-email", ConnectionId: DeliveryDocument.DeploymentEmail), ct));

        using var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var unusedPort = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        var unreachable = await delivery.SendTestEmailAsync(new TestEmailInput(
            "reader@example.test",
            Connection: new DeliveryConnection(Guid.NewGuid(), "smtp", "不可达测试", "email", "", "127.0.0.1", unusedPort, "SslOnConnect", "notice@example.test", "bot"),
            Secret: "secret-should-not-leak"), deadline.Token);
        Assert.False(unreachable.Ok);
        Assert.False(string.IsNullOrWhiteSpace(unreachable.Error));
        Assert.DoesNotContain("secret-should-not-leak", unreachable.Error!, StringComparison.Ordinal);

        var sender = ConfiguredDelivery.ResolveSender("匠心工业智能体平台", "iclaw@emergen.cn");
        Assert.Equal("匠心工业智能体平台", sender.Name);
        Assert.Equal("iclaw@emergen.cn", sender.Address);

        var mismatchHint = ConfiguredDelivery.DescribeAuthFailure(
            new DeliveryConnection(Guid.NewGuid(), "smtp", "企业邮箱", "email", "", "smtp.163.com", 465, "SslOnConnect", "匠心工业智能体平台", "iclaw@emergen.cn"));
        Assert.Contains("smtp.qiye.163.com", mismatchHint, StringComparison.Ordinal);
    }

    // 测试只开放回环 SMTP 收件端，客户端与 MIME 编码使用正式投递实现。
    internal static async Task<MimeMessage> ReceiveAsync(TcpListener listener, CancellationToken ct)
    {
        using var connection = await listener.AcceptTcpClientAsync(ct);
        await using var stream = connection.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        await using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { AutoFlush = true, NewLine = "\r\n" };
        await writer.WriteLineAsync("220 localhost ESMTP");
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line == "DATA")
            {
                await writer.WriteLineAsync("354 Send message");
                var content = new StringBuilder();
                while (await reader.ReadLineAsync(ct) is { } body && body != ".")
                    content.Append(body.StartsWith("..", StringComparison.Ordinal) ? body[1..] : body).Append("\r\n");
                await writer.WriteLineAsync("250 Accepted");
                using var raw = new MemoryStream(Encoding.ASCII.GetBytes(content.ToString()));
                return await MimeMessage.LoadAsync(raw, ct);
            }
            await writer.WriteLineAsync("250 OK");
        }
        throw new EndOfStreamException();
    }
}
