using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kun.Audit;
using Kun.Authorization.Rbac;
using Kun.Capabilities;
using Kun.Capabilities.AspNetCore;
using Kun.Core.MultiTenancy;
using Kun.Data;
using Kun.EntityFrameworkCore;
using Kun.EntityFrameworkCore.Extensions;
using Kun.Plugin.Sdk;
using Kun.Profiles;
using Kun.Profiles.Abstractions;
using Kun.Registry;
using Kun.Runtime;
using Kun.Surfaces;
using Kun.Surfaces.Abstractions;
using Kun.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    private protected const string CreateId = "qian.sample.crm/customer.create";
    private protected static readonly string[] CatalogScopes = ["global", "tenant"];
}

public abstract partial class CrmHostFixture
{
    // 在真实 CRM 组件之后再登记一个输入带租户字段的能力（租户只能来自令牌，PRD 7.2.1）。
    private protected sealed class TenantFieldProbePlugin(IKunPlugin inner) : IKunPlugin
    {
        public IReadOnlyList<ServiceKey> Inject => inner.Inject;
        public async ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct)
        {
            await inner.ApplyAsync(ctx, config, ct);
            ctx.ProvideCapability<TenantProbeQuery, CustomerPage>();
        }
    }

    internal sealed record TenantProbeQuery(string TenantId, int Take) : ICapabilityRequest<CustomerPage>
    {
        internal const string Id = "qian.sample.crm/customer.tenant-probe";
        public static IReadOnlyList<string> RequiredPermissions { get; } = ["qian.sample.crm:customer:read"];
        public static CapabilityContract KunCapability { get; } = new("qian.sample.crm",
            """{"name":"customer.tenant-probe","description":"按调用方给出的租户读取客户；契约不合格，平台宿主在登记阶段拒绝。","sideEffect":"read","policyHint":"allow","idempotent":false,"async":"none","requiredScopes":["crm.read"],"requiredSecrets":[],"dataClassification":"internal","costTier":"low","contractVersion":"crm-v1","audit":false,"agent":{"expose":false,"requiresConfirmation":false},"binding":{"kind":"command","id":"qian.sample.crm/customer.tenant-probe"},"requiredPermission":"qian.sample.crm:customer:read"}""",
            ProbeJson.Default.TenantProbeQuery, CrmCommandJson.Default.CustomerPage);
    }

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true)]
    [JsonSerializable(typeof(TenantProbeQuery))]
    internal sealed partial class ProbeJson : JsonSerializerContext;

    private protected static HashSet<string> ReferencedBusinessSchemas(JsonElement document)
    {
        var names = new HashSet<string>(StringComparer.Ordinal); var pending = new Queue<string>();
        foreach (var path in document.GetProperty("paths").EnumerateObject())
            if (path.Name.StartsWith("/api/customers", StringComparison.Ordinal) || path.Name.Contains("/qian.sample.crm/", StringComparison.Ordinal)) Visit(path.Value);
        while (pending.TryDequeue(out var key)) Visit(document.GetProperty("components").GetProperty("schemas").GetProperty(key));
        return names;
        void Visit(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
                foreach (var member in value.EnumerateObject())
                {
                    if (member.Name == "$ref" && member.Value.ValueKind == JsonValueKind.String && member.Value.GetString() is { } reference && reference.StartsWith("#/components/schemas/", StringComparison.Ordinal))
                    { var key = reference.Split('/')[3]; if (names.Add(key)) pending.Enqueue(key); }
                    else Visit(member.Value);
                }
            else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) Visit(item);
        }
    }

    private protected static async Task AssertAbsent(RunningApp host, string tenant)
    {
        using var list = await CatalogRequest(host, tenant, "/api/capabilities"); Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Empty((await list.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items").EnumerateArray());
        using var prompt = await CatalogRequest(host, tenant, "/api/acceptance/prompt"); Assert.Equal(HttpStatusCode.OK, prompt.StatusCode);
        Assert.DoesNotContain("qian.sample.crm/", await prompt.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        using var invoke = await Invoke(host, tenant); Assert.Equal(HttpStatusCode.NotFound, invoke.StatusCode);
    }
    private protected static Task<HttpResponseMessage> CatalogRequest(RunningApp host, string tenant, string path, string scopes = "crm.read crm.write")
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.Token(tenant, scopes));
        return host.Send(request);
    }
    private protected static Task<HttpResponseMessage> Invoke(RunningApp host, string tenant)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/capabilities/qian.sample.crm/customer.create/invoke")
        { Content = JsonContent.Create(new CreateCustomerCommand(Guid.CreateVersion7(), "catalog customer")) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.Token(tenant, "crm.read crm.write"));
        return host.Send(request);
    }
    private protected static void ConfigureCapabilities(WebApplicationBuilder builder, string connection, string navigationConnection, string migrations)
    {
        builder.Services.AddKunHttpContracts();
        builder.Configuration["Qian:Profile"] = "platform"; // 业务端点的可见性门由参考宿主自身装配。
        builder.Services.AddKunData<CapabilitiesDbContext>((_, options) => options.UseNpgsql(navigationConnection).UseKunSchema(CapabilitiesDbContext.Schema));
        // 只有能力上下文随包带迁移；迁移连接用属主角色，在线连接仍是受限业务角色。
        builder.Services.AddKunDataMigrations(options => options.ResolveConnection = (_, type) =>
            type == typeof(CapabilitiesDbContext) || type == typeof(Kun.Lifecycle.LifecycleDbContext) ? migrations : null);
        builder.Services.AddKunData<RegistryDbContext>((_, options) => options.UseNpgsql(connection).UseKunSchema(RegistryDbContext.Schema));
        builder.Services.AddSingleton<ISurfaceReader, SurfaceValidator>();
        builder.Services.AddSingleton<IToolContractHasher, ToolContractHasher>();
        // 登记期契约检查：组件 ProvideCapability 时生成目录条目并预编译输入校验器，不合格的契约在登记阶段拒绝。
        builder.Services.AddKunCapabilities();
        builder.Services.AddSingleton<IOpenApiCompatibilityProbe>(_ => new OasDiffOpenApiProbe(Environment.GetEnvironmentVariable("QIAN_OASDIFF_PATH")
            ?? throw new InvalidOperationException("契约检查器必须预装。")));
    }
    private protected static IPluginContext CapabilitySource(HttpContext http)
    {
        var services = http.RequestServices;
        var tenant = Assert.IsType<Guid>(services.GetRequiredService<ITenantContext>().TenantId).ToString("D");
        return services.GetRequiredService<CrmCommandRuntime>().Loader.GetContext("capabilities", ScopeKey.Global).Scoped(new ScopeKey("tenant", tenant));
    }
    private protected static void MapCapabilities(WebApplication app)
    {
        app.Use(async (http, next) =>
        {
            try { await next(http); }
            catch (Exception error)
            {
                app.Services.GetRequiredService<FailureEvidence>().Failures.Enqueue(error.GetType().Name + "\n" + error.Data["contractDiagnostics"] + "\n" + error.Data["contractErrors"] + "\n" + error.StackTrace);
                throw;
            }
        });
        app.MapKunCapabilities(CapabilitySource);
        // 仅测试宿主的入口胶水；目录、提示与执行全部调用同一个生产 Provider。
        app.MapGet("/api/acceptance/prompt", async (HttpContext http) =>
        {
            var caller = CapabilitySource(http);
            return Results.Text(await caller.Capabilities().ComposePromptAsync(caller,
                http.RequestServices.GetRequiredService<Kun.Identity.Abstractions.ICurrentUser>(), http.RequestAborted));
        }).RequireAuthorization();
    }
    // probes 随 crm 条目一起登记（同一组件、同一安装条目）；capabilitiesConfig 是 qian.capabilities 条目的组件配置，缺省为 {}。
    private protected static async Task AttachCapabilities(WebApplication app, IReadOnlyList<IExecutableCapability> probes, object? capabilitiesConfig = null)
    {
        var loader = app.Services.GetRequiredService<CrmCommandRuntime>().Loader;
        var directory = Path.Combine(Path.GetTempPath(), "qian-capabilities-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        app.Lifetime.ApplicationStopped.Register(() => Directory.Delete(directory, true));
        var validator = new SurfaceValidator(); var installed = new List<RegistryComponentBinding>();
        var options = new ProfileLoadOptions { WorkingDirectory = directory, Profile = "platform", IncludeHomePatch = false };
        var definitions = new Dictionary<string, PluginDefinition>(StringComparer.Ordinal);
        PluginDefinition? scopedCrm = null;
        Add("data", "qian.data", new DataPlugin(), [DataDefinition.Key]);
        Add("tenancy", "qian.tenancy", new TenancyPlugin(), [TenancyDefinition.Key, CommandPolicies.TenancyKey]);
        Add("authz", "qian.authz", new RbacCommandPolicyPlugin(), [CommandPolicies.AuthorizationKey]);
        Add("audit", "qian.audit", new AuditPlugin(), [AuditDefinition.Key, CommandPolicies.AuditKey]);
        Add("crm", "qian.sample.crm", new CrmPlugin(), [CrmDefinition.Key]);
        // 目录能力验收同时挂 Identity 时，把真实入口、实际配置与已生成表面纳入 Registry；无 Identity 的既有场景完全不变。
        var identity = loader.DumpConfig().SingleOrDefault(entry => entry.Plugin == "qian.identity.server");
        if (identity is not null)
        {
            var component = new Kun.Identity.Server.IdentityServerComponent();
            var metadata = ((IComponentCodeMetadataFactory)Activator.CreateInstance(typeof(Kun.Identity.Server.IdentityServerComponent).Assembly
                .GetCustomAttributes(typeof(KunCodeMetadataAttribute), false).Cast<KunCodeMetadataAttribute>().Single().FactoryType)!).Create();
            Add(identity.Id, identity.Plugin, component, metadata.Provides.Select(name => new ServiceKey(name)).ToArray(), identity.Config);
            var artifact = Path.Combine(RepositoryRoot(), "plugins/qian.identity.server");
            foreach (var file in Directory.EnumerateFiles(artifact, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(artifact, file).Replace(Path.DirectorySeparatorChar, '/');
                if (relative != ".qian-plugin/plugin.json") Write("plugins/" + identity.Id + "/" + relative, File.ReadAllText(file));
            }
            // 与本宿主的其它 Provider 一样使用独立测试清单，真实代码字段和表面保持原样。
            // 产品清单已按 R150 ① 去掉 x-skeleton（平台宿主预装为启动证据）；此运行态验收仍不声称正式 qian add/安装验收完成。
            var testManifestPath = "plugins/" + identity.Id + "/.qian-plugin/plugin.json";
            var testManifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(directory, testManifestPath)))!;
            testManifest["runtime"] = new System.Text.Json.Nodes.JsonObject { ["form"] = "module", ["entry"] = metadata.RuntimeEntry, ["configSchema"] = "./schemas/config.schema.json" };
            Write(testManifestPath, testManifest.ToJsonString());
        }
        var callable = loader.GetContext("data", ScopeKey.Global).List(CapabilityBindingRegistration.Key)
            .Where(item => item.Value is IExecutableCapability binding && binding.Contract.Id == item.Name).Select(item => item.Name).ToArray();
        var registry = new RegistryPlugin(new RegistryRuntimeOptions
        {
            InstalledComponents = installed,
            Runtime = loader,
            Profiles = new ProfileLoader(validator),
            Profile = options,
            Surfaces = validator,
            Resolve = entry => (entry.Plugin == "qian.sample.crm@1.0.1" ? scopedCrm! : definitions[entry.Id]) with
            {
                Entry = new PluginEntry(entry.Id, entry.Plugin.Split('@')[0], entry.Plugin.Split('@')[1],
                entry.Scope == "global" ? ScopeKey.Global : new ScopeKey(entry.Scope.Split(':', 2)[0], entry.Scope.Split(':', 2)[1]), entry.Layer, entry.Config)
            }
        });
        Add("registry", "qian.registry", registry, [RegistryDefinition.Key]);
        Add("capabilities", "qian.capabilities", new CapabilitiesPlugin(), [CapabilitiesDefinition.Key, CapabilitiesDefinition.ContractsKey, CapabilitiesDefinition.NavigationKey], capabilitiesConfig);
        // 组件配置按仓库交付的 config.schema.json 校验（profile 装载要求有配置的组件提供它）。
        Write("plugins/capabilities/schemas/config.schema.json", File.ReadAllText(Path.Combine(RepositoryRoot(), "plugins/qian.capabilities/schemas/config.schema.json")));
        Write("profiles/platform/qian.profile.yml", """{"name":"platform","bundles":[],"patch":"./qian.patch.yml","hmr":{"surfaces":true,"code":false},"build":{"aot":false},"hooks":{"allowCommand":false}}""");
        Write("profiles/platform/qian.patch.yml", JsonSerializer.Serialize(definitions.Values.Select(item => new { id = item.Entry.Id, plugin = item.Entry.Plugin + "@" + item.Entry.Version, config = item.Entry.Config })));
        var fullContract = CapabilityContractCompiler.CreateOpenApi(
            [CreateCustomerCommand.KunCapability, ListCustomersQuery.KunCapability, GetCustomerQuery.KunCapability], validator, new ToolContractHasher());
        Write("plugins/crm/metadata/contracts.json", JsonSerializer.Serialize(new[]
            { new { id = "qian.sample.crm.api/v1", kind = "openapi", path = "./contracts/http-v1.openapi.json" },
              new { id = "qian.sample.crm.http/v1", kind = "openapi", path = "./contracts/rest-v1.openapi.json" } }));
        Write("plugins/crm/contracts/http-v1.openapi.json", fullContract.GetRawText());
        var nativeContract = await app.Services.GetRequiredService<IHttpContractSource>().CompileDocumentAsync("qian.sample.crm", Ct);
        Write("plugins/crm/contracts/rest-v1.openapi.json", nativeContract.GetRawText());
        Write("plugins/crm/ui/manifest.json", """{"$schema":"https://qian.dev/schemas/ui/v2","federation":{"manifest":"/remotes/qian.sample.crm/mf-manifest.json","exposes":["CustomersPage","CreateCustomerPage"]},"engines":{"qian":"^0.2.0"},"pages":[{"route":"/customers","expose":"CustomersPage","permission":"qian.sample.crm:customer:read","nav":{"title":"客户","icon":"users","order":10}},{"route":"/customers/new","expose":"CreateCustomerPage","permission":"qian.sample.crm:customer:write","nav":{"title":"新建客户","order":20}}]}""");
        foreach (var definition in definitions.Values.ToArray())
        {
            var validation = validator.ValidateComponent(Path.Combine(directory, "plugins", definition.Entry.Id),
                new SurfaceValidationOptions { Profile = "platform", ExecutionPlane = "server", CatalogComplete = true, Capabilities = callable });
            Assert.True(validation.IsValid, definition.Entry.Id + ": " + JsonSerializer.Serialize(validation.Diagnostics));
            var binding = BindArtifact(definition, Path.Combine(directory, "plugins", definition.Entry.Id));
            installed.Add(binding);
            if (definition.Entry.Id == "crm")
            {
                var plugin = probes.Count == 0 ? definition.Plugin : new ProbePlugin(definition.Plugin, probes);
                definitions["crm"] = definition with { Plugin = new NavigationManifestPlugin(plugin, binding.Metadata, validator) };
                installed.Add(BindArtifact(definition with { Entry = definition.Entry with { Version = "0.9.0" } }, Path.Combine(directory, "plugins", "crm")));
                installed.Add(BindArtifact(definition with { Entry = definition.Entry with { Version = "1.1.0" } }, Path.Combine(directory, "plugins", "crm"), incompatible: true));
            }
        }
        foreach (var file in Directory.EnumerateFiles(Path.Combine(directory, "plugins/crm"), "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(directory, "plugins/crm-scope", Path.GetRelativePath(Path.Combine(directory, "plugins/crm"), file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.Copy(file, target);
        }
        var scopedManifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "plugins/crm-scope/.qian-plugin/plugin.json")))!;
        scopedManifest["version"] = "1.0.1"; Write("plugins/crm-scope/.qian-plugin/plugin.json", scopedManifest.ToJsonString());
        var scopedUi = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "plugins/crm-scope/ui/manifest.json")))!;
        scopedUi["pages"]![0]!["nav"]!["title"] = "租户专属客户"; Write("plugins/crm-scope/ui/manifest.json", scopedUi.ToJsonString());
        var scopedDefinition = definitions["crm"] with { Entry = definitions["crm"].Entry with { Version = "1.0.1" }, Plugin = new CrmPlugin() };
        var scopedBinding = BindArtifact(scopedDefinition, Path.Combine(directory, "plugins/crm-scope")); installed.Add(scopedBinding);
        scopedCrm = scopedDefinition with { Plugin = new NavigationManifestPlugin(scopedDefinition.Plugin, scopedBinding.Metadata, validator) };
        await loader.MountAsync([definitions["registry"], definitions["capabilities"]], Ct);
        await loader.UnmountAsync("crm", ScopeKey.Global, Ct);
        await loader.MountAsync([definitions["crm"]], Ct);
        Assert.Equal(PluginState.Ready, loader.GetState("registry", ScopeKey.Global));
        Assert.Equal(PluginState.Ready, loader.GetState("capabilities", ScopeKey.Global));
        await loader.GetContext("registry", ScopeKey.Global).Registry().StartAsync(Ct);
        return;

        RegistryComponentBinding BindArtifact(PluginDefinition definition, string source, bool incompatible = false)
        {
            var files = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToDictionary(
                file => Path.GetRelativePath(source, file).Replace(Path.DirectorySeparatorChar, '/'),
                file => new ReadOnlyMemory<byte>(File.ReadAllBytes(file)), StringComparer.Ordinal);
            var manifest = System.Text.Json.Nodes.JsonNode.Parse(files[".qian-plugin/plugin.json"].Span)!;
            manifest["version"] = definition.Entry.Version;
            files[".qian-plugin/plugin.json"] = Encoding.UTF8.GetBytes(manifest.ToJsonString());
            if (incompatible)
            {
                foreach (var name in new[] { "contracts/http-v1.openapi.json", "contracts/rest-v1.openapi.json" })
                {
                    var document = System.Text.Json.Nodes.JsonNode.Parse(files[name].Span)!;
                    document["paths"] = new System.Text.Json.Nodes.JsonObject(); files[name] = Encoding.UTF8.GetBytes(document.ToJsonString());
                }
            }
            var inventory = string.Concat(files.OrderBy(file => file.Key, StringComparer.Ordinal).Select(file => file.Key + "\t" + file.Value.Length.ToString(CultureInfo.InvariantCulture) + "\t" + Convert.ToHexStringLower(SHA256.HashData(file.Value.Span)) + "\n"));
            var digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(inventory)));
            return RegistryComponentBinding.FromArtifact(definition, files, digest, validator,
                new SurfaceValidationOptions { Profile = "platform", ExecutionPlane = "server", CatalogComplete = true, Capabilities = callable });
        }

        void Add(string id, string component, IKunPlugin plugin, ServiceKey[] provides, object? config = null)
        {
            var definition = new PluginDefinition(new PluginEntry(id, component, "1.0.0", ScopeKey.Global, 0, JsonSerializer.SerializeToElement(config ?? new { })), plugin, provides);
            definitions.Add(id, definition);
            Write($"plugins/{id}/.qian-plugin/plugin.json", JsonSerializer.Serialize(new
            {
                id = component,
                version = "1.0.0",
                description = "能力目录集成验收使用实际 Provider 的平台组合。",
                author = new { name = "Qian" },
                license = "Apache-2.0",
                @interface = new { displayName = id, category = "testing" },
                inject = plugin.Inject.Select(key => key.Name),
                provides = provides.Select(key => key.Name),
                policy = new { tier = "official", sandbox = "none", authentication = "ON_INSTALL", required = false },
                scopes = CatalogScopes
            }));
        }
        void Write(string path, string content)
        {
            var file = Path.Combine(directory, path); Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, content);
        }
    }
    private protected static string RepositoryRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Kun.slnx"))) root = root.Parent;
        return root?.FullName ?? throw new InvalidOperationException("找不到契约根目录。");
    }
}
