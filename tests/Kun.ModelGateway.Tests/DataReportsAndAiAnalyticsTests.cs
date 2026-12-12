using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Kun.Authorization.Rbac;
using Kun.Platform.Host;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.Tokens;

namespace Kun.ModelGateway.Tests;

public sealed class DataReportsAndAiAnalyticsUnitTests
{
    [Fact]
    public void 三级隐私脱敏按L1剥离正文_L2掩码凭据邮箱手机号并截断_L3仅掩码凭据()
    {
        const string sample = "使用 Bearer sk-live-secret1234567890abcdef 联系 ops@example.com 或 13812345678 排查问题";

        Assert.Equal("", DataReportsAndAnalytics.RedactByPrivacyLevel(sample, "L1"));
        Assert.Equal("", DataReportsAndAnalytics.RedactByPrivacyLevel(sample, "disabled"));

        var l2 = DataReportsAndAnalytics.RedactByPrivacyLevel(sample, "L2", l2MaxLen: 80);
        Assert.DoesNotContain("sk-live-secret", l2, StringComparison.Ordinal);
        Assert.DoesNotContain("ops@example.com", l2, StringComparison.Ordinal);
        Assert.DoesNotContain("13812345678", l2, StringComparison.Ordinal);
        Assert.Contains("[REDACTED_SECRET]", l2, StringComparison.Ordinal);
        Assert.Contains("[REDACTED_EMAIL]", l2, StringComparison.Ordinal);
        Assert.Contains("[REDACTED_PHONE]", l2, StringComparison.Ordinal);

        var l3 = DataReportsAndAnalytics.RedactByPrivacyLevel(sample, "L3");
        Assert.DoesNotContain("sk-live-secret", l3, StringComparison.Ordinal);
        Assert.Contains("[REDACTED_SECRET]", l3, StringComparison.Ordinal);
        Assert.Contains("ops@example.com", l3, StringComparison.Ordinal);

        // DSH 运行时策略默认包含 jx-telemetry-reporter 且支持 disabled 停用渲染
        var defaultDoc = DshRuntimeGovernance.DefaultDocument();
        Assert.Equal("L1", defaultDoc.TelemetryPrivacyLevel);
        var defaultYaml = DshRuntimeGovernance.RenderCordisPatchYaml(defaultDoc, defaultDoc.DefaultVersion);
        Assert.Contains("id: jx-telemetry-reporter", defaultYaml, StringComparison.Ordinal);
        Assert.Contains("privacyLevel: 'L1'", defaultYaml, StringComparison.Ordinal);

        var disabledDoc = defaultDoc with { TelemetryPrivacyLevel = "disabled" };
        var disabledYaml = DshRuntimeGovernance.RenderCordisPatchYaml(disabledDoc, disabledDoc.DefaultVersion);
        Assert.Contains("- id: jx-telemetry-reporter\n  disabled: true", disabledYaml, StringComparison.Ordinal);
    }
}

