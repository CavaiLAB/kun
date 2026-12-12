using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Kun.Runtime;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server;

internal sealed record WeaverSyncSecretBundle(string Spk, string Secrit, DateTimeOffset RegisteredAt)
{
    public override string ToString() => "WeaverSyncSecretBundle(redacted)";
}

internal sealed record WeaverSubcompanyItem(
    string Id,
    string Name,
    string Code,
    string? ParentSubcompanyId,
    int SortOrder,
    bool Canceled);

internal sealed record WeaverDepartmentItem(
    string Id,
    string Name,
    string Code,
    string? SubcompanyId,
    string? ParentDepartmentId,
    int SortOrder,
    bool Canceled);

internal sealed record WeaverJobTitleItem(
    string Id,
    string Name,
    string Code,
    string? DepartmentId,
    bool Canceled);

internal sealed record WeaverUserItem(
    string Id,
    string LoginId,
    string WorkCode,
    string FullName,
    string Gender,
    string? Email,
    string? Mobile,
    string? Telephone,
    string? SubcompanyId,
    string? DepartmentId,
    string? JobTitleId,
    string? ManagerId,
    string Status,
    bool IsSecondaryAccount,
    string? PrimaryUserId);

internal sealed record WeaverDirectorySnapshot(
    IReadOnlyList<WeaverSubcompanyItem> Subcompanies,
    IReadOnlyList<WeaverDepartmentItem> Departments,
    IReadOnlyList<WeaverJobTitleItem> JobTitles,
    IReadOnlyList<WeaverUserItem> Users);

internal sealed record WeaverProbeResult(
    bool Ok,
    string Stage,
    string Message,
    int? SampleSubcompanyCount = null);

/// <summary>
/// 泛微 Ecology 9（9.00.2303 等版本）协议客户端：
/// 负责 RSA 注册握手（/api/ec/dev/auth/regist）、短期令牌换取（/api/ec/dev/auth/applytoken）
/// 及分部、部门、岗位、人员四类 HR 标准分页接口拉取，出站统一经 <see cref="ConnectorAddressPolicy"/> 防护 SSRF 与 DNS 重绑定。
/// </summary>
internal static class WeaverE9Client
{
    internal const string ConnectorId = "weaver";
    private const int MaxResponseBytes = 8 * 1024 * 1024;
    private const int PageSize = 100;
    private const int MaxPages = 200;
    private static readonly ConcurrentDictionary<string, (string Token, DateTimeOffset ExpiresAt)> TokenCache = new(StringComparer.Ordinal);

    // 测试可注入自定义出站处理器，生产默认走带地址核验的 SocketsHttpHandler。
    internal static Func<bool, ConnectorAddressPolicy, HttpMessageHandler>? CustomHandlerFactory { get; set; }

    internal static void InvalidateToken(string tenantId)
    {
        foreach (var key in TokenCache.Keys)
            if (key.StartsWith(tenantId + ":", StringComparison.Ordinal))
                TokenCache.TryRemove(key, out _);
    }

    internal static (List<string> Ips, ConnectorAddressPolicy Policy) ParseAllowedIps(IReadOnlyList<string>? rawList)
    {
        var allowed = new List<string>();
        var parsed = new List<IPAddress>();
        if (rawList is not null)
        {
            foreach (var raw in rawList)
            {
                var trimmed = raw?.Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;
                if (!ConnectorAddressPolicy.TryParseSingle(trimmed, out var ip) || ConnectorAddressPolicy.AllowListProblem(ip) is not null)
                    throw new ErrorException(new Error(PlatformErrors.InputInvalid) { Errors = [new FieldError(PlatformErrors.ValueNotAllowed, "#/allowedInternalIps")] });
                var normalized = ip.ToString();
                if (!allowed.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                {
                    allowed.Add(normalized);
                    parsed.Add(ip);
                }
            }
        }
        return (allowed, new ConnectorAddressPolicy(parsed));
    }

    internal static bool TryValidateBaseUrl(string? raw, bool allowHttp, bool allowLoopbackHttp, ConnectorAddressPolicy policy, out Uri uri)
    {
        uri = null!;
        var text = raw?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(text) || text.Length > 2048 ||
            text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '\\' or '?' or '#') ||
            !Uri.TryCreate(text, UriKind.Absolute, out var parsed) ||
            ConnectorRegistry.HasUserInfo(parsed) || parsed.Query.Length != 0 || parsed.Fragment.Length != 0 ||
            string.IsNullOrWhiteSpace(parsed.DnsSafeHost) || parsed.DnsSafeHost.Length > 255)
            return false;

        var isLoopback = parsed.IsLoopback;
        var schemeAllowed = parsed.Scheme == Uri.UriSchemeHttps ||
            (parsed.Scheme == Uri.UriSchemeHttp && (allowHttp || (allowLoopbackHttp && isLoopback)));
        if (!schemeAllowed) return false;

        if (parsed.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 &&
            IPAddress.TryParse(parsed.DnsSafeHost, out var literal))
        {
            if (!(allowLoopbackHttp && IPAddress.IsLoopback(literal)) && policy.Judge(literal) != AddressVerdict.Allowed)
                return false;
        }

