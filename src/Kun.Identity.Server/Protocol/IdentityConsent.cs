using System.Buffers.Binary;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Kun.Core.MultiTenancy;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using OpenIddict.Abstractions;

namespace Kun.Identity.Server;

/// <summary>
/// 公开客户端的授权确认（RFC 8252 §8.6）。公开客户端存不住密钥，身份服务认不出发起请求的程序，所以它的每一次授权请求都先要人在浏览器里点一次「允许」，
/// 授权端点才签发授权码；浏览器里已经登录也一样，不记住上次的选择。机密客户端不经过这里。
/// <list type="bullet">
/// <item>授权端点调 <see cref="ResolveAsync"/>：这一次请求有人决定过就读走决定（读的同时删掉记录，一个决定只用一次），没有就记一条等待确认的记录，
/// 把人带到确认页 <see cref="IdentityServerOptions.ConsentPath"/>。</item>
/// <item>确认页调 <c>GET /connect/consent?flow=</c> 读要显示的内容，<c>POST /connect/consent</c> 提交决定（JSON、防伪令牌、同源；流程编号在请求体里），
/// 然后回到原来的授权请求：允许则签发，拒绝则由协议库带 <c>access_denied</c> 回到已校验的回调地址。决定只在服务端的记录里，不进任何地址。</item>
/// </list>
/// 记录绑定这一次请求的全部参数与发起它的账号会话、租户、成员（<see cref="ConsentRequestRow.BindingHash"/>）：换一个回调端口、换一个 PKCE challenge 的请求
/// 是另一条记录，沾不到别的请求得到的允许。记录只有发起它的那个会话读得到、决定得了。
/// </summary>
internal static class IdentityConsent
{
    internal const string Prefix = "/connect/consent";

    /// <summary>等人确认的时限：超过了，这次请求按没有同意处理，要从应用重新发起。</summary>
    internal static readonly TimeSpan RequestLifetime = TimeSpan.FromMinutes(5);

    /// <summary>决定之后留给浏览器回到授权请求的时间；过了没用掉，这个决定作废。</summary>
    internal static readonly TimeSpan DecisionLifetime = TimeSpan.FromMinutes(1);

