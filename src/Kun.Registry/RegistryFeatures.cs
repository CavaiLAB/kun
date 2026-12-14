using System.Data;
using System.Data.Common;
using Kun.Authorization;
using Kun.Core.MultiTenancy;
using Kun.EntityFrameworkCore;
using Kun.Errors;
using Kun.Lifecycle;
using Kun.Plugin.Sdk;
using Kun.Runtime;
using Kun.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Kun.Registry;

/// <summary>注册表功能项端口。执行直接核对权威主库，不订阅挂载补丁、不缓存主体判定。</summary>
public sealed partial class RegistryFeatures : IFeatureGate, IFeaturePolicies, IFeaturePolicyPurge
{
    private readonly FeatureDelivery _delivery;
    private readonly Func<IPluginContext> _source;
    private readonly Func<FeatureSubject?> _current;
    private readonly Func<string, string, bool> _globalReady;
    private readonly FeatureEvaluation _gate;
    private readonly TimeProvider _time;

    /// <summary>宿主注入已核验的部署、活动注册表上下文、当前主体与全局装载器就绪视图。</summary>
    public RegistryFeatures(FeatureDelivery delivery, Func<IPluginContext> source, Func<FeatureSubject?> current,
        Func<string, string, bool> globalReady, TimeProvider? time = null)
    {
        _delivery = delivery ?? throw new ArgumentNullException(nameof(delivery));
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _current = current ?? throw new ArgumentNullException(nameof(current));
        _globalReady = globalReady ?? throw new ArgumentNullException(nameof(globalReady));
        _time = time ?? TimeProvider.System;
        _gate = new FeatureEvaluation(delivery, _time, PrerequisitesAsync, ReadAsync);
    }

    /// <inheritdoc />
    public FeatureBinding? BindingFor(string operation) => _delivery.Ordinary(operation)?.Binding;

    /// <inheritdoc />
    public ValueTask<FeatureDecision> CheckAsync(FeatureRequest request, CancellationToken cancellationToken = default) =>
        _gate.EvaluateAsync(ResolveSubject(request), null, cancellationToken);

    /// <inheritdoc />
    public ValueTask<FeatureDecision> CheckForCommitAsync(FeatureRequest request, DbTransaction transaction, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return _gate.EvaluateAsync(ResolveSubject(request), transaction, cancellationToken);
    }

    private FeatureRequest ResolveSubject(FeatureRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Binding is not null && request.Subject is null ? request with { Subject = _current() } : request;
    }

    private async ValueTask<string?> PrerequisitesAsync(FeatureRequest request, FeatureDelivery.Action action, CancellationToken ct)
    {
        var context = _source();
        var rule = action.Rule;
        var tenant = request.Subject?.TenantId;
        if (Tenant(context) != tenant) return "feature_scope_denied";
        var failure = await ReadyAsync(context, rule, tenant, ct).ConfigureAwait(false);
        if (failure is not null) return failure;
        if (action.Permission is not null)
        {
            if (request.Subject is not { } subject || context.Services.GetService<IPermissionChecker>() is not { } checker)
                return "feature_permission_denied";
            var input = new PermissionRequest(new AuthorizationSubject(subject.Id, subject.TenantId, subject.Kind), action.Permission, request.ResourceId);
            if (!(await checker.CheckAsync(input, ct).ConfigureAwait(false)).Allow) return "feature_permission_denied";
        }
        return Tenant(context) != tenant ? "feature_scope_denied" : null;
    }

