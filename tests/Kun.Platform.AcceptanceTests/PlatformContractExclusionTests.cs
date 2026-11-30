using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kun.Capabilities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Platform.AcceptanceTests;

public sealed partial class CapabilityTests
{
    [Fact]
    public async Task 平台双标记端点从租户契约排除_同绑定普通端点保留_构建契约均保留()
    {
        await using var host = await Start(capabilities: true, contractExclusion: true);
        using var response = await CatalogRequest(host, A, "/api/capabilities/openapi.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var visible = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("paths");
        Assert.True(visible.TryGetProperty("/api/exclusion/tenant", out _));
        Assert.False(visible.TryGetProperty("/api/exclusion/platform", out _));
        var complete = (await host.App.Services.GetRequiredService<IHttpContractSource>().CompileDocumentAsync("qian.sample.crm", Ct)).GetProperty("paths");
        Assert.True(complete.TryGetProperty("/api/exclusion/tenant", out _));
        Assert.True(complete.TryGetProperty("/api/exclusion/platform", out _));
    }
}