        uri = parsed;
        return true;
    }

    internal static string NormalizeRelativePath(string? path, string fallback, string pointer)
    {
        var text = string.IsNullOrWhiteSpace(path) ? fallback : path.Trim();
        if (text.Length > 512 || !text.StartsWith('/') || text.StartsWith("//", StringComparison.Ordinal) ||
            text.Contains('\\', StringComparison.Ordinal) || text.Contains('#', StringComparison.Ordinal) || text.Any(char.IsControl))
            throw new ErrorException(new Error(PlatformErrors.InputInvalid) { Errors = [new FieldError(PlatformErrors.ValueNotAllowed, pointer)] });
        return text;
    }

    internal static HttpClient CreateHttpClient(bool allowLoopbackHttp, ConnectorAddressPolicy policy)
    {
        if (CustomHandlerFactory is { } custom)
            return new HttpClient(custom(allowLoopbackHttp, policy), disposeHandler: true) { Timeout = TimeSpan.FromSeconds(30) };

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (ctx, ct) =>
            {
                var host = ctx.DnsEndPoint.Host;
                IPAddress[] addresses;
                if (IPAddress.TryParse(host, out var literal))
                    addresses = [literal];
                else
                    addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);

                if (addresses.Length == 0)
                    throw new ConnectorEgressFailure(EgressReasons.UpstreamFailed);

                foreach (var addr in addresses)
                {
                    var judged = ConnectorAddressPolicy.Judged(addr);
                    if (ConnectorAddressPolicy.IsCloudMetadata(judged))
                        throw new ErrorException(new Error(IdentityErrors.ConnectionAddressNotAllowed));
                    if (allowLoopbackHttp && IPAddress.IsLoopback(judged))
                        continue;
                    if (policy.Judge(judged) != AddressVerdict.Allowed)
                        throw new ErrorException(new Error(IdentityErrors.ConnectionAddressNotAllowed));
                }

                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(addresses[0], ctx.DnsEndPoint.Port), ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
        return new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(30) };
    }

    internal static async Task<(bool Ok, string? Spk, string? Secrit, string Message)> RegisterAsync(
        HttpClient http, Uri baseUri, string appId, CancellationToken ct)
    {
        using var rsa = RSA.Create(2048);
        var cpk = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());
        using var req = new HttpRequestMessage(HttpMethod.Post, BuildEndpoint(baseUri, "/api/ec/dev/auth/regist"));
        req.Headers.TryAddWithoutValidation("appid", appId);
        req.Headers.TryAddWithoutValidation("cpk", cpk);
        req.Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("cpk", cpk)]);

        var (status, body) = await SendBoundedAsync(http, req, ct).ConfigureAwait(false);
        if (status is < 200 or >= 300)
            return (false, null, null, $"泛微 regist 接口返回 HTTP {status}");

        if (!TryParseJson(body, out var doc))
            return (false, null, null, "泛微 regist 接口未返回有效 JSON 响应");

        using (doc)
        {
            var root = doc.RootElement;
            if (IsErrorEnvelope(root, out var errMsg))
                return (false, null, null, string.IsNullOrWhiteSpace(errMsg) ? "泛微 regist 注册被拒绝" : errMsg);

            var spk = GetString(root, "spk") ?? (root.TryGetProperty("data", out var d1) && d1.ValueKind == JsonValueKind.Object ? GetString(d1, "spk") : null);
            // 泛微 E9 标准接口返回字段名为 secrit（官方历史拼写），同时兼容 secret。
            var secrit = GetString(root, "secrit") ?? GetString(root, "secret")
                ?? (root.TryGetProperty("data", out var d2) && d2.ValueKind == JsonValueKind.Object ? (GetString(d2, "secrit") ?? GetString(d2, "secret")) : null);

            if (string.IsNullOrWhiteSpace(spk) || string.IsNullOrWhiteSpace(secrit))
                return (false, null, null, GetString(root, "msg") ?? "泛微 regist 响应缺少 spk 或 secrit 字段");

            return (true, spk.Trim(), secrit.Trim(), "RSA 公钥注册握手成功");
        }
    }

    internal static async Task<(bool Ok, string? Token, string Message)> ApplyTokenAsync(
        HttpClient http, string cacheScopeKey, Uri baseUri, string appId, WeaverSyncSecretBundle bundle, TimeProvider clock, CancellationToken ct, bool bypassCache = false)
    {
        var now = clock.GetUtcNow();
        if (!bypassCache && TokenCache.TryGetValue(cacheScopeKey, out var cached) && cached.ExpiresAt > now.AddMinutes(1))
            return (true, cached.Token, "已命中缓存令牌");

        if (!TryEncryptWithSpk(bundle.Spk, bundle.Secrit, out var encryptedSecret))
        {
            return (false, null, "泛微服务端公钥 spk 格式无效或加密失败，请重新执行注册握手");
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, BuildEndpoint(baseUri, "/api/ec/dev/auth/applytoken"));
        req.Headers.TryAddWithoutValidation("appid", appId);
        req.Headers.TryAddWithoutValidation("secret", encryptedSecret);
        req.Content = new FormUrlEncodedContent([]);

        var (status, body) = await SendBoundedAsync(http, req, ct).ConfigureAwait(false);
        if (status is < 200 or >= 300)
            return (false, null, $"泛微 applytoken 接口返回 HTTP {status}");

        if (!TryParseJson(body, out var doc))
            return (false, null, "泛微 applytoken 接口未返回有效 JSON");

        using (doc)
        {
            var root = doc.RootElement;
            if (IsErrorEnvelope(root, out var errMsg))
                return (false, null, string.IsNullOrWhiteSpace(errMsg) ? "泛微 applytoken 换票失败" : errMsg);

            var token = GetString(root, "token")
                ?? (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object ? GetString(data, "token") : null);
            if (string.IsNullOrWhiteSpace(token))
                return (false, null, GetString(root, "msg") ?? "泛微 applytoken 未返回 token 字段");

            TokenCache[cacheScopeKey] = (token.Trim(), now.AddMinutes(20));
            return (true, token.Trim(), "获取访问令牌成功");
        }
    }

    internal static async Task<WeaverProbeResult> ProbeDirectoryAsync(
        HttpClient http, string cacheScopeKey, Uri baseUri, string appId, WeaverSyncSecretBundle? bundle,
        string subcompanyPath, TimeProvider clock, CancellationToken ct)
    {
        var activeBundle = bundle;
        if (activeBundle is null)
        {
            var reg = await RegisterAsync(http, baseUri, appId, ct).ConfigureAwait(false);
            if (!reg.Ok || reg.Spk is null || reg.Secrit is null)
                return new WeaverProbeResult(false, "regist", reg.Message);
            activeBundle = new WeaverSyncSecretBundle(reg.Spk, reg.Secrit, clock.GetUtcNow());
        }

        var tok = await ApplyTokenAsync(http, cacheScopeKey, baseUri, appId, activeBundle, clock, ct, bypassCache: true).ConfigureAwait(false);
        if (!tok.Ok || tok.Token is null)
            return new WeaverProbeResult(false, "applytoken", tok.Message);

        if (!TryEncryptWithSpk(activeBundle.Spk, "1", out var encryptedUserId))
            return new WeaverProbeResult(false, "applytoken", "泛微服务端公钥 spk 加密 userid 失败");

        var page = await PullPageAsync(http, baseUri, subcompanyPath, appId, tok.Token, encryptedUserId, 1, 5, ct).ConfigureAwait(false);
        if (!page.Ok)
            return new WeaverProbeResult(false, "hrm", page.Message);

        return new WeaverProbeResult(true, "hrm", "泛微 E9 鉴权握手与 HR 组织接口连通正常", page.Items.Count);
    }

    internal static async Task<WeaverDirectorySnapshot> PullDirectoryAsync(
        HttpClient http, string cacheScopeKey, Uri baseUri, string appId, WeaverSyncSecretBundle bundle,
        string subcompanyPath, string departmentPath, string jobTitlePath, string userPath,
        TimeProvider clock, CancellationToken ct)
    {
        var tok = await ApplyTokenAsync(http, cacheScopeKey, baseUri, appId, bundle, clock, ct).ConfigureAwait(false);
        if (!tok.Ok || tok.Token is null)
            throw new InvalidOperationException(tok.Message);

        var token = tok.Token;
        if (!TryEncryptWithSpk(bundle.Spk, "1", out var encryptedUserId))
            throw new InvalidOperationException("泛微服务端公钥 spk 加密 userid 失败");

        var subRaw = await PullAllPagesAsync(http, baseUri, subcompanyPath, appId, token, encryptedUserId, ct).ConfigureAwait(false);
        var deptRaw = await PullAllPagesAsync(http, baseUri, departmentPath, appId, token, encryptedUserId, ct).ConfigureAwait(false);
        var jobRaw = await PullAllPagesAsync(http, baseUri, jobTitlePath, appId, token, encryptedUserId, ct, tolerateNotFound: true).ConfigureAwait(false);
        var userRaw = await PullAllPagesAsync(http, baseUri, userPath, appId, token, encryptedUserId, ct).ConfigureAwait(false);

        var subs = new List<WeaverSubcompanyItem>();
        var seenSubs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in subRaw)
        {
            var id = FirstNonEmpty(item, "id", "subcompanyid");
            var name = FirstNonEmpty(item, "subcompanyname", "fullname", "subcompanydesc", "name");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || !seenSubs.Add(id)) continue;
            var parent = NormalizeRefId(FirstNonEmpty(item, "supsubcomid", "parentid"));
            var code = FirstNonEmpty(item, "subcompanycode", "code") ?? ("weaver.sub." + id);
            var order = ParseInt(FirstNonEmpty(item, "showorder", "dsporder"));
            var canceled = IsCanceled(FirstNonEmpty(item, "canceled"));
            subs.Add(new WeaverSubcompanyItem(id, name, code, parent, order, canceled));
        }

        var depts = new List<WeaverDepartmentItem>();
        var seenDepts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in deptRaw)
        {
            var id = FirstNonEmpty(item, "id", "departmentid");
            var name = FirstNonEmpty(item, "departmentname", "fullname", "departmentmark", "name");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || !seenDepts.Add(id)) continue;
            var subId = NormalizeRefId(FirstNonEmpty(item, "subcompanyid1", "subcompanyid"));
            var parentDept = NormalizeRefId(FirstNonEmpty(item, "supdepid", "parentid"));
            var code = FirstNonEmpty(item, "departmentcode", "code") ?? ("weaver.dept." + id);
            var order = ParseInt(FirstNonEmpty(item, "showorder", "dsporder"));
            var canceled = IsCanceled(FirstNonEmpty(item, "canceled"));
            depts.Add(new WeaverDepartmentItem(id, name, code, subId, parentDept, order, canceled));
        }

        var jobs = new List<WeaverJobTitleItem>();
        var seenJobs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in jobRaw)
        {
            var id = FirstNonEmpty(item, "id", "jobtitleid");
            var name = FirstNonEmpty(item, "jobtitlename", "fullname", "jobtitlemark", "name");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || !seenJobs.Add(id)) continue;
            var deptId = NormalizeRefId(FirstNonEmpty(item, "jobdepartmentid", "departmentid"));
            var code = FirstNonEmpty(item, "jobtitlecode", "code") ?? ("weaver.pos." + id);
            var canceled = IsCanceled(FirstNonEmpty(item, "canceled"));
            jobs.Add(new WeaverJobTitleItem(id, name, code, deptId, canceled));
        }

        var users = new List<WeaverUserItem>();
        var seenUsers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in userRaw)
        {
            var id = FirstNonEmpty(item, "id", "userid");
            var fullName = FirstNonEmpty(item, "lastname", "fullname", "name");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(fullName) || !seenUsers.Add(id)) continue;
            var loginId = FirstNonEmpty(item, "loginid", "account") ?? "";
            var workCode = FirstNonEmpty(item, "workcode") ?? "";
            var sexRaw = FirstNonEmpty(item, "sex", "gender");
            var gender = sexRaw switch
            {
                "0" or "男" or "male" => "male",
                "1" or "女" or "female" => "female",
                _ => "secret"
            };
            var accountType = FirstNonEmpty(item, "accounttype");
            var belongTo = NormalizeRefId(FirstNonEmpty(item, "belongto"));
            var isSecondary = accountType == "1" && belongTo is not null;
            users.Add(new WeaverUserItem(
                Id: id,
                LoginId: loginId,
                WorkCode: workCode,
                FullName: fullName,
                Gender: gender,
                Email: NullIfBlank(FirstNonEmpty(item, "email")),
                Mobile: NullIfBlank(FirstNonEmpty(item, "mobile", "mobilephone")),
                Telephone: NullIfBlank(FirstNonEmpty(item, "telephone")),
                SubcompanyId: NormalizeRefId(FirstNonEmpty(item, "subcompanyid1", "subcompanyid")),
                DepartmentId: NormalizeRefId(FirstNonEmpty(item, "departmentid")),
                JobTitleId: NormalizeRefId(FirstNonEmpty(item, "jobtitle", "jobtitleid")),
                ManagerId: NormalizeRefId(FirstNonEmpty(item, "managerid")),
                Status: FirstNonEmpty(item, "status") ?? "1",
                IsSecondaryAccount: isSecondary,
                PrimaryUserId: belongTo));
        }

        return new WeaverDirectorySnapshot(subs, depts, jobs, users);
    }

    private static bool TryEncryptWithSpk(string spkBase64, string plaintext, out string encryptedBase64)
    {
        encryptedBase64 = "";
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(spkBase64), out _);
            var cipher = rsa.Encrypt(Encoding.UTF8.GetBytes(plaintext), RSAEncryptionPadding.Pkcs1);
            encryptedBase64 = Convert.ToBase64String(cipher);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return false;
        }
    }

    private static async Task<List<JsonElement>> PullAllPagesAsync(
        HttpClient http, Uri baseUri, string path, string appId, string token, string encryptedUserId, CancellationToken ct, bool tolerateNotFound = false)
    {
        var all = new List<JsonElement>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var res = await PullPageAsync(http, baseUri, path, appId, token, encryptedUserId, page, PageSize, ct, tolerateNotFound).ConfigureAwait(false);
            if (!res.Ok) throw new InvalidOperationException(res.Message);
            if (res.Items.Count == 0) break;
            all.AddRange(res.Items);
            if (res.Items.Count < PageSize) break;
        }
        return all;
    }

    private static async Task<(bool Ok, List<JsonElement> Items, string Message)> PullPageAsync(
        HttpClient http, Uri baseUri, string path, string appId, string token, string encryptedUserId, int curPage, int pageSize, CancellationToken ct, bool tolerateNotFound = false)
    {
        var url = BuildEndpoint(baseUri, path);
        var paramsJson = JsonSerializer.Serialize(new { curpage = curPage, pagesize = pageSize });
        var envelopeJson = JsonSerializer.Serialize(new { @params = new { curpage = curPage, pagesize = pageSize } });

        var (status, body) = await PostHrmAsync(http, url, appId, token, encryptedUserId, new StringContent(envelopeJson, Encoding.UTF8, "application/json"), ct).ConfigureAwait(false);
        if (status is 400 or 415 or 500 && !TryParseJson(body, out _))
        {
            (status, body) = await PostHrmAsync(http, url, appId, token, encryptedUserId,
                new FormUrlEncodedContent([new KeyValuePair<string, string>("params", paramsJson)]), ct).ConfigureAwait(false);
        }

        if (tolerateNotFound && status == 404)
            return (true, [], "");

        if (status is < 200 or >= 300)
            return (false, [], $"泛微接口 {path} 返回 HTTP {status}");

        if (!TryParseJson(body, out var doc))
            return (false, [], $"泛微接口 {path} 未返回有效 JSON");

        using (doc)
        {
            var root = doc.RootElement;
            if (IsErrorEnvelope(root, out var errMsg))
                return (false, [], string.IsNullOrWhiteSpace(errMsg) ? $"泛微接口 {path} 返回错误" : errMsg);

            var list = ExtractArray(root);
            return (true, list, "ok");
        }
    }

    private static async Task<(int Status, string Body)> PostHrmAsync(
        HttpClient http, Uri url, string appId, string token, string encryptedUserId, HttpContent content, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        req.Headers.TryAddWithoutValidation("appid", appId);
        req.Headers.TryAddWithoutValidation("token", token);
        req.Headers.TryAddWithoutValidation("userid", encryptedUserId);
        return await SendBoundedAsync(http, req, ct).ConfigureAwait(false);
    }

    internal static async Task<(int Status, string Body)> SendBoundedAsync(HttpClient http, HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.UserAgent.Clear();
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Kun-Weaver-Connector", "1.0"));
        using var resp = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > MaxResponseBytes)
                throw new InvalidOperationException("泛微响应体积超出安全上限");
            buffer.Write(chunk, 0, read);
        }
        return ((int)resp.StatusCode, Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
    }

    internal static Uri BuildEndpoint(Uri baseUri, string relativeOrQuery)
    {
        var baseText = baseUri.AbsoluteUri.TrimEnd('/');
        var path = relativeOrQuery.StartsWith('/') ? relativeOrQuery : "/" + relativeOrQuery;
        return new Uri(baseText + path, UriKind.Absolute);
    }

    internal static bool TryParseJson(string? text, out JsonDocument doc)
    {
        doc = null!;
        if (string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool IsErrorEnvelope(JsonElement root, out string? message)
    {
        message = null;
        if (root.ValueKind != JsonValueKind.Object) return false;
        var msg = SanitizeMessage(GetString(root, "msg") ?? GetString(root, "message") ?? GetString(root, "error_description") ?? GetString(root, "errmsg"));
        if (root.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.False)
        {
            message = msg;
            return true;
        }
        if (root.TryGetProperty("api_status", out var ast) && ast.ValueKind == JsonValueKind.False)
        {
            message = msg;
            return true;
        }
        var code = GetString(root, "code") ?? GetString(root, "errcode");
        if (code is "-1" or "2" or "401" or "403" or "500")
        {
            // 仅当同时不存在正常数据列表时判为错误信封。
            if (ExtractArrayOrNull(root) is null && GetString(root, "token") is null && GetString(root, "spk") is null)
            {
                message = msg;
                return true;
            }
        }
        return false;
    }

    private static List<JsonElement> ExtractArray(JsonElement root) =>
        ExtractArrayOrNull(root) ?? [];

    private static List<JsonElement>? ExtractArrayOrNull(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
            return [.. root.EnumerateArray().Select(e => e.Clone())];
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        foreach (var key in (string[])["dataList", "datas", "list", "items", "rows"])
        {
            if (root.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                return [.. arr.EnumerateArray().Select(e => e.Clone())];
        }
        if (root.TryGetProperty("data", out var data))
        {
            if (data.ValueKind == JsonValueKind.Array)
                return [.. data.EnumerateArray().Select(e => e.Clone())];
            if (data.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in (string[])["dataList", "datas", "list", "items", "rows"])
                {
                    if (data.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                        return [.. arr.EnumerateArray().Select(e => e.Clone())];
                }
            }
        }
        return null;
    }

    internal static string? FirstNonEmpty(JsonElement obj, params string[] keys)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        foreach (var key in keys)
        {
            var v = GetString(obj, key);
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        }
        return null;
    }

    internal static string? GetString(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        if (!obj.TryGetProperty(name, out var prop))
        {
            foreach (var p in obj.EnumerateObject())
            {
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    prop = p.Value;
                    goto ReadValue;
                }
            }
            return null;
        }
    ReadValue:
        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static string? NormalizeRefId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        return trimmed is "0" or "-1" or "null" ? null : trimmed;
    }

    private static int ParseInt(string? raw) =>
        double.TryParse(raw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var n)
            ? Math.Clamp((int)Math.Round(n), -99999, 999999)
            : 0;

    private static bool IsCanceled(string? raw) =>
        raw is "1" or "true" or "True";

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal static string? SanitizeMessage(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var cleaned = new string(raw.Trim().Where(c => !char.IsControl(c)).ToArray());
        return cleaned.Length <= 180 ? cleaned : cleaned[..180];
    }
}