    private async ValueTask<string?> ReadyAsync(IPluginContext context, FeatureRule rule, string? tenant, CancellationToken ct)
    {
        if (tenant is null)
            return rule.Preinstalled && _globalReady(rule.Provider, rule.ProviderVersion) ? null : "feature_not_mounted";

        var scope = new ScopeKey("tenant", tenant);
        var view = await context.Registry().GetConfigurationViewAsync(scope, ct).ConfigureAwait(false);
        if (!view.Any(entry => entry.PluginId == rule.Provider && entry.Version == rule.ProviderVersion))
            return "feature_not_mounted";
        var workspace = await context.Scoped(scope).Tenancy().GetByIdAsync(Guid.Parse(tenant), ct).ConfigureAwait(false);
        if (workspace?.Status is not (TenantStatus.Active or TenantStatus.Trial)) return "feature_not_entitled";
        if (rule.Preinstalled) return null;
        var lifecycle = context.Lifecycle();
        var install = await lifecycle.GetInstallAsync(tenant, rule.PluginId, ct).ConfigureAwait(false);
        if (install is not { State: TenantInstallStates.Installed } || install.Version != rule.Version) return "feature_not_entitled";
        var revision = (await lifecycle.GetRevisionsAsync(rule.PluginId, ct).ConfigureAwait(false)).SingleOrDefault(x => x.Version == rule.Version);
        if (revision is null || revision.State == PluginRevisionStates.Retired ||
            revision.Form == "service" && revision.Health != DeploymentHealthStates.Healthy) return "feature_unhealthy";
        var approval = await lifecycle.GetFeatureApprovalAsync(tenant, rule.PluginId, rule.Version, rule.FeatureId, ct).ConfigureAwait(false);
        if (approval?.Approved != true) return approval?.Approved == false ? "feature_rejected" : "feature_pending";
        return null;
    }

    private static string? Tenant(IPluginContext context) => context.Services.GetRequiredService<ITenantContext>().TenantId?.ToString("D");

    private async ValueTask<FeatureProof> ReadAsync(FeatureRule rule, CancellationToken ct)
    {
        var producer = _source();
        var owner = Tenant(producer);
        await using var session = await producer.Data().OpenAsync<RegistryDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        await RequirePrimaryAsync(db, ct).ConfigureAwait(false);
        var platform = rule.Platform ? await SettingAsync(db, rule, false, ct).ConfigureAwait(false) : null;
        var tenant = rule.Tenant ? await SettingAsync(db, rule, true, ct).ConfigureAwait(false) : null;
        await snapshot.CommitAsync(ct).ConfigureAwait(false);
        if (owner != Tenant(producer)) throw Denied();
        return new(platform, tenant);
    }

    private static async Task RequirePrimaryAsync(RegistryDbContext db, CancellationToken ct)
    {
        var primary = await db.Database.SqlQuery<bool>($"""
            SELECT NOT pg_catalog.pg_is_in_recovery() AND pg_catalog.current_setting('transaction_read_only') = 'off' AS "Value"
            """).SingleAsync(ct).ConfigureAwait(false);
        if (!primary) throw Denied();
    }

    private static async Task<FeatureSetting> SettingAsync(RegistryDbContext db, FeatureRule rule, bool tenant, CancellationToken ct)
    {
        if (tenant)
        {
            var row = await db.TenantFeatures.AsNoTracking().SingleOrDefaultAsync(x =>
                x.PluginId == rule.PluginId && x.FeatureId == rule.FeatureId, ct).ConfigureAwait(false);
            if (row is null) return new(0, null);
            if (row.Meaning != rule.Meaning || row.Revision <= 0) throw Denied();
            return new(row.Revision, row.Enabled);
        }
        var platform = await db.PlatformFeatures.AsNoTracking().SingleOrDefaultAsync(x =>
            x.PluginId == rule.PluginId && x.FeatureId == rule.FeatureId, ct).ConfigureAwait(false);
        if (platform is null) return new(0, null);
        if (platform.Meaning != rule.Meaning || platform.Revision <= 0) throw Denied();
        return new(platform.Revision, platform.Enabled);
    }

    // 发布事务取共享锁后从独立的新主库快照读取。不能使用在等待前已经固定的 Serializable 快照。
    // 管理写和 Purge 持排他锁到提交，跨副本共享相同顺序。锁的键不含可由客户端选择的部署或版本。
    internal static async Task BarrierAsync(DbTransaction transaction, string pluginId, bool shared, CancellationToken ct)
    {
        if (transaction is not NpgsqlTransaction { Connection: { } connection } tx) throw Denied();
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = shared
            ? "SELECT pg_catalog.pg_advisory_xact_lock_shared(pg_catalog.hashtextextended(@key,0))"
            : "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@key,0))";
        command.Parameters.AddWithValue("key", "kun.registry.features:" + pluginId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static ErrorException Denied() => new(new Error(PlatformErrors.NotFound));
    private static ErrorException Conflict() => new(new Error(PlatformErrors.Conflict));
}
