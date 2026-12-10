using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Kun.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Kun.Identity.Server;

/// <summary>
/// 一个连接器的登记（ADR-025 §4.1）：第三方的 MCP 服务，连同它的授权服务器和平台在那边预登记的客户端。
/// 端点地址不在登记里，都从对方的元数据里取、核对过才用（<see cref="ConnectorMetadataService"/>）。
/// </summary>
internal sealed class ConnectorRegistration
{
    /// <summary>连接器编号：小写字母开头，小写字母、数字与连字符，至多 40 个字符；<c>admin</c> 保留不用。</summary>
    internal required string Id { get; init; }
    /// <summary>页面上显示的名字。</summary>
    internal required string DisplayName { get; init; }
    /// <summary>对方 MCP 服务的规范地址（RFC 8707 的资源标识），照配置原文保存，与对方资源元数据的 <c>resource</c> 逐字节比。</summary>
    internal required string Resource { get; init; }
    /// <summary><see cref="Resource"/> 解析出的地址，发请求用。</summary>
    internal required Uri ResourceUri { get; init; }
    /// <summary>预登记客户端所在的授权服务器的 issuer，照配置原文保存，逐字节比。</summary>
    internal required string Issuer { get; init; }
    /// <summary><see cref="Issuer"/> 解析出的地址，拼元数据的众所周知地址用。</summary>
    internal required Uri IssuerUri { get; init; }
    /// <summary>在对方预登记得到的 client id。</summary>
    internal required string ClientId { get; init; }
    /// <summary>client secret 的引用（<c>secretRef://…</c>），在使用点解析；null 表示公开客户端。引用也不进日志与响应（ADR-025 §5.2）。</summary>
    internal string? ClientSecretRef { get; init; }
    /// <summary>令牌端点的客户端认证方式；null 表示按对方元数据选。</summary>
    internal string? TokenEndpointAuthMethod { get; init; }
    /// <summary>登记里写的授权范围；空表示按 ADR-025 §3.2 的选法。</summary>
    internal ImmutableArray<string> Scopes { get; init; } = [];
    /// <summary>这个连接器的地址规则，含它自己的放行名单。</summary>
    internal required ConnectorAddressPolicy Addresses { get; init; }
    /// <summary>认证模式：<c>oauth_delegated</c>（缺省）、<c>static_credential</c>、<c>none</c> 或 <c>auto_connect</c>。</summary>
    internal string AuthMode { get; init; } = "oauth_delegated";
    /// <summary>登记来源：<c>config_seed</c>（配置文件只读种子）或 <c>managed</c>（后台在线登记）。</summary>
    internal string SourceKind { get; init; } = "config_seed";
    /// <summary>统一凭据注入的请求头名称（如 <c>Authorization</c> 或 <c>X-Api-Key</c>）。</summary>
    internal string? CredentialHeader { get; init; }
    /// <summary>统一凭据前缀（如 <c>Bearer </c>）。</summary>
    internal string? CredentialPrefix { get; init; }
    /// <summary>平台密钥库中的统一凭据引用（<c>secretRef://platform/mcp-connectors/…</c>）。</summary>
    internal string? StaticSecretRef { get; init; }
    /// <summary>未挂载平台密钥库时，由 DataProtection 加密保存的凭据密文（绝不回显或入日志）。</summary>
    internal string? ProtectedSecret { get; init; }
    /// <summary>一句话能力摘要。</summary>
    internal string? Summary { get; init; }
    /// <summary>来源分类标识：<c>official</c>、<c>enterprise</c> 或 <c>community</c>。</summary>
    internal string Origin { get; init; } = "enterprise";
    /// <summary>接入形态：<c>http</c>（缺省）、<c>npx</c>、<c>uvx</c> 或 <c>api_to_mcp</c>。</summary>
    internal string InstallKind { get; init; } = "http";
    /// <summary>沙箱调度模式：<c>direct</c>（缺省）、<c>on_demand</c> 或 <c>warm</c>。</summary>
    internal string DeploymentMode { get; init; } = "direct";
    /// <summary>脱敏后的 <c>mcpServers</c> 配置 JSON。</summary>
    internal string ConfigJson { get; init; } = "{}";
    /// <summary><c>api_to_mcp</c> 模式的接口与工具映射定义 JSON。</summary>
    internal string ApiSpecJson { get; init; } = "{}";
    /// <summary>平台密钥库中的多键值凭据包引用。</summary>
    internal string? SecretBundleRef { get; init; }
    /// <summary>未挂载平台密钥库时由 DataProtection 加密保存的多键值凭据包密文。</summary>
    internal string? ProtectedSecretBundle { get; init; }