/// <summary>
/// 泛微 Ecology 9 上游身份连接器：实现 <see cref="IIdentityConnector"/>，统一挂入租户 scope 的身份连接器注册表，
/// 复用 <see cref="ConnectorFlowService"/> 的浏览器绑定、state 防重放、外部身份绑定与会话签发流水线。
/// 支持「OAuth2 授权码模式（oauth2）」与「E9 统一认证中心 Token 票据模式（e9_token）」。
/// </summary>
internal sealed record WeaverSsoRuntimeOptions(
    string DisplayName,
    Uri BaseUri,
    bool AllowLoopbackHttp,
    ConnectorAddressPolicy AddressPolicy,
    string SsoMode,
    string ClientId,
    string? ClientSecret,
    string AuthorizePath,
    string TokenPath,
    string ProfilePath,
    string SubjectField)
{
    public override string ToString() => $"WeaverSsoRuntimeOptions({BaseUri.Host}, {SsoMode})";
}

internal sealed class WeaverIdentityConnector : IIdentityConnector
{
    private static readonly Lazy<JsonElement> Schema = new(() =>
    {
        const string json = """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "baseUrl": { "type": "string" },
            "ssoMode": { "type": "string" },
            "clientId": { "type": "string" },
            "clientSecret": {
              "type": "string",
              "x-kun-sensitive": true,
              "pattern": "^secretRef://.+"
            }
          }
        }
        """;
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    });

