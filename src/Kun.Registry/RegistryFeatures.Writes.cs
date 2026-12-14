using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Kun.Audit;
using Kun.Authorization;
using Kun.Authorization.Rbac.Abstractions;
using Kun.EntityFrameworkCore;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Kun.Runtime;
using Kun.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Kun.Registry;

public sealed partial class RegistryFeatures
{
    private readonly ConcurrentDictionary<(string? Tenant, string Plugin, string Feature), FeatureAdoption> _progress = new();

    /// <inheritdoc />
    public ValueTask<FeatureSetting> ReadPlatformAsync(FeatureKey key, ICurrentUser user, CancellationToken cancellationToken = default) =>
        ReadSettingAsync(key, false, user, cancellationToken);

    /// <inheritdoc />
    public ValueTask<FeatureSetting> ReadTenantAsync(FeatureKey key, ICurrentUser user, CancellationToken cancellationToken = default) =>
        ReadSettingAsync(key, true, user, cancellationToken);

    /// <inheritdoc />
    public ValueTask<FeaturePublication> PublishPlatformAsync(FeatureKey key, FeatureSetting change, ICurrentUser user, CancellationToken cancellationToken = default) =>
        PublishAsync(key, change, false, user, cancellationToken);

    /// <inheritdoc />
    public ValueTask<FeaturePublication> PublishTenantAsync(FeatureKey key, FeatureSetting change, ICurrentUser user, CancellationToken cancellationToken = default) =>
        PublishAsync(key, change, true, user, cancellationToken);

    private async ValueTask<(FeatureRule Rule, Principal Actor)> AuthorizeAsync(FeatureKey key, bool tenant, bool write, ICurrentUser user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(user);
        var context = _source();
        if (!user.IsAuthenticated || user.Principal is not { Kind: PrincipalKind.User, Actor: null } actor || actor.Subject != user.UserId ||
            string.IsNullOrWhiteSpace(actor.Subject) || actor.Subject.Length > 200 || actor.Subject.Any(char.IsControl) ||
            _current() != new Kun.Plugin.Sdk.FeatureSubject(actor.Subject, actor.TenantId, "user", actor.MembershipId) ||
            tenant != (actor.TenantId is not null) || Tenant(context) != actor.TenantId) throw Denied();
        var subject = new AuthorizationSubject(actor.Subject, actor.TenantId, "user");
        var permission = write ? RegistryDefinition.ScopeWritePermission : RegistryDefinition.ScopeReadPermission;
        if (tenant)
        {
            if (!Guid.TryParseExact(actor.TenantId, "D", out var id) || id == Guid.Empty ||
                context.Services.GetService<IPermissionChecker>() is not { } checker ||
                !(await checker.CheckAsync(new PermissionRequest(subject, permission), ct).ConfigureAwait(false)).Allow) throw Denied();
        }
        else
        {
            var bypass = context.TryInject<ISuperadminBypass>(AuthzDefinition.SuperadminBypassKey) ?? throw Denied();
            if (!(await bypass.AuthorizeAsync(new SuperadminAccess(subject, permission, null, "registry/features", "api"), ct).ConfigureAwait(false)).Allow)
                throw Denied();
        }
        var rule = _delivery.Rule(key);
        if (rule is not { Delivered: true, Required: false } || !(tenant ? rule.Tenant : rule.Platform)) throw Denied();
        if (tenant && await ReadyAsync(context, rule, actor.TenantId, ct).ConfigureAwait(false) is not null) throw Denied();
        Verify(context, user, actor);
        return (rule, actor);
    }

    private void Verify(IPluginContext context, ICurrentUser user, Principal actor)
    {
        if (!user.IsAuthenticated || user.Principal is not { Kind: PrincipalKind.User, Actor: null } current ||
            _current() != new Kun.Plugin.Sdk.FeatureSubject(actor.Subject, actor.TenantId, "user", actor.MembershipId) ||
            current.Subject != actor.Subject || current.TenantId != actor.TenantId || current.MembershipId != actor.MembershipId ||
            current.IdentityRevision != actor.IdentityRevision || user.UserId != actor.Subject || actor.TenantId != Tenant(context)) throw Denied();
    }

