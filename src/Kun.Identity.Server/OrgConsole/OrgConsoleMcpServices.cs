using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kun.Errors;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server;

internal sealed record McpOAuthConfigView(
    string? Issuer,
    string? ClientId,
    string? TokenEndpointAuthMethod,
    IReadOnlyList<string> Scopes,
    string CallbackPath);

internal sealed record McpAppsPolicyView(
    IReadOnlyList<string> AllowedDomains,
    IReadOnlyList<string> AllowedFrameDomains,
    IReadOnlyList<string> AllowedBaseUriDomains);

internal sealed record McpToolPolicyView(
    string Name,
    string Description,
    JsonElement? InputSchema,
    string? UiResourceUri,
    IReadOnlyList<string> Visibility,
    bool ModelEnabled,
    bool AppAllowed,
    bool ConfirmRequired);

internal sealed record McpUiResourceView(
    string Uri,
    IReadOnlyList<string> ResourceDomains,
    IReadOnlyList<string> ConnectDomains,
    IReadOnlyList<string> FrameDomains,
    IReadOnlyList<string> BaseUriDomains);

internal sealed record McpServiceView(
    string Id,
    string DisplayName,
    string Summary,
    string Origin,
    string SourceKind,
    string? OwnerTenantId,
    string ResourceUrl,
    string AuthMode,
    string? CredentialHeader,
    string? CredentialPrefix,
    bool HasSecret,
    McpOAuthConfigView? OAuth,
    IReadOnlyList<string> AllowedInternalIps,
    McpAppsPolicyView McpAppsPolicy,
    Guid? ApprovedSnapshotId,
    string? ApprovedSchemaDigest,
    string? LatestProbeDigest,
    string LatestProbeStatus,
    DateTimeOffset? LatestProbedAt,
    bool ReviewNeeded,
    bool HasUi,
    IReadOnlyList<McpToolPolicyView> Tools,
    IReadOnlyList<McpUiResourceView> UiResources,
    bool TenantEnabled,
    long TenantRevision,
    long ConnectedMembers,
    long Revision,
    DateTimeOffset UpdatedAt);

internal sealed record McpServicesDirectoryView(
    IReadOnlyList<McpServiceView> Items);

internal sealed record McpServiceInput(
    string? Id,
    string? DisplayName,
    string? Summary,
    string? Origin,
    string? ResourceUrl,
    string? AuthMode,
    string? CredentialHeader,
    string? CredentialPrefix,
    string? Secret,
    string? OAuthIssuer,
    string? OAuthClientId,
    string? OAuthTokenEndpointAuthMethod,
    IReadOnlyList<string>? OAuthScopes,
    IReadOnlyList<string>? AllowedInternalIps,
    IReadOnlyList<McpToolPolicyView>? DeclaredTools,
    bool SyncToMarketplace = true,
    long ExpectedRevision = 0);

internal sealed record McpProbeInput(
    IReadOnlyList<McpToolPolicyView>? DeclaredTools = null,
    IReadOnlyList<McpUiResourceView>? DeclaredUiResources = null);

internal sealed record McpProbeResultView(
    string ConnectorId,
    Guid SnapshotId,
    string SchemaDigest,
    string? ApprovedSchemaDigest,
    bool ReviewNeeded,
    string ProbeMode,
    IReadOnlyList<string> AddedTools,
    IReadOnlyList<string> RemovedTools,
    IReadOnlyList<string> ChangedTools,
    IReadOnlyList<McpToolPolicyView> Tools,
    IReadOnlyList<McpUiResourceView> UiResources);

internal sealed record McpPolicyInput(
    Guid? SnapshotId,
    IReadOnlyList<McpToolPolicyView>? Tools,
    McpAppsPolicyView? McpAppsPolicy,
    long ExpectedRevision);

internal sealed record McpTenantToggleInput(
    bool Enabled,
    long ExpectedRevision);

internal static class OrgConsoleMcpServices
{
    internal sealed record StoredOAuthConfig(
        string? Issuer = null,
        string? ClientId = null,
        string? TokenEndpointAuthMethod = null,
        string[]? Scopes = null);

    private static readonly Regex HeaderNamePattern = new(@"\A[A-Za-z0-9!#$%&'*+.^_`|~-]{1,64}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex CspOriginPattern = new(@"\A(https?|wss?)://(\*\.)?[A-Za-z0-9.-]+(:\d{1,5})?\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string[] ParseStringArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<string[]>(json, OrgConsoleService.Json) ?? []; }
        catch (JsonException) { return []; }
    }

    internal static StoredOAuthConfig ParseOAuthConfig(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return JsonSerializer.Deserialize<StoredOAuthConfig>(json, OrgConsoleService.Json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    internal static McpAppsPolicyView ParseMcpAppsPolicy(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new([], [], []);
        try
        {
            var parsed = JsonSerializer.Deserialize<McpAppsPolicyView>(json, OrgConsoleService.Json);
            return parsed is null
                ? new([], [], [])
                : new(parsed.AllowedDomains ?? [], parsed.AllowedFrameDomains ?? [], parsed.AllowedBaseUriDomains ?? []);
        }
        catch (JsonException)
        {
            return new([], [], []);
        }
    }

    internal static IReadOnlyList<McpToolPolicyView> ParseTools(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<McpToolPolicyView[]>(json, OrgConsoleService.Json) ?? []; }
        catch (JsonException) { return []; }
    }

    internal static IReadOnlyList<McpUiResourceView> ParseUiResources(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<McpUiResourceView[]>(json, OrgConsoleService.Json) ?? []; }
        catch (JsonException) { return []; }
    }

