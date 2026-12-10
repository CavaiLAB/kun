using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Kun.Identity.Server;

internal sealed record DynamicAppStoredProps(
    string AppKind,
    string AudienceMode,
    IReadOnlyList<string> AllowedMethods,
    string? SecretHint = null);

internal sealed record DynamicAppMetadata(
    string ClientId,
    string DisplayName,
    string AppKind,
    string AudienceMode,
    IReadOnlyList<string> AllowedMethods,
    IReadOnlyList<string> RedirectUris,
    IReadOnlyList<string> PostLogoutRedirectUris,
    IReadOnlyList<string> AllowedOrigins,
    IReadOnlyList<string> Scopes,
    string Resource,
    string? SecretHint,
    bool Enabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>
/// 合并宿主静态登记客户端（<see cref="IdentityServerOptions.Clients"/>）与后台动态创建的 OIDC 接入应用。
/// 协议热路径保持同步 O(1) 查找，后台增删改应用时在同一事务完成后原子刷新内存快照。
/// </summary>
internal sealed class IdentityClientCatalog
{
    internal const string DynamicPluginId = "jx.dynamic_app";
    internal const string PropertyKey = "jx.app";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IdentityServerOptions _options;
    private readonly Dictionary<string, IdentityClientRegistration> _builtIn;
    private readonly ConcurrentDictionary<string, (IdentityClientRegistration Registration, DynamicAppMetadata Metadata)> _dynamic = new(StringComparer.Ordinal);

    internal IdentityClientCatalog(IdentityServerOptions options)
    {
        _options = options;
        _builtIn = options.Clients.ToDictionary(c => c.Application.ClientId!, StringComparer.Ordinal);
    }

    internal IReadOnlyList<IdentityClientRegistration> BuiltIn => _options.Clients;

    internal IEnumerable<IdentityClientRegistration> All =>
        _options.Clients.Concat(_dynamic.Values.Where(v => v.Metadata.Enabled).Select(v => v.Registration));

    internal bool IsBuiltIn(string? clientId) =>
        !string.IsNullOrWhiteSpace(clientId) && _builtIn.ContainsKey(clientId);

    internal IdentityClientRegistration? Find(string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return null;
        if (_builtIn.TryGetValue(clientId, out var builtIn)) return builtIn;
        return _dynamic.TryGetValue(clientId, out var entry) && entry.Metadata.Enabled ? entry.Registration : null;
    }

    internal DynamicAppMetadata? FindDynamicMeta(string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return null;
        return _dynamic.TryGetValue(clientId, out var entry) && entry.Metadata.Enabled ? entry.Metadata : null;
    }

    internal IReadOnlyList<DynamicAppMetadata> ListDynamic() =>
        [.. _dynamic.Values.Select(v => v.Metadata).OrderByDescending(m => m.CreatedAt).ThenBy(m => m.ClientId, StringComparer.Ordinal)];

    internal void UpsertDynamic(IdentityClientRegistration registration, DynamicAppMetadata metadata) =>
        _dynamic[metadata.ClientId] = (registration, metadata);

    internal void RemoveDynamic(string clientId) =>
        _dynamic.TryRemove(clientId, out _);

    internal bool IsAllowedCorsOrigin(PathString path, string? rawOrigin, out string normalizedOrigin)
    {
        normalizedOrigin = "";
        if (string.IsNullOrWhiteSpace(rawOrigin) ||
            !Uri.TryCreate(rawOrigin.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length > 0 ||
            uri.Query.Length > 0 ||
            uri.Fragment.Length > 0 ||
            uri.AbsolutePath != "/")
        {
            return false;
        }

        var authority = uri.GetLeftPart(UriPartial.Authority);
        if (!string.Equals(rawOrigin.Trim().TrimEnd('/'), authority, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        normalizedOrigin = authority;
        if (path.StartsWithSegments("/.well-known"))
        {
            return true;
        }

        if (path.StartsWithSegments("/connect/token") ||
            path.StartsWithSegments("/connect/userinfo") ||
            path.StartsWithSegments("/connect/revocation") ||
            path.StartsWithSegments("/api/identity/apps"))
        {
            foreach (var (_, metadata) in _dynamic.Values)
            {
                if (!metadata.Enabled || metadata.AppKind != "spa") continue;
                if (metadata.AllowedOrigins.Any(o => string.Equals(o, authority, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal async Task LoadFromDatabaseAsync(IdentityDbContext database, IOpenIddictApplicationManager applications, CancellationToken ct)
    {
        var rows = await database.Clients.AsNoTracking()
            .Where(c => c.PluginId == DynamicPluginId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var loaded = new List<(IdentityClientRegistration Registration, DynamicAppMetadata Metadata)>();
        foreach (var row in rows)
        {
            if (IsBuiltIn(row.ClientId)) continue;
            var app = await applications.FindByClientIdAsync(row.ClientId, ct).ConfigureAwait(false);
            if (app is null) continue;
            var descriptor = new OpenIddictApplicationDescriptor();
            await applications.PopulateAsync(descriptor, app, ct).ConfigureAwait(false);
            var built = BuildEntryFromStored(row, descriptor);
            loaded.Add(built);
        }

        _dynamic.Clear();
        foreach (var item in loaded)
        {
            _dynamic[item.Metadata.ClientId] = item;
        }
    }

    internal static (IdentityClientRegistration Registration, DynamicAppMetadata Metadata) BuildEntryFromStored(
        ClientRow row,
        OpenIddictApplicationDescriptor descriptor)
    {
        DynamicAppStoredProps? props = null;
        if (descriptor.Properties.TryGetValue(PropertyKey, out var propElement) && propElement.ValueKind == JsonValueKind.Object)
        {
            props = propElement.Deserialize<DynamicAppStoredProps>(JsonOptions);
        }

        var appKind = props?.AppKind is "web" or "spa" or "native"
            ? props.AppKind
            : descriptor.ClientType == ClientTypes.Confidential
                ? "web"
                : descriptor.ApplicationType == ApplicationTypes.Native
                    ? "native"
                    : "spa";
        var audienceMode = props?.AudienceMode is "consumer" or "b2b" ? props.AudienceMode : "b2b";
        var allowedMethods = NormalizeAllowedMethods(props?.AllowedMethods);
        var resources = DeserializeStrings(row.Resources);
        var resource = resources.Length > 0 ? resources[0] : DefaultResourceFor(row.ClientId);
        if (resources.Length == 0)
        {
            resources = [resource];
        }

        var redirectUris = descriptor.RedirectUris.Select(u => u.OriginalString).ToArray();
        var postLogoutUris = descriptor.PostLogoutRedirectUris.Select(u => u.OriginalString).ToArray();
        var allowedOrigins = ExtractOrigins(descriptor.RedirectUris);
        var scopes = descriptor.Permissions
            .Where(p => p.StartsWith(Permissions.Prefixes.Scope, StringComparison.Ordinal))
            .Select(p => p[Permissions.Prefixes.Scope.Length..])
            .Order(StringComparer.Ordinal)
            .ToArray();

        var registration = new IdentityClientRegistration
        {
            Application = descriptor,
            Resources = resources,
            DeviceType = string.IsNullOrWhiteSpace(row.DeviceType) ? (appKind == "native" ? "desktop" : "pc") : row.DeviceType
        };

        var metadata = new DynamicAppMetadata(
            row.ClientId,
            string.IsNullOrWhiteSpace(descriptor.DisplayName) ? row.ClientId : descriptor.DisplayName,
            appKind,
            audienceMode,
            allowedMethods,
            redirectUris,
            postLogoutUris,
            allowedOrigins,
            scopes,
            resource,
            props?.SecretHint,
            row.Status == "active",
            row.CreatedAt,
            row.UpdatedAt);

        return (registration, metadata);
    }

    internal static string DefaultResourceFor(string clientId) => "urn:jx:app:" + clientId;

    internal static string[] ExtractOrigins(IEnumerable<Uri> uris) =>
        [.. uris
            .Where(u => u.IsAbsoluteUri && u.Scheme is "http" or "https")
            .Select(u => u.GetLeftPart(UriPartial.Authority))
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    internal static string[] NormalizeAllowedMethods(IReadOnlyList<string>? methods)
    {
        if (methods is null || methods.Count == 0) return [.. LoginMethodIds.All];
        var valid = methods
            .Where(m => !string.IsNullOrWhiteSpace(m) && LoginMethodIds.All.Contains(m))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return valid.Length > 0 ? valid : [.. LoginMethodIds.All];
    }

    internal static JsonElement SerializeProps(DynamicAppStoredProps props) =>
        JsonSerializer.SerializeToElement(props, JsonOptions);

    private static string[] DeserializeStrings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<string[]>(json, JsonOptions) ?? []; }
        catch (JsonException) { return []; }
    }
}
