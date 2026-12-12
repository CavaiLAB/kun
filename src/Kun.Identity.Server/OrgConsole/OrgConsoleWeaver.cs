using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server;

internal sealed record WeaverSyncSummaryView(
    int Subcompanies,
    int Departments,
    int Positions,
    int ActiveMembers,
    int DisabledMembers,
    int SkippedOffboarded,
    int PreboundIdentities,
    string? ErrorMessage = null);

internal sealed record WeaverMappedCountsView(
    int Subcompanies,
    int Departments,
    int Positions,
    int Members);

internal sealed record WeaverConnectorView(
    string TenantId,
    string TenantCode,
    string SpaceName,
    bool Enabled,
    string DisplayName,
    string BaseUrl,
    bool AllowHttp,
    IReadOnlyList<string> AllowedInternalIps,
    bool DirectorySyncEnabled,
    string? SyncAppId,
    bool HasSyncRegistration,
    string SubcompanyPath,
    string DepartmentPath,
    string JobTitlePath,
    string UserPath,
    string AccountMatchRule,
    int AutoSyncIntervalMinutes,
    DateTimeOffset? LastSyncedAt,
    string LastSyncStatus,
    WeaverSyncSummaryView? LastSyncSummary,
    bool SsoEnabled,
    string SsoMode,
    string? SsoClientId,
    bool HasSsoSecret,
    string AuthorizePath,
    string TokenPath,
    string ProfilePath,
    string SubjectField,
    string CallbackUri,
    WeaverMappedCountsView MappedCounts,
    long Revision,
    DateTimeOffset? UpdatedAt);

internal sealed record WeaverConnectorInput(
    long? Revision,
    bool Enabled,
    string? DisplayName,
    string? BaseUrl,
    bool AllowHttp,
    IReadOnlyList<string>? AllowedInternalIps,
    bool DirectorySyncEnabled,
    string? SyncAppId,
    string? Spk,
    string? Secrit,
    bool ClearSyncRegistration,
    string? SubcompanyPath,
    string? DepartmentPath,
    string? JobTitlePath,
    string? UserPath,
    string? AccountMatchRule,
    int? AutoSyncIntervalMinutes,
    bool SsoEnabled,
    string? SsoMode,
    string? SsoClientId,
    string? SsoClientSecret,
    bool ClearSsoSecret,
    string? AuthorizePath,
    string? TokenPath,
    string? ProfilePath,
    string? SubjectField)
{
    public override string ToString() => nameof(WeaverConnectorInput);
}

internal sealed partial class OrgConsoleService
{
    internal WeaverConnectorRuntime? WeaverRuntime { get; set; }

    private string WeaverCallbackUri(string? requestOrigin)
    {
        var origin = !string.IsNullOrWhiteSpace(requestOrigin)
            ? requestOrigin.TrimEnd('/')
            : context.Options.Issuer.AbsoluteUri.TrimEnd('/');
        return origin + ConnectorManifest.CallbackPath(WeaverE9Client.ConnectorId);
    }