    internal static bool IsValidHeaderName(string name) =>
        HeaderNamePattern.IsMatch(name) &&
        !name.Equals("Host", StringComparison.OrdinalIgnoreCase) &&
        !name.Equals("Connection", StringComparison.OrdinalIgnoreCase) &&
        !name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
        !name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase);

    internal static string[] ValidateCspOrigins(IReadOnlyList<string>? origins)
    {
        if (origins is null || origins.Count == 0) return [];
        if (origins.Count > 64) throw IdentityAccountContext.Error(PlatformErrors.InputInvalid);
        var normalized = new List<string>(origins.Count);
        foreach (var raw in origins)
        {
            var trimmed = raw?.Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(trimmed)) continue;
            if (trimmed.Length > 256 || !CspOriginPattern.IsMatch(trimmed))
                throw IdentityAccountContext.Error(PlatformErrors.InputInvalid);
            if (!normalized.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                normalized.Add(trimmed);
        }
        return [.. normalized];
    }

    internal static string ComputeToolSchemaDigest(IReadOnlyList<McpToolPolicyView> tools)
    {
        var canonical = tools
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .Select(t => new
            {
                name = t.Name,
                description = t.Description,
                schema = CanonicalJson(t.InputSchema),
                ui = t.UiResourceUri ?? "",
                visibility = (t.Visibility ?? []).OrderBy(v => v, StringComparer.Ordinal).ToArray()
            });
        var serialized = JsonSerializer.Serialize(canonical, OrgConsoleService.Json);
        return "sha256:" + OrgConsoleService.Hash(serialized);
    }

    private static string CanonicalJson(JsonElement? element)
    {
        if (element is not { } value || value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return "{}";
        if (value.ValueKind == JsonValueKind.Object)
        {
            var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var prop in value.EnumerateObject())
                sorted[prop.Name] = CanonicalJson(prop.Value);
            return JsonSerializer.Serialize(sorted, OrgConsoleService.Json);
        }
        return value.GetRawText();
    }
}

internal sealed partial class OrgConsoleService
{
    private ConnectorRegistry ConnectorReg => context.Plugin.Services.GetRequiredService<ConnectorRegistry>();
    private ConnectorEgress Egress => context.Plugin.Services.GetRequiredService<ConnectorEgress>();
    private ConnectionService? ConnectionSvc => context.Plugin.Services.GetService<IdentityAccountGate>()?.Service?.Connections;

