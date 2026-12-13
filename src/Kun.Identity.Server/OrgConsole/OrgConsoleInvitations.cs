using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Kun.Identity.Server;

internal sealed record InvitationInput(string? Kind, string[]? Emails, Guid OrganizationId, Guid? PositionId, Guid? RoleId, int? ExpiresInHours, string? CustomMessage)
{
    public override string ToString() => nameof(InvitationInput);
}

internal sealed record InvitationApply(string? Email,
    [property: JsonPropertyName("challenge_id")] string? ChallengeId, string? Code,
    [property: JsonPropertyName("display_name")] string? DisplayName, string? Password, string? Remark,
    [property: JsonPropertyName("organization_id")] Guid? OrganizationId = null)
{
    public override string ToString() => nameof(InvitationApply);
}

internal sealed record GlobalInvitationSettingsInput(
    bool? Enabled,
    bool? AllowAllMembers,
    string? NonAdminScope,
    Guid[]? SpecifiedOrgIds,
    int? NonAdminExpiresDays,
    bool? NonAdminRequireApproval);

internal sealed record DepartmentInvitationSettingsInput(
    Guid OrganizationId,
    bool? Enabled,
    int? ExpiresDays,
    bool? RequireApproval,
    bool? Rotate);

internal sealed record InviteeDepartmentOption(Guid Id, Guid? ParentId, string Name, string OrgType);

internal sealed class ApplicationReview
{
    private Guid? _positionId;
    private Guid? _roleId;
    public Guid? OrganizationId { get; init; }
    public Guid? PositionId { get => _positionId; init { _positionId = value; HasPositionId = true; } }
    public Guid? RoleId { get => _roleId; init { _roleId = value; HasRoleId = true; } }
    public string? ReviewNote { get; init; }
    internal bool HasPositionId { get; private set; }
    internal bool HasRoleId { get; private set; }
}

internal sealed record ApplicationView(Guid Id, Guid InvitationId, string TenantId, string TenantName, string Email, string DisplayName, Guid OrganizationId,
    string? OrganizationName, Guid? PositionId, string? PositionName, Guid? RoleId, string? Remark, string Status, DateTimeOffset SubmittedAt,
    DateTimeOffset? ReviewedAt, string? ReviewedBy, string? ReviewNote, string? CreatedBy = null);

internal sealed record InviteeView(bool Valid, string Status, string? Kind = null, string? TenantId = null, string? TenantCode = null,
    string? TenantName = null, Guid? OrganizationId = null, string? OrganizationName = null, Guid? PositionId = null, string? PositionName = null,
    string? LockedEmail = null, DateTimeOffset? ExpiresAt = null, object? Application = null,
    bool RequireApproval = true, IReadOnlyList<InviteeDepartmentOption>? SelectableDepartments = null, string? InviteCode = null);

internal sealed partial class OrgConsoleService
{
    private IDataProtector InviteProtector => context.Plugin.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("kun.identity.org-invitation.v1");
    private DateTimeOffset Now => context.Now;

    private string Email(string? value) => IdentifierRules.Normalize(IdentifierKind.Email, value, context.AccountOptions.DefaultPhoneCountryCode) ?? throw Invalid();

    private Uri InviteUrl(string token) => new(context.Options.Issuer, "/login/invite?token=" + Uri.EscapeDataString(token));

    private static string? InvitationHash(string token) =>
        token.Length == 47 && token.StartsWith("inv_", StringComparison.Ordinal) &&
        token.AsSpan(4).ToString().All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? Hash(token) : null;

    private string InvitationStatus(OrgInvitationRow row) => row.Status == "active" && row.ExpiresAt <= Now ? "expired" : row.Status;

    private async Task<OrgInvitationRow?> FindInvitationAsync(string token, CancellationToken ct)
    {
        var invitation = InvitationHash(token) is { } hash
            ? await ReadAsync(null, db => db.Set<OrgInvitationRow>().AsNoTracking().SingleOrDefaultAsync(x => x.TokenHash == hash, ct), ct).ConfigureAwait(false)
            : null;
        return invitation is not null && Guid.TryParse(invitation.TenantId, out var tenant) &&
            await context.AllowsWorkspaceAsync(tenant, ct).ConfigureAwait(false) ? invitation : null;
    }

