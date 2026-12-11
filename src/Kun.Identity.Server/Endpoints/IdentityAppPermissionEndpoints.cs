using System.Globalization;
using System.Text.Json;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Kun.Identity.Server;

/// <summary>
/// 业务应用（内置插件后端如 OTA 软件市场、未来 MES 微服务及独立域名 OIDC 应用）的实时用户权限快照端点：
/// <c>GET /api/identity/apps/{appCode}/me/permissions</c>，同时兼容身份发行方 <c>at+jwt</c> 与网关 <c>S2S JWT</c> 认证，
/// 校验数据库实时会话、<c>identity_revision</c>、企业空间应用开通状态以及成员收敛菜单与按钮权限。
/// </summary>
internal static class IdentityAppPermissionEndpoints
{
    private const string Owner = "qian.identity";
    private static readonly SemaphoreSlim S2sJwksLock = new(1, 1);
    private static (string Uri, IReadOnlyList<SecurityKey> Keys, DateTimeOffset ExpiresAt)? CachedS2sJwks;

    internal static readonly ErrorCode AppNotEnabled = ErrorCode.Protocol(
        "APP_NOT_ENABLED",
        403,
        Owner,
        new Dictionary<string, string> { ["zh-CN"] = "企业空间未开通该应用", ["en"] = "Application not enabled for workspace" },
        new Dictionary<string, string> { ["zh-CN"] = "当前企业空间未开通该应用，请联系平台运营方开通。", ["en"] = "This application is not enabled for the current workspace." });

    internal static readonly ErrorCode AppAccessDenied = ErrorCode.Protocol(
        "APP_ACCESS_DENIED",
        403,
        Owner,
        new Dictionary<string, string> { ["zh-CN"] = "无该应用访问权限", ["en"] = "Application access denied" },
        new Dictionary<string, string> { ["zh-CN"] = "当前账号未被授予该应用访问权限，请联系空间管理员授权。", ["en"] = "Your account does not have permission to access this application." });

