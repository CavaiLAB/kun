using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Kun.Identity.Abstractions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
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

/// <summary>
/// 宿主提供的冷启动或部署形态引导协调器：支持在尚未配置数据库连接时先完成基础设施探测、落盘、建表迁移与首位超级管理员创建。
/// </summary>
public interface IIdentityBootstrapCoordinator
{
    /// <summary>当前引导是否已完成并永久封口。</summary>
    bool IsCompleted { get; }
    /// <summary>宿主当前是否已经具备可用的数据库连接。</summary>
    bool IsDatabaseConfigured { get; }
    /// <summary>缺省选中的初始化形态标识（如 <c>standalone</c> 或 <c>cluster</c>）。</summary>
    string DefaultProfile { get; }
    /// <summary>当前部署包支持的初始化形态列表。</summary>
    IReadOnlyList<string> SupportedProfiles { get; }
    /// <summary>校验并持久化基础设施配置、执行数据库迁移并创建首位超级管理员；若已被并发完成则返回 <c>false</c>。</summary>
    Task<bool> BootstrapAsync(IdentityBootstrapPayload? bootstrap, string username, AuthenticationProof password, CancellationToken cancellationToken);
}

/// <summary>冷启动或未装载完整 Identity Server 时单独映射的首次引导与防伪端点。</summary>
public static class IdentityBootstrapEndpoints
{
    /// <summary>映射 <c>/api/identity/csrf</c>、<c>/api/identity/setup</c> 与 <c>/api/identity/setup/probe</c>。</summary>
    public static IEndpointRouteBuilder MapKunIdentityBootstrap(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet(IdentityAccountEndpoints.Prefix + "/csrf", (Delegate)Csrf);
        IdentityFirstRun.Map(endpoints);
        return endpoints;
    }

    /// <summary>在已挂载 Identity Server 的宿主服务容器中按首次引导规则准备首位超级管理员身份。</summary>
    public static Task<Guid> PrepareFirstOperatorAsync(
        IServiceProvider services,
        string username,
        AuthenticationProof password,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        var accountService = services.GetRequiredService<IdentityAccountGate>().Service
            ?? throw new InvalidOperationException("Identity Server 尚未挂载，无法创建首位超级管理员。");
        return accountService.Accounts.PrepareFirstOperatorAsync(username, password, cancellationToken);
    }

    /// <summary>SQL 引导已完成而私有卷封口丢失时，只校验已有安装账号。决不再创建账号。</summary>
    public static async Task ConfirmFirstOperatorAsync(IServiceProvider services, string username, AuthenticationProof password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        var identity = services.GetRequiredService<IdentityAccountGate>().Service ?? throw new InvalidOperationException("身份服务尚未就绪。");
        var owner = await identity.Accounts.PrepareFirstOperatorAsync(username, password, cancellationToken, existingOnly: true).ConfigureAwait(false);
        if (await identity.OrgConsole.BindEnterpriseAsync(owner, cancellationToken).ConfigureAwait(false) is null)
            throw IdentityAccountContext.Error(PlatformErrors.Conflict);
    }

    /// <summary>在宿主首管锁内认领默认企业。存量系统只允许按已记录的首管身份续做。</summary>
    public static Task<Guid?> BindEnterpriseAsync(IServiceProvider services, Guid? firstOperator, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        var identity = services.GetRequiredService<IdentityAccountGate>().Service
            ?? throw new InvalidOperationException("身份服务尚未就绪。");
        return identity.OrgConsole.BindEnterpriseAsync(firstOperator, cancellationToken);
    }

    private static IResult Csrf(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        var tokens = http.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(http);
        return Results.Json(new { header = tokens.HeaderName, token = tokens.RequestToken });
    }
}

