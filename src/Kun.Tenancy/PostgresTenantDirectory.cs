using Kun.Core.MultiTenancy;
using Kun.EntityFrameworkCore;
using Kun.EntityFrameworkCore.Conventions;
using Kun.Errors;
using Kun.EventBus;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Kun.Tenancy;

internal sealed class PostgresTenantDirectory(IDataService data, ITenantContext tenant) : ITenantDirectory, IDisposable
{
    private int _disposed;
    internal ITenantLifecycle? OrganizationLifecycle { get; set; }

    public async ValueTask<TenantDescriptor?> EnsureOrganizationSpaceAsync(string code, string name, string actor, CancellationToken cancellationToken = default)
    {
        if (tenant.TenantId is not null) throw Error(PlatformErrors.AuthzDenied);
        var lifecycle = OrganizationLifecycle ?? throw new InvalidOperationException("租户状态机未装配。");
        using var origin = EventEnvelopeScope.Begin(new EventOrigin("qian.tenancy", EventActor.User(actor)));
        var workspace = await GetAsync(code, cancellationToken).ConfigureAwait(false);
        if (workspace is null)
        {
            try { workspace = await CreateAsync(new CreateTenant(code, name), cancellationToken).ConfigureAwait(false); }
            catch (ErrorException failure) when (failure.Error.Code == PlatformErrors.Conflict)
            {
                workspace = await GetAsync(code, cancellationToken).ConfigureAwait(false) ?? throw Error(PlatformErrors.Conflict);
            }
        }
        if (!string.Equals(workspace.Name, name, StringComparison.Ordinal)) throw Error(PlatformErrors.Conflict);
        return workspace.Status == TenantStatus.Pending
            ? await lifecycle.ActivateAsync(workspace.Id, new ActivateTenant(), actor, cancellationToken).ConfigureAwait(false)
            : workspace;
    }