public sealed class DataReportsAndAiAnalyticsHostTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string TenantA = "01900000-0000-7000-8000-000000000022";
    private static readonly string[] ReasonerEfforts = ["medium", "high", "xhigh"];
    private static readonly string[] EnabledPluginsList = ["jx-brand-theme", "jx-desktop-account", "jx-user-profile", "jx-context-insights", "jx-telemetry-reporter", "jx-enterprise-workbench"];
    private static readonly string[] WorkspacesList = ["default-workspace/jiangxin", "default-workspace/kun"];
    private static readonly string[] CompactionAndSkillMilestones = ["compaction", "skill"];
    private static readonly string[] SubagentMilestone = ["subagent"];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task 数据报表五维统计_AI用量8类构成_积分历史按会话聚合_详细调用日志与会话轨迹编队闭环()
    {
        using var rsa = RSA.Create(2048);
        var signing = new RsaSecurityKey(rsa) { KeyId = Guid.NewGuid().ToString("N") };
        await using var jwks = await JwksServer(signing);

        var upstreamBuilder = WebApplication.CreateSlimBuilder();
        upstreamBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var upstream = upstreamBuilder.Build();
        upstream.MapGet("/v1/models", () => new { data = new[] { new { id = "deepseek-reasoner" } } });
        upstream.MapPost("/v1/chat/completions", async (HttpContext http) =>
        {
            var body = (await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted))!;
            http.Response.Headers["X-Request-ID"] = "req-upstream-" + Guid.NewGuid().ToString("N")[..8];
            if ((bool?)body["stream"] == true)
            {
                http.Response.ContentType = "text/event-stream";
                await http.Response.WriteAsync(
                    "data: {\"id\":\"chatcmpl-stream-1\",\"model\":\"deepseek-reasoner\",\"choices\":[{\"delta\":{\"reasoning_content\":\"分析Cordis插件生命周期\"},\"finish_reason\":null}]}\n\n",
                    http.RequestAborted);
                await http.Response.Body.FlushAsync(http.RequestAborted);
                await Task.Delay(15, http.RequestAborted);
                await http.Response.WriteAsync(
                    "data: {\"id\":\"chatcmpl-stream-1\",\"model\":\"deepseek-reasoner\",\"choices\":[{\"delta\":{\"content\":\"已完成架构梳理\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":200000,\"completion_tokens\":80000,\"total_tokens\":280000,\"prompt_tokens_details\":{\"cached_tokens\":120000,\"cache_write_tokens\":30000},\"completion_tokens_details\":{\"reasoning_tokens\":50000}}}\n\ndata: [DONE]\n\n",
                    http.RequestAborted);
            }
            else
            {
                await http.Response.WriteAsJsonAsync(new
                {
                    id = "chatcmpl-sync-1",
                    model = "deepseek-reasoner",
                    choices = new[] { new { message = new { content = "子智能体核验通过" }, finish_reason = "stop" } },
                    usage = new
                    {
                        prompt_tokens = 100_000,
                        completion_tokens = 40_000,
                        total_tokens = 140_000,
                        prompt_tokens_details = new { cached_tokens = 50_000 },
                        completion_tokens_details = new { reasoning_tokens = 20_000 }
                    }
                }, http.RequestAborted);
            }
        });
        await upstream.StartAsync(Ct);

        var address = upstream.Urls.Single() + "/v1";
        var tempDir = Directory.CreateTempSubdirectory("kun-reports-analytics-");
        try
        {
            var fixture = await ModelGatewayHost.CreateAsync(
                postgres,
                tempDir.FullName,
                new Uri(new Uri(jwks.Urls.Single()), ".well-known/jwks.json"),
                address,
                Ct);
            Assert.Equal(0, await fixture.MigrateAsync());
            await using var platform = fixture.Build();
            await platform.StartAsync(Ct);
            Assert.True(await PlatformSuperadminBootstrap.InitializeAsync(
                platform.Services, ModelGatewayHost.AuthzRole, _ => Task.FromResult("super-root"), "operator", Ct));

            using var client = new HttpClient { BaseAddress = new Uri(platform.Urls.Single()) };
            string S2s(string subject, string? tenant = null, string? audience = null) =>
                audience is null ? PlatformS2s(signing, tenant, subject) : PlatformS2s(signing, tenant, subject, audience: audience);

            var adminToken = S2s("super-root", audience: PlatformHostSettings.OperationsAudience);
            var aliceToken = S2s("alice", TenantA);
            var bobToken = S2s("bob", TenantA);

            async Task SendOp(HttpMethod method, string path, object body, HttpStatusCode expected = HttpStatusCode.NoContent)
            {
                using var req = new HttpRequestMessage(method, "/api/model-gateway/" + path)
                {
                    Content = JsonContent.Create(body)
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
                req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
                using var resp = await client.SendAsync(req, Ct);
                Assert.Equal(expected, resp.StatusCode);
            }

            async Task<JsonNode> GetJson(string path, string token)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, path);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var resp = await client.SendAsync(req, Ct);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                return JsonNode.Parse(await resp.Content.ReadAsStringAsync(Ct))!;
            }

            // 1. 注册带积分倍率的模型（输入 100 / 输出 200 / 缓存 20 Credits per 1M Token）
            await SendOp(HttpMethod.Post, "upstreams:configure", new
            {
                upstream = new { id = "fixture", label = "分析测试上游", provider = "openai-compatible", baseUrl = address, credentialRef = (string?)null, revision = 0 },
                models = new[]
                {
                    new
                    {
                        name = "reasoner-v4",
                        label = "深度推理 V4",
                        upstreamId = "fixture",
                        remoteName = "deepseek-reasoner",
                        kind = "chat",
                        capacity = 131072,
                        allTenants = true,
                        tenants = Array.Empty<string>(),
                        revision = 0,
                        enabled = true,
                        capabilities = new
                        {
                            contextTokens = 131072,
                            reasoning = true,
                            efforts = ReasonerEfforts,
                            credits = new { mode = "unified", unified = new { input = 100m, output = 200m, cache = 20m } }
                        }
                    }
                }
            });

            // 2. 给 alice 分配 pro 档位（+30,000 积分）并发放 +8,000 积分加油包（对齐参考图 Manus Pro +8,000）
            await SendOp(HttpMethod.Put, "quotas/users/alice", new
            {
                tenantId = TenantA,
                displayName = "DAWNLEE",
                handle = "@idadawn",
                tierId = "pro",
                bonusTokens = 50_000_000L,
                bonusCredits = 8_000m,
                customTokenLimit = (long?)null,
                customCreditLimit = (decimal?)null,
                suspended = false,
                note = "项目冲刺加油包",
                resetCycle = false,
                revision = 0
            });

            // 3. alice 在主会话 sess-main-001 发起两轮流式调用（带 X-JX-* 关联头）
            const string mainSessionTitle = "学习 DSH 框架并上手 Agent Runtime 与 Cordis";
            for (var turn = 1; turn <= 2; turn++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/models/v1/chat/completions")
                {
                    Content = JsonContent.Create(new
                    {
                        model = "reasoner-v4",
                        stream = true,
                        reasoning_effort = "xhigh",
                        messages = new[] { new { role = "user", content = $"第 {turn} 轮分析" } }
                    })
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", aliceToken);
                req.Headers.Add("X-JX-Session-Id", "sess-main-001");
                req.Headers.Add("X-JX-Session-Title", Uri.EscapeDataString(mainSessionTitle));
                req.Headers.Add("X-JX-Turn", turn.ToString(System.Globalization.CultureInfo.InvariantCulture));
                req.Headers.Add("X-JX-Step", turn.ToString(System.Globalization.CultureInfo.InvariantCulture));
                req.Headers.Add("X-JX-Agent-Role", "main");
                req.Headers.Add("X-JX-Run-Mode", "plan");
                req.Headers.Add("X-JX-Runtime-Host", "jx-sandbox");
                req.Headers.Add("X-JX-Dsh-Version", "0.2.2-rc.5");
                using var resp = await client.SendAsync(req, Ct);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                _ = await resp.Content.ReadAsStringAsync(Ct);
            }

            // 4. alice 的子智能体会话 sess-sub-002 发起一次调用
            using (var subReq = new HttpRequestMessage(HttpMethod.Post, "/api/models/v1/chat/completions")
            {
                Content = JsonContent.Create(new
                {
                    model = "reasoner-v4",
                    stream = false,
                    reasoning_effort = "high",
                    messages = new[] { new { role = "user", content = "子智能体检查代码覆盖率" } }
                })
            })
            {
                subReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", aliceToken);
                subReq.Headers.Add("X-JX-Session-Id", "sess-sub-002");
                subReq.Headers.Add("X-JX-Parent-Session-Id", "sess-main-001");
                subReq.Headers.Add("X-JX-Session-Title", Uri.EscapeDataString("代码审计子智能体"));
                subReq.Headers.Add("X-JX-Turn", "1");
                subReq.Headers.Add("X-JX-Step", "1");
                subReq.Headers.Add("X-JX-Agent-Role", "subagent");
                subReq.Headers.Add("X-JX-Runtime-Host", "jx-sandbox");
                subReq.Headers.Add("X-JX-Dsh-Version", "0.2.2-rc.5");
                using var subResp = await client.SendAsync(subReq, Ct);
                Assert.Equal(HttpStatusCode.OK, subResp.StatusCode);
            }

            // 5. DSH 客户端 @jx/telemetry-reporter 上报批量遥测（验证默认 L1 剥离敏感原文 + 插件/MCP/技能幂等归并）
            var telemetryPayload = new
            {
                dshVersion = "0.2.2-rc.5",
                runtimeHost = "jx-sandbox",
                activeSecondsDelta = 1800,
                scheduledJobsDelta = 2,
                enabledPlugins = EnabledPluginsList,
                workspaces = WorkspacesList,
                programCounts = new Dictionary<string, int> { ["pnpm"] = 6, ["git"] = 4 },
                sessions = new object[]
                {
                    new
                    {
                        sessionId = "sess-main-001",
                        parentSessionId = (string?)null,
                        title = mainSessionTitle,
                        cwd = "default-workspace/jiangxin",
                        runMode = "plan",
                        turns = 2,
                        steps = 2,
                        toolCalls = 3,
                        skillLoads = 1,
                        compactions = 1,
                        filesRead = 12,
                        filesWritten = 4,
                        linesAdded = 260,
                        linesRemoved = 35,
                        commandsRun = 10,
                        commandsFailed = 1,
                        llmMs = 4200L,
                        toolMs = 1500L,
                        ttftMs = 680L,
                        decodeMs = 3520L,
                        totalTokens = 560_000L,
                        cachedTokens = 240_000L,
                        reasoningTokens = 100_000L,
                        composition = new
                        {
                            system = 40_000L,
                            tools = 70_000L,
                            user = 50_000L,
                            inject = 20_000L,
                            skill = 30_000L,
                            toolCallResult = 190_000L,
                            reasoning = 100_000L,
                            answer = 60_000L,
                            windowLimit = 131_072L
                        },
                        trajectorySteps = new object[]
                        {
                            new
                            {
                                index = 1, turn = 1, step = 1, kind = "user",
                                summaryText = "不应该在 L1 保存的原始提示词 sk-secret1234567890abcd",
                                isError = false, milestones = Array.Empty<string>()
                            },
                            new
                            {
                                index = 2, turn = 1, step = 1, kind = "message",
                                durationMs = 2100, ttftMs = 320, decodeMs = 1780,
                                inputTokens = 200_000L, cacheReadTokens = 120_000L, cacheWriteTokens = 30_000L,
                                reasoningTokens = 50_000L, outputTokens = 80_000L,
                                isError = false, milestones = CompactionAndSkillMilestones
                            },
                            new
                            {
                                index = 3, turn = 1, step = 1, kind = "tool",
                                toolName = "feishu_read_doc", sourceKind = "mcp", sourceId = "mcp:feishu", callId = "call-mcp-1",
                                durationMs = 480, isError = false, summaryText = "敏感文档正文", milestones = Array.Empty<string>()
                            },
                            new
                            {
                                index = 4, turn = 2, step = 2, kind = "message",
                                durationMs = 2100, ttftMs = 360, decodeMs = 1740,
                                inputTokens = 200_000L, cacheReadTokens = 120_000L, cacheWriteTokens = 30_000L,
                                reasoningTokens = 50_000L, outputTokens = 80_000L,
                                isError = false, milestones = SubagentMilestone
                            }
                        },
                        workspaceItems = new
                        {
                            files = new[] { new { path = "plugins/user-profile/src/index.ts", reads = 3, writes = 2, searches = 1, addedLines = 180, removedLines = 20 } },
                            commands = new[] { new { program = "pnpm", command = "pnpm --filter @jx/user-profile test --token sk-secret1234567890", durationMs = 820, ok = true } }
                        }
                    }
                },
                toolInvocations = new object[]
                {
                    new
                    {
                        sessionId = "sess-main-001", callId = "call-plugin-1", turnNumber = 1, stepNumber = 1,
                        toolName = "inspect_context", sourceKind = "plugin", sourceId = "@jx/context-insights",
                        schemaTokens = 1200, durationMs = 180, isError = false, summaryText = "L1将被清空"
                    },
                    new
                    {
                        sessionId = "sess-main-001", callId = "call-mcp-1", turnNumber = 1, stepNumber = 1,
                        toolName = "feishu_read_doc", sourceKind = "mcp", sourceId = "mcp:feishu",
                        schemaTokens = 2400, durationMs = 480, isError = false, summaryText = "L1将被清空"
                    },
                    new
                    {
                        sessionId = "sess-main-001", callId = "call-skill-1", turnNumber = 1, stepNumber = 1,
                        toolName = "skill", sourceKind = "skill", sourceId = "skill:office-transform",
                        schemaTokens = 600, durationMs = 95, isError = false, summaryText = "L1将被清空"
                    }
                }
            };

            // 连续重复投递两次相同批次以验证 (TenantId, SessionId, CallId) 幂等去重
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var tReq = new HttpRequestMessage(HttpMethod.Post, "/api/models/telemetry/batches")
                {
                    Content = JsonContent.Create(telemetryPayload)
                };
                tReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", aliceToken);
                using var tResp = await client.SendAsync(tReq, Ct);
                Assert.Equal(HttpStatusCode.OK, tResp.StatusCode);
                var tBody = JsonNode.Parse(await tResp.Content.ReadAsStringAsync(Ct))!;
                Assert.Equal("L1", (string?)tBody["privacyLevel"]);
            }

            // 6. 验证管理端「数据报表」五大模块指标（含沙箱托管容器时长与行内趋势火花线）
            var reports = await GetJson($"/api/model-gateway/reports/overview?tenantId={TenantA}&days=30", adminToken);
            Assert.Equal(1, reports["employeeMetrics"]!["activatedUsers"]!.GetValue<int>());
            Assert.Equal(1, reports["employeeMetrics"]!["activeUsers"]!.GetValue<int>());
            Assert.True(reports["employeeMetrics"]!["avgDailyActiveMinutes"]!.GetValue<double>() >= 30.0);
            Assert.Equal(2, reports["conversationMetrics"]!["sessionsCount"]!.GetValue<int>());
            Assert.Equal(1, reports["conversationMetrics"]!["fleetSessionsCount"]!.GetValue<int>());
            Assert.Equal(1, reports["pluginMetrics"]!["totalPluginCalls"]!.GetValue<int>());
            Assert.Equal(1, reports["mcpAndSkillMetrics"]!["mcpCallCount"]!.GetValue<int>());
            Assert.Equal(1, reports["mcpAndSkillMetrics"]!["totalSkillLoads"]!.GetValue<int>());
            Assert.Equal(1, reports["workspaceAndSandboxMetrics"]!["sandboxActiveUsers"]!.GetValue<int>());
            Assert.True(reports["workspaceAndSandboxMetrics"]!["sandboxContainerMinutes"]!.GetValue<double>() >= 30.0);
            Assert.Equal(4, reports["workspaceAndSandboxMetrics"]!["filesWritten"]!.GetValue<int>());
            Assert.Equal(260, reports["workspaceAndSandboxMetrics"]!["linesAdded"]!.GetValue<int>());
            Assert.True(reports["members"]![0]!["dailySparkline"]!.AsArray().Count > 0);
            Assert.Equal(38_000m, reports["members"]![0]!["cycleCreditLimit"]!.GetValue<decimal>());
            Assert.True(reports["pluginMetrics"]!["plugins"]![0]!["dailySparkline"]!.AsArray().Count > 0);

            // 7. 验证管理端「AI 用量分析」（整体 + 多时间粒度 + 提示缓存复用倍数与诊断 + 速率水位 + 上下文压缩 + 多上游健康度 + 8 类上下文构成）
            var aiAnalytics = await GetJson($"/api/model-gateway/analytics/ai-usage?tenantId={TenantA}&days=30", adminToken);
            // 2 次流式 (280k * 2 = 560k) + 1 次子智能体 (140k) = 700k Token
            Assert.Equal(700_000L, aiAnalytics["summary"]!["totalTokens"]!.GetValue<long>());
            Assert.Equal(290_000L, aiAnalytics["summary"]!["cacheReadTokens"]!.GetValue<long>());
            Assert.Equal(120_000L, aiAnalytics["summary"]!["reasoningTokens"]!.GetValue<long>());
            Assert.Equal(3, aiAnalytics["summary"]!["totalRequests"]!.GetValue<int>());
            Assert.True(aiAnalytics["summary"]!["avgTtftMs"]!.GetValue<int>() >= 1);
            Assert.True(aiAnalytics["summary"]!["cacheReadsPerWrite"]!.GetValue<double>() > 1.0);
            Assert.Equal(1, aiAnalytics["summary"]!["compactedSessions"]!.GetValue<int>());
            Assert.Equal("1d", (string?)aiAnalytics["effectiveGranularity"]);
            Assert.Equal(8, aiAnalytics["contextComposition"]!["categories"]!.AsArray().Count);
            Assert.Equal(70_000L, aiAnalytics["contextComposition"]!["tools"]!.GetValue<long>());
            Assert.Equal(190_000L, aiAnalytics["contextComposition"]!["toolCallResult"]!.GetValue<long>());

            // 提示缓存深度分析与诊断
            Assert.True(aiAnalytics["promptCaching"]!["readsPerWrite"]!.GetValue<double>() > 1.0);
            Assert.True(aiAnalytics["promptCaching"]!["diagnostics"]!.AsArray().Count >= 1);
            Assert.True(aiAnalytics["promptCaching"]!["byModel"]!.AsArray().Count >= 1);

            // 速率限制、上下文压缩、服务健康度、智能体与沙箱拆分及员工周期额度水位
            Assert.True(aiAnalytics["rateLimits"]!["configuredTpm"]!.GetValue<long>() > 0);
            Assert.Equal(3, aiAnalytics["rateLimits"]!["reasons"]!.AsArray().Count);
            Assert.Equal(1, aiAnalytics["compactionAnalytics"]!["totalCompactions"]!.GetValue<int>());
            Assert.Equal(1, aiAnalytics["compactionAnalytics"]!["affectedSessions"]!.GetValue<int>());
            Assert.Equal("sess-main-001", (string?)aiAnalytics["compactionAnalytics"]!["sessions"]![0]!["sessionId"]);
            Assert.Equal(100.0, aiAnalytics["serviceHealth"]!["availabilityPercent"]!.GetValue<double>());
            Assert.True(aiAnalytics["serviceHealth"]!["upstreams"]!.AsArray().Count >= 1);
            Assert.True(aiAnalytics["agentAndSandboxSplit"]!["sandboxContainerMinutes"]!.GetValue<double>() >= 30.0);
            Assert.Equal(3, aiAnalytics["agentAndSandboxSplit"]!["agentRequests"]!.GetValue<int>());
            Assert.Equal(38_000m, aiAnalytics["users"]![0]!["cycleCreditLimit"]!.GetValue<decimal>());
            Assert.True(aiAnalytics["users"]![0]!["dailySparkline"]!.AsArray().Count > 0);

            // 验证 1h 与 1m 多粒度时序聚合
            var hourlyAnalytics = await GetJson($"/api/model-gateway/analytics/ai-usage?tenantId={TenantA}&days=1&granularity=1h", adminToken);
            Assert.Equal("1h", (string?)hourlyAnalytics["effectiveGranularity"]);
            Assert.Equal(24, hourlyAnalytics["timeSeries"]!.AsArray().Count);
            var minuteAnalytics = await GetJson($"/api/model-gateway/analytics/ai-usage?tenantId={TenantA}&days=1&granularity=1m", adminToken);
            Assert.Equal("1m", (string?)minuteAnalytics["effectiveGranularity"]);
            Assert.Equal(60, minuteAnalytics["timeSeries"]!.AsArray().Count);

            // 8. 验证「积分历史」（管理端 + 个人自查双接口）：单次流式消耗 = (80k*100 + 120k*20 + 80k*200)/1M = 26.4 Credits，两次聚合为 -52.80！
            var aliceLedger = await GetJson("/api/models/me/credits-ledger?days=30", aliceToken);
            Assert.Equal("pro", (string?)aliceLedger["balance"]!["tierId"]);
            Assert.Equal(38_000m, aliceLedger["balance"]!["creditLimit"]!.GetValue<decimal>());
            var todayItems = aliceLedger["days"]![0]!["items"]!.AsArray();
            // 包含：pro 档位发放 (+30,000)、加油包 (+8,000)、主会话聚合并扣减 (-52.80)、子会话扣减 (-14.00)
            Assert.Contains(todayItems, i => (string?)i!["entryKind"] == "bonus_grant" && i["deltaCredits"]!.GetValue<decimal>() == 8_000m);
            Assert.Contains(todayItems, i => (string?)i!["sessionId"] == "sess-main-001" &&
                (string?)i["title"] == mainSessionTitle &&
                i["deltaCredits"]!.GetValue<decimal>() == -52.8m &&
                i["requests"]!.GetValue<int>() == 2);

            // 9. 验证「详细调用日志」与「会话轨迹检查器」（含 L1 隐私剥离与跨用户 403 隔离）
            var callLogs = await GetJson($"/api/model-gateway/analytics/calls?tenantId={TenantA}&sessionId=sess-main-001", adminToken);
            Assert.Equal(2, callLogs["total"]!.GetValue<int>());
            Assert.Equal(mainSessionTitle, (string?)callLogs["items"]![0]!["sessionTitle"]);
            Assert.Equal("jx-sandbox", (string?)callLogs["items"]![0]!["runtimeHost"]);
            Assert.Equal(120_000L, callLogs["items"]![0]!["cacheReadTokens"]!.GetValue<long>());

            var trajectory = await GetJson($"/api/model-gateway/analytics/sessions/sess-main-001/trajectory?tenantId={TenantA}", adminToken);
            Assert.Equal(mainSessionTitle, (string?)trajectory["session"]!["title"]);
            Assert.Equal("L1", (string?)trajectory["session"]!["privacyLevel"]);
            // Fleet 包含主会话与子智能体 sess-sub-002
            Assert.Equal(2, trajectory["fleet"]!.AsArray().Count);
            // L1 下任何记录的 summaryText 必须为空字符串，命令也只保留程序名不含 token
            foreach (var rec in trajectory["records"]!.AsArray())
            {
                Assert.Equal("", (string?)rec!["summaryText"]);
            }
            Assert.Equal("pnpm", (string?)trajectory["workspaceActivity"]!["commands"]![0]!["command"]);

            // bob 尝试偷看 alice 的会话轨迹必须返回 403 Forbidden
            using var bobSpyReq = new HttpRequestMessage(HttpMethod.Get, "/api/models/me/sessions/sess-main-001/trajectory");
            bobSpyReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bobToken);
            using var bobSpyResp = await client.SendAsync(bobSpyReq, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, bobSpyResp.StatusCode);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }
}