    /// <inheritdoc />
    public override string ToString() => "ConnectorRegistration(" + Id + ")";
}

/// <summary>
/// 连接器的登记表，从宿主配置的 <c>Identity:Connections:Connectors</c> 读（ADR-025 取舍五：这一步用配置，管理界面以后做）。
/// 只校验字段：不访问对方，也不解析域名，对方连不上不该让身份服务起不来。不合规就抛 <see cref="InvalidOperationException"/>，
/// 消息只写配置路径，不回显值（地址与密钥引用都不进日志）。宿主启动时由 <see cref="ConnectorRegistryCheck"/> 读一次，读不过宿主起不来。
/// </summary>
internal sealed partial class ConnectorRegistry
{
    /// <summary>登记所在的配置节。</summary>
    internal const string Section = "Identity:Connections:Connectors";
    /// <summary>回调落点（站内相对路径，没有缺省值；登记了连接器时必填，ADR-025 取舍十九）。</summary>
    internal const string LandingPathKey = "Identity:Connections:LandingPath";

    private static readonly HashSet<string> Fields = new(StringComparer.OrdinalIgnoreCase)
    {
        "Id", "DisplayName", "Resource", "Issuer", "ClientId", "ClientSecretRef", "TokenEndpointAuthMethod", "Scopes", "AllowedInternalAddresses"
    };

    private readonly IReadOnlyList<ConnectorRegistration> _seeds;
    private readonly Dictionary<string, ConnectorRegistration> _byId;
    private readonly ConcurrentDictionary<string, ConnectorRegistration> _managed = new(StringComparer.Ordinal);

    internal ConnectorRegistry(IReadOnlyList<ConnectorRegistration> connectors, bool allowLoopbackHttp, Uri? egressProxy = null, string? landingPath = null)
    {
        _seeds = connectors;
        EgressProxy = egressProxy;
        AllowLoopbackHttp = allowLoopbackHttp;
        LandingPath = landingPath;
        _byId = connectors.ToDictionary(connector => connector.Id, StringComparer.Ordinal);
    }

    /// <summary>配置文件中的静态种子登记。</summary>
    internal IReadOnlyList<ConnectorRegistration> Seeds => _seeds;

    /// <summary>全部登记：静态种子按配置顺序在前，后台动态登记按编号在后。</summary>
    internal IReadOnlyList<ConnectorRegistration> All =>
        _managed.IsEmpty ? _seeds : [.. _seeds, .. _managed.Values.OrderBy(item => item.Id, StringComparer.Ordinal)];

    /// <summary>
    /// 是否放行回环地址上的 HTTP，照身份服务现有的 <see cref="IdentityServerOptions.AllowLoopbackHttp"/>：只有开发环境、issuer 是回环地址时它才可能为 true。
    /// 它只放宽 scheme，不放宽地址：回环地址照 D25.13 也要明写在放行名单里才连。
    /// </summary>
    internal bool AllowLoopbackHttp { get; }

    /// <summary>运维配置的独立出口。仅本机开发允许在未配置时直连已登记的回环地址。</summary>
    internal Uri? EgressProxy { get; }

