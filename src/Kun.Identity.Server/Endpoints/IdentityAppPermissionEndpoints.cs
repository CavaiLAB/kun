using System.Globalization;
using System.Text.Json;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Kun.Identity.Server;

/// <summary>
/// 独立域名 OIDC 业务应用（如 OTA 软件市场、MES 等）的实时用户权限快照端点：
/// <c>GET /api/identity/apps/{appCode}/me/permissions</c>，使用 <c>Authorization: Bearer &lt;Access Token&gt;</c> 认证，
/// 同时校验数据库实时会话、<c>identity_revision</c>、企业空间应用开通状态以及成员收敛菜单与按钮权限。
/// </summary>
internal static class IdentityAppPermissionEndpoints
{
    private const string Owner = "qian.identity";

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

        if (!validationResult.IsValid || validationResult.SecurityToken is not JsonWebToken jwt)
        {
            return Unauthenticated();
        }

        if (!TryGetStringClaim(jwt, "principal_kind", out var kind) || kind != "user")
        {
            return Unauthenticated();
        }
        if (!HasAllowedScope(jwt))
        {
            return Unauthenticated();
        }
        if (!TryGetStringClaim(jwt, "sub", out var subRaw) || !Guid.TryParseExact(subRaw, "D", out var personId) ||
            !TryGetStringClaim(jwt, "sid", out var sidRaw) || !Guid.TryParseExact(sidRaw, "D", out var sessionId) ||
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