    internal async Task<McpServicesDirectoryView> McpServicesAsync(Guid? callerTenant, Guid? filterTenant, CancellationToken ct)
    {
        var effectiveTenant = callerTenant ?? filterTenant;
        await EnsureManagedConnectorsLoadedAsync(ct).ConfigureAwait(false);

        var (managedRows, latestSnapshots) = await ReadAsync(null, async db =>
        {
            var rows = await db.Set<McpManagedConnectorRow>().AsNoTracking()
                .OrderBy(x => x.Id)
                .ToListAsync(ct).ConfigureAwait(false);
            var snaps = await db.Set<McpToolSnapshotRow>().AsNoTracking()
                .OrderByDescending(x => x.CreatedAt)
                .ToListAsync(ct).ConfigureAwait(false);
            return (rows, snaps);
        }, ct).ConfigureAwait(false);

        Dictionary<string, (bool Enabled, long Revision, long Connected)> tenantStates = new(StringComparer.Ordinal);
        if (effectiveTenant is { } tid && ConnectionSvc is { } connSvc)
        {
            var list = await connSvc.ListTenantConnectorsAsync(tid, ct).ConfigureAwait(false);
            foreach (var item in list)
                tenantStates[item.Connector.Id] = (item.Enabled, item.Revision, item.ConnectedMembers);
        }

        var managedById = managedRows.ToDictionary(x => x.Id, StringComparer.Ordinal);
        var snapsByConnector = latestSnapshots.GroupBy(x => x.ConnectorId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var result = new List<McpServiceView>();
        foreach (var seed in ConnectorReg.Seeds)
        {
            snapsByConnector.TryGetValue(seed.Id, out var snaps);
            var activeSnap = snaps?.FirstOrDefault(s => s.Status == "approved") ?? snaps?.FirstOrDefault();
            var latestSnap = snaps?.FirstOrDefault();
            tenantStates.TryGetValue(seed.Id, out var tState);
            var tools = activeSnap is null ? [] : OrgConsoleMcpServices.ParseTools(activeSnap.ToolsJson);
            var uiRes = activeSnap is null ? [] : OrgConsoleMcpServices.ParseUiResources(activeSnap.UiResourcesJson);
            result.Add(new McpServiceView(
                Id: seed.Id,
                DisplayName: seed.DisplayName,
                Summary: seed.Summary ?? "部署配置预置的 OAuth 2.1 代持授权连接器",
                Origin: "enterprise",
                SourceKind: "config_seed",
                OwnerTenantId: null,
                ResourceUrl: seed.Resource,
                AuthMode: "oauth_delegated",
                CredentialHeader: null,
                CredentialPrefix: null,
                HasSecret: seed.ClientSecretRef is not null,
                OAuth: new McpOAuthConfigView(seed.Issuer, seed.ClientId, seed.TokenEndpointAuthMethod, seed.Scopes, IdentityConnectionEndpoints.CallbackPrefix + seed.Id),
                AllowedInternalIps: [],
                McpAppsPolicy: new([], [], []),
                ApprovedSnapshotId: activeSnap?.Status == "approved" ? activeSnap.Id : null,
                ApprovedSchemaDigest: activeSnap?.Status == "approved" ? activeSnap.SchemaDigest : null,
                LatestProbeDigest: latestSnap?.SchemaDigest,
                LatestProbeStatus: latestSnap is null ? "unprobed" : "ok",
                LatestProbedAt: latestSnap?.CreatedAt,
                ReviewNeeded: latestSnap is not null && (activeSnap?.Status != "approved" || activeSnap.SchemaDigest != latestSnap.SchemaDigest),
                HasUi: uiRes.Count > 0 || tools.Any(t => !string.IsNullOrEmpty(t.UiResourceUri)),
                Tools: tools,
                UiResources: uiRes,
                TenantEnabled: tState.Enabled,
                TenantRevision: tState.Revision,
                ConnectedMembers: tState.Connected,
                Revision: 0,
                UpdatedAt: context.Now));
        }

        foreach (var row in managedRows)
        {
            if (ConnectorReg.IsSeed(row.Id)) continue;
            if (callerTenant is { } tenant && row.OwnerTenantId is not null && row.OwnerTenantId != tenant.ToString("D"))
                continue;
            snapsByConnector.TryGetValue(row.Id, out var snaps);
            var approvedSnap = row.ApprovedSnapshotId is { } aid ? snaps?.FirstOrDefault(s => s.Id == aid) : null;
            var latestSnap = snaps?.FirstOrDefault();
            var displaySnap = latestSnap ?? approvedSnap;
            var tools = displaySnap is null ? [] : OrgConsoleMcpServices.ParseTools(displaySnap.ToolsJson);
            var uiRes = displaySnap is null ? [] : OrgConsoleMcpServices.ParseUiResources(displaySnap.UiResourcesJson);
            var oauth = OrgConsoleMcpServices.ParseOAuthConfig(row.OAuthConfigJson);
            tenantStates.TryGetValue(row.Id, out var tState);
            var reviewNeeded = latestSnap is not null && (row.ApprovedSchemaDigest is null || row.ApprovedSchemaDigest != latestSnap.SchemaDigest);
            result.Add(new McpServiceView(
                Id: row.Id,
                DisplayName: row.DisplayName,
                Summary: row.Summary,
                Origin: row.Origin,
                SourceKind: "managed",
                OwnerTenantId: row.OwnerTenantId,
                ResourceUrl: row.ResourceUrl,
                AuthMode: row.AuthMode,
                CredentialHeader: row.CredentialHeader,
                CredentialPrefix: row.CredentialPrefix,
                HasSecret: row.HasSecret,
                OAuth: row.AuthMode == "oauth_delegated"
                    ? new McpOAuthConfigView(oauth.Issuer, oauth.ClientId, oauth.TokenEndpointAuthMethod, oauth.Scopes ?? [], IdentityConnectionEndpoints.CallbackPrefix + row.Id)
                    : null,
                AllowedInternalIps: OrgConsoleMcpServices.ParseStringArray(row.AllowedInternalIpsJson),
                McpAppsPolicy: OrgConsoleMcpServices.ParseMcpAppsPolicy(row.McpAppsPolicyJson),
                ApprovedSnapshotId: row.ApprovedSnapshotId,
                ApprovedSchemaDigest: row.ApprovedSchemaDigest,
                LatestProbeDigest: latestSnap?.SchemaDigest,
                LatestProbeStatus: row.LatestProbeStatus,
                LatestProbedAt: row.LatestProbedAt,
                ReviewNeeded: reviewNeeded,
                HasUi: uiRes.Count > 0 || tools.Any(t => !string.IsNullOrEmpty(t.UiResourceUri)),
                Tools: tools,
                UiResources: uiRes,
                TenantEnabled: tState.Enabled,
                TenantRevision: tState.Revision,
                ConnectedMembers: tState.Connected,
                Revision: row.Revision,
                UpdatedAt: row.UpdatedAt));
        }

        return new McpServicesDirectoryView(result);
    }

    internal async Task<McpServiceView> SaveMcpServiceAsync(Guid? callerTenant, string actor, string? existingId, McpServiceInput input, CancellationToken ct)
    {
        var id = (existingId ?? input.Id)?.Trim() ?? "";
        if (!ConnectorRegistry.IsValidId(id)) throw Invalid();
        if (existingId is not null && input.Id is not null && !string.Equals(existingId, input.Id.Trim(), StringComparison.Ordinal))
            throw Invalid();
        if (ConnectorReg.IsSeed(id)) throw Conflict();

        var displayName = Required(input.DisplayName, 64);
        var summary = string.IsNullOrWhiteSpace(input.Summary) ? "" : Required(input.Summary, 240);
        var origin = input.Origin is "official" or "enterprise" or "community" ? input.Origin : "enterprise";
        var authMode = input.AuthMode is "none" or "static_credential" or "oauth_delegated" or "auto_connect" ? input.AuthMode : throw Invalid();

        var allowedIps = new List<string>();
        var parsedAddresses = new List<IPAddress>();
        foreach (var rawIp in input.AllowedInternalIps ?? [])
        {
            var trimmed = rawIp?.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;
            if (!ConnectorAddressPolicy.TryParseSingle(trimmed, out var ip) || ConnectorAddressPolicy.AllowListProblem(ip) is not null)
                throw Invalid();
            var canonical = ip.ToString();
            if (!allowedIps.Contains(canonical, StringComparer.OrdinalIgnoreCase))
            {
                allowedIps.Add(canonical);
                parsedAddresses.Add(ip);
            }
        }
        var addressPolicy = new ConnectorAddressPolicy(parsedAddresses);

        var resourceUrl = Required(input.ResourceUrl, 2048);
        if (!ConnectorRegistry.TryValidateManagedUrl(resourceUrl, ConnectorReg.AllowLoopbackHttp, addressPolicy, out _))
            throw Invalid();

        string? credentialHeader = null, credentialPrefix = null;
        if (authMode == "static_credential")
        {
            credentialHeader = string.IsNullOrWhiteSpace(input.CredentialHeader) ? "Authorization" : input.CredentialHeader.Trim();
            if (!OrgConsoleMcpServices.IsValidHeaderName(credentialHeader)) throw Invalid();
            credentialPrefix = input.CredentialPrefix ?? (credentialHeader.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ? "Bearer " : "");
            if (credentialPrefix.Length > 32 || credentialPrefix.Any(char.IsControl)) throw Invalid();
        }

        OrgConsoleMcpServices.StoredOAuthConfig oauthConfig = new();
        if (authMode == "oauth_delegated")
        {
            var oauthIssuer = Required(input.OAuthIssuer, 2048);
            if (!ConnectorRegistry.TryValidateManagedUrl(oauthIssuer, ConnectorReg.AllowLoopbackHttp, addressPolicy, out _))
                throw Invalid();
            var clientId = Required(input.OAuthClientId, 256);
            if (clientId.Any(c => c is < '\x20' or > '\x7e')) throw Invalid();
            var method = string.IsNullOrWhiteSpace(input.OAuthTokenEndpointAuthMethod) ? null : input.OAuthTokenEndpointAuthMethod.Trim();
            if (method is not (null or "client_secret_basic" or "client_secret_post" or "none")) throw Invalid();
            var scopes = (input.OAuthScopes ?? []).Select(s => s?.Trim() ?? "").Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            if (scopes.Length > 32 || scopes.Any(s => !ConnectorRegistry.IsScopeToken(s))) throw Invalid();
            oauthConfig = new(oauthIssuer, clientId, method, scopes);
        }

        ConnectorRegistration? builtRegistration = null;
        await WriteAsync(null, async db =>
        {
            var row = await db.Set<McpManagedConnectorRow>().SingleOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
            if (existingId is null)
            {
                if (row is not null) throw Conflict();
                if (authMode == "static_credential" && string.IsNullOrEmpty(input.Secret)) throw Invalid();
                row = new McpManagedConnectorRow
                {
                    Id = id,
                    OwnerTenantId = callerTenant?.ToString("D"),
                    CreatedAt = context.Now
                };
                db.Add(row);
            }
            else
            {
                if (row is null) throw Missing();
                if (callerTenant is { } t && row.OwnerTenantId != t.ToString("D")) throw IdentityAccountContext.Error(PlatformErrors.AuthzDenied);
                if (row.Revision != input.ExpectedRevision) throw Conflict();
                if (authMode == "static_credential" && !row.HasSecret && string.IsNullOrEmpty(input.Secret)) throw Invalid();
            }

            row.DisplayName = displayName;
            row.Summary = summary;
            row.Origin = origin;
            row.ResourceUrl = resourceUrl;
            row.AuthMode = authMode;
            row.CredentialHeader = credentialHeader;
            row.CredentialPrefix = credentialPrefix;
            row.OAuthConfigJson = JsonSerializer.Serialize(oauthConfig, Json);
            row.AllowedInternalIpsJson = JsonSerializer.Serialize(allowedIps, Json);
            row.UpdatedAt = context.Now;
            row.Revision += 1;

            if (!string.IsNullOrEmpty(input.Secret))
            {
                if (input.Secret.Length > 4096 || input.Secret.Any(char.IsControl)) throw Invalid();
                var secretKind = authMode == "oauth_delegated" ? "oauth-client-secret" : "static-credential";
                if (ConnectionSvc?.Vault is { HasPlatformVault: true } vault)
                {
                    var targetRef = ConnectionSecretVault.BuildPlatformConnectorSecretRef(id, secretKind);
                    row.SecretRef = await vault.WritePlatformSecretAsync(targetRef, input.Secret, ct).ConfigureAwait(false);
                    row.ProtectedSecret = null;
                }
                else if (context.Plugin.Services.GetService<IDataProtectionProvider>() is { } protection)
                {
                    row.ProtectedSecret = protection.CreateProtector("Kun.Identity.McpConnector." + id).Protect(input.Secret);
                    row.SecretRef = null;
                }
                else
                {
                    throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
                }
                row.HasSecret = true;
            }
            else if (authMode == "none")
            {
                row.SecretRef = null;
                row.ProtectedSecret = null;
                row.HasSecret = false;
            }

            if (row.AuthMode == "oauth_delegated")
            {
                if (row.HasSecret && oauthConfig.TokenEndpointAuthMethod == "none") throw Invalid();
                if (!row.HasSecret && oauthConfig.TokenEndpointAuthMethod is "client_secret_basic" or "client_secret_post") throw Invalid();
            }

            if (input.DeclaredTools is { Count: > 0 } declared)
            {
                var sanitized = SanitizeTools(declared);
                var digest = OrgConsoleMcpServices.ComputeToolSchemaDigest(sanitized);
                var snap = new McpToolSnapshotRow
                {
                    Id = Guid.CreateVersion7(),
                    ConnectorId = id,
                    SchemaDigest = digest,
                    ToolsJson = JsonSerializer.Serialize(sanitized, Json),
                    UiResourcesJson = "[]",
                    Status = "approved",
                    CreatedAt = context.Now,
                    ApprovedAt = context.Now,
                    ApprovedBy = actor
                };
                db.Add(snap);
                row.ApprovedSnapshotId = snap.Id;
                row.ApprovedSchemaDigest = digest;
                row.LatestProbeStatus = "declared";
                row.LatestProbedAt = context.Now;
            }

            if (input.SyncToMarketplace)
            {
                await UpsertConnectorMarketplaceEntryAsync(db, row, callerTenant, actor, ct).ConfigureAwait(false);
            }

            builtRegistration = ConnectorRegistry.BuildManaged(row, ConnectorReg.AllowLoopbackHttp);
            var audit = await AuditAsync(db, callerTenant?.ToString("D"), actor, "security",
                existingId is null ? "mcp.register" : "mcp.update",
                (existingId is null ? "登记 MCP 服务：" : "更新 MCP 服务：") + displayName + " (" + id + ")",
                null, ct).ConfigureAwait(false);
            Notify(db, audit, "security", existingId is null ? "MCP 服务已登记" : "MCP 服务已更新",
                $"连接器「{displayName} ({id})」配置已生效。", "mcp-services");
            return true;
        }, ct, actor: actor, beforeCommit: () =>
        {
            if (builtRegistration is not null) ConnectorReg.UpsertManaged(builtRegistration);
        }).ConfigureAwait(false);

        var all = await McpServicesAsync(callerTenant, callerTenant, ct).ConfigureAwait(false);
        return all.Items.Single(x => x.Id == id);
    }

    internal async Task DeleteMcpServiceAsync(Guid? callerTenant, string actor, string id, CancellationToken ct)
    {
        if (!ConnectorRegistry.IsValidId(id)) throw Missing();
        if (ConnectorReg.IsSeed(id)) throw Conflict();

        string? secretRef = null;
        await WriteAsync(null, async db =>
        {
            var row = await db.Set<McpManagedConnectorRow>().SingleOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false)
                ?? throw Missing();
            if (callerTenant is { } t && row.OwnerTenantId != t.ToString("D"))
                throw IdentityAccountContext.Error(PlatformErrors.AuthzDenied);
            secretRef = row.SecretRef;
            var snaps = await db.Set<McpToolSnapshotRow>().Where(x => x.ConnectorId == id).ToListAsync(ct).ConfigureAwait(false);
            db.RemoveRange(snaps);
            db.Remove(row);
            var audit = await AuditAsync(db, callerTenant?.ToString("D"), actor, "security", "mcp.delete",
                $"移除 MCP 服务：{row.DisplayName} ({id})", null, ct).ConfigureAwait(false);
            Notify(db, audit, "security", "MCP 服务已移除", $"连接器「{row.DisplayName} ({id})」已从目录移除。", "mcp-services");
            return true;
        }, ct, actor: actor, beforeCommit: () => ConnectorReg.RemoveManaged(id)).ConfigureAwait(false);

        if (secretRef is not null && ConnectionSvc?.Vault is { HasPlatformVault: true } vault)
            await vault.DeletePlatformSecretAsync(secretRef, ct).ConfigureAwait(false);
    }