    /// <summary>回调落点（不含查询串与片段的同源站内路径）；未登记任何连接器且未配置时为 null。</summary>
    internal string? LandingPath { get; }

    /// <summary>编号是否符合连接器编号规则（小写字母开头，小写字母、数字与连字符，至多 40 字，且不是保留字 <c>admin</c>）。</summary>
    internal static bool IsValidId(string? id) => id is not null && id != "admin" && IdPattern().IsMatch(id);

    /// <summary>编号是否属于静态配置种子（静态种子不可被在线登记覆盖或删除）。</summary>
    internal bool IsSeed(string? id) => id is not null && _byId.ContainsKey(id);

    /// <summary>按编号找登记；静态种子优先，其次后台在线登记，没登记的返回 null。</summary>
    internal ConnectorRegistration? Find(string? id)
    {
        if (id is null) return null;
        if (_byId.TryGetValue(id, out var seed)) return seed;
        return _managed.TryGetValue(id, out var managed) ? managed : null;
    }

    internal void UpsertManaged(ConnectorRegistration connector)
    {
        if (IsSeed(connector.Id)) throw new InvalidOperationException("静态配置连接器不可覆盖。");
        _managed[connector.Id] = connector;
    }

    internal bool RemoveManaged(string id) => !IsSeed(id) && _managed.TryRemove(id, out _);

    internal async Task LoadManagedFromDatabaseAsync(IdentityDbContext database, CancellationToken ct)
    {
        List<McpManagedConnectorRow> rows;
        try
        {
            rows = await database.Set<McpManagedConnectorRow>().AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        }
        catch (System.Data.Common.DbException ex) when (ex.SqlState == "42P01")
        {
            _managed.Clear();
            return;
        }
        _managed.Clear();
        foreach (var row in rows)
        {
            if (IsSeed(row.Id)) continue;
            if (TryBuildManaged(row, AllowLoopbackHttp) is { } built) _managed[built.Id] = built;
        }
    }

    internal static ConnectorRegistration? TryBuildManaged(McpManagedConnectorRow row, bool allowLoopbackHttp)
    {
        try { return BuildManaged(row, allowLoopbackHttp); }
        catch (Exception) { return null; }
    }

