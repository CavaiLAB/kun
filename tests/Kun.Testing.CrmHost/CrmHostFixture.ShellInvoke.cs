using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kun.Audit;
using Kun.Core.MultiTenancy;
using Kun.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    private protected const string ListInput = """{"skip":0,"take":100}""";
    private protected static string CustomerInput(Guid key, string name) => JsonSerializer.Serialize(new CreateCustomerCommand(key, name), JsonSerializerOptions.Web);
    private protected static string CustomerKey(Guid id) => JsonSerializer.Serialize(new GetCustomerQuery(id), JsonSerializerOptions.Web);

    // 外壳 bridge.invoke 的形状：先取防伪令牌（非安全方法），经网关的规范路径发到平台表面的通用执行入口；写能力带 Idempotency-Key（与正文里的业务幂等键同值）。
    private protected static async Task<HttpResponseMessage> ShellInvoke(HttpClient browser, Uri address, string capability, string body, Guid? idempotencyKey = null)
    {
        var csrf = JsonNode.Parse(await Through(browser, address, "auth/csrf"))!;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "api/capabilities/" + capability + "/invoke")) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add((string)csrf["headerName"]!, (string)csrf["token"]!);
        if (idempotencyKey is { } key) request.Headers.Add("Idempotency-Key", key.ToString("D"));
        return await browser.SendAsync(request, Ct);
    }

    private protected static async Task<CustomerPage> ShellList(HttpClient browser, Uri address)
    {
        using var response = await ShellInvoke(browser, address, ListId, ListInput);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        return JsonSerializer.Deserialize<CustomerPage>(body, JsonSerializerOptions.Web)!;
    }

    private protected static HttpRequestMessage Bearer(HttpMethod method, string path, string token, string body, Guid? idempotencyKey = null)
    {
        var message = new HttpRequestMessage(method, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (idempotencyKey is { } key) message.Headers.Add("Idempotency-Key", key.ToString("D"));
        return message;
    }

    // 与网关签给平台表面的 S2S 同形（RS256、网关 issuer、受众 jiangxin-platform、60 秒）；主体、租户、成员与身份修订取自会话快照，actor 给出时多一个 act。
    private protected static string SurfaceToken(RunningApp host, JsonNode session, object? actor)
    {
        var claims = new Dictionary<string, object?>
        {
            ["sub"] = (string?)session["subject"],
            ["principal_kind"] = "user",
            ["tenant_id"] = (string?)session["tenantId"],
            ["membership_id"] = (string?)session["membershipId"],
            ["identity_revision"] = (long)session["identityRevision"]!
        };
        if (actor is not null) claims["act"] = actor;
        return SignSurfaceToken(host, claims);
    }

    // 机器主体的同形令牌：没有成员与身份修订，session_id 即 jti。身份服务在 S1 不签发 Agent 令牌，Agent 主体只能这样构造。
    private protected static string SurfaceMachineToken(RunningApp host, string kind, string subject, string tenant) =>
        SignSurfaceToken(host, new Dictionary<string, object?> { ["sub"] = subject, ["principal_kind"] = kind, ["tenant_id"] = tenant });

    private protected static string SignSurfaceToken(RunningApp host, Dictionary<string, object?> claims)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); var id = Guid.CreateVersion7().ToString();
        var payload = new Dictionary<string, object?>(claims)
        {
            ["iss"] = ShellGatewayIssuer,
            ["aud"] = new[] { PlatformSurfaceHost.Audience },
            ["roles"] = Array.Empty<string>(),
            ["scope"] = "crm.read crm.write",
            ["session_id"] = id,
            ["jti"] = id,
            ["iat"] = now,
            ["nbf"] = now,
            ["exp"] = now + 60
        };
        return new JsonWebTokenHandler().CreateToken(JsonSerializer.Serialize(payload), new SigningCredentials(host.ManagementSigningKey, SecurityAlgorithms.RsaSha256));
    }

    // 租户链上的全部记录与决策日志、本租户的 Outbox 事件信封（Outbox 表供投递器跨租户读取，按信封的 tenant_id 过滤）；顺带核对客户行数与整条链的哈希。
    private protected static async Task<(AuditRecord[] Records, (string Actor, string Result, string EntryPoint, string Target, string Reason)[] Decisions, JsonElement[] Events)> TenantTrail(
        RunningApp host, string tenantId, int customers)
    {
        using (host.App.Services.GetRequiredService<ITenantContext>().BeginScope(Guid.ParseExact(tenantId, "D")))
        {
            List<string> events;
            await using (var session = await host.App.Services.GetRequiredService<IDataService>().OpenAsync<CrmDbContext>(Ct))
            {
                Assert.Equal(customers, await session.Context.Customers.CountAsync(Ct));
                events = await session.Context.OutboxMessages.Where(row => row.TenantId == tenantId).Select(row => row.Payload).ToListAsync(Ct);
            }
            var trail = Runtime(host).Source().Audit();
            var records = (await ReadTenantChain(trail)).Select(entry => entry.Record).ToArray();
            Assert.True((await trail.VerifyAsync(Ct)).Valid);
            return (records, await Decisions(host, tenantId), [.. events.Select(text => JsonSerializer.Deserialize<JsonElement>(text))]);
        }
    }
}