    private readonly WeaverSsoRuntimeOptions _options;

    internal WeaverIdentityConnector(WeaverSsoRuntimeOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        var displayName = string.IsNullOrWhiteSpace(options.DisplayName) ? "泛微 OA" : options.DisplayName.Trim();
        if (displayName.Length > 64) displayName = displayName[..64];
        Descriptor = new ConnectorDescriptor(
            WeaverE9Client.ConnectorId,
            displayName,
            "weaver",
            [ConnectorTerminals.Pc, ConnectorTerminals.Mobile, ConnectorTerminals.Workbench],
            Schema.Value);
    }

    public ConnectorDescriptor Descriptor { get; }

    public Task<ChallengeResult> BeginSignInAsync(ConnectorContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var endpoint = WeaverE9Client.BuildEndpoint(_options.BaseUri, _options.AuthorizePath);
        var query = _options.SsoMode == "e9_token"
            ? new Dictionary<string, string>
            {
                ["appid"] = _options.ClientId,
                ["redirect_uri"] = context.CallbackUri.AbsoluteUri,
                ["state"] = context.State
            }
            : new Dictionary<string, string>
            {
                ["response_type"] = "code",
                ["client_id"] = _options.ClientId,
                ["redirect_uri"] = context.CallbackUri.AbsoluteUri,
                ["state"] = context.State
            };

        var sep = endpoint.Query.Length > 0 ? '&' : '?';
        var redirect = new Uri(endpoint.AbsoluteUri + sep + string.Join('&',
            query.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value))), UriKind.Absolute);
        return Task.FromResult(new ChallengeResult(redirect, null));
    }

    public async Task<ExternalAssertion> CompleteSignInAsync(ConnectorCallback callback, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        try
        {
            using var http = WeaverE9Client.CreateHttpClient(_options.AllowLoopbackHttp, _options.AddressPolicy);
            return _options.SsoMode == "e9_token"
                ? await CompleteE9TokenAsync(http, callback, cancellationToken).ConfigureAwait(false)
                : await CompleteOAuth2Async(http, callback, cancellationToken).ConfigureAwait(false);
        }
        catch (ErrorException) { throw; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ErrorException(new Error(PlatformErrors.GatewayTimeout));
        }
        catch (Exception)
        {
            throw new ErrorException(new Error(PlatformErrors.BadGateway));
        }
    }

    private async Task<ExternalAssertion> CompleteOAuth2Async(HttpClient http, ConnectorCallback callback, CancellationToken ct)
    {
        if (!callback.Parameters.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code) || code.Length > 2048)
            throw new ErrorException(new Error(PlatformErrors.BadGateway));

        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "authorization_code"),
            new("client_id", _options.ClientId),
            new("code", code),
            new("redirect_uri", callback.Context.CallbackUri.AbsoluteUri)
        };
        if (!string.IsNullOrEmpty(_options.ClientSecret))
            form.Add(new("client_secret", _options.ClientSecret));

        var tokenEndpoint = WeaverE9Client.BuildEndpoint(_options.BaseUri, _options.TokenPath);
        using var tokenReq = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
        {
            Content = new FormUrlEncodedContent(form)
        };
        tokenReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var (tokenStatus, tokenBody) = await WeaverE9Client.SendBoundedAsync(http, tokenReq, ct).ConfigureAwait(false);
        if (tokenStatus == 405)
        {
            var tokenSep = tokenEndpoint.Query.Length > 0 ? '&' : '?';
            var queryText = string.Join('&', form.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));
            using var tokenGet = new HttpRequestMessage(HttpMethod.Get, new Uri(tokenEndpoint.AbsoluteUri + tokenSep + queryText, UriKind.Absolute));
            tokenGet.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            (tokenStatus, tokenBody) = await WeaverE9Client.SendBoundedAsync(http, tokenGet, ct).ConfigureAwait(false);
        }
        if (tokenStatus is < 200 or >= 300)
            throw new ErrorException(new Error(PlatformErrors.BadGateway));

        var accessToken = ExtractAccessToken(tokenBody);
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new ErrorException(new Error(PlatformErrors.BadGateway));

        var profileUri = WeaverE9Client.BuildEndpoint(_options.BaseUri, _options.ProfilePath);
        var sep = profileUri.Query.Length > 0 ? '&' : '?';
        var profileWithQuery = new Uri(profileUri.AbsoluteUri + sep + "access_token=" + Uri.EscapeDataString(accessToken), UriKind.Absolute);
        using var profileReq = new HttpRequestMessage(HttpMethod.Get, profileWithQuery);
        profileReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        profileReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var (profileStatus, profileBody) = await WeaverE9Client.SendBoundedAsync(http, profileReq, ct).ConfigureAwait(false);
        if (profileStatus == 405)
        {
            using var profilePost = new HttpRequestMessage(HttpMethod.Post, profileUri)
            {
                Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("access_token", accessToken)])
            };
            profilePost.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            profilePost.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            (profileStatus, profileBody) = await WeaverE9Client.SendBoundedAsync(http, profilePost, ct).ConfigureAwait(false);
        }
        if (profileStatus is < 200 or >= 300 || !WeaverE9Client.TryParseJson(profileBody, out var doc))
            throw new ErrorException(new Error(PlatformErrors.BadGateway));

        using (doc)
        {
            var root = doc.RootElement;
            if (WeaverE9Client.IsErrorEnvelope(root, out _))
                throw new ErrorException(new Error(PlatformErrors.BadGateway));

            var dataObj = root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object ? data : root;
            var attrObj = dataObj.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object ? attrs : dataObj;
            var subject = ResolveSubject(attrObj, _options.SubjectField) ?? ResolveSubject(dataObj, _options.SubjectField);
            if (string.IsNullOrWhiteSpace(subject))
                throw new ErrorException(new Error(PlatformErrors.BadGateway));

            return BuildAssertion(subject, attrObj, dataObj);
        }
    }

    private async Task<ExternalAssertion> CompleteE9TokenAsync(HttpClient http, ConnectorCallback callback, CancellationToken ct)
    {
        var ssoToken = callback.Parameters.GetValueOrDefault("ssoToken")
            ?? callback.Parameters.GetValueOrDefault("token")
            ?? callback.Parameters.GetValueOrDefault("ticket");
        if (string.IsNullOrWhiteSpace(ssoToken) || ssoToken.Length > 2048)
            throw new ErrorException(new Error(PlatformErrors.BadGateway));

        var callbackLoginId = callback.Parameters.GetValueOrDefault("loginid")
            ?? callback.Parameters.GetValueOrDefault("userid")
            ?? callback.Parameters.GetValueOrDefault("workcode");

        var form = new List<KeyValuePair<string, string>>
        {
            new("appid", _options.ClientId),
            new("ssoToken", ssoToken),
            new("token", ssoToken)
        };
        if (!string.IsNullOrWhiteSpace(callbackLoginId))
            form.Add(new("loginid", callbackLoginId.Trim()));
        if (!string.IsNullOrEmpty(_options.ClientSecret))
            form.Add(new("secret", _options.ClientSecret));

        using var req = new HttpRequestMessage(HttpMethod.Post, WeaverE9Client.BuildEndpoint(_options.BaseUri, _options.TokenPath))
        {
            Content = new FormUrlEncodedContent(form)
        };
        var (status, body) = await WeaverE9Client.SendBoundedAsync(http, req, ct).ConfigureAwait(false);
        if (status is < 200 or >= 300)
            throw new ErrorException(new Error(PlatformErrors.BadGateway));

        var trimmed = body.Trim();
        if (WeaverE9Client.TryParseJson(trimmed, out var doc))
        {
            using (doc)
            {
                var root = doc.RootElement;
                if (WeaverE9Client.IsErrorEnvelope(root, out _))
                    throw new ErrorException(new Error(PlatformErrors.BadGateway));

                var userObj = root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object ? data : root;
                var subject = ResolveSubject(userObj, _options.SubjectField);
                if (string.IsNullOrWhiteSpace(subject) &&
                    ((root.TryGetProperty("valid", out var v) && v.ValueKind == JsonValueKind.True) ||
                     (root.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.True)) &&
                    !string.IsNullOrWhiteSpace(callbackLoginId))
                {
                    subject = callbackLoginId.Trim();
                }
                if (string.IsNullOrWhiteSpace(subject))
                    throw new ErrorException(new Error(PlatformErrors.BadGateway));

                return BuildAssertion(subject, userObj);
            }
        }

        // 泛微 E9 原生 /ssologin/checkToken 校验通过时直接返回纯文本 "true"，失败返回 "false"。
        if (string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(callbackLoginId))
        {
            var profile = new JsonObject { ["preferred_username"] = callbackLoginId.Trim() };
            return new ExternalAssertion(_options.BaseUri.AbsoluteUri.TrimEnd('/'), callbackLoginId.Trim(), null,
                JsonSerializer.SerializeToElement(profile), [ConnectorFlowService.FederatedAmr]);
        }

        throw new ErrorException(new Error(PlatformErrors.BadGateway));
    }

    private ExternalAssertion BuildAssertion(string subject, JsonElement primaryObj, JsonElement? fallbackObj = null)
    {
        var profile = new JsonObject();
        var name = WeaverE9Client.FirstNonEmpty(primaryObj, "lastname", "name", "fullname", "displayName")
            ?? (fallbackObj is { } fb1 ? WeaverE9Client.FirstNonEmpty(fb1, "lastname", "name", "fullname", "displayName") : null);
        var loginId = WeaverE9Client.FirstNonEmpty(primaryObj, "loginid", "preferred_username", "username", "account")
            ?? (fallbackObj is { } fb2 ? WeaverE9Client.FirstNonEmpty(fb2, "loginid", "preferred_username", "username", "account") : null);
        var email = WeaverE9Client.FirstNonEmpty(primaryObj, "email")
            ?? (fallbackObj is { } fb3 ? WeaverE9Client.FirstNonEmpty(fb3, "email") : null);
        if (!string.IsNullOrWhiteSpace(name) && name.Length <= 200 && !name.Any(char.IsControl))
            profile["name"] = name;
        if (!string.IsNullOrWhiteSpace(loginId) && loginId.Length <= 200 && !loginId.Any(char.IsControl))
            profile["preferred_username"] = loginId;
        if (!string.IsNullOrWhiteSpace(email) && email.Length <= 320 && !email.Any(char.IsControl))
            profile["email"] = email;

        return new ExternalAssertion(
            _options.BaseUri.AbsoluteUri.TrimEnd('/'),
            subject.Trim(),
            null,
            JsonSerializer.SerializeToElement(profile),
            [ConnectorFlowService.FederatedAmr]);
    }

    private static string? ResolveSubject(JsonElement obj, string preferredField)
    {
        var candidates = preferredField switch
        {
            "userid" => new[] { "userid", "id", "sub", "loginid", "workcode" },
            "workcode" => new[] { "workcode", "loginid", "userid", "id", "sub" },
            _ => new[] { "loginid", "preferred_username", "userid", "id", "sub", "workcode" }
        };
        return WeaverE9Client.FirstNonEmpty(obj, candidates);
    }

    private static string? ExtractAccessToken(string body)
    {
        if (WeaverE9Client.TryParseJson(body, out var doc))
        {
            using (doc)
            {
                var root = doc.RootElement;
                if (WeaverE9Client.IsErrorEnvelope(root, out _)) return null;
                return WeaverE9Client.FirstNonEmpty(root, "access_token", "accessToken", "token")
                    ?? (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                        ? WeaverE9Client.FirstNonEmpty(data, "access_token", "accessToken", "token")
                        : null);
            }
        }
        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx <= 0) continue;
            var k = Uri.UnescapeDataString(pair[..idx]);
            if (k is "access_token" or "accessToken")
                return Uri.UnescapeDataString(pair[(idx + 1)..]);
        }
        return null;
    }
}

