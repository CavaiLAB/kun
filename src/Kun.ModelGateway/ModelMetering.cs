using System.Globalization;
using Kun.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Kun.ModelGateway;

internal sealed record ModelLimitInput(string? Actor, string? ModelGroup, bool? Enabled, string? Period, decimal? Credits,
    decimal? DefaultMemberCredits, long? TokensPerMinute);
internal sealed record CallMeter(Guid Id, Guid Tenant, string Actor, string Model, string Group, DateTimeOffset At,
    long EstimatedInput, ModelCapabilities? Capabilities);

internal sealed partial class ModelCatalog
{
    internal async Task<object> ReadLimitsAsync(CancellationToken ct, Guid? tenant = null)
    {
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var items = await session.Context.ModelLimits.AsNoTracking()
            .Where(row => tenant == null || row.TenantId == tenant)
            .OrderBy(row => row.TenantId).ThenBy(row => row.Actor).ThenBy(row => row.ModelGroup)
            .Select(row => new
            {
                Scope = row.TenantId == Guid.Empty ? "platform" : row.TenantId.ToString(),
                row.Actor,
                row.ModelGroup,
                row.Enabled,
                row.Period,
                row.Credits,
                row.DefaultMemberCredits,
                row.TokensPerMinute
            }).ToArrayAsync(ct).ConfigureAwait(false);
        return new { Items = items };
    }

    internal static Guid LimitScope(string scope)
    {
        var tenant = Guid.Empty;
        if (scope != "platform" && (!Guid.TryParseExact(scope, "D", out tenant) || tenant == Guid.Empty))
            throw CatalogRules.Invalid("scope");
        return tenant;
    }

    internal static async Task SaveLimitAsync(ModelCatalogDbContext db, Guid tenant, ModelLimitInput input, CancellationToken ct,
        bool allocationOnly = false)
    {
        var actor = input.Actor?.Trim() ?? "";
        var group = input.ModelGroup?.Trim() ?? "";
        if (actor.Length > 200 || actor.Any(char.IsControl) || (tenant == Guid.Empty && actor.Length != 0))
            throw CatalogRules.Invalid("actor");
        if (group.Length != 0) CatalogRules.Id(group);
        if (input.Period is not (null or "day" or "week" or "month") ||
            input.Credits is < 0 or > 1_000_000_000_000m || input.DefaultMemberCredits is < 0 or > 1_000_000_000_000m ||
            input.TokensPerMinute is < 0 or > 1_000_000_000_000L ||
            ((actor.Length != 0 || group.Length != 0) && (input.Enabled is not null || input.Period is not null)) ||
            (allocationOnly && (input.Enabled is not null || input.Period is not null || input.TokensPerMinute is not null ||
                (actor.Length == 0 && input.Credits is not null) || (actor.Length != 0 && input.DefaultMemberCredits is not null))) ||
            (actor.Length == 0 && group.Length != 0 && input.Credits is not null))
            throw CatalogRules.Invalid("limits");

        var row = await db.ModelLimits.FindAsync([tenant, actor, group], ct).ConfigureAwait(false);
        if (row is null)
        {
            row = new ModelLimit { TenantId = tenant, Actor = actor, ModelGroup = group };
            db.ModelLimits.Add(row);
        }
        if (!allocationOnly)
        {
            row.Enabled = input.Enabled;
            row.Period = input.Period;
            row.TokensPerMinute = input.TokensPerMinute is 0 ? null : input.TokensPerMinute;
        }
        if (!allocationOnly || actor.Length != 0) row.Credits = input.Credits;
        row.DefaultMemberCredits = input.DefaultMemberCredits;
    }

    internal async Task<CallMeter> BeginMeterAsync(HttpContext http, Guid tenant, string actor, CatalogModel model,
        long estimatedInput, long plannedOutput, CancellationToken ct)
    {
        RequireTenant(tenant);
        var now = DateTimeOffset.UtcNow;
        var capabilities = model.Capabilities;
        var meter = new CallMeter(Guid.CreateVersion7(), tenant, actor, model.Name, capabilities?.QuotaGroup ?? model.Name, now, estimatedInput, capabilities);
        var plannedTokens = estimatedInput + plannedOutput;
        var plannedCredits = ModelCreditCalculation.Credits(capabilities, estimatedInput, plannedOutput, 0, now);
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await MeterLockAsync(db, tenant, ct).ConfigureAwait(false);
        await db.ModelUsageReservations.Where(row => row.TenantId == tenant && row.ExpiresAt <= now)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        var limits = await LimitsAsync(db, tenant, actor, ct).ConfigureAwait(false);
        var tenantRule = Rule(limits, tenant);
        var platformRule = Rule(limits, Guid.Empty);

        if (tenantRule?.Enabled ?? platformRule?.Enabled ?? false)
        {
            var (start, reset) = ModelCreditCalculation.Period(tenantRule?.Period ?? platformRule?.Period, now);
            await CheckCredits(TenantCredits(tenantRule, platformRule), start, reset).ConfigureAwait(false);
            await CheckCredits(MemberCredits(limits, meter), start, reset, actor, meter.Group).ConfigureAwait(false);
        }

        var minute = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 60 * 60);
        var tenantTpm = tenantRule?.TokensPerMinute ?? platformRule?.TokensPerMinute;
        var groupTpm = Rule(limits, tenant, group: meter.Group)?.TokensPerMinute ?? Rule(limits, Guid.Empty, group: meter.Group)?.TokensPerMinute;
        var modelTpm = capabilities?.Tpm is > 0 and var modelRate ? (long)(modelRate * 1_000_000m) : (long?)null;
        await CheckTpm(Minimum(tenantTpm, platformRule?.TokensPerMinute)).ConfigureAwait(false);
        await CheckTpm(groupTpm, group: meter.Group).ConfigureAwait(false);
        await CheckTpm(modelTpm, name: meter.Model).ConfigureAwait(false);
        await CheckTpm(Rule(limits, tenant, actor)?.TokensPerMinute, member: actor).ConfigureAwait(false);
        await CheckTpm(Rule(limits, tenant, actor, meter.Group)?.TokensPerMinute, member: actor, group: meter.Group).ConfigureAwait(false);