    public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
    private void EnsureActive() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    public async ValueTask<TenantDescriptor?> GetAsync(string code, CancellationToken cancellationToken = default)
    {
        EnsureActive(); ValidateCode(code);
        await using var session = await data.OpenAsync<TenancyDbContext>(cancellationToken).ConfigureAwait(false);
        var result = await session.Context.Tenants.AsNoTracking().Where(x => x.Code == code)
            .Select(row => new { Row = row, Revision = EF.Property<uint>(row, KunDataConventions.RowVersionPropertyName) }).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        EnsureActive(); return result is null ? null : Describe(result.Row) with { Revision = result.Revision };
    }
    public async ValueTask<TenantDescriptor?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        EnsureActive();
        await using var session = await data.OpenAsync<TenancyDbContext>(cancellationToken).ConfigureAwait(false);
        var result = await session.Context.Tenants.AsNoTracking().Where(x => x.Id == id)
            .Select(row => new { Row = row, Revision = EF.Property<uint>(row, KunDataConventions.RowVersionPropertyName) }).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        EnsureActive(); return result is null ? null : Describe(result.Row) with { Revision = result.Revision };
    }
    // 按名称、租户号排序分页；名称片段按字面匹配（转义 LIKE 的通配符），不区分大小写。只在服务端汇总用，不映射成匿名 HTTP。
    public async ValueTask<IReadOnlyList<TenantDescriptor>> ListAsync(string? nameContains, int offset, int limit, CancellationToken cancellationToken = default)
    {
        EnsureActive();
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaxListLimit);
        if (nameContains is { Length: > 200 } || nameContains?.Any(char.IsControl) == true) throw Invalid(PlatformErrors.OutOfRange, "#/name");
        await using var session = await data.OpenAsync<TenancyDbContext>(cancellationToken).ConfigureAwait(false);
        var query = session.Context.Tenants.AsNoTracking();
        if (!string.IsNullOrEmpty(nameContains)) query = query.Where(x => EF.Functions.ILike(x.Name, "%" + EscapeLike(nameContains) + "%", "\\"));
        var rows = await query.OrderBy(x => x.Name).ThenBy(x => x.Code).Skip(offset).Take(limit)
            .Select(row => new { Row = row, Revision = EF.Property<uint>(row, KunDataConventions.RowVersionPropertyName) }).ToListAsync(cancellationToken).ConfigureAwait(false);
        EnsureActive(); return [.. rows.Select(result => Describe(result.Row) with { Revision = result.Revision })];
    }
    internal const int MaxListLimit = 500;
    private static string EscapeLike(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
    // 仅供已授权控制面/生命周期接线；不发布未经权限检查的 HTTP 写入入口。
    internal async Task<TenantDescriptor> CreateAsync(CreateTenant request, CancellationToken ct)
    {
        EnsureActive(); ArgumentNullException.ThrowIfNull(request); ValidateCode(request.Code); ValidateName(request.Name);
        if (request.Isolation != TenantIsolation.Row) throw Error(PlatformErrors.InputInvalid);
        if (tenant.TenantId is not null) throw Error(PlatformErrors.AuthzDenied);
        var row = new TenantRow { Code = request.Code, Name = request.Name, Quotas = TenantQuotaRules.Serialize(request.Quotas) };
        using var scope = tenant.BeginScope(row.Id);
        await using var session = await data.OpenAsync<TenancyDbContext>(ct).ConfigureAwait(false);
        await using var transaction = await session.Context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        using var origin = EventEnvelopeScope.Begin(new EventOrigin("qian.tenancy", EventEnvelopeScope.Current?.Actor ?? EventActor.Service("qian.tenancy")));
        var created = new TenantChange(TenancyEvents.Created, row); row.Raise(created);
        session.Context.Tenants.Add(row);
        try { await TenantChange.Save(session, created, ct).ConfigureAwait(false); }
        catch (DbUpdateException error) when (error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        { throw Error(PlatformErrors.Conflict); }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return Describe(row) with { Revision = session.Context.Entry(row).Property<uint>(KunDataConventions.RowVersionPropertyName).CurrentValue };
    }
    internal async Task<TenantDescriptor> UpdateAsync(Guid id, UpdateTenant request, CancellationToken ct)
    {
        EnsureActive(); ArgumentNullException.ThrowIfNull(request); ValidateName(request.Name);
        await using var session = await data.OpenAsync<TenancyDbContext>(ct).ConfigureAwait(false);
        var row = await session.Context.Tenants.SingleOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false) ?? throw Error(PlatformErrors.NotFound);
        if (request.ExpectedRevision != session.Context.Entry(row).Property<uint>(KunDataConventions.RowVersionPropertyName).CurrentValue) throw Error(PlatformErrors.PreconditionFailed);
        row.Name = request.Name;
        if (request.Quotas is not null) row.Quotas = TenantQuotaRules.Serialize(request.Quotas);
        try { await session.SaveChangesAsync(ct).ConfigureAwait(false); }
        catch (DbUpdateConcurrencyException) { throw Error(PlatformErrors.PreconditionFailed); }
        return Describe(row) with { Revision = session.Context.Entry(row).Property<uint>(KunDataConventions.RowVersionPropertyName).CurrentValue };
    }
    internal static TenantDescriptor Describe(TenantRow row) => new(row.Id, row.Code, row.Name,
        row.Isolation == "row" ? TenantIsolation.Row : throw new InvalidOperationException("未装配此隔离策略。"),
        row.Status switch
        {
            "pending" => TenantStatus.Pending,
            "trial" => TenantStatus.Trial,
            "active" => TenantStatus.Active,
            "grace" => TenantStatus.Grace,
            "suspended" => TenantStatus.Suspended,
            _ => throw new InvalidOperationException("未知租户状态。")
        });
    internal static void ValidateCode(string code)
    {
        if (string.IsNullOrEmpty(code)) throw Invalid(PlatformErrors.Required, "#/code");
        if (code.Length > 64) throw Invalid(PlatformErrors.OutOfRange, "#/code");
        if (code.Any(c => !(c is >= 'a' and <= 'z' or >= '0' and <= '9'))) throw Invalid(PlatformErrors.PatternMismatch, "#/code");
    }
    internal static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw Invalid(PlatformErrors.Required, "#/name");
        if (name.Length > 200) throw Invalid(PlatformErrors.OutOfRange, "#/name");
        if (name.Any(char.IsControl)) throw Invalid(PlatformErrors.PatternMismatch, "#/name");
    }
    private static ErrorException Invalid(ErrorCode code, string pointer) => new(new Error(PlatformErrors.InputInvalid) { Errors = [new FieldError(code, pointer)] });
    private static ErrorException Error(ErrorCode code) => new(new Error(code));
}