internal static class IdentityFirstRun
{
    internal const string Page = "/login/setup";
    private const string Api = IdentityAccountEndpoints.Prefix + "/setup";
    private const string ProbeApi = Api + "/probe";
    private const string DirectoriesApi = Api + "/directories";

    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(Api, (Delegate)Status);
        endpoints.MapPost(Api, (Delegate)Create);
        endpoints.MapPost(ProbeApi, (Delegate)Probe);
        endpoints.MapPost(DirectoriesApi, (Delegate)Directories);
    }

    internal static async Task<bool> Pending(HttpContext http)
    {
        if (http.RequestServices.GetService<IIdentityBootstrapCoordinator>() is { } coordinator && !coordinator.IsDatabaseConfigured)
            return !coordinator.IsCompleted;
        if (http.RequestServices.GetService<IIdentityFirstRun>() is { } setup)
            return !await setup.IsInitializedAsync(http.RequestAborted).ConfigureAwait(false);
        if (http.RequestServices.GetService<IIdentityBootstrapCoordinator>() is { } fallbackCoordinator)
            return !fallbackCoordinator.IsCompleted;
        return false;
    }

    private static async Task<IResult> Status(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        var pending = await Pending(http).ConfigureAwait(false);
        var state = pending ? Access(http) : "complete";
        var coordinator = http.RequestServices.GetService<IIdentityBootstrapCoordinator>();
        var accountService = http.RequestServices.GetService<IdentityAccountGate>()?.Service;
        var mountedProfiles = accountService?.Context.Plugin.IdentitySetupProfiles().List().Select(p => p.Id).ToArray() ?? [];
        var profiles = coordinator?.SupportedProfiles is { Count: > 0 } supported
            ? supported
            : mountedProfiles;
        var channels = accountService?.LoginMethods.InstalledChannels();

        if (coordinator is null && profiles.Count == 0 && channels is null)
            return Results.Json(new { state });

        return Results.Json(new
        {
            state,
            databaseConfigured = coordinator?.IsDatabaseConfigured ?? true,
            defaultProfile = coordinator?.DefaultProfile ?? (profiles.Count > 0 ? profiles[0] : null),
            profiles = profiles.Count > 0 ? profiles : null,
            channels
        }, IdentityAccountEndpoints.JsonOptions);
    }

    private static string Access(HttpContext http)
    {
        var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
        var configured = configuration["Bootstrap:SetupKeyFile"];
        var issuer = ResolveIssuer(http, configuration);
        static bool Loopback(IPAddress? address) => address is not null && IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
        // 只给回环发行方的直连浏览器免安装密钥。原始地址经受信代理处理后也不能误判为安装机。
        var local = issuer is not null && issuer.IsLoopback && Loopback(http.Connection.RemoteIpAddress) && Loopback(http.Connection.LocalIpAddress) &&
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

    private static Uri? ResolveIssuer(HttpContext http, IConfiguration configuration)
    {
        if (http.RequestServices.GetService<IdentityServerOptions>() is { } options)
            return options.Issuer;
        if (configuration["Bootstrap:Issuer"] is { Length: > 0 } configured && Uri.TryCreate(configured, UriKind.Absolute, out var parsed))
            return parsed;
        if (Uri.TryCreate(http.Request.Scheme + "://" + http.Request.Host + "/", UriKind.Absolute, out var requestOrigin) &&
            requestOrigin.IsLoopback && configuration.GetValue<bool>("Identity:AllowLoopbackHttp"))
            return requestOrigin;
        return null;
    }

    private static string? DefaultKeyPath(IConfiguration configuration)
    {
        if (configuration["Identity:DataProtectionKeysDirectory"] is { Length: > 0 } directory && Path.IsPathFullyQualified(directory))
            return Path.Combine(directory, "first-run.key");
        if (configuration["Bootstrap:Directory"] is { Length: > 0 } bootstrapDir && Path.IsPathFullyQualified(bootstrapDir))
            return Path.Combine(bootstrapDir, "first-run.key");
        return null;
    }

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

    private sealed record Input(string? Username, string? Password, string? SetupKey, IdentityBootstrapPayload? Bootstrap = null)
    {
        public override string ToString() => "FirstRunInput(redacted)";
    }

    private sealed record DirectoriesInput(
        [property: JsonPropertyName("path")] string? Path = null,
        [property: JsonPropertyName("createName")] string? CreateName = null,
        [property: JsonPropertyName("setupKey")] string? SetupKey = null)
    {
        public override string ToString() => "SetupDirectoriesInput(redacted)";
    }

    private sealed record DirectoryPresetView(
        [property: JsonPropertyName("label")] string Label,
        [property: JsonPropertyName("path")] string Path);

    private sealed record DirectoryItemView(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("path")] string Path);

    private static async Task<IResult> Directories(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (await IdentityAccountEndpoints.Guard(http).ConfigureAwait(false) is { } denied) return denied;
        if (!await Pending(http).ConfigureAwait(false)) return KunResults.Error(new Error(PlatformErrors.Conflict));
        var access = Access(http);
        var body = await IdentityAccountEndpoints.Read<DirectoriesInput>(http).ConfigureAwait(false);
        if (body is null) return IdentityAccountEndpoints.BadInput();
        if (access == "installer" || (access == "key" && !await ValidKey(http, body.SetupKey).ConfigureAwait(false)))
            return KunResults.Error(new Error(PlatformErrors.AuthzDenied));

        var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
        var presets = BuildDirectoryPresets(configuration);
        var requested = string.IsNullOrWhiteSpace(body.Path)
            ? presets.FirstOrDefault()?.Path ?? AppContext.BaseDirectory
            : body.Path.Trim();
        if (requested.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(requested))
            return KunResults.Error(new Error(PlatformErrors.InputInvalid) { Pointer = "#/path" });

        var current = Path.GetFullPath(requested);
        if (!AllowedDirectory(current, presets))
            return KunResults.Error(new Error(PlatformErrors.InputInvalid) { Pointer = "#/path" });

        while (!Directory.Exists(current))
        {
            var fallbackParent = Directory.GetParent(current)?.FullName;
            if (string.IsNullOrEmpty(fallbackParent) || fallbackParent == current)
            {
                return KunResults.Error(new Error(PlatformErrors.InputInvalid) { Pointer = "#/path" });
            }
            current = fallbackParent;
        }

        if (!AllowedDirectory(current, presets)) return KunResults.Error(new Error(PlatformErrors.InputInvalid) { Pointer = "#/path" });
        if (!string.IsNullOrWhiteSpace(body.CreateName))
        {
            var folderName = body.CreateName.Trim();
            if (folderName.Length > 64 ||
                folderName is "." or ".." ||
                folderName.IndexOfAny(['/', '\\', '\0']) >= 0)
            {
                return KunResults.Error(new Error(PlatformErrors.InputInvalid) { Pointer = "#/createName" });
            }
            try
            {
                var target = Path.GetFullPath(Path.Combine(current, folderName));
                if (!AllowedDirectory(target, presets))
                    return KunResults.Error(new Error(PlatformErrors.InputInvalid) { Pointer = "#/createName" });
                Directory.CreateDirectory(target);
                current = target;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                return KunResults.Error(new Error(PlatformErrors.AuthzDenied));
            }
        }

        var items = new List<DirectoryItemView>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(current))
            {
                var name = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.')) continue;
                var full = Path.GetFullPath(dir);
                if (!AllowedDirectory(full, presets)) continue;
                if (items.Count == 200) break;
                items.Add(new DirectoryItemView(name, full));
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // 无权限读取子目录时返回空列表，仍允许返回上级目录。
        }

        items.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));


        var parent = Directory.GetParent(current)?.FullName;
        if (parent is not null && !AllowedDirectory(parent, presets)) parent = null;
        return Results.Json(new
        {
            current,
            parent,
            presets,
            directories = items
        }, IdentityAccountEndpoints.JsonOptions);
    }

    private static List<DirectoryPresetView> BuildDirectoryPresets(IConfiguration configuration)
    {
        var list = new List<DirectoryPresetView>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void AddIfExisting(string label, string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathFullyQualified(candidate)) return;
            var full = Path.GetFullPath(candidate);
            if (!Directory.Exists(full) || IsPseudoFileSystem(full) || !seen.Add(full)) return;
            list.Add(new DirectoryPresetView(label, full));
        }

        foreach (var root in configuration.GetSection("Bootstrap:DataRoots").GetChildren())
            AddIfExisting("数据目录", root.Value);
        if (list.Count == 0 && configuration["Bootstrap:Directory"] is { Length: > 0 } bootstrap && Path.IsPathFullyQualified(bootstrap))
            AddIfExisting("引导数据目录", bootstrap);
        return list;
    }

    // 只允许部署配置的绝对根之内的真实目录。目录链接、隐藏目录和上跳都不跟随。
    private static bool AllowedDirectory(string path, List<DirectoryPresetView> roots)
    {
        if (IsPseudoFileSystem(path)) return false;
        foreach (var root in roots)
        {
            var relative = Path.GetRelativePath(root.Path, path);
            if (Path.IsPathFullyQualified(relative)) continue;
            var cursor = new DirectoryInfo(root.Path);
            if (cursor.LinkTarget is not null || cursor.Parent is null) continue;
            if (relative == ".") return true;
            var allowed = true;
            foreach (var segment in relative.Split(Path.DirectorySeparatorChar))
            {
                cursor = new DirectoryInfo(Path.Combine(cursor.FullName, segment));
                if (segment.StartsWith('.') || cursor.LinkTarget is not null) { allowed = false; break; }
            }
            if (allowed) return true;
        }
        return false;
    }

    private static bool IsPseudoFileSystem(string fullPath) =>
        fullPath.Equals("/proc", StringComparison.Ordinal) || fullPath.StartsWith("/proc/", StringComparison.Ordinal) ||
        fullPath.Equals("/sys", StringComparison.Ordinal) || fullPath.StartsWith("/sys/", StringComparison.Ordinal) ||
        fullPath.Equals("/dev", StringComparison.Ordinal) || fullPath.StartsWith("/dev/", StringComparison.Ordinal);

    private static async Task<IResult> Probe(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (await IdentityAccountEndpoints.Guard(http).ConfigureAwait(false) is { } denied) return denied;
        if (!await Pending(http).ConfigureAwait(false)) return KunResults.Error(new Error(PlatformErrors.Conflict));
        var access = Access(http);
        var body = await IdentityAccountEndpoints.Read<IdentitySetupProbeInput>(http).ConfigureAwait(false);
        if (body is null) return IdentityAccountEndpoints.BadInput();
        if (access == "installer" || (access == "key" && !await ValidKey(http, body.SetupKey).ConfigureAwait(false)))
            return KunResults.Error(new Error(PlatformErrors.AuthzDenied));

        var result = await IdentitySetupProber.ProbeAsync(body, http.RequestAborted).ConfigureAwait(false);
        if (http.RequestServices.GetService<IIdentityBootstrapCoordinator>() is { IsDatabaseConfigured: false } &&
            body.Target is "postgres" or "redis")
        {
            var key = "kun.probe." + body.Target;
            var options = new CookieOptions
            {
                HttpOnly = true,
                Secure = http.Request.IsHttps,
                SameSite = SameSiteMode.Strict,
                Path = Api,
                MaxAge = TimeSpan.FromMinutes(5)
            };
            if (result?.Ok == true)
                http.Response.Cookies.Append(key, Protector(http, key).Protect(ProbeDigest(body.Target, body.Postgres, body.Redis), TimeSpan.FromMinutes(5)), options);
            else http.Response.Cookies.Delete(key, options);
        }
        return result is null ? IdentityAccountEndpoints.BadInput() : Results.Json(result, IdentityAccountEndpoints.JsonOptions);
    }

    private static ITimeLimitedDataProtector Protector(HttpContext http, string key) =>
        http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector("kun.identity.install.v1", key).ToTimeLimitedDataProtector();

    private static string ProbeDigest(string target, IdentityBootstrapPostgres? pg, IdentityBootstrapRedis? redis)
    {
        var serialized = target == "postgres" ? System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(pg)
            : System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(redis);
        try { return Convert.ToHexString(SHA256.HashData(serialized)); }
        finally { CryptographicOperations.ZeroMemory(serialized); }
    }

    private static bool Confirmed(HttpContext http, string target, IdentityBootstrapPayload bootstrap)
    {
        var key = "kun.probe." + target;
        if (http.Request.Cookies[key] is not { Length: > 0 and <= 1024 } value) return false;
        try { return Protector(http, key).Unprotect(value) == ProbeDigest(target, bootstrap.Postgres, bootstrap.Redis); }
        catch (CryptographicException) { return false; }
    }

    private static async Task<IResult> Create(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (await IdentityAccountEndpoints.Guard(http).ConfigureAwait(false) is { } denied) return denied;
        if (!await Pending(http).ConfigureAwait(false)) return KunResults.Error(new Error(PlatformErrors.Conflict));
        var access = Access(http);
        var body = await IdentityAccountEndpoints.Read<Input>(http).ConfigureAwait(false);
        if (body is not { Username.Length: > 0, Password.Length: > 0 }) return IdentityAccountEndpoints.BadInput();
        if (access == "installer" || (access == "key" && !await ValidKey(http, body.SetupKey).ConfigureAwait(false)))
            return KunResults.Error(new Error(PlatformErrors.AuthzDenied));

        var coordinator = http.RequestServices.GetService<IIdentityBootstrapCoordinator>();
        if (body.Bootstrap is not null || coordinator?.IsDatabaseConfigured == false)
        {
            if (body.Bootstrap is null)
                return KunResults.Error(new Error(PlatformErrors.InputInvalid) { Pointer = "#/bootstrap" });
            try
            {
                ValidateBootstrapProfile(http, coordinator, body.Bootstrap);
                if (coordinator?.IsDatabaseConfigured == false &&
                    (!Confirmed(http, "postgres", body.Bootstrap) ||
                     body.Bootstrap.Redis is { Enabled: true } && !Confirmed(http, "redis", body.Bootstrap)))
                    return KunResults.Error(new Error(PlatformErrors.InputInvalid) { Pointer = "#/bootstrap/probe" });
            }
            catch (ErrorException error)
            {
                return KunResults.Error(error.Error);
            }
        }

        using var password = new AuthenticationProof(Encoding.UTF8.GetBytes(body.Password));
        if (coordinator is not null && (body.Bootstrap is not null || !coordinator.IsDatabaseConfigured))
        {
            try
            {
                var bootstrapped = await coordinator.BootstrapAsync(body.Bootstrap, body.Username, password, http.RequestAborted).ConfigureAwait(false);
                return bootstrapped ? Results.NoContent() : KunResults.Error(new Error(PlatformErrors.Conflict));
            }
            catch (ErrorException error)
            {
                return KunResults.Error(error.Error);
            }
        }

        var accounts = IdentityAccountEndpoints.Service(http);
        var created = await http.RequestServices.GetRequiredService<IIdentityFirstRun>()
            .InitializeAsync(ct => accounts.Accounts.PrepareFirstOperatorAsync(body.Username, password, ct), http.RequestAborted).ConfigureAwait(false);
        return created ? Results.NoContent() : KunResults.Error(new Error(PlatformErrors.Conflict));
    }

    private static void ValidateBootstrapProfile(HttpContext http, IIdentityBootstrapCoordinator? coordinator, IdentityBootstrapPayload payload)
    {
        var accountService = http.RequestServices.GetService<IdentityAccountGate>()?.Service;
        var registered = accountService?.Context.Plugin.IdentitySetupProfiles().Find(payload.Profile);
        if (registered is not null)
        {
            registered.Validate(payload);
            return;
        }
        if (coordinator is not null && coordinator.SupportedProfiles.Count > 0 &&
            !coordinator.SupportedProfiles.Contains(payload.Profile, StringComparer.Ordinal))
        {
            throw StandaloneProfile.Invalid("#/bootstrap/profile");
        }
        IIdentitySetupProfile builtin = payload.Profile switch
        {
            StandaloneProfile.ProfileId => StandaloneProfile.Instance,
            ClusterProfile.ProfileId => ClusterProfile.Instance,
            _ => throw StandaloneProfile.Invalid("#/bootstrap/profile")
        };
        builtin.Validate(payload);
    }

    private static async Task<bool> ValidKey(HttpContext http, string? supplied)
    {
        if (supplied is null || supplied.Length is < 32 or > 256) return false;
        var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
        var path = configuration["Bootstrap:SetupKeyFile"] is { Length: > 0 } configured ? configured : DefaultKeyPath(configuration);
        if (path is null || !Path.IsPathFullyQualified(path) || !File.Exists(path)) return false;
        var expected = (await File.ReadAllTextAsync(path, http.RequestAborted).ConfigureAwait(false)).TrimEnd('\r', '\n');
        return expected.Length is >= 32 and <= 256 && CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)), SHA256.HashData(Encoding.UTF8.GetBytes(supplied)));
    }
}
