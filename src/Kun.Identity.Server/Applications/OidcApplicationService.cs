using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kun.Core.MultiTenancy;
using Kun.Errors;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Kun.Identity.Server;

internal sealed record CreateOidcApplicationInput(
    string? Name,
    string? AppKind,
    string? AudienceMode = "b2b",
    string? ClientId = null,
    IReadOnlyList<string>? RedirectUris = null,
    IReadOnlyList<string>? PostLogoutRedirectUris = null,
    IReadOnlyList<string>? AllowedMethods = null);

internal sealed record UpdateOidcApplicationInput(
    string? Name = null,
    string? AudienceMode = null,
    IReadOnlyList<string>? RedirectUris = null,
    IReadOnlyList<string>? PostLogoutRedirectUris = null,
    IReadOnlyList<string>? AllowedMethods = null,
    bool? Enabled = null);

internal sealed record OidcEndpointsView(
    string Discovery,
    string Jwks,
    string Authorize,
    string Token,
    string Userinfo,
    string Revocation,
    string EndSession);

internal sealed record BuiltInClientView(
    string ClientId,
    string DisplayName,
    string ClientType,
    string DeviceType,
    IReadOnlyList<string> RedirectUris);

internal sealed record OidcApplicationsOverview(
    string Issuer,
    OidcEndpointsView Endpoints,
    IReadOnlyList<BuiltInClientView> BuiltIn,
    IReadOnlyList<DynamicAppMetadata> Applications);

internal sealed record OidcApplicationSecretResult(
    DynamicAppMetadata Application,
    string? ClientSecret);