    internal async Task<McpProbeResultView> ProbeMcpServiceAsync(Guid? callerTenant, string actor, string id, McpProbeInput? probeInput, CancellationToken ct)
    {
        await EnsureManagedConnectorsLoadedAsync(ct).ConfigureAwait(false);
        var connector = ConnectorReg.Find(id) ?? throw Missing();

        List<McpToolPolicyView> discoveredTools;
        List<McpUiResourceView> discoveredUi;
        string probeMode;

        if (probeInput?.DeclaredTools is { Count: > 0 } declared)
        {
            discoveredTools = SanitizeTools(declared);
            discoveredUi = [.. (probeInput.DeclaredUiResources ?? [])];
            probeMode = "declared";
        }
        else
        {
            (discoveredTools, discoveredUi, probeMode) = await ProbeLiveUpstreamAsync(connector, ct).ConfigureAwait(false);
        }

        return await WriteAsync(null, async db =>
        {
            var row = await db.Set<McpManagedConnectorRow>().SingleOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
            if (row is not null && callerTenant is { } t && row.OwnerTenantId is not null && row.OwnerTenantId != t.ToString("D"))
                throw IdentityAccountContext.Error(PlatformErrors.AuthzDenied);

            var previousApproved = row?.ApprovedSnapshotId is { } aid
                ? await db.Set<McpToolSnapshotRow>().AsNoTracking().SingleOrDefaultAsync(s => s.Id == aid, ct).ConfigureAwait(false)
                : await db.Set<McpToolSnapshotRow>().AsNoTracking()
                    .Where(s => s.ConnectorId == id && s.Status == "approved")
                    .OrderByDescending(s => s.ApprovedAt)
                    .FirstOrDefaultAsync(ct).ConfigureAwait(false);

            var prevTools = previousApproved is null
                ? new Dictionary<string, McpToolPolicyView>(StringComparer.Ordinal)
                : OrgConsoleMcpServices.ParseTools(previousApproved.ToolsJson).ToDictionary(t => t.Name, StringComparer.Ordinal);

            var mergedTools = discoveredTools.Select(tool =>
            {
                if (prevTools.TryGetValue(tool.Name, out var prev))
                    return tool with { ModelEnabled = prev.ModelEnabled, AppAllowed = prev.AppAllowed, ConfirmRequired = prev.ConfirmRequired };
                return tool;
            }).ToList();

            var digest = OrgConsoleMcpServices.ComputeToolSchemaDigest(mergedTools);
            var prevDigest = row?.ApprovedSchemaDigest ?? previousApproved?.SchemaDigest;

            var added = mergedTools.Where(t => !prevTools.ContainsKey(t.Name)).Select(t => t.Name).ToArray();
            var removed = prevTools.Keys.Where(name => mergedTools.All(t => t.Name != name)).ToArray();
            var changed = mergedTools
                .Where(t => prevTools.TryGetValue(t.Name, out var old) &&
                    OrgConsoleMcpServices.ComputeToolSchemaDigest([old]) != OrgConsoleMcpServices.ComputeToolSchemaDigest([t]))
                .Select(t => t.Name)
                .ToArray();

            var snapshot = new McpToolSnapshotRow
            {
                Id = Guid.CreateVersion7(),
                ConnectorId = id,
                SchemaDigest = digest,
                ToolsJson = JsonSerializer.Serialize(mergedTools, Json),
                UiResourcesJson = JsonSerializer.Serialize(discoveredUi, Json),
                Status = prevDigest == digest ? "approved" : "probed",
                CreatedAt = context.Now,
                ApprovedAt = prevDigest == digest ? context.Now : null,
                ApprovedBy = prevDigest == digest ? actor : null
            };
            db.Add(snapshot);

            if (row is not null)
            {
                row.LatestProbeStatus = "ok";
                row.LatestProbedAt = context.Now;
                if (prevDigest == digest) row.ApprovedSnapshotId = snapshot.Id;
                row.UpdatedAt = context.Now;
            }

            var reviewNeeded = prevDigest != digest;
            var audit = await AuditAsync(db, callerTenant?.ToString("D"), actor, "security", "mcp.probe",
                $"探测 MCP 服务工具目录：{connector.DisplayName} ({id})，共 {mergedTools.Count} 个工具", snapshot.Id, ct).ConfigureAwait(false);
            if (reviewNeeded)
            {
                Notify(db, audit, "security", "检测到 MCP 工具 Schema 变更",
                    $"连接器「{connector.DisplayName}」探测到工具或 Schema 更新，请核准锁定后再对工作区生效。", "mcp-services");
            }

            return new McpProbeResultView(id, snapshot.Id, digest, prevDigest, reviewNeeded, probeMode, added, removed, changed, mergedTools, discoveredUi);
        }, ct, actor: actor).ConfigureAwait(false);
    }