    internal static ConnectorRegistration BuildManaged(McpManagedConnectorRow row, bool allowLoopbackHttp)
    {
        if (!IsValidId(row.Id)) throw new ArgumentException("连接器编号无效。", nameof(row));
        var ips = OrgConsoleMcpServices.ParseStringArray(row.AllowedInternalIpsJson);
        var allowed = new List<IPAddress>();
        foreach (var ip in ips)
        {
            if (!ConnectorAddressPolicy.TryParseSingle(ip, out var address) || ConnectorAddressPolicy.AllowListProblem(address) is not null)
                throw new ArgumentException("内网白名单地址不合规。", nameof(row));
            if (!allowed.Contains(address)) allowed.Add(address);
        }
        var policy = new ConnectorAddressPolicy(allowed);
        if (!TryValidateManagedUrl(row.ResourceUrl, allowLoopbackHttp, policy, out var resourceUri))
            throw new ArgumentException("连接器资源地址不合规。", nameof(row));

        var authMode = row.AuthMode is "none" or "static_credential" or "oauth_delegated" or "auto_connect" ? row.AuthMode : "oauth_delegated";
        var oauth = OrgConsoleMcpServices.ParseOAuthConfig(row.OAuthConfigJson);
        Uri issuerUri = resourceUri;
        var issuer = row.ResourceUrl;
        var clientId = "managed-" + row.Id;
        string? authMethod = null;
        ImmutableArray<string> scopes = [];
        if (authMode == "oauth_delegated")
        {
            if (string.IsNullOrWhiteSpace(oauth.Issuer) || !TryValidateManagedUrl(oauth.Issuer, allowLoopbackHttp, policy, out issuerUri) ||
                string.IsNullOrWhiteSpace(oauth.ClientId) || oauth.ClientId.Length > 256)
                throw new ArgumentException("OAuth 配置不完整。", nameof(row));
            issuer = oauth.Issuer;
            clientId = oauth.ClientId;
            authMethod = oauth.TokenEndpointAuthMethod;
            scopes = [.. (oauth.Scopes ?? []).Where(IsScopeToken).Distinct(StringComparer.Ordinal)];
        }

        var installKind = row.InstallKind is "http" or "npx" or "uvx" or "api_to_mcp" ? row.InstallKind : "http";
        var deploymentMode = row.DeploymentMode is "direct" or "on_demand" or "warm" ? row.DeploymentMode : "direct";

        return new ConnectorRegistration
        {
            Id = row.Id,
            DisplayName = row.DisplayName,
            Summary = row.Summary,
            Origin = row.Origin,
            SourceKind = "managed",
            InstallKind = installKind,
            DeploymentMode = deploymentMode,
            ConfigJson = row.ConfigJson ?? "{}",
            ApiSpecJson = row.ApiSpecJson ?? "{}",
            SecretBundleRef = row.SecretBundleRef,
            ProtectedSecretBundle = row.ProtectedSecretBundle,
            AuthMode = authMode,
            Resource = row.ResourceUrl,
            ResourceUri = resourceUri,
            Issuer = issuer,
            IssuerUri = issuerUri,
            ClientId = clientId,
            ClientSecretRef = authMode == "oauth_delegated" ? row.SecretRef : null,
            TokenEndpointAuthMethod = authMethod,
            Scopes = scopes,
            CredentialHeader = row.CredentialHeader,
            CredentialPrefix = row.CredentialPrefix,
            StaticSecretRef = authMode == "static_credential" ? row.SecretRef : null,
            ProtectedSecret = row.ProtectedSecret,
            Addresses = policy
        };
    }

