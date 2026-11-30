using System.Net;
using System.Security.Cryptography;
using System.Text;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Kun.Identity.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server;

/// <summary>由装配平台角色存储的宿主实现，首次身份创建与审计由同一把平台角色锁串行化。</summary>
public interface IIdentityFirstRun
{
    /// <summary>已有过平台管理员时返回 true，最后一份授权撤销后也不重开。</summary>
    Task<bool> IsInitializedAsync(CancellationToken cancellationToken);
    /// <summary>仅在尚未初始化时调用身份创建回调，授予首位平台管理员。</summary>
    Task<bool> InitializeAsync(Func<CancellationToken, Task<Guid>> prepareAccount, CancellationToken cancellationToken);
}

internal static class IdentityFirstRun
{
    internal const string Page = "/login/setup";
    private const string Api = IdentityAccountEndpoints.Prefix + "/setup";

    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(Api, (Delegate)Status);
        endpoints.MapPost(Api, (Delegate)Create);
    }

    internal static async Task<bool> Pending(HttpContext http) =>
        http.RequestServices.GetService<IIdentityFirstRun>() is { } setup &&
        !await setup.IsInitializedAsync(http.RequestAborted).ConfigureAwait(false);

    private static async Task<IResult> Status(HttpContext http) =>
        Results.Json(new { state = await Pending(http).ConfigureAwait(false) ? Access(http) : "complete" });

    private static string Access(HttpContext http)
    {
        var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
        var configured = configuration["Bootstrap:SetupKeyFile"];
        var issuer = http.RequestServices.GetRequiredService<IdentityServerOptions>().Issuer;
        static bool Loopback(IPAddress? address) => address is not null && IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
        // 只给回环发行方的直连浏览器免安装密钥。原始地址经受信代理处理后也不能误判为安装机。
        var local = issuer.IsLoopback && Loopback(http.Connection.RemoteIpAddress) && Loopback(http.Connection.LocalIpAddress) &&
            string.Equals(issuer.GetLeftPart(UriPartial.Authority), http.Request.Scheme + "://" + http.Request.Host, StringComparison.OrdinalIgnoreCase) &&
            !configuration.GetSection("Identity:TrustedProxyNetworks").GetChildren().Any() &&
            !http.Request.Headers.Keys.Any(key => key.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) || key.StartsWith("X-Original-", StringComparison.OrdinalIgnoreCase));
        if (local && string.IsNullOrEmpty(configured)) return "local";
        if (!local && !http.Request.IsHttps) return "installer";
        if (!string.IsNullOrEmpty(configured)) return Path.IsPathFullyQualified(configured) && File.Exists(configured) ? "key" : "installer";
        if (DefaultKeyPath(configuration) is not { } path) return "installer";
        EnsureKey(path);
        return "key";
    }

    private static string? DefaultKeyPath(IConfiguration configuration) =>
        configuration["Identity:DataProtectionKeysDirectory"] is { Length: > 0 } directory && Path.IsPathFullyQualified(directory)
            ? Path.Combine(directory, "first-run.key") : null;

    // 从部署者私有目录领取；多副本用同一卷。先写完整临时文件，再原子发布，读取者不会拿到半个密钥。
    private static void EnsureKey(string path)
    {
        if (File.Exists(path)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options)) stream.Write(Encoding.ASCII.GetBytes(Convert.ToHexString(RandomNumberGenerator.GetBytes(32))));
            try { File.Move(temporary, path, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { }
        }
        finally { File.Delete(temporary); }
    }

    private sealed record Input(string? Username, string? Password, string? SetupKey)
    {
        public override string ToString() => "FirstRunInput(redacted)";
    }

    private static async Task<IResult> Create(HttpContext http)
    {
        if (await IdentityAccountEndpoints.Guard(http).ConfigureAwait(false) is { } denied) return denied;
        if (!await Pending(http).ConfigureAwait(false)) return KunResults.Error(new Error(PlatformErrors.Conflict));
        var access = Access(http);
        var body = await IdentityAccountEndpoints.Read<Input>(http).ConfigureAwait(false);
        if (body is not { Username.Length: > 0, Password.Length: > 0 }) return IdentityAccountEndpoints.BadInput();
        if (access == "installer" || (access == "key" && !await ValidKey(http, body.SetupKey).ConfigureAwait(false)))
            return KunResults.Error(new Error(PlatformErrors.AuthzDenied));

        var accounts = IdentityAccountEndpoints.Service(http);
        using var password = new AuthenticationProof(Encoding.UTF8.GetBytes(body.Password));
        var created = await http.RequestServices.GetRequiredService<IIdentityFirstRun>()
            .InitializeAsync(ct => accounts.PrepareFirstOperatorAsync(body.Username, password, ct), http.RequestAborted).ConfigureAwait(false);
        return created ? Results.NoContent() : KunResults.Error(new Error(PlatformErrors.Conflict));
    }

    private static async Task<bool> ValidKey(HttpContext http, string? supplied)
    {
        if (supplied is null || supplied.Length is < 32 or > 256) return false;
        var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
        var path = configuration["Bootstrap:SetupKeyFile"] is { Length: > 0 } configured ? configured : DefaultKeyPath(configuration);
        if (path is null || !Path.IsPathFullyQualified(path)) return false;
        var expected = (await File.ReadAllTextAsync(path, http.RequestAborted).ConfigureAwait(false)).TrimEnd('\r', '\n');
        return expected.Length is >= 32 and <= 256 && CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)), SHA256.HashData(Encoding.UTF8.GetBytes(supplied)));
    }
}

internal sealed partial class IdentityAccountService
{
    // 身份与平台角色各用自己的受限连接。身份先落库；若授予前中断，只有持同一账号密码的安装者能继续该次创建。
    internal async Task<Guid> PrepareFirstOperatorAsync(string username, AuthenticationProof password, CancellationToken ct)
    {
        var name = IdentifierRules.Normalize(IdentifierKind.Username, username, _account.DefaultPhoneCountryCode) ?? throw IdentifierRules.Invalid("#/username");
        using var neutral = TenantScope(null);
        await using var session = await OpenAsync(ct).ConfigureAwait(false);
        var db = session.Context;
        var candidate = await db.Persons.AsNoTracking().SingleOrDefaultAsync(person => person.FirstOperator, ct).ConfigureAwait(false);
        if (candidate is null)
        {
            var created = await CreatePersonAsync(new CreatePerson(name, [new IdentifierInput(IdentifierKind.Username, name, true)])
            { PlatformAccess = true, InitialPassword = password, RequirePasswordChange = false }, true, ct).ConfigureAwait(false);
            return created.Id;
        }
        using var secret = PasswordSecret.From(password);
        if (!candidate.PlatformAccess || candidate.Status != AccountStatuses.Active || candidate.PasswordHash is null ||
            !await db.Identifiers.AnyAsync(row => row.PersonId == candidate.Id && row.Kind == "username" && row.Value == name, ct).ConfigureAwait(false) ||
            !Argon2idPasswordHasher.Verify(candidate.PasswordHash, secret.Bytes)) throw Error(IdentityErrors.InvalidCredentials);
        return candidate.Id;
    }
}
