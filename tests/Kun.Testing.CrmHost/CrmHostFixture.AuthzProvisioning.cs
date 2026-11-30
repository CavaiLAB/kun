using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Kun.Errors;
using Kun.Runtime;
using Kun.Surfaces.Abstractions;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    private protected const string Provisioned = "01900000-0000-7000-8000-000000000003";
    private protected const string ProvisionedOwner = "crm-provisioned-owner";
    private protected const string ProvisionedReader = "crm-provisioned-reader";
    private protected static readonly string[] CustomerPermissions = ["qian.sample.crm:customer:export", "qian.sample.crm:customer:read", "qian.sample.crm:customer:write"];
    private protected static readonly string[] BuiltinRoles = ["tenant.admin", "tenant.developer", "tenant.owner", "tenant.user"];
    private protected static readonly string[] DefaultGrants = ["tenant.owner=qian.sample.crm:customer:export", "tenant.owner=qian.sample.crm:customer:read",
        "tenant.owner=qian.sample.crm:customer:write", "tenant.user=qian.sample.crm:customer:read"];
}

public abstract partial class CrmHostFixture
{
    private protected static async Task<IReadOnlyList<JsonElement>> Provision(IPluginContext source, string subject) =>
        await source.DispatchAsync(SurfaceHookEvents.TenantProvisioned,
            new HookNotification(source, subject, JsonSerializer.SerializeToElement(new { tenantId = subject, plan = "standard" }), Ct), Ct);

    private protected static async Task AssertInvalid(IPluginContext source, string subject)
    {
        var error = await Assert.ThrowsAsync<ErrorException>(async () => await Provision(source, subject));
        Assert.Equal(PlatformErrors.InputInvalid, error.Error.Code);
    }

    // 元组里的数组按值比较。
    private protected static (string Roles, string Grants, string Installs, long Revision) Flatten((string[] Roles, string[] Grants, string[] Installs, long Revision) state) =>
        (string.Join(',', state.Roles), string.Join(',', state.Grants), string.Join(',', state.Installs), state.Revision);

    private protected static (string?, string?, string?, bool, bool, string?) View(JsonElement item) => (item.GetProperty("resource").GetString(), item.GetProperty("action").GetString(),
        item.GetProperty("risk").GetString(), item.GetProperty("stepUp").GetBoolean(), item.GetProperty("allowed").GetBoolean(), item.GetProperty("reason").GetString());

    private protected static async Task<JsonElement[]> MePermissions(RunningApp host, string tenantId, string subject)
    {
        using var response = await Me(host, tenantId, subject);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, host.FailureEvidence + body);
        Assert.True(response.Headers.CacheControl is { Private: true, NoStore: true }, response.Headers.CacheControl?.ToString());
        using var document = JsonDocument.Parse(body);
        return [.. document.RootElement.GetProperty("items").EnumerateArray().Select(item => item.Clone())];
    }

    private protected static Task<HttpResponseMessage> Me(RunningApp host, string tenantId, string subject, string kind = "service")
    {
        var message = new HttpRequestMessage(HttpMethod.Get, "/api/authz/me/permissions");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.Token(tenantId, "crm.read", subject, kind));
        return host.Send(message);
    }

    private protected static async Task<string?> Code(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return document.RootElement.GetProperty("code").GetString();
    }
}
