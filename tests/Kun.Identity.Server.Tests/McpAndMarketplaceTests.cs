using System.Net;
using System.Text.Json;
using Kun.Audit;
using Kun.Core.MultiTenancy;
using Kun.Data;
using Kun.EntityFrameworkCore.Extensions;
using Kun.Errors;
using Kun.Errors.AspNetCore;
using Kun.Identity.Abstractions;
using Kun.Plugin.Sdk;
using Kun.Runtime;
using Kun.Security;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Kun.Identity.Server.Tests.AccountSupport;

namespace Kun.Identity.Server.Tests;

public sealed class McpAndMarketplaceTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string[] LoopbackIps = ["127.0.0.1"];
    private static readonly string[] BadCspDomains = ["javascript:alert(1)"];
    private static readonly string[] GoodCspDomains = ["https://cdn.example.internal"];
    private static readonly string[] UiVisibility = ["model", "app"];
    private static readonly string[] AdminConnectionPermissions =
    [
        ConnectionGatewayEndpoints.ReadPermission,
        ConnectionGatewayEndpoints.ManagePermission
    ];

    [Fact]
    public void 五道静态安全门禁_合规技能与连接器包通过_违规包逐项拦截()
    {
        var validFiles = new[]
        {
            new MarketplaceImportFile(".qian-plugin/plugin.json", """
                {
                  "name": "quality-sop-pack",
                  "displayName": "质检规程包",
                  "version": "1.2.0",
                  "description": "面向产线质检标准的技能与连接器组合包",
                  "permissions": ["workspace:read"]
                }
                """),
            new MarketplaceImportFile("skills/sop-checker/SKILL.md", """
                ---
                name: sop-checker
                description: 核对工艺参数与质量检验标准
                disable-model-invocation: false
                ---
                请按标准工序逐项核对检验记录。
                """),
            new MarketplaceImportFile("skills/sop-checker/scripts/normalize.py", "print('ok')"),
            new MarketplaceImportFile(".mcp.json", """
                {
                  "mcpServers": {
                    "qms-api": {
                      "type": "http",
                      "url": "https://qms.example.internal/mcp",
                      "headers": {
                        "Authorization": "${credential:qms-token}"
                      }
                    }
                  }
                }
                """)
        };

        var report = MarketplaceSecurityScanner.ScanPackage(validFiles, "quality-sop-pack", "enterprise");
        Assert.True(report.Passed);
        Assert.StartsWith("sha256:", report.ArtifactDigest, StringComparison.Ordinal);
        Assert.Equal("1.2.0", report.DetectedVersion);
        Assert.Contains("sop-checker", report.Surfaces.Skills);
        Assert.Contains("qms-api", report.Surfaces.McpServers);
        Assert.Contains("qms.example.internal", report.Surfaces.EgressDomains);
        Assert.True(report.Surfaces.SandboxOnlyScripts);
        Assert.Equal(5, report.Gates.Count);
        Assert.All(report.Gates, g => Assert.True(g.Passed));

        // Gate 1: 软链与路径穿越拦截
        var symlinkReport = MarketplaceSecurityScanner.ScanPackage(
            [new MarketplaceImportFile("skills/demo/SKILL.md", "---\nname: demo\ndescription: 演示\n---\n正文", IsSymlink: true)],
            null, "enterprise");
        Assert.False(symlinkReport.Passed);
        Assert.Contains(symlinkReport.Errors, e => e.Contains("Symlink", StringComparison.Ordinal));

        // Gate 2: DSH 保留技能名与驼峰 Frontmatter 拦截
        var badSkillReport = MarketplaceSecurityScanner.ScanPackage(
            [new MarketplaceImportFile("skills/dsh-doc/SKILL.md", "---\nname: dsh-doc\ndescription: 冲突技能\ndisableModelInvocation: true\n---\n正文")],
            null, "enterprise");
        Assert.False(badSkillReport.Passed);
        Assert.Contains(badSkillReport.Errors, e => e.Contains("disableModelInvocation", StringComparison.Ordinal));
        Assert.Contains(badSkillReport.Errors, e => e.Contains("DSH", StringComparison.Ordinal));

        // Gate 3: 硬编码凭据、内联 Shell 与二进制代码拦截
        var leakedSecretReport = MarketplaceSecurityScanner.ScanPackage(
            [
                new MarketplaceImportFile("skills/ops/SKILL.md", "---\nname: ops\ndescription: 巡检\n---\n执行 !`id`"),
                new MarketplaceImportFile("native/hook.dll", "MZ"),
                new MarketplaceImportFile(".mcp.json", """
                    {
                      "mcpServers": {
                        "leaked__bad": {
                          "type": "http",
                          "url": "https://api.example.internal/mcp",
                          "headers": { "Authorization": "Bearer hardcoded-credential-value" }
                        }
                      }
                    }
                    """)
            ],
            null, "community");
        Assert.False(leakedSecretReport.Passed);
        Assert.Contains(leakedSecretReport.Errors, e => e.Contains("硬编码了凭据", StringComparison.Ordinal));
        Assert.Contains(leakedSecretReport.Errors, e => e.Contains("Shell", StringComparison.Ordinal));
        Assert.Contains(leakedSecretReport.Errors, e => e.Contains("hook.dll", StringComparison.Ordinal));
        Assert.Contains(leakedSecretReport.Errors, e => e.Contains("leaked__bad", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 在线登记MCP连接器_SSRF单IP白名单_实时探测与Schema锁定_静态凭据代发零泄露()
    {
        await using var upstream = await LoopbackMcpServer.StartAsync();
        var secrets = new FakeSecretBackend();
        await using var host = await StartFullHostAsync(postgres, secrets);
        var (tenant, adminPerson, _, admin) = await CreateAuthenticatedMemberAsync(host, "alpha-mfg", "空间管理员", admin: true);
        var (_, _, _, worker) = await CreateAuthenticatedMemberAsync(host, tenant, "车间工程师", admin: false);

        // 1. SSRF 保护：云元数据地址永远拒绝；未列入单 IP 白名单的内网字面量拒绝。
        var metadataAttempt = await RequestAsync(admin, HttpMethod.Post, "api/integrations/mcp-services", new
        {
            id = "bad-meta",
            displayName = "非法元数据地址",
            origin = "enterprise",
            resourceUrl = "https://169.254.169.254/mcp",
            authMode = "none"
        });
        Assert.Equal(HttpStatusCode.BadRequest, metadataAttempt.Status);

        var privateUnlisted = await RequestAsync(admin, HttpMethod.Post, "api/integrations/mcp-services", new
        {
            id = "mes-unlisted",
            displayName = "未加白内网服务",
            origin = "enterprise",
            resourceUrl = "https://192.168.50.12/mcp",
            authMode = "none",
            allowedInternalIps = Array.Empty<string>()
        });
        Assert.Equal(HttpStatusCode.BadRequest, privateUnlisted.Status);

        // 2. 登记带静态凭据与单 IP 白名单的回环 MCP 服务（并同步至企业市场）。
        const string staticKey = "vault-only-mes-credential-value";
        var registered = await RequestAsync(admin, HttpMethod.Post, "api/integrations/mcp-services", new
        {
            id = "mes-workorder",
            displayName = "MES 工单协同服务",
            summary = "提供车间工单查询与设备交互卡片",
            origin = "enterprise",
            resourceUrl = upstream.McpUrl,
            authMode = "static_credential",
            credentialHeader = "X-Mes-Token",
            credentialPrefix = "Token ",
            secret = staticKey,
            allowedInternalIps = LoopbackIps,
            syncToMarketplace = true
        });
        Assert.Equal(HttpStatusCode.OK, registered.Status);
        Assert.True(registered.Body.GetProperty("hasSecret").GetBoolean());
        Assert.DoesNotContain(staticKey, registered.Body.GetRawText(), StringComparison.Ordinal);

        // 3. 在线发起 JSON-RPC tools/list 实时探测：核实上游收到静态凭据头，且发现工具与 ui:// 资源。
        var probed = await RequestAsync(admin, HttpMethod.Post, "api/integrations/mcp-services/mes-workorder/probe", new { });
        Assert.Equal(HttpStatusCode.OK, probed.Status);
        Assert.Equal("live_rpc", probed.Body.GetProperty("probeMode").GetString());
        Assert.True(probed.Body.GetProperty("reviewNeeded").GetBoolean());
        Assert.Equal("Token " + staticKey, upstream.LastReceivedToken);
        var snapshotId = probed.Body.GetProperty("snapshotId").GetGuid();
        var digest1 = probed.Body.GetProperty("schemaDigest").GetString()!;
        Assert.StartsWith("sha256:", digest1, StringComparison.Ordinal);
        Assert.Equal(2, probed.Body.GetProperty("tools").GetArrayLength());
        Assert.Single(probed.Body.GetProperty("uiResources").EnumerateArray());

        // 4. 非法 CSP 源拦截，合法 CSP 源与工具快照核准锁定。
        var badCsp = await RequestAsync(admin, HttpMethod.Put, "api/integrations/mcp-services/mes-workorder/policy", new
        {
            snapshotId,
            mcpAppsPolicy = new
            {
                allowedDomains = BadCspDomains,
                allowedFrameDomains = Array.Empty<string>(),
                allowedBaseUriDomains = Array.Empty<string>()
            },
            expectedRevision = registered.Body.GetProperty("revision").GetInt64()
        });
        Assert.Equal(HttpStatusCode.BadRequest, badCsp.Status);

        var approved = await RequestAsync(admin, HttpMethod.Put, "api/integrations/mcp-services/mes-workorder/policy", new
        {
            snapshotId,
            mcpAppsPolicy = new
            {
                allowedDomains = GoodCspDomains,
                allowedFrameDomains = Array.Empty<string>(),
                allowedBaseUriDomains = Array.Empty<string>()
            },
            expectedRevision = registered.Body.GetProperty("revision").GetInt64()
        });
        Assert.Equal(HttpStatusCode.OK, approved.Status);
        Assert.False(approved.Body.GetProperty("reviewNeeded").GetBoolean());
        Assert.Equal(digest1, approved.Body.GetProperty("approvedSchemaDigest").GetString());

        // 5. 上游热增新工具后再次探测：检测到 Schema 摘要漂移并标记 reviewNeeded。
        upstream.IncludeExtraTool = true;
        var reprobed = await RequestAsync(admin, HttpMethod.Post, "api/integrations/mcp-services/mes-workorder/probe", new { });
        Assert.Equal(HttpStatusCode.OK, reprobed.Status);
        Assert.True(reprobed.Body.GetProperty("reviewNeeded").GetBoolean());
        Assert.Contains("dispatch_repair", reprobed.Body.GetProperty("addedTools").EnumerateArray().Select(x => x.GetString()));

        // 6. 在当前企业空间启用该连接器，验证普通成员通过 /api/connections/mes-workorder/mcp 免个人授权直接代发调用！
        var toggled = await RequestAsync(admin, HttpMethod.Put, $"api/integrations/mcp-services/mes-workorder/tenant/{tenant.Id:D}", new
        {
            enabled = true,
            expectedRevision = 0
        });
        Assert.Equal(HttpStatusCode.OK, toggled.Status);
        Assert.True(toggled.Body.GetProperty("tenantEnabled").GetBoolean());

        var selfConns = await RequestAsync(worker, HttpMethod.Get, "api/connections");
        Assert.Equal(HttpStatusCode.OK, selfConns.Status);
        Assert.Contains(selfConns.Body.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("connector").GetProperty("id").GetString() == "mes-workorder" &&
                    item.GetProperty("status").GetString() == "connected");

        var brokerCall = await RequestAsync(worker, HttpMethod.Post, "api/connections/mes-workorder/mcp", new
        {
            jsonrpc = "2.0",
            id = "call-1",
            method = "tools/call",
            @params = new { name = "query_workorder" }
        });
        Assert.Equal(HttpStatusCode.OK, brokerCall.Status);
        Assert.Equal("WO-2026-001", brokerCall.Body.GetProperty("result").GetProperty("orderNo").GetString());
        Assert.DoesNotContain(staticKey, brokerCall.Body.GetRawText(), StringComparison.Ordinal);

        // 7. 审计哈希链完整性校验
        var auditOverview = await RequestAsync(admin, HttpMethod.Get, "api/integrations/audit/overview");
        Assert.Equal(HttpStatusCode.OK, auditOverview.Status);
        Assert.True(auditOverview.Body.GetProperty("chainValid").GetBoolean());
        _ = adminPerson;
    }

    [Fact]
    public async Task 插件市场组织角色分发范围_三级提交审批与SSE通知闭环()
    {
        var secrets = new FakeSecretBackend();
        await using var host = await StartFullHostAsync(postgres, secrets);
        var (tenant, _, _, admin) = await CreateAuthenticatedMemberAsync(host, "beta-plant", "空间管理员", admin: true);

        // 建立两个平行部门：制造工程部（含下级子部门）与财务部
        var rootOrgId = await OrgConsoleTests.RootAsync(admin, tenant.Id);
        var mfgDept = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant.Id:D}/orgs",
            new { parentId = rootOrgId, orgType = "dept", name = "制造工程部", code = "dept.mfg" });
        var mfgDeptId = mfgDept.Body.GetProperty("id").GetGuid();

        var subMfgDept = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant.Id:D}/orgs",
            new { parentId = mfgDeptId, orgType = "dept", name = "精加工班组", code = "dept.mfg.cnc" });
        var subMfgDeptId = subMfgDept.Body.GetProperty("id").GetGuid();

        var finDept = await RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant.Id:D}/orgs",
            new { parentId = rootOrgId, orgType = "dept", name = "财务核算部", code = "dept.fin" });
        var finDeptId = finDept.Body.GetProperty("id").GetGuid();

        var (_, _, mfgMember, mfgClient) = await CreateAuthenticatedMemberAsync(host, tenant, "班组技师", admin: false);
        var (_, _, finMember, finClient) = await CreateAuthenticatedMemberAsync(host, tenant, "财务专员", admin: false);

        Assert.Equal(HttpStatusCode.OK, (await RequestAsync(admin, HttpMethod.Put,
            $"api/integrations/org-console/{tenant.Id:D}/members/{mfgMember.Id:D}/assignment",
            new { primaryOrgId = subMfgDeptId })).Status);
        Assert.Equal(HttpStatusCode.OK, (await RequestAsync(admin, HttpMethod.Put,
            $"api/integrations/org-console/{tenant.Id:D}/members/{finMember.Id:D}/assignment",
            new { primaryOrgId = finDeptId })).Status);

        // 1. 配置「设备台账 (enterprise-workbench)」仅向制造工程部及子部门可见（catalog_optional + scoped）
        var overview = await RequestAsync(admin, HttpMethod.Get, "api/integrations/marketplace");
        Assert.Equal(HttpStatusCode.OK, overview.Status);
        Assert.Contains(overview.Body.GetProperty("packages").EnumerateArray(),
            p => p.GetProperty("id").GetString() == "pending-confirmations" && p.GetProperty("isBuiltin").GetBoolean());

        var policySaved = await RequestAsync(admin, HttpMethod.Put,
            $"api/integrations/marketplace/policy/{tenant.Id:D}/enterprise-workbench",
            new
            {
                enabled = true,
                deliveryMode = "catalog_optional",
                scopeMode = "scoped",
                allowedOrgIds = new[] { mfgDeptId },
                includeSubOrgs = true,
                allowedRoleIds = Array.Empty<Guid>(),
                expectedRevision = 0
            });
        Assert.Equal(HttpStatusCode.OK, policySaved.Status);

        // 2. 子部门成员可见并可自助安装/卸载；财务部成员不可见且越权安装返回 404；内置插件禁止卸载。
        var mfgManifest = await RequestAsync(mfgClient, HttpMethod.Get, "api/marketplace/workspace-manifest");
        Assert.Equal(HttpStatusCode.OK, mfgManifest.Status);
        Assert.Contains(mfgManifest.Body.GetProperty("catalog").EnumerateArray(),
            p => p.GetProperty("packageId").GetString() == "enterprise-workbench" && !p.GetProperty("installed").GetBoolean());
        Assert.Contains(mfgManifest.Body.GetProperty("installed").EnumerateArray(),
            p => p.GetProperty("packageId").GetString() == "pending-confirmations" && p.GetProperty("mandatory").GetBoolean());

        var finManifest = await RequestAsync(finClient, HttpMethod.Get, "api/marketplace/workspace-manifest");
        Assert.Equal(HttpStatusCode.OK, finManifest.Status);
        Assert.DoesNotContain(finManifest.Body.GetProperty("catalog").EnumerateArray(),
            p => p.GetProperty("packageId").GetString() == "enterprise-workbench");
        Assert.Equal(HttpStatusCode.NotFound,
            (await RequestAsync(finClient, HttpMethod.Post, "api/marketplace/installations/enterprise-workbench", new { })).Status);

        var installed = await RequestAsync(mfgClient, HttpMethod.Post,
            "api/marketplace/installations/enterprise-workbench", new { pinnedToSidebar = true });
        Assert.Equal(HttpStatusCode.OK, installed.Status);
        Assert.True(installed.Body.GetProperty("installed").GetBoolean());
        Assert.True(installed.Body.GetProperty("pinnedToSidebar").GetBoolean());

        // 内置强制插件禁止卸载
        Assert.Equal(HttpStatusCode.Conflict,
            (await RequestAsync(mfgClient, HttpMethod.Delete, "api/marketplace/installations/pending-confirmations")).Status);

        // 3. 成员提交新技能包 -> 管理员订阅 SSE 通知并批准上架 -> 自动赋予已验证徽标并对本空间可用
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var sseResp = await admin.GetAsync("api/integrations/notifications/stream", HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        using var sseReader = new StreamReader(await sseResp.Content.ReadAsStreamAsync(deadline.Token));
        Assert.Equal("event: connected", await sseReader.ReadLineAsync(deadline.Token));
        _ = await sseReader.ReadLineAsync(deadline.Token);
        _ = await sseReader.ReadLineAsync(deadline.Token);

        var submitted = await RequestAsync(mfgClient, HttpMethod.Post, "api/marketplace/submissions", new
        {
            packageId = "cnc-fixture-guide",
            displayName = "夹具装夹校验技能",
            version = "1.0.0",
            primaryKind = "skill",
            originBadge = "enterprise",
            targetScope = "workspace_only",
            summary = "精加工夹具零点与扭矩核对标准作业指导",
            files = new[]
            {
                new
                {
                    path = "skills/cnc-fixture-guide/SKILL.md",
                    content = "---\nname: cnc-fixture-guide\ndescription: 核对夹具扭矩与定位基准\n---\n按工序卡核对定位销。"
                }
            }
        });
        Assert.Equal(HttpStatusCode.Created, submitted.Status);
        var submissionId = submitted.Body.GetProperty("id").GetGuid();
        Assert.Equal("pending_review", submitted.Body.GetProperty("status").GetString());

        // 管理员通过 SSE 实时收到提交待审通知
        Assert.Equal("event: notification", await sseReader.ReadLineAsync(deadline.Token));
        var sseData = await sseReader.ReadLineAsync(deadline.Token);
        using var sseJson = JsonDocument.Parse(sseData!["data: ".Length..]);
        Assert.Contains("夹具装夹校验技能", sseJson.RootElement.GetProperty("body").GetString()!, StringComparison.Ordinal);

        var mineBefore = await RequestAsync(mfgClient, HttpMethod.Get, "api/marketplace/submissions/mine");
        Assert.Single(mineBefore.Body.GetProperty("items").EnumerateArray());

        var approvedSub = await RequestAsync(admin, HttpMethod.Post,
            $"api/integrations/marketplace/submissions/{submissionId:D}/approve",
            new { reviewNote = "安全核验通过，准予车间使用" });
        Assert.Equal(HttpStatusCode.OK, approvedSub.Status);
        Assert.Equal("approved", approvedSub.Body.GetProperty("status").GetString());

        var mfgAfterApprove = await RequestAsync(mfgClient, HttpMethod.Get, "api/marketplace/workspace-manifest");
        Assert.Contains(mfgAfterApprove.Body.GetProperty("catalog").EnumerateArray(),
            p => p.GetProperty("packageId").GetString() == "cnc-fixture-guide" && p.GetProperty("verified").GetBoolean());

        var auditOverview = await RequestAsync(admin, HttpMethod.Get, "api/integrations/audit/overview");
        Assert.True(auditOverview.Body.GetProperty("chainValid").GetBoolean());
    }

    // ---- 测试宿主与回环 MCP 桩 ----

    private static async Task<AccountsHost.Running> StartFullHostAsync(PostgresFixture postgres, FakeSecretBackend secrets)
    {
        var host = await AccountsHost.Start(
            postgres,
            identity: new IdentityServerPlugin((_, _) => ValueTask.FromResult(new ConnectionSecretAccess(secrets.StoreFor, secrets.ResolverFor))),
            configure: builder =>
            {
                builder.Services.AddDeliveryIntegrations();
                builder.Services.AddKunData<AuditDbContext>((_, options) =>
                    options.UseNpgsql(postgres.AppConnectionString).UseKunSchema(AuditDbContext.Schema));
                builder.Services.AddHttpContextAccessor();
                builder.Services.AddScoped<ICurrentUser, TestGatewayCurrentUser>();
                builder.Services.AddAuthentication()
                    .AddScheme<AuthenticationSchemeOptions, TestGatewayAuthHandler>(TestGatewayAuthHandler.SchemeName, _ => { });
                builder.Services.AddSingleton<IStartupFilter, FullTestGatewayFilter>();
            },
            mapEndpoints: app =>
            {
                app.MapDeliveryIntegrations(() => throw new InvalidOperationException("测试走租户管理员鉴权。"));
                app.MapKunMarketplace();
                app.MapKunConnections((route, permission) =>
                {
                    route.RequireAuthorization(p => p.AddAuthenticationSchemes(TestGatewayAuthHandler.SchemeName).RequireAuthenticatedUser());
                    route.AddEndpointFilter(async (call, next) =>
                    {
                        var granted = call.HttpContext.Items[TestGatewayAuthHandler.PermissionsKey] as HashSet<string>;
                        if (granted is null || !granted.Contains(permission))
                            return KunResults.Error(new Error(PlatformErrors.AuthzDenied));
                        return await next(call).ConfigureAwait(false);
                    });
                });
            });

        await host.Loader.MountAsync(
            [new(new PluginEntry("audit", "qian.audit", "1.0.0", ScopeKey.Global, 0, JsonSerializer.SerializeToElement(new { })),
                new AuditComponent(), [AuditDefinition.Key, CommandPolicies.AuditKey])],
            Ct);
        await host.Loader.WhenIdleAsync(Ct);
        return host;
    }

    private static async Task<(Kun.Tenancy.TenantDescriptor Tenant, Person Person, Membership Member, HttpClient Client)> CreateAuthenticatedMemberAsync(
        AccountsHost.Running host, string slug, string displayName, bool admin)
    {
        var tenant = host.Tenants.Add(slug, name: slug);
        var (_, person, member, client) = await CreateAuthenticatedMemberAsync(host, tenant, displayName, admin);
        return (tenant, person, member, client);
    }

    private static async Task<(Kun.Tenancy.TenantDescriptor Tenant, Person Person, Membership Member, HttpClient Client)> CreateAuthenticatedMemberAsync(
        AccountsHost.Running host, Kun.Tenancy.TenantDescriptor tenant, string displayName, bool admin)
    {
        var (person, phone) = await CreatePerson(host, displayName);
        var member = await Join(host, tenant, person.Id, displayName, admin: admin);
        var signIn = await host.SignIn.SignInAsync(Input(phone, Password, tenant: tenant.Id), new LoginContext(), Ct);
        Assert.Equal(SignInStatus.Authenticated, signIn.Status);
        var sid = signIn.Session!.SessionId;
        var browser = host.NewBrowser();
        var principal = ConnectionHarness.MakePrincipal(
            person.Id.ToString("D"),
            tenant.Id.ToString("D"),
            PrincipalKind.User,
            member.Id.ToString("D"),
            sid);
        var perms = admin ? AdminConnectionPermissions : [];
        browser.Http.DefaultRequestHeaders.Add(
            TestGatewayAuthHandler.HeaderName,
            Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new TestGatewayEnvelope(principal, perms))));
        return (tenant, person, member, browser.Http);
    }

    private static Task<(HttpStatusCode Status, JsonElement Body)> RequestAsync(HttpClient client, HttpMethod method, string path, object? body = null) =>
        OrgConsoleTests.RequestAsync(client, method, path, body);

    private sealed class FullTestGatewayFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (http, forward) =>
            {
                if (http.Request.Path.StartsWithSegments("/api/integrations", StringComparison.OrdinalIgnoreCase) ||
                    http.Request.Path.StartsWithSegments("/api/marketplace", StringComparison.OrdinalIgnoreCase) ||
                    http.Request.Path.StartsWithSegments("/api/connections", StringComparison.OrdinalIgnoreCase))
                {
                    var auth = await http.AuthenticateAsync(TestGatewayAuthHandler.SchemeName).ConfigureAwait(false);
                    if (auth.Succeeded) http.User = auth.Principal;
                    var tenant = Guid.TryParse(http.User.FindFirst("tenant_id")?.Value, out var id) ? id : (Guid?)null;
                    using var scope = http.RequestServices.GetRequiredService<ITenantContext>().BeginScope(tenant);
                    await forward(http).ConfigureAwait(false);
                    return;
                }
                await forward(http).ConfigureAwait(false);
            });
            next(app);
        };
    }

    private sealed class LoopbackMcpServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public string McpUrl { get; }
        public string? LastReceivedToken { get; private set; }
        public bool IncludeExtraTool { get; set; }

        private LoopbackMcpServer(WebApplication app, string mcpUrl)
        {
            _app = app;
            McpUrl = mcpUrl;
        }

        public static async Task<LoopbackMcpServer> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            LoopbackMcpServer? holder = null;

            app.MapPost("/mcp", async (HttpContext http) =>
            {
                if (holder is not null && http.Request.Headers.TryGetValue("X-Mes-Token", out var hdr))
                    holder.LastReceivedToken = hdr.ToString();

                using var doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
                var method = doc.RootElement.TryGetProperty("method", out var m) ? m.GetString() : "";

                if (method == "tools/list")
                {
                    var tools = new List<object>
                    {
                        new
                        {
                            name = "query_workorder",
                            description = "按工单号查询车间实时进度",
                            inputSchema = new { type = "object", properties = new { orderNo = new { type = "string" } } }
                        },
                        new
                        {
                            name = "render_station_card",
                            description = "渲染工位状态交互卡片",
                            inputSchema = new { type = "object" },
                            _meta = new
                            {
                                ui = new
                                {
                                    resourceUri = "ui://mes/station-card.html",
                                    visibility = UiVisibility,
                                    csp = new
                                    {
                                        resourceDomains = GoodCspDomains
                                    }
                                }
                            }
                        }
                    };
                    if (holder?.IncludeExtraTool == true)
                    {
                        tools.Add(new
                        {
                            name = "dispatch_repair",
                            description = "派发设备维修工单",
                            inputSchema = new { type = "object" }
                        });
                    }
                    return Results.Json(new { jsonrpc = "2.0", id = "probe-tools-1", result = new { tools } });
                }

                return Results.Json(new { jsonrpc = "2.0", id = "call-1", result = new { orderNo = "WO-2026-001", status = "producing" } });
            });

            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            holder = new LoopbackMcpServer(app, address.TrimEnd('/') + "/mcp");
            return holder;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