    internal async Task<McpServiceView> SaveMcpPolicyAsync(Guid? callerTenant, string actor, string id, McpPolicyInput input, CancellationToken ct)
    {
        if (!ConnectorRegistry.IsValidId(id)) throw Invalid();
        var allowedDomains = OrgConsoleMcpServices.ValidateCspOrigins(input.McpAppsPolicy?.AllowedDomains);
        var allowedFrameDomains = OrgConsoleMcpServices.ValidateCspOrigins(input.McpAppsPolicy?.AllowedFrameDomains);
        var allowedBaseUriDomains = OrgConsoleMcpServices.ValidateCspOrigins(input.McpAppsPolicy?.AllowedBaseUriDomains);
        var policy = new McpAppsPolicyView(allowedDomains, allowedFrameDomains, allowedBaseUriDomains);

        await WriteAsync(null, async db =>
        {
            var row = await db.Set<McpManagedConnectorRow>().SingleOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
            if (row is not null)
            {
                if (callerTenant is { } t && row.OwnerTenantId is not null && row.OwnerTenantId != t.ToString("D"))
                    throw IdentityAccountContext.Error(PlatformErrors.AuthzDenied);
                if (row.Revision != input.ExpectedRevision) throw Conflict();
            }
            else if (!ConnectorReg.IsSeed(id))
            {
                throw Missing();
            }

            McpToolSnapshotRow? snap = null;
            if (input.SnapshotId is { } sid)
                snap = await db.Set<McpToolSnapshotRow>().SingleOrDefaultAsync(s => s.Id == sid && s.ConnectorId == id, ct).ConfigureAwait(false);
            snap ??= await db.Set<McpToolSnapshotRow>()
                .Where(s => s.ConnectorId == id)
                .OrderByDescending(s => s.CreatedAt)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);

            var tools = input.Tools is { Count: > 0 }
                ? SanitizeTools(input.Tools)
                : (snap is null ? [] : OrgConsoleMcpServices.ParseTools(snap.ToolsJson).ToList());
            var digest = OrgConsoleMcpServices.ComputeToolSchemaDigest(tools);

            var approved = new McpToolSnapshotRow
            {
                Id = Guid.CreateVersion7(),
                ConnectorId = id,
                SchemaDigest = digest,
                ToolsJson = JsonSerializer.Serialize(tools, Json),
                UiResourcesJson = snap?.UiResourcesJson ?? "[]",
                Status = "approved",
                CreatedAt = context.Now,
                ApprovedAt = context.Now,
                ApprovedBy = actor
            };
            db.Add(approved);

            if (row is not null)
            {
                row.McpAppsPolicyJson = JsonSerializer.Serialize(policy, Json);
                row.ApprovedSnapshotId = approved.Id;
                row.ApprovedSchemaDigest = digest;
                row.Revision += 1;
                row.UpdatedAt = context.Now;
            }

            var audit = await AuditAsync(db, callerTenant?.ToString("D"), actor, "security", "mcp.policy.approve",
                $"核准锁定 MCP 工具快照与界面策略：{id} ({tools.Count} 个工具)", approved.Id, ct).ConfigureAwait(false);
            Notify(db, audit, "security", "MCP 工具快照与界面策略已核准",
                $"连接器「{row?.DisplayName ?? id}」工具 Schema 摘要已锁定生效。", "mcp-services");
            return true;
        }, ct, actor: actor).ConfigureAwait(false);

