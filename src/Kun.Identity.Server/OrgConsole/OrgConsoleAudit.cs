using System.Text.Json;
using Kun.Observability.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server;

internal sealed record NotificationRule(string Category, string Label, bool SseEnabled, bool EmailEnabled);
internal sealed record NotificationRulesInput(NotificationRule[]? Rules);
internal sealed record NotificationSimulation(string? Title = null, string? Body = null, string? Category = null);

internal sealed partial class OrgConsoleService
{
    private static readonly NotificationRule[] DefaultRules =
    [
        new("approval", "入组申请与审批结果", true, true),
        new("org", "组织目录变更", true, false),
        new("security", "登录与安全事件", true, false)
    ];

    private static Task<NotificationRule[]> RulesAsync(IdentityDbContext db, CancellationToken ct) => RulesAsync(db, null, ct);

    private static async Task<NotificationRule[]> RulesAsync(IdentityDbContext db, string? tenant, CancellationToken ct)
    {
        var row = await db.Set<NotificationRulesConfigRow>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct).ConfigureAwait(false);
        if (row is null) return DefaultRules;
        var sets = JsonSerializer.Deserialize<Dictionary<string, NotificationRule[]>>(row.Document, Json) ?? [];
        return sets.GetValueOrDefault(tenant ?? "platform") ?? sets.GetValueOrDefault("platform") ?? DefaultRules;
    }

    internal async Task<object> AuditOverviewAsync(Guid? tenant, CancellationToken ct)
    {
        var key = tenant?.ToString("D");
        var day = new DateTimeOffset(context.Now.UtcDateTime.Date, TimeSpan.Zero);
        return await ReadAsync<object>(null, async db =>
        {
            long latestBlock = 0;
            var hash = "";
            var valid = true;
            await foreach (var entry in db.Set<OperationAuditEntryRow>().AsNoTracking().OrderBy(x => x.Sequence).AsAsyncEnumerable().WithCancellation(ct))
            {
                valid &= entry.Sequence == latestBlock + 1 && entry.PreviousHash == hash && entry.EntryHash == AuditHash(entry) && MatchesAuditMetadata(entry);
                hash = entry.EntryHash;
                latestBlock = entry.Sequence;
            }
            var logins = db.LoginAudits.Where(x => x.OccurredAt >= day && (key == null || x.TenantId == key));
            return new
            {
                chainValid = valid,
                latestBlock,
                todayLogins = await logins.CountAsync(ct).ConfigureAwait(false),
                todayFailedLogins = await logins.CountAsync(x => x.Outcome == "failure" || x.Outcome == "blocked", ct).ConfigureAwait(false),
                activePushSubscribers = Hub.Count(key),
                todayNotifications = await db.Set<NotificationMessageRow>().CountAsync(x => x.CreatedAt >= day && (key == null || x.TenantId == key), ct).ConfigureAwait(false)
            };
        }, ct).ConfigureAwait(false);
    }

    internal Task<object> LoginAuditAsync(Guid? tenant, string? q, string? status, int offset, int limit, CancellationToken ct) =>
        ReadAsync<object>(null, async db =>
        {
            var key = tenant?.ToString("D");
            var query = from audit in db.LoginAudits.AsNoTracking()
                        join user in db.Persons.AsNoTracking() on audit.PersonId equals user.Id into users
                        from user in users.DefaultIfEmpty()
                        where key == null || audit.TenantId == key
                        select new
                        {
                            Audit = audit,
                            DisplayName = (string?)user.DisplayName,
                            Outcome = audit.Outcome == "blocked" || audit.Outcome == "pending_approval" ||
                                audit.Outcome == "failure" && (audit.Reason == "tenant_not_active" || audit.Reason == "account_disabled" ||
                                    audit.Reason == "locked" || audit.Reason == "locked_now") ? "blocked" :
                                audit.Outcome == "failure" ? "failed" : "succeeded"
                        };
            if (!string.IsNullOrWhiteSpace(q))
            {
                var match = SearchPattern(q);
                query = query.Where(x => EF.Functions.ILike(x.Audit.IdentifierMasked ?? "", match, "\\") ||
                    EF.Functions.ILike(x.DisplayName ?? "", match, "\\"));
            }
            if (!string.IsNullOrEmpty(status)) query = query.Where(x => x.Outcome == status);
            var total = await query.CountAsync(ct).ConfigureAwait(false);
            var rows = await query.OrderByDescending(x => x.Audit.OccurredAt).ThenByDescending(x => x.Audit.Id)
                .Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 200)).ToArrayAsync(ct).ConfigureAwait(false);
            return new
            {
                total,
                items = rows.Select(x => new
                {
                    x.Audit.Id,
                    x.Audit.OccurredAt,
                    account = x.Audit.IdentifierMasked,
                    x.DisplayName,
                    x.Audit.TenantId,
                    x.Audit.ClientId,
                    channel = x.Audit.Method switch
                    {
                        "email_otp" => "email",
                        "sms_otp" => "sms", { } value when value.StartsWith("wechat", StringComparison.Ordinal) => "wechat",
                        "password" or null => "password",
                        _ => "sso"
                    },
                    ipAddress = x.Audit.RemoteAddress,
                    x.Audit.UserAgent,
                    x.Outcome,
                    x.Audit.Reason
                })
            };
        }, ct);

    internal Task<object> OperationAuditAsync(Guid? tenant, string? category, string? q, int offset, int limit, CancellationToken ct) =>
        ReadAsync<object>(null, async db =>
        {
            var key = tenant?.ToString("D");
            var query = db.Set<OperationAuditEntryRow>().AsNoTracking().Where(x => key == null || x.TenantId == key);
            if (!string.IsNullOrWhiteSpace(category)) query = query.Where(x => x.Category == category);
            if (!string.IsNullOrWhiteSpace(q))
            {
                var match = SearchPattern(q);
                query = query.Where(x => EF.Functions.ILike(x.Action, match, "\\") || EF.Functions.ILike(x.Summary, match, "\\") ||
                    EF.Functions.ILike(x.Actor, match, "\\"));
            }
            var total = await query.CountAsync(ct).ConfigureAwait(false);
            var entries = await query.OrderByDescending(x => x.Sequence).Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 200)).ToArrayAsync(ct).ConfigureAwait(false);
            foreach (var row in entries)
            {
                using var payload = JsonDocument.Parse(row.PayloadJson);
                row.PayloadJson = CanonicalPayload(payload.RootElement);
            }
            return new { total, items = entries };
        }, ct);

    internal object RuntimeLogs(string? level, string? service, string? traceId, string? q, int limit)
    {
        var buffer = context.Plugin.Services.GetService<IKunTelemetryBuffer>();
        var status = buffer?.GetStatus();
        var host = Environment.MachineName;
        var clamped = Math.Clamp(limit <= 0 ? 100 : limit, 1, 500);
        var logs = buffer?.GetRecentLogs(
            clamped,
            string.IsNullOrWhiteSpace(level) ? null : level.Trim(),
            string.IsNullOrWhiteSpace(service) ? null : service.Trim(),
            string.IsNullOrWhiteSpace(traceId) ? null : traceId.Trim(),
            string.IsNullOrWhiteSpace(q) ? null : q.Trim()) ?? [];

        var items = logs.Select(l => new
        {
            timestamp = l.TimestampUtc,
            level = l.Level,
            service = l.ServiceName,
            category = l.Category,
            message = ConsoleLogProjection.Message(l.Message),
            traceId = l.TraceId,
            spanId = l.SpanId,
            exceptionType = l.ExceptionType,
            exceptionMessage = l.ExceptionMessage is null ? null : ConsoleLogProjection.Message(l.ExceptionMessage),
            host,
            attributes = ConsoleLogProjection.Attributes(l.Attributes)
        }).ToArray();

        return new
        {
            source = buffer is not null ? "in_memory_otel" : "otel_disabled",
            edition = status?.Edition ?? "standalone",
            host,
            capturedLogCount = status?.CapturedLogCount ?? 0,
            total = items.Length,
            items
        };
    }

    private static string SearchPattern(string value) => "%" + Required(value, 200).Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";

    private static IQueryable<NotificationMessageRow> VisibleNotifications(IdentityDbContext db, Guid? tenant, Guid? actor)
    {
        var key = tenant?.ToString("D");
        return db.Set<NotificationMessageRow>().Where(x => (key == null || x.TenantId == key) &&
            (x.RecipientPersonId == null || x.RecipientPersonId == actor));
    }

    internal Task<object> NotificationsAsync(Guid? tenant, Guid? actor, string? category, bool unreadOnly, int limit, CancellationToken ct) =>
        ReadAsync<object>(null, async db =>
        {
            var visible = VisibleNotifications(db, tenant, actor).AsNoTracking();
            var unread = await visible.CountAsync(x => !x.IsRead, ct).ConfigureAwait(false);
            var items = await visible.Where(x => (category == null || category == "" || x.Category == category) && (!unreadOnly || !x.IsRead))
                .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Take(Math.Clamp(limit, 1, 200)).ToArrayAsync(ct).ConfigureAwait(false);
            return new { unreadCount = unread, items = items.Select(NotificationView.From), rules = await RulesAsync(db, tenant?.ToString("D"), ct).ConfigureAwait(false) };
        }, ct);

    internal Task<bool> MarkReadAsync(Guid? tenant, Guid? actor, Guid? id, CancellationToken ct) => ReadAsync(null, async db =>
    {
        var query = VisibleNotifications(db, tenant, actor);
        if (id is { } message)
        {
            query = query.Where(x => x.Id == message);
            if (!await query.AnyAsync(ct).ConfigureAwait(false)) throw Missing();
        }
        await query.Where(x => !x.IsRead).ExecuteUpdateAsync(rows => rows.SetProperty(x => x.IsRead, true), ct).ConfigureAwait(false);
        return true;
    }, ct);

    internal Task<bool> EditRulesAsync(Guid? tenant, string actor, NotificationRulesInput input, CancellationToken ct) =>
        WriteAsync(null, async db =>
        {
            if (input.Rules is null || input.Rules.Length > 30) throw Invalid();
            var rules = input.Rules.Select(x => new NotificationRule(Code(x.Category), Required(x.Label), x.SseEnabled, x.EmailEnabled)).ToArray();
            if (rules.Select(x => x.Category).Distinct(StringComparer.Ordinal).Count() != rules.Length) throw Invalid();
            var row = await db.Set<NotificationRulesConfigRow>().FindAsync([1], ct).ConfigureAwait(false);
            Dictionary<string, NotificationRule[]> sets = [];
            if (row is null) db.Add(row = new NotificationRulesConfigRow());
            else sets = JsonSerializer.Deserialize<Dictionary<string, NotificationRule[]>>(row.Document, Json) ?? [];
            sets[tenant?.ToString("D") ?? "platform"] = rules;
            row.Document = JsonSerializer.Serialize(sets, Json);
            row.Revision++;
            await AuditAsync(db, tenant?.ToString("D"), actor, "security", "notification.rules_updated", "更新通知规则", null, ct).ConfigureAwait(false);
            return true;
        }, ct, actor);

    internal Task<NotificationView> SimulateAsync(Guid? tenant, string actor, NotificationSimulation input, CancellationToken ct) =>
        WriteAsync(null, async db =>
        {
            var key = tenant?.ToString("D");
            var category = Code(input.Category ?? "approval");
            if (!(await RulesAsync(db, key, ct).ConfigureAwait(false)).Any(r => r.Category == category)) throw Invalid();
            var audit = await AuditAsync(db, key, actor, "security", "notification.simulated", "创建实时通知测试消息", null, ct).ConfigureAwait(false);
            return NotificationView.From(Notify(db, audit, category, Required(input.Title ?? "实时通知测试"),
                OptionalText(input.Body, 2000) ?? "这是一条通知测试消息。", null));
        }, ct, actor);
}