    internal static bool TryValidateManagedUrl(string? text, bool allowLoopbackHttp, ConnectorAddressPolicy policy, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrEmpty(text) || text.Length > 2048 ||
            text.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) || character is '\\' or '?' or '#') ||
            !Uri.TryCreate(text, UriKind.Absolute, out var parsed) || HasUserInfo(parsed) || parsed.Query.Length != 0 ||
            parsed.Fragment.Length != 0 || !HasValidHost(parsed))
            return false;
        if (!(parsed.Scheme == Uri.UriSchemeHttps || allowLoopbackHttp && parsed.Scheme == Uri.UriSchemeHttp && IsLoopbackHost(parsed)))
            return false;
        if (parsed.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 && IPAddress.TryParse(parsed.DnsSafeHost, out var literal) &&
            policy.Judge(literal) != AddressVerdict.Allowed)
            return false;
        uri = parsed;
        return true;
    }

    /// <summary>
    /// 出网与端点地址的 scheme 与主机形状规则：HTTPS；只有 <see cref="AllowLoopbackHttp"/> 时，主机是回环的地址可以用 HTTP。
    /// 不带用户信息（含空用户信息 <c>https://@host</c>）与片段；IDN 主机名可转换且长度不超过 255。
    /// 只管 scheme 与形状；地址放不放行由出网组件在连的时候核。
    /// </summary>
    internal bool IsAllowedEndpoint(Uri uri) =>
        uri.IsAbsoluteUri && !HasUserInfo(uri) && uri.Fragment.Length == 0 && HasValidHost(uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || AllowLoopbackHttp && uri.Scheme == Uri.UriSchemeHttp && IsLoopbackHost(uri));

    // .NET Uri 对 "https://@host/" 的 UserInfo 与 GetLeftPart(Authority) 都会抹掉空的 '@'，再核一遍原始 authority 里有没有 '@'。
    internal static bool HasUserInfo(Uri uri)
    {
        if (uri.UserInfo.Length != 0) return true;
        var raw = uri.OriginalString;
        var schemeEnd = raw.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0) return false;
        var start = schemeEnd + 3;
        var end = raw.IndexOfAny(['/', '?', '#'], start);
        var authority = end < 0 ? raw.AsSpan(start) : raw.AsSpan(start, end - start);
        return authority.Contains('@');
    }

    // 核主机类型与 IDN 主机名长度（DNS 上限 255），免得把超长或坏 IDN 交给 Dns.GetHostAddressesAsync 抛 ArgumentOutOfRangeException。
    internal static bool HasValidHost(Uri uri)
    {
        if (uri.Host.Length == 0 || uri.HostNameType == UriHostNameType.Unknown) return false;
        try
        {
            var idn = uri.IdnHost;
            return idn.Length is > 0 and <= 255;
        }
        catch (Exception error) when (error is UriFormatException or ArgumentException)
        {
            return false;
        }
    }

    // 避开 .NET Uri 把裸主机名 "loopback" 规范成 Host="localhost" 且 IsLoopback=true 的怪癖：
    // IP 字面量看 IsLoopback，主机名要求规范后的 Host 与原始 authority 里的主机名都是 localhost。
    internal static bool IsLoopbackHost(Uri uri)
    {
        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6) return uri.IsLoopback;
        if (!uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return false;
        var raw = uri.OriginalString;
        var schemeEnd = raw.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0) return true;
        var start = schemeEnd + 3;
        var end = raw.IndexOfAny(['/', '?', '#'], start);
        var authority = end < 0 ? raw.AsSpan(start) : raw.AsSpan(start, end - start);
        var colon = authority.IndexOf(':');
        var rawHost = colon < 0 ? authority : authority[..colon];
        return rawHost.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"\A[a-z][a-z0-9-]{0,39}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex IdPattern();

    // RFC 6749 §3.3 的 scope-token：%x21 / %x23-5B / %x5D-7E。
    [GeneratedRegex(@"\A[\x21\x23-\x5B\x5D-\x7E]{1,128}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ScopePattern();

    internal static bool IsScopeToken(string? value) => value is not null && ScopePattern().IsMatch(value);

    /// <summary>
    /// 读并校验登记。没有这个配置节就是空表。<paramref name="allowLoopbackHttp"/> 取 <see cref="IdentityServerOptions.AllowLoopbackHttp"/>
    /// （身份服务的启动校验已经保证它只在开发环境、issuer 是回环地址时为 true）。
    /// </summary>
    internal static ConnectorRegistry Read(IConfiguration? configuration, bool allowLoopbackHttp)
    {
        var proxy = ConnectorProxy.Read(configuration?.GetSection(ConnectorProxy.Section));
        var landing = ReadLandingPath(configuration);
        var section = configuration?.GetSection(Section);
        if (section is null || !section.Exists()) return new ConnectorRegistry([], allowLoopbackHttp, proxy, landing);
        if (!string.IsNullOrEmpty(section.Value)) throw Invalid(section.Path, "要写成数组，每一项登记一个连接器");
        var connectors = new List<ConnectorRegistration>();
        var paths = new List<string>();
        foreach (var entry in section.GetChildren())
        {
            if (!IsIndex(entry.Key)) throw Invalid(entry.Path, "要写成数组，每一项登记一个连接器");
            var connector = ReadEntry(entry, allowLoopbackHttp);
            var duplicate = connectors.FindIndex(existing => existing.Id == connector.Id);
            if (duplicate >= 0) throw Invalid(entry.GetSection("Id").Path, "与 " + paths[duplicate] + " 重复");
            connectors.Add(connector);
            paths.Add(entry.GetSection("Id").Path);
        }
        if (connectors.Count > 0 && landing is null)
            throw Invalid(LandingPathKey, "登记了连接器时必须配置回调落点（站内相对路径，没有缺省值）");
        return new ConnectorRegistry(connectors, allowLoopbackHttp, proxy, landing);
    }

    private static string? ReadLandingPath(IConfiguration? configuration)
    {
        if (configuration is null) return null;
        var section = configuration.GetSection(LandingPathKey);
        if (section.GetChildren().Any()) throw Invalid(LandingPathKey, "要写成字符串");
        if (string.IsNullOrEmpty(section.Value)) return null;
        if (!IdentityAccountOptions.IsLocalPath(section.Value) || section.Value.IndexOfAny(['?', '#']) >= 0)
            throw Invalid(LandingPathKey, "必须是不含查询串与片段的同源站内路径（以单个 / 开头）");
        return section.Value;
    }

    private static ConnectorRegistration ReadEntry(IConfigurationSection entry, bool allowLoopbackHttp)
    {
        if (!string.IsNullOrEmpty(entry.Value)) throw Invalid(entry.Path, "要写成对象，字段见身份服务说明「连接器代持授权」");
        foreach (var field in entry.GetChildren())
            if (!Fields.Contains(field.Key)) throw Invalid(field.Path, "不是登记里的字段");

        var id = Text(entry, "Id", required: true)!;
        if (!IdPattern().IsMatch(id) || id == "admin")
            throw Invalid(entry.GetSection("Id").Path, "要以小写字母开头，只含小写字母、数字与连字符，至多 40 个字符；admin 保留不用");

        var displayName = Text(entry, "DisplayName", required: true)!;
        if (string.IsNullOrWhiteSpace(displayName) || displayName.Length > 64 || displayName.Any(char.IsControl))
            throw Invalid(entry.GetSection("DisplayName").Path, "要是 1–64 个字符、不含控制字符的名字");

        var clientId = Text(entry, "ClientId", required: true)!;
        if (clientId.Length > 256 || clientId.Any(character => character is < '\x20' or > '\x7e') || clientId.Trim() != clientId)
            throw Invalid(entry.GetSection("ClientId").Path, "要是 1–256 个可见的 ASCII 字符，首尾不带空格");

        var secretRef = Text(entry, "ClientSecretRef", required: false);
        if (secretRef is not null && (!SecretReference.IsValid(secretRef) || SecretReference.Parse(secretRef).Scope != "platform"))
            throw Invalid(entry.GetSection("ClientSecretRef").Path, "要是平台的密钥引用（secretRef://platform/…）；连接器由平台登记，不收租户或开发域的引用");

        var method = Text(entry, "TokenEndpointAuthMethod", required: false);
        var methodPath = entry.GetSection("TokenEndpointAuthMethod").Path;
        if (method is not (null or "client_secret_basic" or "client_secret_post" or "none"))
            throw Invalid(methodPath, "只能是 client_secret_basic、client_secret_post 或 none");
        if (secretRef is not null && method == "none") throw Invalid(methodPath, "配了 ClientSecretRef 就不能是 none");
        if (secretRef is null && method is "client_secret_basic" or "client_secret_post") throw Invalid(methodPath, "没有配 ClientSecretRef 的公开客户端只能是 none");

        var scopes = new List<string>();
        foreach (var (path, value) in List(entry, "Scopes"))
        {
            if (!IsScopeToken(value)) throw Invalid(path, "不是合规的授权范围（RFC 6749 §3.3 的 scope-token，至多 128 个字符）");
            if (scopes.Contains(value, StringComparer.Ordinal)) throw Invalid(path, "重复");
            scopes.Add(value);
        }
        if (scopes.Count > 32) throw Invalid(entry.GetSection("Scopes").Path, "至多 32 项");

        var allowed = new List<IPAddress>();
        foreach (var (path, value) in List(entry, "AllowedInternalAddresses"))
        {
            if (!ConnectorAddressPolicy.TryParseSingle(value, out var address))
                throw Invalid(path, "只收单个 IP 地址的标准写法：不收网段、主机名、端口与 zone，IPv4 写成不带前导零的四段十进制");
            if (ConnectorAddressPolicy.AllowListProblem(address) is { } problem) throw Invalid(path, problem);
            if (!allowed.Contains(address)) allowed.Add(address);
        }
        var policy = new ConnectorAddressPolicy(allowed);

        var (resource, resourceUri) = Url(entry, "Resource", allowLoopbackHttp, policy);
        var (issuer, issuerUri) = Url(entry, "Issuer", allowLoopbackHttp, policy);
        return new ConnectorRegistration
        {
            Id = id,
            DisplayName = displayName,
            Resource = resource,
            ResourceUri = resourceUri,
            Issuer = issuer,
            IssuerUri = issuerUri,
            ClientId = clientId,
            ClientSecretRef = secretRef,
            TokenEndpointAuthMethod = method,
            Scopes = [.. scopes],
            Addresses = policy
        };
    }

    // 资源地址与 issuer：绝对地址，HTTPS（回环地址上的 HTTP 照 AllowLoopbackHttp 的规矩），不带用户信息、查询串与片段（RFC 8414 §2 对 issuer 的要求，
    // 资源地址照同一条，代发只发往这个地址、不拼别的）。主机写成 IP 字面量时，启动就按这个连接器的地址规则核：云元数据地址与没放行的内网地址起不来。
    private static (string Text, Uri Uri) Url(IConfigurationSection entry, string name, bool allowLoopbackHttp, ConnectorAddressPolicy policy)
    {
        var path = entry.GetSection(name).Path;
        var text = Text(entry, name, required: true)!;
        if (text.Length > 2048 || text.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) || character is '\\' or '?' or '#') ||
            !Uri.TryCreate(text, UriKind.Absolute, out var uri) || HasUserInfo(uri) || uri.Query.Length != 0 || uri.Fragment.Length != 0 || !HasValidHost(uri))
            throw Invalid(path, "要是不带用户信息、查询串与片段的绝对地址");
        if (!(uri.Scheme == Uri.UriSchemeHttps || allowLoopbackHttp && uri.Scheme == Uri.UriSchemeHttp && IsLoopbackHost(uri)))
            throw Invalid(path, "要用 HTTPS（只有开发环境、身份服务的 issuer 是回环地址并打开 AllowLoopbackHttp 时，回环地址上可以用 HTTP）");
        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 && IPAddress.TryParse(uri.DnsSafeHost, out var literal) &&
            policy.Judge(literal) != AddressVerdict.Allowed)
            throw Invalid(path, "的主机是没有明写放行的内网地址或云元数据地址（D25.13）");
        return (text, uri);
    }

    private static string? Text(IConfigurationSection entry, string name, bool required)
    {
        var field = entry.GetSection(name);
        if (field.GetChildren().Any()) throw Invalid(field.Path, "要写成字符串");
        if (!string.IsNullOrEmpty(field.Value)) return field.Value;
        return required ? throw Invalid(field.Path, "必填") : null;
    }

    private static List<(string Path, string Value)> List(IConfigurationSection entry, string name)
    {
        var field = entry.GetSection(name);
        if (!string.IsNullOrEmpty(field.Value)) throw Invalid(field.Path, "要写成数组");
        var items = new List<(string, string)>();
        foreach (var item in field.GetChildren())
        {
            if (!IsIndex(item.Key) || item.GetChildren().Any() || string.IsNullOrEmpty(item.Value)) throw Invalid(item.Path, "要写成字符串的数组");
            items.Add((item.Path, item.Value));
        }
        return items;
    }

    private static bool IsIndex(string key) => int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private static InvalidOperationException Invalid(string path, string problem) => new("身份服务配置 " + path + "：" + problem + "。");
}

/// <summary>宿主启动时读一次连接器的登记：登记不合规，宿主起不来（ADR-025 §4.1）。读登记不访问对方。</summary>
internal sealed class ConnectorRegistryCheck(ConnectorRegistry registry) : IHostedService
{
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        GC.KeepAlive(registry);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
