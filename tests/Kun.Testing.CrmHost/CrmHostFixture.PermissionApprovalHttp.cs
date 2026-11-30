using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Kun.Audit;
using Kun.Core.MultiTenancy;
using Kun.EventBus;
using Kun.Lifecycle;
using Kun.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    private protected const string Connector = "acme.connector";
    private protected static readonly string[] ConnectorScopes = ["tenant"];
    private protected static readonly string[] ConnectorPlatform = ["tenant:read", "notify:send"];
    private protected static readonly string[] ConnectorPlatformSorted = ["notify:send", "tenant:read"];
    private protected static readonly string[] ConnectorEgress = ["api.example.test"];
    private protected static readonly object[] ConnectorSecrets = [new { name = "connector/token", scope = "tenant" }];
    private protected static readonly object ConnectorGrants = new { platform = ConnectorPlatform, data = Array.Empty<string>(), egress = ConnectorEgress, secrets = ConnectorSecrets, ui = new { connectSrc = Array.Empty<string>() } };
    private protected const string ConnectorApprovalPath = "/plugins/" + Connector + "/versions/1.0.0/permissions";
    private protected const string ApprovalAdmin = "approval-admin";
    private protected const string ApprovalMember = "approval-member";
}

public abstract partial class CrmHostFixture
{
    // 声明反向权限的连接器组件：平台安装、激活，并授权给 A（权益已到位，只差批准）。
    private protected static async Task<IPluginLifecycleController> InstallConnector(RunningApp host, LifecyclePlatform platform)
    {
        var lifecycle = LifecyclePlatform.Lifecycle(host);
        var files = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
        {
            [".qian-plugin/plugin.json"] = JsonSerializer.SerializeToUtf8Bytes(new
            {
                id = Connector,
                version = "1.0.0",
                description = "声明反向权限、经租户管理员批准后才开通的连接器组件。",
                author = new { name = "Acme" },
                license = "Apache-2.0",
                @interface = new { displayName = "connector", category = "testing" },
                inject = Array.Empty<string>(),
                provides = Array.Empty<string>(),
                scopes = ConnectorScopes,
                policy = new
                {
                    tier = "official",
                    sandbox = "none",
                    authentication = "ON_INSTALL",
                    egress = ConnectorEgress,
                    permissions = new { platform = ConnectorPlatform, secrets = ConnectorSecrets }
                }
            })
        };
        var digest = LifecycleArtifactDigest(files);
        using (EventEnvelopeScope.Begin(Operator))
        {
            var revision = await lifecycle.InstallAsync(new PluginArtifact(files, digest, platform.Sign(digest)), "operator", Ct);
            await lifecycle.ActivateAsync(Connector, revision.Revision, "operator", Ct);
            await lifecycle.EntitleAsync(A, Connector, "operator", Ct);
        }
        return lifecycle;
    }

    // 租户链上的批准条目（经审计组件读取，读前先验整条链）。
    private protected static async Task<AuditChainEntry[]> ApprovalAudit(RunningApp host, string tenantId)
    {
        var audit = host.App.Services.GetRequiredService<CrmCommandRuntime>().Loader.GetContext("audit", ScopeKey.Global).Audit();
        using (host.App.Services.GetRequiredService<ITenantContext>().BeginScope(Guid.ParseExact(tenantId, "D")))
        {
            Assert.True((await audit.VerifyAsync(Ct)).Valid);
            return [.. (await ReadTenantChain(audit)).Where(entry => entry.Record.CapabilityId == "qian.lifecycle/permissions.approve")];
        }
    }

    // 连接器在 A 的首次批准：主体即批准人，资源同判定资源，载荷带渠道 tenant 与规范化的本次内容，上一次为 null。
    private protected static void AssertApprovalAudit(AuditChainEntry entry, string actorType, string actor)
    {
        var record = entry.Record;
        Assert.Equal((A, actorType, actor, "api", (string?)("lifecycle/install:" + A + "/" + Connector + "@1.0.0"), "success"),
            (record.TenantId, record.ActorType, record.ActorId, record.Channel, record.Resource, record.Result));
        var expected = JsonSerializer.SerializeToElement(new
        {
            pluginId = Connector,
            version = "1.0.0",
            via = PermissionApprovalChannels.Tenant,
            previous = (object?)null,
            approved = new { platform = ConnectorPlatformSorted, data = Array.Empty<string>(), egress = ConnectorEgress, secrets = ConnectorSecrets, ui = new { connectSrc = Array.Empty<string>() } }
        });
        Assert.True(JsonElement.DeepEquals(expected, record.Payload), record.Payload.GetRawText());
    }

    private protected static Task<HttpResponseMessage> ApprovalRequest(RunningApp host, HttpMethod method, string tenant, string path, string? body = null, string? subject = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        // 默认是 A 的 Owner / B 的使用者（服务主体 Writer）；指定 subject 时以该租户的另一个服务主体调用。
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.Token(tenant, "crm.read crm.write", subject));
        return host.Send(request);
    }
}
