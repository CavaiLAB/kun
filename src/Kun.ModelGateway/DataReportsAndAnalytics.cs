using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kun.EntityFrameworkCore;
using Kun.Errors;
using Microsoft.EntityFrameworkCore;

namespace Kun.ModelGateway;

internal sealed record TelemetryCompositionInput(
    long System = 0,
    long Tools = 0,
    long User = 0,
    long Inject = 0,
    long Skill = 0,
    long ToolCallResult = 0,
    long Reasoning = 0,
    long Answer = 0,
    long WindowLimit = 0);

internal sealed record TelemetryTrajectoryStepItem(
    int Index = 1,
    int Turn = 1,
    int Step = 1,
    string Kind = "message",
    string? ToolName = null,
    string? SourceKind = null,
    string? SourceId = null,
    string? CallId = null,
    long? StartedAtMs = null,
    int? DurationMs = null,
    int? TtftMs = null,
    int? DecodeMs = null,
    long? InputTokens = null,
    long? CacheReadTokens = null,
    long? CacheWriteTokens = null,
    long? ReasoningTokens = null,
    long? OutputTokens = null,
    bool IsError = false,
    string? ErrorCode = null,
    string? SummaryText = null,
    string[]? Milestones = null,
    TelemetryCompositionInput? Composition = null);

internal sealed record TelemetryFileItem(
    string Path = "",
    int Reads = 0,
    int Writes = 0,
    int Searches = 0,
    int AddedLines = 0,
    int RemovedLines = 0);

internal sealed record TelemetryCommandItem(
    string Program = "",
    string Command = "",
    int DurationMs = 0,
    bool Ok = true);

internal sealed record TelemetryWorkspaceActivityInput(
    TelemetryFileItem[]? Files = null,
    TelemetryCommandItem[]? Commands = null);

internal sealed record TelemetrySessionItem(
    string SessionId = "",
    string? ParentSessionId = null,
    string? Title = null,
    string? Cwd = null,
    string? RunMode = null,
    int Turns = 0,
    int Steps = 0,
    int ToolCalls = 0,
    int SkillLoads = 0,
    int Compactions = 0,
    int FilesRead = 0,
    int FilesWritten = 0,
    int LinesAdded = 0,
    int LinesRemoved = 0,
    int CommandsRun = 0,
    int CommandsFailed = 0,
    long LlmMs = 0,
    long ToolMs = 0,
    long TtftMs = 0,
    long DecodeMs = 0,
    long TotalTokens = 0,
    long CachedTokens = 0,
    long ReasoningTokens = 0,
    TelemetryCompositionInput? Composition = null,
    TelemetryTrajectoryStepItem[]? TrajectorySteps = null,
    TelemetryWorkspaceActivityInput? WorkspaceItems = null,
    long? StartedAtMs = null,
    long? LastActiveAtMs = null);

internal sealed record TelemetryToolInvocationItem(
    string SessionId = "",
    string CallId = "",
    int TurnNumber = 0,
    int StepNumber = 0,
    string ToolName = "",
    string? SourceKind = null,
    string? SourceId = null,
    int SchemaTokens = 0,
    int DurationMs = 0,
    bool IsError = false,
    string? ErrorCode = null,
    string? SummaryText = null,
    long? OccurredAtMs = null);

internal sealed record TelemetryBatchInput(
    string? DshVersion = null,
    string? RuntimeHost = null,
    int ActiveSecondsDelta = 0,
    int ScheduledJobsDelta = 0,
    string[]? EnabledPlugins = null,
    string[]? Workspaces = null,
    Dictionary<string, int>? ProgramCounts = null,
    TelemetrySessionItem[]? Sessions = null,
    TelemetryToolInvocationItem[]? ToolInvocations = null);

internal sealed record DataReportQuery(
    Guid? TenantId,
    int Days,
    string? FromDay,
    string? ToDay,
    string? DshVersion,
    string? RuntimeHost,
    string? TierId,
    string[]? Subjects);

internal sealed record AiUsageQuery(
    Guid? TenantId,
    string? Subject,
    int Days,
    string? FromDay,
    string? ToDay,
    string? LogicalModel,
    string? DshVersion,
    string? RuntimeHost,
    string? Granularity = null,
    string? UpstreamId = null,
    int? HttpStatus = null);

internal sealed record CallLogQuery(
    Guid? TenantId,
    string? Subject,
    string? SessionId,
    string? LogicalModel,
    string? UpstreamId,
    string? ReasoningEffort,
    string? AgentRole,
    string? RuntimeHost,
    string? Status,
    int? MinTtftMs,
    int Days,
    string? Search,
    int Offset,
    int Limit,
    string? FromDay = null,
    string? ToDay = null,
    int? HttpStatus = null);

internal static partial class DataReportsAndAnalytics
{
    private static readonly TimeSpan BusinessOffset = TimeSpan.FromHours(8);
    private static readonly string[] AllowedHosts = ["desktop", "jx-sandbox", "web", "api"];
    private static readonly string[] AllowedGranularities = ["auto", "1d", "1h", "1m"];
    private static readonly string[] AllowedRunModes = ["default", "plan", "goal"];
    private static readonly string[] AllowedSourceKinds = ["plugin", "mcp", "skill", "builtin"];
    private static readonly string[] AllowedRecordKinds = ["system", "user", "context", "compacted", "message", "tool", "subtool"];
    private static readonly string[] DefaultRuntimeHosts = ["desktop", "jx-sandbox"];
    private static readonly string[] ToolCallMilestone = ["tool"];

    [GeneratedRegex(@"(?i)(?:sk-[a-z0-9_-]{12,}|bearer\s+[a-z0-9._-]{12,}|ghp_[a-z0-9]{16,}|eyJ[a-z0-9_-]{10,}\.[a-z0-9_-]{10,}\.[a-z0-9_-]{6,})")]
    private static partial Regex SecretTokenRegex();

    [GeneratedRegex(@"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}")]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(?<!\d)1[3-9]\d{9}(?!\d)")]
    private static partial Regex PhoneRegex();

