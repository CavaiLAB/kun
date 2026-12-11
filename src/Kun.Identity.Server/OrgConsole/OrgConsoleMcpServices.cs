using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    [property: JsonPropertyName("oauth")] McpOAuthConfigView? OAuth,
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
    DateTimeOffset UpdatedAt,
    string InstallKind = "http",
    string DeploymentMode = "direct",
    string RuntimeStatus = "direct_ready",
    int? RunnerPid = null,
    string? MaskedMcpServersJson = null,
    ApiMcpSpec? ApiSpec = null);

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
    long ExpectedRevision = 0,
    string? InstallKind = null,
    string? DeploymentMode = null,
    string? McpServersJson = null,
    ApiMcpSpec? ApiSpec = null,
    bool AutoEnableForTenant = false,
    string? RawInput = null,
    string? BrandColor = null,
    string? Category = null,
    IReadOnlyList<string>? Tags = null,
    string? Publisher = null,
    string? DeliveryMode = null,
    string? ScopeMode = null,
    IReadOnlyList<Guid>? AllowedOrgIds = null,
    bool IncludeSubOrgs = true,
    IReadOnlyList<Guid>? AllowedRoleIds = null);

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
    private McpStdioRunnerClient RunnerClient => context.Plugin.Services.GetRequiredService<McpStdioRunnerClient>();
    private ConnectionService? ConnectionSvc => context.Plugin.Services.GetService<IdentityAccountGate>()?.Service?.Connections;

    internal static ApiMcpParseResultView ParseApiMcpDefinition(ApiMcpParseInput input) =>
        HttpApiToMcpEngine.ParseExternalDefinition(input);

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

        IReadOnlyDictionary<string, McpRunnerStatusView> runnerStatuses = new Dictionary<string, McpRunnerStatusView>(StringComparer.Ordinal);
        if (managedRows.Any(r => r.InstallKind is "npx" or "uvx"))
        {
            runnerStatuses = await RunnerClient.ListStatusesAsync(ct).ConfigureAwait(false);
        }

        Dictionary<string, (bool Enabled, long Revision, long Connected)> tenantStates = new(StringComparer.Ordinal);
        if (effectiveTenant is { } tid && ConnectionSvc is { } connSvc)
        {
            var list = await connSvc.ListTenantConnectorsAsync(tid, ct).ConfigureAwait(false);
            foreach (var item in list)
                tenantStates[item.Connector.Id] = (item.Enabled, item.Revision, item.ConnectedMembers);
        }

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
                UpdatedAt: context.Now,
                InstallKind: "http",
                DeploymentMode: "direct",
                RuntimeStatus: "direct_ready"));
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
            var storedCfg = McpConfigParser.ParseStoredConfig(row.ConfigJson);
            tenantStates.TryGetValue(row.Id, out var tState);
            var reviewNeeded = latestSnap is not null && (row.ApprovedSchemaDigest is null || row.ApprovedSchemaDigest != latestSnap.SchemaDigest);

            var installKind = row.InstallKind is "http" or "npx" or "uvx" or "api_to_mcp" ? row.InstallKind : "http";
            var deploymentMode = row.DeploymentMode is "direct" or "on_demand" or "warm" ? row.DeploymentMode : "direct";
            var (runtimeStatus, runnerPid) = ResolveRuntimeStatus(row.Id, installKind, runnerStatuses);
            var maskedJson = installKind is "http" or "npx" or "uvx"
                ? McpConfigParser.RenderMaskedMcpServersJson(row.Id, installKind, row.ResourceUrl, storedCfg)
                : null;
            var apiSpec = installKind == "api_to_mcp"
                ? HttpApiToMcpEngine.ParseStoredSpec(row.ApiSpecJson)
                : null;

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
                UpdatedAt: row.UpdatedAt,
                InstallKind: installKind,
                DeploymentMode: deploymentMode,
                RuntimeStatus: runtimeStatus,
                RunnerPid: runnerPid,
                MaskedMcpServersJson: maskedJson,
                ApiSpec: apiSpec));
        }

        return new McpServicesDirectoryView(result);
    }

    private (string RuntimeStatus, int? Pid) ResolveRuntimeStatus(
        string connectorId,
        string installKind,
        IReadOnlyDictionary<string, McpRunnerStatusView> runnerStatuses)
    {
        if (installKind == "api_to_mcp")
            return ("in_memory_ready", null);
        if (installKind is "npx" or "uvx")
        {
            if (!RunnerClient.IsConfigured)
                return ("runner_unconfigured", null);
            if (runnerStatuses.TryGetValue(connectorId, out var st))
                return (st.State, st.Pid);
            return ("sleeping", null);
        }
        return ("direct_ready", null);
    }

    internal async Task<McpServiceView> SaveMcpServiceAsync(Guid? callerTenant, string actor, string? existingId, McpServiceInput input, CancellationToken ct)
    {
        var (allowedIps, addressPolicy) = ParseAllowedIps(input.AllowedInternalIps);
        var origin = input.Origin is "official" or "enterprise" or "community" ? input.Origin : "enterprise";
        var summary = string.IsNullOrWhiteSpace(input.Summary) ? "" : Required(input.Summary, 500);

        var requestedKind = input.InstallKind?.Trim().ToLowerInvariant();
        var isApiToMcp = requestedKind == "api_to_mcp" || input.ApiSpec is not null;
        var effectiveMcpJson = !string.IsNullOrWhiteSpace(input.McpServersJson)
            ? input.McpServersJson
            : (!isApiToMcp && !string.IsNullOrWhiteSpace(input.RawInput)
                ? McpConfigParser.NormalizeAnyMcpInputToJson(input.RawInput, existingId ?? input.Id)
                : null);
        var hasMcpServersJson = !string.IsNullOrWhiteSpace(effectiveMcpJson);

        // 在进入数据库写事务前完成可能涉及外部网络的 OAuth 自动发现与 RFC 7591 动态客户端注册，避免持锁等待网络。
        DynamicOAuthRegistrationResult? preRegisteredOAuth = null;
        var requestedAuthMode = input.AuthMode?.Trim().ToLowerInvariant();
        if (!isApiToMcp &&
            requestedKind is null or "" or "http" &&
            requestedAuthMode is "oauth_delegated" or "auto")
        {
            string? candidateUrl = null;
            string? candidateId = existingId ?? input.Id?.Trim();
            string candidateName = input.DisplayName?.Trim() ?? "";

            McpManagedConnectorRow? preExistingRow = null;
            Dictionary<string, string>? preExistingBundle = null;
            if (existingId is not null)
            {
                preExistingRow = await ReadAsync(null, db =>
                    db.Set<McpManagedConnectorRow>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == existingId, ct), ct).ConfigureAwait(false);
                preExistingBundle = await ReadSecretBundleFromRowAsync(preExistingRow, ct).ConfigureAwait(false);
            }

            if (hasMcpServersJson)
            {
                var preParsed = McpConfigParser.ParseAndSanitize(effectiveMcpJson!, requestedKind ?? "", candidateId, preExistingBundle);
                if (preParsed.InstallKind == "http")
                {
                    candidateId = existingId ?? preParsed.DerivedId;
                    candidateUrl = preParsed.ResourceUrl;
                    if (string.IsNullOrEmpty(candidateName))
                    {
                        var (knownName, _, _) = ResolveKnownConnectorBrand(candidateId, candidateUrl, "http");
                        candidateName = knownName;
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(input.ResourceUrl))
            {
                candidateUrl = input.ResourceUrl.Trim();
            }

            if (!string.IsNullOrEmpty(candidateUrl) && !string.IsNullOrEmpty(candidateId) && ConnectorRegistry.IsValidId(candidateId))
            {
                if (requestedAuthMode == "auto")
                {
                    var disc = await DiscoverMcpServiceAsync(callerTenant, new McpDiscoverInput(effectiveMcpJson ?? candidateUrl, allowedIps), ct).ConfigureAwait(false);
                    requestedAuthMode = disc.OAuthSupported && disc.DynamicRegistrationSupported ? "oauth_delegated" : "none";
                }

                if (requestedAuthMode == "oauth_delegated" && string.IsNullOrWhiteSpace(input.OAuthClientId))
                {
                    var canReuseExisting = false;
                    if (preExistingRow is { AuthMode: "oauth_delegated" } &&
                        string.Equals(preExistingRow.ResourceUrl, candidateUrl, StringComparison.Ordinal))
                    {
                        var prevOAuth = OrgConsoleMcpServices.ParseOAuthConfig(preExistingRow.OAuthConfigJson);
                        canReuseExisting = !string.IsNullOrEmpty(prevOAuth.ClientId) && !string.IsNullOrEmpty(prevOAuth.Issuer);
                    }

                    if (!canReuseExisting)
                    {
                        preRegisteredOAuth = await DiscoverAndRegisterDynamicOAuthClientAsync(
                            candidateId,
                            string.IsNullOrEmpty(candidateName) ? candidateId : candidateName,
                            candidateUrl,
                            allowedIps,
                            input.OAuthIssuer,
                            input.OAuthScopes,
                            ct).ConfigureAwait(false);
                    }
                }
            }
        }

        ConnectorRegistration? builtRegistration = null;
        string finalId = "";
        StoredMcpConfig? postCommitRunnerConfig = null;
        Dictionary<string, string>? postCommitRunnerEnv = null;
        string postCommitKind = "http";
        string postCommitDeployment = "direct";

        await WriteAsync(null, async db =>
        {
            McpManagedConnectorRow? existingRow = null;
            if (existingId is not null)
            {
                if (!ConnectorRegistry.IsValidId(existingId)) throw Invalid();
                if (input.Id is not null && !string.Equals(existingId, input.Id.Trim(), StringComparison.Ordinal))
                    throw Invalid();
                if (ConnectorReg.IsSeed(existingId)) throw Conflict();
                existingRow = await db.Set<McpManagedConnectorRow>().SingleOrDefaultAsync(x => x.Id == existingId, ct).ConfigureAwait(false)
                    ?? throw Missing();
                if (callerTenant is { } t && existingRow.OwnerTenantId != t.ToString("D"))
                    throw IdentityAccountContext.Error(PlatformErrors.AuthzDenied);
                if (existingRow.Revision != input.ExpectedRevision)
                    throw Conflict();
            }

            var existingBundle = await ReadSecretBundleFromRowAsync(existingRow, ct).ConfigureAwait(false);

            string installKind;
            string deploymentMode;
            string resourceUrl;
            string authMode;
            string displayName;
            string? credentialHeader = null;
            string? credentialPrefix = null;
            OrgConsoleMcpServices.StoredOAuthConfig oauthConfig = new();
            var configJson = existingRow?.ConfigJson ?? "{}";
            var apiSpecJson = existingRow?.ApiSpecJson ?? "{}";
            Dictionary<string, string>? updatedBundle = null;
            List<McpToolPolicyView>? autoDeclaredTools = input.DeclaredTools is { Count: > 0 } dt ? SanitizeTools(dt) : null;

            if (isApiToMcp)
            {
                displayName = Required(input.DisplayName, 64);
                finalId = existingId ?? (!string.IsNullOrWhiteSpace(input.Id) ? input.Id.Trim() : DeriveIdFromName(displayName, "api-mcp"));
                if (!ConnectorRegistry.IsValidId(finalId)) throw Invalid();
                if (ConnectorReg.IsSeed(finalId)) throw Conflict();

                var normalizedSpec = HttpApiToMcpEngine.ValidateAndNormalizeSpec(input.ApiSpec, ConnectorReg.AllowLoopbackHttp, addressPolicy);
                installKind = "api_to_mcp";
                deploymentMode = "direct";
                resourceUrl = normalizedSpec.BaseUrl;
                authMode = "none";
                apiSpecJson = JsonSerializer.Serialize(normalizedSpec, Json);
                configJson = "{}";

                updatedBundle = new Dictionary<string, string>(StringComparer.Ordinal);
                if (normalizedSpec.AuthType != "none")
                {
                    if (!string.IsNullOrEmpty(input.Secret) && input.Secret.Trim() != McpConfigParser.MaskPlaceholder)
                    {
                        if (input.Secret.Length > 4096 || input.Secret.Any(char.IsControl)) throw Invalid();
                        updatedBundle["API_AUTH"] = input.Secret;
                    }
                    else if (existingBundle.TryGetValue("API_AUTH", out var prevApiSecret) && !string.IsNullOrEmpty(prevApiSecret))
                    {
                        updatedBundle["API_AUTH"] = prevApiSecret;
                    }
                    else
                    {
                        throw Invalid();
                    }
                }

                autoDeclaredTools = HttpApiToMcpEngine.BuildMcpToolPolicies(normalizedSpec);
            }
            else if (hasMcpServersJson)
            {
                var parsed = McpConfigParser.ParseAndSanitize(
                    effectiveMcpJson!,
                    requestedKind ?? "",
                    existingId ?? input.Id,
                    existingBundle);

                finalId = existingId ?? parsed.DerivedId;
                if (!ConnectorRegistry.IsValidId(finalId)) throw Invalid();
                if (ConnectorReg.IsSeed(finalId)) throw Conflict();

                var (knownName, knownSummary, _) = ResolveKnownConnectorBrand(finalId, parsed.ResourceUrl, parsed.InstallKind);
                displayName = string.IsNullOrWhiteSpace(input.DisplayName)
                    ? Required(!string.IsNullOrWhiteSpace(preRegisteredOAuth?.DiscoveredResourceName)
                        ? CleanResourceDisplayName(preRegisteredOAuth.DiscoveredResourceName) ?? knownName
                        : knownName, 64)
                    : Required(input.DisplayName, 64);
                if (string.IsNullOrEmpty(summary))
                    summary = knownSummary;

                installKind = parsed.InstallKind;
                deploymentMode = installKind is "npx" or "uvx"
                    ? (input.DeploymentMode == "warm" ? "warm" : "on_demand")
                    : "direct";
                resourceUrl = installKind is "npx" or "uvx"
                    ? $"https://stdio-runner.qian.internal/{finalId}"
                    : parsed.ResourceUrl;

                if (!ConnectorRegistry.TryValidateManagedUrl(resourceUrl, ConnectorReg.AllowLoopbackHttp, addressPolicy, out _))
                    throw Invalid();

                if (installKind == "http" && requestedAuthMode == "oauth_delegated")
                {
                    authMode = "oauth_delegated";
                    if (preRegisteredOAuth is not null)
                    {
                        oauthConfig = preRegisteredOAuth.OAuthConfig;
                    }
                    else if (string.IsNullOrWhiteSpace(input.OAuthClientId) && existingRow is not null)
                    {
                        oauthConfig = OrgConsoleMcpServices.ParseOAuthConfig(existingRow.OAuthConfigJson);
                    }
                    else
                    {
                        oauthConfig = ValidateOAuthInput(input, addressPolicy);
                    }
                }
                else if (installKind == "http" && requestedAuthMode == "static_credential")
                {
                    authMode = "static_credential";
                    credentialHeader = string.IsNullOrWhiteSpace(input.CredentialHeader) ? "Authorization" : input.CredentialHeader.Trim();
                    if (!OrgConsoleMcpServices.IsValidHeaderName(credentialHeader)) throw Invalid();
                    credentialPrefix = input.CredentialPrefix ?? (credentialHeader.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ? "Bearer " : "");
                    if (credentialPrefix.Length > 32 || credentialPrefix.Any(char.IsControl)) throw Invalid();
                    if (existingRow is null && string.IsNullOrEmpty(input.Secret))
                        throw Invalid();
                }
                else
                {
                    authMode = "none";
                }

                configJson = JsonSerializer.Serialize(parsed.SanitizedConfig, Json);
                apiSpecJson = "{}";
                updatedBundle = parsed.SecretBundle;

                if (installKind is "npx" or "uvx")
                {
                    postCommitRunnerConfig = parsed.SanitizedConfig;
                    postCommitRunnerEnv = McpConfigParser.ResolveStdioEnv(parsed.SanitizedConfig, parsed.SecretBundle);
                    postCommitKind = installKind;
                    postCommitDeployment = deploymentMode;
                }
            }
            else
            {
                // 兼容第一版直接字段提交模式
                finalId = (existingId ?? input.Id)?.Trim() ?? "";
                if (!ConnectorRegistry.IsValidId(finalId)) throw Invalid();
                if (ConnectorReg.IsSeed(finalId)) throw Conflict();

                displayName = Required(input.DisplayName, 64);
                authMode = input.AuthMode is "none" or "static_credential" or "oauth_delegated" or "auto_connect"
                    ? input.AuthMode
                    : throw Invalid();
                installKind = "http";
                deploymentMode = "direct";
                resourceUrl = Required(input.ResourceUrl, 2048);
                if (!ConnectorRegistry.TryValidateManagedUrl(resourceUrl, ConnectorReg.AllowLoopbackHttp, addressPolicy, out _))
                    throw Invalid();

                if (authMode == "static_credential")
                {
                    credentialHeader = string.IsNullOrWhiteSpace(input.CredentialHeader) ? "Authorization" : input.CredentialHeader.Trim();
                    if (!OrgConsoleMcpServices.IsValidHeaderName(credentialHeader)) throw Invalid();
                    credentialPrefix = input.CredentialPrefix ?? (credentialHeader.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ? "Bearer " : "");
                    if (credentialPrefix.Length > 32 || credentialPrefix.Any(char.IsControl)) throw Invalid();
                }
                else if (authMode == "oauth_delegated")
                {
                    oauthConfig = preRegisteredOAuth is not null
                        ? preRegisteredOAuth.OAuthConfig
                        : ValidateOAuthInput(input, addressPolicy);
                }
            }

            var row = existingRow;
            if (row is null)
            {
                if (await db.Set<McpManagedConnectorRow>().AnyAsync(x => x.Id == finalId, ct).ConfigureAwait(false))
                    throw Conflict();
                if (!isApiToMcp && !hasMcpServersJson && authMode == "static_credential" && string.IsNullOrEmpty(input.Secret))
                    throw Invalid();

                row = new McpManagedConnectorRow
                {
                    Id = finalId,
                    OwnerTenantId = callerTenant?.ToString("D"),
                    CreatedAt = context.Now
                };
                db.Add(row);
            }
            else if (!isApiToMcp && !hasMcpServersJson && authMode == "static_credential" && !row.HasSecret && string.IsNullOrEmpty(input.Secret))
            {
                throw Invalid();
            }

            row.DisplayName = displayName;
            row.Summary = summary;
            row.Origin = origin;
            row.InstallKind = installKind;
            row.DeploymentMode = deploymentMode;
            row.ResourceUrl = resourceUrl;
            row.AuthMode = authMode;
            row.CredentialHeader = credentialHeader;
            row.CredentialPrefix = credentialPrefix;
            row.ConfigJson = configJson;
            row.ApiSpecJson = apiSpecJson;
            row.OAuthConfigJson = JsonSerializer.Serialize(oauthConfig, Json);
            row.AllowedInternalIpsJson = JsonSerializer.Serialize(allowedIps, Json);
            row.UpdatedAt = context.Now;
            row.Revision += 1;

            if (updatedBundle is not null)
            {
                await WriteSecretBundleToRowAsync(row, updatedBundle, ct).ConfigureAwait(false);
            }

            var effectiveSecret = !string.IsNullOrEmpty(input.Secret) ? input.Secret : preRegisteredOAuth?.IssuedClientSecret;
            if (!isApiToMcp && !string.IsNullOrEmpty(effectiveSecret) && effectiveSecret.Trim() != McpConfigParser.MaskPlaceholder)
            {
                if (effectiveSecret.Length > 4096 || effectiveSecret.Any(char.IsControl)) throw Invalid();
                var secretKind = authMode == "oauth_delegated" ? "oauth-client-secret" : "static-credential";
                if (ConnectionSvc?.Vault is { HasPlatformVault: true } vault)
                {
                    var targetRef = ConnectionSecretVault.BuildPlatformConnectorSecretRef(finalId, secretKind);
                    row.SecretRef = await vault.WritePlatformSecretAsync(targetRef, effectiveSecret, ct).ConfigureAwait(false);
                    row.ProtectedSecret = null;
                }
                else if (context.Plugin.Services.GetService<IDataProtectionProvider>() is { } protection)
                {
                    row.ProtectedSecret = protection.CreateProtector("Kun.Identity.McpConnector." + finalId).Protect(effectiveSecret);
                    row.SecretRef = null;
                }
                else
                {
                    throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
                }
            }
            else if (authMode == "none" && !isApiToMcp)
            {
                row.SecretRef = null;
                row.ProtectedSecret = null;
            }

            row.HasSecret = !string.IsNullOrEmpty(row.SecretRef) ||
                            !string.IsNullOrEmpty(row.ProtectedSecret) ||
                            !string.IsNullOrEmpty(row.SecretBundleRef) ||
                            !string.IsNullOrEmpty(row.ProtectedSecretBundle);

            if (row.AuthMode == "oauth_delegated")
            {
                var hasOAuthSecret = !string.IsNullOrEmpty(row.SecretRef) || !string.IsNullOrEmpty(row.ProtectedSecret);
                if (hasOAuthSecret && oauthConfig.TokenEndpointAuthMethod == "none") throw Invalid();
                if (!hasOAuthSecret && oauthConfig.TokenEndpointAuthMethod is "client_secret_basic" or "client_secret_post") throw Invalid();
            }

            if (autoDeclaredTools is { Count: > 0 })
            {
                var digest = OrgConsoleMcpServices.ComputeToolSchemaDigest(autoDeclaredTools);
                var snap = new McpToolSnapshotRow
                {
                    Id = Guid.CreateVersion7(),
                    ConnectorId = finalId,
                    SchemaDigest = digest,
                    ToolsJson = JsonSerializer.Serialize(autoDeclaredTools, Json),
                    UiResourcesJson = "[]",
                    Status = "approved",
                    CreatedAt = context.Now,
                    ApprovedAt = context.Now,
                    ApprovedBy = actor
                };
                db.Add(snap);
                row.ApprovedSnapshotId = snap.Id;
                row.ApprovedSchemaDigest = digest;
                row.LatestProbeStatus = isApiToMcp ? "api_spec" : "declared";
                row.LatestProbedAt = context.Now;
            }

            if (input.SyncToMarketplace)
            {
                await UpsertConnectorMarketplaceEntryAsync(db, row, input, callerTenant, actor, ct).ConfigureAwait(false);
            }

            builtRegistration = ConnectorRegistry.BuildManaged(row, ConnectorReg.AllowLoopbackHttp);
            var audit = await AuditAsync(db, callerTenant?.ToString("D"), actor, "security",
                existingId is null ? "mcp.register" : "mcp.update",
                (existingId is null ? "登记 MCP 服务：" : "更新 MCP 服务：") + displayName + " (" + finalId + " · " + installKind + ")",
                null, ct).ConfigureAwait(false);
            Notify(db, audit, "security", existingId is null ? "MCP 服务已登记" : "MCP 服务已更新",
                $"连接器「{displayName} ({finalId})」配置已生效。", "mcp-services");
            return true;
        }, ct, actor: actor, beforeCommit: () =>
        {
            if (builtRegistration is not null) ConnectorReg.UpsertManaged(builtRegistration);
        }).ConfigureAwait(false);

        if (postCommitRunnerConfig is not null && postCommitRunnerEnv is not null)
        {
            _ = await RunnerClient.TryEnsureAsync(
                finalId, postCommitKind, postCommitDeployment, postCommitRunnerConfig, postCommitRunnerEnv, ct).ConfigureAwait(false);
        }

        if (input.AutoEnableForTenant && callerTenant is { } tenantId && ConnectionSvc is { } connSvc)
        {
            var currentList = await connSvc.ListTenantConnectorsAsync(tenantId, ct).ConfigureAwait(false);
            var match = currentList.FirstOrDefault(x => x.Connector.Id == finalId);
            if (match is not null && !match.Enabled)
            {
                _ = await connSvc.SetTenantConnectorEnabledAsync(tenantId, Guid.Empty, finalId, true, match.Revision, ct).ConfigureAwait(false);
            }
        }

        var all = await McpServicesAsync(callerTenant, callerTenant, ct).ConfigureAwait(false);
        return all.Items.Single(x => x.Id == finalId);
    }

    internal async Task<ApiMcpTestCallResultView> TestApiMcpToolAsync(
        Guid? callerTenant,
        string? connectorId,
        ApiMcpTestCallInput input,
        CancellationToken ct)
    {
        if (input is null || string.IsNullOrWhiteSpace(input.ToolName))
            throw Invalid();

        await EnsureManagedConnectorsLoadedAsync(ct).ConfigureAwait(false);

        McpManagedConnectorRow? savedRow = null;
        if (!string.IsNullOrWhiteSpace(connectorId))
        {
            savedRow = await ReadAsync(null, db =>
                db.Set<McpManagedConnectorRow>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == connectorId, ct), ct).ConfigureAwait(false);
            if (savedRow is not null && callerTenant is { } t && savedRow.OwnerTenantId is not null && savedRow.OwnerTenantId != t.ToString("D"))
                throw IdentityAccountContext.Error(PlatformErrors.AuthzDenied);
        }

        var rawIps = input.AllowedInternalIps ?? (savedRow is not null ? OrgConsoleMcpServices.ParseStringArray(savedRow.AllowedInternalIpsJson) : []);
        var (allowedIps, addressPolicy) = ParseAllowedIps(rawIps);

        var rawSpec = input.DraftSpec ?? (savedRow is not null ? HttpApiToMcpEngine.ParseStoredSpec(savedRow.ApiSpecJson) : null);
        var spec = HttpApiToMcpEngine.ValidateAndNormalizeSpec(rawSpec, ConnectorReg.AllowLoopbackHttp, addressPolicy);

        var tool = (spec.Tools ?? []).FirstOrDefault(x => x.Name == input.ToolName.Trim())
            ?? throw Invalid();

        string? downstreamSecret = null;
        if (!string.IsNullOrEmpty(input.DraftSecret) && input.DraftSecret.Trim() != McpConfigParser.MaskPlaceholder)
        {
            downstreamSecret = input.DraftSecret;
        }
        else if (savedRow is not null)
        {
            var existingBundle = await ReadSecretBundleFromRowAsync(savedRow, ct).ConfigureAwait(false);
            existingBundle.TryGetValue("API_AUTH", out downstreamSecret);
        }

        var tempId = "preview-" + Guid.NewGuid().ToString("N")[..12];
        var tempRow = new McpManagedConnectorRow
        {
            Id = tempId,
            DisplayName = "API 转 MCP 在线试调",
            InstallKind = "api_to_mcp",
            DeploymentMode = "direct",
            ResourceUrl = spec.BaseUrl,
            AuthMode = "none",
            AllowedInternalIpsJson = JsonSerializer.Serialize(allowedIps, Json)
        };
        var tempConnector = ConnectorRegistry.BuildManaged(tempRow, ConnectorReg.AllowLoopbackHttp);
        ConnectorReg.UpsertManaged(tempConnector);
        try
        {
            return await HttpApiToMcpEngine.InvokeHttpToolAsync(
                tempConnector, Egress, spec, tool, input.Arguments, downstreamSecret, ct).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            throw Invalid();
        }
        finally
        {
            ConnectorReg.RemoveManaged(tempId);
        }
    }

    internal async Task DeleteMcpServiceAsync(Guid? callerTenant, string actor, string id, CancellationToken ct)
    {
        if (!ConnectorRegistry.IsValidId(id)) throw Missing();
        if (ConnectorReg.IsSeed(id)) throw Conflict();

        string? secretRef = null;
        string? bundleRef = null;
        string installKind = "http";
        await WriteAsync(null, async db =>
        {
            var row = await db.Set<McpManagedConnectorRow>().SingleOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false)
                ?? throw Missing();
            if (callerTenant is { } t && row.OwnerTenantId != t.ToString("D"))
                throw IdentityAccountContext.Error(PlatformErrors.AuthzDenied);
            secretRef = row.SecretRef;
            bundleRef = row.SecretBundleRef;
            installKind = row.InstallKind;
            var snaps = await db.Set<McpToolSnapshotRow>().Where(x => x.ConnectorId == id).ToListAsync(ct).ConfigureAwait(false);
            db.RemoveRange(snaps);

            var syncedPkg = await db.Set<MarketplacePackageRow>()
                .SingleOrDefaultAsync(p => p.Id == id && p.PrimaryKind == "connector" && p.ConnectorId == id && !p.IsBuiltin, ct)
                .ConfigureAwait(false);
            if (syncedPkg is not null)
            {
                var pkgReleases = await db.Set<MarketplaceReleaseRow>().Where(r => r.PackageId == id).ToListAsync(ct).ConfigureAwait(false);
                var pkgPolicies = await db.Set<TenantPluginPolicyRow>().Where(p => p.PackageId == id).ToListAsync(ct).ConfigureAwait(false);
                var pkgInstalls = await db.Set<MemberPluginInstallationRow>().Where(i => i.PackageId == id).ToListAsync(ct).ConfigureAwait(false);
                db.RemoveRange(pkgReleases);
                db.RemoveRange(pkgPolicies);
                db.RemoveRange(pkgInstalls);
                db.Remove(syncedPkg);
            }

            db.Remove(row);
            var audit = await AuditAsync(db, callerTenant?.ToString("D"), actor, "security", "mcp.delete",
                $"移除 MCP 服务：{row.DisplayName} ({id})", null, ct).ConfigureAwait(false);
            Notify(db, audit, "security", "MCP 服务已移除", $"连接器「{row.DisplayName} ({id})」已从目录移除。", "mcp-services");
            return true;
        }, ct, actor: actor, beforeCommit: () => ConnectorReg.RemoveManaged(id)).ConfigureAwait(false);

        if (ConnectionSvc?.Vault is { HasPlatformVault: true } vault)
        {
            if (secretRef is not null)
                await vault.DeletePlatformSecretAsync(secretRef, ct).ConfigureAwait(false);
            if (bundleRef is not null)
                await vault.DeletePlatformSecretAsync(bundleRef, ct).ConfigureAwait(false);
        }
        if (installKind is "npx" or "uvx")
        {
            await RunnerClient.TryRemoveAsync(id, ct).ConfigureAwait(false);
        }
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
        if (connector.InstallKind == "api_to_mcp")
        {
            var apiSpec = HttpApiToMcpEngine.ParseStoredSpec(connector.ApiSpecJson);
            return (HttpApiToMcpEngine.BuildMcpToolPolicies(apiSpec), [], "api_spec");
        }

        var rpc = JsonSerializer.SerializeToUtf8Bytes(new
        {
            jsonrpc = "2.0",
            id = "probe-tools-1",
            method = "tools/list",
            @params = new { }
        });

        if (connector.InstallKind is "npx" or "uvx")
        {
            var storedCfg = McpConfigParser.ParseStoredConfig(connector.ConfigJson);
            var bundle = ConnectionSvc is { } svc
                ? await svc.ResolveSecretBundleAsync(connector, ct).ConfigureAwait(false)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            var stdioEnv = McpConfigParser.ResolveStdioEnv(storedCfg, bundle);
            var (_, runnerBody) = await RunnerClient.ForwardRpcAsync(
                connector.Id, connector.InstallKind, connector.DeploymentMode, storedCfg, stdioEnv, rpc, ct).ConfigureAwait(false);
            return ParseRpcToolsResponse(runnerBody, "stdio_runner");
        }

        var httpCfg = McpConfigParser.ParseStoredConfig(connector.ConfigJson);
        var targetUri = connector.ResourceUri;
        Dictionary<string, string>? extraHeaders = null;
        if ((httpCfg.QueryParams is { Count: > 0 } || httpCfg.Headers is { Count: > 0 }) && ConnectionSvc is { } bundleSvc)
        {
            var bundle = await bundleSvc.ResolveSecretBundleAsync(connector, ct).ConfigureAwait(false);
            targetUri = McpConfigParser.BuildOutboundHttpUri(connector.ResourceUri, httpCfg, bundle);
            extraHeaders = McpConfigParser.ResolveOutboundHeaders(httpCfg, bundle);
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, targetUri);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        req.Headers.TryAddWithoutValidation("MCP-Protocol-Version", "2025-06-18");

        if (extraHeaders is { Count: > 0 })
        {
            foreach (var (hk, hv) in extraHeaders)
                req.Headers.TryAddWithoutValidation(hk, hv);
        }

        if (connector.AuthMode == "static_credential" && ConnectionSvc is { } connSvc)
        {
            var secret = await connSvc.ResolveStaticCredentialPlaintextAsync(connector, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(secret))
            {
                var header = string.IsNullOrWhiteSpace(connector.CredentialHeader) ? "Authorization" : connector.CredentialHeader;
                var val = (connector.CredentialPrefix ?? "Bearer ") + secret;
                req.Headers.Remove(header);
                req.Headers.TryAddWithoutValidation(header, val);
            }
        }

        req.Content = new ByteArrayContent(rpc);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        var reply = await Egress.FetchAsync(connector, req, 1024 * 1024, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        if (reply.Status == HttpStatusCode.Unauthorized && connector.AuthMode == "oauth_delegated")
        {
            var metaSvc = context.Plugin.Services.GetService<ConnectorMetadataService>();
            if (metaSvc is not null) _ = await metaSvc.GetAsync(connector, ct).ConfigureAwait(false);
            return ([], [], "oauth_metadata_verified");
        }
        if ((int)reply.Status is < 200 or >= 300)
            throw IdentityAccountContext.Error(PlatformErrors.BadGateway);

        return ParseRpcToolsResponse(reply.Body, "live_rpc");
    }

    private static (List<McpToolPolicyView> Tools, List<McpUiResourceView> UiResources, string Mode) ParseRpcToolsResponse(byte[] body, string mode)
    {
        var text = Encoding.UTF8.GetString(body);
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
        return (tools, uiResources, mode);

        static string[] ReadStrings(JsonElement obj, string prop) =>
            obj.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array
                ? [.. arr.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0)]
                : [];
    }

    private static (List<string> Ips, ConnectorAddressPolicy Policy) ParseAllowedIps(IReadOnlyList<string>? rawList)
    {
        var allowedIps = new List<string>();
        var parsedAddresses = new List<IPAddress>();
        foreach (var rawIp in rawList ?? [])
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
        return (allowedIps, new ConnectorAddressPolicy(parsedAddresses));
    }

    private OrgConsoleMcpServices.StoredOAuthConfig ValidateOAuthInput(McpServiceInput input, ConnectorAddressPolicy addressPolicy)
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
        return new OrgConsoleMcpServices.StoredOAuthConfig(oauthIssuer, clientId, method, scopes);
    }

    private static string DeriveIdFromName(string displayName, string prefix)
    {
        var normalized = McpConfigParser.NormalizeConnectorId(displayName);
        if (ConnectorRegistry.IsValidId(normalized) && normalized.Length >= 3)
            return normalized;
        return $"{prefix}-{Guid.NewGuid().ToString("N")[..8]}";
    }

    private async Task<Dictionary<string, string>> ReadSecretBundleFromRowAsync(McpManagedConnectorRow? row, CancellationToken ct)
    {
        if (row is null) return new Dictionary<string, string>(StringComparer.Ordinal);
        string? rawJson = null;
        if (!string.IsNullOrEmpty(row.SecretBundleRef) && ConnectionSvc?.Vault is { HasPlatformVault: true } vault)
        {
            using var secret = await vault.ResolvePlatformSecretAsync(row.SecretBundleRef, ct).ConfigureAwait(false);
            if (secret is not null)
                rawJson = Encoding.UTF8.GetString(secret.Bytes.Span);
        }
        else if (!string.IsNullOrEmpty(row.ProtectedSecretBundle) &&
                 context.Plugin.Services.GetService<IDataProtectionProvider>() is { } protection)
        {
            try
            {
                rawJson = protection.CreateProtector("Kun.Identity.McpConnectorBundle." + row.Id).Unprotect(row.ProtectedSecretBundle);
            }
            catch (Exception)
            {
                rawJson = null;
            }
        }
        if (string.IsNullOrWhiteSpace(rawJson))
            return new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(rawJson, Json)
                   ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private async Task WriteSecretBundleToRowAsync(McpManagedConnectorRow row, Dictionary<string, string> bundle, CancellationToken ct)
    {
        if (bundle.Count == 0)
        {
            if (!string.IsNullOrEmpty(row.SecretBundleRef) && ConnectionSvc?.Vault is { HasPlatformVault: true } cleanVault)
                await cleanVault.DeletePlatformSecretAsync(row.SecretBundleRef, ct).ConfigureAwait(false);
            row.SecretBundleRef = null;
            row.ProtectedSecretBundle = null;
            return;
        }

        var serialized = JsonSerializer.Serialize(bundle, Json);
        if (ConnectionSvc?.Vault is { HasPlatformVault: true } vault)
        {
            var targetRef = ConnectionSecretVault.BuildPlatformConnectorSecretRef(row.Id, "secret-bundle");
            row.SecretBundleRef = await vault.WritePlatformSecretAsync(targetRef, serialized, ct).ConfigureAwait(false);
            row.ProtectedSecretBundle = null;
        }
        else if (context.Plugin.Services.GetService<IDataProtectionProvider>() is { } protection)
        {
            row.ProtectedSecretBundle = protection.CreateProtector("Kun.Identity.McpConnectorBundle." + row.Id).Protect(serialized);
            row.SecretBundleRef = null;
        }
        else
        {
            throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
        }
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

    private async Task UpsertConnectorMarketplaceEntryAsync(
        IdentityDbContext db,
        McpManagedConnectorRow connector,
        McpServiceInput input,
        Guid? callerTenant,
        string actor,
        CancellationToken ct)
    {
        await EnsureMarketplaceSeededInDbAsync(db, ct).ConfigureAwait(false);
        var pkg = await db.Set<MarketplacePackageRow>().SingleOrDefaultAsync(x => x.Id == connector.Id, ct).ConfigureAwait(false);
        var isNew = pkg is null;
        var sourceId = connector.Origin == "official" ? "official" : (connector.Origin == "community" ? "community-curated" : "enterprise-private");
        pkg ??= new MarketplacePackageRow
        {
            Id = connector.Id,
            SourceId = sourceId,
            OwnerTenantId = callerTenant?.ToString("D"),
            PrimaryKind = "connector",
            CreatedAt = context.Now
        };
        pkg.OriginBadge = connector.Origin;
        pkg.DisplayName = connector.DisplayName;
        var (_, knownSummary, knownColor, knownCategory, knownTags, knownPublisher) =
            ResolveKnownConnectorProfile(connector.Id, connector.ResourceUrl, connector.InstallKind);
        pkg.Summary = string.IsNullOrEmpty(connector.Summary) ? knownSummary : connector.Summary;
        pkg.Description = pkg.Summary;
        pkg.BrandColor = !string.IsNullOrWhiteSpace(input.BrandColor)
            ? NormalizeBrandColor(input.BrandColor, connector.Origin)
            : knownColor;
        pkg.Category = NormalizeCategorySlug(input.Category, knownCategory);
        var normalizedTags = NormalizePluginTags(input.Tags, knownTags);
        pkg.TagsJson = JsonSerializer.Serialize(normalizedTags, Json);
        pkg.Publisher = !string.IsNullOrWhiteSpace(input.Publisher)
            ? Required(input.Publisher, 64)
            : (connector.Origin == "official" ? "DSH Market" : knownPublisher);
        pkg.ConnectorId = connector.Id;
        pkg.Verified = true;
        pkg.LatestVersion = "1.0.0";
        pkg.Status = "listed";
        pkg.Revision += 1;
        pkg.UpdatedAt = context.Now;
        if (isNew) db.Add(pkg);

        var hasRelease = await db.Set<MarketplaceReleaseRow>().AnyAsync(r => r.PackageId == connector.Id, ct).ConfigureAwait(false);
        if (!hasRelease)
        {
            var egressList = Uri.TryCreate(connector.ResourceUrl, UriKind.Absolute, out var u) && !u.IdnHost.EndsWith(".qian.internal", StringComparison.Ordinal)
                ? new[] { u.IdnHost.ToLowerInvariant() }
                : Array.Empty<string>();
            var surfaces = new MarketplacePackageSurfacesView([], [connector.Id], [], ["mcp:outbound"], egressList, false);
            db.Add(new MarketplaceReleaseRow
            {
                Id = Guid.CreateVersion7(),
                PackageId = connector.Id,
                Version = "1.0.0",
                ArtifactDigest = "sha256:" + Hash($"connector:{connector.Id}:1.0.0:{connector.ResourceUrl}"),
                TrustLevel = connector.Origin == "official" ? "verified_official" : "verified_enterprise",
                SurfacesJson = JsonSerializer.Serialize(surfaces, Json),
                ScanReportJson = "{}",
                FilesJson = "[]",
                CreatedBy = actor,
                CreatedAt = context.Now
            });
        }

        if (input.AutoEnableForTenant && callerTenant is { } tenantGuid)
        {
            var tenantKey = tenantGuid.ToString("D");
            var deliveryMode = (input.DeliveryMode ?? "catalog_optional").Trim().ToLowerInvariant();
            if (deliveryMode is not ("mandatory_push" or "catalog_optional")) deliveryMode = "catalog_optional";
            var scopeMode = (input.ScopeMode ?? "all_members").Trim().ToLowerInvariant();
            if (scopeMode is not ("all_members" or "scoped")) scopeMode = "all_members";
            var allowedOrgs = (input.AllowedOrgIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
            var allowedRoles = (input.AllowedRoleIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
            if (scopeMode == "scoped" && allowedOrgs.Length == 0 && allowedRoles.Length == 0)
                scopeMode = "all_members";

            var policy = await db.Set<TenantPluginPolicyRow>()
                .SingleOrDefaultAsync(p => p.TenantId == tenantKey && p.PackageId == connector.Id, ct)
                .ConfigureAwait(false);
            if (policy is null)
            {
                policy = new TenantPluginPolicyRow
                {
                    TenantId = tenantKey,
                    PackageId = connector.Id,
                    Revision = 1
                };
                db.Add(policy);
            }
            else
            {
                policy.Revision += 1;
            }
            policy.Enabled = true;
            policy.DeliveryMode = deliveryMode;
            policy.ScopeMode = scopeMode;
            policy.AllowedOrgIdsJson = JsonSerializer.Serialize(allowedOrgs, Json);
            policy.IncludeSubOrgs = input.IncludeSubOrgs;
            policy.AllowedRoleIdsJson = JsonSerializer.Serialize(allowedRoles, Json);
            policy.UpdatedAt = context.Now;
        }
    }
}