/// <summary>
/// 按租户 scope 动态挂载泛微登录连接器并调度定时增量组织人员同步。
/// </summary>
internal sealed class WeaverConnectorRuntime : IDisposable
{
    private readonly IdentityAccountContext _context;
    private readonly OrgConsoleService _orgConsole;
    private readonly ConcurrentDictionary<string, IDisposable> _registrations = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _backgroundLoop;

    internal WeaverConnectorRuntime(IdentityAccountContext context, OrgConsoleService orgConsole)
    {
        _context = context;
        _orgConsole = orgConsole;
        _backgroundLoop = RunPeriodicSyncLoopAsync(_cts.Token);
    }

    internal async Task LoadAllAsync(CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var rows = await session.Context.Set<WeaverConnectorConfigRow>().AsNoTracking()
            .Where(x => x.Enabled && x.SsoEnabled)
            .ToArrayAsync(ct).ConfigureAwait(false);
        foreach (var row in rows)
            ApplyRegistration(row);
    }

    internal void ApplyRegistration(WeaverConnectorConfigRow? row)
    {
        if (row is null) return;
        Unregister(row.TenantId);
        if (!row.Enabled || !row.SsoEnabled || string.IsNullOrWhiteSpace(row.BaseUrl) || string.IsNullOrWhiteSpace(row.SsoClientId))
            return;

        try
        {
            var (_, policy) = WeaverE9Client.ParseAllowedIps(DeserializeIps(row.AllowedInternalIpsJson));
            if (!WeaverE9Client.TryValidateBaseUrl(row.BaseUrl, row.AllowHttp, _context.Options.AllowLoopbackHttp, policy, out var baseUri))
                return;

            string? secret = null;
            if (!string.IsNullOrEmpty(row.ProtectedSsoSecret) &&
                _context.Plugin.Services.GetService<IDataProtectionProvider>() is { } dp)
            {
                try
                {
                    secret = dp.CreateProtector("Kun.Identity.WeaverSsoSecret." + row.TenantId).Unprotect(row.ProtectedSsoSecret);
                }
                catch (CryptographicException) { secret = null; }
            }

            var connector = new WeaverIdentityConnector(new WeaverSsoRuntimeOptions(
                DisplayName: row.DisplayName,
                BaseUri: baseUri,
                AllowLoopbackHttp: _context.Options.AllowLoopbackHttp,
                AddressPolicy: policy,
                SsoMode: row.SsoMode,
                ClientId: row.SsoClientId.Trim(),
                ClientSecret: secret,
                AuthorizePath: row.AuthorizePath,
                TokenPath: row.TokenPath,
                ProfilePath: row.ProfilePath,
                SubjectField: row.SubjectField));

            var scoped = _context.Plugin.Scoped(new ScopeKey("tenant", row.TenantId));
            var handle = scoped.IdentityConnectors().Register(WeaverE9Client.ConnectorId, connector);
            _registrations[row.TenantId] = handle;
        }
        catch
        {
            // 单租户历史配置损坏时不阻断其他租户或宿主启动。
        }
    }

