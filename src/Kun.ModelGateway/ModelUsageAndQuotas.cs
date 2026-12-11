using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kun.EntityFrameworkCore;
using Kun.Errors;
using Microsoft.EntityFrameworkCore;

namespace Kun.ModelGateway;

internal sealed record QuotaTierInput(
    string Id,
    string Name,
    string? Description,
    string Period,
    long? TokenLimit,
    decimal? CreditLimit,
    int AlertPercent,
    string? MaxReasoningEffort,
    bool IsDefault,
    int SortOrder,
    int Revision);

internal sealed record QuotaPolicyInput(
    Guid? TenantId,
    string DefaultTierId,
    bool EnforceQuota,
    int Revision);

internal sealed record UserQuotaInput(
    Guid TenantId,
    string? DisplayName,
    string? Handle,
    string? TierId,
    long BonusTokens,
    decimal BonusCredits,
    long? CustomTokenLimit,
    decimal? CustomCreditLimit,
    bool Suspended,
    string? Note,
    bool ResetCycle,
    int Revision);

internal sealed record ModelBreakdownEntry(int Requests, long Tokens, decimal Credits);

internal sealed record UserLeaderboardEntry(
    Guid TenantId,
    string Subject,
    string? DisplayName,
    string? Handle,
    string TierId,
    string TierName,
    string Period,
    long TotalTokens,
    decimal TotalCredits,
    int Requests,
    long CycleTokens,
    decimal CycleCredits,
    long? TokenLimit,
    decimal? CreditLimit,
    long BonusTokens,
    decimal BonusCredits,
    long? CustomTokenLimit,
    decimal? CustomCreditLimit,
    double? TokenUsagePercent,
    double? CreditUsagePercent,
    long PeakDailyTokens,
    long LongestTaskDurationMs,
    int LongestStreakDays,
    int CurrentStreakDays,
    bool Suspended,
    bool AlertTriggered,
    string? LastActiveDay,
    int QuotaRevision);

internal sealed record ChatMeteringRecord(
    Guid TenantId,
    string Subject,
    string LogicalModel,
    string UpstreamId,
    bool Streaming,
    string ReasoningEffort,
    bool FastMode,
    long PromptTokens,
    long CompletionTokens,
    long CachedTokens,
    long TotalTokens,
    decimal Credits,
    long DurationMs,
    DateTimeOffset OccurredAt,
    string RequestId = "",
    string ServedModel = "",
    string? SessionId = null,
    string? SessionTitle = null,
    string? ParentSessionId = null,
    int TurnNumber = 0,
    int StepNumber = 0,
    string AgentRole = "main",
    string RunMode = "default",
    string RuntimeHost = "desktop",
    string DshVersion = "",
    int ToolsCount = 0,
    long CacheWriteTokens = 0,
    long ReasoningTokens = 0,
    int TtftMs = 0,
    int DecodeMs = 0,
    int RetryCount = 0,
    int HttpStatus = 200,
    string FinishReason = "stop",
    string? ErrorCode = null);