/// <summary>
/// 平台管理端的 OIDC 接入应用管理（<c>/api/integrations/applications</c>）：
/// 支持创建 Web 服务端机密应用、前端单页公开应用（SPA + PKCE）与桌面/命令行回环应用，持久化到 OpenIddict 与 <c>clients</c> 表并实时生效。
/// </summary>
internal sealed partial class OidcApplicationService(
    IServiceScopeFactory scopes,
    IdentityServerOptions options,
    IdentityClientCatalog catalog)
{
    private const int MaxDynamicApps = 128;
    private const int MaxRedirectUris = 10;

    [GeneratedRegex(@"\A[a-z][a-z0-9_-]{2,47}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CustomClientIdPattern();

    internal OidcApplicationsOverview List()
    {
        var baseUri = options.Issuer.AbsoluteUri.TrimEnd('/');
        var endpoints = new OidcEndpointsView(
            baseUri + "/.well-known/openid-configuration",
            baseUri + "/.well-known/jwks",
            baseUri + "/connect/authorize",
            baseUri + "/connect/token",
            baseUri + "/connect/userinfo",
            baseUri + "/connect/revocation",
            baseUri + "/connect/logout");

        var builtIn = catalog.BuiltIn.Select(c => new BuiltInClientView(
            c.Application.ClientId!,
            string.IsNullOrWhiteSpace(c.Application.DisplayName) ? c.Application.ClientId! : c.Application.DisplayName,
            c.Application.ClientType ?? ClientTypes.Confidential,
            c.DeviceType,
            [.. c.Application.RedirectUris.Select(u => u.OriginalString)])).ToArray();

        return new OidcApplicationsOverview(options.Issuer.AbsoluteUri, endpoints, builtIn, catalog.ListDynamic());
    }

    internal async Task<OidcApplicationSecretResult> CreateAsync(CreateOidcApplicationInput input, CancellationToken ct)
    {
        if (input is null) throw Invalid("name");
        var name = ValidateName(input.Name);
        var appKind = ValidateAppKind(input.AppKind);
        var audienceMode = ValidateAudienceMode(input.AudienceMode);
        var redirectUris = ValidateRedirectUris(input.RedirectUris, appKind, required: true, "redirectUris");
        var postLogoutUris = appKind == "native"
            ? []
            : ValidateRedirectUris(input.PostLogoutRedirectUris, appKind, required: false, "postLogoutRedirectUris");
        var allowedMethods = ValidateAllowedMethods(input.AllowedMethods);

        string clientId;
        if (!string.IsNullOrWhiteSpace(input.ClientId))
        {
            clientId = input.ClientId.Trim().ToLowerInvariant();
            if (!CustomClientIdPattern().IsMatch(clientId) ||
                clientId.StartsWith("kun-", StringComparison.Ordinal) ||
                clientId.StartsWith("kun-", StringComparison.Ordinal))
            {
                throw Invalid("clientId");
            }
        }
        else
        {
            clientId = "app_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        }

        if (catalog.IsBuiltIn(clientId))
        {
            throw Conflict("clientId");
        }

        var plainSecret = appKind == "web" ? GenerateSecret() : null;
        var secretHint = plainSecret is null ? null : BuildSecretHint(plainSecret);
        var resource = IdentityClientCatalog.DefaultResourceFor(clientId);

        await using var scope = scopes.CreateAsyncScope();
        using var neutral = scope.ServiceProvider.GetRequiredService<ITenantContext>().BeginScope(null);
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var applications = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended('kun.identity:clients', 0))", ct).ConfigureAwait(false);

        var count = await db.Clients.CountAsync(c => c.PluginId == IdentityClientCatalog.DynamicPluginId, ct).ConfigureAwait(false);
        if (count >= MaxDynamicApps) throw Invalid("limit");

        if (await db.Clients.AnyAsync(c => c.ClientId == clientId, ct).ConfigureAwait(false) ||
            await applications.FindByClientIdAsync(clientId, ct).ConfigureAwait(false) is not null)
        {
            throw Conflict("clientId");
        }

        var descriptor = BuildDescriptor(clientId, name, appKind, audienceMode, redirectUris, postLogoutUris, allowedMethods, resource, plainSecret, secretHint);
        await applications.CreateAsync(descriptor, ct).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        var row = BuildClientRow(clientId, appKind, descriptor, resource, enabled: true, now, now);
        db.Clients.Add(row);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);

        var entry = IdentityClientCatalog.BuildEntryFromStored(row, descriptor);
        catalog.UpsertDynamic(entry.Registration, entry.Metadata);
        return new OidcApplicationSecretResult(entry.Metadata, plainSecret);
    }

    internal async Task<DynamicAppMetadata> UpdateAsync(string clientId, UpdateOidcApplicationInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(clientId) || catalog.IsBuiltIn(clientId))
            throw new ErrorException(new Error(PlatformErrors.NotFound));
        if (input is null) throw Invalid("name");

        await using var scope = scopes.CreateAsyncScope();
        using var neutral = scope.ServiceProvider.GetRequiredService<ITenantContext>().BeginScope(null);
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var applications = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended('kun.identity:clients', 0))", ct).ConfigureAwait(false);

        var row = await db.Clients.SingleOrDefaultAsync(c => c.ClientId == clientId && c.PluginId == IdentityClientCatalog.DynamicPluginId, ct).ConfigureAwait(false);
        var existingApp = row is null ? null : await applications.FindByClientIdAsync(clientId, ct).ConfigureAwait(false);
        if (row is null || existingApp is null)
            throw new ErrorException(new Error(PlatformErrors.NotFound));

        var currentDescriptor = new OpenIddictApplicationDescriptor();
        await applications.PopulateAsync(currentDescriptor, existingApp, ct).ConfigureAwait(false);
        var (_, currentMeta) = IdentityClientCatalog.BuildEntryFromStored(row, currentDescriptor);

        var name = input.Name is null ? currentMeta.DisplayName : ValidateName(input.Name);
        var audienceMode = input.AudienceMode is null ? currentMeta.AudienceMode : ValidateAudienceMode(input.AudienceMode);
        var redirectUris = input.RedirectUris is null
            ? [.. currentMeta.RedirectUris.Select(u => new Uri(u, UriKind.Absolute))]
            : ValidateRedirectUris(input.RedirectUris, currentMeta.AppKind, required: true, "redirectUris");
        var postLogoutUris = currentMeta.AppKind == "native"
            ? []
            : input.PostLogoutRedirectUris is null
                ? [.. currentMeta.PostLogoutRedirectUris.Select(u => new Uri(u, UriKind.Absolute))]
                : ValidateRedirectUris(input.PostLogoutRedirectUris, currentMeta.AppKind, required: false, "postLogoutRedirectUris");
        var allowedMethods = input.AllowedMethods is null
            ? [.. currentMeta.AllowedMethods]
            : ValidateAllowedMethods(input.AllowedMethods);
        var enabled = input.Enabled ?? currentMeta.Enabled;

        // 保留已哈希的 ClientSecret，仅更新展示名、回调与扩展属性。
        currentDescriptor.DisplayName = name;
        currentDescriptor.RedirectUris.Clear();
        foreach (var uri in redirectUris) currentDescriptor.RedirectUris.Add(uri);
        currentDescriptor.PostLogoutRedirectUris.Clear();
        foreach (var uri in postLogoutUris) currentDescriptor.PostLogoutRedirectUris.Add(uri);
        currentDescriptor.Properties[IdentityClientCatalog.PropertyKey] = IdentityClientCatalog.SerializeProps(
            new DynamicAppStoredProps(currentMeta.AppKind, audienceMode, allowedMethods, currentMeta.SecretHint));

        await applications.UpdateAsync(existingApp, currentDescriptor, ct).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        row.Status = enabled ? "active" : "disabled";
        row.UpdatedAt = now;
        row.RedirectUris = JsonSerializer.Serialize(redirectUris.Select(u => u.OriginalString).Order(StringComparer.Ordinal).ToArray());
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);

        var updated = IdentityClientCatalog.BuildEntryFromStored(row, currentDescriptor);
        catalog.UpsertDynamic(updated.Registration, updated.Metadata);
        return updated.Metadata;
    }

    internal async Task<OidcApplicationSecretResult> RotateSecretAsync(string clientId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(clientId) || catalog.IsBuiltIn(clientId))
            throw new ErrorException(new Error(PlatformErrors.NotFound));

        await using var scope = scopes.CreateAsyncScope();
        using var neutral = scope.ServiceProvider.GetRequiredService<ITenantContext>().BeginScope(null);
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var applications = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended('kun.identity:clients', 0))", ct).ConfigureAwait(false);

        var row = await db.Clients.SingleOrDefaultAsync(c => c.ClientId == clientId && c.PluginId == IdentityClientCatalog.DynamicPluginId, ct).ConfigureAwait(false);
        var existingApp = row is null ? null : await applications.FindByClientIdAsync(clientId, ct).ConfigureAwait(false);
        if (row is null || existingApp is null)
            throw new ErrorException(new Error(PlatformErrors.NotFound));

        var currentDescriptor = new OpenIddictApplicationDescriptor();
        await applications.PopulateAsync(currentDescriptor, existingApp, ct).ConfigureAwait(false);
        var (_, currentMeta) = IdentityClientCatalog.BuildEntryFromStored(row, currentDescriptor);
        if (currentMeta.AppKind != "web")
            throw Invalid("appKind");

        var newSecret = GenerateSecret();
        var newHint = BuildSecretHint(newSecret);
        currentDescriptor.ClientSecret = newSecret;
        currentDescriptor.Properties[IdentityClientCatalog.PropertyKey] = IdentityClientCatalog.SerializeProps(
            new DynamicAppStoredProps(currentMeta.AppKind, currentMeta.AudienceMode, currentMeta.AllowedMethods, newHint));

        await applications.UpdateAsync(existingApp, currentDescriptor, ct).ConfigureAwait(false);
        row.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);

        var updated = IdentityClientCatalog.BuildEntryFromStored(row, currentDescriptor);
        catalog.UpsertDynamic(updated.Registration, updated.Metadata);
        return new OidcApplicationSecretResult(updated.Metadata, newSecret);
    }

    internal async Task DeleteAsync(string clientId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(clientId) || catalog.IsBuiltIn(clientId))
            throw new ErrorException(new Error(PlatformErrors.NotFound));

        await using var scope = scopes.CreateAsyncScope();
        using var neutral = scope.ServiceProvider.GetRequiredService<ITenantContext>().BeginScope(null);
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var applications = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended('kun.identity:clients', 0))", ct).ConfigureAwait(false);

        var row = await db.Clients.SingleOrDefaultAsync(c => c.ClientId == clientId && c.PluginId == IdentityClientCatalog.DynamicPluginId, ct).ConfigureAwait(false);
        if (row is null)
            throw new ErrorException(new Error(PlatformErrors.NotFound));

        if (await applications.FindByClientIdAsync(clientId, ct).ConfigureAwait(false) is { } existingApp)
        {
            await applications.DeleteAsync(existingApp, ct).ConfigureAwait(false);
        }

        db.Clients.Remove(row);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);

        catalog.RemoveDynamic(clientId);
    }

    private static OpenIddictApplicationDescriptor BuildDescriptor(
        string clientId,
        string displayName,
        string appKind,
        string audienceMode,
        IReadOnlyList<Uri> redirectUris,
        IReadOnlyList<Uri> postLogoutUris,
        IReadOnlyList<string> allowedMethods,
        string resource,
        string? plainSecret,
        string? secretHint)
    {
        var confidential = appKind == "web";
        var descriptor = new OpenIddictApplicationDescriptor
        {
            ClientId = clientId,
            DisplayName = displayName,
            ClientSecret = confidential ? plainSecret : null,
            ClientType = confidential ? ClientTypes.Confidential : ClientTypes.Public,
            ApplicationType = appKind == "native" ? ApplicationTypes.Native : ApplicationTypes.Web,
            ConsentType = confidential ? ConsentTypes.Implicit : ConsentTypes.Explicit
        };

        foreach (var uri in redirectUris) descriptor.RedirectUris.Add(uri);
        foreach (var uri in postLogoutUris) descriptor.PostLogoutRedirectUris.Add(uri);

        descriptor.Permissions.UnionWith([
            Permissions.Endpoints.Authorization,
            Permissions.Endpoints.Token,
            Permissions.Endpoints.Revocation,
            Permissions.GrantTypes.AuthorizationCode,
            Permissions.GrantTypes.RefreshToken,
            Permissions.ResponseTypes.Code,
            Permissions.Scopes.Profile,
            Permissions.Scopes.Email,
            Permissions.Prefixes.Scope + Scopes.OpenId,
            Permissions.Prefixes.Scope + Scopes.OfflineAccess,
            Permissions.Prefixes.Scope + "kun.api",
            Permissions.Prefixes.Resource + resource
        ]);

        if (appKind != "native")
        {
            descriptor.Permissions.Add(Permissions.Endpoints.EndSession);
        }

        descriptor.Properties[IdentityClientCatalog.PropertyKey] = IdentityClientCatalog.SerializeProps(
            new DynamicAppStoredProps(appKind, audienceMode, allowedMethods, secretHint));

        return descriptor;
    }

    private static ClientRow BuildClientRow(
        string clientId,
        string appKind,
        OpenIddictApplicationDescriptor descriptor,
        string resource,
        bool enabled,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt)
    {
        var scopes = descriptor.Permissions
            .Where(p => p.StartsWith(Permissions.Prefixes.Scope, StringComparison.Ordinal))
            .Select(p => p[Permissions.Prefixes.Scope.Length..])
            .Order(StringComparer.Ordinal)
            .ToArray();

        return new ClientRow
        {
            ClientId = clientId,
            Type = appKind == "web" ? "confidential" : "public",
            DeviceType = appKind == "native" ? "desktop" : "pc",
            PluginId = IdentityClientCatalog.DynamicPluginId,
            Status = enabled ? "active" : "disabled",
            RedirectUris = JsonSerializer.Serialize(descriptor.RedirectUris.Select(u => u.OriginalString).Order(StringComparer.Ordinal).ToArray()),
            Scopes = JsonSerializer.Serialize(scopes),
            Resources = JsonSerializer.Serialize(new[] { resource }),
            CreatedAt = createdAt,
            UpdatedAt = updatedAt
        };
    }

    private static string ValidateName(string? raw)
    {
        var trimmed = raw?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Length > 80 || trimmed.Any(char.IsControl))
            throw Invalid("name");
        return trimmed;
    }

    private static string ValidateAppKind(string? raw)
    {
        var kind = raw?.Trim().ToLowerInvariant();
        return kind is "web" or "spa" or "native" ? kind : throw Invalid("appKind");
    }

    private static string ValidateAudienceMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "b2b";
        var mode = raw.Trim().ToLowerInvariant();
        return mode is "b2b" or "consumer" ? mode : throw Invalid("audienceMode");
    }

    private static string[] ValidateAllowedMethods(IReadOnlyList<string>? raw)
    {
        if (raw is null) return [.. LoginMethodIds.All];
        var cleaned = raw
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (cleaned.Length == 0 || cleaned.Any(m => !LoginMethodIds.All.Contains(m)))
            throw Invalid("allowedMethods");
        return cleaned;
    }

    private static Uri[] ValidateRedirectUris(IReadOnlyList<string>? raw, string appKind, bool required, string field)
    {
        var items = (raw ?? [])
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (required && items.Length == 0 || items.Length > MaxRedirectUris)
            throw Invalid(field);

        var parsed = new List<Uri>(items.Length);
        foreach (var item in items)
        {
            if (item.Length > 2048 || item.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
                !Uri.TryCreate(item, UriKind.Absolute, out var uri) ||
                uri.UserInfo.Length > 0 ||
                uri.Fragment.Length > 0)
            {
                throw Invalid(field);
            }

            if (appKind == "native")
            {
                if (uri.Scheme != Uri.UriSchemeHttp ||
                    uri.HostNameType is not (UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
                    uri.Host is not ("127.0.0.1" or "[::1]") ||
                    uri.Query.Length > 0)
                {
                    throw Invalid(field);
                }
            }
            else
            {
                var isHttps = uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length > 0;
                var isLocalHttp = uri.Scheme == Uri.UriSchemeHttp &&
                    (uri.Host is "localhost" or "127.0.0.1" or "[::1]");
                if (!isHttps && !isLocalHttp)
                {
                    throw Invalid(field);
                }
            }

            parsed.Add(uri);
        }

        return [.. parsed];
    }

    private static string GenerateSecret() =>
        "jx_sec_" + WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    private static string BuildSecretHint(string secret) =>
        secret.Length > 14 ? secret[..10] + "••••" + secret[^4..] : "jx_sec_••••";

    private static ErrorException Invalid(string field) =>
        new(new Error(PlatformErrors.InputInvalid) { Pointer = "#/" + field });

    private static ErrorException Conflict(string field) =>
        new(new Error(PlatformErrors.Conflict) { Pointer = "#/" + field });
}
