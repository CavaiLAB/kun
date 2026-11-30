using System.Text.Json;
using Kun.Authorization.Rbac.Abstractions;
using Kun.Data;
using Kun.EntityFrameworkCore;
using Kun.EntityFrameworkCore.Extensions;
using Kun.Profiles.Abstractions;
using Kun.Registry;
using Kun.Runtime;
using Kun.Surfaces;
using Kun.Surfaces.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Kun.Platform.Host;

/// <summary>
/// 宿主认识的一个组件：profile 条目的组件 id、清单 <c>runtime.entry</c> 应指向的入口类型、宿主登记（数据上下文、宿主服务）与实例工厂。
/// profile 里每个启用的条目都必须在目录里有对应项，否则宿主不启动；清单与实际 Provider 的 inject 不一致同样拒绝（防止 profile 与代码漂移）。
/// </summary>
public sealed class PlatformComponent
{
    /// <summary>新建目录项。</summary>
    /// <param name="plugin">组件 id，如 <c>qian.tenancy</c>。</param>
    /// <param name="entry">清单 <c>runtime.entry</c> 的期望值，如 <c>Kun.Tenancy.TenancyComponent, Kun.Tenancy</c>。</param>
    /// <param name="create">挂载时创建 Provider 实例。</param>
    /// <param name="register">组合时向宿主 DI 登记该组件需要的服务（数据上下文等）；条目被禁用时不调用。</param>
    public PlatformComponent(string plugin, string entry, Func<PlatformActivation, IKunPlugin> create, Action<PlatformServices>? register = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(plugin); ArgumentException.ThrowIfNullOrWhiteSpace(entry); ArgumentNullException.ThrowIfNull(create);
        Plugin = plugin; Entry = entry; Create = create; Register = register;
    }
    /// <summary>组件 id。</summary>
    public string Plugin { get; }
    /// <summary>清单 <c>runtime.entry</c> 的期望值。</summary>
    public string Entry { get; }
    /// <summary>实例工厂。</summary>
    public Func<PlatformActivation, IKunPlugin> Create { get; }
    /// <summary>宿主登记。</summary>
    public Action<PlatformServices>? Register { get; }
}

/// <summary>组合期的登记上下文：一个启用的 profile 条目、宿主 DI 与按登录绑定数据上下文的辅助方法。</summary>
public sealed class PlatformServices
{
    internal PlatformServices(IServiceCollection services, IConfiguration configuration, PlatformHostSettings settings, ResolvedProfileEntry entry)
    {
        Services = services; Configuration = configuration; Settings = settings; Entry = entry;
    }
    /// <summary>宿主 DI。</summary>
    public IServiceCollection Services { get; }
    /// <summary>宿主配置根。</summary>
    public IConfiguration Configuration { get; }
    /// <summary>宿主设置。</summary>
    public PlatformHostSettings Settings { get; }
    /// <summary>合成后的 profile 条目（含最终配置）。</summary>
    public ResolvedProfileEntry Entry { get; }

    /// <summary>把业务上下文绑到平台应用登录（受限角色，按租户 RLS）；连接在每次建上下文时现读 Secret 文件。</summary>
    public void AddAppData<TContext>(string schema) where TContext : KunStrictDbContext => AddData<TContext>(schema, "App");

    /// <summary>把上下文绑到 <paramref name="connection"/> 指名的独立登录（平台授权、平台审计）。</summary>
    public void AddData<TContext>(string schema, string connection) where TContext : KunStrictDbContext
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema); ArgumentException.ThrowIfNullOrWhiteSpace(connection);
        var settings = Settings;
        Services.AddKunData<TContext>((_, options) => options.UseNpgsql(settings.Connection(connection)).UseKunSchema(schema));
    }

    /// <summary>条目配置里的字符串字段（逐级取对象成员），没有即 null。</summary>
    public string? ConfigString(params string[] path)
    {
        var current = Entry.Config;
        foreach (var name in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(name, out current)) return null;
        }
        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }
}

/// <summary>挂载期的上下文：宿主容器、真实装载器、预装绑定，以及从预装组件 metadata 编译出的权限目录。</summary>
public sealed class PlatformActivation
{
    internal PlatformActivation(IServiceProvider services, PluginLoader runtime, IReadOnlyList<RegistryComponentBinding> installed, IReadOnlyList<PermissionCatalog> permissions)
    {
        Services = services; Runtime = runtime; Installed = installed; Permissions = permissions;
    }
    /// <summary>宿主容器。</summary>
    public IServiceProvider Services { get; }
    /// <summary>真实装载器。</summary>
    public PluginLoader Runtime { get; }
    /// <summary>预装绑定（profile 条目的组件文件夹）。</summary>
    public IReadOnlyList<RegistryComponentBinding> Installed { get; }
    /// <summary>预装组件 metadata（<c>metadata/permissions.json</c> 与 <c>roles.json</c>）编译出的权限目录。</summary>
    public IReadOnlyList<PermissionCatalog> Permissions { get; }
}

/// <summary>平台插件树的内置目录：S1 平台表面与运营接口需要的实际 Provider。</summary>
public static class PlatformComponents
{
    internal static IReadOnlyList<IPlatformHostModule> Modules { get; } =
    [
        new DataHostModule(),
        new EventsHostModule(),
        new ModelGatewayHostModule(),
        new TenancyHostModule(),
        new AuthzHostModule(),
        new AuditHostModule(),
        new ConfigurationHostModule(),
        new RegistryHostModule(),
        new CapabilitiesHostModule(),
        new LifecycleHostModule()
    ];

    /// <summary>
    /// Data / Events / Tenancy / Authz / Audit / Config / Registry / Capabilities / Lifecycle。除 Authz 外都用清单 <c>runtime.entry</c> 指向的分发入口；
    /// Authz 的分发入口不预置权限目录，平台宿主改用同一 Provider 的程序化入口，传入预装组件 metadata 编译出的目录（inject 与清单相同）。
    /// </summary>
    public static IReadOnlyList<PlatformComponent> BuiltIn { get; } = Modules.Select(module => module.Component).ToArray();

    // 宿主自身需要的共用端口：表面解析与校验、工具契约散列（Capabilities 与 Registry 共用）。
    internal static void RegisterShared(IServiceCollection services)
    {
        services.AddSingleton<SurfaceValidator>();
        services.AddSingleton<ISurfaceReader>(sp => sp.GetRequiredService<SurfaceValidator>());
        services.AddSingleton<ISurfaceValidator>(sp => sp.GetRequiredService<SurfaceValidator>());
        services.AddSingleton<IToolContractHasher, ToolContractHasher>();
    }
}
