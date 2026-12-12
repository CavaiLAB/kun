using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kun.Testing;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using static Kun.Identity.Server.Tests.OrgConsoleTests;

namespace Kun.Identity.Server.Tests;

public sealed class WeaverE9ConnectorTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string[] MetadataIps = ["169.254.169.254"];
    private static readonly string[] AllowedPrivateIps = ["10.20.30.40"];

    [Fact]
    public async Task 泛微E9真实RSA握手_拉取分部部门岗位与主次兼职人员_双模式单点登录_离职同步实时吊销在线会话()
    {
        await using var weaver = await MockWeaverE9Server.StartAsync();
        await using var host = await OrgConsoleTests.Start(postgres);
        var (tenant, _, admin) = await OrgConsoleTests.AdminAsync(host);
        _ = await OrgConsoleTests.RootAsync(admin, tenant);

        // 1. SSRF 与内网白名单防护校验：未显式放行的私网 IP 与云元数据网段一律拒绝保存。
        var blockedPrivate = await RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/weaver", new
        {
            enabled = true,
            displayName = "泛微 OA",
            baseUrl = "http://10.20.30.40:8080",
            allowHttp = true,
            allowedInternalIps = Array.Empty<string>(),
            directorySyncEnabled = true,
            syncAppId = MockWeaverE9Server.ExpectedAppId
        });
        Assert.Equal(HttpStatusCode.BadRequest, blockedPrivate.Status);
        Assert.Equal("INPUT_INVALID", blockedPrivate.Body.GetProperty("code").GetString());

        var blockedMetadata = await RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/weaver", new
        {
            enabled = false,
            displayName = "泛微 OA",
            baseUrl = "",
            allowHttp = true,
            allowedInternalIps = MetadataIps
        });
        Assert.Equal(HttpStatusCode.BadRequest, blockedMetadata.Status);
        Assert.Equal("INPUT_INVALID", blockedMetadata.Body.GetProperty("code").GetString());

        // 2. 保存泛微 Ecology 9 连接与 OAuth2 单点登录配置。
        var saved = await RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/weaver", new
        {
            enabled = true,
            displayName = "泛微 OA",
            baseUrl = weaver.BaseUrl,
            allowHttp = true,
            allowedInternalIps = AllowedPrivateIps,
            directorySyncEnabled = true,
            syncAppId = MockWeaverE9Server.ExpectedAppId,
            accountMatchRule = "loginid",
            autoSyncIntervalMinutes = 30,
            ssoEnabled = true,
            ssoMode = "oauth2",
            ssoClientId = "jiangxin-client",
            ssoClientSecret = "weaver-oauth-secret",
            subjectField = "loginid"
        });
        Assert.Equal(HttpStatusCode.OK, saved.Status);
        Assert.True(saved.Body.GetProperty("hasSsoSecret").GetBoolean());
        Assert.False(saved.Body.GetProperty("hasSyncRegistration").GetBoolean());
        Assert.EndsWith("/connect/callback/weaver", saved.Body.GetProperty("callbackUri").GetString(), StringComparison.Ordinal);
        var rev1 = saved.Body.GetProperty("revision").GetInt64();

        // 3. 显式触发 RSA 2048 位 /api/ec/dev/auth/regist 注册握手 + /probe 连通性探测。
        var registered = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/weaver/register", new { });
        Assert.Equal(HttpStatusCode.OK, registered.Status);
        Assert.True(registered.Body.GetProperty("ok").GetBoolean());
        Assert.True(registered.Body.GetProperty("connector").GetProperty("hasSyncRegistration").GetBoolean());

        var probed = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/weaver/probe", new { });
        Assert.Equal(HttpStatusCode.OK, probed.Status);
        Assert.True(probed.Body.GetProperty("ok").GetBoolean());
        Assert.Equal(2, probed.Body.GetProperty("sampleSubcompanyCount").GetInt32());

        // 4. 首次全量同步组织架构与主/次兼职人员（含纯数字 loginid 人员）。
        var synced = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/weaver/sync", new { });
        Assert.Equal(HttpStatusCode.OK, synced.Status);
        Assert.True(synced.Body.GetProperty("ok").GetBoolean());
        var summary1 = synced.Body.GetProperty("summary");
        Assert.Equal(2, summary1.GetProperty("subcompanies").GetInt32());
        Assert.Equal(3, summary1.GetProperty("departments").GetInt32());
        Assert.Equal(2, summary1.GetProperty("positions").GetInt32());
        Assert.Equal(2, summary1.GetProperty("activeMembers").GetInt32());
        Assert.Equal(1, summary1.GetProperty("skippedOffboarded").GetInt32());
        Assert.Equal(2, summary1.GetProperty("preboundIdentities").GetInt32());

        // 核对张三的主部门、兼职次账号挂靠部门岗位及社交身份预绑定。
        var membersResp = await RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/members?q=张三");
        Assert.Equal(HttpStatusCode.OK, membersResp.Status);
        var zhangsan = Assert.Single(membersResp.Body.GetProperty("items").EnumerateArray());
        var zhangsanMemberId = zhangsan.GetProperty("membershipId").GetGuid();
        Assert.Equal("电气工程组", zhangsan.GetProperty("primaryOrgName").GetString());
        Assert.Contains(zhangsan.GetProperty("secondaryOrgNames").EnumerateArray(), x => x.GetString() == "控制算法室");

        var socialsResp = await RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/members/{zhangsanMemberId}/socials");
        Assert.Equal(HttpStatusCode.OK, socialsResp.Status);
        var weaverSocial = Assert.Single(socialsResp.Body.GetProperty("items").EnumerateArray(),
            x => x.GetProperty("connectorId").GetString() == "weaver");
        Assert.True(weaverSocial.GetProperty("bound").GetBoolean());
        Assert.Equal("zhangsan", weaverSocial.GetProperty("subject").GetString());

        // 5. 登录页连接器目录自动挂载泛微 OA，张三经泛微 OAuth2 授权码回调免绑号直登。
        var zsBrowser = host.NewBrowser();
        var connectors = await zsBrowser.Json(HttpMethod.Get, "api/identity/connectors?tenant=factory");
        Assert.Equal(HttpStatusCode.OK, connectors.Status);
        Assert.Contains(connectors.Body.GetProperty("items").EnumerateArray(),
            c => c.GetProperty("id").GetString() == "weaver" && c.GetProperty("display_name").GetString() == "泛微 OA");

        var oauthBegin = await zsBrowser.Begin("factory", "weaver");
        Assert.StartsWith(weaver.BaseUrl + "/papi/sso/oauth2.0/authorize?", oauthBegin.RedirectUri, StringComparison.Ordinal);
        var oauthQuery = QueryHelpers.ParseQuery(new Uri(oauthBegin.RedirectUri).Query);
        var oauthState = oauthQuery["state"].ToString();
        var oauthCallback = new Uri($"{host.Issuer}connect/callback/weaver?code=code-zhangsan&state={Uri.EscapeDataString(oauthState)}");
        var oauthFlow = await zsBrowser.Follow(oauthCallback, "weaver");
        Assert.True(zsBrowser.HasAccountCookie);
        Assert.Equal("done", (await zsBrowser.View(oauthFlow)).GetProperty("next").GetString());
        Assert.Equal(zhangsanMemberId, (await zsBrowser.Json(HttpMethod.Get, "api/identity/me")).Body.GetProperty("membership_id").GetGuid());

        // 6. 热切换为泛微 E9 统一认证 Token 模式（/ssologin/checkToken），李四（纯数字 loginid = 202601）免绑号直登。
        var currentCfg = await RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/weaver");
        var revBeforeSsoSwitch = currentCfg.Body.GetProperty("revision").GetInt64();
        Assert.True(revBeforeSsoSwitch > rev1);

        var switched = await RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/weaver", new
        {
            revision = revBeforeSsoSwitch,
            enabled = true,
            displayName = "泛微 OA",
            baseUrl = weaver.BaseUrl,
            allowHttp = true,
            allowedInternalIps = AllowedPrivateIps,
            directorySyncEnabled = true,
            syncAppId = MockWeaverE9Server.ExpectedAppId,
            accountMatchRule = "loginid",
            autoSyncIntervalMinutes = 0,
            ssoEnabled = true,
            ssoMode = "e9_token",
            ssoClientId = "jiangxin-e9",
            authorizePath = "/wui/index.html",
            tokenPath = "/ssologin/checkToken",
            subjectField = "loginid"
        });
        Assert.Equal(HttpStatusCode.OK, switched.Status);
        Assert.Equal("e9_token", switched.Body.GetProperty("ssoMode").GetString());

        var lsBrowser = host.NewBrowser();
        var e9Begin = await lsBrowser.Begin("factory", "weaver");
        Assert.StartsWith(weaver.BaseUrl + "/wui/index.html?", e9Begin.RedirectUri, StringComparison.Ordinal);
        var e9Query = QueryHelpers.ParseQuery(new Uri(e9Begin.RedirectUri).Query);
        var e9State = e9Query["state"].ToString();
        var e9Callback = new Uri($"{host.Issuer}connect/callback/weaver?ssoToken=tk-202601&loginid=202601&state={Uri.EscapeDataString(e9State)}");
        var e9Flow = await lsBrowser.Follow(e9Callback, "weaver");
        Assert.True(lsBrowser.HasAccountCookie);
        Assert.Equal("done", (await lsBrowser.View(e9Flow)).GetProperty("next").GetString());
        var lisiMe = await lsBrowser.Json(HttpMethod.Get, "api/identity/me");
        Assert.Equal(HttpStatusCode.OK, lisiMe.Status);
        var lisiMemberId = lisiMe.Body.GetProperty("membership_id").GetGuid();

        // 7. 二次幂等增量同步：张三改名更新、无重复组织岗位；李四在泛微变为离职（status = 5）后自动禁用并即时吊销在线会话。
        weaver.ZhangsanName = "张三（主任工程师）";
        weaver.LisiStatus = "5";

        var resynced = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/weaver/sync", new { });
        Assert.Equal(HttpStatusCode.OK, resynced.Status);
        Assert.True(resynced.Body.GetProperty("ok").GetBoolean());
        var summary2 = resynced.Body.GetProperty("summary");
        Assert.Equal(1, summary2.GetProperty("activeMembers").GetInt32());
        Assert.Equal(1, summary2.GetProperty("disabledMembers").GetInt32());
        Assert.Equal(2, resynced.Body.GetProperty("connector").GetProperty("mappedCounts").GetProperty("members").GetInt32());

        var lisiDetail = await RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/members/{lisiMemberId}");
        Assert.Equal(HttpStatusCode.OK, lisiDetail.Status);
        Assert.Equal("disabled", lisiDetail.Body.GetProperty("summary").GetProperty("status").GetString());

        // 李四原先已登录的浏览器会话已被实时吊销，再次请求 /api/identity/me 立即返回 401。
        var revokedMe = await lsBrowser.Json(HttpMethod.Get, "api/identity/me");
        Assert.Equal(HttpStatusCode.Unauthorized, revokedMe.Status);
    }

    private sealed class MockWeaverE9Server : IAsyncDisposable
    {
        internal const string ExpectedAppId = "11111111-2222-4333-8444-555555555555";
        private const string IssuedSecrit = "weaver-negotiated-secrit-9002303";
        private const string IssuedToken = "weaver-rest-token-live";

        private readonly WebApplication _app;
        private readonly RSA _serverRsa;
        private readonly string _spkBase64;

        internal string BaseUrl { get; }
        internal string ZhangsanName { get; set; } = "张三";
        internal string LisiStatus { get; set; } = "0";

        private MockWeaverE9Server(WebApplication app, RSA serverRsa, string spkBase64, string baseUrl)
        {
            _app = app;
            _serverRsa = serverRsa;
            _spkBase64 = spkBase64;
            BaseUrl = baseUrl;
        }

        internal static Task<MockWeaverE9Server> StartAsync() =>
            LoopbackPort.StartAsync(async port =>
            {
                var rsa = RSA.Create(2048);
                var spk = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());
                var baseUrl = $"http://127.0.0.1:{port}";

                var builder = WebApplication.CreateSlimBuilder();
                builder.WebHost.UseUrls(baseUrl);
                builder.Logging.ClearProviders();
                var app = builder.Build();
                var server = new MockWeaverE9Server(app, rsa, spk, baseUrl);
                server.MapRoutes(app);
                await app.StartAsync(Ct);
                return server;
            });

        private void MapRoutes(WebApplication app)
        {
            // 1. /api/ec/dev/auth/regist — 模拟泛微 E9 9.00.2303 真实响应（字段拼写 secrit + spk）。
            app.MapPost("/api/ec/dev/auth/regist", (HttpRequest req) =>
            {
                var appId = req.Headers["appid"].ToString();
                var cpk = req.Headers["cpk"].ToString();
                if (appId != ExpectedAppId || string.IsNullOrWhiteSpace(cpk))
                    return Results.Json(new { msg = "注册失败没有在找到正确的APPID:null", errcode = "1", code = -1, status = false });

                return Results.Json(new
                {
                    msg = "获取成功!",
                    code = 0,
                    secrit = IssuedSecrit,
                    spk = _spkBase64,
                    status = true
                });
            });

            // 2. /api/ec/dev/auth/applytoken — 服务端真实使用 RSA PKCS#1 私钥解密客户端发来的 secret 头！
            app.MapPost("/api/ec/dev/auth/applytoken", (HttpRequest req) =>
            {
                var appId = req.Headers["appid"].ToString();
                var encryptedSecret = req.Headers["secret"].ToString();
                if (appId != ExpectedAppId || !TryRsaDecrypt(encryptedSecret, out var plain) || plain != IssuedSecrit)
                    return Results.Json(new { msg = "secret解密失败,请检查加密内容.", code = -1, status = false });

                return Results.Json(new { msg = "获取成功!", code = 0, token = IssuedToken, status = true });
            });

            // 3. 泛微 HR 四类分页同步接口（校验 appid、token 及 RSA 加密的 userid 头）。
            app.MapPost("/api/hrm/resful/getHrmsubcompanyWithPage", async (HttpRequest req) =>
            {
                if (!VerifyHrmHeaders(req)) return UnauthorizedHrm();
                var page = await ReadPageAsync(req);
                var list = page == 1
                    ? new object[]
                    {
                        new { subcompanyid = "10", subcompanyname = "华东智造分部", subcompanycode = "SC_EAST", supsubcomid = "0", showorder = 1, canceled = "0" },
                        new { subcompanyid = "11", subcompanyname = "智能控制分部", subcompanycode = "SC_CTRL", supsubcomid = "10", showorder = 2, canceled = "0" }
                    }
                    : Array.Empty<object>();
                return Results.Json(new { code = "0", data = new { total = 2, dataList = list } });
            });

            app.MapPost("/api/hrm/resful/getHrmdepartmentWithPage", async (HttpRequest req) =>
            {
                if (!VerifyHrmHeaders(req)) return UnauthorizedHrm();
                var page = await ReadPageAsync(req);
                var list = page == 1
                    ? new object[]
                    {
                        new { departmentid = "101", departmentname = "总装车间", departmentcode = "DEPT_ASM", subcompanyid1 = "10", supdepid = "0", showorder = 1, canceled = "0" },
                        new { departmentid = "102", departmentname = "电气工程组", departmentcode = "DEPT_ELEC", subcompanyid1 = "10", supdepid = "101", showorder = 2, canceled = "0" },
                        new { departmentid = "103", departmentname = "控制算法室", departmentcode = "DEPT_ALG", subcompanyid1 = "11", supdepid = "0", showorder = 1, canceled = "0" }
                    }
                    : Array.Empty<object>();
                return Results.Json(new { code = "0", data = new { total = 3, dataList = list } });
            });

            app.MapPost("/api/hrm/resful/getHrmJobtitleInfoWithPage", async (HttpRequest req) =>
            {
                if (!VerifyHrmHeaders(req)) return UnauthorizedHrm();
                var page = await ReadPageAsync(req);
                var list = page == 1
                    ? new object[]
                    {
                        new { jobtitleid = "201", jobtitlename = "电气工艺师", jobtitlecode = "JOB_ELEC", jobdepartmentid = "102", canceled = "0" },
                        new { jobtitleid = "202", jobtitlename = "算法架构师", jobtitlecode = "JOB_ALG", jobdepartmentid = "103", canceled = "0" }
                    }
                    : Array.Empty<object>();
                return Results.Json(new { code = "0", data = new { total = 2, dataList = list } });
            });

            app.MapPost("/api/hrm/resful/getHrmUserInfoWithPage", async (HttpRequest req) =>
            {
                if (!VerifyHrmHeaders(req)) return UnauthorizedHrm();
                var page = await ReadPageAsync(req);
                var list = page == 1
                    ? new object[]
                    {
                        new
                        {
                            userid = "1001", loginid = "zhangsan", workcode = "EMP001", lastname = ZhangsanName,
                            sex = "0", email = "zhangsan@example.test", mobile = "13800001111",
                            subcompanyid1 = "10", departmentid = "102", jobtitle = "201", status = "1",
                            accounttype = "0", belongto = ""
                        },
                        new
                        {
                            userid = "1002", loginid = "", workcode = "EMP001-B", lastname = ZhangsanName,
                            sex = "0", email = "", mobile = "",
                            subcompanyid1 = "11", departmentid = "103", jobtitle = "202", status = "1",
                            accounttype = "1", belongto = "1001"
                        },
                        new
                        {
                            userid = "1003", loginid = "202601", workcode = "EMP002", lastname = "李四",
                            sex = "1", email = "lisi@example.test", mobile = "13800002222",
                            subcompanyid1 = "10", departmentid = "101", jobtitle = "201", status = LisiStatus,
                            accounttype = "0", belongto = ""
                        },
                        new
                        {
                            userid = "1004", loginid = "retired_user", workcode = "EMP099", lastname = "历史离职员工",
                            sex = "0", email = "", mobile = "",
                            subcompanyid1 = "10", departmentid = "101", jobtitle = "201", status = "5",
                            accounttype = "0", belongto = ""
                        }
                    }
                    : Array.Empty<object>();
                return Results.Json(new { code = "0", data = new { total = 4, dataList = list } });
            });

            // 4. 泛微 OAuth 2.0 单点登录模拟端点。
            app.MapPost("/papi/sso/oauth2.0/accessToken", async (HttpRequest req) =>
            {
                var form = await req.ReadFormAsync(Ct);
                if (form["client_id"] != "jiangxin-client" || form["client_secret"] != "weaver-oauth-secret" || form["code"] != "code-zhangsan")
                    return Results.BadRequest(new { errcode = 1, errmsg = "invalid_grant" });

                return Results.Json(new { access_token = "at-zhangsan-001", expires_in = 3600 });
            });

            app.MapGet("/papi/sso/oauth2.0/profile", (HttpRequest req) =>
            {
                var at = req.Query["access_token"].ToString();
                if (at != "at-zhangsan-001") return Results.Unauthorized();
                return Results.Json(new
                {
                    code = 0,
                    data = new
                    {
                        id = "1001",
                        attributes = new { userid = "1001", loginid = "zhangsan", workcode = "EMP001", lastname = ZhangsanName, email = "zhangsan@example.test" }
                    }
                });
            });

            // 5. 泛微 E9 原生 /ssologin/checkToken 统一认证令牌核验端点（返回纯文本 "true" / "false"）。
            app.MapPost("/ssologin/checkToken", async (HttpRequest req) =>
            {
                var form = await req.ReadFormAsync(Ct);
                var ok = form["appid"] == "jiangxin-e9" && form["ssoToken"] == "tk-202601" && form["loginid"] == "202601";
                return Results.Text(ok ? "true" : "false", "text/plain");
            });
        }

        private bool VerifyHrmHeaders(HttpRequest req) =>
            req.Headers["appid"].ToString() == ExpectedAppId &&
            req.Headers["token"].ToString() == IssuedToken &&
            TryRsaDecrypt(req.Headers["userid"].ToString(), out var uid) &&
            uid == "1";

        private static IResult UnauthorizedHrm() =>
            Results.Json(new { msg = "无权限访问!", code = "-1" });

        private bool TryRsaDecrypt(string base64Cipher, out string plain)
        {
            plain = "";
            if (string.IsNullOrWhiteSpace(base64Cipher)) return false;
            try
            {
                var bytes = Convert.FromBase64String(base64Cipher);
                plain = Encoding.UTF8.GetString(_serverRsa.Decrypt(bytes, RSAEncryptionPadding.Pkcs1));
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static async Task<int> ReadPageAsync(HttpRequest req)
        {
            using var reader = new StreamReader(req.Body, Encoding.UTF8);
            var raw = await reader.ReadToEndAsync();
            if (string.IsNullOrWhiteSpace(raw)) return 1;
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("params", out var p) && p.TryGetProperty("curpage", out var cp))
                return cp.ValueKind == JsonValueKind.Number ? cp.GetInt32() : int.Parse(cp.GetString() ?? "1", System.Globalization.CultureInfo.InvariantCulture);
            if (doc.RootElement.TryGetProperty("curpage", out var rootCp))
                return rootCp.ValueKind == JsonValueKind.Number ? rootCp.GetInt32() : int.Parse(rootCp.GetString() ?? "1", System.Globalization.CultureInfo.InvariantCulture);
            return 1;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            _serverRsa.Dispose();
        }
    }
}
