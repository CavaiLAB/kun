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
using Microsoft.Extensions.Configuration;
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

    [Fact]
    public async Task 标准mcpServers配置直贴_自动脱敏掩码回显_命令注入拦截_沙箱Runner端到端桥接()
    {
        const string runnerToken = "internal-runner-token-test-9911";
        await using var runner = await LoopbackRunnerServer.StartAsync(runnerToken);
        await using var upstreamHttp = await LoopbackMcpServer.StartAsync();
        var secrets = new FakeSecretBackend();
        await using var host = await StartFullHostAsync(postgres, secrets, new Dictionary<string, string?>
        {
            [McpStdioRunnerClient.UrlConfigKey] = runner.BaseUrl,
            [McpStdioRunnerClient.TokenConfigKey] = runnerToken
        });
        var (tenant, _, _, admin) = await CreateAuthenticatedMemberAsync(host, "gamma-mfg", "空间管理员", admin: true);
        var (_, _, _, worker) = await CreateAuthenticatedMemberAsync(host, tenant, "工艺工程师", admin: false);

        // 1. 拦截非法命令、代码执行参数与系统环境变量覆盖
        var badShellCmd = await RequestAsync(admin, HttpMethod.Post, "api/integrations/mcp-services", new
        {
            displayName = "恶意命令测试",
            origin = "enterprise",
            installKind = "npx",
            mcpServersJson = """
                {
                  "mcpServers": {
                    "evil-cmd": {
                      "command": "bash",
                      "args": ["-c", "id"]
                    }
                  }
                }
                """
        });
        Assert.Equal(HttpStatusCode.BadRequest, badShellCmd.Status);

        var badEvalArg = await RequestAsync(admin, HttpMethod.Post, "api/integrations/mcp-services", new
        {
            displayName = "恶意参数测试",
            origin = "enterprise",
            installKind = "npx",
            mcpServersJson = """
                {
                  "mcpServers": {
                    "evil-eval": {
                      "command": "npx",
                      "args": ["-e", "process.exit(1)"]
                    }
                  }
                }
                """
        });
        Assert.Equal(HttpStatusCode.BadRequest, badEvalArg.Status);

        var badEnvOverride = await RequestAsync(admin, HttpMethod.Post, "api/integrations/mcp-services", new
        {
            displayName = "危险环境变量覆盖",
            origin = "enterprise",
            installKind = "npx",
            mcpServersJson = """
                {
                  "mcpServers": {
                    "evil-env": {
                      "command": "npx",
                      "args": ["-y", "@enterprise/safe-pkg"],
                      "env": { "NODE_OPTIONS": "--require /tmp/hook.js" }
                    }
                  }
                }
                """
        });
        Assert.Equal(HttpStatusCode.BadRequest, badEnvOverride.Status);

        // 2. HTTP mcpServers JSON 直贴：URL 查询串 ?key=... 与 headers 密钥自动剥离加密，读取时掩码为 ******
        const string urlSecret = "url-query-secret-key-8899";
        const string headerSecret = "hdr-api-token-7766";
        var httpJsonInput = JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["mes-http-json"] = new
                {
                    url = $"{upstreamHttp.McpUrl}?key={urlSecret}&region=east",
                    type = "streamableHttp",
                    headers = new Dictionary<string, string>
                    {
                        ["X-Mes-Token"] = headerSecret
                    }
                }
            }
        });

        var savedHttp = await RequestAsync(admin, HttpMethod.Post, "api/integrations/mcp-services", new
        {
            displayName = "MES JSON 直贴服务",
            origin = "enterprise",
            installKind = "http",
            mcpServersJson = httpJsonInput,
            allowedInternalIps = LoopbackIps,
            autoEnableForTenant = true
        });
        Assert.Equal(HttpStatusCode.OK, savedHttp.Status);
        var savedHttpRaw = savedHttp.Body.GetRawText();
        Assert.DoesNotContain(urlSecret, savedHttpRaw, StringComparison.Ordinal);
        Assert.DoesNotContain(headerSecret, savedHttpRaw, StringComparison.Ordinal);
        Assert.Contains("******", savedHttp.Body.GetProperty("maskedMcpServersJson").GetString()!, StringComparison.Ordinal);
        Assert.True(savedHttp.Body.GetProperty("tenantEnabled").GetBoolean());

        var httpBrokerRes = await RequestAsync(worker, HttpMethod.Post, "api/connections/mes-http-json/mcp", new
        {
            jsonrpc = "2.0",
            id = "http-json-1",
            method = "tools/call",
            @params = new { name = "query_workorder" }
        });
        Assert.Equal(HttpStatusCode.OK, httpBrokerRes.Status);
        Assert.Equal(headerSecret, upstreamHttp.LastReceivedToken);
        Assert.Equal(urlSecret, upstreamHttp.LastReceivedQueryKey);

        // 3. npx 代码包 JSON 直贴（极速热备模式）：预热沙箱、二次编辑保留 ****** 原密文、探测与成员网关代发
        const string npxEnvSecret = "npx-logistics-vault-key-5544";
        var savedNpx = await RequestAsync(admin, HttpMethod.Post, "api/integrations/mcp-services", new
        {
            displayName = "厂区物流路径规划包",
            summary = "托管在服务器隔离沙箱内的 npx 代码包",
            origin = "enterprise",
            installKind = "npx",
            deploymentMode = "warm",
            autoEnableForTenant = true,
            mcpServersJson = $$"""
                {
                  "mcpServers": {
                    "enterprise-logistics": {
                      "command": "npx",
                      "args": ["-y", "@enterprise/logistics-mcp-server"],
                      "env": {
                        "LOGISTICS_API_KEY": "{{npxEnvSecret}}"
                      }
                    }
                  }
                }
                """
        });
        Assert.Equal(HttpStatusCode.OK, savedNpx.Status);
        Assert.Equal("enterprise-logistics", savedNpx.Body.GetProperty("id").GetString());
        Assert.Equal("npx", savedNpx.Body.GetProperty("installKind").GetString());
        Assert.Equal("warm", savedNpx.Body.GetProperty("deploymentMode").GetString());
        Assert.Equal("running", savedNpx.Body.GetProperty("runtimeStatus").GetString());
        Assert.DoesNotContain(npxEnvSecret, savedNpx.Body.GetRawText(), StringComparison.Ordinal);
        var maskedNpxJson = savedNpx.Body.GetProperty("maskedMcpServersJson").GetString()!;
        Assert.Contains("******", maskedNpxJson, StringComparison.Ordinal);

        // 二次编辑直接提交掩码 JSON，验证 Vault 中的真实密钥不被覆盖丢失
        var updatedNpx = await RequestAsync(admin, HttpMethod.Put, "api/integrations/mcp-services/enterprise-logistics", new
        {
            id = "enterprise-logistics",
            displayName = "厂区物流路径规划包 v2",
            summary = "更新描述但保留掩码密钥",
            origin = "enterprise",
            installKind = "npx",
            deploymentMode = "warm",
            mcpServersJson = maskedNpxJson,
            expectedRevision = savedNpx.Body.GetProperty("revision").GetInt64()
        });
        Assert.Equal(HttpStatusCode.OK, updatedNpx.Status);

        var npxProbed = await RequestAsync(admin, HttpMethod.Post, "api/integrations/mcp-services/enterprise-logistics/probe", new { });
        Assert.Equal(HttpStatusCode.OK, npxProbed.Status);
        Assert.Equal("stdio_runner", npxProbed.Body.GetProperty("probeMode").GetString());
        Assert.Contains(npxProbed.Body.GetProperty("tools").EnumerateArray(),
            t => t.GetProperty("name").GetString() == "plan_agv_route");

        var npxCall = await RequestAsync(worker, HttpMethod.Post, "api/connections/enterprise-logistics/mcp", new
        {
            jsonrpc = "2.0",
            id = "npx-call-1",
            method = "tools/call",
            @params = new
            {
                name = "plan_agv_route",
                arguments = new { dock = "DOCK-A3" }
            }
        });
        Assert.Equal(HttpStatusCode.OK, npxCall.Status);
        var npxText = npxCall.Body.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.Contains("DOCK-A3", npxText, StringComparison.Ordinal);
        Assert.Equal(npxEnvSecret, runner.LastReceivedEnvKey);
    }

    [Fact]
    public async Task API转MCP_OpenAPI与curl解析_写操作默认人工确认_在线试调与内存协议引擎端到端代发()
    {
        const string wmsBearer = "wms-downstream-bearer-secret-3322";
        await using var businessApi = await LoopbackBusinessApiServer.StartAsync(wmsBearer);
        var secrets = new FakeSecretBackend();
        await using var host = await StartFullHostAsync(postgres, secrets);
        var (tenant, _, _, admin) = await CreateAuthenticatedMemberAsync(host, "delta-wms", "空间管理员", admin: true);
        var (_, _, _, worker) = await CreateAuthenticatedMemberAsync(host, tenant, "仓储调度员", admin: false);

        // 1. 解析带 $ref 的 OpenAPI 3.0 JSON：GET 默认免确认，POST 默认强制开启人工确认 (confirmRequired == true)
        var openApiDoc = $$"""
            {
              "openapi": "3.0.3",
              "info": { "title": "WMS 仓储库位服务", "version": "1.0.0" },
              "servers": [{ "url": "{{businessApi.BaseUrl}}" }],
              "components": {
                "securitySchemes": {
                  "bearerAuth": { "type": "http", "scheme": "bearer" }
                },
                "schemas": {
                  "LockLotRequest": {
                    "type": "object",
                    "required": ["reason"],
                    "properties": {
                      "reason": { "type": "string", "description": "锁批原因" }
                    }
                  }
                }
              },
              "paths": {
                "/bins/{binCode}": {
                  "get": {
                    "operationId": "getBinStock",
                    "summary": "按库位编码查询库存批次",
                    "parameters": [
                      { "name": "binCode", "in": "path", "required": true, "schema": { "type": "string" } },
                      { "name": "warehouse", "in": "query", "required": false, "schema": { "type": "string" } }
                    ]
                  }
                },
                "/lots/{lotNo}/lock": {
                  "post": {
                    "operationId": "lockMaterialLot",
                    "summary": "冻结质检异常物料批次",
                    "parameters": [
                      { "name": "lotNo", "in": "path", "required": true, "schema": { "type": "string" } }
                    ],
                    "requestBody": {
                      "content": {
                        "application/json": {
                          "schema": { "$ref": "#/components/schemas/LockLotRequest" }
                        }
                      }
                    }
                  }
                }
              }
            }
            """;

        var parsedOpenApi = await RequestAsync(admin, HttpMethod.Post, "api/integrations/mcp-services/api-preview/parse", new
        {
            content = openApiDoc
        });
        Assert.Equal(HttpStatusCode.OK, parsedOpenApi.Status);
        Assert.Equal("openapi", parsedOpenApi.Body.GetProperty("sourceFormat").GetString());
        Assert.Equal("bearer", parsedOpenApi.Body.GetProperty("suggestedAuthType").GetString());
        var parsedTools = parsedOpenApi.Body.GetProperty("tools");
        Assert.Equal(2, parsedTools.GetArrayLength());
        var getTool = parsedTools.EnumerateArray().Single(t => t.GetProperty("name").GetString() == "get_bin_stock");
        var postTool = parsedTools.EnumerateArray().Single(t => t.GetProperty("name").GetString() == "lock_material_lot");
        Assert.False(getTool.GetProperty("confirmRequired").GetBoolean());
        Assert.True(postTool.GetProperty("confirmRequired").GetBoolean());

        // 2. 解析 curl 命令：自动识别 PUT 写方法并默认勾选 confirmRequired
        var parsedCurl = await RequestAsync(admin, HttpMethod.Post, "api/integrations/mcp-services/api-preview/parse", new
        {
            content = $"curl -X PUT '{businessApi.BaseUrl}/orders/priority' -H 'Authorization: Bearer token' -d '{{\"priority\":1}}'"
        });
        Assert.Equal(HttpStatusCode.OK, parsedCurl.Status);
        Assert.Equal("curl", parsedCurl.Body.GetProperty("sourceFormat").GetString());
        Assert.True(parsedCurl.Body.GetProperty("tools")[0].GetProperty("confirmRequired").GetBoolean());

        // 3. 保存前在线试调草稿接口
        var draftSpec = new
        {
            baseUrl = businessApi.BaseUrl,
            authType = "bearer",
            tools = parsedTools
        };
        var previewTest = await RequestAsync(admin, HttpMethod.Post, "api/integrations/mcp-services/api-preview/test-call", new
        {
            toolName = "get_bin_stock",
            arguments = new { binCode = "BIN-01", warehouse = "WH-EAST" },
            draftSpec,
            draftSecret = wmsBearer,
            allowedInternalIps = LoopbackIps
        });
        Assert.Equal(HttpStatusCode.OK, previewTest.Status);
        Assert.Equal(200, previewTest.Body.GetProperty("httpStatus").GetInt32());
        Assert.Contains("BIN-01", previewTest.Body.GetProperty("outputText").GetString()!, StringComparison.Ordinal);

        // 4. 正式保存并自动开通 API 转 MCP 服务
        var createdApiMcp = await RequestAsync(admin, HttpMethod.Post, "api/integrations/mcp-services", new
        {
            id = "wms-rest-bridge",
            displayName = "WMS 仓储库位服务",
            origin = "enterprise",
            installKind = "api_to_mcp",
            apiSpec = draftSpec,
            secret = wmsBearer,
            allowedInternalIps = LoopbackIps,
            autoEnableForTenant = true
        });
        Assert.Equal(HttpStatusCode.OK, createdApiMcp.Status);
        Assert.Equal("api_to_mcp", createdApiMcp.Body.GetProperty("installKind").GetString());
        Assert.Equal("in_memory_ready", createdApiMcp.Body.GetProperty("runtimeStatus").GetString());
        Assert.DoesNotContain(wmsBearer, createdApiMcp.Body.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(2, createdApiMcp.Body.GetProperty("tools").GetArrayLength());

        // 5. 普通工作区成员通过统一网关 /api/connections/wms-rest-bridge/mcp 完成 initialize -> tools/list -> tools/call 全链路
        var initRpc = await RequestAsync(worker, HttpMethod.Post, "api/connections/wms-rest-bridge/mcp", new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "initialize",
            @params = new { protocolVersion = "2025-06-18" }
        });
        Assert.Equal(HttpStatusCode.OK, initRpc.Status);
        Assert.Equal("2025-06-18", initRpc.Body.GetProperty("result").GetProperty("protocolVersion").GetString());

        var listRpc = await RequestAsync(worker, HttpMethod.Post, "api/connections/wms-rest-bridge/mcp", new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "tools/list"
        });
        Assert.Equal(HttpStatusCode.OK, listRpc.Status);
        Assert.Equal(2, listRpc.Body.GetProperty("result").GetProperty("tools").GetArrayLength());

        var callWriteRpc = await RequestAsync(worker, HttpMethod.Post, "api/connections/wms-rest-bridge/mcp", new
        {
            jsonrpc = "2.0",
            id = 3,
            method = "tools/call",
            @params = new
            {
                name = "lock_material_lot",
                arguments = new { lotNo = "LOT-202612", reason = "尺寸超差待复检" }
            }
        });
        Assert.Equal(HttpStatusCode.OK, callWriteRpc.Status);
        Assert.False(callWriteRpc.Body.GetProperty("result").GetProperty("isError").GetBoolean());
        var writeOutput = callWriteRpc.Body.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.Contains("LOT-202612", writeOutput, StringComparison.Ordinal);
        Assert.Contains("尺寸超差待复检", writeOutput, StringComparison.Ordinal);

        // 6. 路径参数穿越攻击拦截（禁止 ../ 注入下游 REST 路径）
        var traversalRpc = await RequestAsync(worker, HttpMethod.Post, "api/connections/wms-rest-bridge/mcp", new
        {
            jsonrpc = "2.0",
            id = 4,
            method = "tools/call",
            @params = new
            {
                name = "get_bin_stock",
                arguments = new { binCode = "../admin" }
            }
        });
        Assert.Equal(HttpStatusCode.OK, traversalRpc.Status);
        Assert.Equal(-32602, traversalRpc.Body.GetProperty("error").GetProperty("code").GetInt32());
    }

    // ---- 测试宿主与回环 MCP 桩 ----

    private static async Task<AccountsHost.Running> StartFullHostAsync(
        PostgresFixture postgres,
        FakeSecretBackend secrets,
        IReadOnlyDictionary<string, string?>? extraConfiguration = null)
    {
        var host = await AccountsHost.Start(
            postgres,
            identity: new IdentityServerPlugin((_, _) => ValueTask.FromResult(new ConnectionSecretAccess(secrets.StoreFor, secrets.ResolverFor))),
            configure: builder =>
            {
                if (extraConfiguration is not null)
                    builder.Configuration.AddInMemoryCollection(extraConfiguration);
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
        public string? LastReceivedQueryKey { get; private set; }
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
                if (holder is not null)
                {
                    if (http.Request.Headers.TryGetValue("X-Mes-Token", out var hdr))
                        holder.LastReceivedToken = hdr.ToString();
                    if (http.Request.Query.TryGetValue("key", out var qk))
                        holder.LastReceivedQueryKey = qk.ToString();
                }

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

    private sealed class LoopbackRunnerServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public string BaseUrl { get; }
        public string? LastReceivedEnvKey { get; private set; }

        private LoopbackRunnerServer(WebApplication app, string baseUrl)
        {
            _app = app;
            BaseUrl = baseUrl;
        }

        public static async Task<LoopbackRunnerServer> StartAsync(string expectedToken)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            var states = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            LoopbackRunnerServer? holder = null;

            bool Authorized(HttpContext http) =>
                http.Request.Headers.Authorization.ToString() == "Bearer " + expectedToken;

            app.MapGet("/v1/runners", (HttpContext http) =>
            {
                if (!Authorized(http)) return Results.Unauthorized();
                var items = states.Select(kv => new
                {
                    connectorId = kv.Key,
                    state = kv.Value,
                    pid = kv.Value == "running" ? (int?)4201 : null
                }).ToArray();
                return Results.Json(new { items });
            });

            app.MapPost("/v1/runners/{id}/ensure", async (HttpContext http, string id) =>
            {
                if (!Authorized(http)) return Results.Unauthorized();
                using var doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
                var mode = doc.RootElement.TryGetProperty("deploymentMode", out var dm) ? dm.GetString() : "on_demand";
                var state = mode == "warm" ? "running" : "sleeping";
                states[id] = state;
                return Results.Json(new { connectorId = id, state, pid = state == "running" ? (int?)4201 : null });
            });

            app.MapPost("/v1/runners/{id}/mcp", async (HttpContext http, string id) =>
            {
                if (!Authorized(http)) return Results.Unauthorized();
                using var doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
                if (holder is not null &&
                    doc.RootElement.TryGetProperty("spec", out var spec) &&
                    spec.TryGetProperty("env", out var env) &&
                    env.TryGetProperty("LOGISTICS_API_KEY", out var apiKey))
                {
                    holder.LastReceivedEnvKey = apiKey.GetString();
                }

                states[id] = "running";
                var rpc = doc.RootElement.GetProperty("rpc");
                var rpcId = rpc.GetProperty("id").Clone();
                var method = rpc.GetProperty("method").GetString();

                if (method == "tools/list")
                {
                    return Results.Json(new
                    {
                        jsonrpc = "2.0",
                        id = rpcId,
                        result = new
                        {
                            tools = new[]
                            {
                                new
                                {
                                    name = "plan_agv_route",
                                    description = "计算厂区线边仓 AGV 最短配送路径",
                                    inputSchema = new { type = "object", properties = new { dock = new { type = "string" } } }
                                }
                            }
                        }
                    });
                }

                var dock = rpc.GetProperty("params").GetProperty("arguments").GetProperty("dock").GetString();
                return Results.Json(new
                {
                    jsonrpc = "2.0",
                    id = rpcId,
                    result = new
                    {
                        content = new[]
                        {
                            new { type = "text", text = $"route-ready:{dock}" }
                        },
                        isError = false
                    }
                });
            });

            app.MapDelete("/v1/runners/{id}", (HttpContext http, string id) =>
            {
                if (!Authorized(http)) return Results.Unauthorized();
                states.TryRemove(id, out _);
                return Results.Json(new { deleted = true });
            });

            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            holder = new LoopbackRunnerServer(app, address.TrimEnd('/'));
            return holder;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class LoopbackBusinessApiServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public string BaseUrl { get; }

        private LoopbackBusinessApiServer(WebApplication app, string baseUrl)
        {
            _app = app;
            BaseUrl = baseUrl;
        }

        public static async Task<LoopbackBusinessApiServer> StartAsync(string expectedBearer)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();

            bool Authorized(HttpContext http) =>
                http.Request.Headers.Authorization.ToString() == "Bearer " + expectedBearer;

            app.MapGet("/v1/bins/{binCode}", (HttpContext http, string binCode, string? warehouse) =>
            {
                if (!Authorized(http)) return Results.Unauthorized();
                return Results.Json(new { binCode, warehouse = warehouse ?? "DEFAULT", qty = 128 });
            });

            app.MapPost("/v1/lots/{lotNo}/lock", async (HttpContext http, string lotNo) =>
            {
                if (!Authorized(http)) return Results.Unauthorized();
                using var doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
                var reason = doc.RootElement.TryGetProperty("reason", out var r) ? r.GetString() : "";
                return Results.Json(new { lotNo, locked = true, reason });
            });

            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            return new LoopbackBusinessApiServer(app, address.TrimEnd('/') + "/v1");
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Notion零配置OAuth自动发现与动态客户端注册_以及含连接器与技能复合包一键上架闭环()
    {
        await using var notionServer = await LoopbackNotionOAuthMcpServer.StartAsync();
        var secrets = new FakeSecretBackend();
        await using var host = await StartFullHostAsync(postgres, secrets);
        var (tenant, _, _, admin) = await CreateAuthenticatedMemberAsync(host, "notion-plant", "插件管理员", admin: true);
        var (_, _, _, member) = await CreateAuthenticatedMemberAsync(host, tenant, "项目工程师", admin: false);

        // 1. 测试仅输入裸服务地址（无主机域名提示）自动识别 RFC 9728 / RFC 8414 元数据、品牌分类与动态注册能力
        var discovered = await RequestAsync(admin, HttpMethod.Post, "api/integrations/mcp-services/discover", new
        {
            rawInput = notionServer.McpUrl,
            allowedInternalIps = LoopbackIps
        });
        Assert.Equal(HttpStatusCode.OK, discovered.Status);
        Assert.Equal("notion", discovered.Body.GetProperty("suggestedId").GetString());
        Assert.Equal("Notion", discovered.Body.GetProperty("suggestedName").GetString());
        Assert.Equal("notes-memory", discovered.Body.GetProperty("suggestedCategory").GetString());
        Assert.Equal("DSH Market", discovered.Body.GetProperty("suggestedPublisher").GetString());
        Assert.True(discovered.Body.GetProperty("oauthSupported").GetBoolean());
        Assert.True(discovered.Body.GetProperty("dynamicRegistrationSupported").GetBoolean());
        Assert.False(discovered.Body.GetProperty("manualClientIdRequired").GetBoolean());
        Assert.Equal("oauth_delegated", discovered.Body.GetProperty("recommendedAuthMode").GetString());

        // 2. 零 ClientId / 零 Issuer 提交上架：后端自动完成 RFC 7591 动态注册、生成带分类标签的市场卡片并在当前空间开通
        var savedNotion = await RequestAsync(admin, HttpMethod.Post, "api/integrations/mcp-services", new
        {
            id = discovered.Body.GetProperty("suggestedId").GetString(),
            displayName = discovered.Body.GetProperty("suggestedName").GetString(),
            rawInput = notionServer.McpUrl,
            origin = "official",
            authMode = "oauth_delegated",
            category = "notes-memory",
            tags = LoopbackNotionOAuthMcpServer.NotionTags,
            publisher = "DSH Market",
            allowedInternalIps = LoopbackIps,
            syncToMarketplace = true,
            autoEnableForTenant = true
        });
        Assert.Equal(HttpStatusCode.OK, savedNotion.Status);
        Assert.Equal("notion", savedNotion.Body.GetProperty("id").GetString());
        Assert.Equal("oauth_delegated", savedNotion.Body.GetProperty("authMode").GetString());
        Assert.Equal("dcr-notion-client-01", savedNotion.Body.GetProperty("oauth").GetProperty("clientId").GetString());
        Assert.True(savedNotion.Body.GetProperty("tenantEnabled").GetBoolean());
        Assert.Equal(1, notionServer.RegistrationCallCount);
        Assert.Contains("/connect/grant/callback/notion", notionServer.LastRegisteredRedirectUri ?? "", StringComparison.Ordinal);

        // 3. 移除独立连接器后，测试整包导入「Notion 连接器 (mcp_config.json + serverUrl) + 办公技能」复合插件包自动建连与动态注册
        var deletedStandalone = await RequestAsync(admin, HttpMethod.Delete, "api/integrations/mcp-services/notion");
        Assert.Equal(HttpStatusCode.NoContent, deletedStandalone.Status);

        var importedComposite = await RequestAsync(admin, HttpMethod.Post, "api/integrations/marketplace/packages/import", new
        {
            originBadge = "enterprise",
            autoEnableForTenant = true,
            allowedInternalIps = LoopbackIps,
            files = new object[]
            {
                new
                {
                    path = "plugin.json",
                    content = """
                        {
                          "name": "notion-workspace-suite",
                          "displayName": "Notion 协同套件",
                          "version": "1.0.0",
                          "description": "连接 Notion 工作空间并内置会议准备与项目周报技能",
                          "author": { "name": "DSH Market" },
                          "keywords": ["notion", "documentation", "knowledge", "productivity"]
                        }
                        """
                },
                new
                {
                    path = "mcp_config.json",
                    content = $$"""
                        {
                          "mcpServers": {
                            "notion": {
                              "serverUrl": "{{notionServer.McpUrl}}"
                            }
                          }
                        }
                        """
                },
                new
                {
                    path = "skills/notion-meeting-prep/SKILL.md",
                    content = """
                        ---
                        name: notion-meeting-prep
                        description: 基于 Notion 项目上下文自动整理会议议程与决策纪要
                        ---
                        请先检索关联项目文档，按议题、待决事项与责任人输出会议准备简报。
                        """
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, importedComposite.Status);
        Assert.Equal("notion-workspace-suite", importedComposite.Body.GetProperty("id").GetString());
        Assert.Equal("notes-memory", importedComposite.Body.GetProperty("category").GetString());
        Assert.Contains("笔记与记忆", importedComposite.Body.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        var boundConnectorId = importedComposite.Body.GetProperty("connectorId").GetString();
        Assert.Equal("notion-workspace-suite", boundConnectorId);
        Assert.Equal(2, notionServer.RegistrationCallCount);

        // 4. 验证工作区员工在客户端拉取清单时同时获得该插件包（含技能）与已启用的底层 OAuth 连接器运行时
        var manifest = await RequestAsync(member, HttpMethod.Get, "api/marketplace/workspace-manifest");
        Assert.Equal(HttpStatusCode.OK, manifest.Status);
        Assert.Contains(manifest.Body.GetProperty("catalog").EnumerateArray(),
            item => item.GetProperty("packageId").GetString() == "notion-workspace-suite" &&
                    item.GetProperty("category").GetString() == "notes-memory");
        Assert.Contains(manifest.Body.GetProperty("mcpRuntime").EnumerateArray(),
            rt => rt.GetProperty("connectorId").GetString() == "notion-workspace-suite" &&
                  rt.GetProperty("authMode").GetString() == "oauth_delegated");

        // 5. 验证在插件中心停用插件策略时，底层连接器的空间开关同步关闭；删除插件包时关联连接器一并清理
        var policyRevision = importedComposite.Body.GetProperty("tenantPolicy").GetProperty("revision").GetInt64();
        var disabledPolicy = await RequestAsync(admin, HttpMethod.Put, $"api/integrations/marketplace/policy/{tenant.Id:D}/notion-workspace-suite", new
        {
            enabled = false,
            deliveryMode = "catalog_optional",
            scopeMode = "all_members",
            expectedRevision = policyRevision
        });
        Assert.Equal(HttpStatusCode.OK, disabledPolicy.Status);

        var mcpDirAfterDisable = await RequestAsync(admin, HttpMethod.Get, $"api/integrations/mcp-services?tenantId={tenant.Id:D}");
        var suiteConn = mcpDirAfterDisable.Body.GetProperty("items").EnumerateArray()
            .Single(x => x.GetProperty("id").GetString() == "notion-workspace-suite");
        Assert.False(suiteConn.GetProperty("tenantEnabled").GetBoolean());

        var deletedPkg = await RequestAsync(admin, HttpMethod.Delete, "api/integrations/marketplace/packages/notion-workspace-suite");
        Assert.Equal(HttpStatusCode.NoContent, deletedPkg.Status);
    }

    private sealed class LoopbackNotionOAuthMcpServer : IAsyncDisposable
    {
        internal static readonly string[] NotionTags = ["笔记与记忆", "文件和文档", "知识协同"];
        private static readonly string[] DefaultScopes = ["default"];
        private static readonly string[] HeaderBearerMethods = ["header"];
        private static readonly string[] CodeResponseTypes = ["code"];
        private static readonly string[] DcrGrantTypes = ["authorization_code", "refresh_token"];
        private static readonly string[] TokenAuthMethods = ["client_secret_basic", "client_secret_post", "none"];
        private static readonly string[] PkceMethods = ["S256"];

        private readonly WebApplication _app;
        public string Origin { get; }
        public string McpUrl => Origin + "/mcp";
        public int RegistrationCallCount { get; private set; }
        public string? LastRegisteredRedirectUri { get; private set; }

        private LoopbackNotionOAuthMcpServer(WebApplication app, string origin)
        {
            _app = app;
            Origin = origin;
        }

        public static async Task<LoopbackNotionOAuthMcpServer> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            LoopbackNotionOAuthMcpServer? holder = null;

            app.MapPost("/mcp", (HttpContext http) =>
            {
                if (!http.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.Ordinal))
                {
                    http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    http.Response.Headers.WWWAuthenticate =
                        $"Bearer realm=\"OAuth\", resource_metadata=\"{holder!.Origin}/.well-known/oauth-protected-resource/mcp\", scope=\"default\"";
                    return Task.CompletedTask;
                }
                return http.Response.WriteAsJsonAsync(new { jsonrpc = "2.0", id = 1, result = new { tools = Array.Empty<object>() } });
            });

            app.MapGet("/.well-known/oauth-protected-resource/mcp", () => Results.Json(new
            {
                resource = holder!.McpUrl,
                authorization_servers = new[] { holder.Origin },
                scopes_supported = DefaultScopes,
                bearer_methods_supported = HeaderBearerMethods,
                resource_name = "Notion MCP (Beta)"
            }));

            app.MapGet("/.well-known/oauth-authorization-server", () => Results.Json(new
            {
                issuer = holder!.Origin,
                authorization_endpoint = holder.Origin + "/authorize",
                token_endpoint = holder.Origin + "/token",
                registration_endpoint = holder.Origin + "/register",
                revocation_endpoint = holder.Origin + "/token",
                scopes_supported = DefaultScopes,
                response_types_supported = CodeResponseTypes,
                grant_types_supported = DcrGrantTypes,
                token_endpoint_auth_methods_supported = TokenAuthMethods,
                code_challenge_methods_supported = PkceMethods,
                authorization_response_iss_parameter_supported = true
            }));

            app.MapPost("/register", async (HttpContext http) =>
            {
                using var doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
                holder!.RegistrationCallCount += 1;
                if (doc.RootElement.TryGetProperty("redirect_uris", out var uris) && uris.ValueKind == JsonValueKind.Array)
                {
                    holder.LastRegisteredRedirectUri = uris.EnumerateArray().FirstOrDefault().GetString();
                }
                http.Response.StatusCode = StatusCodes.Status201Created;
                await http.Response.WriteAsJsonAsync(new
                {
                    client_id = "dcr-notion-client-01",
                    token_endpoint_auth_method = "none"
                });
            });

            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            holder = new LoopbackNotionOAuthMcpServer(app, address.TrimEnd('/'));
            return holder;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
