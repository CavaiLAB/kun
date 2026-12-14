using System.Globalization;
using System.Text.Json;
using Kun.Audit;
using Kun.EntityFrameworkCore;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Kun.Registry;
using Kun.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Lifecycle;

internal sealed partial class LifecycleController
{
    internal const string FeatureAuditCapability = "kun.lifecycle/feature.decide";

    public async ValueTask<FeatureApproval> DecideFeatureAsync(string tenantId, string pluginId, string version,
        FeatureChoice choice, ICurrentUser user, CancellationToken cancellationToken = default)
    {
        CheckManagement(tenantId, pluginId, version, user);
        ArgumentNullException.ThrowIfNull(choice);
        var via = await AuthorizeAsync(tenantId, user, LifecycleDefinition.InstallApprovePermission,
            ApprovalResource(tenantId, pluginId, version), cancellationToken).ConfigureAwait(false);
        var approver = user.Principal!;
        var audit = RequireAudit(tenantId, "feature.decide");
        var rule = Rule(pluginId, version, choice.FeatureId);
        if (choice.ExpectedSequence < 0 || string.IsNullOrWhiteSpace(choice.Basis) || choice.Basis.Length > 256 || choice.Basis.Any(char.IsControl))
            throw new ErrorException(new Error(PlatformErrors.InputInvalid));
        return await Audited(["install", tenantId, pluginId], audit, async session =>
        {
            var db = session.Context;
            var install = await db.Installs.AsNoTracking().SingleOrDefaultAsync(x => x.PluginId == pluginId, cancellationToken).ConfigureAwait(false);
            if (install is { State: TenantInstallStates.Upgrading or TenantInstallStates.Provisioning })
                throw new ErrorException(new Error(LifecycleErrors.InProgress));
            var target = await db.Revisions.AsNoTracking().SingleOrDefaultAsync(x => x.PluginId == pluginId && x.Version == version, cancellationToken).ConfigureAwait(false)
                ?? throw NotFound();
            if (target.State == PluginRevisionStates.Retired) throw NotFound();
            var history = await db.FeatureApprovals.Where(x => x.PluginId == pluginId && x.FeatureId == choice.FeatureId)
                .OrderByDescending(x => x.Sequence).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (history.Any(x => x.Meaning != rule.Meaning)) throw Conflict("已发布功能项不能改变业务含义。");
            var exact = history.SingleOrDefault(x => x.Version == version);
            var previous = exact ?? history.FirstOrDefault();
            if ((previous?.Sequence ?? 0) != choice.ExpectedSequence) throw new ErrorException(new Error(PlatformErrors.Conflict));
            if (exact is not null && Compatible(exact, rule) && exact.TargetRevision == target.Revision &&
                exact.Approved == choice.Approved && exact.Basis == choice.Basis) return (View(exact), (AuditRecord?)null);
            var row = exact ?? new FeatureApprovalRow { TenantId = tenantId, PluginId = pluginId, Version = version, FeatureId = choice.FeatureId };
            if (exact is null) db.FeatureApprovals.Add(row);
            row.SourceVersion = install?.Version;
            row.SourceRevision = install?.Version is not { } from ? null : await db.Revisions.AsNoTracking()
                .Where(x => x.PluginId == pluginId && x.Version == from).Select(x => (int?)x.Revision).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            row.TargetRevision = target.Revision;
            row.Sequence = checked((history.FirstOrDefault()?.Sequence ?? 0) + 1);
            row.Meaning = rule.Meaning;
            row.Required = rule.Required;
            row.Default = rule.Default;
            row.Platform = rule.Platform;
            row.Tenant = rule.Tenant;
            row.Approved = choice.Approved;
            row.Basis = choice.Basis;
            row.DecidedAt = Now();
            row.DecidedBy = approver.Subject;
            row.DecidedVia = via;
            await Save(session, null, cancellationToken).ConfigureAwait(false);
            var payload = JsonSerializer.SerializeToElement(new
            {
                pluginId,
                version,
                choice.FeatureId,
                choice.Approved,
                choice.Basis,
                row.Sequence,
                row.SourceRevision,
                row.TargetRevision,
                row.Meaning,
                row.Required,
                row.Default,
                row.Platform,
                row.Tenant,
                via
            });
            var record = new AuditRecord(Guid.CreateVersion7(), tenantId, approver.Kind == PrincipalKind.User ? "user" : "service", approver.Subject,
                null, FeatureAuditCapability, "v1", Hash([tenantId, pluginId, version, choice.FeatureId, row.Sequence.ToString(CultureInfo.InvariantCulture)]),
                "api", ApprovalResource(tenantId, pluginId, version), "success", Trace(), row.DecidedAt, payload);
            return (View(row), record);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<FeatureApproval?> GetFeatureApprovalAsync(string tenantId, string pluginId, string version, string featureId,
        CancellationToken cancellationToken = default)
    {
        if (tenant.TenantId != CheckTenant(tenantId)) throw NotFound();
        var rule = Rule(pluginId, version, featureId);
        await using var session = await context.Data().OpenAsync<LifecycleDbContext>(cancellationToken).ConfigureAwait(false);
        var db = session.Context;
        var revision = await db.Revisions.AsNoTracking().SingleOrDefaultAsync(x => x.PluginId == pluginId && x.Version == version, cancellationToken)
            .ConfigureAwait(false) ?? throw NotFound();
        var history = await db.FeatureApprovals.AsNoTracking().Where(x => x.PluginId == pluginId && x.FeatureId == featureId)
            .OrderByDescending(x => x.Sequence).ToListAsync(cancellationToken).ConfigureAwait(false);
        return Effective(history, rule, revision.Revision);
    }

    private FeatureRule Rule(string plugin, string version, string feature) =>
        context.Services.GetService<IFeatureDelivery>()?.Rules(plugin, version).SingleOrDefault(x => x.FeatureId == feature && x.Delivered) ?? throw NotFound();

    private static bool Compatible(FeatureApprovalRow row, FeatureRule rule) => row.Meaning == rule.Meaning && row.Required == rule.Required &&
        row.Default == rule.Default && row.Platform == rule.Platform && row.Tenant == rule.Tenant;

    private static FeatureApproval View(FeatureApprovalRow row) => new(row.TenantId, row.PluginId, row.Version, row.FeatureId,
        row.Approved, row.Meaning, row.Required, row.Default, row.Platform, row.Tenant, row.SourceVersion, row.SourceRevision,
        row.TargetRevision, row.DecidedBy, row.DecidedVia, row.DecidedAt, row.Basis, row.Sequence);

    // 先看精确目标，否则只取最近一次。不得跳过较新的否决、待定记录或不兼容范围。
    internal static FeatureApproval? Effective(IReadOnlyCollection<FeatureApprovalRow> history, FeatureRule rule, int revision)
    {
        var rows = history.Where(x => x.PluginId == rule.PluginId && x.FeatureId == rule.FeatureId).ToArray();
        var row = rows.SingleOrDefault(x => x.Version == rule.Version) ?? rows.MaxBy(x => x.Sequence);
        if (row is null) return null;
        var result = View(row);
        return Compatible(row, rule) && (row.Version != rule.Version || row.TargetRevision == revision) ? result : result with { Approved = null };
    }

    private async Task RequireFeatureApproval(LifecycleDbContext db, PluginRevisionRow target, CancellationToken ct)
    {
        var delivery = context.Services.GetService<IFeatureDelivery>();
        if (delivery is null || !delivery.Contains(target.PluginId)) return;
        if (!delivery.Contains(target.PluginId, target.Version)) throw Conflict("目标修订没有交付清单。");
        var declarations = delivery.Rules(target.PluginId, target.Version);
        var source = await db.Installs.AsNoTracking().Where(x => x.PluginId == target.PluginId).Select(x => x.Version).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        var prior = source is null ? [] : delivery.Rules(target.PluginId, source);
        var history = await db.FeatureApprovals.AsNoTracking().Where(x => x.PluginId == target.PluginId).ToListAsync(ct).ConfigureAwait(false);
        foreach (var rule in declarations)
        {
            if (rule.Preinstalled) continue;
            if (history.Any(row => row.FeatureId == rule.FeatureId && row.Meaning != rule.Meaning)) throw Conflict("功能项含义冲突。");
            var previous = prior.SingleOrDefault(x => x.FeatureId == rule.FeatureId);
            var changed = previous is not null && previous.Required != rule.Required;
            if (!rule.Required && !changed) continue;
            var approval = Effective(history, rule, target.Revision);
            if (source is null && approval is null && rule.Delivered) continue;
            if (!rule.Delivered || approval is not { Approved: true } || changed && approval.TargetRevision != target.Revision)
                throw new ErrorException(new Error(LifecycleErrors.PermissionsUnapproved, new Dictionary<string, string> { ["missing"] = "feature:" + rule.FeatureId }));
        }
    }

    // 首次开通的交付范围与安装审计共同提交。只有从未开通过的租户可采用该基线。
    // 写入的是允许参与判定的范围，实际开关仍逐次读取。保留安装版本的重装不得补批新增项。
    private async Task<string?> RecordInitialFeaturesAsync(LifecycleDbContext db, TenantInstallRow install, string version, string actor, CancellationToken ct)
    {
        var delivery = context.Services.GetService<IFeatureDelivery>();
        if (install.Version is not null || delivery is null || !delivery.Contains(install.PluginId, version)) return null;
        var rules = delivery.Rules(install.PluginId, version).Where(r => r.Delivered && !r.Preinstalled).ToArray();
        if (rules.Length == 0) return null;
        var revision = await db.Revisions.AsNoTracking().Where(r => r.PluginId == install.PluginId && r.Version == version)
            .Select(r => r.Revision).SingleAsync(ct).ConfigureAwait(false);
        var history = await db.FeatureApprovals.AsNoTracking().Where(x => x.PluginId == install.PluginId)
            .Select(x => x.FeatureId).ToListAsync(ct).ConfigureAwait(false);
        foreach (var rule in rules.Where(r => !history.Contains(r.FeatureId)))
            db.FeatureApprovals.Add(new FeatureApprovalRow
            {
                TenantId = install.TenantId,
                PluginId = rule.PluginId,
                Version = version,
                FeatureId = rule.FeatureId,
                Meaning = rule.Meaning,
                Default = rule.Default,
                Required = rule.Required,
                Platform = rule.Platform,
                Tenant = rule.Tenant,
                TargetRevision = revision,
                Sequence = 1,
                Approved = true,
                Basis = delivery.Deployment,
                DecidedBy = actor,
                DecidedVia = "provision",
                DecidedAt = Now()
            });
        return delivery.Deployment;
    }

    private async Task PurgeFeaturesAsync(LifecycleDbContext db, string tenantId, string pluginId, CancellationToken ct)
    {
        if (context.Services.GetService<IFeaturePolicyPurge>() is { } policies)
            await policies.PurgeAsync(tenantId, pluginId, db.Database.CurrentTransaction!.GetDbTransaction(), ct).ConfigureAwait(false);
        else if (context.Services.GetService<IFeatureDelivery>()?.Contains(pluginId) == true) throw NotFound();
        await db.FeatureApprovals.Where(row => row.PluginId == pluginId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }
}