    internal Task<WeaverConnectorView> GetWeaverConnectorAsync(Guid tenant, string? requestOrigin, CancellationToken ct) =>
        ReadAsync(tenant, async db =>
        {
            var key = tenant.ToString("D");
            var space = await db.Set<OrgSpaceRow>().AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == key, ct).ConfigureAwait(false);
            var row = await db.Set<WeaverConnectorConfigRow>().AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == key, ct).ConfigureAwait(false);
            var counts = await ReadWeaverMappedCountsAsync(db, key, ct).ConfigureAwait(false);
            return ToWeaverView(key, space?.Code ?? "", space?.Name ?? "", row, counts, WeaverCallbackUri(requestOrigin));
        }, ct);

    internal async Task<WeaverConnectorView> SaveWeaverConnectorAsync(
        Guid tenant, string actor, WeaverConnectorInput input, string? requestOrigin, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var key = tenant.ToString("D");
        var displayName = string.IsNullOrWhiteSpace(input.DisplayName) ? "泛微 OA" : Required(input.DisplayName, 64);
        var (allowedIps, policy) = WeaverE9Client.ParseAllowedIps(input.AllowedInternalIps);

        var rawBaseUrl = input.BaseUrl?.Trim().TrimEnd('/') ?? "";
        if ((input.Enabled || !string.IsNullOrEmpty(rawBaseUrl)) &&
            !WeaverE9Client.TryValidateBaseUrl(rawBaseUrl, input.AllowHttp, context.Options.AllowLoopbackHttp, policy, out _))
        {
            throw new ErrorException(new Error(PlatformErrors.InputInvalid)
            {
                Errors = [new FieldError(PlatformErrors.ValueNotAllowed, "#/baseUrl")]
            });
        }

        var subPath = WeaverE9Client.NormalizeRelativePath(input.SubcompanyPath, "/api/hrm/resful/getHrmsubcompanyWithPage", "#/subcompanyPath");
        var deptPath = WeaverE9Client.NormalizeRelativePath(input.DepartmentPath, "/api/hrm/resful/getHrmdepartmentWithPage", "#/departmentPath");
        var jobPath = WeaverE9Client.NormalizeRelativePath(input.JobTitlePath, "/api/hrm/resful/getHrmJobtitleInfoWithPage", "#/jobTitlePath");
        var userPath = WeaverE9Client.NormalizeRelativePath(input.UserPath, "/api/hrm/resful/getHrmUserInfoWithPage", "#/userPath");

        var matchRule = (input.AccountMatchRule?.Trim().ToLowerInvariant() ?? "loginid") switch
        {
            "loginid" => "loginid",
            "workcode" => "workcode",
            "email" => "email",
            _ => throw new ErrorException(new Error(PlatformErrors.InputInvalid) { Errors = [new FieldError(PlatformErrors.ValueNotAllowed, "#/accountMatchRule")] })
        };

        var autoInterval = input.AutoSyncIntervalMinutes ?? 0;
        if (autoInterval != 0 && autoInterval is < 15 or > 1440)
            throw new ErrorException(new Error(PlatformErrors.InputInvalid) { Errors = [new FieldError(PlatformErrors.OutOfRange, "#/autoSyncIntervalMinutes")] });

        var ssoMode = (input.SsoMode?.Trim().ToLowerInvariant() ?? "oauth2") switch
        {
            "oauth2" => "oauth2",
            "e9_token" => "e9_token",
            _ => throw new ErrorException(new Error(PlatformErrors.InputInvalid) { Errors = [new FieldError(PlatformErrors.ValueNotAllowed, "#/ssoMode")] })
        };

        var defaultAuthorize = ssoMode == "e9_token" ? "/wui/index.html" : "/papi/sso/oauth2.0/authorize";
        var defaultToken = ssoMode == "e9_token" ? "/ssologin/checkToken" : "/papi/sso/oauth2.0/accessToken";
        var authPath = WeaverE9Client.NormalizeRelativePath(input.AuthorizePath, defaultAuthorize, "#/authorizePath");
        var tokPath = WeaverE9Client.NormalizeRelativePath(input.TokenPath, defaultToken, "#/tokenPath");
        var profPath = WeaverE9Client.NormalizeRelativePath(input.ProfilePath, "/papi/sso/oauth2.0/profile", "#/profilePath");

        var subjectField = (input.SubjectField?.Trim().ToLowerInvariant() ?? "loginid") switch
        {
            "loginid" => "loginid",
            "userid" => "userid",
            "workcode" => "workcode",
            _ => throw new ErrorException(new Error(PlatformErrors.InputInvalid) { Errors = [new FieldError(PlatformErrors.ValueNotAllowed, "#/subjectField")] })
        };

        var syncAppId = string.IsNullOrWhiteSpace(input.SyncAppId) ? null : Required(input.SyncAppId, 128);
        var ssoClientId = string.IsNullOrWhiteSpace(input.SsoClientId) ? null : Required(input.SsoClientId, 256);

        if (input.Enabled && input.DirectorySyncEnabled && syncAppId is null)
            throw new ErrorException(new Error(PlatformErrors.InputInvalid) { Errors = [new FieldError(PlatformErrors.Required, "#/syncAppId")] });

        if (input.Enabled && input.SsoEnabled && ssoClientId is null)
            throw new ErrorException(new Error(PlatformErrors.InputInvalid) { Errors = [new FieldError(PlatformErrors.Required, "#/ssoClientId")] });

        WeaverConnectorConfigRow? savedRow = null;
        await WriteAsync(tenant, async db =>
        {
            var row = await db.Set<WeaverConnectorConfigRow>().SingleOrDefaultAsync(x => x.TenantId == key, ct).ConfigureAwait(false);
            if (row is null)
            {
                row = new WeaverConnectorConfigRow { TenantId = key };
                db.Add(row);
            }
            else if (input.Revision is { } rev && rev != row.Revision)
            {
                throw Conflict();
            }

            var endpointOrAppChanged = !string.Equals(row.BaseUrl, rawBaseUrl, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(row.SyncAppId, syncAppId, StringComparison.Ordinal);

            row.Enabled = input.Enabled;
            row.DisplayName = displayName;
            row.BaseUrl = rawBaseUrl;
            row.AllowHttp = input.AllowHttp;
            row.AllowedInternalIpsJson = JsonSerializer.Serialize(allowedIps, Json);
            row.DirectorySyncEnabled = input.DirectorySyncEnabled;
            row.SyncAppId = syncAppId;
            row.SubcompanyPath = subPath;
            row.DepartmentPath = deptPath;
            row.JobTitlePath = jobPath;
            row.UserPath = userPath;
            row.AccountMatchRule = matchRule;
            row.AutoSyncIntervalMinutes = autoInterval;
            row.SsoEnabled = input.SsoEnabled;
            row.SsoMode = ssoMode;
            row.SsoClientId = ssoClientId;
            row.AuthorizePath = authPath;
            row.TokenPath = tokPath;
            row.ProfilePath = profPath;
            row.SubjectField = subjectField;

            if (input.ClearSyncRegistration || endpointOrAppChanged || syncAppId is null)
            {
                row.ProtectedSyncBundle = null;
                row.HasSyncRegistration = false;
                WeaverE9Client.InvalidateToken(key);
            }

            if (!string.IsNullOrWhiteSpace(input.Spk) && !string.IsNullOrWhiteSpace(input.Secrit))
            {
                var bundle = new WeaverSyncSecretBundle(input.Spk.Trim(), input.Secrit.Trim(), context.Now);
                row.ProtectedSyncBundle = ProtectSyncBundle(key, bundle);
                row.HasSyncRegistration = true;
                WeaverE9Client.InvalidateToken(key);
            }

            if (input.ClearSsoSecret)
            {
                row.ProtectedSsoSecret = null;
                row.HasSsoSecret = false;
            }
            if (!string.IsNullOrWhiteSpace(input.SsoClientSecret))
            {
                row.ProtectedSsoSecret = ProtectSsoSecret(key, input.SsoClientSecret.Trim());
                row.HasSsoSecret = true;
            }

            row.Revision++;
            row.UpdatedAt = context.Now;
            savedRow = row;

            await AuditAsync(db, key, actor, "integration", "weaver.config_saved", "保存泛微 E9 连接器配置", tenant, ct).ConfigureAwait(false);
            return true;
        }, ct, actor).ConfigureAwait(false);

        WeaverRuntime?.ApplyRegistration(savedRow);
        return await GetWeaverConnectorAsync(tenant, requestOrigin, ct).ConfigureAwait(false);
    }

    internal async Task<object> RegisterWeaverConnectorAsync(Guid tenant, string actor, string? requestOrigin, CancellationToken ct)
    {
        var key = tenant.ToString("D");
        var row = await ReadAsync(tenant, db => db.Set<WeaverConnectorConfigRow>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == key, ct), ct).ConfigureAwait(false) ?? throw Missing();

        if (string.IsNullOrWhiteSpace(row.BaseUrl) || string.IsNullOrWhiteSpace(row.SyncAppId))
            throw Invalid();

        var (_, policy) = WeaverE9Client.ParseAllowedIps(DeserializeStringArray(row.AllowedInternalIpsJson));
        if (!WeaverE9Client.TryValidateBaseUrl(row.BaseUrl, row.AllowHttp, context.Options.AllowLoopbackHttp, policy, out var baseUri))
            throw Invalid();

        using var http = WeaverE9Client.CreateHttpClient(context.Options.AllowLoopbackHttp, policy);
        var reg = await WeaverE9Client.RegisterAsync(http, baseUri, row.SyncAppId.Trim(), ct).ConfigureAwait(false);
        if (!reg.Ok || reg.Spk is null || reg.Secrit is null)
        {
            return new
            {
                ok = false,
                message = reg.Message,
                connector = await GetWeaverConnectorAsync(tenant, requestOrigin, ct).ConfigureAwait(false)
            };
        }

        var bundle = new WeaverSyncSecretBundle(reg.Spk, reg.Secrit, context.Now);
        await WriteAsync(tenant, async db =>
        {
            var stored = await db.Set<WeaverConnectorConfigRow>().SingleAsync(x => x.TenantId == key, ct).ConfigureAwait(false);
            stored.ProtectedSyncBundle = ProtectSyncBundle(key, bundle);
            stored.HasSyncRegistration = true;
            stored.Revision++;
            stored.UpdatedAt = context.Now;
            WeaverE9Client.InvalidateToken(key);
            await AuditAsync(db, key, actor, "integration", "weaver.registered", "完成泛微 E9 RSA 许可证注册握手", tenant, ct).ConfigureAwait(false);
            return true;
        }, ct, actor).ConfigureAwait(false);

        return new
        {
            ok = true,
            message = reg.Message,
            connector = await GetWeaverConnectorAsync(tenant, requestOrigin, ct).ConfigureAwait(false)
        };
    }

    internal async Task<WeaverProbeResult> ProbeWeaverConnectorAsync(Guid tenant, CancellationToken ct)
    {
        var key = tenant.ToString("D");
        var row = await ReadAsync(tenant, db => db.Set<WeaverConnectorConfigRow>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == key, ct), ct).ConfigureAwait(false) ?? throw Missing();

        if (string.IsNullOrWhiteSpace(row.BaseUrl) || string.IsNullOrWhiteSpace(row.SyncAppId))
            return new WeaverProbeResult(false, "config", "请先保存泛微 OA 地址与组织同步许可证 APPID");

        var (_, policy) = WeaverE9Client.ParseAllowedIps(DeserializeStringArray(row.AllowedInternalIpsJson));
        if (!WeaverE9Client.TryValidateBaseUrl(row.BaseUrl, row.AllowHttp, context.Options.AllowLoopbackHttp, policy, out var baseUri))
            return new WeaverProbeResult(false, "config", "泛微 OA 地址未通过出网协议或内网放行白名单核对");

        var bundle = UnprotectSyncBundle(key, row.ProtectedSyncBundle);
        try
        {
            using var http = WeaverE9Client.CreateHttpClient(context.Options.AllowLoopbackHttp, policy);
            return await WeaverE9Client.ProbeDirectoryAsync(
                http, $"{key}:{row.Revision}", baseUri, row.SyncAppId.Trim(), bundle, row.SubcompanyPath, context.Clock, ct).ConfigureAwait(false);
        }
        catch (ErrorException ee) when (ee.Error.Code == IdentityErrors.ConnectionAddressNotAllowed)
        {
            return new WeaverProbeResult(false, "network", "目标泛微地址属于内网或受保护网段，请在连接器的内网 IP 白名单中显式放行");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new WeaverProbeResult(false, "network", "无法连接泛微 OA 服务器，请检查地址端口与网络可达性");
        }
    }

    internal async Task<object> SyncWeaverDirectoryAsync(Guid tenant, string actor, string? requestOrigin, CancellationToken ct)
    {
        var summary = await SyncWeaverDirectoryCoreAsync(tenant, actor, ct).ConfigureAwait(false);
        return new
        {
            ok = summary.ErrorMessage is null,
            summary,
            connector = await GetWeaverConnectorAsync(tenant, requestOrigin, ct).ConfigureAwait(false)
        };
    }

    internal Task<WeaverSyncSummaryView> SyncWeaverDirectoryAsync(Guid tenant, string actor, CancellationToken ct) =>
        SyncWeaverDirectoryCoreAsync(tenant, actor, ct);

    private async Task<WeaverSyncSummaryView> SyncWeaverDirectoryCoreAsync(Guid tenant, string actor, CancellationToken ct)
    {
        var key = tenant.ToString("D");
        var row = await ReadAsync(tenant, db => db.Set<WeaverConnectorConfigRow>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == key, ct), ct).ConfigureAwait(false) ?? throw Missing();

        if (string.IsNullOrWhiteSpace(row.BaseUrl) || string.IsNullOrWhiteSpace(row.SyncAppId))
            throw Invalid();

        var (_, policy) = WeaverE9Client.ParseAllowedIps(DeserializeStringArray(row.AllowedInternalIpsJson));
        if (!WeaverE9Client.TryValidateBaseUrl(row.BaseUrl, row.AllowHttp, context.Options.AllowLoopbackHttp, policy, out var baseUri))
            throw Invalid();

        WeaverDirectorySnapshot snapshot;
        try
        {
            using var http = WeaverE9Client.CreateHttpClient(context.Options.AllowLoopbackHttp, policy);
            var bundle = UnprotectSyncBundle(key, row.ProtectedSyncBundle);
            if (bundle is null)
            {
                var reg = await WeaverE9Client.RegisterAsync(http, baseUri, row.SyncAppId.Trim(), ct).ConfigureAwait(false);
                if (!reg.Ok || reg.Spk is null || reg.Secrit is null)
                    throw new InvalidOperationException(reg.Message);

                bundle = new WeaverSyncSecretBundle(reg.Spk, reg.Secrit, context.Now);
                await WriteAsync(tenant, async db =>
                {
                    var stored = await db.Set<WeaverConnectorConfigRow>().SingleAsync(x => x.TenantId == key, ct).ConfigureAwait(false);
                    stored.ProtectedSyncBundle = ProtectSyncBundle(key, bundle);
                    stored.HasSyncRegistration = true;
                    stored.Revision++;
                    stored.UpdatedAt = context.Now;
                    return true;
                }, ct, actor).ConfigureAwait(false);
            }

            snapshot = await WeaverE9Client.PullDirectoryAsync(
                http, $"{key}:{row.Revision}", baseUri, row.SyncAppId.Trim(), bundle,
                row.SubcompanyPath, row.DepartmentPath, row.JobTitlePath, row.UserPath,
                context.Clock, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var errText = ex is InvalidOperationException ioe
                ? (WeaverE9Client.SanitizeMessage(ioe.Message) ?? "泛微接口同步失败")
                : ex is ErrorException ee && ee.Error.Code == IdentityErrors.ConnectionAddressNotAllowed
                    ? "目标泛微地址未在内网 IP 白名单中放行"
                    : "连接泛微 OA 拉取目录失败";

            var failSummary = new WeaverSyncSummaryView(0, 0, 0, 0, 0, 0, 0, errText);
            await WriteAsync(tenant, async db =>
            {
                var stored = await db.Set<WeaverConnectorConfigRow>().SingleOrDefaultAsync(x => x.TenantId == key, ct).ConfigureAwait(false);
                if (stored is not null)
                {
                    stored.LastSyncedAt = context.Now;
                    stored.LastSyncStatus = "failed";
                    stored.LastSyncSummaryJson = JsonSerializer.Serialize(failSummary, Json);
                    stored.Revision++;
                    stored.UpdatedAt = context.Now;
                }
                return true;
            }, ct, actor).ConfigureAwait(false);
            return failSummary;
        }

        var revokedAnySession = false;
        var summary = await DirectoryWriteAsync(tenant, actor, async (db, events) =>
        {
            var now = context.Now;
            var allOrgs = await db.Set<OrganizationRow>().ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
            var root = allOrgs.Values.FirstOrDefault(x => x.ParentId == null) ?? throw Missing();
            var orgMetas = await db.Set<OrgNodeMetaRow>().Where(x => x.TenantId == key).ToDictionaryAsync(x => x.OrganizationId, ct).ConfigureAwait(false);
            var usedOrgCodes = orgMetas.Values.Select(x => x.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var allPositions = await db.Set<PositionRow>().ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
            var posMetas = await db.Set<OrgPositionMetaRow>().Where(x => x.TenantId == key).ToDictionaryAsync(x => x.PositionId, ct).ConfigureAwait(false);
            var usedPosCodes = posMetas.Values.Select(x => x.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var mappings = await db.Set<OrgExternalMappingRow>()
                .Where(x => x.TenantId == key && x.ConnectorId == WeaverE9Client.ConnectorId)
                .ToListAsync(ct).ConfigureAwait(false);
            var mapLookup = mappings.ToDictionary(x => (x.EntityType, x.ExternalId), x => x);

            void UpsertMapping(string entityType, string externalId, Guid localId, string? externalCode)
            {
                if (mapLookup.TryGetValue((entityType, externalId), out var existingMap))
                {
                    existingMap.LocalId = localId;
                    existingMap.ExternalCode = externalCode;
                    existingMap.LastSyncedAt = now;
                }
                else
                {
                    var createdMap = new OrgExternalMappingRow
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = key,
                        ConnectorId = WeaverE9Client.ConnectorId,
                        EntityType = entityType,
                        ExternalId = externalId,
                        LocalId = localId,
                        ExternalCode = externalCode,
                        LastSyncedAt = now
                    };
                    db.Add(createdMap);
                    mapLookup[(entityType, externalId)] = createdMap;
                }
            }

            PositionRow EnsureDefaultPosition(OrganizationRow org)
            {
                var existingDefault = allPositions.Values.FirstOrDefault(p => p.OrganizationId == org.Id && p.IsDefault);
                if (existingDefault is not null) return existingDefault;

                var posCode = AllocateUniqueCode("pos.default." + org.Id.ToString("N")[..8], usedPosCodes);
                var def = new PositionRow
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = key,
                    Name = "默认成员岗",
                    OrganizationId = org.Id,
                    Path = NodePath(null, Guid.Empty),
                    Depth = 1,
                    IsDefault = true,
                    IsResponsible = false
                };
                def.Path = NodePath(null, def.Id);
                db.Add(def);
                allPositions[def.Id] = def;
                var meta = new OrgPositionMetaRow { PositionId = def.Id, TenantId = key, Code = posCode, SortOrder = 0 };
                db.Add(meta);
                posMetas[def.Id] = meta;
                return def;
            }

            OrganizationRow UpsertOrgNode(string entityType, string externalId, string rawName, string rawCode,
                OrganizationRow parent, string desiredChildType, int sortOrder, bool canceled)
            {
                var cleanName = TruncateClean(rawName, 100);
                var effectiveType = AllowsOrganizationType(parent.TypeCode, desiredChildType) ? desiredChildType : "dept";
                OrganizationRow? org = null;
                if (mapLookup.TryGetValue((entityType, externalId), out var mapped) && allOrgs.TryGetValue(mapped.LocalId, out var foundOrg))
                    org = foundOrg;

                var status = canceled ? "disabled" : "active";
                if (org is null)
                {
                    var orgCode = AllocateUniqueCode(SanitizeCode(rawCode, "weaver." + entityType + "." + externalId), usedOrgCodes);
                    var id = Guid.CreateVersion7();
                    org = new OrganizationRow
                    {
                        Id = id,
                        TenantId = key,
                        Name = cleanName,
                        TypeCode = effectiveType,
                        ParentId = parent.Id,
                        Depth = parent.Depth + 1,
                        Path = NodePath(parent.Path, id)
                    };
                    db.Add(org);
                    allOrgs[org.Id] = org;
                    var meta = new OrgNodeMetaRow
                    {
                        OrganizationId = org.Id,
                        TenantId = key,
                        Code = orgCode,
                        SortOrder = sortOrder,
                        Status = status
                    };
                    db.Add(meta);
                    orgMetas[org.Id] = meta;
                    EnsureDefaultPosition(org);
                    events.Add(rev => new DirectoryOrganizationCreatedEvent(rev, org.Id, org.ParentId, org.TypeCode, org.Path, org.Depth));
                }
                else if (org.Id != root.Id)
                {
                    var changed = org.Name != cleanName || org.ParentId != parent.Id || org.TypeCode != effectiveType;
                    org.Name = cleanName;
                    if (org.ParentId != parent.Id && !parent.Path.StartsWith(org.Path, StringComparison.Ordinal))
                    {
                        var oldPath = org.Path;
                        var newPath = NodePath(parent.Path, org.Id);
                        var depthDelta = (parent.Depth + 1) - org.Depth;
                        org.ParentId = parent.Id;
                        foreach (var descendant in allOrgs.Values.Where(o => o.Path.StartsWith(oldPath, StringComparison.Ordinal)))
                        {
                            descendant.Path = newPath + descendant.Path[oldPath.Length..];
                            descendant.Depth += depthDelta;
                        }
                    }
                    org.TypeCode = effectiveType;
                    if (orgMetas.TryGetValue(org.Id, out var meta))
                    {
                        meta.SortOrder = sortOrder;
                        meta.Status = status;
                    }
                    if (changed)
                        events.Add(rev => new DirectoryOrganizationUpdatedEvent(rev, org.Id, org.ParentId, org.TypeCode, org.Path, org.Depth, org.ManagerMembershipId, org.ResponsiblePositionId));
                }

                UpsertMapping(entityType, externalId, org.Id, rawCode);
                return org;
            }

            // 1. 同步分部（按父子拓扑展开）
            var subById = snapshot.Subcompanies.ToDictionary(x => x.Id, StringComparer.Ordinal);
            var syncedSubs = new Dictionary<string, OrganizationRow>(StringComparer.Ordinal);
            foreach (var sub in OrderHierarchy(snapshot.Subcompanies, x => x.Id, x => x.ParentSubcompanyId))
            {
                var parentOrg = sub.ParentSubcompanyId is { } pid && syncedSubs.TryGetValue(pid, out var pSub) ? pSub : root;
                var synced = UpsertOrgNode("subcompany", sub.Id, sub.Name, sub.Code, parentOrg, "sub", sub.SortOrder, sub.Canceled);
                syncedSubs[sub.Id] = synced;
            }

            // 2. 同步部门（上级部门优先，否则挂载分部，否则挂载根组织）
            var syncedDepts = new Dictionary<string, OrganizationRow>(StringComparer.Ordinal);
            foreach (var dept in OrderHierarchy(snapshot.Departments, x => x.Id, x => x.ParentDepartmentId))
            {
                OrganizationRow parentOrg = root;
                if (dept.ParentDepartmentId is { } pd && syncedDepts.TryGetValue(pd, out var parentDept))
                    parentOrg = parentDept;
                else if (dept.SubcompanyId is { } sc && syncedSubs.TryGetValue(sc, out var parentSub))
                    parentOrg = parentSub;

                var synced = UpsertOrgNode("department", dept.Id, dept.Name, dept.Code, parentOrg, "dept", dept.SortOrder, dept.Canceled);
                syncedDepts[dept.Id] = synced;
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            // 3. 同步岗位（支持按泛微岗位归属部门建岗，并在跨部门共用同一岗位 ID 时按需派生对应部门岗位）
            var jobItemById = snapshot.JobTitles.ToDictionary(x => x.Id, StringComparer.Ordinal);
            PositionRow EnsurePositionForOrg(WeaverJobTitleItem job, OrganizationRow targetOrg, bool isPrimaryMapping)
            {
                var mappingKey = isPrimaryMapping ? job.Id : $"{job.Id}@{targetOrg.Id:N}";
                PositionRow? pos = null;
                if (mapLookup.TryGetValue(("position", mappingKey), out var mappedPos) &&
                    allPositions.TryGetValue(mappedPos.LocalId, out var existingPos) &&
                    existingPos.OrganizationId == targetOrg.Id)
                {
                    pos = existingPos;
                }

                var cleanName = TruncateClean(job.Name, 100);
                if (pos is null)
                {
                    var posCode = AllocateUniqueCode(SanitizeCode(job.Code, "weaver.pos." + job.Id), usedPosCodes);
                    var posId = Guid.CreateVersion7();
                    pos = new PositionRow
                    {
                        Id = posId,
                        TenantId = key,
                        Name = cleanName,
                        OrganizationId = targetOrg.Id,
                        Path = NodePath(null, posId),
                        Depth = 1,
                        IsDefault = false,
                        IsResponsible = false
                    };
                    db.Add(pos);
                    allPositions[pos.Id] = pos;
                    var pMeta = new OrgPositionMetaRow
                    {
                        PositionId = pos.Id,
                        TenantId = key,
                        Code = posCode,
                        SortOrder = 10
                    };
                    db.Add(pMeta);
                    posMetas[pos.Id] = pMeta;
                }
                else
                {
                    pos.Name = cleanName;
                }

                UpsertMapping("position", mappingKey, pos.Id, job.Code);
                return pos;
            }

            var syncedPrimaryPositions = new Dictionary<string, PositionRow>(StringComparer.Ordinal);
            foreach (var job in snapshot.JobTitles)
            {
                var targetOrg = job.DepartmentId is { } jd && syncedDepts.TryGetValue(jd, out var dOrg) ? dOrg : root;
                syncedPrimaryPositions[job.Id] = EnsurePositionForOrg(job, targetOrg, isPrimaryMapping: true);
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            // 4. 同步人员（主账号 + 次账号兼职关系 + 在职/离职状态与外部身份预绑定）
            var secondaryByPrimary = snapshot.Users
                .Where(u => u.IsSecondaryAccount && u.PrimaryUserId is not null)
                .ToLookup(u => u.PrimaryUserId!, StringComparer.Ordinal);
            var primaryUsers = snapshot.Users.Where(u => !u.IsSecondaryAccount).ToArray();

            var rbacRow = await RbacRowAsync(db, key, ct).ConfigureAwait(false);
            var rbac = ParseRbac(rbacRow);
            var spaceMemberRole = rbac.Roles.FirstOrDefault(x => x.Code == "role.space_member");
            var rbacChanged = false;

            var activeMembers = 0;
            var disabledMembers = 0;
            var skippedOffboarded = 0;
            var preboundCount = 0;

            (OrganizationRow Org, PositionRow Pos) ResolveOrgAndPos(WeaverUserItem u)
            {
                OrganizationRow org = root;
                if (u.DepartmentId is { } did && syncedDepts.TryGetValue(did, out var dOrg)) org = dOrg;
                else if (u.SubcompanyId is { } sid && syncedSubs.TryGetValue(sid, out var sOrg)) org = sOrg;

                PositionRow pos;
                if (u.JobTitleId is { } jid && jobItemById.TryGetValue(jid, out var jobItem))
                {
                    if (syncedPrimaryPositions.TryGetValue(jid, out var primaryPos) && primaryPos.OrganizationId == org.Id)
                        pos = primaryPos;
                    else
                        pos = EnsurePositionForOrg(jobItem, org, isPrimaryMapping: false);
                }
                else
                {
                    pos = EnsureDefaultPosition(org);
                }
                return (org, pos);
            }

            foreach (var user in primaryUsers)
            {
                var isActive = user.Status is "0" or "1" or "2" or "3" or "";
                var externalSubject = ResolveUserSubject(user, row.SubjectField);
                var existingMember = await FindMatchingMemberAsync(db, key, mapLookup, user, externalSubject, row.AccountMatchRule, ct).ConfigureAwait(false);

                if (!isActive)
                {
                    if (existingMember is null)
                    {
                        skippedOffboarded++;
                        continue;
                    }
                    if (!existingMember.IsTenantAdministrator && existingMember.Status != AccountStatuses.Disabled)
                    {
                        var priorStatus = existingMember.Status;
                        existingMember.Status = AccountStatuses.Disabled;
                        existingMember.IdentityRevision++;
                        await SessionCenterService.RevokeSessionRowsAsync(
                            db, existingMember.PersonId, null, existingMember.Id, "weaver_offboarded", now, ct).ConfigureAwait(false);
                        events.Add(rev => new DirectoryMemberStatusChangedEvent(
                            rev, existingMember.Id, existingMember.PersonId, existingMember.Status, priorStatus, false, existingMember.IdentityRevision));
                        revokedAnySession = true;
                        disabledMembers++;
                    }
                    UpsertMapping("member", user.Id, existingMember.Id, externalSubject);
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                    continue;
                }

                var cleanDisplayName = TruncateClean(user.FullName, 50);
                var normalizedUsername = BuildCompliantUsername(user.LoginId, user.WorkCode, user.Id);
                var normalizedEmail = IdentifierRules.Normalize(IdentifierKind.Email, user.Email, context.AccountOptions.DefaultPhoneCountryCode);
                var normalizedPhone = IdentifierRules.Normalize(IdentifierKind.Phone, user.Mobile, context.AccountOptions.DefaultPhoneCountryCode);

                MembershipRow member;
                if (existingMember is not null)
                {
                    var person = await IdentityAccountStore.LockPersonAsync(db, existingMember.PersonId, ct).ConfigureAwait(false);
                    person.DisplayName = cleanDisplayName;
                    existingMember.DisplayName = cleanDisplayName;
                    if (existingMember.Status != AccountStatuses.Active)
                    {
                        var prior = existingMember.Status;
                        existingMember.Status = AccountStatuses.Active;
                        existingMember.IdentityRevision++;
                        events.Add(rev => new DirectoryMemberStatusChangedEvent(
                            rev, existingMember.Id, existingMember.PersonId, existingMember.Status, prior, false, existingMember.IdentityRevision));
                    }
                    member = existingMember;
                }
                else
                {
                    var person = await ResolveOrCreatePersonAsync(db, cleanDisplayName, normalizedUsername, normalizedEmail, ct).ConfigureAwait(false);
                    if (person.PlatformAccess || person.Status != AccountStatuses.Active)
                        continue;

                    member = await ProvisionMemberAsync(db, events, tenant, person, cleanDisplayName, normalizedEmail, ct, normalizedUsername).ConfigureAwait(false);
                    if (spaceMemberRole is not null)
                    {
                        Bind(spaceMemberRole, "member", member.Id, member.DisplayName);
                        rbacChanged = true;
                    }
                }

                // 更新扩展档案信息
                var profile = await db.Set<UserProfileRow>().FindAsync([key, member.Id], ct).ConfigureAwait(false);
                if (profile is null)
                    db.Add(profile = new UserProfileRow { MembershipId = member.Id, TenantId = key, Name = cleanDisplayName });
                profile.Name = cleanDisplayName;
                if (normalizedEmail is not null) profile.Email = normalizedEmail;
                if (normalizedPhone is not null) profile.Phone = normalizedPhone;
                else if (!string.IsNullOrWhiteSpace(user.Mobile)) profile.Phone = TruncateClean(user.Mobile, 32);

                var prevExt = ParseProfileExtensions(profile.Extensions);
                var updatedExt = prevExt with
                {
                    Gender = user.Gender is "male" or "female" ? user.Gender : prevExt.Gender,
                    OfficePhone = !string.IsNullOrWhiteSpace(user.Telephone) ? TruncateClean(user.Telephone, 32) : prevExt.OfficePhone,
                    Description = string.IsNullOrWhiteSpace(prevExt.Description) && !string.IsNullOrWhiteSpace(user.WorkCode)
                        ? "泛微工号：" + TruncateClean(user.WorkCode, 64)
                        : prevExt.Description
                };
                profile.Extensions = JsonSerializer.Serialize(updatedExt, Json);

                // 主部门/岗位与次账号兼职关系
                var (primaryOrg, primaryPos) = ResolveOrgAndPos(user);
                var secondaries = secondaryByPrimary[user.Id]
                    .Where(s => s.Status is "0" or "1" or "2" or "3" or "")
                    .Select(ResolveOrgAndPos)
                    .Where(pair => pair.Org.Id != primaryOrg.Id || pair.Pos.Id != primaryPos.Id)
                    .Select(pair => new SecondaryOrgRelation(pair.Org.Id, pair.Pos.Id))
                    .DistinctBy(x => (x.OrganizationId, x.PositionId))
                    .Take(49)
                    .ToArray();

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await SetAssignmentAsync(db, events, tenant, member,
                    new OrgAssignment(primaryOrg.Id, primaryPos.Id, SecondaryRelations: secondaries), ct).ConfigureAwait(false);

                // 预绑定泛微外部身份：后续通过泛微 SSO 登录时直接免确认命中该成员
                if (!string.IsNullOrWhiteSpace(externalSubject))
                {
                    var bound = await EnsureWeaverExternalBindingAsync(db, member, externalSubject, now.UtcDateTime, ct).ConfigureAwait(false);
                    if (bound) preboundCount++;
                }

                UpsertMapping("member", user.Id, member.Id, externalSubject);
                activeMembers++;
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            if (rbacChanged)
            {
                rbacRow.Revision++;
                rbacRow.Document = JsonSerializer.Serialize(rbac, Json);
            }

            var syncSummary = new WeaverSyncSummaryView(
                Subcompanies: syncedSubs.Count,
                Departments: syncedDepts.Count,
                Positions: snapshot.JobTitles.Count,
                ActiveMembers: activeMembers,
                DisabledMembers: disabledMembers,
                SkippedOffboarded: skippedOffboarded,
                PreboundIdentities: preboundCount);

            var cfgRow = await db.Set<WeaverConnectorConfigRow>().SingleOrDefaultAsync(x => x.TenantId == key, ct).ConfigureAwait(false);
            if (cfgRow is not null)
            {
                cfgRow.LastSyncedAt = now;
                cfgRow.LastSyncStatus = "succeeded";
                cfgRow.LastSyncSummaryJson = JsonSerializer.Serialize(syncSummary, Json);
                cfgRow.Revision++;
                cfgRow.UpdatedAt = now;
            }

            var audit = await AuditAsync(db, key, actor, "org", "weaver.directory_synced", "同步泛微 E9 组织机构与人员", tenant, ct).ConfigureAwait(false);
            Notify(db, audit, "org", "泛微组织与人员同步完成",
                $"已同步 {syncedSubs.Count} 个分部、{syncedDepts.Count} 个部门、{activeMembers} 名在职人员", "org-directory");
            return syncSummary;
        }, ct, members: true).ConfigureAwait(false);

        if (revokedAnySession)
            context.SessionSignal.Notify();

        return summary;
    }

    private async Task<PersonRow> ResolveOrCreatePersonAsync(
        IdentityDbContext db, string displayName, string baseUsername, string? normalizedEmail, CancellationToken ct)
    {
        if (normalizedEmail is not null)
        {
            var byEmail = await db.Identifiers.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Kind == "email" && x.Value == normalizedEmail && !x.IsDeleted && x.VerifiedAt != null, ct)
                .ConfigureAwait(false);
            if (byEmail is not null)
            {
                var locked = await IdentityAccountStore.LockPersonAsync(db, byEmail.PersonId, ct).ConfigureAwait(false);
                if (!await db.Memberships.AnyAsync(m => m.PersonId == locked.Id, ct).ConfigureAwait(false))
                    return locked;
            }
        }

        var candidate = baseUsername;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var existingId = await db.Identifiers.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Kind == "username" && x.Value == candidate && !x.IsDeleted, ct)
                .ConfigureAwait(false);
            if (existingId is null)
                return NewPerson(db, displayName, "username", candidate, password: null, verified: true, mustChange: false);

            var person = await IdentityAccountStore.LockPersonAsync(db, existingId.PersonId, ct).ConfigureAwait(false);
            if (!person.PlatformAccess && person.Status == AccountStatuses.Active &&
                !await db.Memberships.AnyAsync(m => m.PersonId == person.Id, ct).ConfigureAwait(false))
            {
                return person;
            }
            var suffix = "_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(2));
            candidate = (baseUsername.Length + suffix.Length <= 32 ? baseUsername : baseUsername[..(32 - suffix.Length)]) + suffix;
        }

        var fallback = "oa_" + Guid.CreateVersion7().ToString("N")[..16];
        return NewPerson(db, displayName, "username", fallback, password: null, verified: true, mustChange: false);
    }

    private static async Task<MembershipRow?> FindMatchingMemberAsync(
        IdentityDbContext db,
        string tenantKey,
        Dictionary<(string EntityType, string ExternalId), OrgExternalMappingRow> mapLookup,
        WeaverUserItem user,
        string externalSubject,
        string matchRule,
        CancellationToken ct)
    {
        if (mapLookup.TryGetValue(("member", user.Id), out var mapped))
        {
            var byMap = await db.Memberships.SingleOrDefaultAsync(m => m.Id == mapped.LocalId && !m.DirectoryDeleted, ct).ConfigureAwait(false);
            if (byMap is not null) return byMap;
        }

        if (!string.IsNullOrWhiteSpace(externalSubject))
        {
            var ext = await db.ExternalIdentities.AsNoTracking()
                .SingleOrDefaultAsync(e => e.ConnectorId == WeaverE9Client.ConnectorId && e.Subject == externalSubject && !e.IsDeleted, ct)
                .ConfigureAwait(false);
            if (ext is not null)
            {
                var byExt = await db.Memberships.SingleOrDefaultAsync(m => m.Id == ext.MembershipId && !m.DirectoryDeleted, ct).ConfigureAwait(false);
                if (byExt is not null) return byExt;
            }
        }

        if (matchRule == "email" && !string.IsNullOrWhiteSpace(user.Email))
        {
            var normEmail = user.Email.Trim().ToLowerInvariant();
            var profileMatch = await db.Set<UserProfileRow>().AsNoTracking()
                .Where(p => p.TenantId == tenantKey && p.Email != null && p.Email == normEmail)
                .Select(p => (Guid?)p.MembershipId)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (profileMatch is { } mid)
            {
                var byProfile = await db.Memberships.SingleOrDefaultAsync(m => m.Id == mid && !m.DirectoryDeleted, ct).ConfigureAwait(false);
                if (byProfile is not null) return byProfile;
            }
        }

        var rawCandidate = matchRule == "workcode" && !string.IsNullOrWhiteSpace(user.WorkCode)
            ? user.WorkCode.Trim().ToLowerInvariant()
            : user.LoginId.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(rawCandidate))
        {
            var normalizedCandidate = BuildCompliantUsername(rawCandidate, user.WorkCode, user.Id);
            var byAccount = await db.Memberships.SingleOrDefaultAsync(
                m => !m.DirectoryDeleted && (m.Account == rawCandidate || m.Account == normalizedCandidate), ct).ConfigureAwait(false);
            if (byAccount is not null) return byAccount;
        }

        return null;
    }

    private static async Task<bool> EnsureWeaverExternalBindingAsync(
        IdentityDbContext db, MembershipRow member, string subject, DateTime nowUtc, CancellationToken ct)
    {
        var allMatches = await db.ExternalIdentities
            .Where(e => e.ConnectorId == WeaverE9Client.ConnectorId && (e.Subject == subject || e.MembershipId == member.Id))
            .ToArrayAsync(ct).ConfigureAwait(false);

        var exact = allMatches.FirstOrDefault(e => e.Subject == subject && !e.IsDeleted);
        if (exact is not null)
            return exact.MembershipId == member.Id;

        var softDeletedSame = allMatches.FirstOrDefault(e => e.Subject == subject && e.IsDeleted);
        if (softDeletedSame is not null)
        {
            softDeletedSame.MembershipId = member.Id;
            softDeletedSame.PersonId = member.PersonId;
            softDeletedSame.IsDeleted = false;
            softDeletedSame.DeletedAt = null;
            return true;
        }

        var existingForMember = allMatches.FirstOrDefault(e => e.MembershipId == member.Id && !e.IsDeleted);
        if (existingForMember is not null)
        {
            existingForMember.Subject = subject;
            return true;
        }

        db.ExternalIdentities.Add(new ExternalIdentityRow
        {
            Id = Guid.CreateVersion7(),
            MembershipId = member.Id,
            PersonId = member.PersonId,
            ConnectorId = WeaverE9Client.ConnectorId,
            Subject = subject,
            CreatedAt = nowUtc
        });
        return true;
    }

    private static string ResolveUserSubject(WeaverUserItem user, string subjectField) =>
        (subjectField switch
        {
            "userid" => FirstPresent(user.Id, user.LoginId, user.WorkCode),
            "workcode" => FirstPresent(user.WorkCode, user.LoginId, user.Id),
            _ => FirstPresent(user.LoginId, user.WorkCode, user.Id)
        }) ?? user.Id;

    private static string? FirstPresent(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private static string BuildCompliantUsername(string? loginId, string? workCode, string fallbackId)
    {
        var raw = FirstPresent(loginId, workCode, fallbackId) ?? fallbackId;
        var sb = new StringBuilder(raw.Length + 4);
        foreach (var ch in raw.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '-')
                sb.Append(ch);
        }
        if (sb.Length == 0 || !char.IsAsciiLetter(sb[0]))
            sb.Insert(0, "oa_");
        while (sb.Length < 3)
            sb.Append('0');
        var built = sb.Length > 32 ? sb.ToString(0, 32) : sb.ToString();
        return built;
    }

    private static string SanitizeCode(string? raw, string fallback)
    {
        var source = string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim().ToLowerInvariant();
        var sb = new StringBuilder(source.Length);
        foreach (var c in source)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
                sb.Append(c);
        }
        if (sb.Length == 0) return fallback;
        return sb.Length <= 56 ? sb.ToString() : sb.ToString(0, 56);
    }

    private static string AllocateUniqueCode(string baseCode, HashSet<string> usedCodes)
    {
        var clean = SanitizeCode(baseCode, "weaver.node");
        if (usedCodes.Add(clean)) return clean;
        for (var i = 2; i < 10000; i++)
        {
            var suffix = "." + i;
            var candidate = (clean.Length + suffix.Length <= 64 ? clean : clean[..(64 - suffix.Length)]) + suffix;
            if (usedCodes.Add(candidate)) return candidate;
        }
        var rand = "weaver." + Guid.CreateVersion7().ToString("N")[..12];
        usedCodes.Add(rand);
        return rand;
    }

    private static string TruncateClean(string value, int maxLen)
    {
        var cleaned = new string(value.Trim().Where(c => !char.IsControl(c)).ToArray());
        if (cleaned.Length == 0) return "未命名";
        return cleaned.Length <= maxLen ? cleaned : cleaned[..maxLen];
    }

    private static List<T> OrderHierarchy<T>(
        IReadOnlyList<T> items, Func<T, string> getId, Func<T, string?> getParentId)
    {
        var byId = items.ToDictionary(getId, StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<T>(items.Count);

        void Visit(T item)
        {
            var id = getId(item);
            if (visited.Contains(id)) return;
            if (!visiting.Add(id)) return; // 防循环引用
            var parentId = getParentId(item);
            if (parentId is not null && byId.TryGetValue(parentId, out var parent))
                Visit(parent);
            visiting.Remove(id);
            if (visited.Add(id))
                ordered.Add(item);
        }

        foreach (var item in items)
            Visit(item);
        return ordered;
    }

    private string ProtectSyncBundle(string tenantKey, WeaverSyncSecretBundle bundle)
    {
        var raw = JsonSerializer.Serialize(bundle, Json);
        if (context.Plugin.Services.GetService<IDataProtectionProvider>() is { } dp)
            return dp.CreateProtector("Kun.Identity.WeaverSyncBundle." + tenantKey).Protect(raw);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
    }

    private WeaverSyncSecretBundle? UnprotectSyncBundle(string tenantKey, string? protectedValue)
    {
        if (string.IsNullOrEmpty(protectedValue)) return null;
        try
        {
            string raw;
            if (context.Plugin.Services.GetService<IDataProtectionProvider>() is { } dp)
                raw = dp.CreateProtector("Kun.Identity.WeaverSyncBundle." + tenantKey).Unprotect(protectedValue);
            else
                raw = Encoding.UTF8.GetString(Convert.FromBase64String(protectedValue));
            return JsonSerializer.Deserialize<WeaverSyncSecretBundle>(raw, Json);
        }
        catch
        {
            return null;
        }
    }

    private string ProtectSsoSecret(string tenantKey, string plainSecret)
    {
        if (context.Plugin.Services.GetService<IDataProtectionProvider>() is { } dp)
            return dp.CreateProtector("Kun.Identity.WeaverSsoSecret." + tenantKey).Protect(plainSecret);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(plainSecret));
    }

    private static async Task<WeaverMappedCountsView> ReadWeaverMappedCountsAsync(IdentityDbContext db, string tenantKey, CancellationToken ct)
    {
        var grouped = await db.Set<OrgExternalMappingRow>().AsNoTracking()
            .Where(x => x.TenantId == tenantKey && x.ConnectorId == WeaverE9Client.ConnectorId)
            .GroupBy(x => x.EntityType)
            .Select(g => new { Type = g.Key, Count = g.Count() })
            .ToArrayAsync(ct).ConfigureAwait(false);

        int CountOf(string t) => grouped.FirstOrDefault(x => x.Type == t)?.Count ?? 0;
        return new WeaverMappedCountsView(
            Subcompanies: CountOf("subcompany"),
            Departments: CountOf("department"),
            Positions: CountOf("position"),
            Members: CountOf("member"));
    }

    private static WeaverConnectorView ToWeaverView(
        string tenantKey, string tenantCode, string spaceName,
        WeaverConnectorConfigRow? row, WeaverMappedCountsView counts, string callbackUri)
    {
        if (row is null)
        {
            return new WeaverConnectorView(
                TenantId: tenantKey,
                TenantCode: tenantCode,
                SpaceName: spaceName,
                Enabled: false,
                DisplayName: "泛微 OA",
                BaseUrl: "",
                AllowHttp: false,
                AllowedInternalIps: [],
                DirectorySyncEnabled: true,
                SyncAppId: null,
                HasSyncRegistration: false,
                SubcompanyPath: "/api/hrm/resful/getHrmsubcompanyWithPage",
                DepartmentPath: "/api/hrm/resful/getHrmdepartmentWithPage",
                JobTitlePath: "/api/hrm/resful/getHrmJobtitleInfoWithPage",
                UserPath: "/api/hrm/resful/getHrmUserInfoWithPage",
                AccountMatchRule: "loginid",
                AutoSyncIntervalMinutes: 0,
                LastSyncedAt: null,
                LastSyncStatus: "never",
                LastSyncSummary: null,
                SsoEnabled: false,
                SsoMode: "oauth2",
                SsoClientId: null,
                HasSsoSecret: false,
                AuthorizePath: "/papi/sso/oauth2.0/authorize",
                TokenPath: "/papi/sso/oauth2.0/accessToken",
                ProfilePath: "/papi/sso/oauth2.0/profile",
                SubjectField: "loginid",
                CallbackUri: callbackUri,
                MappedCounts: counts,
                Revision: 0,
                UpdatedAt: null);
        }

        WeaverSyncSummaryView? summary = null;
        if (!string.IsNullOrWhiteSpace(row.LastSyncSummaryJson) && row.LastSyncSummaryJson != "{}")
        {
            try { summary = JsonSerializer.Deserialize<WeaverSyncSummaryView>(row.LastSyncSummaryJson, Json); }
            catch (JsonException) { summary = null; }
        }

        return new WeaverConnectorView(
            TenantId: tenantKey,
            TenantCode: tenantCode,
            SpaceName: spaceName,
            Enabled: row.Enabled,
            DisplayName: row.DisplayName,
            BaseUrl: row.BaseUrl,
            AllowHttp: row.AllowHttp,
            AllowedInternalIps: DeserializeStringArray(row.AllowedInternalIpsJson),
            DirectorySyncEnabled: row.DirectorySyncEnabled,
            SyncAppId: row.SyncAppId,
            HasSyncRegistration: row.HasSyncRegistration,
            SubcompanyPath: row.SubcompanyPath,
            DepartmentPath: row.DepartmentPath,
            JobTitlePath: row.JobTitlePath,
            UserPath: row.UserPath,
            AccountMatchRule: row.AccountMatchRule,
            AutoSyncIntervalMinutes: row.AutoSyncIntervalMinutes,
            LastSyncedAt: row.LastSyncedAt,
            LastSyncStatus: row.LastSyncStatus,
            LastSyncSummary: summary,
            SsoEnabled: row.SsoEnabled,
            SsoMode: row.SsoMode,
            SsoClientId: row.SsoClientId,
            HasSsoSecret: row.HasSsoSecret,
            AuthorizePath: row.AuthorizePath,
            TokenPath: row.TokenPath,
            ProfilePath: row.ProfilePath,
            SubjectField: row.SubjectField,
            CallbackUri: callbackUri,
            MappedCounts: counts,
            Revision: row.Revision,
            UpdatedAt: row.UpdatedAt);
    }

    private static string[] DeserializeStringArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch (JsonException) { return []; }
    }
}
