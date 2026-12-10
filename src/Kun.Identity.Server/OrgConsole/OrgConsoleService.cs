using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kun.Errors;
using Kun.EventBus;
using Kun.Identity.Abstractions;
using Kun.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server;

internal sealed partial class OrgConsoleService(IdentityAccountContext context, AccountCredentials credentials)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal NotificationPushHub Hub => context.Plugin.Services.GetRequiredService<NotificationPushHub>();

    private static ErrorException Invalid() => IdentityAccountContext.Error(PlatformErrors.InputInvalid);
    private static ErrorException Missing() => IdentityAccountContext.Error(PlatformErrors.NotFound);
    private static ErrorException Conflict() => IdentityAccountContext.Error(PlatformErrors.Conflict);

    private static string Required(string? value, int max = 200)
    {
        var result = value?.Trim();
        return result is { Length: > 0 } && result.Length <= max && !result.Any(char.IsControl) ? result : throw Invalid();
    }

    private static string Code(string? value)
    {
        var code = Required(value, 64).ToLowerInvariant();
        return code.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') ? code : throw Invalid();
    }

    private async Task<T> ReadAsync<T>(Guid? tenant, Func<IdentityDbContext, Task<T>> read, CancellationToken ct)
    {
        using var scope = context.TenantScope(tenant);
        await using var session = await context.OpenAsync(ct).ConfigureAwait(false);
        return await read(session.Context).ConfigureAwait(false);
    }

    private async Task<T> WriteAsync<T>(Guid? tenant, Func<IdentityDbContext, Task<T>> write, CancellationToken ct, string? actor = null, Action? beforeCommit = null)
    {
        using var scope = context.TenantScope(tenant);
        using var origin = actor is null ? IdentityAccountContext.OpenOrigin() :
            EventEnvelopeScope.Begin(new EventOrigin("qian.identity", EventEnvelopeScope.Current?.Actor ?? EventActor.User(actor)));
        await using var session = await context.OpenAsync(ct).ConfigureAwait(false);
        var db = session.Context;
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        // 管理写入共用事务锁，使审批、配置修订和全局审计序号跨副本一致。
        await IdentitySql.LockAsync(db, "org-console:write", ct).ConfigureAwait(false);
        try
        {
            var result = await write(db).ConfigureAwait(false);
            var pushes = db.ChangeTracker.Entries<NotificationMessageRow>().Where(e => e.State == EntityState.Added).Select(e => e.Entity).ToArray();
            var rules = pushes.Length == 0 ? [] : await RulesAsync(db, pushes[0].TenantId, ct).ConfigureAwait(false);
            await session.SaveChangesAsync(ct).ConfigureAwait(false);
            beforeCommit?.Invoke();
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            if (context.Plugin.Services.GetService<NotificationPushHub>() is { } hub)
                foreach (var message in pushes.Where(m => rules.Any(r => r.Category == m.Category && r.SseEnabled)))
                    await hub.PublishAsync(new(message.TenantId, message.RecipientPersonId, NotificationView.From(message))).ConfigureAwait(false);
            return result;
        }
        catch (DbUpdateException e) when (IdentityAccountContext.IsUniqueViolation(e))
        {
            throw Conflict();
        }
    }

    private async Task<OperationAuditEntryRow> AuditAsync(IdentityDbContext db, string? tenant, string actor, string category, string action,
        string summary, Guid? resource, CancellationToken ct)
    {
        var previous = await db.Set<OperationAuditEntryRow>().OrderByDescending(x => x.Sequence).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var row = new OperationAuditEntryRow
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            Sequence = (previous?.Sequence ?? 0) + 1,
            OccurredAt = DateTimeOffset.FromUnixTimeMilliseconds(context.Now.ToUnixTimeMilliseconds()),
            Actor = actor,
            Category = category,
            Action = action,
            Summary = summary,
            PreviousHash = previous?.EntryHash ?? "",
            // 只接受资源标识，业务请求体、邮件地址和凭据不进入审计负载。
            PayloadJson = JsonSerializer.Serialize(new { resourceId = resource, tenantId = tenant, category, summary, status = "succeeded" }, Json)
        };
        using var payload = JsonDocument.Parse(row.PayloadJson);
        row.PayloadJson = CanonicalPayload(payload.RootElement);
        row.EntryHash = AuditHash(row);
        db.Add(row);
        return row;
    }

    internal static string AuditHash(OperationAuditEntryRow row)
    {
        // jsonb 会调整空白。从类型化投影重新序列化，恢复写入时的规范表示。
        using var payload = JsonDocument.Parse(row.PayloadJson);
        var canonical = CanonicalPayload(payload.RootElement);
        return "sha256:" + Hash(FormattableString.Invariant($"{row.PreviousHash}|{row.Sequence}|{row.OccurredAt.ToUnixTimeMilliseconds()}|{row.Actor}|{row.Action}|{canonical}"));
    }

    private static string CanonicalPayload(JsonElement payload) => payload.ValueKind == JsonValueKind.Object
        ? JsonSerializer.Serialize(new SortedDictionary<string, JsonElement>(payload.EnumerateObject().ToDictionary(p => p.Name, p => p.Value), StringComparer.Ordinal), Json)
        : JsonSerializer.Serialize(payload, Json);

    private static bool MatchesAuditMetadata(OperationAuditEntryRow entry)
    {
        using var payload = JsonDocument.Parse(entry.PayloadJson);
        var doc = payload.RootElement;
        return doc.ValueKind == JsonValueKind.Object && Matches("tenantId", entry.TenantId) && Matches("category", entry.Category) &&
            Matches("summary", entry.Summary) && Matches("status", entry.Status);

        bool Matches(string key, string? value) => doc.TryGetProperty(key, out var element) &&
            element.ValueKind is JsonValueKind.String or JsonValueKind.Null && element.GetString() == value;
    }

    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private NotificationMessageRow Notify(IdentityDbContext db, OperationAuditEntryRow audit, string category, string title,
        string body, string? linkRoute, string emailStatus = "skipped")
    {
        var row = new NotificationMessageRow
        {
            Id = Guid.CreateVersion7(),
            TenantId = audit.TenantId,
            Category = category,
            Title = title,
            Body = body,
            LinkRoute = linkRoute,
            AuditRef = audit.Id.ToString("D"),
            CreatedAt = context.Now,
            EmailStatus = emailStatus
        };
        db.Add(row);
        return row;
    }

    private async Task<bool> WorkspaceIsActiveAsync(Guid tenant, CancellationToken ct) =>
        await context.WorkspaceAsync(tenant, ct).ConfigureAwait(false) is { Status: TenantStatus.Active or TenantStatus.Trial };

    internal async Task<bool> IsAdministratorAsync(Guid tenant, Guid person, CancellationToken ct)
    {
        if (!await WorkspaceIsActiveAsync(tenant, ct).ConfigureAwait(false)) return false;
        return await ReadAsync(tenant, async db =>
        {
            var member = await (from row in db.Memberships.AsNoTracking()
                                join account in db.Persons.AsNoTracking() on row.PersonId equals account.Id
                                where row.PersonId == person && row.Status == AccountStatuses.Active && !row.DirectoryDeleted &&
                                    account.Status == AccountStatuses.Active
                                select row).SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (member is null) return false;
            if (member.IsTenantAdministrator) return true;
            var config = await db.Set<OrgRbacConfigRow>().FindAsync([tenant.ToString("D")], ct).ConfigureAwait(false);
            var role = ParseRbac(config).Roles.SingleOrDefault(x => x.IsSystem && x.Code == "role.space_admin");
            if (role?.Bindings.Count is not > 0) return false;
            var relations = await db.Set<MemberRelationRow>().AsNoTracking().Where(r => r.MembershipId == member.Id).ToArrayAsync(ct).ConfigureAwait(false);
            return RoleApplies(role, member.Id, relations);
        }, ct).ConfigureAwait(false);
    }
}
