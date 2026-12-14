using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using Kun.Plugin.Sdk;

namespace Kun.Registry;

internal sealed record FeatureProof(FeatureSetting? Platform, FeatureSetting? Tenant);

// 不缓存判定，只记住已经看到的修订水位。整个读取从发起到返回受三秒上限约束。
internal sealed class FeatureEvaluation(FeatureDelivery delivery, TimeProvider time,
    Func<FeatureRequest, FeatureDelivery.Action, CancellationToken, ValueTask<string?>> prerequisites,
    Func<FeatureRule, CancellationToken, ValueTask<FeatureProof>> read)
{
    private static readonly TimeSpan MaximumAge = TimeSpan.FromSeconds(3);
    private readonly ConcurrentDictionary<(string? Tenant, string Plugin, string Feature), FeatureSetting> _observed = new();

    internal bool Observe(FeatureRule rule, string? tenant, FeatureSetting proof)
    {
        if (proof.Revision < 0 || proof is { Revision: 0, Enabled: not null }) return false;
        var latest = _observed.AddOrUpdate((tenant, rule.PluginId, rule.FeatureId), proof, (_, known) =>
            known.Revision >= proof.Revision ? known : proof);
        return latest == proof;
    }

    internal static bool PlatformAllows(FeatureRule rule, bool? value) =>
        rule.Platform ? value ?? (rule.Tenant || rule.Default) : rule.Tenant || rule.Default;

    internal static bool TenantAllows(FeatureRule rule, bool? value) => !rule.Tenant || (value ?? rule.Default);

    internal async ValueTask<FeatureDecision> EvaluateAsync(FeatureRequest request, DbTransaction? transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        var trace = Activity.Current?.TraceId is { } id && id != default ? id.ToHexString() : ActivityTraceId.CreateRandom().ToHexString();
        FeatureDecision Decision(bool allowed, string reason, FeatureProof? proof = null) =>
            new(allowed, reason, delivery.Deployment, proof?.Platform?.Revision, proof?.Tenant?.Revision, trace);
        if (string.IsNullOrWhiteSpace(request.Operation)) return Decision(false, "feature_unknown");
        if (request.Binding is not { } binding)
            return delivery.Bound(request.Operation) ? Decision(false, "feature_binding_missing") : Decision(true, "unbound");
        if (delivery.Find(request.Operation, binding) is not { } action) return Decision(false, "feature_unknown");
        var rule = action.Rule;
        if (!rule.Delivered) return Decision(false, "feature_not_delivered");
        var tenant = request.Subject?.TenantId;
        if (request.Subject is null && !action.Anonymous || rule.Tenant && tenant is null ||
            request.Subject is { } subject && (string.IsNullOrWhiteSpace(subject.Id) || subject.Kind is not ("user" or "service" or "agent")) ||
            tenant is not null && (!Guid.TryParseExact(tenant, "D", out var scope) || scope == Guid.Empty || scope.ToString("D") != tenant))
            return Decision(false, "feature_scope_denied");

        const string unavailable = "feature_policy_unverifiable";
        try
        {
            if (transaction is not null)
                await RegistryFeatures.BarrierAsync(transaction, rule.PluginId, true, ct).ConfigureAwait(false);
            if (await prerequisites(request, action, ct).ConfigureAwait(false) is { } refusal) return Decision(false, refusal);
            if (rule.Required) return Decision(true, "required");
            if (!rule.Platform && !rule.Tenant) return Decision(rule.Default, rule.Default ? "allowed" : "feature_disabled_default");

            var started = time.GetTimestamp();
            var wall = time.GetUtcNow();
            using var timeout = new CancellationTokenSource(MaximumAge, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            var proof = await read(rule, linked.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var elapsed = time.GetElapsedTime(started);
            var age = time.GetUtcNow() - wall;
            if (timeout.IsCancellationRequested || elapsed < TimeSpan.Zero || elapsed >= MaximumAge || age < TimeSpan.Zero || age >= MaximumAge ||
                rule.Platform && (proof.Platform is null || !Observe(rule, null, proof.Platform)) ||
                rule.Tenant && (proof.Tenant is null || !Observe(rule, tenant, proof.Tenant))) return Decision(false, unavailable);
            if (!PlatformAllows(rule, proof.Platform?.Enabled)) return Decision(false, "feature_disabled_platform", proof);
            if (!TenantAllows(rule, proof.Tenant?.Enabled)) return Decision(false, "feature_disabled_tenant", proof);
            return Decision(true, "allowed", proof);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return Decision(false, unavailable); }
    }
}
