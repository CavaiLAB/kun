using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kun.Plugin.Sdk;

namespace Kun.Registry;

/// <summary>随部署冻结的功能项上限和操作绑定。只在启动时解析一次，不能接受请求和运行期重载。</summary>
public sealed class FeatureDelivery : IFeatureDelivery
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 16,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private sealed record Document(string Deployment, Component[] Components);
    private sealed record Component(string PluginId, string Version, string Provider, string ProviderVersion, bool Preinstalled,
        Dictionary<string, Declaration> Features, string[] Allowed, Dictionary<string, Operation> Operations);
    private sealed record Declaration(string Meaning, bool Required, bool Default, string[] ConfigurableBy, string[] Capabilities);
    private sealed record Operation(string FeatureId, string? Permission = null, bool Anonymous = false, string? Service = null);
    internal sealed record Action(FeatureRule Rule, string? Permission, bool Anonymous, string? Service)
    {
        internal FeatureBinding Binding => new(Rule.PluginId, Rule.Version, Rule.FeatureId);
    }

    private readonly FrozenDictionary<(string, string), IReadOnlyList<FeatureRule>> _rules;
    private readonly FrozenDictionary<(string, string), Action> _actions;
    private readonly FrozenDictionary<string, Action> _ordinary;
    private readonly FrozenSet<string> _bound;

    private FeatureDelivery(Document document, IReadOnlyCollection<(string PluginId, string Version)> providers)
    {
        Deployment = document.Deployment;
        var rules = new Dictionary<(string, string), IReadOnlyList<FeatureRule>>();
        var meanings = new Dictionary<(string, string), string>();
        var actions = new Dictionary<(string, string), Action>();
        var ordinary = new Dictionary<string, Action>(StringComparer.Ordinal);
        var owners = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        foreach (var item in document.Components)
        {
            if (item is null || !Id(item.PluginId) || !Version(item.Version) || !Id(item.Provider) || !Version(item.ProviderVersion) ||
                !providers.Contains((item.Provider, item.ProviderVersion)) ||
                item.Preinstalled && (item.PluginId != item.Provider || item.Version != item.ProviderVersion) ||
                item.Allowed.Distinct(StringComparer.Ordinal).Count() != item.Allowed.Length ||
                item.Allowed.Any(id => !Id(id) || !item.Features.ContainsKey(id))) throw Invalid();
            var component = new Dictionary<string, FeatureRule>(StringComparer.Ordinal);
            foreach (var (id, definition) in item.Features)
            {
                if (!Id(id) || definition is null || !Id(definition.Meaning) ||
                    meanings.TryGetValue((item.PluginId, id), out var prior) && prior != definition.Meaning) throw Invalid();
                meanings[(item.PluginId, id)] = definition.Meaning;
                var layers = definition.ConfigurableBy;
                var delivered = item.Allowed.Contains(id, StringComparer.Ordinal);
                if (layers.Any(layer => layer is not ("platform" or "tenant")) || layers.Distinct(StringComparer.Ordinal).Count() != layers.Length ||
                    definition.Required && (!definition.Default || layers.Length != 0 || !delivered)) throw Invalid();
                var rule = new FeatureRule(item.PluginId, item.Version, id, definition.Meaning, definition.Required,
                    definition.Default, layers.Contains("platform"), layers.Contains("tenant"), delivered,
                    item.Preinstalled, item.Provider, item.ProviderVersion);
                component.Add(id, rule);
                foreach (var capability in definition.Capabilities)
                {
                    if (!OperationId(capability)) throw Invalid();
                    Bind("capability:" + capability, new Action(rule, null, false, null));
                }
            }
            foreach (var (name, op) in item.Operations)
            {
                if (op is null || !OperationId(name) || name.StartsWith("capability:", StringComparison.Ordinal) ||
                    !component.TryGetValue(op.FeatureId, out var rule) ||
                    op.Anonymous && (rule.Tenant || !rule.Preinstalled || op.Permission is not null || op.Service is not null) ||
                    op.Permission is not null && !OperationId(op.Permission) ||
                    op.Service is not null && (!Id(op.Service) || op.Permission is null)) throw Invalid();
                var action = new Action(rule, op.Permission, op.Anonymous, op.Service);
                Bind(name, action);
                if (!ordinary.TryAdd(name, action)) throw Invalid();
            }
            if (!rules.TryAdd((item.PluginId, item.Version), Array.AsReadOnly(component.Values.ToArray()))) throw Invalid();
        }

        _rules = rules.ToFrozenDictionary();
        _actions = actions.ToFrozenDictionary();
        _ordinary = ordinary.ToFrozenDictionary(StringComparer.Ordinal);
        _bound = owners.Keys.ToFrozenSet(StringComparer.Ordinal);
        void Bind(string name, Action action)
        {
            var owner = (action.Rule.PluginId, action.Rule.FeatureId);
            if (owners.TryGetValue(name, out var other) && other != owner || !actions.TryAdd((name, action.Rule.Version), action))
                throw Invalid();
            owners[name] = owner;
        }
    }

    /// <inheritdoc />
    public string Deployment { get; }

    /// <summary>核对期望部署、宿主实际装载目录和不可变声明。产品上限仅能收窄可选项。</summary>
    public static FeatureDelivery Parse(string expectedDeployment, ReadOnlyMemory<byte> document,
        IReadOnlyCollection<(string PluginId, string Version)> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        if (!Id(expectedDeployment) || document.Length is 0 or > 4194304) throw Invalid();
        try
        {
            var input = JsonSerializer.Deserialize<Document>(document.Span, Json);
            if (input is null || input.Deployment != expectedDeployment || input.Components.Length == 0) throw Invalid();
            return new FeatureDelivery(input, providers);
        }
        catch (JsonException) { throw Invalid(); }
    }

    /// <inheritdoc />
    public bool Contains(string pluginId, string? version = null) => version is null
        ? _rules.Keys.Any(key => key.Item1 == pluginId) : _rules.ContainsKey((pluginId, version));

    /// <inheritdoc />
    public IReadOnlyList<FeatureRule> Rules(string pluginId, string version) =>
        _rules.TryGetValue((pluginId, version), out var rules) ? rules : Array.Empty<FeatureRule>();

    /// <summary>仅给交付时指定的服务开放复核，不接受业务端提供的权限码。</summary>
    public string? RemotePermission(string service, string operation, FeatureBinding binding) =>
        Find(operation, binding) is { Service: not null } action && action.Service == service ? action.Permission : null;

    internal FeatureRule? Rule(FeatureKey key) => Rules(key.PluginId, key.Version).SingleOrDefault(item => item.FeatureId == key.FeatureId);
    internal bool Bound(string operation) => _bound.Contains(operation);
    internal Action? Find(string operation, FeatureBinding binding) =>
        _actions.TryGetValue((operation, binding.Version), out var action) && action.Binding == binding ? action : null;
    internal Action? Ordinary(string operation) => _ordinary.GetValueOrDefault(operation);
    private static bool Id(string? value) => value is { Length: > 0 and <= 128 } && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
    private static bool Version(string? value) => value is { Length: > 0 and <= 200 } && char.IsAsciiDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+');
    private static bool OperationId(string? value) => value is { Length: > 0 and <= 256 } && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '/' or '_');
    private static InvalidOperationException Invalid() => new("功能项交付清单与当前部署、组件修订或操作绑定不一致。");
}