        db.ModelUsageReservations.Add(new ModelUsageReservation
        {
            Id = meter.Id,
            TenantId = tenant,
            Actor = actor,
            ModelName = meter.Model,
            ModelGroup = meter.Group,
            At = now,
            ExpiresAt = now.AddMinutes(11),
            Tokens = plannedTokens,
            Credits = plannedCredits
        });
        await session.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return meter;

        async Task CheckCredits(decimal? cap, DateTimeOffset start, DateTimeOffset reset, string? member = null, string? group = null)
        {
            if (cap is null) return;
            var used = await CreditUseAsync(db, meter, start, member, group, ct).ConfigureAwait(false);
            if (used >= cap || used + plannedCredits > cap) throw Limited(http, "insufficient_quota", reset, now);
        }

        async Task CheckTpm(long? cap, string? member = null, string? group = null, string? name = null)
        {
            if (cap is null) return;
            var (events, reserved) = UsageWindow(db, meter, minute, member, group, name);
            var actual = await events.SumAsync(row => row.InputTokens + row.OutputTokens, ct).ConfigureAwait(false);
            var pending = await reserved.SumAsync(row => row.Tokens, ct).ConfigureAwait(false);
            if (actual + pending + plannedTokens > cap) throw Limited(http, "rate_limit_exceeded", minute.AddMinutes(1), now);
        }
    }

    internal async Task FinishMeterAsync(CallMeter meter, long? input, long? output, long cached, long estimatedOutput,
        bool charge, GpuWorksUsageReceipt? receipt, CancellationToken ct)
    {
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await MeterLockAsync(db, meter.Tenant, ct).ConfigureAwait(false);
        await db.ModelUsageReservations.Where(row => row.Id == meter.Id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        if (charge && !await db.MeterEvents.AnyAsync(row => row.Id == meter.Id, ct).ConfigureAwait(false))
        {
            var actualInput = input ?? meter.EstimatedInput;
            var actualOutput = output ?? estimatedOutput;
            db.MeterEvents.Add(new ModelMeterEvent
            {
                Id = meter.Id,
                TenantId = meter.Tenant,
                Actor = meter.Actor,
                ModelName = meter.Model,
                ModelGroup = meter.Group,
                At = meter.At,
                Source = input.HasValue && output.HasValue ? "reported" : "estimated",
                InputTokens = actualInput,
                OutputTokens = actualOutput,
                CachedTokens = Math.Min(cached, actualInput),
                Credits = ModelCreditCalculation.Credits(meter.Capabilities, actualInput, actualOutput, cached, meter.At)
            });
            if (receipt is not null) db.GpuWorksUsage.Add(receipt);
        }
        await session.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    internal async Task<object> ReadMyQuotaAsync(Guid tenant, string actor, CancellationToken ct)
    {
        RequireTenant(tenant);
        var now = DateTimeOffset.UtcNow;
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        await using var snapshot = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        var limits = await LimitsAsync(db, tenant, actor, ct).ConfigureAwait(false);
        var policy = Rule(limits, tenant);
        var fallback = Rule(limits, Guid.Empty);
        var enabled = policy?.Enabled ?? fallback?.Enabled ?? false;
        var period = policy?.Period ?? fallback?.Period ?? "week";
        var (start, reset) = ModelCreditCalculation.Period(period, now);
        var tenantMeter = new CallMeter(Guid.Empty, tenant, actor, "", "", now, 0, null);
        decimal? tenantRemaining = null;
        var tenantLow = false;
        if (TenantCredits(policy, fallback) is { } tenantCap)
        {
            tenantRemaining = Math.Max(0, tenantCap - await CreditUseAsync(db, tenantMeter, start, null, null, ct).ConfigureAwait(false));
            tenantLow = tenantRemaining <= tenantCap * .1m;
        }
        var models = await Visible(db, tenant, await ActiveUpstreamIdsAsync(db, ct).ConfigureAwait(false)).ToArrayAsync(ct).ConfigureAwait(false);
        var items = new List<object>();
        foreach (var group in models.GroupBy(model => model.Capabilities?.QuotaGroup ?? model.Name, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var meter = new CallMeter(Guid.Empty, tenant, actor, group.First().Name, group.Key, now, 0, null);
            var credits = MemberCredits(limits, meter);
            var (events, pending) = UsageWindow(db, meter, start, actor, meter.Group);
            var used = await events.SumAsync(row => row.Credits, ct).ConfigureAwait(false);
            decimal? remaining = credits is { } cap
                ? Math.Max(0, cap - used - await pending.SumAsync(row => row.Credits, ct).ConfigureAwait(false)) : null;
            var low = tenantLow || (remaining is { } left && credits is { } total && left <= total * .1m);
            remaining = Minimum(remaining, tenantRemaining);
            items.Add(new { Group = group.Key, Models = group.Select(model => model.Name).ToArray(), UsedCredits = used, RemainingCredits = remaining, Low = low });
        }
        await snapshot.CommitAsync(ct).ConfigureAwait(false);
        return new { Enabled = enabled, Period = period, ResetAt = reset, Items = items };
    }

    private static Task<int> MeterLockAsync(ModelCatalogDbContext db, Guid tenant, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""SELECT pg_advisory_xact_lock(hashtextextended({"model-credits:" + tenant.ToString("D")}, 0))""", ct);

    private static Task<ModelLimit[]> LimitsAsync(ModelCatalogDbContext db, Guid tenant, string actor, CancellationToken ct) =>
        db.ModelLimits.AsNoTracking().Where(row => (row.TenantId == tenant || row.TenantId == Guid.Empty) &&
            (row.Actor == "" || row.Actor == actor)).ToArrayAsync(ct);

    private static ModelLimit? Rule(IEnumerable<ModelLimit> rules, Guid tenant, string actor = "", string group = "") =>
        rules.FirstOrDefault(row => row.TenantId == tenant && row.Actor == actor && row.ModelGroup == group);

    private static decimal? TenantCredits(ModelLimit? tenant, ModelLimit? platform) => Minimum(tenant?.Credits, platform?.Credits);

    private static T? Minimum<T>(T? first, T? second) where T : struct, IComparable<T> =>
        first is null ? second : second is null || first.Value.CompareTo(second.Value) <= 0 ? first : second;

    private static decimal? MemberCredits(ModelLimit[] rules, CallMeter meter) =>
        Rule(rules, meter.Tenant, meter.Actor, meter.Group)?.Credits ?? Rule(rules, meter.Tenant, meter.Actor)?.Credits ??
        Rule(rules, meter.Tenant, group: meter.Group)?.DefaultMemberCredits ?? Rule(rules, meter.Tenant)?.DefaultMemberCredits ??
        Rule(rules, Guid.Empty, group: meter.Group)?.DefaultMemberCredits ?? Rule(rules, Guid.Empty)?.DefaultMemberCredits;

    private static (IQueryable<ModelMeterEvent> Events, IQueryable<ModelUsageReservation> Reservations) UsageWindow(
        ModelCatalogDbContext db, CallMeter meter, DateTimeOffset start, string? actor, string? group, string? model = null) =>
        (db.MeterEvents.AsNoTracking().Where(row => row.TenantId == meter.Tenant && row.At >= start &&
            (actor == null || row.Actor == actor) && (group == null || row.ModelGroup == group) && (model == null || row.ModelName == model)),
        db.ModelUsageReservations.AsNoTracking().Where(row => row.TenantId == meter.Tenant && row.At >= start && row.ExpiresAt > meter.At &&
            (actor == null || row.Actor == actor) && (group == null || row.ModelGroup == group) && (model == null || row.ModelName == model)));

    private static async Task<decimal> CreditUseAsync(ModelCatalogDbContext db, CallMeter meter, DateTimeOffset start, string? actor, string? group, CancellationToken ct)
    {
        var (events, pending) = UsageWindow(db, meter, start, actor, group);
        return await events.Select(row => row.Credits).Concat(pending.Select(row => row.Credits)).SumAsync(ct).ConfigureAwait(false);
    }

    private static ErrorException Limited(HttpContext http, string reason, DateTimeOffset reset, DateTimeOffset now)
    {
        http.Response.Headers.RetryAfter = Math.Max(1, (long)Math.Ceiling((reset - now).TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        http.Response.Headers["X-Quota-Reset"] = reset.ToString("O", CultureInfo.InvariantCulture);
        return new ErrorException(new Error(PlatformErrors.RateLimited) { Pointer = "#/quota/" + reason });
    }
}