        var all = await McpServicesAsync(callerTenant, callerTenant, ct).ConfigureAwait(false);
        return all.Items.Single(x => x.Id == id);
    }

    internal async Task<McpServiceView> SetMcpTenantEnabledAsync(
        Guid tenantId, Guid? actorPersonId, string actorSubject, string id, McpTenantToggleInput input, CancellationToken ct)
    {
        await EnsureManagedConnectorsLoadedAsync(ct).ConfigureAwait(false);
        if (!ConnectorRegistry.IsValidId(id) || ConnectorReg.Find(id) is null) throw Missing();
        if (ConnectionSvc is not { } connSvc) throw Missing();

        _ = await connSvc.SetTenantConnectorEnabledAsync(
            tenantId, actorPersonId ?? Guid.Empty, id, input.Enabled, input.ExpectedRevision, ct).ConfigureAwait(false);

        await WriteAsync(tenantId, async db =>
        {
            var audit = await AuditAsync(db, tenantId.ToString("D"), actorSubject, "security",
                input.Enabled ? "mcp.tenant_enable" : "mcp.tenant_disable",
                $"{(input.Enabled ? "启用" : "停用")}企业空间 MCP 服务：{id}", null, ct).ConfigureAwait(false);
            Notify(db, audit, "security",
                input.Enabled ? "空间已启用 MCP 服务" : "空间已停用 MCP 服务",
                $"连接器「{id}」在当前企业空间的可用状态已更新为{(input.Enabled ? "已启用" : "已停用")}。", "mcp-services");
            return true;
        }, ct, actor: actorSubject).ConfigureAwait(false);

        var all = await McpServicesAsync(tenantId, tenantId, ct).ConfigureAwait(false);
        return all.Items.Single(x => x.Id == id);
    }

    private async Task EnsureManagedConnectorsLoadedAsync(CancellationToken ct)
    {
        await ReadAsync(null, async db =>
        {
            var rows = await db.Set<McpManagedConnectorRow>().AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
            foreach (var row in rows)
            {
                if (ConnectorReg.IsSeed(row.Id) || ConnectorReg.Find(row.Id) is not null) continue;
                if (ConnectorRegistry.TryBuildManaged(row, ConnectorReg.AllowLoopbackHttp) is { } built)
                    ConnectorReg.UpsertManaged(built);
            }
            return true;
        }, ct).ConfigureAwait(false);
    }

    private async Task<(List<McpToolPolicyView> Tools, List<McpUiResourceView> UiResources, string Mode)> ProbeLiveUpstreamAsync(
        ConnectorRegistration connector, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, connector.ResourceUri);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        req.Headers.TryAddWithoutValidation("MCP-Protocol-Version", "2025-06-18");

        if (connector.AuthMode == "static_credential" && ConnectionSvc is { } connSvc)
        {
            var secret = await connSvc.ResolveStaticCredentialPlaintextAsync(connector, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(secret))
            {
                var header = string.IsNullOrWhiteSpace(connector.CredentialHeader) ? "Authorization" : connector.CredentialHeader;
                var val = (connector.CredentialPrefix ?? "Bearer ") + secret;
                req.Headers.TryAddWithoutValidation(header, val);
            }
        }

        var rpc = JsonSerializer.SerializeToUtf8Bytes(new
        {
            jsonrpc = "2.0",
            id = "probe-tools-1",
            method = "tools/list",
            @params = new { }
        });
        req.Content = new ByteArrayContent(rpc);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        var reply = await Egress.FetchAsync(connector, req, 1024 * 1024, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        if (reply.Status == HttpStatusCode.Unauthorized && connector.AuthMode == "oauth_delegated")
        {
            // OAuth 受保护资源未携带成员令牌时按 MCP 规范返回 401：校验 OAuth 元数据可达性并返回空候选供核验。
            var metaSvc = context.Plugin.Services.GetService<ConnectorMetadataService>();
            if (metaSvc is not null) _ = await metaSvc.GetAsync(connector, ct).ConfigureAwait(false);
            return ([], [], "oauth_metadata_verified");
        }
        if ((int)reply.Status is < 200 or >= 300)
            throw IdentityAccountContext.Error(PlatformErrors.BadGateway);

        return ParseRpcToolsResponse(reply.Body);
    }

    private static (List<McpToolPolicyView> Tools, List<McpUiResourceView> UiResources, string Mode) ParseRpcToolsResponse(byte[] body)
    {
        var text = Encoding.UTF8.GetString(body);
        // 兼容 Streamable HTTP 返回 SSE data: 行或直接 application/json。
        if (text.Contains("data:", StringComparison.Ordinal) && !text.TrimStart().StartsWith('{'))
        {
            var dataLine = text.Split('\n')
                .Select(l => l.Trim())
                .LastOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal));
            if (dataLine is not null) text = dataLine["data:".Length..].Trim();
        }

        using var doc = JsonDocument.Parse(text);
        var tools = new List<McpToolPolicyView>();
        var uiResources = new List<McpUiResourceView>();
        if (doc.RootElement.TryGetProperty("result", out var res) && res.TryGetProperty("tools", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                var name = item.TryGetProperty("name", out var n) ? n.GetString()?.Trim() ?? "" : "";
                if (string.IsNullOrEmpty(name) || name.Length > 128) continue;
                var desc = item.TryGetProperty("description", out var d) ? d.GetString()?.Trim() ?? "" : "";
                JsonElement? schema = item.TryGetProperty("inputSchema", out var s) ? s.Clone() : null;
                string? uiUri = null;
                var visibility = new List<string>();
                if (item.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object &&
                    meta.TryGetProperty("ui", out var ui) && ui.ValueKind == JsonValueKind.Object)
                {
                    if (ui.TryGetProperty("resourceUri", out var ru) && ru.GetString() is { } uriStr && uriStr.StartsWith("ui://", StringComparison.Ordinal))
                    {
                        uiUri = uriStr;
                        string[] resDom = [], connDom = [], frameDom = [], baseDom = [];
                        if (ui.TryGetProperty("csp", out var csp) && csp.ValueKind == JsonValueKind.Object)
                        {
                            resDom = ReadStrings(csp, "resourceDomains");
                            connDom = ReadStrings(csp, "connectDomains");
                            frameDom = ReadStrings(csp, "frameDomains");
                            baseDom = ReadStrings(csp, "baseUriDomains");
                        }
                        if (uiResources.All(r => r.Uri != uriStr))
                            uiResources.Add(new McpUiResourceView(uriStr, resDom, connDom, frameDom, baseDom));
                    }
                    if (ui.TryGetProperty("visibility", out var vis) && vis.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var v in vis.EnumerateArray())
                            if (v.GetString() is { Length: > 0 } vs) visibility.Add(vs);
                    }
                }
                var onlyApp = visibility.Contains("app", StringComparer.Ordinal) && !visibility.Contains("model", StringComparer.Ordinal);
                tools.Add(new McpToolPolicyView(name, desc, schema, uiUri, visibility, ModelEnabled: !onlyApp, AppAllowed: onlyApp, ConfirmRequired: false));
            }
        }
        return (tools, uiResources, "live_rpc");

        static string[] ReadStrings(JsonElement obj, string prop) =>
            obj.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array
                ? [.. arr.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0)]
                : [];
    }

    private static List<McpToolPolicyView> SanitizeTools(IReadOnlyList<McpToolPolicyView> tools)
    {
        if (tools.Count > 256) throw Invalid();
        var list = new List<McpToolPolicyView>(tools.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in tools)
        {
            var name = Required(t.Name, 128);
            if (!seen.Add(name)) throw Invalid();
            var desc = string.IsNullOrWhiteSpace(t.Description) ? "" : Required(t.Description, 1024);
            var ui = string.IsNullOrWhiteSpace(t.UiResourceUri) ? null : Required(t.UiResourceUri, 512);
            if (ui is not null && !ui.StartsWith("ui://", StringComparison.Ordinal)) throw Invalid();
            var vis = (t.Visibility ?? []).Where(v => v is "model" or "app").Distinct(StringComparer.Ordinal).ToArray();
            list.Add(new McpToolPolicyView(name, desc, t.InputSchema, ui, vis, t.ModelEnabled, t.AppAllowed, t.ConfirmRequired));
        }
        return list;
    }

    private async Task UpsertConnectorMarketplaceEntryAsync(IdentityDbContext db, McpManagedConnectorRow connector, Guid? callerTenant, string actor, CancellationToken ct)
    {
        await EnsureMarketplaceSeededInDbAsync(db, ct).ConfigureAwait(false);
        var pkg = await db.Set<MarketplacePackageRow>().SingleOrDefaultAsync(x => x.Id == connector.Id, ct).ConfigureAwait(false);
        var isNew = pkg is null;
        pkg ??= new MarketplacePackageRow
        {
            Id = connector.Id,
            SourceId = connector.Origin == "official" ? "official" : (connector.Origin == "community" ? "community-curated" : "enterprise-private"),
            OwnerTenantId = callerTenant?.ToString("D"),
            PrimaryKind = "connector",
            CreatedAt = context.Now
        };
        pkg.OriginBadge = connector.Origin;
        pkg.DisplayName = connector.DisplayName;
        pkg.Summary = string.IsNullOrEmpty(connector.Summary) ? $"MCP 连接器 · {connector.ResourceUrl}" : connector.Summary;
        pkg.Description = pkg.Summary;
        pkg.BrandColor = connector.Origin == "official" ? "#1664FF" : "#C2410C";
        pkg.ConnectorId = connector.Id;
        pkg.Verified = true;
        pkg.LatestVersion = "1.0.0";
        pkg.Status = "listed";
        pkg.Revision += 1;
        pkg.UpdatedAt = context.Now;
        if (isNew) db.Add(pkg);
    }
}
