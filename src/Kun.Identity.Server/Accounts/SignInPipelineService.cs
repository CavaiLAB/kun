using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Kun.Tenancy;
using Microsoft.EntityFrameworkCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Kun.Identity.Server;

internal sealed partial class SignInPipelineService : ISignInPipeline
{
    private readonly IdentityAccountContext _context;
    private readonly SessionCenterService _sessions;
    private readonly AccountCredentials _credentials;
    private readonly AccountService _accounts;
    private readonly ScopedConnectorRegistry _registry;

    internal SignInPipelineService(IdentityAccountContext context, SessionCenterService sessions, AccountCredentials credentials, AccountService accounts, ScopedConnectorRegistry registry)
    {
        _context = context;
        _sessions = sessions;
        _credentials = credentials;
        _accounts = accounts;
        _registry = registry;
        _factors.Seed(new PasswordFactor(this));
        SeedCodeFactors();
        SeedWechatFactor();
    }

    /// <summary>认证因子注册表：内置 password，其他因子由对应组件注册。</summary>
    internal IAuthenticatorFactorRegistry Factors => _factors;

    private static readonly Regex DeviceTypePattern = new(@"\A[a-z][a-z0-9_-]{0,15}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private readonly FactorRegistry _factors = new();

    // ---- 审计 ----

    // 一次流水线调用对应的审计骨架；标识只留类型与掩码，不留原值。
    internal sealed record AuditSubject(string Stage, string? ClientId, string? Method, string? IdentifierKind, string? IdentifierMasked, LoginContext Context);

    internal static string? Truncate(string? value, int max) => value is null ? null : value.Length <= max ? value : value[..max];

    internal static LoginAuditRow NewAudit(AuditSubject subject, string outcome, string? reason, DateTimeOffset now,
        Guid? personId = null, Guid? membershipId = null, Guid? tenantId = null, Guid? sid = null) => new()
        {
            Id = Guid.CreateVersion7(now),
            OccurredAt = now,
            Stage = subject.Stage,
            Outcome = outcome,
            Reason = reason,
            PersonId = personId,
            MembershipId = membershipId,
            TenantId = tenantId?.ToString("D"),
            IdentifierKind = subject.IdentifierKind,
            IdentifierMasked = subject.IdentifierMasked,
            ClientId = Truncate(subject.ClientId, 100),
            Method = Truncate(subject.Method, 64),
            RemoteAddress = Truncate(subject.Context.RemoteAddress, 64),
            UserAgent = Truncate(subject.Context.UserAgent, 256),
            SessionHash = sid is null ? null : IdentityAccountContext.SidHash(sid.Value),
            TraceId = Activity.Current?.TraceId.ToString()
        };

    internal async Task WriteAuditAsync(LoginAuditRow row, CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        session.Context.LoginAudits.Add(row);
        await session.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    // 失败也写且仅写一条审计；返回给调用方的错误不区分账号不存在与密码错误。
    internal async ValueTask<SignInResult> RejectAsync(AuditSubject subject, Error error, string reason, Guid? personId, CancellationToken ct, TimeSpan? retryAfter = null, Guid? tenantId = null)
    {
        await WriteAuditAsync(NewAudit(subject, "failure", reason, _context.Now, personId, tenantId: tenantId), ct).ConfigureAwait(false);
        return SignInResult.Failure(error, retryAfter);
    }

    internal static Error Field(ErrorCode code, string pointer) => new(PlatformErrors.InputInvalid) { Errors = [new FieldError(code, pointer)] };

    // ---- 登录 ----

    private const string PlatformLogin = "platform_login";

    public async ValueTask<SignInResult> SignInAsync(LoginInput input, LoginContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        context ??= new LoginContext();
        if (input.PlatformLogin && (input.TenantId.HasValue || input.ConnectorId is not null ||
            (input.FactorId ?? AccountCredentials.PasswordFactorId) != AccountCredentials.PasswordFactorId))
            return await RejectAsync(new AuditSubject("authenticate", input.ClientId, null, null, null, context),
                Field(PlatformErrors.ValueNotAllowed, "#/platform_login"), "invalid_request", null, cancellationToken).ConfigureAwait(false);
        // 连接器登录：外部断言已由统一回调校验并确认了绑定，这里只兑换服务端发出的一次性连接器票据（S1-IDP-007）。
        if (input.ConnectorId is not null) return await SignInWithConnectorAsync(input, context, cancellationToken).ConfigureAwait(false);
        var (kind, masked) = IdentifierRules.MaskInput(input.Identifier, _context.AccountOptions.DefaultPhoneCountryCode);
        var subject = new AuditSubject("authenticate", input.ClientId, input.FactorId ?? AccountCredentials.PasswordFactorId, kind, masked, context);
        var first = await AuthenticateFirstFactorAsync(input, subject, cancellationToken).ConfigureAwait(false);
        if (first.Failure is { } failure) return failure;
        var (person, client, verified) = (first.Person!, first.Client!, first.Verified!);
        var amr = verified.Amr.Count == 0 ? [AccountCredentials.PasswordAmr] : verified.Amr.ToArray();
        // 认证所依据的身份修订取查找账号时读到的值（早于凭据验证）：此后修订一变，建立会话或兑现票据时就要求重新认证。
        var state = new AuthState(person.Id, client.Application.ClientId!, DeviceTypeOf(client, context), amr, verified.Acr, _context.Now, person.IdentityRevision);
        // 显式运营入口不借用企业会话，无成员或成员被停用时仍可按独立的平台资格登录。
        if (input.PlatformLogin && !person.PlatformAccess)
            return await RejectAsync(subject, new Error(IdentityErrors.NoAvailableTenant), "no_platform_access", person.Id, cancellationToken).ConfigureAwait(false);
        var activePwd = _context.SystemSettings.ActiveCached()?.PasswordPolicy;
        var passwordExpired = activePwd is { PeriodicUpdateEnabled: true, UpdateCycleDays: > 0 } &&
            (input.FactorId ?? AccountCredentials.PasswordFactorId) == AccountCredentials.PasswordFactorId &&
            person.PasswordChangedAt is { } changedAt &&
            (_context.Now - changedAt) >= TimeSpan.FromDays(activePwd.UpdateCycleDays);
        if (person.MustChangePassword || passwordExpired)
            return await IssueAsync(subject, state, LoginTicketRow.PasswordChangePurpose, input.TenantId, [], null, input.PlatformLogin ? PlatformLogin : null, cancellationToken).ConfigureAwait(false);
        if (input.PlatformLogin) return await EnterPlatformAsync(subject, state, cancellationToken).ConfigureAwait(false);
        return await ContinueAsync(subject, state, input.TenantId, null, null, false, cancellationToken).ConfigureAwait(false);
    }

    internal sealed record FirstFactor(SignInResult? Failure, PersonRow? Person = null, IdentityClientRegistration? Client = null, AuthenticationResult? Verified = null);

    // 第一因子：客户端、验证码、账号查找、限流（占位在先、验证在后）、凭据、账号状态与第二因子登记。失败各写一条审计；成功不写，由调用方在
    // 本次调用的最终结果上写（登录建立会话或签发票据，确认绑定记一条「已验证」）。
    internal async Task<FirstFactor> AuthenticateFirstFactorAsync(LoginInput input, AuditSubject subject, CancellationToken cancellationToken)
    {
        var factor = _factors.Find(input.FactorId ?? AccountCredentials.PasswordFactorId);
        if (factor is null)
            return new(await RejectAsync(subject, Field(PlatformErrors.ValueNotAllowed, "#/factor_id"), "method_unsupported", null, cancellationToken).ConfigureAwait(false));
        if (FindClient(input.ClientId) is not { } client)
            return new(await RejectAsync(subject, Field(PlatformErrors.ValueNotAllowed, "#/client_id"), "client_unknown", null, cancellationToken).ConfigureAwait(false));
        if (input.Proof is null)
            return new(await RejectAsync(subject, Field(PlatformErrors.Required, "#/proof"), "invalid_request", null, cancellationToken).ConfigureAwait(false));
        var active = await _context.SystemSettings.ActiveAsync(cancellationToken).ConfigureAwait(false);
        if (active is { LoginPolicy: { IpWhitelistEnabled: true, IpWhitelist: { Count: > 0 } allowedIps } } &&
            !SystemSettingsDocument.AllowsIp(allowedIps, subject.Context.RemoteAddress))
        {
            return new(await RejectAsync(subject, new Error(PlatformErrors.AuthzDenied), "ip_not_whitelisted", null, cancellationToken).ConfigureAwait(false));
        }
        var login = _context.AccountOptions.Login;
        var captchaMode = active is { LoginPolicy: { } dynLogin }
            ? (!dynLogin.EnableCaptcha ? CaptchaMode.Off : dynLogin.CaptchaTrigger == "always" ? CaptchaMode.Always : CaptchaMode.AfterFailures)
            : login.Captcha;
        var captchaThreshold = active is { LoginPolicy: { MaxFailedAttempts: > 0 } dl }
            ? Math.Min(login.CaptchaAfterFailures, dl.MaxFailedAttempts)
            : login.CaptchaAfterFailures;
        // 「每次都要求」的验证码对存在与不存在的账号一视同仁，先于账号查找校验。
        if (captchaMode == CaptchaMode.Always && await CheckCaptchaAsync(input, subject, null, cancellationToken).ConfigureAwait(false) is { } captchaFailure) return new(captchaFailure);
        var classified = IdentifierRules.Classify(input.Identifier, _context.AccountOptions.DefaultPhoneCountryCode);
        var person = classified is null ? null : await FindForLoginAsync(classified.Value.Kind, classified.Value.Value, cancellationToken).ConfigureAwait(false);
        if (person is null)
        {
            // 账号不存在也做一次等价成本的哈希，响应时间不泄露账号是否存在。
            if (factor.Descriptor.Id == AccountCredentials.PasswordFactorId) { using var secret = PasswordSecret.From(input.Proof); _context.Hasher.BurnDummy(secret.Bytes); }
            return new(await RejectAsync(subject, new Error(IdentityErrors.InvalidCredentials), "unknown_account", null, cancellationToken).ConfigureAwait(false));
        }
        var now = _context.Now;
        if (captchaMode == CaptchaMode.AfterFailures && _credentials.RecentFailures(person, now) >= captchaThreshold &&
            await CheckCaptchaAsync(input, subject, person.Id, cancellationToken).ConfigureAwait(false) is { } afterFailures) return new(afterFailures);
        // 先占用一次尝试再验证：并发猜测不会在计数落库前各自验证一遍。
        var correlation = Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");
        var outcome = await _credentials.VerifyWithThrottleAsync(person.Id, async token =>
        {
            var factorContext = new AuthenticationFactorContext(person.Id, client.Application.ClientId!, input.TenantId, correlation);
            return await factor.VerifyAsync(input.Proof, factorContext, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        if (outcome.Locked)
            return new(await RejectAsync(subject, new Error(IdentityErrors.AccountLocked), outcome.JustLocked ? "locked_now" : "locked", person.Id, cancellationToken, outcome.RetryAfter).ConfigureAwait(false));
        if (outcome.Result is not { Succeeded: true } verified)
            return new(await RejectAsync(subject, outcome.Result?.Error ?? new Error(IdentityErrors.InvalidCredentials), "bad_credentials", person.Id, cancellationToken).ConfigureAwait(false));
        // 凭据正确之后才暴露账号状态。
        if (person.Status != AccountStatuses.Active)
            return new(await RejectAsync(subject, new Error(IdentityErrors.AccountDisabled), "account_" + person.Status, person.Id, cancellationToken).ConfigureAwait(false));
        // 已登记第二因子的账号一律拒绝：第二因子的挑战与校验步骤由认证因子任务（S1-IDP-006）接入流水线，在此之前绝不降级成单因子。
        if (HasEnrolledFactors(person))
            return new(await RejectAsync(subject, new Error(IdentityErrors.MfaUnavailable), "mfa_unavailable", person.Id, cancellationToken).ConfigureAwait(false));
        return new(null, person, client, verified);
    }

    public async ValueTask<SignInResult> SelectAsync(TenantSelection selection, LoginContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        context ??= new LoginContext();
        var subject = new AuditSubject("select", null, null, null, null, context);
        var hash = TicketHash(selection.Ticket);
        if (hash is null) return await RejectAsync(subject, new Error(IdentityErrors.LoginTicketInvalid), "ticket_invalid", null, cancellationToken).ConfigureAwait(false);
        var ticket = await PeekTicketAsync(hash, LoginTicketRow.SelectionPurpose, cancellationToken).ConfigureAwait(false);
        if (ticket is null) return await RejectAsync(subject, new Error(IdentityErrors.LoginTicketInvalid), "ticket_invalid", null, cancellationToken).ConfigureAwait(false);
        subject = subject with { ClientId = ticket.ClientId, Method = ticket.FromSession is null ? "selection" : "switch" };
        // 只能在签发时确认过的集合内选；集合外的成员 ID 既可能是篡改，也可能属于别的账号。
        var index = ticket.Choices.ToList().FindIndex(c => c.Membership == selection.MembershipId);
        if (index < 0) return await RejectAsync(subject, Field(PlatformErrors.ValueNotAllowed, "#/membership_id"), "choice_unknown", ticket.PersonId, cancellationToken).ConfigureAwait(false);
        var state = new AuthState(ticket.PersonId, ticket.ClientId, ticket.DeviceType, ticket.Amr, ticket.Acr, ticket.AuthenticatedAt, ticket.Revision);
        return await EstablishAsync(subject with { Stage = ticket.FromSession is null ? "select" : "switch" }, state, ticket.Choices[index], hash, LoginTicketRow.SelectionPurpose, ticket.FromSession, null, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<SignInResult> ChangeInitialPasswordAsync(InitialPasswordChange change, LoginContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        context ??= new LoginContext();
        var subject = new AuditSubject("change_password", null, AccountCredentials.PasswordFactorId, null, null, context);
        var hash = TicketHash(change.Ticket);
        var ticket = hash is null ? null : await PeekTicketAsync(hash, LoginTicketRow.PasswordChangePurpose, cancellationToken).ConfigureAwait(false);
        if (hash is null || ticket is null) return await RejectAsync(subject, new Error(IdentityErrors.LoginTicketInvalid), "ticket_invalid", null, cancellationToken).ConfigureAwait(false);
        subject = subject with { ClientId = ticket.ClientId };
        await _context.SystemSettings.ActiveAsync(cancellationToken).ConfigureAwait(false);
        using var next = PasswordSecret.From(change.NewPassword);
        try { _credentials.CheckPassword(next); }
        catch (ErrorException policy) { return await RejectAsync(subject, policy.Error, "password_policy", ticket.PersonId, cancellationToken).ConfigureAwait(false); }
        var now = _context.Now;
        long revision; string? refused = null;
        try
        {
            using var neutral = _context.TenantScope(null); using var origin = IdentityAccountContext.OpenOrigin(ticket.PersonId);
            await using var session = await _context.OpenAsync(cancellationToken).ConfigureAwait(false);
            var db = session.Context;
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            // 先锁 Person 再消费票据，与重置、认领等「先锁 Person、再动票据」的写入同一顺序。改密与票据消费同事务：票据只能换一次密码，且改密失败不会烧掉票据。
            var row = await IdentityAccountStore.LockPersonAsync(db, ticket.PersonId, cancellationToken).ConfigureAwait(false);
            if (!await ConsumeTicketAsync(db, hash, LoginTicketRow.PasswordChangePurpose, now, cancellationToken).ConfigureAwait(false)) throw IdentityAccountContext.Error(IdentityErrors.LoginTicketInvalid);
            if (row.Status != AccountStatuses.Active) throw IdentityAccountContext.Error(IdentityErrors.AccountDisabled);
            // 票据签发所依据的那次认证之后身份修订变过：按票据失效处理，要求重新登录。
            if (row.IdentityRevision != ticket.Revision) { refused = "identity_changed"; throw IdentityAccountContext.Error(IdentityErrors.LoginTicketInvalid); }
            await _credentials.EnsureNotReusedAsync(db, row, next, cancellationToken).ConfigureAwait(false);
            await _credentials.SetPasswordAsync(db, row, next, false, now, cancellationToken).ConfigureAwait(false);
            row.IdentityRevision++;
            revision = row.IdentityRevision;
            await SessionCenterService.RevokeSessionRowsAsync(db, row.Id, null, null, "password_changed", now, cancellationToken).ConfigureAwait(false);
            await IdentityAccountStore.SaveAsync(session, row, new IdentityPasswordChangedEvent(row.Id, row.IdentityRevision), cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ErrorException failure)
        {
            return await RejectAsync(subject, failure.Error, refused ?? (failure.Error.Code == IdentityErrors.PasswordReused ? "password_reused" : "change_rejected"), ticket.PersonId, cancellationToken).ConfigureAwait(false);
        }
        // 改密之后继续同一登录流程（选择租户或直接建立会话）；认证时刻与方式沿用第一因子，身份修订取这次改密之后的新值。
        var state = new AuthState(ticket.PersonId, ticket.ClientId, ticket.DeviceType, ticket.Amr, ticket.Acr, ticket.AuthenticatedAt, revision);
        // 继续由服务端签发的同一改密流程，改密请求本身不能改变入口。
        if (ticket.Reason == PlatformLogin) return await EnterPlatformAsync(subject, state, cancellationToken).ConfigureAwait(false);
        return await ContinueAsync(subject, state, ticket.TenantFilter, null, "initial_password_changed", false, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<SignInResult> BeginSwitchAsync(AccountSession current, LoginContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(current);
        context ??= new LoginContext();
        var subject = new AuditSubject("switch", current.ClientId, "switch", null, null, context);
        // 切换只是换身份，不提升认证强度：当前会话必须仍然有效。身份修订在校验会话之前读取：整人吊销与递增修订在同一事务里提交，
        // 所以读到修订之后若发生改密、重置之类的变更，要么会话校验已不通过，要么兑现选择票据时修订对不上。
        var revision = await PersonRevisionAsync(current.PersonId, cancellationToken).ConfigureAwait(false);
        var validation = revision is null ? null : await _sessions.ValidateAsync(current.SessionId, current.PersonId, current.MembershipId, cancellationToken).ConfigureAwait(false);
        if (revision is null || validation is null)
            return await RejectAsync(subject, new Error(PlatformErrors.Unauthenticated), "session_invalid", current.PersonId, cancellationToken).ConfigureAwait(false);
        var state = new AuthState(current.PersonId, current.ClientId, current.DeviceType, current.Amr, current.Acr, current.AuthenticatedAt, revision.Value);
        return await ContinueAsync(subject, state, null, current.SessionId, "switch_begin", true, cancellationToken).ConfigureAwait(false);
    }

    private async Task<long?> PersonRevisionAsync(Guid personId, CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        return await session.Context.Persons.AsNoTracking().Where(p => p.Id == personId).Select(p => (long?)p.IdentityRevision).SingleOrDefaultAsync(ct).ConfigureAwait(false);
    }

    internal sealed class PasswordFactor(SignInPipelineService owner) : IAuthenticatorFactor
    {
        public FactorDescriptor Descriptor { get; } = new(AccountCredentials.PasswordFactorId, "密码", AccountCredentials.PasswordAmr, false);

        public Task<AuthenticationChallenge?> BeginAsync(AuthenticationFactorContext context, CancellationToken cancellationToken = default) => Task.FromResult<AuthenticationChallenge?>(null);

        public async Task<AuthenticationResult> VerifyAsync(AuthenticationProof proof, AuthenticationFactorContext context, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(proof); ArgumentNullException.ThrowIfNull(context);
            using var secret = PasswordSecret.From(proof);
            return await owner._credentials.VerifyStoredPasswordAsync(context.PersonId, secret, cancellationToken).ConfigureAwait(false)
                ? new AuthenticationResult(true, null, [AccountCredentials.PasswordAmr], null)
                : new AuthenticationResult(false, new Error(IdentityErrors.InvalidCredentials), [], null);
        }
    }

    private sealed class FactorRegistry : IAuthenticatorFactorRegistry
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, IAuthenticatorFactor> _items = new(StringComparer.Ordinal);

        internal void Seed(IAuthenticatorFactor factor) { lock (_gate) _items[factor.Descriptor.Id] = factor; }

        public IDisposable Register(IAuthenticatorFactor factor)
        {
            ArgumentNullException.ThrowIfNull(factor);
            var id = factor.Descriptor.Id;
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            lock (_gate)
            {
                if (!_items.TryAdd(id, factor))
                    throw IdentityAccountContext.Error(PlatformErrors.RegistrationConflict, new Dictionary<string, string> { ["key"] = id, ["owner"] = "kun.identity" });
            }
            return new Handle(this, id, factor);
        }

        public IAuthenticatorFactor? Find(string id) { lock (_gate) return _items.GetValueOrDefault(id); }

        public IReadOnlyList<FactorDescriptor> List() { lock (_gate) return _items.Values.Select(f => f.Descriptor).OrderBy(d => d.Id, StringComparer.Ordinal).ToArray(); }

        private sealed class Handle(FactorRegistry owner, string id, IAuthenticatorFactor factor) : IDisposable
        {
            private int _disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                lock (owner._gate) { if (owner._items.TryGetValue(id, out var current) && ReferenceEquals(current, factor)) owner._items.Remove(id); }
            }
        }
    }

    private static bool HasEnrolledFactors(PersonRow person) => person.MfaFactors.Trim() is not ("" or "[]" or "null");

    // ---- 账号与客户端查找 ----

    internal IdentityClientRegistration? FindClient(string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return null;
        var catalog = (IdentityClientCatalog?)_context.Plugin.Services.GetService(typeof(IdentityClientCatalog));
        var candidate = catalog?.Find(clientId)
            ?? _context.Options.Clients.SingleOrDefault(c => c.Application.ClientId == clientId);
        return candidate?.Application.Permissions.Contains(Permissions.Endpoints.Authorization) == true ? candidate : null;
    }

    internal static string DeviceTypeOf(IdentityClientRegistration client, LoginContext context) =>
        context.DeviceType is { } requested && DeviceTypePattern.IsMatch(requested) ? requested : client.DeviceType;

    private async Task<PersonRow?> FindForLoginAsync(IdentifierKind kind, string value, CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var name = IdentifierRules.KindName(kind);
        var person = await (from identifier in session.Context.Identifiers.AsNoTracking()
                            join row in session.Context.Persons.AsNoTracking() on identifier.PersonId equals row.Id
                            where identifier.Kind == name && identifier.Value == value && row.Status != AccountStatuses.Purged
                            select row).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        return person;
    }

    // ---- 身份选择与会话建立 ----

    // Revision 是这次认证所依据的 Person 身份修订（不含成员修订）：第一因子取查找账号时的值，改密票据之后取改密后的值，切换取校验会话之前的值，
    // 票据沿用签发时记下的值。建立会话时在 Person 行锁内比对。
    private sealed record AuthState(Guid PersonId, string ClientId, string DeviceType, IReadOnlyList<string> Amr, string? Acr, DateTimeOffset AuthenticatedAt, long Revision);

    private sealed record Resolution(IReadOnlyList<TenantChoice> Choices, bool Blocked);

    // 列出此刻可登录的身份：租户必须 trial / active，成员必须 active；具备平台资格的人另有平台身份。
    // Membership 是租户 RLS 表，所以逐个租户进入作用域读取，从不绕过；租户集合取自 Person 上的登录索引。
    private async Task<Resolution> ResolveChoicesAsync(Guid personId, Guid? tenantFilter, bool switching, CancellationToken ct)
    {
        var allowPlatform = tenantFilter is null && (!_context.Options.SingleEnterprise || switching);
        if (_context.Options.SingleEnterprise)
        {
            var bound = await _context.BoundEnterpriseAsync(ct).ConfigureAwait(false);
            if (tenantFilter.HasValue && tenantFilter != bound) return new Resolution([], false);
            tenantFilter = bound;
        }
        PersonRow person;
        {
            using var neutral = _context.TenantScope(null);
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            person = await session.Context.Persons.AsNoTracking().SingleAsync(p => p.Id == personId, ct).ConfigureAwait(false);
        }
        var choices = new List<TenantChoice>(); var blocked = false;
        foreach (var raw in person.TenantIds)
        {
            if (!Guid.TryParseExact(raw, "D", out var tenantId) || (tenantFilter is { } only && only != tenantId)) continue;
            using var scope = _context.TenantScope(tenantId);
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            var members = await session.Context.Memberships.AsNoTracking().Where(m => m.PersonId == personId && m.Status == AccountStatuses.Active).ToListAsync(ct).ConfigureAwait(false);
            if (members.Count == 0) continue;
            var tenant = await _context.WorkspaceAsync(tenantId, ct, preferSpaceName: true).ConfigureAwait(false);
            if (tenant is null || tenant.Status is not (TenantStatus.Active or TenantStatus.Trial)) { blocked = true; continue; }
            foreach (var member in members)
            {
                var details = await OrgConsoleService.WorkspaceDetailsAsync(session.Context, member.Id, personId, false, ct).ConfigureAwait(false);
                choices.Add(new TenantChoice(member.Id, tenantId, tenant.Code, tenant.Name, member.DisplayName, false, member.IsTenantAdministrator)
                {
                    OrganizationName = details.Organization,
                    PositionName = details.Position
                });
            }
        }
        if (person.PlatformAccess && allowPlatform) choices.Add(new TenantChoice(null, null, null, null, person.DisplayName, true, false));
        if (!person.PlatformAccess)
        {
            var pending = await OrgConsoleService.PendingChoicesAsync(_context, personId, tenantFilter, ct).ConfigureAwait(false);
            choices.AddRange(pending.Where(item => !choices.Any(active => !active.Pending && active.TenantId == item.TenantId)));
        }
        return new Resolution(choices, blocked);
    }

    // 第一因子（以及强制改密）通过之后的统一出口：一个身份就直接建立会话，多个身份发 5 分钟选择令牌。
    private async ValueTask<SignInResult> ContinueAsync(AuditSubject subject, AuthState state, Guid? tenantFilter, Guid? switchFrom, string? reason, bool alwaysSelect, CancellationToken ct)
    {
        var resolution = await ResolveChoicesAsync(state.PersonId, tenantFilter, switchFrom.HasValue, ct).ConfigureAwait(false);
        if (resolution.Choices.Count == 0)
            return await RejectAsync(subject, new Error(resolution.Blocked ? IdentityErrors.TenantNotActive : IdentityErrors.NoAvailableTenant),
                resolution.Blocked ? "tenant_not_active" : "no_membership", state.PersonId, ct).ConfigureAwait(false);
        var selectable = resolution.Choices.Where(choice => !choice.Pending).ToArray();
        if (selectable.Length == 0)
        {
            await WriteAuditAsync(NewAudit(subject, "pending_approval", "pending_approval", _context.Now, state.PersonId, tenantId: tenantFilter), ct).ConfigureAwait(false);
            return new SignInResult(false, null, null) { Status = SignInStatus.PendingApproval, Choices = resolution.Choices };
        }
        if (selectable.Length == 1 && !alwaysSelect)
        {
            var only = selectable[0];
            return await EstablishAsync(subject, state, (only.MembershipId, only.TenantId), null, null, null, reason, ct).ConfigureAwait(false);
        }
        return await IssueAsync(subject, state, LoginTicketRow.SelectionPurpose, tenantFilter, resolution.Choices, switchFrom, reason, ct).ConfigureAwait(false);
    }

    private static string ChoiceKey(TenantChoice choice) => choice.IsPlatform ? "p" : $"m:{choice.MembershipId:D}:{choice.TenantId:D}";

    // 签发一次性票据并写同一事务的审计；库里只存令牌的 SHA-256。
    private async ValueTask<SignInResult> IssueAsync(AuditSubject subject, AuthState state, string purpose, Guid? tenantFilter, IReadOnlyList<TenantChoice> choices,
        Guid? fromSession, string? reason, CancellationToken ct)
    {
        var now = _context.Now; var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var lifetime = purpose == LoginTicketRow.SelectionPurpose ? _context.AccountOptions.Login.SelectionLifetime : _context.AccountOptions.Login.ChangeTicketLifetime;
        var expires = now + lifetime;
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        session.Context.LoginTickets.Add(new LoginTicketRow
        {
            TokenHash = SHA256.HashData(Encoding.ASCII.GetBytes(token)),
            Purpose = purpose,
            PersonId = state.PersonId,
            ClientId = state.ClientId,
            DeviceType = state.DeviceType,
            TenantId = tenantFilter?.ToString("D"),
            Choices = [.. choices.Where(choice => !choice.Pending).Select(ChoiceKey)],
            FromSessionId = fromSession,
            Reason = reason,
            Amr = [.. state.Amr],
            Acr = state.Acr,
            AuthenticatedAt = state.AuthenticatedAt,
            PersonRevision = state.Revision,
            RemoteAddress = Truncate(subject.Context.RemoteAddress, 64),
            UserAgent = Truncate(subject.Context.UserAgent, 256),
            CreatedAt = now,
            ExpiresAt = expires
        });
        session.Context.LoginAudits.Add(NewAudit(subject with { ClientId = state.ClientId }, purpose == LoginTicketRow.SelectionPurpose ? "selection_required" : "password_change_required", reason, now, state.PersonId));
        await session.SaveChangesAsync(ct).ConfigureAwait(false);
        var ticket = new LoginTicket(purpose == LoginTicketRow.SelectionPurpose ? LoginTicketPurpose.Selection : LoginTicketPurpose.PasswordChange, token, expires);
        return purpose == LoginTicketRow.SelectionPurpose ? SignInResult.SelectionRequired(ticket, choices) : SignInResult.PasswordChangeRequired(ticket);
    }

    private ValueTask<SignInResult> EnterPlatformAsync(AuditSubject subject, AuthState state, CancellationToken ct) =>
        EstablishAsync(subject, state, (null, null), null, null, null, PlatformLogin, ct, explicitPlatform: true);

    // 建立账号会话。所有写入（票据消费、会话、审计、登录事件、切换时的旧会话吊销）在同一事务、
    // 目标租户的作用域内完成：事件按所属租户入 Outbox，任何一步失败都整体回滚，票据不会被烧掉。
    private async ValueTask<SignInResult> EstablishAsync(AuditSubject subject, AuthState state, (Guid? Membership, Guid? Tenant) pick, byte[]? ticketHash, string? ticketPurpose,
        Guid? replaceSession, string? reason, CancellationToken ct, bool explicitPlatform = false)
    {
        var now = _context.Now;
        subject = subject with { ClientId = state.ClientId };
        string? refused = null;
        try
        {
            using var scope = _context.TenantScope(pick.Tenant); using var origin = IdentityAccountContext.OpenOrigin(state.PersonId);
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            var db = session.Context;
            await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            // 先锁 Person 再消费票据，与改密、重置、认领、解除外部身份绑定这些「先锁 Person、再动票据与会话」的写入同一顺序；
            // 从这里到提交，这个人的凭据与身份修订都不会再变。
            var person = await IdentityAccountStore.LockPersonAsync(db, state.PersonId, ct).ConfigureAwait(false);
            if (ticketHash is not null && !await ConsumeTicketAsync(db, ticketHash, ticketPurpose!, now, ct).ConfigureAwait(false)) throw IdentityAccountContext.Error(IdentityErrors.LoginTicketInvalid);
            if (person.Status != AccountStatuses.Active) throw IdentityAccountContext.Error(IdentityErrors.AccountDisabled);
            // 认证所依据的身份修订已经变了（认证之后改过密码、被重置或认领、换过标识、解除过外部身份绑定等）：按票据失效处理，要求重新认证。
            if (person.IdentityRevision != state.Revision) { refused = "identity_changed"; throw IdentityAccountContext.Error(IdentityErrors.LoginTicketInvalid); }
            MembershipRow? member = null;
            if (pick.Membership is { } membershipId)
            {
                member = await db.Memberships.AsNoTracking().SingleOrDefaultAsync(m => m.Id == membershipId && m.PersonId == person.Id, ct).ConfigureAwait(false);
                if (member is null || member.Status != AccountStatuses.Active) throw IdentityAccountContext.Error(IdentityErrors.NoAvailableTenant);
                var tenant = await _context.WorkspaceAsync(pick.Tenant!.Value, ct).ConfigureAwait(false);
                if (tenant is null || tenant.Status is not (TenantStatus.Active or TenantStatus.Trial)) throw IdentityAccountContext.Error(IdentityErrors.TenantNotActive);
            }
            else if (!person.PlatformAccess || _context.Options.SingleEnterprise && !replaceSession.HasValue && !explicitPlatform)
                throw IdentityAccountContext.Error(IdentityErrors.NoAvailableTenant);
            // 令牌里的 identity_revision 是 Person 修订与成员修订之和：任何一侧变化都使旧令牌失效。
            var revision = person.IdentityRevision + (member?.IdentityRevision ?? 0);
            var sid = Guid.NewGuid();
            // 绝对寿命从最初认证时刻算起：切换租户不会延长登录。
            var sessionLifetime = _context.SystemSettings.ActiveCached() is { LoginPolicy: { SessionTimeoutMinutes: > 0 } dynSession }
                ? TimeSpan.FromMinutes(dynSession.SessionTimeoutMinutes)
                : _context.AccountOptions.Session.AbsoluteLifetime;
            var expires = state.AuthenticatedAt + sessionLifetime;
            if (expires <= now) throw IdentityAccountContext.Error(IdentityErrors.LoginTicketInvalid);
            db.Sessions.Add(new SessionRow
            {
                Id = sid,
                PersonId = person.Id,
                MembershipId = member?.Id,
                TenantId = pick.Tenant?.ToString("D"),
                ClientId = state.ClientId,
                DeviceType = state.DeviceType,
                Amr = [.. state.Amr],
                Acr = state.Acr,
                IdentityRevision = revision,
                RemoteAddress = Truncate(subject.Context.RemoteAddress, 64),
                UserAgent = Truncate(subject.Context.UserAgent, 256),
                CreatedAt = now,
                AuthenticatedAt = state.AuthenticatedAt,
                LastSeenAt = now,
                AbsoluteExpiresAt = expires
            });
            person.LastLoginAt = now;
            // 切换租户以发起切换的会话为依据：它必须仍然有效（没有登出、被强制下线或被挤下线），与新会话同事务吊销；已失效就按票据失效处理。
            if (replaceSession is { } old && await SessionCenterService.RevokeSessionRowsAsync(db, person.Id, old, null, "switch", now, ct).ConfigureAwait(false) != 1)
            {
                refused = "session_invalid";
                throw IdentityAccountContext.Error(IdentityErrors.LoginTicketInvalid);
            }
            // 并发上限与单端模式：踢人和建会话在同一事务里，Person 行已锁，同一人的并发登录串行，上限不会被击穿。
            var evicted = await _sessions.EvictForNewSessionAsync(db, person.Id, state.DeviceType, now, ct).ConfigureAwait(false);
            db.LoginAudits.Add(NewAudit(subject, "success", reason, now, person.Id, member?.Id, pick.Tenant, sid));
            await IdentityAccountStore.SaveAsync(session, person, new IdentityLoginEvent(person.Id, revision, sid, state.ClientId, [.. state.Amr], member?.Id), ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            // 提交之后才登记索引并唤醒旁路处理（被踢与被切换的会话）；索引不可用不影响登录。
            await _context.SessionIndex.TrackAsync(person.Id, sid, expires, ct).ConfigureAwait(false);
            if (evicted > 0 || replaceSession is not null) _context.SessionSignal.Notify();
            return SignInResult.Authenticated(new AccountSession(person.Id, pick.Tenant, member?.Id, sid, revision, [.. state.Amr], state.Acr, state.AuthenticatedAt, expires, state.ClientId, state.DeviceType));
        }
        catch (ErrorException failure)
        {
            var code = failure.Error.Code;
            return await RejectAsync(subject, failure.Error, refused ?? (code == IdentityErrors.LoginTicketInvalid ? "ticket_invalid" : code == IdentityErrors.TenantNotActive ? "tenant_not_active" : code == IdentityErrors.AccountDisabled ? "account_disabled" : "no_membership"),
                state.PersonId, ct).ConfigureAwait(false);
        }
    }

    // ---- 票据 ----

    private sealed record TicketState(string ClientId, string DeviceType, Guid PersonId, Guid? TenantFilter, IReadOnlyList<(Guid? Membership, Guid? Tenant)> Choices,
        Guid? FromSession, IReadOnlyList<string> Amr, string? Acr, DateTimeOffset AuthenticatedAt, long Revision, string? Reason = null);

    internal static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // 令牌是 43 个 base64url 字符；格式不对的输入不进数据库。
    internal static byte[]? TicketHash(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length is < 32 or > 64) return null;
        foreach (var c in token) if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return null;
        return SHA256.HashData(Encoding.ASCII.GetBytes(token));
    }

    private async Task<TicketState?> PeekTicketAsync(byte[] hash, string purpose, CancellationToken ct)
    {
        var now = _context.Now;
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        // 没有记下身份修订的票据（加列之前签发的）一律不兑换。
        var row = await session.Context.LoginTickets.AsNoTracking()
            .SingleOrDefaultAsync(t => t.TokenHash == hash && t.Purpose == purpose && t.ConsumedAt == null && t.ExpiresAt > now && t.PersonRevision != null, ct).ConfigureAwait(false);
        if (row is null) return null;
        var choices = new List<(Guid? Membership, Guid? Tenant)>();
        foreach (var item in row.Choices)
        {
            if (item == "p") { choices.Add((null, null)); continue; }
            var parts = item.Split(':');
            if (parts.Length == 3 && parts[0] == "m" && Guid.TryParseExact(parts[1], "D", out var membership) && Guid.TryParseExact(parts[2], "D", out var tenant)) choices.Add((membership, tenant));
        }
        return new TicketState(row.ClientId, row.DeviceType, row.PersonId, Guid.TryParseExact(row.TenantId, "D", out var filter) ? filter : null, choices, row.FromSessionId,
            row.Amr, row.Acr, row.AuthenticatedAt, row.PersonRevision!.Value, row.Reason);
    }

    private static async Task<bool> ConsumeTicketAsync(IdentityDbContext db, byte[] hash, string purpose, DateTimeOffset now, CancellationToken ct) =>
        await IdentitySql.ExecuteAsync(db, $"UPDATE {IdentitySql.Tickets} SET consumed_at = @now WHERE token_hash = @hash AND purpose = @purpose AND consumed_at IS NULL AND expires_at > @now", ct,
            ("now", now), ("hash", hash), ("purpose", purpose)).ConfigureAwait(false) == 1;

    // SignInAsync 的连接器分支：只认服务端刚发的连接器票据，兑换与会话建立同一事务（票据只能用一次）。
    // 连接器登录不要求修改初始密码（这次没用密码）；登记了第二因子的账号与密码登录一样拒绝，不降级成单因子。
    private async ValueTask<SignInResult> SignInWithConnectorAsync(LoginInput input, LoginContext context, CancellationToken ct)
    {
        var subject = new AuditSubject("authenticate", input.ClientId, "connector:" + Truncate(input.ConnectorId, 48), null, null, context);
        if (FindClient(input.ClientId) is null) return await RejectAsync(subject, Field(PlatformErrors.ValueNotAllowed, "#/client_id"), "client_unknown", null, ct).ConfigureAwait(false);
        // 该租户 scope 下看不见的连接器（未挂载、被过滤或不存在）不是可用的登录方式。
        if (_registry.ConnectorsIn(input.TenantId).Find(input.ConnectorId!) is null)
            return await RejectAsync(subject, Field(PlatformErrors.ValueNotAllowed, "#/connector_id"), "method_unsupported", null, ct).ConfigureAwait(false);
        var token = input.Proof is null ? null : TryAscii(input.Proof.Data.Span);
        var hash = TicketHash(token);
        var ticket = hash is null ? null : await PeekTicketAsync(hash, LoginTicketRow.ConnectorPurpose, ct).ConfigureAwait(false);
        if (hash is null || ticket is null || ticket.ClientId != input.ClientId || ticket.Choices.Count != 1 || ticket.Choices[0].Tenant is not { } tenant || tenant != input.TenantId)
            return await RejectAsync(subject, new Error(IdentityErrors.LoginTicketInvalid), "ticket_invalid", ticket?.PersonId, ct).ConfigureAwait(false);
        PersonRow? person;
        {
            using var neutral = _context.TenantScope(null);
            await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
            person = await session.Context.Persons.AsNoTracking().SingleOrDefaultAsync(p => p.Id == ticket.PersonId, ct).ConfigureAwait(false);
        }
        if (person is null || person.Status != AccountStatuses.Active)
            return await RejectAsync(subject, new Error(IdentityErrors.AccountDisabled), "account_" + (person?.Status ?? "missing"), ticket.PersonId, ct).ConfigureAwait(false);
        if (HasEnrolledFactors(person))
            return await RejectAsync(subject, new Error(IdentityErrors.MfaUnavailable), "mfa_unavailable", person.Id, ct).ConfigureAwait(false);
        var state = new AuthState(ticket.PersonId, ticket.ClientId, ticket.DeviceType, ticket.Amr, ticket.Acr, ticket.AuthenticatedAt, ticket.Revision);
        return await EstablishAsync(subject, state, ticket.Choices[0], hash, LoginTicketRow.ConnectorPurpose, null, ticket.Reason, ct).ConfigureAwait(false);
    }

    private static string? TryAscii(ReadOnlySpan<byte> data)
    {
        foreach (var b in data) if (b is < 0x21 or > 0x7E) return null;
        return Encoding.ASCII.GetString(data);
    }
}
