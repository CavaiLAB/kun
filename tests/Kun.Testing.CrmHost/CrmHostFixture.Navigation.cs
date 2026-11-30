using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Kun.Capabilities;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    private protected static async Task<NavigationItem[]> Menus(RunningApp host, string tenant)
    {
        using var response = await CatalogRequest(host, tenant, "/api/capabilities/navigation");
        Assert.True(response.StatusCode == HttpStatusCode.OK, host.FailureEvidence + await response.Content.ReadAsStringAsync(Ct));
        var value = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("private", value.GetProperty("cacheScope").GetString());
        return value.GetProperty("items").Deserialize<NavigationItem[]>(JsonSerializerOptions.Web)!;
    }
    private protected static async Task<JsonElement> Shell(RunningApp host, string tenant)
    {
        using var response = await CatalogRequest(host, tenant, "/api/capabilities/shell");
        Assert.True(response.StatusCode == HttpStatusCode.OK, host.FailureEvidence + await response.Content.ReadAsStringAsync(Ct));
        Assert.True(response.Headers.CacheControl is { NoStore: true, Private: true });
        var value = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("private", value.GetProperty("cacheScope").GetString());
        return value;
    }
    private protected static Task<HttpResponseMessage> MenuItem(RunningApp host, string tenant, string resource)
        => CatalogRequest(host, tenant, "/api/capabilities/navigation/item?resourceRef=" + Uri.EscapeDataString(resource));
    private protected static Task<HttpResponseMessage> Preference(RunningApp host, string tenant, string resource, NavigationPreference preference)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, "/api/capabilities/navigation/preference?resourceRef=" + Uri.EscapeDataString(resource)) { Content = JsonContent.Create(preference) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.Token(tenant, "crm.read crm.write"));
        return host.Send(request);
    }
}