    private static Task<OrgSpaceRow?> FindSpaceAsync(IdentityDbContext db, string tenant, CancellationToken ct) =>
        db.Set<OrgSpaceRow>().AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenant, ct);

    private const string InviteCodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private static string DeriveInviteCode(string tokenHash)
    {
        if (string.IsNullOrEmpty(tokenHash) || tokenHash.Length < 16) return "JXIN2026";
        Span<char> chars = stackalloc char[8];
        for (var i = 0; i < 8; i++)
        {
            var hexPair = tokenHash.AsSpan(i * 2, 2);
            var b = byte.TryParse(hexPair, System.Globalization.NumberStyles.HexNumber, null, out var parsed) ? parsed : (byte)(i * 17);
            chars[i] = InviteCodeAlphabet[b & 31];
        }
        return new string(chars);
    }

    private static string FormatInviteCode(string raw)
    {
        var norm = NormalizeInviteCode(raw);
        return norm.Length == 8 ? $"{norm[..4]} {norm[4..]}" : raw;
    }

    private static string NormalizeInviteCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var buf = new char[raw.Length];
        var len = 0;
        foreach (var ch in raw)
        {
            if (char.IsWhiteSpace(ch) || ch == '-') continue;
            buf[len++] = char.ToUpperInvariant(ch);
        }
        return new string(buf, 0, len);
    }

    private async Task<object> InvitationViewAsync(IdentityDbContext db, OrgInvitationRow row, CancellationToken ct, bool? requireApproval = null)
    {
        var (org, position) = await TargetNamesAsync(db, row.OrganizationId, row.PositionId, ct).ConfigureAwait(false);
        string? url = null;
        try { url = InviteUrl(InviteProtector.Unprotect(row.InviteToken)).AbsoluteUri; }
        catch (CryptographicException) { /* 轮换时遗失旧密钥不影响已分享链接的哈希核验。 */ }
        var code = row.Kind == "link" ? FormatInviteCode(DeriveInviteCode(row.TokenHash)) : null;
        return new
        {
            row.Id,
            row.Kind,
            row.TargetEmail,
            row.OrganizationId,
            organizationName = org,
            row.PositionId,
            positionName = position,
            row.RoleId,
            inviteUrl = url,
            inviteCode = code,
            requireApproval = requireApproval ?? true,
            createdBy = row.CreatedBy,
            status = InvitationStatus(row),
            row.EmailDelivered,
            row.EmailError,
            row.ExpiresAt,
            row.CreatedAt
        };
    }

    private static async Task<(string? Organization, string? Position)> TargetNamesAsync(IdentityDbContext db, Guid? orgId, Guid? positionId, CancellationToken ct)
    {
        var org = orgId is { } oid ? await db.Set<OrganizationRow>().Where(x => x.Id == oid).Select(x => x.Name).SingleOrDefaultAsync(ct).ConfigureAwait(false) : null;
        var position = positionId is { } pid ? await db.Set<PositionRow>().Where(x => x.Id == pid).Select(x => x.Name).SingleOrDefaultAsync(ct).ConfigureAwait(false) : null;
        return (org, position);
    }

    private static async Task<ApplicationView> ApplicationViewAsync(IdentityDbContext db, OrgJoinApplicationRow row, string tenantName, CancellationToken ct, string? createdBy = null)
    {
        var (org, position) = await TargetNamesAsync(db, row.OrganizationId, row.PositionId, ct).ConfigureAwait(false);
        return new(row.Id, row.InvitationId, row.TenantId, tenantName, row.Email, row.DisplayName, row.OrganizationId, org, row.PositionId,
            position, row.RoleId, row.Remark, row.Status, row.SubmittedAt, row.ReviewedAt, row.ReviewedBy, row.ReviewNote, createdBy);
    }

    internal Task<object> InvitationsAsync(Guid tenant, CancellationToken ct) => ReadAsync<object>(tenant, async db =>
    {
        var key = tenant.ToString("D");
        var space = await FindSpaceAsync(db, key, ct).ConfigureAwait(false) ?? throw Missing();
        var rbac = ParseRbac(await db.Set<OrgRbacConfigRow>().AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == key, ct).ConfigureAwait(false));
        var global = rbac.GlobalInvitation ?? new GlobalInvitationSettingsRecord();
        var invitations = await db.Set<OrgInvitationRow>().AsNoTracking().Where(x => x.TenantId == key)
            .OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id).ToArrayAsync(ct).ConfigureAwait(false);
        var invById = invitations.ToDictionary(x => x.Id);
        var applications = await db.Set<OrgJoinApplicationRow>().AsNoTracking().Where(x => x.TenantId == key)
            .OrderByDescending(x => x.SubmittedAt).ThenBy(x => x.Id).ToArrayAsync(ct).ConfigureAwait(false);

        var peopleIds = invitations.Select(x => x.CreatedBy)
            .Concat(applications.Select(x => x.ReviewedBy ?? ""))
            .Where(s => Guid.TryParse(s, out _))
            .Select(Guid.Parse)
            .Distinct()
            .ToArray();
        var personNames = peopleIds.Length == 0
            ? new Dictionary<string, string>()
            : await db.Persons.AsNoTracking().Where(p => peopleIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id.ToString("D"), p => p.DisplayName ?? p.Id.ToString("D"), ct).ConfigureAwait(false);

        string ResolveActorName(string? actor)
        {
            if (string.IsNullOrWhiteSpace(actor)) return "";
            if (actor == "system.auto") return "系统自动通过";
            return personNames.TryGetValue(actor, out var disp) ? disp : actor;
        }

        var invitationViews = new List<object>(invitations.Length);
        foreach (var item in invitations)
        {
            var deptCfg = rbac.DepartmentInvitations.GetValueOrDefault(item.OrganizationId.ToString("D"));
            invitationViews.Add(await InvitationViewAsync(db, item, ct, deptCfg?.RequireApproval ?? true).ConfigureAwait(false));
        }

        var applicationViews = new List<ApplicationView>(applications.Length);
        foreach (var item in applications)
        {
            var invCreator = invById.TryGetValue(item.InvitationId, out var invRow) ? ResolveActorName(invRow.CreatedBy) : null;
            var view = await ApplicationViewAsync(db, item, space.Name, ct, invCreator).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(view.ReviewedBy))
                view = view with { ReviewedBy = ResolveActorName(view.ReviewedBy) };
            applicationViews.Add(view);
        }

        var deptSettings = rbac.DepartmentInvitations.Values.Select(cfg =>
        {
            OrgInvitationRow? activeRow = null;
            if (cfg.ActiveInvitationId is { } aid && invById.TryGetValue(aid, out var found) && InvitationStatus(found) == "active")
                activeRow = found;
            else
                activeRow = invitations.FirstOrDefault(i => i.Kind == "link" && i.OrganizationId == cfg.OrganizationId && InvitationStatus(i) == "active");

            string? url = null;
            if (activeRow is not null)
            {
                try { url = InviteUrl(InviteProtector.Unprotect(activeRow.InviteToken)).AbsoluteUri; }
                catch (CryptographicException) { }
            }
            var code = activeRow is not null ? FormatInviteCode(DeriveInviteCode(activeRow.TokenHash)) : (cfg.InviteCode is not null ? FormatInviteCode(cfg.InviteCode) : null);
            return new
            {
                cfg.OrganizationId,
                cfg.Enabled,
                cfg.ExpiresDays,
                cfg.RequireApproval,
                activeInvitationId = activeRow?.Id,
                inviteUrl = url,
                inviteCode = code,
                expiresAt = activeRow?.ExpiresAt,
                cfg.UpdatedAt,
            };
        }).ToArray();

        return new
        {
            invitations = invitationViews,
            applications = applicationViews,
            globalSettings = global,
            departmentSettings = deptSettings,
        };
    }, ct);

    internal Task<object> SaveGlobalInvitationSettingsAsync(Guid tenant, string actor, GlobalInvitationSettingsInput input, CancellationToken ct) =>
        DirectoryWriteAsync<object>(tenant, actor, async (db, _events) =>
        {
            var key = tenant.ToString("D");
            if (await FindSpaceAsync(db, key, ct).ConfigureAwait(false) is null) throw Missing();
            var rbacRow = await RbacRowAsync(db, key, ct).ConfigureAwait(false);
            var rbac = ParseRbac(rbacRow);
            var prev = rbac.GlobalInvitation ?? new GlobalInvitationSettingsRecord();
            var scope = input.NonAdminScope is "own_dept" or "specified" ? input.NonAdminScope : prev.NonAdminScope;
            var days = Math.Clamp(input.NonAdminExpiresDays ?? prev.NonAdminExpiresDays, 1, 365);
            var next = new GlobalInvitationSettingsRecord(
                Enabled: input.Enabled ?? prev.Enabled,
                AllowAllMembers: input.AllowAllMembers ?? prev.AllowAllMembers,
                NonAdminScope: scope,
                SpecifiedOrgIds: input.SpecifiedOrgIds ?? prev.SpecifiedOrgIds ?? [],
                NonAdminExpiresDays: days,
                NonAdminRequireApproval: input.NonAdminRequireApproval ?? prev.NonAdminRequireApproval);
            rbac.GlobalInvitation = next;
            rbacRow.Revision++;
            rbacRow.Document = System.Text.Json.JsonSerializer.Serialize(rbac, Json);
            await AuditAsync(db, key, actor, "invitation", "invitation.global_settings", "更新全局邀请设置", tenant, ct).ConfigureAwait(false);
            return next;
        }, ct);

    internal Task<object> SaveDepartmentInvitationSettingsAsync(Guid tenant, string actor, DepartmentInvitationSettingsInput input, CancellationToken ct) =>
        DirectoryWriteAsync<object>(tenant, actor, async (db, _events) =>
        {
            if (input.OrganizationId == Guid.Empty) throw Invalid();
            var key = tenant.ToString("D");
            if (await FindSpaceAsync(db, key, ct).ConfigureAwait(false) is null) throw Missing();
            await AssignmentTargetAsync(db, input.OrganizationId, null, ct).ConfigureAwait(false);
            var rbacRow = await RbacRowAsync(db, key, ct).ConfigureAwait(false);
            var rbac = ParseRbac(rbacRow);
            var orgKey = input.OrganizationId.ToString("D");
            var prev = rbac.DepartmentInvitations.GetValueOrDefault(orgKey);
            var enabled = input.Enabled ?? prev?.Enabled ?? true;
            var expiresDays = Math.Clamp(input.ExpiresDays ?? prev?.ExpiresDays ?? 42, 1, 365);
            var requireApproval = input.RequireApproval ?? prev?.RequireApproval ?? true;
            var rotate = input.Rotate == true;

            var activeInvites = await db.Set<OrgInvitationRow>()
                .Where(x => x.TenantId == key && x.Kind == "link" && x.OrganizationId == input.OrganizationId && x.Status == "active")
                .OrderByDescending(x => x.CreatedAt)
                .ToListAsync(ct).ConfigureAwait(false);

            OrgInvitationRow? currentActive = activeInvites.FirstOrDefault(x => x.ExpiresAt > Now);
            Guid? activeId = currentActive?.Id;
            string? code = currentActive is not null ? DeriveInviteCode(currentActive.TokenHash) : prev?.InviteCode;
            string? url = null;

            if (!enabled)
            {
                foreach (var row in activeInvites) row.Status = "revoked";
                activeId = null;
                code = null;
            }
            else if (rotate || currentActive is null || input.ExpiresDays is not null && prev?.ExpiresDays != expiresDays)
            {
                foreach (var row in activeInvites) row.Status = "revoked";
                var rawToken = "inv_" + WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
                var newRow = new OrgInvitationRow
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = key,
                    Kind = "link",
                    TokenHash = Hash(rawToken),
                    InviteToken = InviteProtector.Protect(rawToken),
                    TargetEmail = null,
                    OrganizationId = input.OrganizationId,
                    PositionId = null,
                    RoleId = null,
                    ExpiresAt = Now.AddDays(expiresDays),
                    CreatedAt = Now,
                    CreatedBy = actor,
                };
                db.Add(newRow);
                currentActive = newRow;
                activeId = newRow.Id;
                code = DeriveInviteCode(newRow.TokenHash);
                url = InviteUrl(rawToken).AbsoluteUri;
            }
            else if (currentActive is not null)
            {
                try { url = InviteUrl(InviteProtector.Unprotect(currentActive.InviteToken)).AbsoluteUri; }
                catch (CryptographicException) { }
            }

            var savedRecord = new DepartmentInvitationSettingsRecord(
                OrganizationId: input.OrganizationId,
                Enabled: enabled,
                ExpiresDays: expiresDays,
                RequireApproval: requireApproval,
                ActiveInvitationId: activeId,
                InviteCode: code,
                UpdatedAt: Now);
            rbac.DepartmentInvitations[orgKey] = savedRecord;
            rbacRow.Revision++;
            rbacRow.Document = System.Text.Json.JsonSerializer.Serialize(rbac, Json);
            await AuditAsync(db, key, actor, "invitation", rotate ? "invitation.rotated" : "invitation.department_settings",
                rotate ? "刷新部门邀请码与链接" : "更新部门邀请规则", input.OrganizationId, ct).ConfigureAwait(false);

            return new
            {
                organizationId = input.OrganizationId,
                enabled,
                expiresDays,
                requireApproval,
                activeInvitationId = activeId,
                inviteUrl = url,
                inviteCode = code is not null ? FormatInviteCode(code) : null,
                expiresAt = currentActive?.ExpiresAt,
                updatedAt = Now,
            };
        }, ct);

    internal async Task<object?> ResolveInvitationByCodeAsync(string? rawCode, CancellationToken ct)
    {
        var normalized = NormalizeInviteCode(rawCode);
        if (normalized.Length != 8) return null;
        return await ReadAsync<object?>(null, async db =>
        {
            var candidates = await db.Set<OrgInvitationRow>().AsNoTracking()
                .Where(x => x.Kind == "link" && x.Status == "active" && x.ExpiresAt > Now)
                .OrderByDescending(x => x.CreatedAt)
                .ToArrayAsync(ct).ConfigureAwait(false);
            var matched = candidates.FirstOrDefault(x => string.Equals(DeriveInviteCode(x.TokenHash), normalized, StringComparison.Ordinal));
            if (matched is null || !Guid.TryParse(matched.TenantId, out var matchedTenant) ||
                !await context.AllowsWorkspaceAsync(matchedTenant, ct).ConfigureAwait(false)) return null;

            var rbac = ParseRbac(await db.Set<OrgRbacConfigRow>().AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == matched.TenantId, ct).ConfigureAwait(false));
            if (rbac.GlobalInvitation is { Enabled: false }) return null;
            if (rbac.DepartmentInvitations.TryGetValue(matched.OrganizationId.ToString("D"), out var dept) && !dept.Enabled) return null;

            string token;
            try { token = InviteProtector.Unprotect(matched.InviteToken); }
            catch (CryptographicException) { return null; }

            var space = await FindSpaceAsync(db, matched.TenantId, ct).ConfigureAwait(false);
            if (space is null) return null;
            var (orgName, _) = await TargetNamesAsync(db, matched.OrganizationId, null, ct).ConfigureAwait(false);
            return new
            {
                token,
                inviteCode = FormatInviteCode(normalized),
                tenantName = space.Name,
                organizationName = orgName,
            };
        }, ct).ConfigureAwait(false);
    }

    internal async Task<object> CreateInvitationsAsync(Guid tenant, string actor, InvitationInput input, CancellationToken ct)
    {
        if (!await context.AllowsWorkspaceAsync(tenant, ct).ConfigureAwait(false)) throw Missing();
        if (input.Kind is not ("email" or "link") || input.OrganizationId == Guid.Empty) throw Invalid();
        var hours = input.ExpiresInHours ?? 168;
        if (hours is < 1 or > 8760 || input.Kind == "email" && input.Emails is not { Length: > 0 and <= 50 }) throw Invalid();
        string?[] destinations = input.Kind == "email" ? [.. input.Emails!.Select(Email).Distinct(StringComparer.Ordinal)] : [null];
        var message = OptionalText(input.CustomMessage, 2000);
        var key = tenant.ToString("D");
        var created = await DirectoryWriteAsync(tenant, actor, async (db, _) =>
        {
            var space = await FindSpaceAsync(db, key, ct).ConfigureAwait(false) ?? throw Missing();
            await AssignmentTargetAsync(db, input.OrganizationId, input.PositionId, ct).ConfigureAwait(false);
            await ValidateRoleAsync(db, key, input.RoleId, ct).ConfigureAwait(false);
            var rows = new List<(OrgInvitationRow Row, string Token)>(destinations.Length);
            foreach (var email in destinations)
            {
                var token = "inv_" + WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
                var row = new OrgInvitationRow
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = key,
                    Kind = input.Kind,
                    TokenHash = Hash(token),
                    InviteToken = InviteProtector.Protect(token),
                    TargetEmail = email,
                    OrganizationId = input.OrganizationId,
                    PositionId = input.PositionId,
                    RoleId = input.RoleId,
                    CustomMessage = message,
                    ExpiresAt = Now.AddHours(hours),
                    CreatedAt = Now,
                    CreatedBy = actor
                };
                db.Add(row);
                rows.Add((row, token));
            }
            await AuditAsync(db, key, actor, "invitation", "invitation.created", "创建组织邀请", rows[0].Row.Id, ct).ConfigureAwait(false);
            return (space.Name, Rows: rows);
        }, ct).ConfigureAwait(false);

        foreach (var (row, token) in created.Rows)
        {
            if (row.TargetEmail is not { } destination) continue;
            var name = WebUtility.HtmlEncode(created.Name);
            var url = WebUtility.HtmlEncode(InviteUrl(token).AbsoluteUri);
            var html = $"<p>您收到加入 {name} 的邀请。</p><p>{WebUtility.HtmlEncode(message)}</p><p><a href=\"{url}\">打开邀请</a></p>";
            var error = await TryMailAsync(destination, "加入企业组织的邀请", html, null, ct).ConfigureAwait(false);
            row.EmailDelivered = error is null;
            row.EmailError = error;
        }

        return await WriteAsync<object>(tenant, async db =>
        {
            var items = new List<object>();
            foreach (var (sent, _) in created.Rows)
            {
                var row = await db.Set<OrgInvitationRow>().SingleAsync(x => x.TenantId == key && x.Id == sent.Id, ct).ConfigureAwait(false);
                row.EmailDelivered = sent.EmailDelivered;
                row.EmailError = sent.EmailError;
                items.Add(await InvitationViewAsync(db, row, ct).ConfigureAwait(false));
            }
            return new { items };
        }, ct).ConfigureAwait(false);
    }

    private async Task<string?> TryMailAsync(string destination, string subject, string html, string? code, CancellationToken ct)
    {
        try
        {
            if (context.Plugin.Services.GetService<ConfiguredDelivery>() is { } delivery &&
                await delivery.SendOrganizationMailAsync(destination, subject, html, code, ct).ConfigureAwait(false)) return null;
            return "未配置可用的邮件连接。";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException) { return "邮件投递失败。"; }
    }

    internal async Task RevokeInvitationAsync(Guid tenant, string actor, Guid id, CancellationToken ct)
    {
        var key = tenant.ToString("D");
        var hash = await WriteAsync(tenant, async db =>
        {
            var row = await db.Set<OrgInvitationRow>().SingleOrDefaultAsync(x => x.TenantId == key && x.Id == id, ct).ConfigureAwait(false) ?? throw Missing();
            if (row.Status == "revoked") return row.TokenHash;
            if (row.Status == "accepted") throw Conflict();
            row.Status = "revoked";
            await AuditAsync(db, key, actor, "invitation", "invitation.revoked", "撤销组织邀请", id, ct).ConfigureAwait(false);
            return row.TokenHash;
        }, ct, actor).ConfigureAwait(false);
        await Hub.PublishAsync(new(key, null, null, hash, "revoked")).ConfigureAwait(false);
    }

    internal async Task<InviteeView> InviteeAsync(string token, CancellationToken ct, Guid? applicationId = null)
    {
        var invitation = await FindInvitationAsync(token, ct).ConfigureAwait(false);
        if (invitation is null || !Guid.TryParse(invitation.TenantId, out var tenant)) return new(false, "expired");
        return await ReadAsync(tenant, async db =>
        {
            var row = await db.Set<OrgInvitationRow>().AsNoTracking().SingleAsync(x => x.Id == invitation.Id, ct).ConfigureAwait(false);
            var status = InvitationStatus(row);
            if (status is "expired" or "revoked") return new InviteeView(false, status);
            var space = await FindSpaceAsync(db, row.TenantId, ct).ConfigureAwait(false);
            if (space is null) return new InviteeView(false, "expired");

            var rbac = ParseRbac(await db.Set<OrgRbacConfigRow>().AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == row.TenantId, ct).ConfigureAwait(false));
            if (rbac.GlobalInvitation is { Enabled: false }) return new InviteeView(false, "revoked");
            var deptCfg = rbac.DepartmentInvitations.GetValueOrDefault(row.OrganizationId.ToString("D"));
            if (row.Kind == "link" && deptCfg is { Enabled: false }) return new InviteeView(false, "revoked");
            var requireApproval = row.Kind == "link" && deptCfg is not null ? deptCfg.RequireApproval : true;

            OrgJoinApplicationRow? application = null;
            if (applicationId is { } aid)
            {
                application = await db.Set<OrgJoinApplicationRow>().AsNoTracking()
                    .SingleOrDefaultAsync(x => x.InvitationId == row.Id && x.Id == aid, ct).ConfigureAwait(false);
            }
            else if (row.Kind == "email" || row.Status == "accepted")
            {
                application = await db.Set<OrgJoinApplicationRow>().AsNoTracking()
                    .OrderByDescending(x => x.SubmittedAt)
                    .FirstOrDefaultAsync(x => x.InvitationId == row.Id, ct).ConfigureAwait(false);
            }

            var orgId = application?.OrganizationId ?? row.OrganizationId;
            var positionId = application is null ? row.PositionId : application.PositionId;
            var (org, position) = await TargetNamesAsync(db, orgId, positionId, ct).ConfigureAwait(false);

            IReadOnlyList<InviteeDepartmentOption> selectableDepartments = [];
            if (application is null)
            {
                var allOrgs = await db.Set<OrganizationRow>().AsNoTracking()
                    .Where(x => x.TenantId == row.TenantId)
                    .ToArrayAsync(ct).ConfigureAwait(false);
                var rootOrg = allOrgs.FirstOrDefault(x => x.Id == row.OrganizationId);
                if (rootOrg is not null)
                {
                    var metas = await db.Set<OrgNodeMetaRow>().AsNoTracking()
                        .Where(x => x.TenantId == row.TenantId)
                        .ToDictionaryAsync(x => x.OrganizationId, ct).ConfigureAwait(false);
                    selectableDepartments = allOrgs
                        .Where(x => x.Id != rootOrg.Id && x.Path.StartsWith(rootOrg.Path, StringComparison.Ordinal))
                        .Where(x => !metas.TryGetValue(x.Id, out var m) || m.Status == "active")
                        .OrderBy(x => x.Depth)
                        .ThenBy(x => metas.TryGetValue(x.Id, out var m) ? m.SortOrder : 0)
                        .ThenBy(x => x.Name, StringComparer.Ordinal)
                        .Select(x => new InviteeDepartmentOption(x.Id, x.ParentId, x.Name, x.TypeCode))
                        .ToArray();
                }
            }

            var inviteCode = row.Kind == "link" ? FormatInviteCode(DeriveInviteCode(row.TokenHash)) : null;
            // 等待页只需要处理进度，审批备注与申请人资料通过运营端读取。
            return new InviteeView(true, application?.Status ?? "ready", row.Kind, row.TenantId, space.Code, space.Name, orgId, org,
                positionId, position, row.TargetEmail, row.ExpiresAt, application is null ? null : new
                {
                    application.Id,
                    application.Status,
                    application.SubmittedAt,
                    application.ReviewedAt,
                    email = row.TargetEmail ?? IdentifierRules.Mask(IdentifierKind.Email, application.Email),
                    application.DisplayName
                }, requireApproval, selectableDepartments, inviteCode);
        }, ct).ConfigureAwait(false);
    }

    private IdentityCodeStore InviteCodeStore()
    {
        var services = context.Plugin.Services;
        var redis = services.GetService<IConnectionMultiplexer>() ?? throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
        return new IdentityCodeStore(redis.GetDatabase(), context.Options.Issuer.AbsoluteUri, services.GetRequiredService<IDataProtectionProvider>());
    }

    private static IdentityCodeScope CodeScope(OrgInvitationRow row, string email) => new("org-invitation", row.TokenHash, "email", email);

    internal async Task<IssuedIdentityCode> SendInviteCodeAsync(string token, string? address, string? remoteAddress, CancellationToken ct)
    {
        var row = await FindInvitationAsync(token, ct).ConfigureAwait(false) ?? throw Missing();
        var email = Email(address);
        if (!Guid.TryParse(row.TenantId, out var tenant) || !await WorkspaceIsActiveAsync(tenant, ct).ConfigureAwait(false)) throw Conflict();
        if (InvitationStatus(row) != "active" || row.TargetEmail is not null && row.TargetEmail != email) throw Invalid();
        try
        {
            return await InviteCodeStore().IssueAsync(CodeScope(row, email), remoteAddress ?? "unknown", _ => Task.FromResult(row.TokenHash),
                async (code, cancellation) =>
                {
                    if (await TryMailAsync(email, "组织邀请邮箱验证码", "<p>您的验证码是 <strong>{{.Token}}</strong>，5 分钟内有效。</p>", code, cancellation).ConfigureAwait(false) is not null)
                        throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
                }, ct).ConfigureAwait(false);
        }
        catch (RedisException) { throw IdentityAccountContext.Error(PlatformErrors.Unavailable); }
        catch (TimeoutException) { throw IdentityAccountContext.Error(PlatformErrors.Unavailable); }
    }

    internal async Task<ApplicationView> ApplyAsync(string token, InvitationApply input, CancellationToken ct)
    {
        var invitation = await FindInvitationAsync(token, ct).ConfigureAwait(false) ?? throw Missing();
        var email = Email(input.Email);
        var name = Required(input.DisplayName);
        var remark = OptionalText(input.Remark, 2000);
        if (InvitationStatus(invitation) != "active" || invitation.TargetEmail is not null && invitation.TargetEmail != email ||
            input.ChallengeId is null || input.Code is null || !IdentityCodeStore.ValidAnswer(input.ChallengeId, input.Code) ||
            input.Password is null || !Guid.TryParse(invitation.TenantId, out var tenant)) throw Invalid();
        if (!await WorkspaceIsActiveAsync(tenant, ct).ConfigureAwait(false)) throw Conflict();
        await context.SystemSettings.ActiveAsync(ct).ConfigureAwait(false);
        // 密码策略校验在核销之前，用户可用同一验证码修正格式。
        using var proof = new AuthenticationProof(System.Text.Encoding.UTF8.GetBytes(input.Password));
        using var password = PasswordSecret.From(proof);
        credentials.CheckPassword(password);
        try
        {
            if (!await InviteCodeStore().ConsumeAsync(CodeScope(invitation, email), invitation.TokenHash, input.ChallengeId, input.Code, ct).ConfigureAwait(false))
                throw Invalid();
        }
        catch (RedisException) { throw IdentityAccountContext.Error(PlatformErrors.Unavailable); }
        catch (TimeoutException) { throw IdentityAccountContext.Error(PlatformErrors.Unavailable); }
        var hash = context.Hasher.Hash(password.Bytes);

        return await DirectoryWriteAsync(tenant, null, async (db, events) =>
        {
            var row = await db.Set<OrgInvitationRow>().SingleAsync(x => x.Id == invitation.Id, ct).ConfigureAwait(false);
            if (InvitationStatus(row) != "active") throw Conflict();
            var space = await FindSpaceAsync(db, row.TenantId, ct).ConfigureAwait(false) ?? throw Missing();

            var rbac = ParseRbac(await db.Set<OrgRbacConfigRow>().AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == row.TenantId, ct).ConfigureAwait(false));
            if (rbac.GlobalInvitation is { Enabled: false }) throw Conflict();
            var deptCfg = rbac.DepartmentInvitations.GetValueOrDefault(row.OrganizationId.ToString("D"));
            if (row.Kind == "link" && deptCfg is { Enabled: false }) throw Conflict();
            var requireApproval = row.Kind == "link" && deptCfg is not null ? deptCfg.RequireApproval : true;

            var targetOrgId = row.OrganizationId;
            var targetPosId = row.PositionId;
            if (input.OrganizationId is { } chosenOrgId && chosenOrgId != Guid.Empty && chosenOrgId != row.OrganizationId)
            {
                var rootOrg = await db.Set<OrganizationRow>().AsNoTracking()
                    .SingleOrDefaultAsync(x => x.TenantId == row.TenantId && x.Id == row.OrganizationId, ct).ConfigureAwait(false) ?? throw Invalid();
                var chosenOrg = await db.Set<OrganizationRow>().AsNoTracking()
                    .SingleOrDefaultAsync(x => x.TenantId == row.TenantId && x.Id == chosenOrgId, ct).ConfigureAwait(false) ?? throw Invalid();
                if (!chosenOrg.Path.StartsWith(rootOrg.Path, StringComparison.Ordinal)) throw Invalid();
                var chosenMeta = await db.Set<OrgNodeMetaRow>().AsNoTracking()
                    .SingleOrDefaultAsync(x => x.TenantId == row.TenantId && x.OrganizationId == chosenOrgId, ct).ConfigureAwait(false);
                if (chosenMeta is not null && chosenMeta.Status != "active") throw Invalid();
                targetOrgId = chosenOrgId;
                targetPosId = null;
            }

            await AssignmentTargetAsync(db, targetOrgId, targetPosId, ct).ConfigureAwait(false);
            var owner = await db.Identifiers.AsNoTracking().SingleOrDefaultAsync(x => x.Kind == "email" && !x.IsDeleted && x.Value == email, ct).ConfigureAwait(false);
            PersonRow person;
            if (owner is null) person = NewPerson(db, name, "email", email, hash, true, false);
            else
            {
                if (owner.VerifiedAt is null) throw Conflict();
                person = await IdentityAccountStore.LockPersonAsync(db, owner.PersonId, ct).ConfigureAwait(false);
                if (person.Status != AccountStatuses.Active || person.PlatformAccess ||
                    !await db.Identifiers.AnyAsync(x => x.Id == owner.Id && x.VerifiedAt != null && !x.IsDeleted, ct).ConfigureAwait(false)) throw Conflict();
                if (person.PasswordHash is null)
                {
                    person.PasswordHash = hash;
                    person.PasswordChangedAt = Now;
                    person.IdentityRevision++;
                    db.PasswordHistory.Add(new PasswordHistoryRow { Id = Guid.CreateVersion7(), PersonId = person.Id, Hash = hash, CreatedAt = Now });
                }
            }
            if (await db.Memberships.AnyAsync(x => x.PersonId == person.Id && x.Status == AccountStatuses.Active && !x.DirectoryDeleted, ct).ConfigureAwait(false) ||
                await db.Set<OrgJoinApplicationRow>().AnyAsync(x => x.TenantId == row.TenantId && x.PersonId == person.Id && x.Status == "pending_approval", ct).ConfigureAwait(false))
                throw Conflict();

            var appStatus = requireApproval ? "pending_approval" : "approved";
            var application = new OrgJoinApplicationRow
            {
                Id = Guid.CreateVersion7(),
                TenantId = row.TenantId,
                InvitationId = row.Id,
                PersonId = person.Id,
                Email = email,
                DisplayName = name,
                OrganizationId = targetOrgId,
                PositionId = targetPosId,
                RoleId = row.RoleId,
                Remark = remark,
                Status = appStatus,
                SubmittedAt = Now,
                ReviewedAt = requireApproval ? null : Now,
                ReviewedBy = requireApproval ? null : "system.auto",
            };
            if (row.Kind == "email") row.Status = "accepted";
            db.Add(application);

            if (!requireApproval)
            {
                var member = await ProvisionMemberAsync(db, events, tenant, person, name, email, ct).ConfigureAwait(false);
                await SetAssignmentAsync(db, events, tenant, member, new(targetOrgId, targetPosId), ct).ConfigureAwait(false);
                await BindMemberRoleAsync(db, row.TenantId, member, row.RoleId, ct).ConfigureAwait(false);
                var auditAuto = await AuditAsync(db, row.TenantId, person.Id.ToString("D"), "approval", "invitation.auto_approved", "通过免审部门邀请直接加入组织", application.Id, ct).ConfigureAwait(false);
                Notify(db, auditAuto, "approval", $"【新成员加入】{name} 已通过部门邀请直接入组", "免管理员审批策略已生效。", "invitations");
            }
            else
            {
                var audit = await AuditAsync(db, row.TenantId, person.Id.ToString("D"), "approval", "invitation.applied", "提交组织加入申请", application.Id, ct).ConfigureAwait(false);
                Notify(db, audit, "approval", $"【入组待审批】{name} 提交了加入申请", "请在邀请与审批页面处理。", "invitations");
            }
            return await ApplicationViewAsync(db, application, space.Name, ct, row.CreatedBy).ConfigureAwait(false);
        }, ct, members: true).ConfigureAwait(false);
    }

    private static async Task ValidateRoleAsync(IdentityDbContext db, string tenant, Guid? id, CancellationToken ct)
    {
        if (id is null) return;
        var row = await db.Set<OrgRbacConfigRow>().FindAsync([tenant], ct).ConfigureAwait(false);
        if (!ParseRbac(row).Roles.Any(r => r.Id == id)) throw Invalid();
    }

    internal async Task<object> ReviewAsync(Guid tenant, string actor, Guid id, bool approve, ApplicationReview input, CancellationToken ct)
    {
        if (!await context.AllowsWorkspaceAsync(tenant, ct).ConfigureAwait(false)) throw Missing();
        var key = tenant.ToString("D");
        var next = approve ? "approved" : "rejected";
        if (approve && !await WorkspaceIsActiveAsync(tenant, ct).ConfigureAwait(false)) throw Conflict();
        var result = await DirectoryWriteAsync(tenant, actor, async (db, events) =>
        {
            var app = await db.Set<OrgJoinApplicationRow>().SingleOrDefaultAsync(x => x.TenantId == key && x.Id == id, ct).ConfigureAwait(false) ?? throw Missing();
            var invite = await db.Set<OrgInvitationRow>().SingleAsync(x => x.TenantId == key && x.Id == app.InvitationId, ct).ConfigureAwait(false);
            if (app.Status == next)
            {
                var existing = approve ? await db.Memberships.Where(x => x.PersonId == app.PersonId).Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct).ConfigureAwait(false) : null;
                return (MemberId: existing, App: app, InvitationHash: invite.TokenHash, NotificationId: (Guid?)null, EmailEnabled: false);
            }
            if (app.Status != "pending_approval") throw Conflict();
            Guid? memberId = null;
            if (approve)
            {
                var person = await IdentityAccountStore.LockPersonAsync(db, app.PersonId, ct).ConfigureAwait(false);
                if (person.Status != AccountStatuses.Active || person.PlatformAccess) throw Conflict();
                app.OrganizationId = input.OrganizationId ?? app.OrganizationId;
                app.PositionId = input.HasPositionId ? input.PositionId : app.PositionId;
                app.RoleId = input.HasRoleId ? input.RoleId : app.RoleId;
                await ValidateRoleAsync(db, key, app.RoleId, ct).ConfigureAwait(false);
                var member = await ProvisionMemberAsync(db, events, tenant, person, app.DisplayName, app.Email, ct).ConfigureAwait(false);
                memberId = member.Id;
                await SetAssignmentAsync(db, events, tenant, member, new(app.OrganizationId, app.PositionId), ct).ConfigureAwait(false);
                await BindMemberRoleAsync(db, key, member, app.RoleId, ct).ConfigureAwait(false);
            }
            app.Status = next; app.ReviewedAt = Now; app.ReviewedBy = actor; app.ReviewNote = OptionalText(input.ReviewNote, 2000);
            var audit = await AuditAsync(db, key, actor, "approval", "invitation." + next, approve ? "批准组织加入申请" : "拒绝组织加入申请", app.Id, ct).ConfigureAwait(false);
            var message = Notify(db, audit, "approval", approve ? "组织加入申请已批准" : "组织加入申请已拒绝", app.DisplayName, "invitations");
            var emailEnabled = approve && (await RulesAsync(db, key, ct).ConfigureAwait(false)).Any(r => r.Category == "approval" && r.EmailEnabled);
            return (MemberId: memberId, App: app, InvitationHash: invite.TokenHash, NotificationId: (Guid?)message.Id, EmailEnabled: emailEnabled);
        }, ct, members: approve).ConfigureAwait(false);

        await Hub.PublishAsync(new(key, null, null, result.InvitationHash, next)).ConfigureAwait(false);
        if (result.EmailEnabled && result.NotificationId is { } notification)
        {
            var error = await TryMailAsync(result.App.Email, "您的组织加入申请已获批准", "<p>您的加入申请已获批准。您现在可以登录工作区。</p>", null, ct).ConfigureAwait(false);
            await ReadAsync(null, db => db.Set<NotificationMessageRow>().Where(x => x.TenantId == key && x.Id == notification)
                .ExecuteUpdateAsync(updates => updates.SetProperty(x => x.EmailStatus, error is null ? "sent" : "failed"), ct), ct).ConfigureAwait(false);
        }
        return approve ? new { membershipId = result.MemberId, status = next } : new { status = next };
    }
}
