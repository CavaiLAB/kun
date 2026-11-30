using System.Text.Json;
using Kun.Audit;
using Kun.Authorization.Rbac;
using Kun.Authorization.Rbac.Abstractions;
using Kun.Core.MultiTenancy;
using Kun.Data;
using Kun.EntityFrameworkCore;
using Kun.EntityFrameworkCore.Extensions;
using Kun.EventBus;
using Kun.EventBus.DependencyInjection;
using Kun.Mediator.DependencyInjection;
using Kun.MultiTenancy;
using Kun.Plugin.Sdk;
using Kun.Registry;
using Kun.Registry.AspNetCore;
using Kun.Runtime;
using Kun.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    private protected static void MapSettingsRegistry(WebApplication app) => app.MapKunRegistry(http =>
        http.RequestServices.GetRequiredService<CrmCommandRuntime>().Loader.GetContext("registry", ScopeKey.Global));

    private protected async Task<SettingsReaderHost> SettingsReplica(LifecyclePlatform platform)
    {
        var builder = Host.CreateApplicationBuilder(); builder.Logging.ClearProviders();
        builder.Services.AddSingleton<ITenantContext>(new AsyncLocalTenantContext());
        builder.Services.AddKunEventBus(registrar => registrar.RegisterTenancyEvents().RegisterRegistryEvents().RegisterAuthzEvents());
        builder.Services.AddKunMediator(mediator => mediator.AddKunTenancyEvents().AddKunRegistryEvents().AddKunAuthzEvents()); builder.Services.AddKunEvents();
        builder.Services.AddKunData<TenancyDbContext>((_, options) => options.UseNpgsql(postgres.AppConnectionString).UseKunSchema(TenancyDbContext.Schema));
        builder.Services.AddKunData<RegistryDbContext>((_, options) => options.UseNpgsql(postgres.AppConnectionString).UseKunSchema(RegistryDbContext.Schema));
        builder.Services.AddKunData<AuditDbContext>((_, options) => options.UseNpgsql(postgres.AppConnectionString).UseKunSchema(AuditDbContext.Schema));
        var host = builder.Build(); await host.StartAsync(Ct); var loader = new PluginLoader(host.Services);
        var original = platform.RegistryOptions;
        var registry = new RegistryPlugin(new RegistryRuntimeOptions
        {
            Runtime = loader,
            InstalledComponents = original.InstalledComponents,
            Profiles = original.Profiles,
            Profile = original.Profile,
            Surfaces = original.Surfaces,
            Resolve = original.Resolve
        });
        await loader.MountAsync([
            Definition("data", new DataPlugin(), [DataDefinition.Key]), Definition("audit", new AuditPlugin(), [AuditDefinition.Key, CommandPolicies.AuditKey]),
            Definition("registry", registry, [RegistryDefinition.Key]), Definition("tenancy", new TenancyPlugin(), [TenancyDefinition.Key, CommandPolicies.TenancyKey])], Ct);
        Assert.Equal(PluginState.Ready, loader.GetState("registry", ScopeKey.Global));
        await loader.GetContext("registry", ScopeKey.Global).Registry().StartAsync(Ct);
        return new SettingsReaderHost(host, loader);
        static PluginDefinition Definition(string id, IKunPlugin plugin, ServiceKey[] keys) => new(new PluginEntry(id, "qian." + id, "1.0.0", ScopeKey.Global, 0,
            JsonSerializer.SerializeToElement(new { })), plugin, keys);
    }
    private protected sealed class SettingsReaderHost(IHost host, PluginLoader loader) : IAsyncDisposable
    {
        internal ITenantContext Tenant => host.Services.GetRequiredService<ITenantContext>();
        internal ITenantSettings Settings => loader.GetContext("tenancy", ScopeKey.Global).Inject<ITenantSettings>(TenantSettings.Key);
        public async ValueTask DisposeAsync() { await loader.GetContext("registry", ScopeKey.Global).Registry().DisposeAsync(); await loader.DisposeAsync(); await host.StopAsync(Ct); host.Dispose(); }
    }
}