    internal void Unregister(string tenantId)
    {
        if (_registrations.TryRemove(tenantId, out var prior))
        {
            try { prior.Dispose(); } catch { /* 卸载幂等 */ }
        }
    }

    private static string[] DeserializeIps(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private async Task RunPeriodicSyncLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    using var neutral = _context.TenantScope(null);
                    await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
                    var now = _context.Now;
                    var candidates = await session.Context.Set<WeaverConnectorConfigRow>().AsNoTracking()
                        .Where(x => x.Enabled && x.DirectorySyncEnabled && x.HasSyncRegistration && x.AutoSyncIntervalMinutes >= 15)
                        .ToArrayAsync(ct).ConfigureAwait(false);

                    foreach (var row in candidates)
                    {
                        if (!Guid.TryParse(row.TenantId, out var tenantId)) continue;
                        var due = row.LastSyncedAt is null || (now - row.LastSyncedAt.Value).TotalMinutes >= row.AutoSyncIntervalMinutes;
                        if (!due) continue;
                        try
                        {
                            await _orgConsole.SyncWeaverDirectoryAsync(tenantId, "weaver.scheduler", ct).ConfigureAwait(false);
                        }
                        catch
                        {
                            // 单租户同步异常已在方法内部落库为 failed，不影响后续租户轮询。
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch { /* 后台周期任务容忍瞬时数据库重连 */ }
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        foreach (var kv in _registrations)
        {
            if (_registrations.TryRemove(kv.Key, out var h))
            {
                try { h.Dispose(); } catch { }
            }
        }
        _cts.Dispose();
    }
}
