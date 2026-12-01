using System.Collections.Immutable;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Kun.Identity.Server;

/// <summary>
/// 公开客户端自己的账号会话在协议面的三处接线（会话本身由统一流水线建立，见 <see cref="SignInPipelineService.EstablishClientSessionAsync"/>）：
/// <list type="bullet">
/// <item>授权端点：人点了「允许」以后，把这次批准记在协议授权记录上（<see cref="Attach"/>）；授权记录与授权码里的 <c>sid</c> 从这时起就是客户端自己那份会话的标识，
/// 会话行要到换码才建。</item>
/// <item>令牌端点：授权码换成令牌时建会话（<see cref="EstablishAsync"/>）；刷新时照常校验这份会话。</item>
/// <item>吊销端点：公开客户端吊销自己的刷新令牌（退出登录）时结束它自己那份会话（<see cref="EndOnRevocationAsync"/>）。</item>
/// </list>
/// 按客户端类型判，没有配置开关；带密钥的客户端不经过这里，它的授权一直挂在浏览器的账号会话上。宿主自带账号服务时也不经过这里。
/// 没有记下批准的授权（加这一步以前签出的授权码与令牌）照旧挂在浏览器会话上，一直工作到它们结束。
/// </summary>
internal static class IdentityClientSessions
{
    // 授权记录的属性：sid 是原有的（会话吊销在协议侧的收尾按它找授权），其余三项是批准时记下的。都存成字符串。
    private const string Session = "sid", Origin = "origin_sid", ApprovedAt = "approved_at", Revision = "person_revision";

    /// <summary>把这次批准记到将要创建的授权记录上。</summary>
    internal static void Attach(OpenIddictAuthorizationDescriptor descriptor, ClientSessionGrant grant)
    {
        descriptor.Properties[Session] = JsonSerializer.SerializeToElement(grant.SessionId.ToString("D"));
        descriptor.Properties[Origin] = JsonSerializer.SerializeToElement(grant.OriginSessionId.ToString("D"));
        descriptor.Properties[ApprovedAt] = JsonSerializer.SerializeToElement(grant.ApprovedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        descriptor.Properties[Revision] = JsonSerializer.SerializeToElement(grant.PersonRevision.ToString(CultureInfo.InvariantCulture));
    }

    // 读回批准；任何一项缺了或不合格都当作没有记下批准（按升级前的授权处理：不建会话，令牌端点照旧校验 sid 指向的会话）。
    private static ClientSessionGrant? Read(ImmutableDictionary<string, JsonElement> properties)
    {
        string? Text(string name) => properties.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return Guid.TryParseExact(Text(Session), "D", out var session) && Guid.TryParseExact(Text(Origin), "D", out var origin) &&
            long.TryParse(Text(ApprovedAt), NumberStyles.None, CultureInfo.InvariantCulture, out var approvedAt) &&
            long.TryParse(Text(Revision), NumberStyles.None, CultureInfo.InvariantCulture, out var revision)
            ? new ClientSessionGrant(session, origin, DateTimeOffset.FromUnixTimeMilliseconds(approvedAt), revision) : null;
    }

    /// <summary>
    /// 令牌端点、公开客户端、授权码换令牌：协议库已校验过授权码（密文、PKCE、客户端、状态与到期）。授权记录上记着批准的，这时建客户端自己的会话；
    /// 返回 false 时令牌端点按 <c>invalid_grant</c> 拒绝。没有记下批准的授权返回 true，由令牌端点照旧校验 <c>sid</c> 指向的会话。
    /// </summary>
    internal static async Task<bool> EstablishAsync(HttpContext http, IdentityAccountService accounts, IdentityClientRegistration client, ClaimsPrincipal principal,
        Guid person, Guid sid, Guid? membership)
    {
        if (principal.GetAuthorizationId() is not { Length: > 0 } id) return true;
        var authorizations = http.RequestServices.GetRequiredService<IOpenIddictAuthorizationManager>();
        if (await authorizations.FindByIdAsync(id, http.RequestAborted).ConfigureAwait(false) is not { } authorization) return true;
        if (Read(await authorizations.GetPropertiesAsync(authorization, http.RequestAborted).ConfigureAwait(false)) is not { } grant) return true;
        // 授权码里的 sid 与授权记录上记的不是同一份：不建。
        if (grant.SessionId != sid) return false;
        return await accounts.SignIn.EstablishClientSessionAsync(grant, person, membership, client, id, IdentityAccountEndpoints.ContextOf(http), http.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// 吊销端点（RFC 7009）：协议库已认过客户端、确认这枚令牌是签给它的。公开客户端吊销自己的刷新令牌就是退出登录：先结束它自己那份会话
    /// （即时生效，原因 logout；授权族与其余令牌、登出事件由会话中心的旁路照现有通路收尾），再由协议库吊销这枚令牌本身。
    /// 令牌指向的不是这个客户端自己的会话（升级前签出、还挂在浏览器会话上的令牌），或者客户端带密钥：不动任何会话，照旧只吊销令牌本身。
    /// </summary>
    internal static async ValueTask EndOnRevocationAsync(OpenIddictServerEvents.HandleRevocationRequestContext context, IdentityServerOptions options)
    {
        if (context.Transaction.GetHttpRequest()?.HttpContext is not { } http || http.RequestServices.GetRequiredService<IdentityAccountGate>().Service is not { } accounts) return;
        var principal = context.GenericTokenPrincipal;
        if (principal is null || !principal.HasTokenType(TokenTypeIdentifiers.RefreshToken) || principal.GetClaim("principal_kind") != "user") return;
        var client = options.Clients.SingleOrDefault(candidate => candidate.Application.ClientId == context.Request.ClientId);
        if (client is null || client.Application.ClientType != ClientTypes.Public) return;
        if (!Guid.TryParseExact(principal.GetClaim("sub"), "D", out var person) || !Guid.TryParseExact(principal.GetClaim("sid"), "D", out var sid)) return;
        await accounts.Sessions.EndClientSessionAsync(person, sid, client.Application.ClientId!, http.RequestAborted).ConfigureAwait(false);
    }
}