    /// <summary>授权端点对这一次请求的处置：已允许、已拒绝，或者去确认页（<see cref="Page"/>）。<see cref="DecidedAt"/> 是人点下「允许」的时刻。</summary>
    internal readonly record struct Resolution(bool Allowed, bool Denied, string? Page, DateTimeOffset? DecidedAt = null);

    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        // 流程编号放在查询串与请求体里，不放在路径里：框架的路由日志会记下请求路径。
        endpoints.MapGet(Prefix, (Delegate)Read);
        endpoints.MapPost(Prefix, (Delegate)Decide);
    }

    // ---- 授权端点 ----

    /// <param name="http">当前的授权请求。</param>
    /// <param name="options">宿主组合参数（确认页路径）。</param>
    /// <param name="request">协议库已校验过的授权请求。</param>
    /// <param name="principal">授权端点据账号 Cookie 建好的主体（账号、会话、租户、成员）。</param>
    /// <param name="resume">这一次授权请求的同源地址（路径加查询串），确认页决定以后回到它。</param>
    internal static async Task<Resolution> ResolveAsync(HttpContext http, IdentityServerOptions options, OpenIddictRequest request, ClaimsPrincipal principal, string resume)
    {
        // 主体不完整就不签发：协议端点前面已按同样的规则校验过，这里只是兜底。
        if (Holder.From(principal) is not { } holder) return new(false, true, null);
        var binding = Binding(request, holder); var now = Now(http); var ct = http.RequestAborted;
        var db = http.RequestServices.GetRequiredService<IdentityDbContext>();
        using var neutral = http.RequestServices.GetRequiredService<ITenantContext>().BeginScope(null);
        // 读走决定：一条语句里读出并删掉，并发的两个相同请求至多一个拿得到。
        var decided = await IdentitySql.QueryAsync(db, $"DELETE FROM {IdentitySql.ConsentRequests} WHERE binding_hash = @binding AND status <> '{ConsentRequestRow.Pending}' AND expires_at > @now RETURNING status, decided_at",
            row => (Status: row.GetString(0), DecidedAt: row.IsDBNull(1) ? (DateTimeOffset?)null : row.GetFieldValue<DateTimeOffset>(1)), ct, ("binding", binding), ("now", now)).ConfigureAwait(false);
        if (decided.Count == 1) return decided[0].Status == ConsentRequestRow.Allowed ? new(true, false, null, decided[0].DecidedAt) : new(false, true, null);
        // 没有决定：记一条等待确认的记录（同一次请求再来一遍就换一个流程编号、重新计时），顺手清掉过期的。
        var flow = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        await IdentitySql.ExecuteAsync(db, $"DELETE FROM {IdentitySql.ConsentRequests} WHERE expires_at <= @now", ct, ("now", now)).ConfigureAwait(false);
        await IdentitySql.ExecuteAsync(db, $"""
            INSERT INTO {IdentitySql.ConsentRequests} (binding_hash, flow_hash, client_id, redirect_uri, subject, session_id, tenant_id, membership_id, status, created_at, expires_at)
            VALUES (@binding, @flow, @client, @redirect, @subject, @session, @tenant, @membership, '{ConsentRequestRow.Pending}', @now, @expires)
            ON CONFLICT (binding_hash) DO UPDATE SET flow_hash = EXCLUDED.flow_hash, status = EXCLUDED.status, created_at = EXCLUDED.created_at, expires_at = EXCLUDED.expires_at, decided_at = NULL
            """, ct, ("binding", binding), ("flow", Hash(flow)), ("client", request.ClientId!), ("redirect", request.RedirectUri ?? ""), ("subject", holder.Subject),
            ("session", holder.Session), ("tenant", holder.Tenant), ("membership", holder.Membership), ("now", now), ("expires", now + RequestLifetime)).ConfigureAwait(false);
        return new(false, false, options.ConsentPath + "?flow=" + flow + "&return_url=" + Uri.EscapeDataString(resume));
    }

    // ---- 确认页用的两个接口 ----

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record DecisionBody([property: JsonPropertyName("flow")] string? Flow, [property: JsonPropertyName("decision")] string? Decision);

    private sealed record ClientView([property: JsonPropertyName("id")] string Id, [property: JsonPropertyName("name")] string Name);
    private sealed record AccountView([property: JsonPropertyName("display_name")] string? DisplayName);
    private sealed record TenantView([property: JsonPropertyName("id")] string Id, [property: JsonPropertyName("name")] string? Name);
    private sealed record RedirectView([property: JsonPropertyName("host")] string Host, [property: JsonPropertyName("loopback")] bool Loopback);
    private sealed record ConsentView(
        [property: JsonPropertyName("client")] ClientView Client, [property: JsonPropertyName("account")] AccountView Account,
        [property: JsonPropertyName("tenant")] TenantView? Tenant, [property: JsonPropertyName("platform")] bool Platform,
        [property: JsonPropertyName("redirect")] RedirectView? Redirect, [property: JsonPropertyName("expires_at")] DateTimeOffset ExpiresAt,
        [property: JsonPropertyName("tenant_name")] string? TenantName, [property: JsonPropertyName("organization_name")] string? OrganizationName,
        [property: JsonPropertyName("position_name")] string? PositionName, [property: JsonPropertyName("email")] string? Email);

    // 读这一次请求要显示的内容。客户端的名字取宿主登记的显示名，账号与租户取当前会话的事实；请求里自报的任何文字都不显示。
    private static async Task<IResult> Read(HttpContext http)
    {
        if (http.Request.Query["flow"] is not [{ Length: > 0 } flow]) return IdentityAccountEndpoints.BadInput();
        if (await CurrentAsync(http).ConfigureAwait(false) is not { } current) return KunResults.Error(new Error(PlatformErrors.Unauthenticated));
        var options = http.RequestServices.GetRequiredService<IdentityServerOptions>();
        var db = http.RequestServices.GetRequiredService<IdentityDbContext>(); var now = Now(http);
        using var neutral = http.RequestServices.GetRequiredService<ITenantContext>().BeginScope(null);
        var hash = Hash(flow);
        var row = await db.ConsentRequests.AsNoTracking().SingleOrDefaultAsync(r => r.FlowHash == hash && r.Status == ConsentRequestRow.Pending && r.ExpiresAt > now &&
            r.SessionId == current.Holder.Session && r.Subject == current.Holder.Subject, http.RequestAborted).ConfigureAwait(false);
        // 没有、过期、已经决定过、不是这个会话发起的：一律 404，互相不可区分。
        var resolvedClient = http.RequestServices.GetService<IdentityClientCatalog>()?.Find(row?.ClientId)
            ?? options.Clients.SingleOrDefault(c => c.Application.ClientId == row?.ClientId);
        if (row is null || resolvedClient is not { } client) return KunResults.Error(new Error(PlatformErrors.NotFound));
        string? tenantName = null;
        if (row.TenantId is not null && Guid.TryParseExact(row.TenantId, "D", out var tenantId) && http.RequestServices.GetRequiredService<IdentityAccountGate>().Service is { } accounts)
            tenantName = await accounts.TenantNameAsync(tenantId, http.RequestAborted).ConfigureAwait(false);
        (string? Organization, string? Position, string? Email) details = default;
        if (current.Holder.Membership is { } membership && Guid.TryParse(row.TenantId, out var workspace) &&
            Guid.TryParse(current.Holder.Subject, out var personId) &&
            http.RequestServices.GetRequiredService<IdentityAccountGate>().Service is { } service)
            details = await service.OrgConsole.WorkspaceDetailsAsync(workspace, membership, personId, http.RequestAborted).ConfigureAwait(false);
        var redirect = Uri.TryCreate(row.RedirectUri, UriKind.Absolute, out var uri)
            ? new RedirectView(uri.Authority, uri.Scheme == Uri.UriSchemeHttp && uri.Host is "127.0.0.1" or "[::1]") : null;
        return Results.Json(new ConsentView(new ClientView(row.ClientId, client.Application.DisplayName is { Length: > 0 } name ? name : row.ClientId),
            new AccountView(current.DisplayName), row.TenantId is null ? null : new TenantView(row.TenantId, tenantName), row.TenantId is null, redirect, row.ExpiresAt, tenantName, details.Organization, details.Position, details.Email),
            IdentityAccountEndpoints.JsonOptions);
    }

    // 提交决定。只把等待确认的记录改成允许或拒绝并留一条审计；签发与回跳都由随后回到的授权端点做。
    private static async Task<IResult> Decide(HttpContext http)
    {
        if (await IdentityAccountEndpoints.Guard(http).ConfigureAwait(false) is { } rejected) return rejected;
        var body = await IdentityAccountEndpoints.Read<DecisionBody>(http).ConfigureAwait(false);
        var status = body?.Decision switch { "allow" => ConsentRequestRow.Allowed, "deny" => ConsentRequestRow.Denied, _ => null };
        if (status is null || body!.Flow is not { Length: > 0 } flow) return IdentityAccountEndpoints.BadInput();
        if (await CurrentAsync(http).ConfigureAwait(false) is not { } current) return KunResults.Error(new Error(PlatformErrors.Unauthenticated));
        var db = http.RequestServices.GetRequiredService<IdentityDbContext>(); var now = Now(http); var ct = http.RequestAborted;
        using var neutral = http.RequestServices.GetRequiredService<ITenantContext>().BeginScope(null);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        // 条件更新：只有还在等待、没过期、而且是这个会话发起的记录才改得了；重复提交、过期以后再点，都改不到任何行。
        var decided = await IdentitySql.QueryAsync(db, $"""
            UPDATE {IdentitySql.ConsentRequests} SET status = @status, decided_at = @now, expires_at = LEAST(expires_at, @until)
            WHERE flow_hash = @flow AND status = '{ConsentRequestRow.Pending}' AND expires_at > @now AND session_id = @session AND subject = @subject
            RETURNING client_id
            """, row => row.GetString(0), ct, ("status", status), ("now", now), ("until", now + DecisionLifetime), ("flow", Hash(flow)),
            ("session", current.Holder.Session), ("subject", current.Holder.Subject)).ConfigureAwait(false);
        if (decided.Count != 1) return KunResults.Error(new Error(PlatformErrors.NotFound));
        // 审计沿用登录审计：阶段 consent，结果 allowed / denied；只记客户端、账号、租户、成员与会话的哈希，不记请求参数。
        db.LoginAudits.Add(SignInPipelineService.NewAudit(new SignInPipelineService.AuditSubject("consent", decided[0], null, null, null, IdentityAccountEndpoints.ContextOf(http)),
            status, null, now, Guid.TryParseExact(current.Holder.Subject, "D", out var person) ? person : null, current.Holder.Membership,
            Guid.TryParseExact(current.Holder.Tenant, "D", out var tenant) ? tenant : null, current.Holder.Session));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return Results.Json(new { status }, IdentityAccountEndpoints.JsonOptions);
    }

    // ---- 公共 ----

    /// <summary>发起请求的人：账号、会话与所进的工作空间（平台身份没有租户与成员）。</summary>
    internal sealed record Holder(string Subject, Guid Session, string? Tenant, Guid? Membership)
    {
        internal static Holder? From(ClaimsPrincipal principal)
        {
            string? One(string name) => principal.FindAll(name).Count() == 1 ? principal.FindFirst(name)!.Value : null;
            if (One("sub") is not { Length: > 0 and <= 200 } subject || !Guid.TryParseExact(One("sid"), "D", out var session)) return null;
            // 平台身份：授权端点建的主体带一个值为空的 tenant_id（JSON null），账号 Cookie 里则没有这个 claim，两种都按没有租户算。
            var tenant = principal.FindAll("tenant_id").Count() > 1 ? null : principal.FindFirst("tenant_id")?.Value is { Length: > 0 } value ? value : "";
            if (tenant is null || principal.FindAll("membership_id").Count() > 1) return null;
            if (tenant.Length == 0) return principal.FindFirst("membership_id") is null ? new Holder(subject, session, null, null) : null;
            return Guid.TryParseExact(tenant, "D", out _) && Guid.TryParseExact(One("membership_id"), "D", out var membership) ? new Holder(subject, session, tenant, membership) : null;
        }
    }

    // 当前浏览器的账号会话。内置账号模型下再对照数据库：会话被吊销、账号停用、成员或租户失效，都当作没有登录。
    private static async Task<(Holder Holder, string? DisplayName)?> CurrentAsync(HttpContext http)
    {
        var options = http.RequestServices.GetRequiredService<IdentityServerOptions>();
        var authentication = await http.AuthenticateAsync(options.SignInScheme).ConfigureAwait(false);
        if (!authentication.Succeeded || authentication.Principal is not { } cookie || Holder.From(cookie) is not { } holder) return null;
        if (http.RequestServices.GetRequiredService<IdentityAccountGate>().Service is not { } accounts) return (holder, null);
        if (IdentityAccountEndpoints.SessionOf(cookie) is not { } session) return null;
        var validation = await accounts.Sessions.ValidateAsync(session.SessionId, session.PersonId, session.MembershipId, http.RequestAborted).ConfigureAwait(false);
        return validation is null ? null : (holder, validation.DisplayName);
    }

    // 绑定：这一次授权请求的全部参数（按名字排序）加发起它的账号、会话、租户与成员。每一项前面带长度，拼接不会有歧义。
    private static byte[] Binding(OpenIddictRequest request, Holder holder)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[4];
        void Add(string? value, Span<byte> prefix)
        {
            var bytes = value is null ? [] : Encoding.UTF8.GetBytes(value);
            BinaryPrimitives.WriteInt32LittleEndian(prefix, value is null ? -1 : bytes.Length);
            hash.AppendData(prefix); hash.AppendData(bytes);
        }
        Add("kun.identity.consent.v1", length); Add(holder.Subject, length); Add(holder.Session.ToString("D"), length);
        Add(holder.Tenant, length); Add(holder.Membership?.ToString("D"), length);
        foreach (var parameter in request.GetParameters().OrderBy(parameter => parameter.Key, StringComparer.Ordinal))
        {
            // prompt 不算进绑定：回去的授权地址不带它（授权端点走到这里时它已没有起作用的值），算进去的话带着空 prompt 的请求回去时对不上自己得到的允许。
            if (parameter.Key == OpenIddictConstants.Parameters.Prompt) continue;
            Add(parameter.Key, length);
            foreach (var value in (StringValues)parameter.Value) Add(value ?? "", length);
            Add(null, length);
        }
        return hash.GetHashAndReset();
    }

    // 流程编号是 32 字节随机数的 base64url；别的样子的值哈希以后同样对不上任何记录。
    private static byte[] Hash(string flow) => SHA256.HashData(Encoding.UTF8.GetBytes(flow.Length <= 100 ? flow : ""));

    // 内置账号模型的时钟可由测试推进；宿主自带账号服务时取宿主登记的 TimeProvider。
    private static DateTimeOffset Now(HttpContext http) =>
        (http.RequestServices.GetRequiredService<IdentityAccountGate>().Service?.Clock ?? http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
}