internal static class ModelUsageAndQuotas
{
    private static readonly TimeSpan BusinessOffset = TimeSpan.FromHours(8);
    private static readonly string[] AllowedPeriods = ["daily", "monthly", "quarterly", "total"];
    private static readonly string[] EffortOrder = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];

    internal static QuotaTierRow[] StarterTiers(DateTimeOffset now) =>
    [
        new()
        {
            Id = "free",
            Name = "基础体验档",
            Description = "适合初次试用与轻量问答，含基础月度 Token 与积分额度",
            Period = "monthly",
            TokenLimit = 5_000_000L,
            CreditLimit = 500m,
            AlertPercent = 80,
            MaxReasoningEffort = null,
            IsDefault = false,
            IsBuiltin = true,
            SortOrder = 10,
            Revision = 1,
            UpdatedAt = now
        },
        new()
        {
            Id = "standard",
            Name = "标准协作档",
            Description = "面向企业日常办公协同与资料处理的默认额度档位",
            Period = "monthly",
            TokenLimit = 50_000_000L,
            CreditLimit = 5_000m,
            AlertPercent = 80,
            MaxReasoningEffort = null,
            IsDefault = true,
            IsBuiltin = true,
            SortOrder = 20,
            Revision = 1,
            UpdatedAt = now
        },
        new()
        {
            Id = "pro",
            Name = "专业研发档",
            Description = "面向高频编码、多智能体编排与复杂应用构建成员",
            Period = "monthly",
            TokenLimit = 300_000_000L,
            CreditLimit = 30_000m,
            AlertPercent = 85,
            MaxReasoningEffort = null,
            IsDefault = false,
            IsBuiltin = true,
            SortOrder = 30,
            Revision = 1,
            UpdatedAt = now
        },
        new()
        {
            Id = "flagship",
            Name = "旗舰专家档",
            Description = "面向重度长任务、深度推理与核心自动化产线负责人",
            Period = "monthly",
            TokenLimit = 2_000_000_000L,
            CreditLimit = 200_000m,
            AlertPercent = 90,
            MaxReasoningEffort = null,
            IsDefault = false,
            IsBuiltin = true,
            SortOrder = 40,
            Revision = 1,
            UpdatedAt = now
        },
        new()
        {
            Id = "unlimited",
            Name = "无限制特批档",
            Description = "仅做 Token 与积分统计归集，不设调用上限",
            Period = "total",
            TokenLimit = null,
            CreditLimit = null,
            AlertPercent = 90,
            MaxReasoningEffort = null,
            IsDefault = false,
            IsBuiltin = true,
            SortOrder = 50,
            Revision = 1,
            UpdatedAt = now
        }
    ];

    internal static string BusinessDay(DateTimeOffset timestamp) =>
        timestamp.ToOffset(BusinessOffset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static (string StartDay, DateTimeOffset StartInstant) CycleWindow(string period, DateTimeOffset now, DateTimeOffset? manualResetAt)
    {
        var local = now.ToOffset(BusinessOffset);
        var periodStart = period switch
        {
            "daily" => new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, BusinessOffset),
            "quarterly" => new DateTimeOffset(local.Year, ((local.Month - 1) / 3) * 3 + 1, 1, 0, 0, 0, BusinessOffset),
            "total" => new DateTimeOffset(2000, 1, 1, 0, 0, 0, BusinessOffset),
            _ => new DateTimeOffset(local.Year, local.Month, 1, 0, 0, 0, BusinessOffset)
        };
        var effectiveStart = manualResetAt.HasValue && manualResetAt.Value > periodStart ? manualResetAt.Value : periodStart;
        return (BusinessDay(effectiveStart), effectiveStart);
    }

    internal static async Task<IReadOnlyList<QuotaTierRow>> EnsureTiersAsync(ModelCatalogDbContext db, CancellationToken ct)
    {
        var existing = await db.QuotaTiers.OrderBy(x => x.SortOrder).ThenBy(x => x.Id).ToListAsync(ct).ConfigureAwait(false);
        if (existing.Count > 0) return existing;
        var starters = StarterTiers(DateTimeOffset.UtcNow);
        db.QuotaTiers.AddRange(starters);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return starters;
    }

    internal static async Task EnforceBeforeChatAsync(
        IDataService data,
        Guid tenant,
        string subject,
        string? requestedEffort,
        CancellationToken ct)
    {
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        var tiers = await db.QuotaTiers.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        if (tiers.Count == 0) tiers = [.. StarterTiers(DateTimeOffset.UtcNow)];

        var tenantKey = tenant.ToString("D");
        var policies = await db.QuotaPolicies.AsNoTracking()
            .Where(x => x.ScopeKey == tenantKey || x.ScopeKey == "platform")
            .ToListAsync(ct).ConfigureAwait(false);
        var policy = policies.FirstOrDefault(x => x.ScopeKey == tenantKey)
            ?? policies.FirstOrDefault(x => x.ScopeKey == "platform");
        var enforce = policy?.EnforceQuota ?? true;
        var defaultTierId = policy?.DefaultTierId
            ?? tiers.FirstOrDefault(x => x.IsDefault)?.Id
            ?? "standard";

        var userQuota = await db.UserQuotas.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenant && x.Subject == subject, ct).ConfigureAwait(false);
        if (userQuota?.Suspended == true)
            throw new ErrorException(new Error(PlatformErrors.AuthzDenied) { Pointer = "#/quota/suspended" });

        var tierId = !string.IsNullOrWhiteSpace(userQuota?.TierId) ? userQuota.TierId : defaultTierId;
        var tier = tiers.FirstOrDefault(x => x.Id == tierId)
            ?? tiers.FirstOrDefault(x => x.IsDefault)
            ?? tiers[0];

        if (!string.IsNullOrEmpty(tier.MaxReasoningEffort) && !string.IsNullOrEmpty(requestedEffort))
        {
            var capIdx = Array.IndexOf(EffortOrder, tier.MaxReasoningEffort);
            var reqIdx = Array.IndexOf(EffortOrder, NormalizeEffort(requestedEffort, false, ""));
            if (capIdx >= 0 && reqIdx > capIdx)
                throw new ErrorException(new Error(PlatformErrors.InputInvalid) { Pointer = "#/quota/reasoningEffort" });
        }

        if (!enforce) return;

        var baseTokenLimit = userQuota?.CustomTokenLimit ?? tier.TokenLimit;
        var baseCreditLimit = userQuota?.CustomCreditLimit ?? tier.CreditLimit;
        var tokenLimit = baseTokenLimit.HasValue ? Math.Max(0L, baseTokenLimit.Value + (userQuota?.BonusTokens ?? 0L)) : (long?)null;
        var creditLimit = baseCreditLimit.HasValue ? Math.Max(0m, baseCreditLimit.Value + (userQuota?.BonusCredits ?? 0m)) : (decimal?)null;
        if (!tokenLimit.HasValue && !creditLimit.HasValue) return;

        var now = DateTimeOffset.UtcNow;
        var (usedTokens, usedCredits) = await ComputeCycleUsageAsync(db, tenant, subject, tier.Period, now, userQuota?.CycleResetAt, ct).ConfigureAwait(false);
        if (tokenLimit.HasValue && usedTokens >= tokenLimit.Value)
            throw new ErrorException(new Error(PlatformErrors.RateLimited) { Pointer = "#/quota/tokens" });
        if (creditLimit.HasValue && usedCredits >= creditLimit.Value)
            throw new ErrorException(new Error(PlatformErrors.RateLimited) { Pointer = "#/quota/credits" });
    }

    private static async Task<(long Tokens, decimal Credits)> ComputeCycleUsageAsync(
        ModelCatalogDbContext db,
        Guid tenant,
        string subject,
        string period,
        DateTimeOffset now,
        DateTimeOffset? resetAt,
        CancellationToken ct)
    {
        var (startDay, startInstant) = CycleWindow(period, now, resetAt);
        if (resetAt.HasValue && BusinessDay(resetAt.Value) == startDay)
        {
            var events = await db.UsageEvents.AsNoTracking()
                .Where(x => x.TenantId == tenant && x.Subject == subject && x.OccurredAt >= startInstant)
                .Select(x => new { x.TotalTokens, x.Credits })
                .ToListAsync(ct).ConfigureAwait(false);
            return (events.Sum(x => x.TotalTokens), events.Sum(x => x.Credits));
        }
#pragma warning disable CA1309 // EF Core LINQ 表达式需翻译为 SQL 字符串比较，Day 格式固定为 ASCII yyyy-MM-dd
        var rows = await db.UsageDaily.AsNoTracking()
            .Where(x => x.TenantId == tenant && x.Subject == subject && string.Compare(x.Day, startDay) >= 0)
            .Select(x => new { x.TotalTokens, x.Credits })
            .ToListAsync(ct).ConfigureAwait(false);
#pragma warning restore CA1309
        return (rows.Sum(x => x.TotalTokens), rows.Sum(x => x.Credits));
    }

    internal static decimal ComputeCredits(ModelCapabilities? capabilities, long promptTokens, long completionTokens, long cachedTokens, DateTimeOffset occurredAt)
    {
        var policy = capabilities?.Credits;
        if (policy is null) return 0m;
        CreditRates? rates;
        if (policy.Mode == "peak" && policy.Windows is { Length: > 0 } windows)
        {
            var local = occurredAt.ToOffset(BusinessOffset);
            var isoDay = local.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)local.DayOfWeek;
            var clock = local.ToString("HH:mm", CultureInfo.InvariantCulture);
            var inPeak = windows.Any(w => w.Days.Contains(isoDay) &&
                string.CompareOrdinal(clock, w.Start) >= 0 &&
                string.CompareOrdinal(clock, w.End) < 0);
            rates = inPeak ? policy.Peak : policy.OffPeak;
        }
        else
        {
            rates = policy.Unified;
        }
        if (rates is null) return 0m;
        var safeCached = Math.Clamp(cachedTokens, 0L, Math.Max(0L, promptTokens));
        var uncachedInput = Math.Max(0L, promptTokens - safeCached);
        var inputRate = rates.Input ?? 0m;
        var cacheRate = rates.Cache ?? inputRate;
        var outputRate = rates.Output ?? 0m;
        var raw = (uncachedInput * inputRate + safeCached * cacheRate + Math.Max(0L, completionTokens) * outputRate) / 1_000_000m;
        return decimal.Round(Math.Max(0m, raw), 6);
    }

    internal static string NormalizeEffort(string? rawEffort, bool hasReasoningOutput, string modelName)
    {
        if (!string.IsNullOrWhiteSpace(rawEffort))
        {
            var lower = rawEffort.Trim().ToLowerInvariant();
            if (EffortOrder.Contains(lower, StringComparer.Ordinal)) return lower;
        }
        if (hasReasoningOutput || modelName.Contains("reasoner", StringComparison.OrdinalIgnoreCase) ||
            modelName.Contains("r1", StringComparison.OrdinalIgnoreCase) ||
            modelName.Contains("thinking", StringComparison.OrdinalIgnoreCase))
        {
            return "high";
        }
        return "none";
    }

    internal static bool IsFastMode(string normalizedEffort, string modelName) =>
        normalizedEffort is "none" or "minimal" or "low" ||
        modelName.Contains("flash", StringComparison.OrdinalIgnoreCase) ||
        modelName.Contains("fast", StringComparison.OrdinalIgnoreCase) ||
        modelName.Contains("mini", StringComparison.OrdinalIgnoreCase) ||
        modelName.Contains("lite", StringComparison.OrdinalIgnoreCase);

    internal static long EstimateTextTokens(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0L;
        long cjk = 0;
        long other = 0;
        foreach (var ch in text)
        {
            if (ch >= 0x2E80) cjk++;
            else other++;
        }
        return Math.Max(1L, cjk + (other + 3) / 4);
    }

    internal static long EstimatePromptTokens(JsonObject input)
    {
        long total = 0;
        if (input["messages"] is JsonArray messages)
        {
            foreach (var item in messages)
            {
                if (item is not JsonObject msg) continue;
                total += 4;
                if (msg["content"] is JsonValue val && val.TryGetValue<string>(out var str))
                    total += EstimateTextTokens(str);
                else if (msg["content"] is JsonArray parts)
                {
                    foreach (var part in parts)
                    {
                        if (part is JsonObject obj && (string?)obj["type"] == "text" && obj["text"] is JsonValue t && t.TryGetValue<string>(out var pt))
                            total += EstimateTextTokens(pt);
                        else if (part is JsonObject img && (string?)img["type"] == "image_url")
                            total += 256;
                    }
                }
                if (msg["tool_calls"] is JsonArray calls)
                    total += EstimateTextTokens(calls.ToJsonString());
            }
        }
        if (input["tools"] is JsonArray tools && tools.Count > 0)
            total += EstimateTextTokens(tools.ToJsonString());
        return Math.Max(1L, total);
    }

    internal static (long PromptTokens, long CompletionTokens, long CachedTokens, long TotalTokens, bool HasReasoning) ExtractUsage(
        JsonObject? usageNode,
        long fallbackPrompt,
        long fallbackCompletion,
        bool observedReasoning)
    {
        if (usageNode is not null)
        {
            var prompt = (long?)usageNode["prompt_tokens"] ?? 0L;
            var completion = (long?)usageNode["completion_tokens"] ?? 0L;
            var total = (long?)usageNode["total_tokens"] ?? (prompt + completion);
            var cached = (long?)usageNode["prompt_cache_hit_tokens"]
                ?? (long?)usageNode["prompt_tokens_details"]?["cached_tokens"]
                ?? 0L;
            var reasoningTokens = (long?)usageNode["completion_tokens_details"]?["reasoning_tokens"] ?? 0L;
            if (total > 0 || prompt > 0 || completion > 0)
            {
                if (total < prompt + completion) total = prompt + completion;
                return (Math.Max(0L, prompt), Math.Max(0L, completion), Math.Max(0L, cached), Math.Max(1L, total), observedReasoning || reasoningTokens > 0);
            }
        }
        var p = Math.Max(1L, fallbackPrompt);
        var c = Math.Max(1L, fallbackCompletion);
        return (p, c, 0L, p + c, observedReasoning);
    }

    internal static async Task RecordChatUsageAsync(IDataService data, ChatMeteringRecord record, CancellationToken ct)
    {
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        var day = BusinessDay(record.OccurredAt);
        var eventId = Guid.CreateVersion7();
        var effectiveTtft = record.TtftMs > 0 ? record.TtftMs : (record.HttpStatus < 400 ? (int)Math.Min(int.MaxValue, Math.Max(1L, record.DurationMs)) : 0);
        var effectiveDecode = record.DecodeMs > 0 ? record.DecodeMs : (record.Streaming && record.HttpStatus < 400 ? (int)Math.Max(0L, record.DurationMs - effectiveTtft) : 0);

        db.UsageEvents.Add(new ModelUsageEventRow
        {
            Id = eventId,
            TenantId = record.TenantId,
            Subject = record.Subject,
            OccurredAt = record.OccurredAt,
            Day = day,
            RequestId = string.IsNullOrWhiteSpace(record.RequestId) ? eventId.ToString("N") : record.RequestId,
            LogicalModel = record.LogicalModel,
            UpstreamId = record.UpstreamId,
            ServedModel = string.IsNullOrWhiteSpace(record.ServedModel) ? record.LogicalModel : record.ServedModel,
            SessionId = record.SessionId,
            ParentSessionId = record.ParentSessionId,
            TurnNumber = Math.Max(0, record.TurnNumber),
            StepNumber = Math.Max(0, record.StepNumber),
            AgentRole = string.IsNullOrWhiteSpace(record.AgentRole) ? "main" : record.AgentRole,
            RunMode = string.IsNullOrWhiteSpace(record.RunMode) ? "default" : record.RunMode,
            RuntimeHost = string.IsNullOrWhiteSpace(record.RuntimeHost) ? "desktop" : record.RuntimeHost,
            DshVersion = record.DshVersion ?? "",
            ToolsCount = Math.Max(0, record.ToolsCount),
            Streaming = record.Streaming,
            ReasoningEffort = record.ReasoningEffort,
            FastMode = record.FastMode,
            PromptTokens = record.PromptTokens,
            CompletionTokens = record.CompletionTokens,
            CachedTokens = record.CachedTokens,
            CacheWriteTokens = record.CacheWriteTokens,
            ReasoningTokens = record.ReasoningTokens,
            TotalTokens = record.TotalTokens,
            Credits = record.Credits,
            TtftMs = effectiveTtft,
            DecodeMs = effectiveDecode,
            DurationMs = Math.Max(1L, record.DurationMs),
            RetryCount = Math.Max(0, record.RetryCount),
            HttpStatus = record.HttpStatus <= 0 ? 200 : record.HttpStatus,
            FinishReason = string.IsNullOrWhiteSpace(record.FinishReason) ? "stop" : record.FinishReason,
            ErrorCode = record.ErrorCode
        });

        if (record.HttpStatus >= 400 && record.TotalTokens <= 0 && record.Credits <= 0m)
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return;
        }

        var daily = await db.UsageDaily.FindAsync([record.TenantId, record.Subject, day], ct).ConfigureAwait(false);
        if (daily is null)
        {
            daily = new ModelUsageDailyRow
            {
                TenantId = record.TenantId,
                Subject = record.Subject,
                Day = day
            };
            db.UsageDaily.Add(daily);
        }
        daily.Requests += 1;
        daily.PromptTokens += record.PromptTokens;
        daily.CompletionTokens += record.CompletionTokens;
        daily.CachedTokens += record.CachedTokens;
        daily.TotalTokens += record.TotalTokens;
        daily.Credits += record.Credits;
        daily.TotalDurationMs += Math.Max(1L, record.DurationMs);
        if (record.DurationMs > daily.MaxDurationMs) daily.MaxDurationMs = record.DurationMs;
        if (record.FastMode) daily.FastRequests += 1;

        var models = ParseModelBreakdown(daily.ModelBreakdownJson);
        var currentModel = models.GetValueOrDefault(record.LogicalModel) ?? new ModelBreakdownEntry(0, 0L, 0m);
        models[record.LogicalModel] = new ModelBreakdownEntry(
            currentModel.Requests + 1,
            currentModel.Tokens + record.TotalTokens,
            currentModel.Credits + record.Credits);
        daily.ModelBreakdownJson = JsonSerializer.Serialize(models, JsonSerializerOptions.Web);

        var efforts = ParseEffortBreakdown(daily.EffortBreakdownJson);
        efforts[record.ReasoningEffort] = efforts.GetValueOrDefault(record.ReasoningEffort) + 1;
        daily.EffortBreakdownJson = JsonSerializer.Serialize(efforts, JsonSerializerOptions.Web);

        var fallbackTitle = !string.IsNullOrWhiteSpace(record.SessionTitle)
            ? record.SessionTitle.Trim()
            : (!string.IsNullOrWhiteSpace(record.SessionId)
                ? "对话任务 #" + record.SessionId[..Math.Min(8, record.SessionId.Length)]
                : record.LogicalModel + " 模型调用");

        db.CreditLedgerEntries.Add(new CreditLedgerEntryRow
        {
            Id = Guid.CreateVersion7(),
            TenantId = record.TenantId,
            Subject = record.Subject,
            Day = day,
            EntryKind = "call_consume",
            SessionId = record.SessionId,
            CallEventId = eventId,
            Title = fallbackTitle,
            Subtitle = record.LogicalModel,
            LogicalModel = record.LogicalModel,
            DeltaCredits = -record.Credits,
            DeltaTokens = -record.TotalTokens,
            CachedTokens = record.CachedTokens,
            OccurredAt = record.OccurredAt
        });

        var isNewSessionOnGateway = false;
        if (!string.IsNullOrWhiteSpace(record.SessionId))
        {
            var sess = await db.DshSessionSummaries.FindAsync([record.TenantId, record.SessionId], ct).ConfigureAwait(false);
            if (sess is null)
            {
                isNewSessionOnGateway = true;
                sess = new DshSessionSummaryRow
                {
                    TenantId = record.TenantId,
                    SessionId = record.SessionId,
                    Subject = record.Subject,
                    ParentSessionId = record.ParentSessionId,
                    Title = fallbackTitle,
                    RunMode = string.IsNullOrWhiteSpace(record.RunMode) ? "default" : record.RunMode,
                    RuntimeHost = string.IsNullOrWhiteSpace(record.RuntimeHost) ? "desktop" : record.RuntimeHost,
                    DshVersion = record.DshVersion ?? "",
                    StartedAt = record.OccurredAt,
                    LastActiveAt = record.OccurredAt
                };
                db.DshSessionSummaries.Add(sess);
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(record.SessionTitle))
                    sess.Title = record.SessionTitle.Trim();
                if (!string.IsNullOrWhiteSpace(record.ParentSessionId) && string.IsNullOrWhiteSpace(sess.ParentSessionId))
                    sess.ParentSessionId = record.ParentSessionId;
                if (!string.IsNullOrWhiteSpace(record.DshVersion))
                    sess.DshVersion = record.DshVersion;
                if (!string.IsNullOrWhiteSpace(record.RuntimeHost))
                    sess.RuntimeHost = record.RuntimeHost;
                if (!string.IsNullOrWhiteSpace(record.RunMode) && record.RunMode != "default")
                    sess.RunMode = record.RunMode;
                if (record.OccurredAt > sess.LastActiveAt)
                    sess.LastActiveAt = record.OccurredAt;
            }
            sess.Turns = Math.Max(sess.Turns, Math.Max(1, record.TurnNumber));
            sess.Steps = Math.Max(sess.Steps + 1, record.StepNumber);
            sess.LlmMs += Math.Max(1L, record.DurationMs);
            sess.TtftMs += effectiveTtft;
            sess.DecodeMs += effectiveDecode;
            sess.TotalTokens += record.TotalTokens;
            sess.CachedTokens += record.CachedTokens;
            sess.ReasoningTokens += record.ReasoningTokens;
            sess.TotalCredits += record.Credits;
        }

        var activity = await db.DshMemberDailyActivities.FindAsync([record.TenantId, record.Subject, day], ct).ConfigureAwait(false);
        if (activity is null)
        {
            activity = new DshMemberDailyActivityRow
            {
                TenantId = record.TenantId,
                Subject = record.Subject,
                Day = day,
                RuntimeHost = string.IsNullOrWhiteSpace(record.RuntimeHost) ? "desktop" : record.RuntimeHost,
                DshVersion = record.DshVersion ?? "",
                FirstActiveAt = record.OccurredAt,
                LastActiveAt = record.OccurredAt
            };
            db.DshMemberDailyActivities.Add(activity);
        }
        else
        {
            if (record.OccurredAt > activity.LastActiveAt) activity.LastActiveAt = record.OccurredAt;
            if (!string.IsNullOrWhiteSpace(record.DshVersion)) activity.DshVersion = record.DshVersion;
            if (!string.IsNullOrWhiteSpace(record.RuntimeHost)) activity.RuntimeHost = record.RuntimeHost;
        }
        activity.StepsCount += 1;
        if (record.StepNumber <= 1) activity.TurnsCount += 1;
        if (isNewSessionOnGateway)
        {
            activity.SessionsCount += 1;
            if (record.RuntimeHost == "jx-sandbox") activity.SandboxSessions += 1;
            if (record.AgentRole == "subagent") activity.SubagentsSpawned += 1;
        }
        activity.ActiveSeconds = Math.Max(activity.ActiveSeconds, (int)Math.Min(86400, activity.ActiveSeconds + Math.Max(15, record.DurationMs / 1000 + 10)));

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private static Dictionary<string, ModelBreakdownEntry> ParseModelBreakdown(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? new(StringComparer.Ordinal)
            : JsonSerializer.Deserialize<Dictionary<string, ModelBreakdownEntry>>(json, JsonSerializerOptions.Web) ?? new(StringComparer.Ordinal);

    private static Dictionary<string, int> ParseEffortBreakdown(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? new(StringComparer.Ordinal)
            : JsonSerializer.Deserialize<Dictionary<string, int>>(json, JsonSerializerOptions.Web) ?? new(StringComparer.Ordinal);

    internal static async Task SaveTierAsync(ModelCatalogDbContext db, string? routeId, QuotaTierInput input, CancellationToken ct)
    {
        await EnsureTiersAsync(db, ct).ConfigureAwait(false);
        var id = CatalogRules.Id(input.Id);
        if (routeId is not null && routeId != id) throw CatalogRules.Invalid("id");
        var name = CatalogRules.Label(input.Name);
        var description = (input.Description ?? "").Trim();
        if (description.Length > 300 || description.Any(char.IsControl)) throw CatalogRules.Invalid("description");
        if (!AllowedPeriods.Contains(input.Period, StringComparer.Ordinal)) throw CatalogRules.Invalid("period");
        if (input.TokenLimit is < 0 or > 1_000_000_000_000_000L) throw CatalogRules.Invalid("tokenLimit");
        if (input.CreditLimit is < 0m or > 1_000_000_000m) throw CatalogRules.Invalid("creditLimit");
        if (input.AlertPercent is < 1 or > 100) throw CatalogRules.Invalid("alertPercent");
        if (!string.IsNullOrEmpty(input.MaxReasoningEffort) && !EffortOrder.Contains(input.MaxReasoningEffort, StringComparer.Ordinal))
            throw CatalogRules.Invalid("maxReasoningEffort");
        if (input.SortOrder is < 0 or > 10_000) throw CatalogRules.Invalid("sortOrder");

        var row = await db.QuotaTiers.FindAsync([id], ct).ConfigureAwait(false);
        var isUpdate = routeId is not null;
        if (isUpdate && row is null) throw CatalogRules.Missing();
        if (input.Revision != (row?.Revision ?? 0) || isUpdate != (row is not null)) throw CatalogRules.Conflict("revision");

        var now = DateTimeOffset.UtcNow;
        if (row is null)
        {
            row = new QuotaTierRow { Id = id, IsBuiltin = false };
            db.QuotaTiers.Add(row);
        }
        row.Name = name;
        row.Description = description;
        row.Period = input.Period;
        row.TokenLimit = input.TokenLimit is 0 ? null : input.TokenLimit;
        row.CreditLimit = input.CreditLimit is 0m ? null : (input.CreditLimit.HasValue ? decimal.Round(input.CreditLimit.Value, 4) : null);
        row.AlertPercent = input.AlertPercent;
        row.MaxReasoningEffort = string.IsNullOrWhiteSpace(input.MaxReasoningEffort) ? null : input.MaxReasoningEffort;
        row.SortOrder = input.SortOrder;
        row.UpdatedAt = now;
        row.Revision++;

        if (input.IsDefault)
        {
            var others = await db.QuotaTiers.Where(x => x.Id != id && x.IsDefault).ToListAsync(ct).ConfigureAwait(false);
            foreach (var other in others)
            {
                other.IsDefault = false;
                other.UpdatedAt = now;
                other.Revision++;
            }
            row.IsDefault = true;
        }
        else if (row.IsDefault && !await db.QuotaTiers.AnyAsync(x => x.Id != id && x.IsDefault, ct).ConfigureAwait(false))
        {
            // 始终保留至少一个默认档位
            row.IsDefault = true;
        }
    }

    internal static async Task DeleteTierAsync(ModelCatalogDbContext db, string id, RevisionInput input, CancellationToken ct)
    {
        var key = CatalogRules.Id(id);
        var row = await db.QuotaTiers.FindAsync([key], ct).ConfigureAwait(false) ?? throw CatalogRules.Missing();
        if (row.Revision != input.Revision) throw CatalogRules.Conflict("revision");
        if (row.IsBuiltin || row.IsDefault) throw CatalogRules.Conflict("builtin");
        if (await db.UserQuotas.AnyAsync(x => x.TierId == key, ct).ConfigureAwait(false) ||
            await db.QuotaPolicies.AnyAsync(x => x.DefaultTierId == key, ct).ConfigureAwait(false))
            throw CatalogRules.Conflict("inUse");
        db.QuotaTiers.Remove(row);
    }

    internal static async Task SaveQuotaPolicyAsync(ModelCatalogDbContext db, QuotaPolicyInput input, CancellationToken ct)
    {
        await EnsureTiersAsync(db, ct).ConfigureAwait(false);
        var tierId = CatalogRules.Id(input.DefaultTierId);
        if (!await db.QuotaTiers.AnyAsync(x => x.Id == tierId, ct).ConfigureAwait(false) &&
            !db.QuotaTiers.Local.Any(x => x.Id == tierId))
            throw CatalogRules.Invalid("defaultTierId");
        var scopeKey = input.TenantId.HasValue ? input.TenantId.Value.ToString("D") : "platform";
        var row = await db.QuotaPolicies.FindAsync([scopeKey], ct).ConfigureAwait(false);
        if (input.Revision != (row?.Revision ?? 0)) throw CatalogRules.Conflict("revision");
        if (row is null)
        {
            row = new TenantQuotaPolicyRow { ScopeKey = scopeKey };
            db.QuotaPolicies.Add(row);
        }
        row.DefaultTierId = tierId;
        row.EnforceQuota = input.EnforceQuota;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        row.Revision++;
    }

    internal static async Task SaveUserQuotaAsync(ModelCatalogDbContext db, string subject, UserQuotaInput input, CancellationToken ct)
    {
        if (input.TenantId == Guid.Empty) throw CatalogRules.Invalid("tenantId");
        var normalizedSubject = ValidateSubject(subject);
        await EnsureTiersAsync(db, ct).ConfigureAwait(false);
        string? tierId = null;
        if (!string.IsNullOrWhiteSpace(input.TierId))
        {
            tierId = CatalogRules.Id(input.TierId);
            if (!await db.QuotaTiers.AnyAsync(x => x.Id == tierId, ct).ConfigureAwait(false) &&
                !db.QuotaTiers.Local.Any(x => x.Id == tierId))
                throw CatalogRules.Invalid("tierId");
        }
        if (input.BonusTokens is < -1_000_000_000_000L or > 1_000_000_000_000L) throw CatalogRules.Invalid("bonusTokens");
        if (input.BonusCredits is < -1_000_000_000m or > 1_000_000_000m) throw CatalogRules.Invalid("bonusCredits");
        if (input.CustomTokenLimit is < 0 or > 1_000_000_000_000_000L) throw CatalogRules.Invalid("customTokenLimit");
        if (input.CustomCreditLimit is < 0m or > 1_000_000_000m) throw CatalogRules.Invalid("customCreditLimit");

        var displayName = CleanOptional(input.DisplayName, 80, "displayName");
        var handle = CleanOptional(input.Handle, 64, "handle");
        var note = CleanOptional(input.Note, 300, "note");

        var row = await db.UserQuotas.FindAsync([input.TenantId, normalizedSubject], ct).ConfigureAwait(false);
        if (input.Revision != (row?.Revision ?? 0)) throw CatalogRules.Conflict("revision");
        var now = DateTimeOffset.UtcNow;
        var prevTierId = row?.TierId;
        var prevBonusCredits = row?.BonusCredits ?? 0m;
        var prevBonusTokens = row?.BonusTokens ?? 0L;
        if (row is null)
        {
            row = new UserQuotaRow { TenantId = input.TenantId, Subject = normalizedSubject };
            db.UserQuotas.Add(row);
        }
        if (displayName is not null) row.DisplayName = displayName;
        if (handle is not null) row.Handle = handle;
        row.TierId = tierId;
        var roundedBonusCredits = decimal.Round(input.BonusCredits, 4);
        row.BonusTokens = input.BonusTokens;
        row.BonusCredits = roundedBonusCredits;
        row.CustomTokenLimit = input.CustomTokenLimit is 0 ? null : input.CustomTokenLimit;
        row.CustomCreditLimit = input.CustomCreditLimit is 0m ? null : (input.CustomCreditLimit.HasValue ? decimal.Round(input.CustomCreditLimit.Value, 4) : null);
        row.Suspended = input.Suspended;
        row.Note = note;
        if (input.ResetCycle) row.CycleResetAt = now;
        row.UpdatedAt = now;
        row.Revision++;

        var today = BusinessDay(now);
        if (tierId is not null && !string.Equals(prevTierId, tierId, StringComparison.Ordinal))
        {
            var tierRow = await db.QuotaTiers.FindAsync([tierId], ct).ConfigureAwait(false)
                ?? db.QuotaTiers.Local.FirstOrDefault(t => t.Id == tierId);
            if (tierRow is not null && (tierRow.CreditLimit is > 0m || row.CustomCreditLimit is > 0m))
            {
                var grantCredits = row.CustomCreditLimit ?? tierRow.CreditLimit ?? 0m;
                var grantTokens = row.CustomTokenLimit ?? tierRow.TokenLimit ?? 0L;
                db.CreditLedgerEntries.Add(new CreditLedgerEntryRow
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = input.TenantId,
                    Subject = normalizedSubject,
                    Day = today,
                    EntryKind = "tier_grant",
                    Title = tierRow.Name,
                    Subtitle = !string.IsNullOrWhiteSpace(note) ? note : "分配专属额度档位",
                    DeltaCredits = grantCredits,
                    DeltaTokens = grantTokens,
                    OccurredAt = now
                });
            }
        }
        var deltaBonusCredits = roundedBonusCredits - prevBonusCredits;
        var deltaBonusTokens = input.BonusTokens - prevBonusTokens;
        if (deltaBonusCredits != 0m || deltaBonusTokens != 0L)
        {
            db.CreditLedgerEntries.Add(new CreditLedgerEntryRow
            {
                Id = Guid.CreateVersion7(),
                TenantId = input.TenantId,
                Subject = normalizedSubject,
                Day = today,
                EntryKind = "bonus_grant",
                Title = !string.IsNullOrWhiteSpace(note)
                    ? note
                    : (deltaBonusCredits >= 0m ? "追加加油包额度" : "扣减加油包额度"),
                Subtitle = "管理员额度调整",
                DeltaCredits = deltaBonusCredits,
                DeltaTokens = deltaBonusTokens,
                OccurredAt = now
            });
        }
        if (input.ResetCycle)
        {
            db.CreditLedgerEntries.Add(new CreditLedgerEntryRow
            {
                Id = Guid.CreateVersion7(),
                TenantId = input.TenantId,
                Subject = normalizedSubject,
                Day = today,
                EntryKind = "cycle_reset",
                Title = !string.IsNullOrWhiteSpace(note) ? $"{note}（重置本周期已用额度）" : "重置本周期已用额度",
                Subtitle = "周期额度清零重新起算",
                DeltaCredits = 0m,
                DeltaTokens = 0L,
                OccurredAt = now
            });
        }
    }

    private static string ValidateSubject(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 128 || trimmed.Any(char.IsControl))
            throw CatalogRules.Invalid("subject");
        return trimmed;
    }

    private static string? CleanOptional(string? value, int maxLen, string field)
    {
        if (value is null) return null;
        var trimmed = value.Trim();
        if (trimmed.Length == 0) return "";
        if (trimmed.Length > maxLen || trimmed.Any(char.IsControl)) throw CatalogRules.Invalid(field);
        return trimmed;
    }

    internal static async Task<object> ReadQuotasAsync(IDataService data, Guid? tenantFilter, CancellationToken ct)
    {
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        var tiers = await EnsureTiersAsync(db, ct).ConfigureAwait(false);
        var scopeKey = tenantFilter.HasValue ? tenantFilter.Value.ToString("D") : "platform";
        var policies = await db.QuotaPolicies.AsNoTracking()
            .Where(x => x.ScopeKey == scopeKey || x.ScopeKey == "platform")
            .ToListAsync(ct).ConfigureAwait(false);
        var exactPolicy = policies.FirstOrDefault(x => x.ScopeKey == scopeKey);
        var fallbackPolicy = policies.FirstOrDefault(x => x.ScopeKey == "platform");
        var defaultTierId = exactPolicy?.DefaultTierId
            ?? fallbackPolicy?.DefaultTierId
            ?? tiers.FirstOrDefault(x => x.IsDefault)?.Id
            ?? "standard";
        var enforceQuota = exactPolicy?.EnforceQuota ?? fallbackPolicy?.EnforceQuota ?? true;

        var quotaQuery = db.UserQuotas.AsNoTracking();
        if (tenantFilter.HasValue) quotaQuery = quotaQuery.Where(x => x.TenantId == tenantFilter.Value);
        var assignments = await quotaQuery.OrderByDescending(x => x.UpdatedAt).ToListAsync(ct).ConfigureAwait(false);

        return new
        {
            Policy = new
            {
                ScopeKey = scopeKey,
                TenantId = tenantFilter,
                DefaultTierId = defaultTierId,
                EnforceQuota = enforceQuota,
                Revision = exactPolicy?.Revision ?? 0
            },
            Tiers = tiers.OrderBy(x => x.SortOrder).ThenBy(x => x.Id).Select(t => new
            {
                t.Id,
                t.Name,
                t.Description,
                t.Period,
                t.TokenLimit,
                t.CreditLimit,
                t.AlertPercent,
                t.MaxReasoningEffort,
                t.IsDefault,
                t.IsBuiltin,
                t.SortOrder,
                t.Revision,
                t.UpdatedAt
            }).ToArray(),
            Assignments = assignments.Select(u => new
            {
                u.TenantId,
                u.Subject,
                u.DisplayName,
                u.Handle,
                u.TierId,
                u.BonusTokens,
                u.BonusCredits,
                u.CustomTokenLimit,
                u.CustomCreditLimit,
                u.Suspended,
                u.Note,
                u.CycleResetAt,
                u.Revision,
                u.UpdatedAt
            }).ToArray()
        };
    }

    internal static async Task<object> UsageOverviewAsync(IDataService data, Guid? tenantFilter, int days, CancellationToken ct)
    {
        var windowDays = Math.Clamp(days <= 0 ? 30 : days, 1, 366);
        var now = DateTimeOffset.UtcNow;
        var today = BusinessDay(now);
        var cutoffDay = BusinessDay(now.AddDays(-(windowDays - 1)));

        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        var tiers = await EnsureTiersAsync(db, ct).ConfigureAwait(false);
        var tierById = tiers.ToDictionary(x => x.Id, StringComparer.Ordinal);
        var policies = await db.QuotaPolicies.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        var platformPolicy = policies.FirstOrDefault(x => x.ScopeKey == "platform");

        var dailyQuery = db.UsageDaily.AsNoTracking();
        var userQuotaQuery = db.UserQuotas.AsNoTracking();
        if (tenantFilter.HasValue)
        {
            dailyQuery = dailyQuery.Where(x => x.TenantId == tenantFilter.Value);
            userQuotaQuery = userQuotaQuery.Where(x => x.TenantId == tenantFilter.Value);
        }
        var allRows = await dailyQuery.ToListAsync(ct).ConfigureAwait(false);
        var userQuotas = await userQuotaQuery.ToListAsync(ct).ConfigureAwait(false);
        var quotaMap = userQuotas.ToDictionary(x => (x.TenantId, x.Subject));

        var windowRows = allRows.Where(x => string.CompareOrdinal(x.Day, cutoffDay) >= 0).ToList();
        var totalTokens = windowRows.Sum(x => x.TotalTokens);
        var promptTokens = windowRows.Sum(x => x.PromptTokens);
        var completionTokens = windowRows.Sum(x => x.CompletionTokens);
        var cachedTokens = windowRows.Sum(x => x.CachedTokens);
        var totalCredits = decimal.Round(windowRows.Sum(x => x.Credits), 4);
        var totalRequests = windowRows.Sum(x => x.Requests);
        var fastRequests = windowRows.Sum(x => x.FastRequests);
        var maxDurationMs = allRows.Count == 0 ? 0L : allRows.Max(x => x.MaxDurationMs);
        var activeUsers = windowRows.Select(x => (x.TenantId, x.Subject)).Distinct().Count();

        var byDay = allRows
            .GroupBy(x => x.Day, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new
            {
                Day = g.Key,
                Tokens = g.Sum(x => x.TotalTokens),
                Credits = decimal.Round(g.Sum(x => x.Credits), 4),
                Requests = g.Sum(x => x.Requests),
                ActiveUsers = g.Select(x => (x.TenantId, x.Subject)).Distinct().Count()
            })
            .ToList();
        var peakEntry = byDay.OrderByDescending(x => x.Tokens).FirstOrDefault();

        var modelTotals = new Dictionary<string, ModelBreakdownEntry>(StringComparer.Ordinal);
        var effortTotals = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in windowRows)
        {
            foreach (var (m, val) in ParseModelBreakdown(row.ModelBreakdownJson))
            {
                var prev = modelTotals.GetValueOrDefault(m) ?? new ModelBreakdownEntry(0, 0L, 0m);
                modelTotals[m] = new ModelBreakdownEntry(prev.Requests + val.Requests, prev.Tokens + val.Tokens, prev.Credits + val.Credits);
            }
            foreach (var (eff, count) in ParseEffortBreakdown(row.EffortBreakdownJson))
                effortTotals[eff] = effortTotals.GetValueOrDefault(eff) + count;
        }
        var (topEffort, topEffortPct) = ComputeTopEffort(effortTotals, totalRequests);

        // 统计每个人（包含只有额度分配尚未调用的成员 + 所有产生过调用的成员）
        var allSubjects = allRows.Select(x => (x.TenantId, x.Subject))
            .Concat(userQuotas.Select(x => (x.TenantId, x.Subject)))
            .Distinct()
            .ToList();
        var rowsByUser = allRows.GroupBy(x => (x.TenantId, x.Subject))
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Day, StringComparer.Ordinal).ToList());

        var leaderboard = new List<UserLeaderboardEntry>(allSubjects.Count);
        foreach (var key in allSubjects)
        {
            var userRows = rowsByUser.GetValueOrDefault(key) ?? [];
            quotaMap.TryGetValue(key, out var uq);
            var tenantPolicy = policies.FirstOrDefault(p => p.ScopeKey == key.TenantId.ToString("D")) ?? platformPolicy;
            var defaultTierId = tenantPolicy?.DefaultTierId ?? tiers.FirstOrDefault(x => x.IsDefault)?.Id ?? "standard";
            var effectiveTierId = !string.IsNullOrWhiteSpace(uq?.TierId) ? uq.TierId : defaultTierId;
            var tier = tierById.GetValueOrDefault(effectiveTierId) ?? tiers[0];

            var (cycleStartDay, _) = CycleWindow(tier.Period, now, uq?.CycleResetAt);
            var cycleRows = userRows.Where(r => string.CompareOrdinal(r.Day, cycleStartDay) >= 0).ToList();
            var cycleTokens = cycleRows.Sum(r => r.TotalTokens);
            var cycleCredits = decimal.Round(cycleRows.Sum(r => r.Credits), 4);

            var baseTokenLimit = uq?.CustomTokenLimit ?? tier.TokenLimit;
            var baseCreditLimit = uq?.CustomCreditLimit ?? tier.CreditLimit;
            var tokenLimit = baseTokenLimit.HasValue ? Math.Max(0L, baseTokenLimit.Value + (uq?.BonusTokens ?? 0L)) : (long?)null;
            var creditLimit = baseCreditLimit.HasValue ? Math.Max(0m, baseCreditLimit.Value + (uq?.BonusCredits ?? 0m)) : (decimal?)null;

            var tokenPct = tokenLimit is > 0 ? Math.Round(cycleTokens * 100.0 / tokenLimit.Value, 1) : (double?)null;
            var creditPct = creditLimit is > 0m ? (double?)Math.Round((double)(cycleCredits * 100m / creditLimit.Value), 1) : null;
            var alert = (tokenPct.HasValue && tokenPct.Value >= tier.AlertPercent) ||
                (creditPct.HasValue && creditPct.Value >= tier.AlertPercent);

            var (longestStreak, currentStreak) = ComputeStreaks(userRows.Where(r => r.TotalTokens > 0).Select(r => r.Day), today);
            var userPeak = userRows.Count == 0 ? 0L : userRows.Max(r => r.TotalTokens);

            leaderboard.Add(new UserLeaderboardEntry(
                TenantId: key.TenantId,
                Subject: key.Subject,
                DisplayName: uq?.DisplayName,
                Handle: uq?.Handle,
                TierId: tier.Id,
                TierName: tier.Name,
                Period: tier.Period,
                TotalTokens: userRows.Sum(r => r.TotalTokens),
                TotalCredits: decimal.Round(userRows.Sum(r => r.Credits), 4),
                Requests: userRows.Sum(r => r.Requests),
                CycleTokens: cycleTokens,
                CycleCredits: cycleCredits,
                TokenLimit: tokenLimit,
                CreditLimit: creditLimit,
                BonusTokens: uq?.BonusTokens ?? 0L,
                BonusCredits: uq?.BonusCredits ?? 0m,
                CustomTokenLimit: uq?.CustomTokenLimit,
                CustomCreditLimit: uq?.CustomCreditLimit,
                TokenUsagePercent: tokenPct,
                CreditUsagePercent: creditPct,
                PeakDailyTokens: userPeak,
                LongestTaskDurationMs: userRows.Count == 0 ? 0L : userRows.Max(r => r.MaxDurationMs),
                LongestStreakDays: longestStreak,
                CurrentStreakDays: currentStreak,
                Suspended: uq?.Suspended ?? false,
                AlertTriggered: alert,
                LastActiveDay: userRows.LastOrDefault()?.Day,
                QuotaRevision: uq?.Revision ?? 0));
        }

        return new
        {
            WindowDays = windowDays,
            CutoffDay = cutoffDay,
            Today = today,
            Summary = new
            {
                TotalTokens = totalTokens,
                PromptTokens = promptTokens,
                CompletionTokens = completionTokens,
                CachedTokens = cachedTokens,
                TotalCredits = totalCredits,
                TotalRequests = totalRequests,
                ActiveUsers = activeUsers,
                RegisteredUsers = leaderboard.Count,
                PeakDailyTokens = peakEntry?.Tokens ?? 0L,
                PeakDay = peakEntry?.Day,
                MaxTaskDurationMs = maxDurationMs,
                FastModePercent = totalRequests > 0 ? Math.Round(fastRequests * 100.0 / totalRequests, 1) : 0.0,
                TopReasoningEffort = topEffort,
                TopReasoningPercent = topEffortPct
            },
            DailySeries = byDay.Where(d => string.CompareOrdinal(d.Day, cutoffDay) >= 0).ToArray(),
            Models = modelTotals
                .OrderByDescending(x => x.Value.Tokens)
                .Select(x => new
                {
                    Model = x.Key,
                    x.Value.Requests,
                    x.Value.Tokens,
                    Credits = decimal.Round(x.Value.Credits, 4)
                }).ToArray(),
            Efforts = effortTotals
                .OrderByDescending(x => x.Value)
                .Select(x => new
                {
                    Effort = x.Key,
                    Requests = x.Value,
                    Percent = totalRequests > 0 ? Math.Round(x.Value * 100.0 / totalRequests, 1) : 0.0
                }).ToArray(),
            Users = leaderboard
                .OrderByDescending(x => x.TotalTokens)
                .ThenBy(x => x.Subject, StringComparer.Ordinal)
                .ToArray()
        };
    }

    internal static async Task<object> UserUsageProfileAsync(
        IDataService data,
        Guid? tenantFilter,
        string subject,
        int? requestedYear,
        CancellationToken ct)
    {
        var normalizedSubject = ValidateSubject(subject);
        var now = DateTimeOffset.UtcNow;
        var localNow = now.ToOffset(BusinessOffset);
        var year = Math.Clamp(requestedYear ?? localNow.Year, 2020, 2100);
        var today = BusinessDay(now);

        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        var tiers = await EnsureTiersAsync(db, ct).ConfigureAwait(false);

        var dailyQuery = db.UsageDaily.AsNoTracking().Where(x => x.Subject == normalizedSubject);
        var quotaQuery = db.UserQuotas.AsNoTracking().Where(x => x.Subject == normalizedSubject);
        if (tenantFilter.HasValue)
        {
            dailyQuery = dailyQuery.Where(x => x.TenantId == tenantFilter.Value);
            quotaQuery = quotaQuery.Where(x => x.TenantId == tenantFilter.Value);
        }
        var rows = await dailyQuery.OrderBy(x => x.Day).ToListAsync(ct).ConfigureAwait(false);
        var userQuota = await quotaQuery.OrderByDescending(x => x.UpdatedAt).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        var scopeKey = tenantFilter?.ToString("D") ?? userQuota?.TenantId.ToString("D") ?? "platform";
        var policies = await db.QuotaPolicies.AsNoTracking()
            .Where(x => x.ScopeKey == scopeKey || x.ScopeKey == "platform")
            .ToListAsync(ct).ConfigureAwait(false);
        var policy = policies.FirstOrDefault(x => x.ScopeKey == scopeKey) ?? policies.FirstOrDefault(x => x.ScopeKey == "platform");
        var defaultTierId = policy?.DefaultTierId ?? tiers.FirstOrDefault(x => x.IsDefault)?.Id ?? "standard";
        var effectiveTierId = !string.IsNullOrWhiteSpace(userQuota?.TierId) ? userQuota.TierId : defaultTierId;
        var tier = tiers.FirstOrDefault(x => x.Id == effectiveTierId) ?? tiers[0];

        // 跨空间或单空间按日归并该成员的日账本
        var mergedDays = rows
            .GroupBy(x => x.Day, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new
            {
                Day = g.Key,
                Tokens = g.Sum(x => x.TotalTokens),
                PromptTokens = g.Sum(x => x.PromptTokens),
                CompletionTokens = g.Sum(x => x.CompletionTokens),
                CachedTokens = g.Sum(x => x.CachedTokens),
                Credits = decimal.Round(g.Sum(x => x.Credits), 4),
                Requests = g.Sum(x => x.Requests),
                FastRequests = g.Sum(x => x.FastRequests),
                MaxDurationMs = g.Max(x => x.MaxDurationMs)
            })
            .ToList();

        var cumulativeTokens = mergedDays.Sum(x => x.Tokens);
        var cumulativeCredits = decimal.Round(mergedDays.Sum(x => x.Credits), 4);
        var totalRequests = mergedDays.Sum(x => x.Requests);
        var fastRequests = mergedDays.Sum(x => x.FastRequests);
        var peakEntry = mergedDays.OrderByDescending(x => x.Tokens).FirstOrDefault();
        var longestDurationMs = mergedDays.Count == 0 ? 0L : mergedDays.Max(x => x.MaxDurationMs);
        var (longestStreak, currentStreak) = ComputeStreaks(mergedDays.Where(d => d.Tokens > 0).Select(d => d.Day), today);

        var modelTotals = new Dictionary<string, ModelBreakdownEntry>(StringComparer.Ordinal);
        var effortTotals = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            foreach (var (m, val) in ParseModelBreakdown(row.ModelBreakdownJson))
            {
                var prev = modelTotals.GetValueOrDefault(m) ?? new ModelBreakdownEntry(0, 0L, 0m);
                modelTotals[m] = new ModelBreakdownEntry(prev.Requests + val.Requests, prev.Tokens + val.Tokens, prev.Credits + val.Credits);
            }
            foreach (var (eff, count) in ParseEffortBreakdown(row.EffortBreakdownJson))
                effortTotals[eff] = effortTotals.GetValueOrDefault(eff) + count;
        }
        var (topEffort, topEffortPct) = ComputeTopEffort(effortTotals, totalRequests);

        var yearPrefix = year.ToString("D4", CultureInfo.InvariantCulture) + "-";
        var heatmapDays = mergedDays
            .Where(d => d.Day.StartsWith(yearPrefix, StringComparison.Ordinal))
            .Select(d => new { d.Day, d.Tokens, d.Credits, d.Requests })
            .ToArray();
        var availableYears = mergedDays
            .Select(d => int.TryParse(d.Day.AsSpan(0, 4), out var y) ? y : localNow.Year)
            .Append(localNow.Year)
            .Distinct()
            .OrderDescending()
            .ToArray();

        long cycleTokens;
        decimal cycleCredits;
        if (tenantFilter.HasValue)
        {
            (cycleTokens, cycleCredits) = await ComputeCycleUsageAsync(db, tenantFilter.Value, normalizedSubject, tier.Period, now, userQuota?.CycleResetAt, ct).ConfigureAwait(false);
        }
        else
        {
            var (cycleStartDay, _) = CycleWindow(tier.Period, now, userQuota?.CycleResetAt);
            var cycleSlice = mergedDays.Where(d => string.CompareOrdinal(d.Day, cycleStartDay) >= 0).ToList();
            cycleTokens = cycleSlice.Sum(d => d.Tokens);
            cycleCredits = cycleSlice.Sum(d => d.Credits);
        }

        var baseTokenLimit = userQuota?.CustomTokenLimit ?? tier.TokenLimit;
        var baseCreditLimit = userQuota?.CustomCreditLimit ?? tier.CreditLimit;
        var tokenLimit = baseTokenLimit.HasValue ? Math.Max(0L, baseTokenLimit.Value + (userQuota?.BonusTokens ?? 0L)) : (long?)null;
        var creditLimit = baseCreditLimit.HasValue ? Math.Max(0m, baseCreditLimit.Value + (userQuota?.BonusCredits ?? 0m)) : (decimal?)null;
        var (windowStartDay, _) = CycleWindow(tier.Period, now, userQuota?.CycleResetAt);

        return new
        {
            Subject = normalizedSubject,
            TenantId = tenantFilter ?? userQuota?.TenantId,
            DisplayName = userQuota?.DisplayName,
            Handle = userQuota?.Handle,
            Year = year,
            AvailableYears = availableYears,
            Today = today,
            Stats = new
            {
                CumulativeTokens = cumulativeTokens,
                CumulativeCredits = cumulativeCredits,
                PeakDailyTokens = peakEntry?.Tokens ?? 0L,
                PeakDay = peakEntry?.Day,
                LongestTaskDurationMs = longestDurationMs,
                LongestStreakDays = longestStreak,
                CurrentStreakDays = currentStreak,
                TotalRequests = totalRequests,
                FastModeRequests = fastRequests,
                FastModePercent = totalRequests > 0 ? Math.Round(fastRequests * 100.0 / totalRequests, 1) : 0.0,
                TopReasoningEffort = topEffort,
                TopReasoningPercent = topEffortPct
            },
            Quota = new
            {
                TierId = tier.Id,
                TierName = tier.Name,
                Period = tier.Period,
                EnforceQuota = policy?.EnforceQuota ?? true,
                CycleStartDay = windowStartDay,
                UsedTokens = cycleTokens,
                TokenLimit = tokenLimit,
                RemainingTokens = tokenLimit.HasValue ? Math.Max(0L, tokenLimit.Value - cycleTokens) : (long?)null,
                BonusTokens = userQuota?.BonusTokens ?? 0L,
                UsedCredits = decimal.Round(cycleCredits, 4),
                CreditLimit = creditLimit,
                RemainingCredits = creditLimit.HasValue ? decimal.Round(Math.Max(0m, creditLimit.Value - cycleCredits), 4) : (decimal?)null,
                BonusCredits = userQuota?.BonusCredits ?? 0m,
                AlertPercent = tier.AlertPercent,
                Suspended = userQuota?.Suspended ?? false,
                Revision = userQuota?.Revision ?? 0
            },
            HeatmapDays = heatmapDays,
            Efforts = effortTotals
                .OrderByDescending(x => x.Value)
                .Select(x => new
                {
                    Effort = x.Key,
                    Requests = x.Value,
                    Percent = totalRequests > 0 ? Math.Round(x.Value * 100.0 / totalRequests, 1) : 0.0
                }).ToArray(),
            Models = modelTotals
                .OrderByDescending(x => x.Value.Tokens)
                .Select(x => new
                {
                    Model = x.Key,
                    x.Value.Requests,
                    x.Value.Tokens,
                    Credits = decimal.Round(x.Value.Credits, 4)
                }).ToArray()
        };
    }

    private static (string Effort, double Percent) ComputeTopEffort(Dictionary<string, int> efforts, int totalRequests)
    {
        if (efforts.Count == 0 || totalRequests <= 0) return ("none", 0.0);
        var best = efforts.OrderByDescending(x => x.Value).First();
        return (best.Key, Math.Round(best.Value * 100.0 / totalRequests, 1));
    }

    internal static (int Longest, int Current) ComputeStreaks(IEnumerable<string> activeDays, string today)
    {
        var parsed = new SortedSet<DateOnly>();
        foreach (var day in activeDays)
        {
            if (DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                parsed.Add(d);
        }
        if (parsed.Count == 0) return (0, 0);

        int longest = 0;
        int run = 0;
        DateOnly? prev = null;
        foreach (var d in parsed)
        {
            run = prev.HasValue && d == prev.Value.AddDays(1) ? run + 1 : 1;
            if (run > longest) longest = run;
            prev = d;
        }

        if (!DateOnly.TryParseExact(today, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var todayDate))
            todayDate = parsed.Max;

        int current = 0;
        var cursor = parsed.Contains(todayDate)
            ? todayDate
            : (parsed.Contains(todayDate.AddDays(-1)) ? todayDate.AddDays(-1) : (DateOnly?)null);
        while (cursor.HasValue && parsed.Contains(cursor.Value))
        {
            current++;
            cursor = cursor.Value.AddDays(-1);
        }
        return (longest, current);
    }
}
