using Kun.Capabilities;
using Kun.Plugin.Sdk;
using Kun.Plugin.Sdk.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    private protected static void MapContractExclusion(WebApplication app)
    {
        foreach (var platform in new[] { false, true })
        {
            var endpoint = app.MapGet(platform ? "/api/exclusion/platform" : "/api/exclusion/tenant", () => Results.Ok("probe"))
                .WithMetadata(new PluginEndpointBinding("crm", "qian.sample.crm", CapabilityBindingRegistration.Key, "qian.sample.crm/customer.list"))
                .RequireAuthorization().Produces<string>();
            if (platform) endpoint.WithMetadata(new PlatformHttpContract("qian.sample.crm"));
        }
    }
}