    internal static IDisposable RegisterErrors(ErrorCatalog catalog)
    {
        var r1 = catalog.Register(AppNotEnabled);
        try
        {
            var r2 = catalog.Register(AppAccessDenied);
            return new CombinedDisposable(r1, r2);
        }
        catch
        {
            r1.Dispose();
            throw;
        }
    }

    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(IdentityAccountEndpoints.Prefix + "/apps/{appCode}/me/permissions", (Delegate)GetMyPermissionsAsync);
    }

    private static async Task<IResult> GetMyPermissionsAsync(HttpContext http, string appCode)
    {
        var accounts = http.RequestServices.GetRequiredService<IdentityAccountGate>().Service;
        if (accounts is null) return KunResults.Error(new Error(PlatformErrors.NotFound));

        var authHeader = http.Request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return Unauthenticated();
        }
        var rawToken = authHeader["Bearer ".Length..].Trim();
        if (string.IsNullOrEmpty(rawToken)) return Unauthenticated();

        var options = http.RequestServices.GetRequiredService<IdentityServerOptions>();
        var issuer = options.Issuer.AbsoluteUri;
        var handler = new JsonWebTokenHandler();
        var validationResult = await handler.ValidateTokenAsync(rawToken, new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuers = [issuer, issuer.TrimEnd('/')],
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = [.. options.SigningCertificates.Select(cert => new X509SecurityKey(cert))],
            ValidateAudience = false,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30),
            ValidTypes = ["at+jwt", "JWT"]
        }).ConfigureAwait(false);

        var isGatewayS2s = false;
        if (!validationResult.IsValid)
        {
            var config = http.RequestServices.GetService<IConfiguration>();
            var s2sIssuer = config?["S2S:Issuer"];
            var s2sJwksUri = config?["S2S:JwksUri"];
            if (!string.IsNullOrWhiteSpace(s2sIssuer) && !string.IsNullOrWhiteSpace(s2sJwksUri))
            {
                var keys = await ResolveS2sKeysAsync(http.RequestServices, s2sJwksUri, http.RequestAborted).ConfigureAwait(false);
                if (keys.Count > 0)
                {
                    validationResult = await handler.ValidateTokenAsync(rawToken, new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidIssuers = [s2sIssuer, s2sIssuer.TrimEnd('/')],
                        ValidateIssuerSigningKey = true,
                        IssuerSigningKeys = keys,
                        ValidateAudience = false,
                        ValidateLifetime = true,
                        ClockSkew = TimeSpan.FromSeconds(30),
                        ValidTypes = ["JWT", "kun-s2s+jwt", "at+jwt"]
                    }).ConfigureAwait(false);
                    isGatewayS2s = validationResult.IsValid;
                }
            }
        }

        if (!validationResult.IsValid || validationResult.SecurityToken is not JsonWebToken jwt)
        {
            return Unauthenticated();
        }

        if (!TryGetStringClaim(jwt, "principal_kind", out var kind) || kind != "user")
        {
            return Unauthenticated();
        }
        if (!isGatewayS2s && !HasAllowedScope(jwt))
        {
            return Unauthenticated();
        }
        var sidClaimName = TryGetStringClaim(jwt, "sid", out var sidRaw) ? "sid" : "session_id";
        if (!TryGetStringClaim(jwt, "sub", out var subRaw) || !Guid.TryParseExact(subRaw, "D", out var personId) ||
            (sidClaimName == "session_id" && !TryGetStringClaim(jwt, "session_id", out sidRaw)) ||
            !Guid.TryParseExact(sidRaw, "D", out var sessionId) ||
            !TryGetInt64Claim(jwt, "identity_revision", out var tokenRevision))
        {
            return Unauthenticated();
        }

        var hasTenant = TryGetNonNullStringClaim(jwt, "tenant_id", out var tenantRaw);
        var hasMember = TryGetNonNullStringClaim(jwt, "membership_id", out var memberRaw);
        if (hasTenant != hasMember)
        {
            return Unauthenticated();
        }

        Guid? tenantId = null;
        Guid? membershipId = null;
        if (hasTenant)
        {
            if (!Guid.TryParseExact(tenantRaw, "D", out var tid) || tid == Guid.Empty ||
                !Guid.TryParseExact(memberRaw, "D", out var mid) || mid == Guid.Empty)
            {
                return Unauthenticated();
            }
            tenantId = tid;
            membershipId = mid;
        }

        var sessionValidation = await accounts.Sessions.ValidateAsync(sessionId, personId, membershipId, http.RequestAborted).ConfigureAwait(false);
        if (sessionValidation is null ||
            sessionValidation.TenantId != tenantId ||
            tokenRevision < sessionValidation.IdentityRevision)
        {
            return Unauthenticated();
        }

        var (snapshot, errorKind) = await accounts.OrgConsole.GetAppPermissionsSnapshotAsync(
            appCode,
            personId,
            sessionValidation.TenantId,
            sessionValidation.MembershipId,
            sessionValidation.DisplayName,
            sessionValidation.IdentityRevision,
            http.RequestAborted).ConfigureAwait(false);

        return errorKind switch
        {
            null when snapshot is not null => Results.Json(snapshot, OrgConsoleService.Json),
            "not_found" => KunResults.Error(new Error(PlatformErrors.NotFound)),
            "app_not_enabled" => KunResults.Error(new Error(AppNotEnabled)),
            "app_access_denied" => KunResults.Error(new Error(AppAccessDenied)),
            _ => Unauthenticated()
        };
    }

    private static async Task<IReadOnlyList<SecurityKey>> ResolveS2sKeysAsync(IServiceProvider services, string jwksUri, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (CachedS2sJwks is { } hit && string.Equals(hit.Uri, jwksUri, StringComparison.Ordinal) && hit.ExpiresAt > now)
        {
            return hit.Keys;
        }
        await S2sJwksLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (CachedS2sJwks is { } second && string.Equals(second.Uri, jwksUri, StringComparison.Ordinal) && second.ExpiresAt > now)
            {
                return second.Keys;
            }
            var factory = services.GetService<IHttpClientFactory>();
            using var client = factory?.CreateClient() ?? new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var json = await client.GetStringAsync(jwksUri, ct).ConfigureAwait(false);
            var jwks = new JsonWebKeySet(json);
            var keys = jwks.GetSigningKeys().ToArray();
            CachedS2sJwks = (jwksUri, keys, now.AddMinutes(5));
            return keys;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return CachedS2sJwks is { } stale && string.Equals(stale.Uri, jwksUri, StringComparison.Ordinal) ? stale.Keys : [];
        }
        finally
        {
            S2sJwksLock.Release();
        }
    }

    private static KunErrorResult Unauthenticated() => KunResults.Error(new Error(PlatformErrors.Unauthenticated));

    private static bool TryGetStringClaim(JsonWebToken jwt, string claimType, out string value)
    {
        if (jwt.TryGetPayloadValue<string>(claimType, out var str) && !string.IsNullOrEmpty(str))
        {
            value = str;
            return true;
        }
        value = "";
        return false;
    }

    private static bool TryGetNonNullStringClaim(JsonWebToken jwt, string claimType, out string value)
    {
        if (jwt.TryGetPayloadValue<JsonElement>(claimType, out var elem))
        {
            if (elem.ValueKind == JsonValueKind.Null)
            {
                value = "";
                return false;
            }
            if (elem.ValueKind == JsonValueKind.String)
            {
                var str = elem.GetString() ?? "";
                value = str;
                return str.Length > 0;
            }
        }
        return TryGetStringClaim(jwt, claimType, out value);
    }

    private static bool TryGetInt64Claim(JsonWebToken jwt, string claimType, out long value)
    {
        if (jwt.TryGetPayloadValue<long>(claimType, out value)) return true;
        if (jwt.TryGetPayloadValue<string>(claimType, out var raw) &&
            long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }
        value = 0;
        return false;
    }

    private static bool HasAllowedScope(JsonWebToken jwt)
    {
        if (jwt.TryGetPayloadValue<string>("scope", out var scopeStr) && !string.IsNullOrWhiteSpace(scopeStr))
        {
            var parts = scopeStr.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Contains(Scopes.OpenId, StringComparer.Ordinal) || parts.Contains("qian.api", StringComparer.Ordinal))
                return true;
        }
        if (jwt.TryGetPayloadValue<string[]>("scope", out var scopeArr) && scopeArr is not null)
        {
            if (scopeArr.Contains(Scopes.OpenId, StringComparer.Ordinal) || scopeArr.Contains("qian.api", StringComparer.Ordinal))
                return true;
        }
        if (jwt.TryGetPayloadValue<string[]>("oi_scp", out var oiScp) && oiScp is not null)
        {
            if (oiScp.Contains(Scopes.OpenId, StringComparer.Ordinal) || oiScp.Contains("qian.api", StringComparer.Ordinal))
                return true;
        }
        return jwt.Claims.Any(c => c.Type is "scope" or "oi_scp" &&
            c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(s => s is Scopes.OpenId or "qian.api"));
    }

    private sealed class CombinedDisposable(IDisposable first, IDisposable second) : IDisposable
    {
        public void Dispose()
        {
            try { second.Dispose(); }
            finally { first.Dispose(); }
        }
    }
}