    private async ValueTask<FeatureSetting> ReadSettingAsync(FeatureKey key, bool tenant, ICurrentUser user, CancellationToken ct)
    {
        var (rule, principal) = await AuthorizeAsync(key, tenant, false, user, ct).ConfigureAwait(false);
        var context = _source();
        var result = await ReadLayerAsync(context, rule, tenant, ct).ConfigureAwait(false);
        Verify(context, user, principal);
        return result;
    }

    private async Task<FeatureSetting> ReadLayerAsync(IPluginContext context, FeatureRule rule, bool tenant, CancellationToken ct)
    {
        var owner = Tenant(context);
        await using var session = await context.Data().OpenAsync<RegistryDbContext>(ct).ConfigureAwait(false);
        await using var tx = await session.Context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        await RequirePrimaryAsync(session.Context, ct).ConfigureAwait(false);
        var setting = await SettingAsync(session.Context, rule, tenant, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        if (owner != Tenant(context) || !_gate.Observe(rule, tenant ? owner : null, setting)) throw Conflict();
        return setting;
    }

    private async ValueTask<FeaturePublication> PublishAsync(FeatureKey key, FeatureSetting change, bool tenant, ICurrentUser user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        var (rule, actor) = await AuthorizeAsync(key, tenant, true, user, ct).ConfigureAwait(false);
        if (change.Revision is < 0 or long.MaxValue) throw new ErrorException(new Error(PlatformErrors.InputInvalid));
        var context = _source();
        var producer = tenant ? context.Scoped(new ScopeKey("tenant", actor.TenantId!)) : context;
        var audit = producer.TryInject<IAuditService>(AuditDefinition.Key) ?? throw Denied();
        FeatureSetting saved;
        bool changed;
        try
        {
            await using var session = await context.Data().OpenAsync<RegistryDbContext>(ct).ConfigureAwait(false);
            var db = session.Context;
            // 与审计共用串行化事务。同组件的写入、清除和截止检查均经 BarrierAsync。
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);
            await BarrierAsync(tx.GetDbTransaction(), key.PluginId, false, ct).ConfigureAwait(false);
            await RequirePrimaryAsync(db, ct).ConfigureAwait(false);
            var previous = await SettingAsync(db, rule, tenant, ct).ConfigureAwait(false);
            if (previous.Revision != change.Revision || !_gate.Observe(rule, actor.TenantId, previous)) throw Conflict();
            changed = previous.Enabled != change.Enabled;
            saved = changed ? new FeatureSetting(previous.Revision + 1, change.Enabled) : previous;
            if (changed)
            {
                if (tenant && rule.Platform && FeatureEvaluation.TenantAllows(rule, change.Enabled))
                {
                    // 锁前固定的串行化快照可能早于刚提交的平台限制。持锁期间另经新的主库快照核对。
                    var platform = await ReadLayerAsync(context, rule, false, ct).ConfigureAwait(false);
                    if (!FeatureEvaluation.PlatformAllows(rule, platform.Enabled)) throw Denied();
                }
                var occurred = _time.GetUtcNow();
                if (tenant)
                {
                    var row = await db.TenantFeatures.SingleOrDefaultAsync(x => x.PluginId == key.PluginId && x.FeatureId == key.FeatureId, ct).ConfigureAwait(false);
                    if (row is null)
                    {
                        row = new TenantFeatureRow { TenantId = actor.TenantId!, PluginId = key.PluginId, FeatureId = key.FeatureId, Meaning = rule.Meaning };
                        db.TenantFeatures.Add(row);
                    }
                    row.Enabled = saved.Enabled; row.Revision = saved.Revision; row.UpdatedBy = actor.Subject; row.UpdatedAt = occurred;
                }
                else
                {
                    var row = await db.PlatformFeatures.SingleOrDefaultAsync(x => x.PluginId == key.PluginId && x.FeatureId == key.FeatureId, ct).ConfigureAwait(false);
                    if (row is null)
                    {
                        row = new PlatformFeatureRow { PluginId = key.PluginId, FeatureId = key.FeatureId, Meaning = rule.Meaning };
                        db.PlatformFeatures.Add(row);
                    }
                    row.Enabled = saved.Enabled; row.Revision = saved.Revision; row.UpdatedBy = actor.Subject; row.UpdatedAt = occurred;
                }
                await session.SaveChangesAsync(ct).ConfigureAwait(false);
                var payload = JsonSerializer.SerializeToElement(new { _delivery.Deployment, key.PluginId, key.Version, key.FeatureId, previous, saved });
                var digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload)));
                var trace = Activity.Current?.TraceId is { } id && id != default ? id.ToHexString() : ActivityTraceId.CreateRandom().ToHexString();
                var record = new AuditRecord(Guid.CreateVersion7(), actor.TenantId, "user", actor.Subject, null,
                    tenant ? "kun.registry/feature.tenant" : "kun.registry/feature.platform", "v1", digest, "api",
                    "registry/feature:" + key.PluginId + "/" + key.FeatureId, "success", trace, occurred, payload);
                if (tenant) await audit.AppendEnlistedAsync(record, tx.GetDbTransaction(), ct).ConfigureAwait(false);
                else await audit.AppendPlatformEnlistedAsync(context, record, tx.GetDbTransaction(), ct).ConfigureAwait(false);
            }
            Verify(context, user, actor);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException) { throw Conflict(); }
        catch (DbUpdateException error) when (error.InnerException is PostgresException { SqlState: "40001" or "40P01" or "23505" }) { throw Conflict(); }
        catch (PostgresException error) when (error.SqlState is "40001" or "40P01") { throw Conflict(); }

        // 从新会话读回提交的同修订、同内容后才开始保守计时。不能拿事务内 UpdatedAt 代替提交时刻。
        if (await ReadLayerAsync(context, rule, tenant, ct).ConfigureAwait(false) != saved) throw Conflict();
        Verify(context, user, actor);
        return Progress(rule, actor.TenantId, saved) with { Changed = changed };
    }

    /// <summary>只按调用者的真实作用域查询指定修订。没有实例上报的部署不以计时宣称放宽已采用。</summary>
    public async ValueTask<FeaturePublication> StatusAsync(FeatureKey key, long revision, ICurrentUser user, CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(_source());
        var setting = await ReadSettingAsync(key, tenant is not null, user, cancellationToken).ConfigureAwait(false);
        if (revision != setting.Revision) return new(setting, false, "superseded", null);
        return Progress(_delivery.Rule(key)!, tenant, setting);
    }

    private FeaturePublication Progress(FeatureRule rule, string? tenant, FeatureSetting setting)
    {
        if (setting.Revision == 0) return new(setting, false, "unset", null);
        var allows = tenant is null ? FeatureEvaluation.PlatformAllows(rule, setting.Enabled) : FeatureEvaluation.TenantAllows(rule, setting.Enabled);
        var state = _progress.GetOrAdd((tenant, rule.PluginId, rule.FeatureId), _ => new FeatureAdoption(_time));
        state.Committed(setting, !allows, true);
        var evidence = _source().Services.GetService<IFeatureAdoptionSource>();
        if (evidence is null) return state.Inspect(setting.Revision, null);
        try
        {
            var serving = evidence.Serving(_delivery.Deployment, tenant, new(rule.PluginId, rule.Version, rule.FeatureId));
            return state.Inspect(setting.Revision, serving.ToArray());
        }
        catch (Exception)
        {
            // 观测丢失不能变成“采用成功”，也不能把已完成的业务写入报成失败。
            return state.Inspect(setting.Revision, []);
        }
    }

    /// <inheritdoc />
    public async ValueTask PurgeAsync(string tenantId, string pluginId, DbTransaction transaction, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (string.IsNullOrEmpty(tenantId) || Tenant(_source()) != tenantId || string.IsNullOrWhiteSpace(pluginId)) throw Denied();
        await BarrierAsync(transaction, pluginId, false, cancellationToken).ConfigureAwait(false);
        await using var command = ((NpgsqlConnection)transaction.Connection!).CreateCommand();
        command.Transaction = (NpgsqlTransaction)transaction;
        // 仅保留防止旧请求重放的修订水位，不留下用户选择；与安装清除及其审计同一事务。
        command.CommandText = """
            UPDATE plugin_kun_registry.tenant_feature_policies
               SET enabled=NULL, revision=revision+1, updated_by='purge', updated_at=clock_timestamp()
             WHERE tenant_id=@tenant AND plugin_id=@plugin AND enabled IS NOT NULL
            """;
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("plugin", pluginId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