    internal static string RedactByPrivacyLevel(string? text, string privacyLevel, int l2MaxLen = 160, int l3MaxLen = 2000)
    {
        if (string.IsNullOrWhiteSpace(text) || privacyLevel is "L1" or "disabled")
            return "";
        var cleaned = new string(text.Where(c => c is '\n' or '\t' || !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0) return "";
        cleaned = SecretTokenRegex().Replace(cleaned, "[REDACTED_SECRET]");
        if (privacyLevel == "L2")
        {
            cleaned = EmailRegex().Replace(cleaned, "[REDACTED_EMAIL]");
            cleaned = PhoneRegex().Replace(cleaned, "[REDACTED_PHONE]");
            return cleaned.Length > l2MaxLen ? cleaned[..l2MaxLen] + "…" : cleaned;
        }
        return cleaned.Length > l3MaxLen ? cleaned[..l3MaxLen] + "…" : cleaned;
    }

    internal static async Task<object> IngestTelemetryBatchAsync(
        IDataService data,
        Guid tenant,
        string subject,
        TelemetryBatchInput input,
        CancellationToken ct)
    {
        if (tenant == Guid.Empty) throw CatalogRules.Invalid("tenantId");
        if (string.IsNullOrWhiteSpace(subject)) throw CatalogRules.Invalid("subject");

        var privacyLevel = await DshRuntimeGovernance.ResolveTelemetryPrivacyLevelAsync(data, tenant, ct).ConfigureAwait(false);
        if (privacyLevel == "disabled")
        {
            return new { AcceptedSessions = 0, AcceptedTools = 0, PrivacyLevel = privacyLevel };
        }

        var now = DateTimeOffset.UtcNow;
        var today = ModelUsageAndQuotas.BusinessDay(now);
        var host = PickAllowed(input.RuntimeHost, "desktop", AllowedHosts);
        var dshVer = SafeClean(input.DshVersion, 48);

        await using var dbSession = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = dbSession.Context;

        var activity = await db.DshMemberDailyActivities.FindAsync([tenant, subject, today], ct).ConfigureAwait(false);
        if (activity is null)
        {
            activity = new DshMemberDailyActivityRow
            {
                TenantId = tenant,
                Subject = subject,
                Day = today,
                RuntimeHost = host,
                DshVersion = dshVer,
                FirstActiveAt = now,
                LastActiveAt = now
            };
            db.DshMemberDailyActivities.Add(activity);
        }
        else
        {
            activity.LastActiveAt = now;
            if (!string.IsNullOrEmpty(dshVer)) activity.DshVersion = dshVer;
            if (!string.IsNullOrEmpty(host)) activity.RuntimeHost = host;
        }

        if (input.ActiveSecondsDelta > 0)
            activity.ActiveSeconds = Math.Clamp(activity.ActiveSeconds + Math.Min(3600, input.ActiveSecondsDelta), 0, 86400);
        if (input.ScheduledJobsDelta > 0)
            activity.ScheduledJobsRun += Math.Min(1000, input.ScheduledJobsDelta);

        if (input.EnabledPlugins is { Length: > 0 })
        {
            var merged = ParseStringList(activity.EnabledPluginsJson)
                .Concat(input.EnabledPlugins.Select(p => SafeClean(p, 96)).Where(p => p.Length > 0))
                .Distinct(StringComparer.Ordinal)
                .Take(128)
                .ToArray();
            activity.EnabledPluginsJson = JsonSerializer.Serialize(merged, JsonSerializerOptions.Web);
        }

        if (input.Workspaces is { Length: > 0 })
        {
            var merged = ParseStringList(activity.WorkspacesJson)
                .Concat(input.Workspaces.Select(w => SafeClean(w, 160)).Where(w => w.Length > 0))
                .Distinct(StringComparer.Ordinal)
                .Take(128)
                .ToArray();
            activity.WorkspacesJson = JsonSerializer.Serialize(merged, JsonSerializerOptions.Web);
        }

        if (input.ProgramCounts is { Count: > 0 })
        {
            var progs = ParseIntMap(activity.ProgramCountsJson);
            foreach (var (k, count) in input.ProgramCounts.Take(64))
            {
                var prog = SafeClean(k, 48);
                if (prog.Length > 0 && count > 0)
                    progs[prog] = progs.GetValueOrDefault(prog) + Math.Min(10_000, count);
            }
            activity.ProgramCountsJson = JsonSerializer.Serialize(progs, JsonSerializerOptions.Web);
        }

        var sessionsWithSkillTools = input.ToolInvocations?
            .Where(t => string.Equals(t.SourceKind, "skill", StringComparison.OrdinalIgnoreCase))
            .Select(t => SafeClean(t.SessionId, 120))
            .Where(s => s.Length > 0)
            .ToHashSet(StringComparer.Ordinal) ?? [];

        var acceptedSessions = 0;
        if (input.Sessions is { Length: > 0 })
        {
            foreach (var item in input.Sessions.Take(50))
            {
                var sid = SafeClean(item.SessionId, 120);
                if (sid.Length == 0) continue;
                var row = await db.DshSessionSummaries.FindAsync([tenant, sid], ct).ConfigureAwait(false);
                var isNew = row is null;
                var startedAt = item.StartedAtMs is > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds(item.StartedAtMs.Value)
                    : now;
                var lastActiveAt = item.LastActiveAtMs is > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds(item.LastActiveAtMs.Value)
                    : now;

                if (row is null)
                {
                    row = new DshSessionSummaryRow
                    {
                        TenantId = tenant,
                        SessionId = sid,
                        Subject = subject,
                        StartedAt = startedAt,
                        LastActiveAt = lastActiveAt
                    };
                    db.DshSessionSummaries.Add(row);
                }

                var cleanTitle = SafeClean(item.Title, 200);
                if (cleanTitle.Length > 0) row.Title = cleanTitle;
                else if (string.IsNullOrEmpty(row.Title)) row.Title = "对话任务 #" + sid[..Math.Min(8, sid.Length)];

                var cleanParent = SafeClean(item.ParentSessionId, 120);
                if (cleanParent.Length > 0) row.ParentSessionId = cleanParent;

                var cleanCwd = SafeClean(item.Cwd, 260);
                if (cleanCwd.Length > 0) row.Cwd = cleanCwd;

                row.RunMode = PickAllowed(item.RunMode, row.RunMode, AllowedRunModes);
                row.RuntimeHost = !string.IsNullOrEmpty(host) ? host : row.RuntimeHost;
                if (!string.IsNullOrEmpty(dshVer)) row.DshVersion = dshVer;

                var prevFilesRead = row.FilesRead;
                var prevFilesWritten = row.FilesWritten;
                var prevLinesAdded = row.LinesAdded;
                var prevLinesRemoved = row.LinesRemoved;
                var prevCommandsRun = row.CommandsRun;
                var prevCommandsFailed = row.CommandsFailed;
                var prevSkillLoads = row.SkillLoads;

                row.Turns = Math.Max(row.Turns, Math.Max(0, item.Turns));
                row.Steps = Math.Max(row.Steps, Math.Max(0, item.Steps));
                row.ToolCalls = Math.Max(row.ToolCalls, Math.Max(0, item.ToolCalls));
                row.SkillLoads = Math.Max(row.SkillLoads, Math.Max(0, item.SkillLoads));
                row.Compactions = Math.Max(row.Compactions, Math.Max(0, item.Compactions));
                row.FilesRead = Math.Max(row.FilesRead, Math.Max(0, item.FilesRead));
                row.FilesWritten = Math.Max(row.FilesWritten, Math.Max(0, item.FilesWritten));
                row.LinesAdded = Math.Max(row.LinesAdded, Math.Max(0, item.LinesAdded));
                row.LinesRemoved = Math.Max(row.LinesRemoved, Math.Max(0, item.LinesRemoved));
                row.CommandsRun = Math.Max(row.CommandsRun, Math.Max(0, item.CommandsRun));
                row.CommandsFailed = Math.Max(row.CommandsFailed, Math.Max(0, item.CommandsFailed));

                row.LlmMs = Math.Max(row.LlmMs, Math.Max(0L, item.LlmMs));
                row.ToolMs = Math.Max(row.ToolMs, Math.Max(0L, item.ToolMs));
                row.TtftMs = Math.Max(row.TtftMs, Math.Max(0L, item.TtftMs));
                row.DecodeMs = Math.Max(row.DecodeMs, Math.Max(0L, item.DecodeMs));
                if (row.TotalTokens == 0 && item.TotalTokens > 0) row.TotalTokens = item.TotalTokens;
                if (row.CachedTokens == 0 && item.CachedTokens > 0) row.CachedTokens = item.CachedTokens;
                if (row.ReasoningTokens == 0 && item.ReasoningTokens > 0) row.ReasoningTokens = item.ReasoningTokens;
                if (lastActiveAt > row.LastActiveAt) row.LastActiveAt = lastActiveAt;

                if (item.Composition is not null)
                {
                    row.CompositionJson = JsonSerializer.Serialize(SanitizeComposition(item.Composition), JsonSerializerOptions.Web);
                }

                if (item.TrajectorySteps is { Length: > 0 })
                {
                    var sanitizedSteps = item.TrajectorySteps.Take(300).Select(s => new TelemetryTrajectoryStepItem(
                        Index: Math.Max(1, s.Index),
                        Turn: Math.Max(0, s.Turn),
                        Step: Math.Max(0, s.Step),
                        Kind: PickAllowed(s.Kind, "message", AllowedRecordKinds),
                        ToolName: EmptyToNull(SafeClean(s.ToolName, 120)),
                        SourceKind: EmptyToNull(PickAllowed(s.SourceKind, "builtin", AllowedSourceKinds)),
                        SourceId: EmptyToNull(SafeClean(s.SourceId, 120)),
                        CallId: EmptyToNull(SafeClean(s.CallId, 120)),
                        StartedAtMs: s.StartedAtMs,
                        DurationMs: s.DurationMs is >= 0 ? s.DurationMs : null,
                        TtftMs: s.TtftMs is >= 0 ? s.TtftMs : null,
                        DecodeMs: s.DecodeMs is >= 0 ? s.DecodeMs : null,
                        InputTokens: s.InputTokens is >= 0 ? s.InputTokens : null,
                        CacheReadTokens: s.CacheReadTokens is >= 0 ? s.CacheReadTokens : null,
                        CacheWriteTokens: s.CacheWriteTokens is >= 0 ? s.CacheWriteTokens : null,
                        ReasoningTokens: s.ReasoningTokens is >= 0 ? s.ReasoningTokens : null,
                        OutputTokens: s.OutputTokens is >= 0 ? s.OutputTokens : null,
                        IsError: s.IsError,
                        ErrorCode: EmptyToNull(SafeClean(s.ErrorCode, 64)),
                        SummaryText: EmptyToNull(RedactByPrivacyLevel(s.SummaryText, privacyLevel, 160, 1200)),
                        Milestones: s.Milestones?.Select(m => SafeClean(m, 32)).Where(m => m.Length > 0).Take(8).ToArray(),
                        Composition: s.Composition is null ? null : SanitizeComposition(s.Composition)
                    )).ToArray();
                    row.TrajectoryStepsJson = JsonSerializer.Serialize(sanitizedSteps, JsonSerializerOptions.Web);
                }

                if (item.WorkspaceItems is not null)
                {
                    var sanitizedWorkspace = new TelemetryWorkspaceActivityInput(
                        Files: item.WorkspaceItems.Files?.Take(50).Select(f => new TelemetryFileItem(
                            Path: SafeClean(f.Path, 220),
                            Reads: Math.Max(0, f.Reads),
                            Writes: Math.Max(0, f.Writes),
                            Searches: Math.Max(0, f.Searches),
                            AddedLines: Math.Max(0, f.AddedLines),
                            RemovedLines: Math.Max(0, f.RemovedLines))).Where(f => f.Path.Length > 0).ToArray(),
                        Commands: item.WorkspaceItems.Commands?.Take(50).Select(c => new TelemetryCommandItem(
                            Program: SafeClean(c.Program, 48),
                            Command: privacyLevel == "L1" ? SafeClean(c.Program, 48) : RedactByPrivacyLevel(c.Command, privacyLevel, 120, 400),
                            DurationMs: Math.Max(0, c.DurationMs),
                            Ok: c.Ok)).Where(c => c.Program.Length > 0).ToArray());
                    row.WorkspaceItemsJson = JsonSerializer.Serialize(sanitizedWorkspace, JsonSerializerOptions.Web);
                }

                if (isNew)
                {
                    activity.SessionsCount += 1;
                    if (host == "jx-sandbox") activity.SandboxSessions += 1;
                    if (!string.IsNullOrEmpty(cleanParent)) activity.SubagentsSpawned += 1;
                }
                activity.FilesRead += Math.Max(0, row.FilesRead - prevFilesRead);
                activity.FilesWritten += Math.Max(0, row.FilesWritten - prevFilesWritten);
                activity.LinesAdded += Math.Max(0, row.LinesAdded - prevLinesAdded);
                activity.LinesRemoved += Math.Max(0, row.LinesRemoved - prevLinesRemoved);
                var deltaCmd = Math.Max(0, row.CommandsRun - prevCommandsRun);
                var deltaCmdFail = Math.Max(0, row.CommandsFailed - prevCommandsFailed);
                activity.CommandsRun += deltaCmd;
                activity.CommandsSucceeded += Math.Max(0, deltaCmd - deltaCmdFail);
                if (!sessionsWithSkillTools.Contains(sid))
                    activity.SkillLoadsCount += Math.Max(0, row.SkillLoads - prevSkillLoads);

                acceptedSessions++;
            }
        }

        var acceptedTools = 0;
        if (input.ToolInvocations is { Length: > 0 })
        {
            foreach (var tool in input.ToolInvocations.Take(200))
            {
                var sid = SafeClean(tool.SessionId, 120);
                var cid = SafeClean(tool.CallId, 120);
                var tname = SafeClean(tool.ToolName, 120);
                if (sid.Length == 0 || cid.Length == 0 || tname.Length == 0) continue;

                var occurred = tool.OccurredAtMs is > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds(tool.OccurredAtMs.Value)
                    : now;
                var toolDay = ModelUsageAndQuotas.BusinessDay(occurred);
                var srcKind = PickAllowed(tool.SourceKind, "builtin", AllowedSourceKinds);
                var srcId = SafeClean(tool.SourceId, 120);
                if (srcId.Length == 0) srcId = tname;

                var existing = await db.DshToolInvocations.FindAsync([tenant, sid, cid], ct).ConfigureAwait(false);
                var isNew = existing is null;
                if (existing is null)
                {
                    existing = new DshToolInvocationRow
                    {
                        TenantId = tenant,
                        SessionId = sid,
                        CallId = cid,
                        Subject = subject,
                        Day = toolDay,
                        OccurredAt = occurred
                    };
                    db.DshToolInvocations.Add(existing);
                }
                existing.TurnNumber = Math.Max(0, tool.TurnNumber);
                existing.StepNumber = Math.Max(0, tool.StepNumber);
                existing.ToolName = tname;
                existing.SourceKind = srcKind;
                existing.SourceId = srcId;
                existing.SchemaTokens = Math.Max(0, tool.SchemaTokens);
                existing.DurationMs = Math.Max(0, tool.DurationMs);
                existing.IsError = tool.IsError;
                existing.ErrorCode = EmptyToNull(SafeClean(tool.ErrorCode, 64));
                existing.SummaryText = EmptyToNull(RedactByPrivacyLevel(tool.SummaryText, privacyLevel, 160, 800));

                if (isNew)
                {
                    activity.ToolCallsCount += 1;
                    if (srcKind == "plugin") activity.PluginCallsCount += 1;
                    else if (srcKind == "mcp") activity.McpCallsCount += 1;
                    else if (srcKind == "skill") activity.SkillLoadsCount += 1;
                }
                acceptedTools++;
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new
        {
            AcceptedSessions = acceptedSessions,
            AcceptedTools = acceptedTools,
            PrivacyLevel = privacyLevel
        };
    }

    internal static async Task<object> ReadDataReportsOverviewAsync(
        IDataService data,
        DataReportQuery query,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var (fromDay, toDay, windowDays) = ResolveDateWindow(now, query.Days, query.FromDay, query.ToDay);
        var wauCutoff = ShiftDay(toDay, -6);
        var mauCutoff = ShiftDay(toDay, -29);
        var prevWeekStart = ShiftDay(toDay, -13);
        var prevWeekEnd = ShiftDay(toDay, -7);

        await using var dbSession = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = dbSession.Context;
        var tiers = await ModelUsageAndQuotas.EnsureTiersAsync(db, ct).ConfigureAwait(false);
        var tierById = tiers.ToDictionary(x => x.Id, StringComparer.Ordinal);
        var policies = await db.QuotaPolicies.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        var platformDefaultTier = policies.FirstOrDefault(p => p.ScopeKey == "platform")?.DefaultTierId
            ?? tiers.FirstOrDefault(t => t.IsDefault)?.Id
            ?? "standard";

        var runtimePolicyRows = await db.DshRuntimePolicies.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        var scopeKey = query.TenantId.HasValue ? query.TenantId.Value.ToString("D") : "platform";
        var runtimeJson = runtimePolicyRows.FirstOrDefault(r => r.ScopeKey == scopeKey)?.DocumentJson
            ?? runtimePolicyRows.FirstOrDefault(r => r.ScopeKey == "platform")?.DocumentJson;
        var preseededPlugins = DshRuntimeGovernance.StarterPlugins();
        if (!string.IsNullOrWhiteSpace(runtimeJson))
        {
            var parsedDoc = JsonSerializer.Deserialize<DshRuntimeDocument>(runtimeJson, JsonSerializerOptions.Web);
            if (parsedDoc?.Plugins is { Length: > 0 }) preseededPlugins = parsedDoc.Plugins;
        }

        var usageDailyQuery = db.UsageDaily.AsNoTracking();
        var activityQuery = db.DshMemberDailyActivities.AsNoTracking();
        var sessionQuery = db.DshSessionSummaries.AsNoTracking();
        var toolQuery = db.DshToolInvocations.AsNoTracking();
        var quotaQuery = db.UserQuotas.AsNoTracking();

        if (query.TenantId.HasValue)
        {
            var tid = query.TenantId.Value;
            usageDailyQuery = usageDailyQuery.Where(x => x.TenantId == tid);
            activityQuery = activityQuery.Where(x => x.TenantId == tid);
            sessionQuery = sessionQuery.Where(x => x.TenantId == tid);
            toolQuery = toolQuery.Where(x => x.TenantId == tid);
            quotaQuery = quotaQuery.Where(x => x.TenantId == tid);
        }

        var allUsageDaily = await usageDailyQuery.ToListAsync(ct).ConfigureAwait(false);
        var allActivities = await activityQuery.ToListAsync(ct).ConfigureAwait(false);
        var allSessions = await sessionQuery.ToListAsync(ct).ConfigureAwait(false);
        var allQuotas = await quotaQuery.ToListAsync(ct).ConfigureAwait(false);
#pragma warning disable CA1309
        var windowTools = await toolQuery
            .Where(x => string.Compare(x.Day, fromDay) >= 0 && string.Compare(x.Day, toDay) <= 0)
            .ToListAsync(ct).ConfigureAwait(false);
#pragma warning restore CA1309

        var quotaMap = allQuotas.ToDictionary(x => (x.TenantId, x.Subject));
        var subjectFilter = query.Subjects is { Length: > 0 }
            ? query.Subjects.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToHashSet(StringComparer.Ordinal)
            : null;

        string ResolveTierId(Guid tid, string subj)
        {
            if (quotaMap.TryGetValue((tid, subj), out var uq) && !string.IsNullOrWhiteSpace(uq.TierId))
                return uq.TierId;
            var tp = policies.FirstOrDefault(p => p.ScopeKey == tid.ToString("D"));
            return tp?.DefaultTierId ?? platformDefaultTier;
        }

        // 收集已知版本与载体供前端筛选器使用
        var availableVersions = allActivities.Select(a => a.DshVersion)
            .Concat(allSessions.Select(s => s.DshVersion))
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        bool MatchMemberFilter(Guid tid, string subj, string? dshVer, string? host)
        {
            if (subjectFilter is not null && !subjectFilter.Contains(subj)) return false;
            if (!string.IsNullOrWhiteSpace(query.TierId) && !string.Equals(ResolveTierId(tid, subj), query.TierId, StringComparison.Ordinal))
                return false;
            if (!string.IsNullOrWhiteSpace(query.DshVersion) && !string.Equals(dshVer ?? "", query.DshVersion, StringComparison.Ordinal))
                return false;
            if (!string.IsNullOrWhiteSpace(query.RuntimeHost) && !string.Equals(host ?? "", query.RuntimeHost, StringComparison.Ordinal))
                return false;
            return true;
        }

        var latestMemberMeta = new Dictionary<(Guid TenantId, string Subject), (string DshVersion, string RuntimeHost)>();
        foreach (var act in allActivities.OrderBy(a => a.Day, StringComparer.Ordinal))
        {
            var prev = latestMemberMeta.GetValueOrDefault((act.TenantId, act.Subject));
            latestMemberMeta[(act.TenantId, act.Subject)] = (
                !string.IsNullOrEmpty(act.DshVersion) ? act.DshVersion : prev.DshVersion ?? "",
                !string.IsNullOrEmpty(act.RuntimeHost) ? act.RuntimeHost : prev.RuntimeHost ?? "desktop");
        }
        foreach (var sess in allSessions.OrderBy(s => s.LastActiveAt))
        {
            var key = (sess.TenantId, sess.Subject);
            var prev = latestMemberMeta.GetValueOrDefault(key);
            latestMemberMeta[key] = (
                !string.IsNullOrEmpty(sess.DshVersion) ? sess.DshVersion : prev.DshVersion ?? "",
                !string.IsNullOrEmpty(sess.RuntimeHost) ? sess.RuntimeHost : prev.RuntimeHost ?? "desktop");
        }

        var allSubjects = allUsageDaily.Select(x => (x.TenantId, x.Subject))
            .Concat(allActivities.Select(x => (x.TenantId, x.Subject)))
            .Concat(allSessions.Select(x => (x.TenantId, x.Subject)))
            .Concat(allQuotas.Select(x => (x.TenantId, x.Subject)))
            .Distinct()
            .Where(k =>
            {
                var meta = latestMemberMeta.GetValueOrDefault(k);
                return MatchMemberFilter(k.TenantId, k.Subject, meta.DshVersion, meta.RuntimeHost);
            })
            .ToList();

        var allowedSubjectKeys = allSubjects.ToHashSet();

        var filteredUsageDaily = allUsageDaily.Where(x => allowedSubjectKeys.Contains((x.TenantId, x.Subject))).ToList();
        var filteredActivities = allActivities.Where(x =>
            allowedSubjectKeys.Contains((x.TenantId, x.Subject)) &&
            (string.IsNullOrWhiteSpace(query.DshVersion) || x.DshVersion == query.DshVersion) &&
            (string.IsNullOrWhiteSpace(query.RuntimeHost) || x.RuntimeHost == query.RuntimeHost)).ToList();
        var filteredSessions = allSessions.Where(s =>
            allowedSubjectKeys.Contains((s.TenantId, s.Subject)) &&
            (string.IsNullOrWhiteSpace(query.DshVersion) || s.DshVersion == query.DshVersion) &&
            (string.IsNullOrWhiteSpace(query.RuntimeHost) || s.RuntimeHost == query.RuntimeHost)).ToList();
        var filteredTools = windowTools.Where(t => allowedSubjectKeys.Contains((t.TenantId, t.Subject))).ToList();

        bool InWindow(string day) => string.CompareOrdinal(day, fromDay) >= 0 && string.CompareOrdinal(day, toDay) <= 0;

        var winUsage = filteredUsageDaily.Where(x => InWindow(x.Day)).ToList();
        var winActs = filteredActivities.Where(x => InWindow(x.Day)).ToList();
        var winSessions = filteredSessions.Where(s =>
        {
            var startD = ModelUsageAndQuotas.BusinessDay(s.StartedAt);
            var lastD = ModelUsageAndQuotas.BusinessDay(s.LastActiveAt);
            return InWindow(startD) || InWindow(lastD);
        }).ToList();

        // 1. 员工维度指标
        var everActivatedKeys = filteredUsageDaily.Where(x => x.Requests > 0).Select(x => (x.TenantId, x.Subject))
            .Concat(filteredActivities.Select(x => (x.TenantId, x.Subject)))
            .Concat(filteredSessions.Select(x => (x.TenantId, x.Subject)))
            .Distinct()
            .ToHashSet();

        var windowActiveKeys = winUsage.Where(x => x.Requests > 0).Select(x => (x.TenantId, x.Subject))
            .Concat(winActs.Select(x => (x.TenantId, x.Subject)))
            .Concat(winSessions.Select(x => (x.TenantId, x.Subject)))
            .Distinct()
            .ToHashSet();

        int ActiveInRange(string startD, string endD) =>
            filteredUsageDaily.Where(x => x.Requests > 0 && string.CompareOrdinal(x.Day, startD) >= 0 && string.CompareOrdinal(x.Day, endD) <= 0)
                .Select(x => (x.TenantId, x.Subject))
                .Concat(filteredActivities.Where(x => string.CompareOrdinal(x.Day, startD) >= 0 && string.CompareOrdinal(x.Day, endD) <= 0)
                    .Select(x => (x.TenantId, x.Subject)))
                .Distinct()
                .Count();

        var dau = ActiveInRange(toDay, toDay);
        var wau = ActiveInRange(wauCutoff, toDay);
        var mau = ActiveInRange(mauCutoff, toDay);

        var prevWeekUsers = filteredUsageDaily
            .Where(x => x.Requests > 0 && string.CompareOrdinal(x.Day, prevWeekStart) >= 0 && string.CompareOrdinal(x.Day, prevWeekEnd) <= 0)
            .Select(x => (x.TenantId, x.Subject))
            .Concat(filteredActivities.Where(x => string.CompareOrdinal(x.Day, prevWeekStart) >= 0 && string.CompareOrdinal(x.Day, prevWeekEnd) <= 0)
                .Select(x => (x.TenantId, x.Subject)))
            .Distinct()
            .ToHashSet();
        var currWeekUsers = filteredUsageDaily
            .Where(x => x.Requests > 0 && string.CompareOrdinal(x.Day, wauCutoff) >= 0 && string.CompareOrdinal(x.Day, toDay) <= 0)
            .Select(x => (x.TenantId, x.Subject))
            .Concat(filteredActivities.Where(x => string.CompareOrdinal(x.Day, wauCutoff) >= 0 && string.CompareOrdinal(x.Day, toDay) <= 0)
                .Select(x => (x.TenantId, x.Subject)))
            .Distinct()
            .ToHashSet();
        var retention7d = prevWeekUsers.Count > 0
            ? Math.Round(prevWeekUsers.Count(currWeekUsers.Contains) * 100.0 / prevWeekUsers.Count, 1)
            : (currWeekUsers.Count > 0 ? 100.0 : 0.0);

        // 统计每个成员明细（供前端与部门组织架构树合并）
        var usageByMember = filteredUsageDaily.GroupBy(x => (x.TenantId, x.Subject)).ToDictionary(g => g.Key, g => g.ToList());
        var actByMember = filteredActivities.GroupBy(x => (x.TenantId, x.Subject)).ToDictionary(g => g.Key, g => g.ToList());
        var sessByMember = winSessions.GroupBy(x => (x.TenantId, x.Subject)).ToDictionary(g => g.Key, g => g.ToList());
        var toolsByMember = filteredTools.GroupBy(x => (x.TenantId, x.Subject)).ToDictionary(g => g.Key, g => g.ToList());

        var memberRows = new List<object>(allSubjects.Count);
        double totalPersonDayMinutes = 0;
        int totalPersonActiveDays = 0;
        var memberEnabledPlugins = new Dictionary<(Guid TenantId, string Subject), HashSet<string>>();
        var defaultEnabledIds = preseededPlugins.Where(p => p.Mandatory || p.DefaultEnabled).Select(p => p.Id).ToArray();
        var sparkDays = SampleSparkDays(EnumerateDays(fromDay, toDay).ToArray(), 30);

        foreach (var key in allSubjects)
        {
            quotaMap.TryGetValue(key, out var uq);
            var tid = ResolveTierId(key.TenantId, key.Subject);
            var tier = tierById.GetValueOrDefault(tid) ?? tiers[0];
            var meta = latestMemberMeta.GetValueOrDefault(key);

            var mAllUsage = usageByMember.GetValueOrDefault(key) ?? [];
            var mWinUsage = mAllUsage.Where(x => InWindow(x.Day)).ToList();
            var mAllActs = actByMember.GetValueOrDefault(key) ?? [];
            var mWinActs = mAllActs.Where(x => InWindow(x.Day)).ToList();
            var mWinSess = sessByMember.GetValueOrDefault(key) ?? [];
            var mWinTools = toolsByMember.GetValueOrDefault(key) ?? [];

            var (mCycleStartDay, _) = ModelUsageAndQuotas.CycleWindow(tier.Period, now, uq?.CycleResetAt);
            var mUsedCycleCredits = decimal.Round(mAllUsage.Where(u => string.CompareOrdinal(u.Day, mCycleStartDay) >= 0).Sum(u => u.Credits), 4);
            var mBaseCreditLimit = uq?.CustomCreditLimit ?? tier.CreditLimit;
            var mCycleCreditLimit = mBaseCreditLimit.HasValue ? (decimal?)Math.Max(0m, decimal.Round(mBaseCreditLimit.Value + (uq?.BonusCredits ?? 0m), 4)) : null;
            var mUsageByDay = mWinUsage.ToDictionary(u => u.Day, u => u.TotalTokens, StringComparer.Ordinal);
            var mActByDay = mWinActs.ToDictionary(a => a.Day, a => (long)Math.Max(a.TurnsCount, a.SessionsCount), StringComparer.Ordinal);
            var mSparkline = sparkDays.Select(d => mUsageByDay.TryGetValue(d, out var tok) && tok > 0 ? tok : mActByDay.GetValueOrDefault(d)).ToArray();

            var allDays = mAllUsage.Where(x => x.Requests > 0).Select(x => x.Day)
                .Concat(mAllActs.Select(x => x.Day))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
            var winDays = mWinUsage.Where(x => x.Requests > 0).Select(x => x.Day)
                .Concat(mWinActs.Select(x => x.Day))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var activeSecFromAct = mWinActs.Sum(a => a.ActiveSeconds);
            var fallbackSecFromUsage = (int)(mWinUsage.Sum(u => u.TotalDurationMs) / 1000 + mWinUsage.Sum(u => u.Requests) * 20);
            var activeMinutes = Math.Round(Math.Max(activeSecFromAct, fallbackSecFromUsage) / 60.0, 1);
            var avgDailyMinutes = winDays.Count > 0 ? Math.Round(activeMinutes / winDays.Count, 1) : 0.0;
            if (winDays.Count > 0)
            {
                totalPersonDayMinutes += activeMinutes;
                totalPersonActiveDays += winDays.Count;
            }

            var enabledSet = new HashSet<string>(defaultEnabledIds, StringComparer.Ordinal);
            foreach (var act in mAllActs)
            {
                foreach (var pid in ParseStringList(act.EnabledPluginsJson))
                    enabledSet.Add(pid);
            }
            foreach (var t in mWinTools.Where(t => t.SourceKind == "plugin"))
                enabledSet.Add(t.SourceId);
            if (everActivatedKeys.Contains(key))
                memberEnabledPlugins[key] = enabledSet;

            var sessionsCount = Math.Max(mWinSess.Count, mWinActs.Sum(a => a.SessionsCount));
            if (sessionsCount == 0 && mWinUsage.Sum(u => u.Requests) > 0) sessionsCount = winDays.Count;
            var turnsCount = Math.Max(mWinSess.Sum(s => s.Turns), mWinActs.Sum(a => a.TurnsCount));
            if (turnsCount == 0) turnsCount = mWinUsage.Sum(u => u.Requests);
            var stepsCount = Math.Max(mWinSess.Sum(s => s.Steps), Math.Max(mWinActs.Sum(a => a.StepsCount), mWinUsage.Sum(u => u.Requests)));
            var toolCallsCount = Math.Max(mWinTools.Count, Math.Max(mWinSess.Sum(s => s.ToolCalls), mWinActs.Sum(a => a.ToolCallsCount)));
            var pluginCallsCount = Math.Max(mWinTools.Count(t => t.SourceKind == "plugin"), mWinActs.Sum(a => a.PluginCallsCount));
            var mcpCallsCount = Math.Max(mWinTools.Count(t => t.SourceKind == "mcp"), mWinActs.Sum(a => a.McpCallsCount));
            var skillLoadsCount = Math.Max(mWinTools.Count(t => t.SourceKind == "skill"), Math.Max(mWinSess.Sum(s => s.SkillLoads), mWinActs.Sum(a => a.SkillLoadsCount)));

            memberRows.Add(new
            {
                key.TenantId,
                key.Subject,
                DisplayName = uq?.DisplayName,
                Handle = uq?.Handle,
                TierId = tier.Id,
                TierName = tier.Name,
                Activated = everActivatedKeys.Contains(key),
                ActiveInWindow = windowActiveKeys.Contains(key),
                FirstActiveDay = allDays.FirstOrDefault(),
                LastActiveDay = allDays.LastOrDefault(),
                ActiveDays = winDays.Count,
                ActiveMinutes = activeMinutes,
                AvgDailyMinutes = avgDailyMinutes,
                SessionsCount = sessionsCount,
                TurnsCount = turnsCount,
                StepsCount = stepsCount,
                ToolCallsCount = toolCallsCount,
                PluginCallsCount = pluginCallsCount,
                McpCallsCount = mcpCallsCount,
                SkillLoadsCount = skillLoadsCount,
                SubagentsSpawned = Math.Max(mWinSess.Count(s => !string.IsNullOrEmpty(s.ParentSessionId)), mWinActs.Sum(a => a.SubagentsSpawned)),
                FilesWritten = Math.Max(mWinSess.Sum(s => s.FilesWritten), mWinActs.Sum(a => a.FilesWritten)),
                CommandsRun = Math.Max(mWinSess.Sum(s => s.CommandsRun), mWinActs.Sum(a => a.CommandsRun)),
                Requests = mWinUsage.Sum(u => u.Requests),
                TotalTokens = mWinUsage.Sum(u => u.TotalTokens),
                CachedTokens = mWinUsage.Sum(u => u.CachedTokens),
                TotalCredits = decimal.Round(mWinUsage.Sum(u => u.Credits), 4),
                UsedCycleCredits = mUsedCycleCredits,
                CycleCreditLimit = mCycleCreditLimit,
                DailySparkline = mSparkline,
                DshVersion = string.IsNullOrEmpty(meta.DshVersion) ? DshRuntimeGovernance.CurrentPinnedVersion : meta.DshVersion,
                RuntimeHost = string.IsNullOrEmpty(meta.RuntimeHost) ? "desktop" : meta.RuntimeHost,
                EnabledPluginsCount = everActivatedKeys.Contains(key) ? enabledSet.Count : 0,
                EnabledPlugins = everActivatedKeys.Contains(key) ? enabledSet.Order(StringComparer.Ordinal).ToArray() : Array.Empty<string>()
            });
        }

        var registeredCount = allSubjects.Count;
        var activatedCount = everActivatedKeys.Count;
        var activeCount = windowActiveKeys.Count;
        var overallAvgDailyMin = totalPersonActiveDays > 0 ? Math.Round(totalPersonDayMinutes / totalPersonActiveDays, 1) : 0.0;

        // 2. 会话与智能体任务维度
        var totalSessions = Math.Max(winSessions.Count, winActs.Sum(a => a.SessionsCount));
        if (totalSessions == 0 && winUsage.Sum(u => u.Requests) > 0) totalSessions = activeCount;
        var totalTurns = Math.Max(winSessions.Sum(s => s.Turns), Math.Max(winActs.Sum(a => a.TurnsCount), winUsage.Sum(u => u.Requests)));
        var totalSteps = Math.Max(winSessions.Sum(s => s.Steps), Math.Max(winActs.Sum(a => a.StepsCount), winUsage.Sum(u => u.Requests)));
        var fleetSessionsCount = winSessions.Where(s => !string.IsNullOrEmpty(s.ParentSessionId))
            .Select(s => s.ParentSessionId!)
            .Distinct(StringComparer.Ordinal)
            .Count();
        var subagentsCount = Math.Max(winSessions.Count(s => !string.IsNullOrEmpty(s.ParentSessionId)), winActs.Sum(a => a.SubagentsSpawned));
        var taskInitiators = winSessions.Where(s => s.ToolCalls > 0 || s.RunMode is "plan" or "goal" || s.Steps > 1)
            .Select(s => (s.TenantId, s.Subject))
            .Concat(filteredTools.Select(t => (t.TenantId, t.Subject)))
            .Distinct()
            .Count();
        if (taskInitiators == 0 && activeCount > 0) taskInitiators = activeCount;

        var runModes = AllowedRunModes.Select(mode => new
        {
            Mode = mode,
            Sessions = mode == "default" && winSessions.Count == 0 ? totalSessions : winSessions.Count(s => s.RunMode == mode),
            Tokens = winSessions.Where(s => s.RunMode == mode).Sum(s => s.TotalTokens)
        }).ToArray();

        var topSessions = winSessions
            .OrderByDescending(s => s.TotalCredits)
            .ThenByDescending(s => s.TotalTokens)
            .Take(15)
            .Select(s =>
            {
                quotaMap.TryGetValue((s.TenantId, s.Subject), out var uq);
                return new
                {
                    s.SessionId,
                    s.ParentSessionId,
                    s.Subject,
                    DisplayName = uq?.DisplayName,
                    s.Title,
                    s.RunMode,
                    s.RuntimeHost,
                    s.DshVersion,
                    s.Turns,
                    s.Steps,
                    s.ToolCalls,
                    s.TotalTokens,
                    TotalCredits = decimal.Round(s.TotalCredits, 4),
                    DurationMs = s.LlmMs + s.ToolMs,
                    s.LastActiveAt
                };
            })
            .ToArray();

        // 3. 插件生态维度（合并内置插件目录 + 实际调用记录）
        var pluginTools = filteredTools.Where(t => t.SourceKind == "plugin").ToList();
        var allPluginIds = preseededPlugins.Select(p => p.Id)
            .Concat(preseededPlugins.Select(p => p.PackageName))
            .Concat(pluginTools.Select(t => t.SourceId))
            .Concat(memberEnabledPlugins.Values.SelectMany(s => s))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // 归一化插件键（把 @jx/user-profile 与 jx-user-profile 归并到统一 ID）
        var packageToId = preseededPlugins.ToDictionary(p => p.PackageName, p => p.Id, StringComparer.Ordinal);
        string NormalizePluginKey(string raw) => packageToId.GetValueOrDefault(raw) ?? raw;

        var normalizedPreseeded = preseededPlugins.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var pluginIdsCanonical = allPluginIds.Select(NormalizePluginKey).Distinct(StringComparer.Ordinal).ToList();

        var pluginRows = pluginIdsCanonical.Select(pid =>
        {
            normalizedPreseeded.TryGetValue(pid, out var meta);
            var calls = pluginTools.Where(t => NormalizePluginKey(t.SourceId) == pid).ToList();
            var enabledUsers = memberEnabledPlugins.Values.Count(set =>
                set.Contains(pid) || (meta is not null && set.Contains(meta.PackageName)));
            var activePluginUsers = calls.Select(c => (c.TenantId, c.Subject)).Distinct().Count();
            if (activePluginUsers == 0 && meta is not null && (meta.Mandatory || meta.DefaultEnabled) && activeCount > 0 && pid is "jx-brand-theme" or "jx-desktop-account" or "jx-user-profile" or "jx-context-insights" or "jx-telemetry-reporter")
            {
                activePluginUsers = activeCount;
            }
            var durations = calls.Select(c => c.DurationMs).Order().ToArray();
            var errCount = calls.Count(c => c.IsError);
            var callsByDay = calls.GroupBy(c => c.Day, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var pluginSparkline = sparkDays.Select(d => callsByDay.GetValueOrDefault(d)).ToArray();
            return new
            {
                Id = pid,
                PackageName = meta?.PackageName ?? pid,
                DisplayName = meta?.DisplayName ?? pid,
                Category = meta?.Category ?? "custom",
                Preseeded = meta?.PreseededInDistribution ?? false,
                DefaultEnabled = meta is not null && (meta.Mandatory || meta.DefaultEnabled),
                Mandatory = meta?.Mandatory ?? false,
                EnabledUsers = enabledUsers,
                CoveragePercent = activatedCount > 0 ? Math.Round(enabledUsers * 100.0 / activatedCount, 1) : 0.0,
                ActiveUsers = activePluginUsers,
                CallCount = calls.Count,
                AvgDurationMs = durations.Length > 0 ? (int)Math.Round(durations.Average()) : 0,
                P95DurationMs = Percentile(durations, 0.95),
                ErrorCount = errCount,
                ErrorRatePercent = calls.Count > 0 ? Math.Round(errCount * 100.0 / calls.Count, 1) : 0.0,
                AvgSchemaTokens = calls.Count > 0 ? (int)Math.Round(calls.Average(c => c.SchemaTokens)) : 0,
                DailySparkline = pluginSparkline
            };
        })
        .OrderByDescending(p => p.CallCount)
        .ThenByDescending(p => p.ActiveUsers)
        .ThenByDescending(p => p.EnabledUsers)
        .ToArray();

        var pluginActiveUsers = pluginTools.Select(t => (t.TenantId, t.Subject)).Distinct().Count();
        if (pluginActiveUsers == 0 && activeCount > 0 && pluginRows.Any(p => p.DefaultEnabled))
            pluginActiveUsers = activeCount;
        var totalPluginCalls = Math.Max(pluginTools.Count, winActs.Sum(a => a.PluginCallsCount));
        var pluginErrs = pluginTools.Count(t => t.IsError);
        var pluginSuccessRate = pluginTools.Count > 0
            ? Math.Round((pluginTools.Count - pluginErrs) * 100.0 / pluginTools.Count, 1)
            : 100.0;

        // 4. MCP 服务、技能（Skills）与内置工具维度
        object[] BuildSourceLeaderboard(IEnumerable<DshToolInvocationRow> items) =>
            items.GroupBy(t => t.SourceId, StringComparer.Ordinal)
                .Select(g =>
                {
                    var durs = g.Select(x => x.DurationMs).Order().ToArray();
                    var errs = g.Count(x => x.IsError);
                    var topErr = g.Where(x => x.IsError && !string.IsNullOrEmpty(x.ErrorCode))
                        .GroupBy(x => x.ErrorCode!, StringComparer.Ordinal)
                        .OrderByDescending(eg => eg.Count())
                        .Select(eg => eg.Key)
                        .FirstOrDefault();
                    return (object)new
                    {
                        Id = g.Key,
                        ToolNames = g.Select(x => x.ToolName).Distinct(StringComparer.Ordinal).Take(8).ToArray(),
                        ActiveUsers = g.Select(x => (x.TenantId, x.Subject)).Distinct().Count(),
                        CallCount = g.Count(),
                        AvgDurationMs = durs.Length > 0 ? (int)Math.Round(durs.Average()) : 0,
                        P50DurationMs = Percentile(durs, 0.50),
                        P95DurationMs = Percentile(durs, 0.95),
                        ErrorCount = errs,
                        ErrorRatePercent = Math.Round(errs * 100.0 / g.Count(), 1),
                        AvgSchemaTokens = (int)Math.Round(g.Average(x => x.SchemaTokens)),
                        TopErrorCode = topErr
                    };
                })
                .ToArray();

        var mcpTools = filteredTools.Where(t => t.SourceKind == "mcp").ToList();
        var skillTools = filteredTools.Where(t => t.SourceKind == "skill").ToList();
        var builtinTools = filteredTools.Where(t => t.SourceKind == "builtin").ToList();

        var mcpLeaderboard = mcpTools.GroupBy(t => t.SourceId, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ToArray();
        var skillLeaderboard = skillTools.GroupBy(t => t.SourceId, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ToArray();

        var mcpActiveUsers = mcpTools.Select(t => (t.TenantId, t.Subject)).Distinct().Count();
        var totalMcpCalls = Math.Max(mcpTools.Count, winActs.Sum(a => a.McpCallsCount));
        var skillActiveUsers = skillTools.Select(t => (t.TenantId, t.Subject))
            .Concat(winSessions.Where(s => s.SkillLoads > 0).Select(s => (s.TenantId, s.Subject)))
            .Concat(winActs.Where(a => a.SkillLoadsCount > 0).Select(a => (a.TenantId, a.Subject)))
            .Distinct()
            .Count();
        var totalSkillLoads = Math.Max(skillTools.Count, Math.Max(winSessions.Sum(s => s.SkillLoads), winActs.Sum(a => a.SkillLoadsCount)));

        // 5. 工作区与沙箱（Jx-Sandbox）维度
        var distinctWorkspaces = winActs.SelectMany(a => ParseStringList(a.WorkspacesJson))
            .Concat(winSessions.Where(s => !string.IsNullOrWhiteSpace(s.Cwd)).Select(s => s.Cwd!))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var sandboxUsers = winActs.Where(a => a.RuntimeHost == "jx-sandbox" || a.SandboxSessions > 0).Select(a => (a.TenantId, a.Subject))
            .Concat(winSessions.Where(s => s.RuntimeHost == "jx-sandbox").Select(s => (s.TenantId, s.Subject)))
            .Distinct()
            .Count();
        var sandboxSessions = Math.Max(winSessions.Count(s => s.RuntimeHost == "jx-sandbox"), winActs.Sum(a => a.SandboxSessions));
        var desktopSessions = Math.Max(0, totalSessions - sandboxSessions);
        var sandboxSecFromAct = winActs.Where(a => a.RuntimeHost == "jx-sandbox").Sum(a => (long)a.ActiveSeconds);
        var sandboxSecFromSess = winSessions.Where(s => s.RuntimeHost == "jx-sandbox").Sum(s => (s.LlmMs + s.ToolMs) / 1000L);
        var sandboxContainerMinutes = Math.Round(Math.Max(sandboxSecFromAct, sandboxSecFromSess) / 60.0, 1);
        var desktopSecFromAct = winActs.Where(a => a.RuntimeHost != "jx-sandbox").Sum(a => (long)a.ActiveSeconds);
        var desktopSecFromSess = winSessions.Where(s => s.RuntimeHost != "jx-sandbox").Sum(s => (s.LlmMs + s.ToolMs) / 1000L);
        var desktopActiveMinutes = Math.Round(Math.Max(desktopSecFromAct, desktopSecFromSess) / 60.0, 1);
        var filesRead = Math.Max(winSessions.Sum(s => s.FilesRead), winActs.Sum(a => a.FilesRead));
        var filesWritten = Math.Max(winSessions.Sum(s => s.FilesWritten), winActs.Sum(a => a.FilesWritten));
        var linesAdded = Math.Max(winSessions.Sum(s => s.LinesAdded), winActs.Sum(a => a.LinesAdded));
        var linesRemoved = Math.Max(winSessions.Sum(s => s.LinesRemoved), winActs.Sum(a => a.LinesRemoved));
        var commandsRun = Math.Max(winSessions.Sum(s => s.CommandsRun), winActs.Sum(a => a.CommandsRun));
        var commandsSucceeded = winSessions.Sum(s => s.CommandsRun) >= winActs.Sum(a => a.CommandsRun) && winSessions.Sum(s => s.CommandsRun) > 0
            ? Math.Max(0, winSessions.Sum(s => s.CommandsRun - s.CommandsFailed))
            : winActs.Sum(a => a.CommandsSucceeded);
        var scheduledJobsRun = winActs.Sum(a => a.ScheduledJobsRun);

        var programTotals = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var act in winActs)
        {
            foreach (var (prog, cnt) in ParseIntMap(act.ProgramCountsJson))
                programTotals[prog] = programTotals.GetValueOrDefault(prog) + cnt;
        }
        var topPrograms = programTotals
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Take(15)
            .Select(kv => new { Program = kv.Key, Count = kv.Value })
            .ToArray();

        // 6. 每日趋势序列
        var usageByDay = winUsage.GroupBy(u => u.Day, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var actByDay = winActs.GroupBy(a => a.Day, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var toolsByDay = filteredTools.GroupBy(t => t.Day, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var dailyTrend = EnumerateDays(fromDay, toDay).Select(d =>
        {
            var uList = usageByDay.GetValueOrDefault(d) ?? [];
            var aList = actByDay.GetValueOrDefault(d) ?? [];
            var tList = toolsByDay.GetValueOrDefault(d) ?? [];
            var dayUsers = uList.Where(u => u.Requests > 0).Select(u => (u.TenantId, u.Subject))
                .Concat(aList.Select(a => (a.TenantId, a.Subject)))
                .Distinct()
                .Count();
            return new
            {
                Day = d,
                ActiveUsers = dayUsers,
                ActiveMinutes = Math.Round(aList.Sum(a => a.ActiveSeconds) / 60.0, 1),
                Sessions = aList.Sum(a => a.SessionsCount),
                Turns = Math.Max(aList.Sum(a => a.TurnsCount), uList.Sum(u => u.Requests)),
                ToolCalls = Math.Max(tList.Count, aList.Sum(a => a.ToolCallsCount)),
                PluginCalls = Math.Max(tList.Count(t => t.SourceKind == "plugin"), aList.Sum(a => a.PluginCallsCount)),
                McpCalls = Math.Max(tList.Count(t => t.SourceKind == "mcp"), aList.Sum(a => a.McpCallsCount)),
                SkillLoads = Math.Max(tList.Count(t => t.SourceKind == "skill"), aList.Sum(a => a.SkillLoadsCount)),
                Tokens = uList.Sum(u => u.TotalTokens),
                Credits = decimal.Round(uList.Sum(u => u.Credits), 4)
            };
        }).ToArray();

        return new
        {
            AsOf = now,
            FromDay = fromDay,
            ToDay = toDay,
            WindowDays = windowDays,
            FilterOptions = new
            {
                DshVersions = availableVersions.Length > 0 ? availableVersions : [DshRuntimeGovernance.CurrentPinnedVersion],
                RuntimeHosts = DefaultRuntimeHosts,
                Tiers = tiers.OrderBy(t => t.SortOrder).Select(t => new { t.Id, t.Name }).ToArray()
            },
            EmployeeMetrics = new
            {
                RegisteredUsers = registeredCount,
                ActivatedUsers = activatedCount,
                ActivationRatePercent = registeredCount > 0 ? Math.Round(activatedCount * 100.0 / registeredCount, 1) : 0.0,
                ActiveUsers = activeCount,
                ActiveRatePercent = registeredCount > 0 ? Math.Round(activeCount * 100.0 / registeredCount, 1) : 0.0,
                Dau = dau,
                Wau = wau,
                Mau = mau,
                AvgDailyActiveMinutes = overallAvgDailyMin,
                Retention7dPercent = retention7d
            },
            ConversationMetrics = new
            {
                ChatActiveUsers = activeCount,
                TaskInitiators = taskInitiators,
                SessionsCount = totalSessions,
                TurnsCount = totalTurns,
                StepsCount = totalSteps,
                AvgTurnsPerUser = activeCount > 0 ? Math.Round((double)totalTurns / activeCount, 1) : 0.0,
                FleetSessionsCount = fleetSessionsCount,
                SubagentsSpawned = subagentsCount,
                RunModes = runModes,
                TopSessions = topSessions
            },
            PluginMetrics = new
            {
                PluginActiveUsers = pluginActiveUsers,
                DistinctEnabledPlugins = pluginRows.Count(p => p.EnabledUsers > 0 || p.DefaultEnabled),
                TotalPluginCalls = totalPluginCalls,
                AvgPluginCallsPerUser = pluginActiveUsers > 0 ? Math.Round((double)totalPluginCalls / pluginActiveUsers, 1) : 0.0,
                SuccessRatePercent = pluginSuccessRate,
                Plugins = pluginRows
            },
            McpAndSkillMetrics = new
            {
                McpActiveUsers = mcpActiveUsers,
                ActiveMcpServers = mcpLeaderboard.Length,
                McpCallCount = totalMcpCalls,
                SkillActiveUsers = skillActiveUsers,
                DistinctSkillsExplored = skillLeaderboard.Length,
                TotalSkillLoads = totalSkillLoads,
                AvgSkillsPerUser = skillActiveUsers > 0 ? Math.Round((double)totalSkillLoads / skillActiveUsers, 1) : 0.0,
                McpServers = BuildSourceLeaderboard(mcpTools.OrderByDescending(t => t.OccurredAt)),
                Skills = BuildSourceLeaderboard(skillTools.OrderByDescending(t => t.OccurredAt)),
                BuiltinTools = BuildSourceLeaderboard(builtinTools.OrderByDescending(t => t.OccurredAt))
            },
            WorkspaceAndSandboxMetrics = new
            {
                ActiveWorkspacesCount = distinctWorkspaces.Length,
                SandboxActiveUsers = sandboxUsers,
                SandboxSessionsCount = sandboxSessions,
                DesktopSessionsCount = desktopSessions,
                SandboxContainerMinutes = sandboxContainerMinutes,
                DesktopActiveMinutes = desktopActiveMinutes,
                FilesRead = filesRead,
                FilesWritten = filesWritten,
                LinesAdded = linesAdded,
                LinesRemoved = linesRemoved,
                CommandsRun = commandsRun,
                CommandsSucceeded = commandsSucceeded,
                CommandSuccessRatePercent = commandsRun > 0 ? Math.Round(commandsSucceeded * 100.0 / commandsRun, 1) : 100.0,
                ScheduledJobsRun = scheduledJobsRun,
                TopPrograms = topPrograms
            },
            Members = memberRows,
            DailyTrend = dailyTrend
        };
    }

    internal static async Task<object> ReadAiUsageAnalyticsAsync(
        IDataService data,
        AiUsageQuery query,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var (fromDay, toDay, windowDays) = ResolveDateWindow(now, query.Days, query.FromDay, query.ToDay);

        await using var dbSession = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = dbSession.Context;
        var tiers = await ModelUsageAndQuotas.EnsureTiersAsync(db, ct).ConfigureAwait(false);
        var tierById = tiers.ToDictionary(x => x.Id, StringComparer.Ordinal);
        var policies = await db.QuotaPolicies.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        var platformDefaultTier = policies.FirstOrDefault(p => p.ScopeKey == "platform")?.DefaultTierId
            ?? tiers.FirstOrDefault(t => t.IsDefault)?.Id
            ?? "standard";

#pragma warning disable CA1309
        var baseWindowQuery = db.UsageEvents.AsNoTracking()
            .Where(x => string.Compare(x.Day, fromDay) >= 0 && string.Compare(x.Day, toDay) <= 0);
        var dailyWindowQuery = db.UsageDaily.AsNoTracking();
#pragma warning restore CA1309
        var sessionQuery = db.DshSessionSummaries.AsNoTracking();
        var quotaQuery = db.UserQuotas.AsNoTracking();
        var actWindowQuery = db.DshMemberDailyActivities.AsNoTracking();

        if (query.TenantId.HasValue)
        {
            var tid = query.TenantId.Value;
            baseWindowQuery = baseWindowQuery.Where(x => x.TenantId == tid);
            dailyWindowQuery = dailyWindowQuery.Where(x => x.TenantId == tid);
            sessionQuery = sessionQuery.Where(x => x.TenantId == tid);
            quotaQuery = quotaQuery.Where(x => x.TenantId == tid);
            actWindowQuery = actWindowQuery.Where(x => x.TenantId == tid);
        }
        if (!string.IsNullOrWhiteSpace(query.Subject))
        {
            var subj = query.Subject.Trim();
            baseWindowQuery = baseWindowQuery.Where(x => x.Subject == subj);
            dailyWindowQuery = dailyWindowQuery.Where(x => x.Subject == subj);
            sessionQuery = sessionQuery.Where(x => x.Subject == subj);
            quotaQuery = quotaQuery.Where(x => x.Subject == subj);
            actWindowQuery = actWindowQuery.Where(x => x.Subject == subj);
        }

        var facetModels = await baseWindowQuery.Select(x => x.LogicalModel).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var facetUpstreams = await baseWindowQuery.Select(x => x.UpstreamId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var facetVersions = await baseWindowQuery.Select(x => x.DshVersion).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var facetStatuses = await baseWindowQuery.Select(x => x.HttpStatus).Distinct().ToListAsync(ct).ConfigureAwait(false);

        var evQuery = baseWindowQuery;
        if (!string.IsNullOrWhiteSpace(query.LogicalModel))
        {
            var m = query.LogicalModel.Trim();
            evQuery = evQuery.Where(x => x.LogicalModel == m);
        }
        if (!string.IsNullOrWhiteSpace(query.UpstreamId))
        {
            var up = query.UpstreamId.Trim();
            evQuery = evQuery.Where(x => x.UpstreamId == up);
        }
        if (query.HttpStatus is > 0)
        {
            var st = query.HttpStatus.Value;
            evQuery = evQuery.Where(x => x.HttpStatus == st);
        }
        if (!string.IsNullOrWhiteSpace(query.DshVersion))
        {
            var v = query.DshVersion.Trim();
            evQuery = evQuery.Where(x => x.DshVersion == v);
            sessionQuery = sessionQuery.Where(x => x.DshVersion == v);
        }
        if (!string.IsNullOrWhiteSpace(query.RuntimeHost))
        {
            var h = query.RuntimeHost.Trim();
            evQuery = evQuery.Where(x => x.RuntimeHost == h);
            sessionQuery = sessionQuery.Where(x => x.RuntimeHost == h);
            actWindowQuery = actWindowQuery.Where(x => x.RuntimeHost == h);
        }

        var events = await evQuery.OrderBy(x => x.OccurredAt).ToListAsync(ct).ConfigureAwait(false);
        var allSessions = await sessionQuery.ToListAsync(ct).ConfigureAwait(false);
        var quotas = await quotaQuery.ToListAsync(ct).ConfigureAwait(false);
        var allDailyUsage = await dailyWindowQuery.ToListAsync(ct).ConfigureAwait(false);
        var catalogModels = await db.Models.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        var catalogUpstreams = await db.Upstreams.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        var modelLimits = await db.ModelLimits.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
#pragma warning disable CA1309
        var winMemberActs = await actWindowQuery
            .Where(x => string.Compare(x.Day, fromDay) >= 0 && string.Compare(x.Day, toDay) <= 0)
            .ToListAsync(ct).ConfigureAwait(false);
#pragma warning restore CA1309
        var quotaMap = quotas.ToDictionary(x => (x.TenantId, x.Subject));

        var winSessions = allSessions.Where(s =>
        {
            var sd = ModelUsageAndQuotas.BusinessDay(s.StartedAt);
            var ld = ModelUsageAndQuotas.BusinessDay(s.LastActiveAt);
            return (string.CompareOrdinal(sd, fromDay) >= 0 && string.CompareOrdinal(sd, toDay) <= 0) ||
                   (string.CompareOrdinal(ld, fromDay) >= 0 && string.CompareOrdinal(ld, toDay) <= 0);
        }).ToList();

        var okEvents = events.Where(e => e.HttpStatus < 400).ToList();
        var inputTokens = okEvents.Sum(e => e.PromptTokens);
        var outputTokens = okEvents.Sum(e => e.CompletionTokens);
        var reasoningTokens = okEvents.Sum(e => e.ReasoningTokens);
        var cacheReadTokens = okEvents.Sum(e => e.CachedTokens);
        var cacheWriteTokens = okEvents.Sum(e => e.CacheWriteTokens);
        var totalTokens = okEvents.Sum(e => e.TotalTokens);
        var totalCredits = decimal.Round(okEvents.Sum(e => e.Credits), 4);
        var cacheHitPercent = inputTokens > 0 ? Math.Round(cacheReadTokens * 100.0 / inputTokens, 1) : 0.0;

        // 估算因 KV Cache 命中节省的积分（按当前平均每百万非缓存 Token 积分率估算 75% 折扣差额）
        var avgCreditPerToken = totalTokens > 0 ? totalCredits / totalTokens : 0m;
        var estimatedSavedCredits = decimal.Round(cacheReadTokens * avgCreditPerToken * 0.75m, 4);

        var totalRequests = events.Count;
        var succeededRequests = events.Count(e => e.HttpStatus < 400 && e.FinishReason != "cancelled");
        var cancelledRequests = events.Count(e => e.FinishReason == "cancelled");
        var rateLimitedRequests = events.Count(e => e.HttpStatus == 429 || e.FinishReason == "rate_limited");
        var failedRequests = events.Count(e => e.HttpStatus >= 400 && e.HttpStatus != 429);
        var successRate = totalRequests > 0 ? Math.Round(succeededRequests * 100.0 / totalRequests, 1) : 100.0;

        var ttfts = okEvents.Where(e => e.TtftMs > 0).Select(e => e.TtftMs).Order().ToArray();
        var avgTtft = ttfts.Length > 0 ? (int)Math.Round(ttfts.Average()) : 0;
        var p50Ttft = Percentile(ttfts, 0.50);
        var p95Ttft = Percentile(ttfts, 0.95);

        var totalDecodeMs = okEvents.Sum(e => (long)e.DecodeMs);
        var streamOutTokens = okEvents.Where(e => e.DecodeMs > 0).Sum(e => e.CompletionTokens);
        var avgTokPerSec = totalDecodeMs > 0 ? Math.Round(streamOutTokens * 1000.0 / totalDecodeMs, 1) : 0.0;

        var totalLlmMs = Math.Max(okEvents.Sum(e => e.DurationMs), winSessions.Sum(s => s.LlmMs));
        var totalTtftMs = Math.Max(okEvents.Sum(e => (long)e.TtftMs), winSessions.Sum(s => s.TtftMs));
        var totalDecodeWallMs = Math.Max(0L, totalLlmMs - totalTtftMs);
        var totalToolMs = winSessions.Sum(s => s.ToolMs);

        // 8 类上下文构成拆解（融合客户端 dsh-context 精确上报与网关 Token 兜底归因）
        long compSys = 0, compTools = 0, compUser = 0, compInject = 0, compSkill = 0, compToolRes = 0, compReason = 0, compAnswer = 0;
        foreach (var sess in winSessions)
        {
            var c = ParseComposition(sess.CompositionJson);
            if (c is not null)
            {
                compSys += Math.Max(0, c.System);
                compTools += Math.Max(0, c.Tools);
                compUser += Math.Max(0, c.User);
                compInject += Math.Max(0, c.Inject);
                compSkill += Math.Max(0, c.Skill);
                compToolRes += Math.Max(0, c.ToolCallResult);
                compReason += Math.Max(0, c.Reasoning);
                compAnswer += Math.Max(0, c.Answer);
            }
        }
        var reportedCompSum = compSys + compTools + compUser + compInject + compSkill + compToolRes + compReason + compAnswer;
        if (totalTokens > 0 && reportedCompSum == 0)
        {
            // 纯网关调用尚未携带会话构成快照时，基于输入/工具数/推理/输出做确定性折算
            var hasTools = okEvents.Any(e => e.ToolsCount > 0);
            compSys = (long)Math.Round(inputTokens * 0.16);
            compTools = hasTools ? (long)Math.Round(inputTokens * 0.22) : 0L;
            compInject = (long)Math.Round(inputTokens * 0.08);
            compSkill = hasTools ? (long)Math.Round(inputTokens * 0.06) : 0L;
            compToolRes = hasTools ? (long)Math.Round(inputTokens * 0.24) : 0L;
            compUser = Math.Max(0L, inputTokens - compSys - compTools - compInject - compSkill - compToolRes);
            compReason = Math.Min(outputTokens, reasoningTokens);
            compAnswer = Math.Max(0L, outputTokens - compReason);
        }
        var compTotal = Math.Max(1L, compSys + compTools + compUser + compInject + compSkill + compToolRes + compReason + compAnswer);

        // 计算同期额度池总发放积分
        var activeSubjectKeys = events.Select(e => (e.TenantId, e.Subject))
            .Concat(quotas.Select(q => (q.TenantId, q.Subject)))
            .Distinct()
            .ToList();
        decimal grantedPoolCredits = 0m;
        foreach (var key in activeSubjectKeys)
        {
            quotaMap.TryGetValue(key, out var uq);
            var tp = policies.FirstOrDefault(p => p.ScopeKey == key.TenantId.ToString("D"));
            var tid = !string.IsNullOrWhiteSpace(uq?.TierId) ? uq.TierId : (tp?.DefaultTierId ?? platformDefaultTier);
            var tier = tierById.GetValueOrDefault(tid) ?? tiers[0];
            var baseLim = uq?.CustomCreditLimit ?? tier.CreditLimit ?? 0m;
            grantedPoolCredits += Math.Max(0m, baseLim + (uq?.BonusCredits ?? 0m));
        }

        // 按日序列
        var evByDay = events.GroupBy(e => e.Day, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var dailySeries = EnumerateDays(fromDay, toDay).Select(d =>
        {
            var list = evByDay.GetValueOrDefault(d) ?? [];
            var ok = list.Where(e => e.HttpStatus < 400).ToList();
            var dTtfts = ok.Where(e => e.TtftMs > 0).Select(e => e.TtftMs).ToArray();
            return new
            {
                Day = d,
                Requests = list.Count,
                Tokens = ok.Sum(e => e.TotalTokens),
                InputTokens = ok.Sum(e => e.PromptTokens),
                OutputTokens = ok.Sum(e => e.CompletionTokens),
                CachedTokens = ok.Sum(e => e.CachedTokens),
                ReasoningTokens = ok.Sum(e => e.ReasoningTokens),
                Credits = decimal.Round(ok.Sum(e => e.Credits), 4),
                AvgTtftMs = dTtfts.Length > 0 ? (int)Math.Round(dTtfts.Average()) : 0,
                ActiveUsers = list.Select(e => (e.TenantId, e.Subject)).Distinct().Count()
            };
        }).ToArray();

        // 按模型与上游矩阵
        var modelsMatrix = events
            .GroupBy(e => (e.LogicalModel, e.UpstreamId))
            .Select(g =>
            {
                var ok = g.Where(e => e.HttpStatus < 400).ToList();
                var mIn = ok.Sum(e => e.PromptTokens);
                var mCache = ok.Sum(e => e.CachedTokens);
                var mTtfts = ok.Where(e => e.TtftMs > 0).Select(e => e.TtftMs).Order().ToArray();
                var mDecMs = ok.Sum(e => (long)e.DecodeMs);
                var mStreamOut = ok.Where(e => e.DecodeMs > 0).Sum(e => e.CompletionTokens);
                var mErr = g.Count(e => e.HttpStatus >= 400);
                return new
                {
                    Model = g.Key.LogicalModel,
                    g.Key.UpstreamId,
                    Requests = g.Count(),
                    Tokens = ok.Sum(e => e.TotalTokens),
                    InputTokens = mIn,
                    OutputTokens = ok.Sum(e => e.CompletionTokens),
                    CachedTokens = mCache,
                    CacheHitPercent = mIn > 0 ? Math.Round(mCache * 100.0 / mIn, 1) : 0.0,
                    ReasoningTokens = ok.Sum(e => e.ReasoningTokens),
                    Credits = decimal.Round(ok.Sum(e => e.Credits), 4),
                    AvgTtftMs = mTtfts.Length > 0 ? (int)Math.Round(mTtfts.Average()) : 0,
                    P95TtftMs = Percentile(mTtfts, 0.95),
                    TokensPerSec = mDecMs > 0 ? Math.Round(mStreamOut * 1000.0 / mDecMs, 1) : 0.0,
                    ErrorRatePercent = Math.Round(mErr * 100.0 / g.Count(), 1)
                };
            })
            .OrderByDescending(m => m.Tokens)
            .ToArray();

        // 按推理强度与运行模式
        var effortsMatrix = events
            .GroupBy(e => e.ReasoningEffort, StringComparer.Ordinal)
            .Select(g => new
            {
                Effort = g.Key,
                Requests = g.Count(),
                Percent = totalRequests > 0 ? Math.Round(g.Count() * 100.0 / totalRequests, 1) : 0.0,
                Tokens = g.Where(e => e.HttpStatus < 400).Sum(e => e.TotalTokens),
                Credits = decimal.Round(g.Where(e => e.HttpStatus < 400).Sum(e => e.Credits), 4)
            })
            .OrderByDescending(x => x.Requests)
            .ToArray();

        var runModesMatrix = events
            .GroupBy(e => string.IsNullOrEmpty(e.RunMode) ? "default" : e.RunMode, StringComparer.Ordinal)
            .Select(g => new
            {
                Mode = g.Key,
                Requests = g.Count(),
                Tokens = g.Where(e => e.HttpStatus < 400).Sum(e => e.TotalTokens),
                Credits = decimal.Round(g.Where(e => e.HttpStatus < 400).Sum(e => e.Credits), 4)
            })
            .OrderByDescending(x => x.Requests)
            .ToArray();

        // 按个人效率排行榜（融合本周期已用/限额水位条 + 行内趋势火花线）
        var sessByUser = winSessions.GroupBy(s => (s.TenantId, s.Subject)).ToDictionary(g => g.Key, g => g.ToList());
        var dailyUsageByUser = allDailyUsage.GroupBy(d => (d.TenantId, d.Subject)).ToDictionary(g => g.Key, g => g.ToList());
        var sparkDaysForUsers = SampleSparkDays(EnumerateDays(fromDay, toDay).ToArray(), 30);
        var usersMatrix = events
            .GroupBy(e => (e.TenantId, e.Subject))
            .Select(g =>
            {
                quotaMap.TryGetValue(g.Key, out var uq);
                var tp = policies.FirstOrDefault(p => p.ScopeKey == g.Key.TenantId.ToString("D"));
                var tid = !string.IsNullOrWhiteSpace(uq?.TierId) ? uq.TierId : (tp?.DefaultTierId ?? platformDefaultTier);
                var tier = tierById.GetValueOrDefault(tid) ?? tiers[0];
                var ok = g.Where(e => e.HttpStatus < 400).ToList();
                var uIn = ok.Sum(e => e.PromptTokens);
                var uCache = ok.Sum(e => e.CachedTokens);
                var uCacheWrite = ok.Sum(e => e.CacheWriteTokens);
                var uEffWrite = uCacheWrite > 0 ? uCacheWrite : Math.Max(0L, uIn - uCache);
                var uReadsPerWrite = uEffWrite > 0 ? Math.Round((double)uCache / uEffWrite, 2) : 0.0;
                var uTtfts = ok.Where(e => e.TtftMs > 0).Select(e => e.TtftMs).ToArray();
                var uSess = sessByUser.GetValueOrDefault(g.Key) ?? [];
                var lastEv = g.MaxBy(e => e.OccurredAt);
                var (cycleStartDay, _) = ModelUsageAndQuotas.CycleWindow(tier.Period, now, uq?.CycleResetAt);
                var userAllDaily = dailyUsageByUser.GetValueOrDefault(g.Key) ?? [];
                var usedCycleCredits = userAllDaily.Count > 0
                    ? decimal.Round(userAllDaily.Where(r => string.CompareOrdinal(r.Day, cycleStartDay) >= 0).Sum(r => r.Credits), 4)
                    : decimal.Round(ok.Where(e => string.CompareOrdinal(e.Day, cycleStartDay) >= 0).Sum(e => e.Credits), 4);
                var baseLimit = uq?.CustomCreditLimit ?? tier.CreditLimit;
                var cycleCreditLimit = baseLimit.HasValue ? (decimal?)Math.Max(0m, decimal.Round(baseLimit.Value + (uq?.BonusCredits ?? 0m), 4)) : null;
                var cycleUtilPct = cycleCreditLimit is > 0m
                    ? Math.Round((double)(usedCycleCredits * 100m / cycleCreditLimit.Value), 1)
                    : 0.0;
                var evTokensByDay = ok.GroupBy(e => e.Day, StringComparer.Ordinal)
                    .ToDictionary(dg => dg.Key, dg => dg.Sum(x => x.TotalTokens), StringComparer.Ordinal);
                var dailySparkline = sparkDaysForUsers.Select(d => evTokensByDay.GetValueOrDefault(d)).ToArray();

                return new
                {
                    g.Key.TenantId,
                    g.Key.Subject,
                    DisplayName = uq?.DisplayName,
                    Handle = uq?.Handle,
                    TierId = tier.Id,
                    TierName = tier.Name,
                    Requests = g.Count(),
                    RateLimitedRequests = g.Count(e => e.HttpStatus == 429 || e.FinishReason == "rate_limited"),
                    FailedRequests = g.Count(e => e.HttpStatus >= 400 && e.HttpStatus != 429),
                    Sessions = Math.Max(uSess.Count, g.Where(e => !string.IsNullOrEmpty(e.SessionId)).Select(e => e.SessionId!).Distinct(StringComparer.Ordinal).Count()),
                    Turns = Math.Max(uSess.Sum(s => s.Turns), ok.Count(e => e.StepNumber <= 1)),
                    ToolCalls = uSess.Sum(s => s.ToolCalls),
                    TotalTokens = ok.Sum(e => e.TotalTokens),
                    InputTokens = uIn,
                    OutputTokens = ok.Sum(e => e.CompletionTokens),
                    CachedTokens = uCache,
                    CacheHitPercent = uIn > 0 ? Math.Round(uCache * 100.0 / uIn, 1) : 0.0,
                    CacheReadsPerWrite = uReadsPerWrite,
                    ReasoningTokens = ok.Sum(e => e.ReasoningTokens),
                    TotalCredits = decimal.Round(ok.Sum(e => e.Credits), 4),
                    UsedCycleCredits = usedCycleCredits,
                    CycleCreditLimit = cycleCreditLimit,
                    CycleUtilizationPercent = cycleUtilPct,
                    DailySparkline = dailySparkline,
                    AvgTtftMs = uTtfts.Length > 0 ? (int)Math.Round(uTtfts.Average()) : 0,
                    DshVersion = lastEv is not null && !string.IsNullOrEmpty(lastEv.DshVersion) ? lastEv.DshVersion : DshRuntimeGovernance.CurrentPinnedVersion,
                    RuntimeHost = lastEv?.RuntimeHost ?? "desktop",
                    LastActiveAt = lastEv?.OccurredAt
                };
            })
            .OrderByDescending(u => u.TotalCredits)
            .ThenByDescending(u => u.TotalTokens)
            .ToArray();

        // P0: 速率限制（TPM 水位、触顶时长与 429 双源归因）
        var explicitModelTpm = modelLimits
            .Where(l => l.TokensPerMinute is > 0 && (!query.TenantId.HasValue || l.TenantId == query.TenantId.Value))
            .GroupBy(l => l.ModelGroup, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Max(x => x.TokensPerMinute!.Value), StringComparer.Ordinal);
        var modelCapMap = catalogModels.ToDictionary(m => m.Name, m => m.Capacity, StringComparer.Ordinal);

        var distinctObservedModels = events.Select(e => e.LogicalModel)
            .Concat(catalogModels.Where(m => m.Enabled).Select(m => m.Name))
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (!string.IsNullOrWhiteSpace(query.LogicalModel))
            distinctObservedModels = [query.LogicalModel.Trim()];

        (long Tpm, bool Explicit) ResolveModelTpm(string modelName)
        {
            if (explicitModelTpm.TryGetValue(modelName, out var expTpm) && expTpm > 0)
                return (expTpm, true);
            if (explicitModelTpm.TryGetValue("*", out var starTpm) && starTpm > 0)
                return (starTpm, true);
            var cap = modelCapMap.GetValueOrDefault(modelName);
            var derived = cap > 0 ? Math.Max(60_000L, (long)cap * 4L) : 200_000L;
            return (derived, false);
        }

        var configuredGlobalTpm = distinctObservedModels.Length > 0
            ? distinctObservedModels.Sum(m => ResolveModelTpm(m).Tpm)
            : 200_000L;

        var eventsByMinute = events
            .GroupBy(e => FormatMinuteBucket(e.OccurredAt), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var peakGlobalTpm = eventsByMinute.Values.Select(list => list.Where(e => e.HttpStatus < 400).Sum(e => e.TotalTokens)).DefaultIfEmpty(0L).Max();
        var latestMinuteKey = events.Count > 0 ? FormatMinuteBucket(events[^1].OccurredAt) : "";
        var recentGlobalTpm = latestMinuteKey.Length > 0 && eventsByMinute.TryGetValue(latestMinuteKey, out var latestMinList)
            ? latestMinList.Where(e => e.HttpStatus < 400).Sum(e => e.TotalTokens)
            : 0L;
        var peakUtilPct = configuredGlobalTpm > 0 ? Math.Round(peakGlobalTpm * 100.0 / configuredGlobalTpm, 1) : 0.0;
        var recentUtilPct = configuredGlobalTpm > 0 ? Math.Round(recentGlobalTpm * 100.0 / configuredGlobalTpm, 1) : 0.0;
        var minutesAtLimit = eventsByMinute.Values.Count(list =>
            list.Any(e => e.HttpStatus == 429 || e.FinishReason == "rate_limited") ||
            (configuredGlobalTpm > 0 && list.Where(e => e.HttpStatus < 400).Sum(e => e.TotalTokens) >= configuredGlobalTpm * 0.90));

        var throttledEvents = events.Where(e => e.HttpStatus == 429 || e.FinishReason == "rate_limited").ToList();
        var tpmLimitCount = throttledEvents.Count(e => string.Equals(e.ErrorCode, "rate_limit_exceeded", StringComparison.OrdinalIgnoreCase));
        var quotaExhaustedCount = throttledEvents.Count(e =>
            e.ErrorCode is "#/quota/credits" or "#/quota/tokens" or "insufficient_quota" or "quota_exceeded" ||
            (e.ErrorCode?.Contains("quota", StringComparison.OrdinalIgnoreCase) ?? false));
        var upstreamRateLimitCount = Math.Max(0, throttledEvents.Count - tpmLimitCount - quotaExhaustedCount);

        var rateLimitByModel = distinctObservedModels
            .Select(m =>
            {
                var (cfgTpm, hasExp) = ResolveModelTpm(m);
                var mEvs = events.Where(e => string.Equals(e.LogicalModel, m, StringComparison.Ordinal)).ToList();
                var mPeakTpm = mEvs
                    .GroupBy(e => FormatMinuteBucket(e.OccurredAt), StringComparer.Ordinal)
                    .Select(g => g.Where(x => x.HttpStatus < 400).Sum(x => x.TotalTokens))
                    .DefaultIfEmpty(0L)
                    .Max();
                var mThrottled = mEvs.Count(e => e.HttpStatus == 429 || e.FinishReason == "rate_limited");
                return new
                {
                    Model = m,
                    ConfiguredTpm = cfgTpm,
                    HasExplicitLimit = hasExp,
                    PeakTpm = mPeakTpm,
                    PeakPercent = cfgTpm > 0 ? Math.Round(mPeakTpm * 100.0 / cfgTpm, 1) : 0.0,
                    ThrottledRequests = mThrottled,
                    TotalRequests = mEvs.Count
                };
            })
            .Where(x => x.TotalRequests > 0 || x.HasExplicitLimit)
            .OrderByDescending(x => x.PeakPercent)
            .ThenByDescending(x => x.ThrottledRequests)
            .ToArray();

        var topThrottledEntities = throttledEvents
            .GroupBy(e => (Kind: "user", Id: e.Subject, Label: quotaMap.GetValueOrDefault((e.TenantId, e.Subject))?.DisplayName ?? e.Subject))
            .Select(g => new
            {
                g.Key.Kind,
                g.Key.Id,
                g.Key.Label,
                Count = g.Count(),
                Percent = throttledEvents.Count > 0 ? Math.Round(g.Count() * 100.0 / throttledEvents.Count, 1) : 0.0
            })
            .Concat(throttledEvents
                .GroupBy(e => e.LogicalModel, StringComparer.Ordinal)
                .Select(g => new
                {
                    Kind = "model",
                    Id = g.Key,
                    Label = g.Key,
                    Count = g.Count(),
                    Percent = throttledEvents.Count > 0 ? Math.Round(g.Count() * 100.0 / throttledEvents.Count, 1) : 0.0
                }))
            .OrderByDescending(x => x.Count)
            .Take(8)
            .ToArray();

        // P0: 多时间粒度时序（auto / 1d / 1h / 1m + 按模型/载体/状态码分组）
        var requestedGranularity = PickAllowed(query.Granularity, "auto", AllowedGranularities);
        var (effectiveGranularity, timeSeries) = BuildMultiGranularitySeries(
            events,
            now,
            fromDay,
            toDay,
            windowDays,
            requestedGranularity,
            configuredGlobalTpm);

        // P0: 提示缓存复用倍数（Reads/Write ×）与失效根因诊断
        var uncachedInputTokens = Math.Max(0L, inputTokens - cacheReadTokens - cacheWriteTokens);
        var effectiveCacheWriteTokens = cacheWriteTokens > 0 ? cacheWriteTokens : Math.Max(0L, inputTokens - cacheReadTokens);
        var cacheReadsPerWrite = effectiveCacheWriteTokens > 0
            ? Math.Round((double)cacheReadTokens / effectiveCacheWriteTokens, 2)
            : 0.0;
        var cacheByModel = events
            .GroupBy(e => (e.LogicalModel, e.UpstreamId))
            .Select(g =>
            {
                var ok = g.Where(x => x.HttpStatus < 400).ToList();
                var mIn = ok.Sum(x => x.PromptTokens);
                var mRead = ok.Sum(x => x.CachedTokens);
                var mWrite = ok.Sum(x => x.CacheWriteTokens);
                var mUncached = Math.Max(0L, mIn - mRead - mWrite);
                var mEffWrite = mWrite > 0 ? mWrite : Math.Max(0L, mIn - mRead);
                var mTot = ok.Sum(x => x.TotalTokens);
                var mCr = ok.Sum(x => x.Credits);
                var mRate = mTot > 0 ? mCr / mTot : 0m;
                return new
                {
                    Model = g.Key.LogicalModel,
                    g.Key.UpstreamId,
                    InputTokens = mIn,
                    CacheReadTokens = mRead,
                    CacheWriteTokens = mWrite,
                    UncachedTokens = mUncached,
                    HitPercent = mIn > 0 ? Math.Round(mRead * 100.0 / mIn, 1) : 0.0,
                    ReadsPerWrite = mEffWrite > 0 ? Math.Round((double)mRead / mEffWrite, 2) : 0.0,
                    SavedCredits = decimal.Round(mRead * mRate * 0.75m, 4)
                };
            })
            .OrderByDescending(x => x.InputTokens)
            .ToArray();

        var cacheDiagnostics = BuildPromptCachingDiagnostics(
            okEvents,
            winSessions,
            cacheHitPercent,
            cacheReadsPerWrite,
            compTools,
            compTotal);

        // P1: DSH 上下文压缩（Compaction）与推理/工具裁剪分析（对标 OpenAI Reasoning Removals）
        var totalActiveSessions = Math.Max(winSessions.Count, events.Where(e => !string.IsNullOrEmpty(e.SessionId)).Select(e => e.SessionId!).Distinct(StringComparer.Ordinal).Count());
        var compactedSessionsList = new List<(DshSessionSummaryRow Row, int Count, int FirstTurn, long PrunedTokens)>();
        foreach (var s in winSessions)
        {
            var steps = ParseTrajectorySteps(s.TrajectoryStepsJson);
            var compSteps = steps.Where(st => string.Equals(st.Kind, "compacted", StringComparison.OrdinalIgnoreCase)).ToArray();
            var cCount = Math.Max(s.Compactions, compSteps.Length);
            if (cCount <= 0) continue;
            var firstTurn = compSteps.Length > 0
                ? Math.Max(1, compSteps.Min(st => Math.Max(1, st.Turn)))
                : Math.Max(1, (int)Math.Round((double)Math.Max(1, s.Turns) / (cCount + 1)));
            var stepPruned = compSteps.Sum(st => Math.Max(0L, st.InputTokens ?? 0L));
            var estPruned = stepPruned > 0 ? stepPruned : Math.Max(1200L, (long)Math.Round(s.TotalTokens * 0.22 * cCount / Math.Max(1, cCount)));
            compactedSessionsList.Add((s, cCount, firstTurn, estPruned));
        }

        var totalCompactions = compactedSessionsList.Sum(x => x.Count);
        var affectedCompactionSessions = compactedSessionsList.Count;
        var affectedSessionPct = totalActiveSessions > 0 ? Math.Round(affectedCompactionSessions * 100.0 / totalActiveSessions, 1) : 0.0;
        var avgFirstCompactionTurn = affectedCompactionSessions > 0
            ? Math.Round(compactedSessionsList.Average(x => x.FirstTurn), 1)
            : 0.0;
        var prunedReasoningTokens = okEvents.Where(e => e.TurnNumber > 1 || e.StepNumber > 1).Sum(e => e.ReasoningTokens);
        var estimatedPrunedTokens = compactedSessionsList.Sum(x => x.PrunedTokens) + prunedReasoningTokens;

        var windowWatermarkCount = totalCompactions;
        var reasoningStripRequests = okEvents.Count(e => e.ReasoningTokens > 0 && (e.TurnNumber > 1 || e.StepNumber > 1));
        var toolFoldSessions = winSessions.Count(s => s.ToolCalls >= 5);
        var totalRemovalSignals = Math.Max(1, windowWatermarkCount + reasoningStripRequests + toolFoldSessions);

        var compactionAnalytics = new
        {
            TotalCompactions = totalCompactions,
            AffectedSessions = affectedCompactionSessions,
            TotalSessions = totalActiveSessions,
            AffectedSessionPercent = affectedSessionPct,
            AvgFirstCompactionTurn = avgFirstCompactionTurn,
            EstimatedPrunedTokens = estimatedPrunedTokens,
            PrunedReasoningTokens = prunedReasoningTokens,
            Reasons = new[]
            {
                new
                {
                    Reason = "window_watermark",
                    Label = "上下文窗口高水位自动压缩（DSH Compaction）",
                    Count = windowWatermarkCount,
                    Percent = (windowWatermarkCount + reasoningStripRequests + toolFoldSessions) > 0 ? Math.Round(windowWatermarkCount * 100.0 / totalRemovalSignals, 1) : 0.0
                },
                new
                {
                    Reason = "reasoning_turn_strip",
                    Label = "跨轮次历史深度思考块移除（保护输出上下文预算）",
                    Count = reasoningStripRequests,
                    Percent = (windowWatermarkCount + reasoningStripRequests + toolFoldSessions) > 0 ? Math.Round(reasoningStripRequests * 100.0 / totalRemovalSignals, 1) : 0.0
                },
                new
                {
                    Reason = "tool_output_fold",
                    Label = "多步长链路大体积工具输出折叠裁剪",
                    Count = toolFoldSessions,
                    Percent = (windowWatermarkCount + reasoningStripRequests + toolFoldSessions) > 0 ? Math.Round(toolFoldSessions * 100.0 / totalRemovalSignals, 1) : 0.0
                }
            },
            Sessions = compactedSessionsList
                .OrderByDescending(x => x.Count)
                .ThenByDescending(x => x.Row.TotalTokens)
                .Take(12)
                .Select(x =>
                {
                    quotaMap.TryGetValue((x.Row.TenantId, x.Row.Subject), out var uq);
                    return new
                    {
                        x.Row.SessionId,
                        x.Row.TenantId,
                        x.Row.Subject,
                        DisplayName = uq?.DisplayName,
                        x.Row.Title,
                        x.Row.RuntimeHost,
                        x.Row.Turns,
                        Compactions = x.Count,
                        FirstCompactionTurn = x.FirstTurn,
                        EstimatedPrunedTokens = x.PrunedTokens,
                        x.Row.TotalTokens,
                        TotalCredits = decimal.Round(x.Row.TotalCredits, 4),
                        x.Row.LastActiveAt
                    };
                })
                .ToArray()
        };

        // P1: API 错误拆解（按 HTTP 状态码、Top 错误源、最近错误流）与多上游服务健康度
        var errorEvents = events.Where(e => e.HttpStatus >= 400).ToList();
        var errorsByStatus = errorEvents
            .GroupBy(e => e.HttpStatus)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key)
            .Select(g => new
            {
                HttpStatus = g.Key,
                Category = ClassifyHttpStatusCategory(g.Key),
                Count = g.Count(),
                Percent = errorEvents.Count > 0 ? Math.Round(g.Count() * 100.0 / errorEvents.Count, 1) : 0.0
            })
            .ToArray();

        var topErrorContributors = errorEvents
            .GroupBy(e => (e.LogicalModel, e.UpstreamId))
            .Select(g => new
            {
                Kind = "model",
                Id = g.Key.LogicalModel,
                Label = string.IsNullOrEmpty(g.Key.UpstreamId) ? g.Key.LogicalModel : $"{g.Key.LogicalModel}（{g.Key.UpstreamId}）",
                Count = g.Count(),
                Percent = errorEvents.Count > 0 ? Math.Round(g.Count() * 100.0 / errorEvents.Count, 1) : 0.0,
                PrimaryStatus = g.GroupBy(x => x.HttpStatus).OrderByDescending(sg => sg.Count()).First().Key
            })
            .Concat(errorEvents
                .GroupBy(e => (e.TenantId, e.Subject))
                .Select(g => new
                {
                    Kind = "user",
                    Id = g.Key.Subject,
                    Label = quotaMap.GetValueOrDefault(g.Key)?.DisplayName ?? g.Key.Subject,
                    Count = g.Count(),
                    Percent = errorEvents.Count > 0 ? Math.Round(g.Count() * 100.0 / errorEvents.Count, 1) : 0.0,
                    PrimaryStatus = g.GroupBy(x => x.HttpStatus).OrderByDescending(sg => sg.Count()).First().Key
                }))
            .OrderByDescending(x => x.Count)
            .Take(8)
            .ToArray();

        var recentErrors = errorEvents
            .OrderByDescending(e => e.OccurredAt)
            .Take(12)
            .Select(e => new
            {
                e.Id,
                e.RequestId,
                e.OccurredAt,
                e.HttpStatus,
                Category = ClassifyHttpStatusCategory(e.HttpStatus),
                e.ErrorCode,
                e.FinishReason,
                e.LogicalModel,
                e.UpstreamId,
                e.Subject,
                DisplayName = quotaMap.GetValueOrDefault((e.TenantId, e.Subject))?.DisplayName,
                e.SessionId
            })
            .ToArray();

        var server5xxCount = events.Count(e => e.HttpStatus >= 500);
        var client4xxCount = events.Count(e => e.HttpStatus is >= 400 and < 500 && e.HttpStatus != 429);
        var availabilityPercent = totalRequests > 0
            ? Math.Round((totalRequests - server5xxCount) * 100.0 / totalRequests, 2)
            : 100.0;

        var upstreamMap = catalogUpstreams.ToDictionary(u => u.Id, StringComparer.Ordinal);
        var observedUpstreamIds = events.Select(e => e.UpstreamId)
            .Concat(catalogUpstreams.Select(u => u.Id))
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (!string.IsNullOrWhiteSpace(query.UpstreamId))
            observedUpstreamIds = [query.UpstreamId.Trim()];

        var upstreamHealthRows = observedUpstreamIds
            .Select(uid =>
            {
                upstreamMap.TryGetValue(uid, out var meta);
                var uEvs = events.Where(e => string.Equals(e.UpstreamId, uid, StringComparison.Ordinal)).ToList();
                var uOk = uEvs.Where(e => e.HttpStatus < 400).ToList();
                var u5xx = uEvs.Count(e => e.HttpStatus >= 500);
                var u429 = uEvs.Count(e => e.HttpStatus == 429 || e.FinishReason == "rate_limited");
                var uTtfts = uOk.Where(e => e.TtftMs > 0).Select(e => e.TtftMs).Order().ToArray();
                var uDecMs = uOk.Sum(e => (long)e.DecodeMs);
                var uOut = uOk.Where(e => e.DecodeMs > 0).Sum(e => e.CompletionTokens);
                var uIn = uOk.Sum(e => e.PromptTokens);
                var uCache = uOk.Sum(e => e.CachedTokens);
                return new
                {
                    UpstreamId = uid,
                    Label = meta is not null && !string.IsNullOrWhiteSpace(meta.Label) ? meta.Label : uid,
                    Provider = meta?.Provider ?? "openai-compatible",
                    ProbeHealth = meta?.Health ?? "healthy",
                    Requests = uEvs.Count,
                    AvailabilityPercent = uEvs.Count > 0 ? Math.Round((uEvs.Count - u5xx) * 100.0 / uEvs.Count, 2) : 100.0,
                    Error5xxCount = u5xx,
                    RateLimitedCount = u429,
                    AvgTtftMs = uTtfts.Length > 0 ? (int)Math.Round(uTtfts.Average()) : 0,
                    P95TtftMs = Percentile(uTtfts, 0.95),
                    TokensPerSec = uDecMs > 0 ? Math.Round(uOut * 1000.0 / uDecMs, 1) : 0.0,
                    CacheHitPercent = uIn > 0 ? Math.Round(uCache * 100.0 / uIn, 1) : 0.0
                };
            })
            .Where(x => x.Requests > 0 || upstreamMap.ContainsKey(x.UpstreamId))
            .OrderByDescending(x => x.Requests)
            .ToArray();

        // P2: 智能体循环 vs 直连 API & Jx-Sandbox 托管容器时长拆解
        var agentRequests = events.Count(e => !string.IsNullOrEmpty(e.SessionId) || e.ToolsCount > 0);
        var directApiRequests = Math.Max(0, totalRequests - agentRequests);
        var sandboxRequests = events.Count(e => e.RuntimeHost == "jx-sandbox");
        var desktopRequests = Math.Max(0, totalRequests - sandboxRequests);
        var subagentRequests = events.Count(e => !string.IsNullOrEmpty(e.ParentSessionId) || !string.Equals(e.AgentRole, "main", StringComparison.OrdinalIgnoreCase));
        var sbxActSec = winMemberActs.Where(a => a.RuntimeHost == "jx-sandbox").Sum(a => (long)a.ActiveSeconds);
        var sbxSessSec = winSessions.Where(s => s.RuntimeHost == "jx-sandbox").Sum(s => (s.LlmMs + s.ToolMs) / 1000L);
        var sbxEvSec = events.Where(e => e.RuntimeHost == "jx-sandbox").Sum(e => e.DurationMs / 1000L);
        var sandboxContainerMinutes = Math.Round(Math.Max(sbxActSec, Math.Max(sbxSessSec, sbxEvSec)) / 60.0, 1);

        var filterOptions = new
        {
            Models = facetModels.Concat(catalogModels.Select(m => m.Name)).Where(m => !string.IsNullOrWhiteSpace(m)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            Upstreams = facetUpstreams.Concat(catalogUpstreams.Select(u => u.Id)).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            DshVersions = facetVersions.Where(v => !string.IsNullOrWhiteSpace(v)).Append(DshRuntimeGovernance.CurrentPinnedVersion).Distinct(StringComparer.Ordinal).OrderDescending(StringComparer.Ordinal).ToArray(),
            RuntimeHosts = DefaultRuntimeHosts,
            HttpStatuses = facetStatuses.Concat([200, 400, 401, 429, 500, 502]).Distinct().Order().ToArray()
        };

        return new
        {
            AsOf = now,
            FromDay = fromDay,
            ToDay = toDay,
            WindowDays = windowDays,
            EffectiveGranularity = effectiveGranularity,
            FilterOptions = filterOptions,
            Summary = new
            {
                TotalTokens = totalTokens,
                InputTokens = inputTokens,
                OutputTokens = outputTokens,
                ReasoningTokens = reasoningTokens,
                CacheReadTokens = cacheReadTokens,
                CacheWriteTokens = cacheWriteTokens,
                UncachedInputTokens = uncachedInputTokens,
                CacheHitPercent = cacheHitPercent,
                CacheReadsPerWrite = cacheReadsPerWrite,
                EstimatedSavedCredits = estimatedSavedCredits,
                TotalCredits = totalCredits,
                GrantedPoolCredits = decimal.Round(grantedPoolCredits, 4),
                TotalRequests = totalRequests,
                SucceededRequests = succeededRequests,
                RateLimitedRequests = rateLimitedRequests,
                FailedRequests = failedRequests,
                CancelledRequests = cancelledRequests,
                SuccessRatePercent = successRate,
                AvailabilityPercent = availabilityPercent,
                PeakTpmUtilizationPercent = peakUtilPct,
                MinutesAtRateLimit = minutesAtLimit,
                AvgTtftMs = avgTtft,
                P50TtftMs = p50Ttft,
                P95TtftMs = p95Ttft,
                AvgDecodeTokensPerSec = avgTokPerSec,
                TotalLlmMs = totalLlmMs,
                TotalToolMs = totalToolMs,
                ActiveSessions = totalActiveSessions,
                CompactedSessions = affectedCompactionSessions,
                SandboxContainerMinutes = sandboxContainerMinutes,
                ActiveUsers = events.Select(e => (e.TenantId, e.Subject)).Distinct().Count()
            },
            ContextComposition = new
            {
                System = compSys,
                Tools = compTools,
                User = compUser,
                Inject = compInject,
                Skill = compSkill,
                ToolCallResult = compToolRes,
                Reasoning = compReason,
                Answer = compAnswer,
                Total = reportedCompSum > 0 ? reportedCompSum : totalTokens,
                Categories = new[]
                {
                    MakeCompCategory("system", "系统提示词", compSys, compTotal),
                    MakeCompCategory("tools", "工具定义 Schema", compTools, compTotal),
                    MakeCompCategory("user", "用户消息", compUser, compTotal),
                    MakeCompCategory("inject", "注入上下文", compInject, compTotal),
                    MakeCompCategory("skill", "技能注入", compSkill, compTotal),
                    MakeCompCategory("toolCallResult", "工具调用与结果", compToolRes, compTotal),
                    MakeCompCategory("reasoning", "深度思考", compReason, compTotal),
                    MakeCompCategory("answer", "助手回答", compAnswer, compTotal)
                }
            },
            TimingBreakdown = new
            {
                TtftMs = totalTtftMs,
                DecodeMs = totalDecodeWallMs,
                ToolMs = totalToolMs,
                TotalMs = totalTtftMs + totalDecodeWallMs + totalToolMs
            },
            PromptCaching = new
            {
                CacheHitPercent = cacheHitPercent,
                ReadsPerWrite = cacheReadsPerWrite,
                InputTokens = inputTokens,
                CacheReadTokens = cacheReadTokens,
                CacheWriteTokens = cacheWriteTokens,
                UncachedInputTokens = uncachedInputTokens,
                EstimatedSavedCredits = estimatedSavedCredits,
                ByModel = cacheByModel,
                Diagnostics = cacheDiagnostics
            },
            RateLimits = new
            {
                ConfiguredTpm = configuredGlobalTpm,
                RecentTpm = recentGlobalTpm,
                RecentUtilizationPercent = recentUtilPct,
                PeakTpm = peakGlobalTpm,
                PeakUtilizationPercent = peakUtilPct,
                MinutesAtLimit = minutesAtLimit,
                TotalThrottledRequests = throttledEvents.Count,
                Reasons = new[]
                {
                    new
                    {
                        Reason = "tpm_rate_limit",
                        Label = "模型/网关 TPM 速率限流",
                        Count = tpmLimitCount,
                        Percent = throttledEvents.Count > 0 ? Math.Round(tpmLimitCount * 100.0 / throttledEvents.Count, 1) : 0.0
                    },
                    new
                    {
                        Reason = "member_quota_exhausted",
                        Label = "员工周期积分/Token 额度耗尽",
                        Count = quotaExhaustedCount,
                        Percent = throttledEvents.Count > 0 ? Math.Round(quotaExhaustedCount * 100.0 / throttledEvents.Count, 1) : 0.0
                    },
                    new
                    {
                        Reason = "upstream_rate_limit",
                        Label = "上游供应商 429 限流",
                        Count = upstreamRateLimitCount,
                        Percent = throttledEvents.Count > 0 ? Math.Round(upstreamRateLimitCount * 100.0 / throttledEvents.Count, 1) : 0.0
                    }
                },
                ByModel = rateLimitByModel,
                TopThrottledEntities = topThrottledEntities
            },
            CompactionAnalytics = compactionAnalytics,
            ApiErrors = new
            {
                TotalErrors = errorEvents.Count,
                ErrorRatePercent = totalRequests > 0 ? Math.Round(errorEvents.Count * 100.0 / totalRequests, 1) : 0.0,
                ByStatusCode = errorsByStatus,
                TopContributors = topErrorContributors,
                RecentErrors = recentErrors
            },
            ServiceHealth = new
            {
                AvailabilityPercent = availabilityPercent,
                Server5xxCount = server5xxCount,
                Client4xxCount = client4xxCount,
                RateLimited429Count = throttledEvents.Count,
                AvgRequestsPerMinute = Math.Round(totalRequests / Math.Max(1.0, windowDays * 1440.0), 4),
                Upstreams = upstreamHealthRows
            },
            AgentAndSandboxSplit = new
            {
                AgentRequests = agentRequests,
                DirectApiRequests = directApiRequests,
                SubagentRequests = subagentRequests,
                ToolBearingRequests = events.Count(e => e.ToolsCount > 0),
                SandboxRequests = sandboxRequests,
                DesktopRequests = desktopRequests,
                SandboxContainerMinutes = sandboxContainerMinutes
            },
            TimeSeries = timeSeries,
            DailySeries = dailySeries,
            Models = modelsMatrix,
            Efforts = effortsMatrix,
            RunModes = runModesMatrix,
            Users = usersMatrix
        };
    }

    internal static async Task<object> ReadCreditsLedgerAsync(
        IDataService data,
        Guid? tenantFilter,
        string subject,
        int days,
        string? kindFilter,
        string? search,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(subject)) throw CatalogRules.Invalid("subject");
        var normalizedSubject = subject.Trim();
        var windowDays = Math.Clamp(days <= 0 ? 90 : days, 1, 366);
        var now = DateTimeOffset.UtcNow;
        var today = ModelUsageAndQuotas.BusinessDay(now);
        var cutoffDay = ModelUsageAndQuotas.BusinessDay(now.AddDays(-(windowDays - 1)));

        await using var dbSession = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = dbSession.Context;
        var tiers = await ModelUsageAndQuotas.EnsureTiersAsync(db, ct).ConfigureAwait(false);
        var tierById = tiers.ToDictionary(x => x.Id, StringComparer.Ordinal);
        var policies = await db.QuotaPolicies.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        var platformDefaultTier = policies.FirstOrDefault(p => p.ScopeKey == "platform")?.DefaultTierId
            ?? tiers.FirstOrDefault(t => t.IsDefault)?.Id
            ?? "standard";

        var quotaQuery = db.UserQuotas.AsNoTracking().Where(x => x.Subject == normalizedSubject);
        var ledgerQuery = db.CreditLedgerEntries.AsNoTracking().Where(x => x.Subject == normalizedSubject);
        var sessionQuery = db.DshSessionSummaries.AsNoTracking().Where(x => x.Subject == normalizedSubject);
        var usageDailyQuery = db.UsageDaily.AsNoTracking().Where(x => x.Subject == normalizedSubject);

        if (tenantFilter.HasValue)
        {
            var tid = tenantFilter.Value;
            quotaQuery = quotaQuery.Where(x => x.TenantId == tid);
            ledgerQuery = ledgerQuery.Where(x => x.TenantId == tid);
            sessionQuery = sessionQuery.Where(x => x.TenantId == tid);
            usageDailyQuery = usageDailyQuery.Where(x => x.TenantId == tid);
        }

        var uq = await quotaQuery.OrderByDescending(x => x.UpdatedAt).FirstOrDefaultAsync(ct).ConfigureAwait(false);
#pragma warning disable CA1309
        var rawLedger = await ledgerQuery
            .Where(x => string.Compare(x.Day, cutoffDay) >= 0)
            .OrderByDescending(x => x.OccurredAt)
            .ToListAsync(ct).ConfigureAwait(false);
#pragma warning restore CA1309
        var sessions = await sessionQuery.ToListAsync(ct).ConfigureAwait(false);
        var sessionMap = sessions.GroupBy(s => s.SessionId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.LastActiveAt).First(), StringComparer.Ordinal);
        var allDaily = await usageDailyQuery.ToListAsync(ct).ConfigureAwait(false);

        var scopeTenantKey = tenantFilter?.ToString("D") ?? uq?.TenantId.ToString("D") ?? "platform";
        var tp = policies.FirstOrDefault(p => p.ScopeKey == scopeTenantKey);
        var effectiveTierId = !string.IsNullOrWhiteSpace(uq?.TierId) ? uq.TierId : (tp?.DefaultTierId ?? platformDefaultTier);
        var tier = tierById.GetValueOrDefault(effectiveTierId) ?? tiers[0];

        var (cycleStartDay, _) = ModelUsageAndQuotas.CycleWindow(tier.Period, now, uq?.CycleResetAt);
        var usedCycleCredits = decimal.Round(allDaily.Where(r => string.CompareOrdinal(r.Day, cycleStartDay) >= 0).Sum(r => r.Credits), 4);
        var baseCreditLimit = uq?.CustomCreditLimit ?? tier.CreditLimit;
        var bonusCredits = uq?.BonusCredits ?? 0m;
        var effectiveCreditLimit = baseCreditLimit.HasValue ? Math.Max(0m, baseCreditLimit.Value + bonusCredits) : (decimal?)null;
        var remainingCycleCredits = effectiveCreditLimit.HasValue ? Math.Max(0m, decimal.Round(effectiveCreditLimit.Value - usedCycleCredits, 4)) : (decimal?)null;

        // 兼容历史：若在引入积分流水表之前已有 model_usage_events，但对应日尚无 call_consume 流水，则从 model_usage_events 动态补齐展示
        var ledgerDays = rawLedger.Where(l => l.EntryKind == "call_consume").Select(l => l.Day).ToHashSet(StringComparer.Ordinal);
        if (allDaily.Any(d => string.CompareOrdinal(d.Day, cutoffDay) >= 0 && !ledgerDays.Contains(d.Day)))
        {
#pragma warning disable CA1309
            var evQuery = db.UsageEvents.AsNoTracking()
                .Where(e => e.Subject == normalizedSubject && e.HttpStatus < 400 && string.Compare(e.Day, cutoffDay) >= 0);
#pragma warning restore CA1309
            if (tenantFilter.HasValue) evQuery = evQuery.Where(e => e.TenantId == tenantFilter.Value);
            var historicalEvents = await evQuery.ToListAsync(ct).ConfigureAwait(false);
            foreach (var ev in historicalEvents.Where(e => !ledgerDays.Contains(e.Day)))
            {
                rawLedger.Add(new CreditLedgerEntryRow
                {
                    Id = ev.Id,
                    TenantId = ev.TenantId,
                    Subject = ev.Subject,
                    Day = ev.Day,
                    EntryKind = "call_consume",
                    SessionId = ev.SessionId,
                    CallEventId = ev.Id,
                    Title = !string.IsNullOrWhiteSpace(ev.SessionId) && sessionMap.TryGetValue(ev.SessionId, out var sm) && !string.IsNullOrWhiteSpace(sm.Title)
                        ? sm.Title
                        : ev.LogicalModel + " 模型调用",
                    LogicalModel = ev.LogicalModel,
                    DeltaCredits = -ev.Credits,
                    DeltaTokens = -ev.TotalTokens,
                    CachedTokens = ev.CachedTokens,
                    OccurredAt = ev.OccurredAt
                });
            }
        }

        // 若本周期尚未落库显式 tier_grant，且当前档位有周期积分额度，则合成一条本周期期初配额发放记录（对齐参考图 2 的正向配额展示）
        var hasCycleTierGrant = rawLedger.Any(l => l.EntryKind == "tier_grant" && string.CompareOrdinal(l.Day, cycleStartDay) >= 0);
        if (!hasCycleTierGrant && baseCreditLimit is > 0m && string.CompareOrdinal(cycleStartDay, cutoffDay) >= 0)
        {
            rawLedger.Add(new CreditLedgerEntryRow
            {
                Id = Guid.Empty,
                TenantId = tenantFilter ?? uq?.TenantId ?? Guid.Empty,
                Subject = normalizedSubject,
                Day = cycleStartDay,
                EntryKind = "tier_grant",
                Title = tier.Name,
                Subtitle = "本周期档位配额发放",
                DeltaCredits = baseCreditLimit.Value,
                DeltaTokens = uq?.CustomTokenLimit ?? tier.TokenLimit ?? 0L,
                OccurredAt = DateTimeOffset.ParseExact(cycleStartDay + "T00:00:00+08:00", "yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture)
            });
        }

        // 在同一自然日内将 call_consume 按 SessionId（或无会话时按模型）折叠聚合为一条会话级扣减项
        var qLower = search?.Trim().ToLowerInvariant() ?? "";
        var normalizedKind = string.IsNullOrWhiteSpace(kindFilter) ? "all" : kindFilter.Trim().ToLowerInvariant();

        var groupedDays = new List<object>();
        decimal cumulativeGranted = 0m;
        decimal cumulativeConsumed = 0m;

        foreach (var dayGroup in rawLedger.GroupBy(x => x.Day, StringComparer.Ordinal).OrderByDescending(g => g.Key, StringComparer.Ordinal))
        {
            var itemsForDay = new List<LedgerProjectedItem>();

            // 1) 非消耗事件（档位发放、加油包、周期重置）逐条保留
            foreach (var grant in dayGroup.Where(x => x.EntryKind != "call_consume").OrderByDescending(x => x.OccurredAt))
            {
                if (grant.DeltaCredits > 0m) cumulativeGranted += grant.DeltaCredits;
                else if (grant.DeltaCredits < 0m) cumulativeConsumed += Math.Abs(grant.DeltaCredits);

                itemsForDay.Add(new LedgerProjectedItem(
                    Id: grant.Id == Guid.Empty ? $"grant:{dayGroup.Key}:{tier.Id}" : grant.Id.ToString("D"),
                    EntryKind: grant.EntryKind,
                    SessionId: null,
                    Title: grant.Title,
                    Subtitle: grant.Subtitle,
                    DeltaCredits: decimal.Round(grant.DeltaCredits, 2),
                    DeltaTokens: grant.DeltaTokens,
                    Requests: 0,
                    Turns: 0,
                    ToolCalls: 0,
                    PrimaryModel: null,
                    CacheHitPercent: 0,
                    OccurredAt: grant.OccurredAt));
            }

            // 2) 会话消耗按 SessionId（或无 SessionId 时按 LogicalModel）聚合成单条任务扣费
            var consumes = dayGroup.Where(x => x.EntryKind == "call_consume").ToList();
            foreach (var cg in consumes.GroupBy(c => !string.IsNullOrWhiteSpace(c.SessionId) ? "s:" + c.SessionId : "m:" + (c.LogicalModel ?? "default"), StringComparer.Ordinal))
            {
                var first = cg.MaxBy(x => x.OccurredAt)!;
                var sid = first.SessionId;
                sessionMap.TryGetValue(sid ?? "", out var sessSummary);
                var title = sessSummary is not null && !string.IsNullOrWhiteSpace(sessSummary.Title)
                    ? sessSummary.Title
                    : first.Title;
                var sumDeltaCredits = cg.Sum(x => x.DeltaCredits);
                var sumDeltaTokens = cg.Sum(x => x.DeltaTokens);
                var absTokens = Math.Abs(sumDeltaTokens);
                var sumCached = cg.Sum(x => x.CachedTokens);
                cumulativeConsumed += Math.Abs(sumDeltaCredits);

                var primaryModel = cg.Where(x => !string.IsNullOrWhiteSpace(x.LogicalModel))
                    .GroupBy(x => x.LogicalModel!, StringComparer.Ordinal)
                    .OrderByDescending(g => g.Count())
                    .Select(g => g.Key)
                    .FirstOrDefault();

                itemsForDay.Add(new LedgerProjectedItem(
                    Id: !string.IsNullOrWhiteSpace(sid) ? $"consume:{dayGroup.Key}:{sid}" : $"consume:{dayGroup.Key}:{primaryModel ?? "model"}",
                    EntryKind: "session_consume",
                    SessionId: sid,
                    Title: title,
                    Subtitle: primaryModel,
                    DeltaCredits: decimal.Round(sumDeltaCredits, 2),
                    DeltaTokens: sumDeltaTokens,
                    Requests: cg.Count(),
                    Turns: sessSummary?.Turns > 0 ? sessSummary.Turns : cg.Count(),
                    ToolCalls: sessSummary?.ToolCalls ?? 0,
                    PrimaryModel: primaryModel,
                    CacheHitPercent: absTokens > 0 ? Math.Round(Math.Min(absTokens, sumCached) * 100.0 / absTokens, 1) : 0.0,
                    OccurredAt: first.OccurredAt));
            }

            var filteredItems = itemsForDay
                .Where(item =>
                {
                    if (normalizedKind == "consume" && item.DeltaCredits > 0m) return false;
                    if (normalizedKind == "grant" && item.DeltaCredits <= 0m && item.EntryKind == "session_consume") return false;
                    if (qLower.Length > 0)
                    {
                        var match = item.Title.Contains(qLower, StringComparison.OrdinalIgnoreCase) ||
                            (item.Subtitle?.Contains(qLower, StringComparison.OrdinalIgnoreCase) ?? false) ||
                            (item.SessionId?.Contains(qLower, StringComparison.OrdinalIgnoreCase) ?? false);
                        if (!match) return false;
                    }
                    return true;
                })
                .OrderByDescending(i => i.OccurredAt)
                .ToArray();

            if (filteredItems.Length > 0)
            {
                groupedDays.Add(new
                {
                    Day = dayGroup.Key,
                    NetDeltaCredits = decimal.Round(filteredItems.Sum(i => i.DeltaCredits), 2),
                    Items = filteredItems
                });
            }
        }

        return new
        {
            Today = today,
            WindowDays = windowDays,
            Balance = new
            {
                Subject = normalizedSubject,
                DisplayName = uq?.DisplayName,
                Handle = uq?.Handle,
                TierId = tier.Id,
                TierName = tier.Name,
                tier.Period,
                CycleStartDay = cycleStartDay,
                CreditLimit = effectiveCreditLimit,
                BaseCreditLimit = baseCreditLimit,
                BonusCredits = decimal.Round(bonusCredits, 2),
                UsedCycleCredits = decimal.Round(usedCycleCredits, 2),
                RemainingCycleCredits = remainingCycleCredits.HasValue ? decimal.Round(remainingCycleCredits.Value, 2) : (decimal?)null,
                CumulativeGrantedCredits = decimal.Round(cumulativeGranted, 2),
                CumulativeConsumedCredits = decimal.Round(cumulativeConsumed, 2)
            },
            Days = groupedDays
        };
    }

    internal static async Task<object> ReadCallLogsAsync(
        IDataService data,
        CallLogQuery query,
        CancellationToken ct)
    {
        var limit = Math.Clamp(query.Limit <= 0 ? 50 : query.Limit, 1, 200);
        var offset = Math.Max(0, query.Offset);
        var now = DateTimeOffset.UtcNow;
        var (fromDay, toDay, _) = ResolveDateWindow(now, query.Days, query.FromDay, query.ToDay);

        await using var dbSession = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = dbSession.Context;

#pragma warning disable CA1309
        var q = db.UsageEvents.AsNoTracking().Where(x => string.Compare(x.Day, fromDay) >= 0 && string.Compare(x.Day, toDay) <= 0);
#pragma warning restore CA1309
        if (query.TenantId.HasValue) q = q.Where(x => x.TenantId == query.TenantId.Value);
        if (!string.IsNullOrWhiteSpace(query.Subject)) q = q.Where(x => x.Subject == query.Subject.Trim());
        if (!string.IsNullOrWhiteSpace(query.SessionId)) q = q.Where(x => x.SessionId == query.SessionId.Trim());
        if (!string.IsNullOrWhiteSpace(query.LogicalModel)) q = q.Where(x => x.LogicalModel == query.LogicalModel.Trim());
        if (!string.IsNullOrWhiteSpace(query.UpstreamId)) q = q.Where(x => x.UpstreamId == query.UpstreamId.Trim());
        if (!string.IsNullOrWhiteSpace(query.ReasoningEffort)) q = q.Where(x => x.ReasoningEffort == query.ReasoningEffort.Trim());
        if (!string.IsNullOrWhiteSpace(query.AgentRole)) q = q.Where(x => x.AgentRole == query.AgentRole.Trim());
        if (!string.IsNullOrWhiteSpace(query.RuntimeHost)) q = q.Where(x => x.RuntimeHost == query.RuntimeHost.Trim());
        if (query.MinTtftMs is > 0) q = q.Where(x => x.TtftMs >= query.MinTtftMs.Value);
        if (query.HttpStatus is > 0) q = q.Where(x => x.HttpStatus == query.HttpStatus.Value);

        if (!string.IsNullOrWhiteSpace(query.Status))
        {
            q = query.Status.Trim().ToLowerInvariant() switch
            {
                "ok" => q.Where(x => x.HttpStatus < 400 && x.FinishReason != "cancelled"),
                "rate_limited" => q.Where(x => x.HttpStatus == 429 || x.FinishReason == "rate_limited"),
                "cancelled" => q.Where(x => x.FinishReason == "cancelled"),
                "error" => q.Where(x => x.HttpStatus >= 400 && x.HttpStatus != 429),
                _ => q
            };
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var kw = query.Search.Trim();
            q = q.Where(x =>
                x.Subject.Contains(kw) ||
                x.RequestId.Contains(kw) ||
                x.LogicalModel.Contains(kw) ||
                (x.SessionId != null && x.SessionId.Contains(kw)));
        }

        var total = await q.CountAsync(ct).ConfigureAwait(false);
        var pageRows = await q
            .OrderByDescending(x => x.OccurredAt)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(ct).ConfigureAwait(false);

        var sessionIds = pageRows.Where(r => !string.IsNullOrEmpty(r.SessionId)).Select(r => r.SessionId!).Distinct(StringComparer.Ordinal).ToArray();
        var subjects = pageRows.Select(r => r.Subject).Distinct(StringComparer.Ordinal).ToArray();

        var sessionTitles = sessionIds.Length > 0
            ? (await db.DshSessionSummaries.AsNoTracking()
                .Where(s => sessionIds.Contains(s.SessionId))
                .Select(s => new { s.TenantId, s.SessionId, s.Title })
                .ToListAsync(ct).ConfigureAwait(false))
                .ToDictionary(x => (x.TenantId, x.SessionId), x => x.Title)
            : [];

        var userNames = subjects.Length > 0
            ? (await db.UserQuotas.AsNoTracking()
                .Where(u => subjects.Contains(u.Subject))
                .Select(u => new { u.TenantId, u.Subject, u.DisplayName, u.Handle })
                .ToListAsync(ct).ConfigureAwait(false))
                .ToDictionary(x => (x.TenantId, x.Subject))
            : [];

        var items = pageRows.Select(r =>
        {
            var sessionTitle = !string.IsNullOrEmpty(r.SessionId) && sessionTitles.TryGetValue((r.TenantId, r.SessionId), out var st)
                ? st
                : null;
            userNames.TryGetValue((r.TenantId, r.Subject), out var un);
            var cachePct = r.PromptTokens > 0 ? Math.Round(r.CachedTokens * 100.0 / r.PromptTokens, 1) : 0.0;
            var tokPerSec = r.DecodeMs > 0 ? Math.Round(r.CompletionTokens * 1000.0 / r.DecodeMs, 1) : 0.0;
            return new
            {
                r.Id,
                r.RequestId,
                r.OccurredAt,
                r.Day,
                r.TenantId,
                r.Subject,
                DisplayName = un?.DisplayName,
                Handle = un?.Handle,
                r.SessionId,
                SessionTitle = sessionTitle,
                r.ParentSessionId,
                r.TurnNumber,
                r.StepNumber,
                r.AgentRole,
                r.RunMode,
                r.RuntimeHost,
                r.DshVersion,
                r.LogicalModel,
                r.UpstreamId,
                r.ServedModel,
                r.Streaming,
                r.ReasoningEffort,
                r.FastMode,
                r.ToolsCount,
                r.PromptTokens,
                CacheReadTokens = r.CachedTokens,
                r.CacheWriteTokens,
                r.ReasoningTokens,
                r.CompletionTokens,
                r.TotalTokens,
                CacheHitPercent = cachePct,
                Credits = decimal.Round(r.Credits, 6),
                r.TtftMs,
                r.DecodeMs,
                r.DurationMs,
                TokensPerSec = tokPerSec,
                r.RetryCount,
                r.HttpStatus,
                r.FinishReason,
                r.ErrorCode
            };
        }).ToArray();

        return new
        {
            Total = total,
            Offset = offset,
            Limit = limit,
            Items = items
        };
    }

    internal static async Task<object> ReadSessionTrajectoryAsync(
        IDataService data,
        Guid? tenantFilter,
        string? callerSubject,
        string sessionId,
        CancellationToken ct)
    {
        var sid = SafeClean(sessionId, 120);
        if (sid.Length == 0) throw CatalogRules.Invalid("sessionId");

        await using var dbSession = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = dbSession.Context;

        var sessQuery = db.DshSessionSummaries.AsNoTracking().Where(s => s.SessionId == sid);
        var evQuery = db.UsageEvents.AsNoTracking().Where(e => e.SessionId == sid);
        var toolQuery = db.DshToolInvocations.AsNoTracking().Where(t => t.SessionId == sid);

        if (tenantFilter.HasValue)
        {
            var tid = tenantFilter.Value;
            sessQuery = sessQuery.Where(s => s.TenantId == tid);
            evQuery = evQuery.Where(e => e.TenantId == tid);
            toolQuery = toolQuery.Where(t => t.TenantId == tid);
        }

        var summary = await sessQuery.OrderByDescending(s => s.LastActiveAt).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var calls = await evQuery.OrderBy(e => e.OccurredAt).ToListAsync(ct).ConfigureAwait(false);
        var tools = await toolQuery.OrderBy(t => t.OccurredAt).ToListAsync(ct).ConfigureAwait(false);

        if (summary is null && calls.Count == 0 && tools.Count == 0)
            throw CatalogRules.Missing();

        var ownerSubject = summary?.Subject ?? calls[0].Subject;
        var ownerTenant = summary?.TenantId ?? calls[0].TenantId;
        if (callerSubject is not null && !string.Equals(ownerSubject, callerSubject, StringComparison.Ordinal))
            throw new ErrorException(new Error(PlatformErrors.AuthzDenied));

        var privacyLevel = await DshRuntimeGovernance.ResolveTelemetryPrivacyLevelAsync(data, ownerTenant, ct).ConfigureAwait(false);
        var uq = await db.UserQuotas.AsNoTracking()
            .FirstOrDefaultAsync(u => u.TenantId == ownerTenant && u.Subject == ownerSubject, ct).ConfigureAwait(false);

        // 查询编队家族（父会话 + 当前会话 + 直接子智能体会话）
        var rootId = !string.IsNullOrEmpty(summary?.ParentSessionId) ? summary.ParentSessionId! : sid;
        var familyRows = await db.DshSessionSummaries.AsNoTracking()
            .Where(s => s.TenantId == ownerTenant &&
                (s.SessionId == rootId || s.SessionId == sid || s.ParentSessionId == rootId || s.ParentSessionId == sid))
            .OrderBy(s => s.StartedAt)
            .ToListAsync(ct).ConfigureAwait(false);

        var fleet = familyRows.Select(f => new
        {
            f.SessionId,
            f.ParentSessionId,
            f.Title,
            Role = f.SessionId == sid ? "current" : (f.SessionId == rootId && string.IsNullOrEmpty(f.ParentSessionId) ? "root" : (f.SessionId == summary?.ParentSessionId ? "parent" : "subagent")),
            f.Turns,
            f.Steps,
            f.ToolCalls,
            f.TotalTokens,
            TotalCredits = decimal.Round(f.TotalCredits, 4),
            DurationMs = f.LlmMs + f.ToolMs,
            f.LastActiveAt
        }).ToArray();

        // 组装 Trajectory 记录列表（融合客户端轨迹步骤 + 网关精确调用 + 工具调用）
        var storedSteps = summary is not null ? ParseTrajectorySteps(summary.TrajectoryStepsJson) : [];
        var records = new List<object>();
        var contextTimeline = new List<object>();

        if (storedSteps.Length > 0)
        {
            var callsByTurnStep = calls
                .GroupBy(c => (Math.Max(1, c.TurnNumber), Math.Max(1, c.StepNumber)))
                .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.OccurredAt).First());

            int idx = 1;
            long prevPrompt = 0;
            foreach (var s in storedSteps)
            {
                callsByTurnStep.TryGetValue((Math.Max(1, s.Turn), Math.Max(1, s.Step)), out var matchedCall);
                var inTok = matchedCall?.PromptTokens ?? s.InputTokens;
                var cacheRead = matchedCall?.CachedTokens ?? s.CacheReadTokens;
                var cacheWrite = matchedCall?.CacheWriteTokens ?? s.CacheWriteTokens;
                var reasonTok = matchedCall?.ReasoningTokens ?? s.ReasoningTokens;
                var outTok = matchedCall?.CompletionTokens ?? s.OutputTokens;
                var ttft = matchedCall?.TtftMs ?? s.TtftMs;
                var decode = matchedCall?.DecodeMs ?? s.DecodeMs;
                var dur = s.Kind == "message" && matchedCall is not null ? (int)matchedCall.DurationMs : s.DurationMs;

                records.Add(new
                {
                    Index = idx++,
                    Turn = Math.Max(1, s.Turn),
                    Step = Math.Max(1, s.Step),
                    s.Kind,
                    Model = s.Kind == "message" ? matchedCall?.LogicalModel : null,
                    UpstreamId = s.Kind == "message" ? matchedCall?.UpstreamId : null,
                    s.ToolName,
                    s.SourceKind,
                    s.SourceId,
                    s.CallId,
                    s.StartedAtMs,
                    DurationMs = dur,
                    TtftMs = ttft,
                    DecodeMs = decode,
                    InputTokens = inTok,
                    CacheReadTokens = cacheRead,
                    CacheWriteTokens = cacheWrite,
                    ReasoningTokens = reasonTok,
                    OutputTokens = outTok,
                    Credits = s.Kind == "message" && matchedCall is not null ? (decimal?)decimal.Round(matchedCall.Credits, 6) : null,
                    s.IsError,
                    s.ErrorCode,
                    SummaryText = RedactByPrivacyLevel(s.SummaryText, privacyLevel, 160, 1200)
                });

                if (s.Kind == "message" || s.Composition is not null)
                {
                    var pTok = inTok ?? 0L;
                    var oTok = outTok ?? 0L;
                    contextTimeline.Add(new
                    {
                        Turn = Math.Max(1, s.Turn),
                        Step = Math.Max(1, s.Step),
                        PromptTokens = pTok,
                        OutputTokens = oTok,
                        DeltaTokens = pTok - prevPrompt,
                        Milestones = s.Milestones ?? [],
                        Composition = s.Composition
                    });
                    prevPrompt = pTok;
                }
            }
        }
        else
        {
            // 基于网关调用与工具调用自动重建时间线轨迹
            var timelineItems = new List<(DateTimeOffset At, int Order, object Record)>();
            long prevPrompt = 0;
            int stepSeq = 0;
            foreach (var c in calls)
            {
                stepSeq++;
                var turnNo = c.TurnNumber > 0 ? c.TurnNumber : stepSeq;
                var stepNo = c.StepNumber > 0 ? c.StepNumber : stepSeq;
                timelineItems.Add((c.OccurredAt, 1, new
                {
                    Index = 0,
                    Turn = turnNo,
                    Step = stepNo,
                    Kind = "message",
                    Model = (string?)c.LogicalModel,
                    UpstreamId = (string?)c.UpstreamId,
                    ToolName = (string?)null,
                    SourceKind = (string?)null,
                    SourceId = (string?)null,
                    CallId = (string?)null,
                    StartedAtMs = (long?)(c.OccurredAt.ToUnixTimeMilliseconds() - c.DurationMs),
                    DurationMs = (int?)c.DurationMs,
                    TtftMs = (int?)c.TtftMs,
                    DecodeMs = (int?)c.DecodeMs,
                    InputTokens = (long?)c.PromptTokens,
                    CacheReadTokens = (long?)c.CachedTokens,
                    CacheWriteTokens = (long?)c.CacheWriteTokens,
                    ReasoningTokens = (long?)c.ReasoningTokens,
                    OutputTokens = (long?)c.CompletionTokens,
                    Credits = (decimal?)decimal.Round(c.Credits, 6),
                    IsError = c.HttpStatus >= 400,
                    c.ErrorCode,
                    SummaryText = ""
                }));

                contextTimeline.Add(new
                {
                    Turn = turnNo,
                    Step = stepNo,
                    c.PromptTokens,
                    OutputTokens = c.CompletionTokens,
                    DeltaTokens = c.PromptTokens - prevPrompt,
                    Milestones = c.FinishReason == "tool_calls" ? ToolCallMilestone : Array.Empty<string>(),
                    Composition = (TelemetryCompositionInput?)null
                });
                prevPrompt = c.PromptTokens;
            }
            foreach (var t in tools)
            {
                timelineItems.Add((t.OccurredAt, 2, new
                {
                    Index = 0,
                    Turn = Math.Max(1, t.TurnNumber),
                    Step = Math.Max(1, t.StepNumber),
                    Kind = "tool",
                    Model = (string?)null,
                    UpstreamId = (string?)null,
                    ToolName = (string?)t.ToolName,
                    SourceKind = (string?)t.SourceKind,
                    SourceId = (string?)t.SourceId,
                    CallId = (string?)t.CallId,
                    StartedAtMs = (long?)(t.OccurredAt.ToUnixTimeMilliseconds() - t.DurationMs),
                    DurationMs = (int?)t.DurationMs,
                    TtftMs = (int?)null,
                    DecodeMs = (int?)null,
                    InputTokens = (long?)null,
                    CacheReadTokens = (long?)null,
                    CacheWriteTokens = (long?)null,
                    ReasoningTokens = (long?)null,
                    OutputTokens = (long?)null,
                    Credits = (decimal?)null,
                    t.IsError,
                    t.ErrorCode,
                    SummaryText = RedactByPrivacyLevel(t.SummaryText, privacyLevel, 160, 800)
                }));
            }
            int idx = 1;
            foreach (var item in timelineItems.OrderBy(x => x.At).ThenBy(x => x.Order))
            {
                var elem = JsonSerializer.SerializeToElement(item.Record, JsonSerializerOptions.Web);
                var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(elem.GetRawText(), JsonSerializerOptions.Web)!;
                dict["index"] = JsonSerializer.SerializeToElement(idx++);
                records.Add(dict);
            }
        }

        var comp = summary is not null ? ParseComposition(summary.CompositionJson) : null;
        var ws = summary is not null ? ParseWorkspaceItems(summary.WorkspaceItemsJson) : null;
        var totalIn = calls.Count > 0 ? calls.Where(c => c.HttpStatus < 400).Sum(c => c.PromptTokens) : (summary?.TotalTokens ?? 0L);
        var totalCached = calls.Count > 0 ? calls.Where(c => c.HttpStatus < 400).Sum(c => c.CachedTokens) : (summary?.CachedTokens ?? 0L);
        var totalTokens = Math.Max(summary?.TotalTokens ?? 0L, calls.Where(c => c.HttpStatus < 400).Sum(c => c.TotalTokens));
        var totalCredits = Math.Max(summary?.TotalCredits ?? 0m, calls.Where(c => c.HttpStatus < 400).Sum(c => c.Credits));

        return new
        {
            Session = new
            {
                SessionId = sid,
                ParentSessionId = summary?.ParentSessionId ?? calls.FirstOrDefault()?.ParentSessionId,
                TenantId = ownerTenant,
                Subject = ownerSubject,
                DisplayName = uq?.DisplayName,
                Title = summary?.Title ?? "对话任务 #" + sid[..Math.Min(8, sid.Length)],
                Cwd = summary?.Cwd,
                RunMode = summary?.RunMode ?? calls.FirstOrDefault()?.RunMode ?? "default",
                RuntimeHost = summary?.RuntimeHost ?? calls.FirstOrDefault()?.RuntimeHost ?? "desktop",
                DshVersion = !string.IsNullOrEmpty(summary?.DshVersion) ? summary.DshVersion : (calls.FirstOrDefault()?.DshVersion ?? DshRuntimeGovernance.CurrentPinnedVersion),
                PrivacyLevel = privacyLevel,
                Turns = Math.Max(summary?.Turns ?? 0, calls.Count > 0 ? Math.Max(1, calls.Max(c => c.TurnNumber)) : 1),
                Steps = Math.Max(summary?.Steps ?? 0, calls.Count),
                ToolCalls = Math.Max(summary?.ToolCalls ?? 0, tools.Count),
                SkillLoads = summary?.SkillLoads ?? tools.Count(t => t.SourceKind == "skill"),
                Compactions = summary?.Compactions ?? 0,
                LlmMs = Math.Max(summary?.LlmMs ?? 0L, calls.Sum(c => c.DurationMs)),
                ToolMs = Math.Max(summary?.ToolMs ?? 0L, tools.Sum(t => (long)t.DurationMs)),
                TtftMs = Math.Max(summary?.TtftMs ?? 0L, calls.Sum(c => (long)c.TtftMs)),
                DecodeMs = Math.Max(summary?.DecodeMs ?? 0L, calls.Sum(c => (long)c.DecodeMs)),
                TotalTokens = totalTokens,
                CachedTokens = totalCached,
                CacheHitPercent = totalIn > 0 ? Math.Round(totalCached * 100.0 / totalIn, 1) : 0.0,
                TotalCredits = decimal.Round(totalCredits, 4),
                StartedAt = summary?.StartedAt ?? calls.First().OccurredAt,
                LastActiveAt = summary?.LastActiveAt ?? calls.Last().OccurredAt
            },
            Composition = comp,
            Records = records,
            ContextTimeline = contextTimeline,
            Fleet = fleet,
            WorkspaceActivity = new
            {
                FilesRead = summary?.FilesRead ?? 0,
                FilesWritten = summary?.FilesWritten ?? 0,
                LinesAdded = summary?.LinesAdded ?? 0,
                LinesRemoved = summary?.LinesRemoved ?? 0,
                CommandsRun = summary?.CommandsRun ?? 0,
                CommandsFailed = summary?.CommandsFailed ?? 0,
                Files = ws?.Files ?? [],
                Commands = ws?.Commands ?? []
            }
        };
    }

    private sealed record LedgerProjectedItem(
        string Id,
        string EntryKind,
        string? SessionId,
        string Title,
        string? Subtitle,
        decimal DeltaCredits,
        long DeltaTokens,
        int Requests,
        int Turns,
        int ToolCalls,
        string? PrimaryModel,
        double CacheHitPercent,
        DateTimeOffset OccurredAt);

    private static object MakeCompCategory(string key, string label, long tokens, long total) => new
    {
        Key = key,
        Label = label,
        Tokens = tokens,
        Percent = total > 0 ? Math.Round(tokens * 100.0 / total, 1) : 0.0
    };

    private static TelemetryCompositionInput SanitizeComposition(TelemetryCompositionInput c) => new(
        System: Math.Max(0, c.System),
        Tools: Math.Max(0, c.Tools),
        User: Math.Max(0, c.User),
        Inject: Math.Max(0, c.Inject),
        Skill: Math.Max(0, c.Skill),
        ToolCallResult: Math.Max(0, c.ToolCallResult),
        Reasoning: Math.Max(0, c.Reasoning),
        Answer: Math.Max(0, c.Answer),
        WindowLimit: Math.Max(0, c.WindowLimit));

    private static TelemetryCompositionInput? ParseComposition(string? json) =>
        string.IsNullOrWhiteSpace(json) || json == "{}"
            ? null
            : JsonSerializer.Deserialize<TelemetryCompositionInput>(json, JsonSerializerOptions.Web);

    private static TelemetryTrajectoryStepItem[] ParseTrajectorySteps(string? json) =>
        string.IsNullOrWhiteSpace(json) || json == "[]"
            ? []
            : JsonSerializer.Deserialize<TelemetryTrajectoryStepItem[]>(json, JsonSerializerOptions.Web) ?? [];

    private static TelemetryWorkspaceActivityInput? ParseWorkspaceItems(string? json) =>
        string.IsNullOrWhiteSpace(json) || json == "{}"
            ? null
            : JsonSerializer.Deserialize<TelemetryWorkspaceActivityInput>(json, JsonSerializerOptions.Web);

    private static string[] ParseStringList(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? []
            : JsonSerializer.Deserialize<string[]>(json, JsonSerializerOptions.Web) ?? [];

    private static Dictionary<string, int> ParseIntMap(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? new(StringComparer.Ordinal)
            : JsonSerializer.Deserialize<Dictionary<string, int>>(json, JsonSerializerOptions.Web) ?? new(StringComparer.Ordinal);

    private static string SafeClean(string? raw, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var cleaned = new string(raw.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return cleaned.Length > maxLen ? cleaned[..maxLen] : cleaned;
    }

    private static string? EmptyToNull(string value) => value.Length == 0 ? null : value;

    private static string PickAllowed(string? raw, string fallback, string[] allowed)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var v = raw.Trim().ToLowerInvariant();
        return allowed.Contains(v, StringComparer.Ordinal) ? v : fallback;
    }

    private static int Percentile(int[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        var idx = (int)Math.Clamp(Math.Ceiling(sorted.Length * p) - 1, 0, sorted.Length - 1);
        return sorted[idx];
    }

    private static (string FromDay, string ToDay, int WindowDays) ResolveDateWindow(
        DateTimeOffset now,
        int days,
        string? rawFrom,
        string? rawTo)
    {
        var today = ModelUsageAndQuotas.BusinessDay(now);
        if (TryParseDay(rawFrom, out var f) && TryParseDay(rawTo, out var t))
        {
            if (t < f) (f, t) = (t, f);
            var span = Math.Clamp((t.DayNumber - f.DayNumber) + 1, 1, 366);
            var clampedFrom = t.AddDays(-(span - 1));
            return (clampedFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    span);
        }
        if (TryParseDay(rawTo, out var singleTo))
        {
            var w = Math.Clamp(days <= 0 ? 30 : days, 1, 366);
            var sf = singleTo.AddDays(-(w - 1));
            return (sf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    singleTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    w);
        }
        var win = Math.Clamp(days <= 0 ? 30 : days, 1, 366);
        var from = ModelUsageAndQuotas.BusinessDay(now.AddDays(-(win - 1)));
        return (from, today, win);
    }

    private static bool TryParseDay(string? raw, out DateOnly day)
    {
        if (!string.IsNullOrWhiteSpace(raw) &&
            DateOnly.TryParseExact(raw.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day))
        {
            return true;
        }
        day = default;
        return false;
    }

    private static string ShiftDay(string isoDay, int deltaDays) =>
        DateOnly.ParseExact(isoDay, "yyyy-MM-dd", CultureInfo.InvariantCulture)
            .AddDays(deltaDays)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static IEnumerable<string> EnumerateDays(string fromDay, string toDay)
    {
        var start = DateOnly.ParseExact(fromDay, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var end = DateOnly.ParseExact(toDay, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        for (var cur = start; cur <= end; cur = cur.AddDays(1))
            yield return cur.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static string[] SampleSparkDays(string[] allDays, int maxPoints)
    {
        if (allDays.Length <= maxPoints || maxPoints <= 1) return allDays;
        return allDays[^maxPoints..];
    }

    private static string FormatMinuteBucket(DateTimeOffset at) =>
        at.ToOffset(BusinessOffset).ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);

    private static string FormatHourBucket(DateTimeOffset at) =>
        at.ToOffset(BusinessOffset).ToString("yyyy-MM-dd'T'HH:00", CultureInfo.InvariantCulture);

    private static string ClassifyHttpStatusCategory(int status) => status switch
    {
        400 or 422 => "请求参数或协议校验失败 (400/422)",
        401 or 403 => "凭据鉴权或权限拒绝 (401/403)",
        404 => "模型或上游端点不存在 (404)",
        408 or 499 => "客户端超时或主动取消 (408/499)",
        429 => "速率限制或周期配额拦截 (429)",
        500 => "网关或上游内部错误 (500)",
        502 or 503 => "上游推理服务不可用 (502/503)",
        504 => "上游推理响应超时 (504)",
        >= 500 => $"服务端异常 ({status})",
        _ => $"客户端请求错误 ({status})"
    };

    private static (string EffectiveGranularity, object[] Buckets) BuildMultiGranularitySeries(
        List<ModelUsageEventRow> events,
        DateTimeOffset now,
        string fromDay,
        string toDay,
        int windowDays,
        string requestedGranularity,
        long configuredGlobalTpm)
    {
        var eff = requestedGranularity == "auto"
            ? (windowDays <= 2 ? "1h" : "1d")
            : requestedGranularity;

        var buckets = new List<(string Key, string Label)>();
        var today = ModelUsageAndQuotas.BusinessDay(now);
        var nowLocal = now.ToOffset(BusinessOffset);

        if (eff == "1m")
        {
            DateTimeOffset anchorEnd;
            if (events.Count > 0)
            {
                anchorEnd = events[^1].OccurredAt.ToOffset(BusinessOffset);
                if (string.Equals(toDay, today, StringComparison.Ordinal) && nowLocal > anchorEnd && (nowLocal - anchorEnd).TotalMinutes <= 60)
                    anchorEnd = nowLocal;
            }
            else if (string.Equals(toDay, today, StringComparison.Ordinal))
            {
                anchorEnd = nowLocal;
            }
            else
            {
                var d = DateOnly.ParseExact(toDay, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                anchorEnd = new DateTimeOffset(d.Year, d.Month, d.Day, 23, 59, 0, BusinessOffset);
            }
            anchorEnd = new DateTimeOffset(anchorEnd.Year, anchorEnd.Month, anchorEnd.Day, anchorEnd.Hour, anchorEnd.Minute, 0, BusinessOffset);
            var spanMinutes = 60;
            for (var i = spanMinutes - 1; i >= 0; i--)
            {
                var pt = anchorEnd.AddMinutes(-i);
                buckets.Add((
                    pt.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture),
                    pt.ToString("HH:mm", CultureInfo.InvariantCulture)));
            }
        }
        else if (eff == "1h")
        {
            var effectiveDays = Math.Min(windowDays, 7);
            var endDayParsed = DateOnly.ParseExact(toDay, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var endHour = string.Equals(toDay, today, StringComparison.Ordinal) ? nowLocal.Hour : 23;
            var anchorEnd = new DateTimeOffset(endDayParsed.Year, endDayParsed.Month, endDayParsed.Day, endHour, 0, 0, BusinessOffset);
            var totalHours = Math.Max(24, effectiveDays * 24);
            if (string.Equals(toDay, today, StringComparison.Ordinal) && effectiveDays == 1)
                totalHours = 24;
            for (var i = totalHours - 1; i >= 0; i--)
            {
                var pt = anchorEnd.AddHours(-i);
                var lbl = effectiveDays <= 1
                    ? pt.ToString("HH:00", CultureInfo.InvariantCulture)
                    : pt.ToString("MM-dd HH:00", CultureInfo.InvariantCulture);
                buckets.Add((pt.ToString("yyyy-MM-dd'T'HH:00", CultureInfo.InvariantCulture), lbl));
            }
        }
        else
        {
            foreach (var d in EnumerateDays(fromDay, toDay))
            {
                buckets.Add((d, d.Length >= 10 ? d[5..] : d));
            }
        }

        string BucketKeyOf(ModelUsageEventRow e) => eff switch
        {
            "1m" => FormatMinuteBucket(e.OccurredAt),
            "1h" => FormatHourBucket(e.OccurredAt),
            _ => e.Day
        };

        var grouped = events
            .GroupBy(BucketKeyOf, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var projected = buckets.Select(b =>
        {
            var list = grouped.GetValueOrDefault(b.Key) ?? [];
            var ok = list.Where(e => e.HttpStatus < 400).ToList();
            var inTok = ok.Sum(e => e.PromptTokens);
            var cacheRead = ok.Sum(e => e.CachedTokens);
            var cacheWrite = ok.Sum(e => e.CacheWriteTokens);
            var uncached = Math.Max(0L, inTok - cacheRead - cacheWrite);
            var ttfts = ok.Where(e => e.TtftMs > 0).Select(e => e.TtftMs).Order().ToArray();
            var decMs = ok.Sum(e => (long)e.DecodeMs);
            var streamOut = ok.Where(e => e.DecodeMs > 0).Sum(e => e.CompletionTokens);
            var peakTpm = eff == "1m"
                ? ok.Sum(e => e.TotalTokens)
                : ok.GroupBy(e => FormatMinuteBucket(e.OccurredAt), StringComparer.Ordinal)
                    .Select(mg => mg.Sum(x => x.TotalTokens))
                    .DefaultIfEmpty(0L)
                    .Max();

            var byModel = list
                .GroupBy(e => e.LogicalModel, StringComparer.Ordinal)
                .OrderByDescending(g => g.Sum(x => x.TotalTokens))
                .Take(6)
                .Select(g => new
                {
                    Key = g.Key,
                    Requests = g.Count(),
                    Tokens = g.Where(x => x.HttpStatus < 400).Sum(x => x.TotalTokens),
                    Credits = decimal.Round(g.Where(x => x.HttpStatus < 400).Sum(x => x.Credits), 4)
                })
                .ToArray();

            var byHost = list
                .GroupBy(e => string.IsNullOrEmpty(e.RuntimeHost) ? "desktop" : e.RuntimeHost, StringComparer.Ordinal)
                .Select(g => new
                {
                    Key = g.Key,
                    Requests = g.Count(),
                    Tokens = g.Where(x => x.HttpStatus < 400).Sum(x => x.TotalTokens),
                    Credits = decimal.Round(g.Where(x => x.HttpStatus < 400).Sum(x => x.Credits), 4)
                })
                .ToArray();

            var byStatus = list
                .GroupBy(e => e.HttpStatus.ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal)
                .Select(g => new
                {
                    Key = g.Key,
                    Count = g.Count()
                })
                .ToArray();

            return (object)new
            {
                Bucket = b.Key,
                b.Label,
                Requests = list.Count,
                SucceededRequests = list.Count(e => e.HttpStatus < 400 && e.FinishReason != "cancelled"),
                FailedRequests = list.Count(e => e.HttpStatus >= 400 && e.HttpStatus != 429),
                RateLimitedRequests = list.Count(e => e.HttpStatus == 429 || e.FinishReason == "rate_limited"),
                Tokens = ok.Sum(e => e.TotalTokens),
                InputTokens = inTok,
                OutputTokens = ok.Sum(e => e.CompletionTokens),
                CacheReadTokens = cacheRead,
                CacheWriteTokens = cacheWrite,
                UncachedInputTokens = uncached,
                ReasoningTokens = ok.Sum(e => e.ReasoningTokens),
                Credits = decimal.Round(ok.Sum(e => e.Credits), 4),
                AvgTtftMs = ttfts.Length > 0 ? (int)Math.Round(ttfts.Average()) : 0,
                P95TtftMs = Percentile(ttfts, 0.95),
                TokensPerSec = decMs > 0 ? Math.Round(streamOut * 1000.0 / decMs, 1) : 0.0,
                PeakTpm = peakTpm,
                TpmUtilizationPercent = configuredGlobalTpm > 0 ? Math.Round(peakTpm * 100.0 / configuredGlobalTpm, 1) : 0.0,
                ActiveUsers = list.Select(e => (e.TenantId, e.Subject)).Distinct().Count(),
                ByModel = byModel,
                ByHost = byHost,
                ByStatus = byStatus
            };
        }).ToArray();

        return (eff, projected);
    }

    private static object[] BuildPromptCachingDiagnostics(
        List<ModelUsageEventRow> okEvents,
        List<DshSessionSummaryRow> winSessions,
        double cacheHitPercent,
        double readsPerWrite,
        long compTools,
        long compTotal)
    {
        var items = new List<object>();

        var sessionsWithEvents = okEvents
            .Where(e => !string.IsNullOrEmpty(e.SessionId))
            .GroupBy(e => e.SessionId!, StringComparer.Ordinal)
            .ToList();

        var toolDriftSessions = sessionsWithEvents.Count(g =>
            g.Select(x => x.ToolsCount).Distinct().Count() > 1);
        var toolSharePct = compTotal > 0 ? Math.Round(compTools * 100.0 / compTotal, 1) : 0.0;
        if (toolDriftSessions > 0 || toolSharePct >= 18.0)
        {
            items.Add(new
            {
                Code = "tool_schema_drift",
                Severity = toolDriftSessions > 0 ? "warn" : "info",
                AffectedCount = Math.Max(toolDriftSessions, 1),
                Title = "工具 Schema 变动或前缀占比偏高",
                Detail = toolDriftSessions > 0
                    ? $"检测到 {toolDriftSessions} 个多轮会话在运行中途发生了工具定义数量变化（工具 Schema 占总上下文 {toolSharePct}%），导致工具定义之后的全部历史前缀缓存失效。"
                    : $"当前工具定义 Schema 占总输入上下文 {toolSharePct}%，高占比固定前缀非常依赖稳定的工具排序以维持 KV 命中。",
                Recommendation = "固定 MCP 与插件工具注册顺序，避免按轮动态增删 tools 数组；按需工具改用延迟加载（Lazy Schema）。"
            });
        }

        int ttlExpiredTurns = 0;
        foreach (var g in sessionsWithEvents)
        {
            var ordered = g.OrderBy(x => x.OccurredAt).ToList();
            for (var i = 1; i < ordered.Count; i++)
            {
                var gapMin = (ordered[i].OccurredAt - ordered[i - 1].OccurredAt).TotalMinutes;
                if (gapMin >= 5.0 && ordered[i].CachedTokens == 0 && ordered[i].PromptTokens > 0)
                    ttlExpiredTurns++;
            }
        }
        if (ttlExpiredTurns > 0)
        {
            items.Add(new
            {
                Code = "ttl_idle_expiry",
                Severity = "warn",
                AffectedCount = ttlExpiredTurns,
                Title = "会话轮次间隔超过上游 KV 缓存驻留 TTL",
                Detail = $"共有 {ttlExpiredTurns} 次续轮请求距上一轮超过 5 分钟且出现 0 缓存命中，需要重新全量写入前缀。",
                Recommendation = "对长耗时本地编译或人工审批等待场景，启用支持延长前缀保留（Extended Prompt Cache TTL）的上游模型档位。"
            });
        }

        var compactedCount = winSessions.Count(s => s.Compactions > 0);
        if (compactedCount > 0)
        {
            items.Add(new
            {
                Code = "compaction_prefix_reset",
                Severity = "info",
                AffectedCount = compactedCount,
                Title = "上下文自动压缩（Compaction）触发前缀重建",
                Detail = $"周期内有 {compactedCount} 个长链路会话触发了自动压缩，压缩当轮会重写历史摘要并建立新前缀。",
                Recommendation = "将压缩高水位阈值设置在窗口容量的 75%～85%，避免过早频繁压缩打断缓存复用链。"
            });
        }

        var healthy = cacheHitPercent >= 60.0 && readsPerWrite >= 2.0;
        items.Add(new
        {
            Code = "prefix_reuse_health",
            Severity = healthy ? "good" : (okEvents.Count == 0 ? "info" : "warn"),
            AffectedCount = okEvents.Count,
            Title = healthy ? "提示缓存读写复用健康（高 ROI）" : "提示缓存读写复用倍数仍有提升空间",
            Detail = $"当前整体缓存命中率 {cacheHitPercent}%，每次缓存写入平均被读取复用 {readsPerWrite}×。",
            Recommendation = "保持「系统提示词 → 固定工具 Schema → 持久项目记忆 → 动态对话轮次」严格前缀顺序，切勿在系统提示词头部注入秒级时间戳。"
        });

        return items.ToArray();
    }
}
