using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Kun.Authorization.Rbac;
using Kun.Errors;
using Kun.Platform.Host;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.Tokens;

namespace Kun.ModelGateway.Tests;

public sealed class ModelUsageQuotasAndDshRuntimeUnitTests
{
    [Fact]
    public void 积分折算按统一或峰谷窗口与百万Token倍率精确结算_连续天数与注入防护通过()
    {
        var capabilities = new ModelCapabilities(
            Credits: new CreditPolicy(
                Mode: "peak",
                Peak: new CreditRates(Input: 10m, Output: 20m, Cache: 2m),
                OffPeak: new CreditRates(Input: 5m, Output: 10m, Cache: 1m),
                Windows: [new CreditWindow([1, 2, 3, 4, 5], "09:00", "18:00")]));

        // 周三北京时间 10:30（UTC 02:30）命中峰时：未缓存输入 600k * 10 + 缓存 400k * 2 + 输出 500k * 20 = (6000 + 800 + 10000) / 1000 = 16.8 Credits
        var wedPeakUtc = new DateTimeOffset(2026, 12, 9, 2, 30, 0, TimeSpan.Zero);
        var peakCredits = ModelUsageAndQuotas.ComputeCredits(capabilities, 1_000_000, 500_000, 400_000, wedPeakUtc);
        Assert.Equal(16.8m, peakCredits);

        // 周三北京时间 21:00（UTC 13:00）命中闲时：(600k * 5 + 400k * 1 + 500k * 10) / 1M = 8.4 Credits
        var wedOffPeakUtc = new DateTimeOffset(2026, 12, 9, 13, 0, 0, TimeSpan.Zero);
        var offPeakCredits = ModelUsageAndQuotas.ComputeCredits(capabilities, 1_000_000, 500_000, 400_000, wedOffPeakUtc);
        Assert.Equal(8.4m, offPeakCredits);

        // 连续活跃天数计算
        var (longest, current) = ModelUsageAndQuotas.ComputeStreaks(
            ["2026-12-01", "2026-12-02", "2026-12-03", "2026-12-08", "2026-12-09", "2026-12-10"],
            "2026-12-10");
        Assert.Equal(3, longest);
        Assert.Equal(3, current);

        // DSH 运行时策略生成补丁与路径/YAML 注入拦截
        var doc = DshRuntimeGovernance.DefaultDocument();
        var yaml = DshRuntimeGovernance.RenderCordisPatchYaml(doc, doc.DefaultVersion);
        Assert.Contains("id: tool-plugin-manager", yaml, StringComparison.Ordinal);
        Assert.Contains("id: jx-user-profile", yaml, StringComparison.Ordinal);
        Assert.Contains("id: jx-context-insights", yaml, StringComparison.Ordinal);
        Assert.Contains("id: jx-enterprise-workbench\n  disabled: true", yaml, StringComparison.Ordinal);

        // 尝试路径穿越注入必须被拒绝
        var traversalPlugin = doc.Plugins[2] with { EntryPath = "../node_modules/@jx/user-profile/../../etc/passwd.js" };
        Assert.Throws<ErrorException>(() => DshRuntimeGovernance.ValidateInput(new DshRuntimePolicyInput(
            null,
            doc.DefaultVersion,
            doc.MinCompatibleVersion,
            null,
            [],
            [],
            doc.Releases,
            doc.Sandbox,
            [doc.Plugins[0], doc.Plugins[1], traversalPlugin],
            0)));

        // 尝试停用必需的品牌插件必须被拒绝
        var disabledBrand = doc.Plugins[0] with { Mandatory = false, DefaultEnabled = false };
        Assert.Throws<ErrorException>(() => DshRuntimeGovernance.ValidateInput(new DshRuntimePolicyInput(
            null,
            doc.DefaultVersion,
            doc.MinCompatibleVersion,
            null,
            [],
            [],
            doc.Releases,
            doc.Sandbox,
            [disabledBrand, .. doc.Plugins.Skip(1)],
            0)));
    }
}

public sealed class ModelUsageQuotasAndDshRuntimeHostTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string TenantA = "01900000-0000-7000-8000-000000000011";
    private static readonly string[] ReasonerEfforts = ["medium", "high", "xhigh"];
    private static readonly string[] CanaryAlice = ["alice"];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task 双轨计量落库_多档位额度拦截与调额生效_全员与单人画像及DSH运行时灰度补丁闭环()
    {
        using var rsa = RSA.Create(2048);
        var signing = new RsaSecurityKey(rsa) { KeyId = Guid.NewGuid().ToString("N") };
        await using var jwks = await JwksServer(signing);

        var upstreamBuilder = WebApplication.CreateSlimBuilder();
        upstreamBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var upstream = upstreamBuilder.Build();
        var upstreamCalls = 0;
        upstream.MapGet("/v1/models", () => new { data = new[] { new { id = "deepseek-reasoner" } } });
        upstream.MapPost("/v1/chat/completions", async (HttpContext http) =>
        {
            var body = (await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted))!;
            Interlocked.Increment(ref upstreamCalls);
            if ((bool?)body["stream"] == true)
            {
                http.Response.ContentType = "text/event-stream";
                await http.Response.WriteAsync(
                    "data: {\"model\":\"deepseek-reasoner\",\"choices\":[{\"delta\":{\"reasoning_content\":\"先思考\",\"content\":\"再回答\"}}],\"usage\":{\"prompt_tokens\":100000,\"completion_tokens\":50000,\"total_tokens\":150000,\"prompt_cache_hit_tokens\":20000}}\n\ndata: [DONE]\n\n",
                    http.RequestAborted);
            }
            else
            {
                await http.Response.WriteAsJsonAsync(new
                {
                    model = "deepseek-reasoner",
                    choices = new[] { new { message = new { content = "标准回复" } } },
                    usage = new { prompt_tokens = 200_000, completion_tokens = 100_000, total_tokens = 300_000 }
                }, http.RequestAborted);
            }
        });
        await upstream.StartAsync(Ct);

        var address = upstream.Urls.Single() + "/v1";
        var tempDir = Directory.CreateTempSubdirectory("kun-usage-quota-dsh-");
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

            // 1. 配置带积分倍率的模型并上线（输入 10 / 输出 20 / 缓存 2 Credits per 1M Token）
            await SendOp(HttpMethod.Post, "upstreams:configure", new
            {
                upstream = new { id = "fixture", label = "计费上游", provider = "openai-compatible", baseUrl = address, credentialRef = (string?)null, revision = 0 },
                models = new[]
                {
                    new
                    {
                        name = "reasoner-pro",
                        label = "深度推理模型",
                        upstreamId = "fixture",
                        remoteName = "deepseek-reasoner",
                        kind = "chat",
                        capacity = 65536,
                        allTenants = true,
                        tenants = Array.Empty<string>(),
                        revision = 0,
                        enabled = true,
                        capabilities = new
                        {
                            contextTokens = 65536,
                            reasoning = true,
                            efforts = ReasonerEfforts,
                            credits = new { mode = "unified", unified = new { input = 10m, output = 20m, cache = 2m } }
                        }
                    }
                }
            });

            // 2. 新建一个严格限额档位 trial-mini（上限 400,000 Token / 5 Credits），并分配给 alice
            var initialQuotas = await GetJson("/api/model-gateway/quotas", adminToken);
            Assert.Equal(5, initialQuotas["tiers"]!.AsArray().Count);

            await SendOp(HttpMethod.Post, "quotas/tiers", new
            {
                id = "trial-mini",
                name = "微额体验档",
                description = "用于测试额度耗尽自动拦截",
                period = "monthly",
                tokenLimit = 400_000L,
                creditLimit = 5m,
                alertPercent = 80,
                maxReasoningEffort = (string?)null,
                isDefault = false,
                sortOrder = 5,
                revision = 0
            });

            await SendOp(HttpMethod.Put, "quotas/users/alice", new
            {
                tenantId = TenantA,
                displayName = "DAWNLEE",
                handle = "@idadawn",
                tierId = "trial-mini",
                bonusTokens = 0L,
                bonusCredits = 0m,
                customTokenLimit = (long?)null,
                customCreditLimit = (decimal?)null,
                suspended = false,
                note = "分配微额档",
                resetCycle = false,
                revision = 0
            });

            async Task<HttpResponseMessage> ChatAs(string user, bool stream = false, string? effort = "xhigh")
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/models/v1/chat/completions")
                {
                    Content = JsonContent.Create(new
                    {
                        model = "reasoner-pro",
                        stream,
                        reasoning_effort = effort,
                        messages = new[] { new { role = "user", content = "帮我分析产线能耗" } }
                    })
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", S2s(user, TenantA));
                return await client.SendAsync(req, Ct);
            }

            // alice 第一次非流式调用：消耗 300,000 Token（200k*10 + 100k*20 = 4.0 Credits）-> 成功
            using (var r1 = await ChatAs("alice", stream: false, effort: "xhigh"))
                Assert.Equal(HttpStatusCode.OK, r1.StatusCode);

            // alice 第二次流式调用：消耗 150,000 Token（80k*10 + 20k*2 + 50k*20 = 1.84 Credits），累计 450,000 Token / 5.84 Credits -> 成功并跨过上限
            using (var r2 = await ChatAs("alice", stream: true, effort: "xhigh"))
            {
                Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
                _ = await r2.Content.ReadAsStringAsync(Ct);
            }

            // bob 使用默认 standard 档位调用一次（300,000 Token / 4.0 Credits）-> 成功
            using (var rBob = await ChatAs("bob", stream: false, effort: "low"))
                Assert.Equal(HttpStatusCode.OK, rBob.StatusCode);

            Assert.Equal(3, upstreamCalls);

            // alice 第三次调用：已被前置额度门禁拦截（429 RATE_LIMITED），上游调用次数不变！
            using (var rBlocked = await ChatAs("alice", stream: false))
            {
                Assert.Equal(HttpStatusCode.TooManyRequests, rBlocked.StatusCode);
                var err = JsonNode.Parse(await rBlocked.Content.ReadAsStringAsync(Ct))!;
                Assert.StartsWith("#/quota/", (string?)err["pointer"], StringComparison.Ordinal);
            }
            Assert.Equal(3, upstreamCalls);

            // 给 alice 追加加油包（+500,000 Token, +10 Credits），再次调用立即放行
            await SendOp(HttpMethod.Put, "quotas/users/alice", new
            {
                tenantId = TenantA,
                displayName = "DAWNLEE",
                handle = "@idadawn",
                tierId = "trial-mini",
                bonusTokens = 500_000L,
                bonusCredits = 10m,
                customTokenLimit = (long?)null,
                customCreditLimit = (decimal?)null,
                suspended = false,
                note = "追加加油包",
                resetCycle = false,
                revision = 1
            });
            using (var rUnblocked = await ChatAs("alice", stream: false, effort: "xhigh"))
                Assert.Equal(HttpStatusCode.OK, rUnblocked.StatusCode);
            Assert.Equal(4, upstreamCalls);

            // 3. 核验后台「所有人」汇总大盘与「每个人」画像，以及成员自查 /api/models/me/profile
            var overview = await GetJson($"/api/model-gateway/usage/overview?tenantId={TenantA}&days=30", adminToken);
            Assert.Equal(1_050_000L, overview["summary"]!["totalTokens"]!.GetValue<long>());
            Assert.Equal(2, overview["summary"]!["activeUsers"]!.GetValue<int>());
            Assert.Equal(2, overview["users"]!.AsArray().Count);

            var aliceProfile = await GetJson("/api/models/me/profile", S2s("alice", TenantA));
            Assert.Equal("DAWNLEE", (string?)aliceProfile["displayName"]);
            Assert.Equal("@idadawn", (string?)aliceProfile["handle"]);
            Assert.Equal(750_000L, aliceProfile["stats"]!["cumulativeTokens"]!.GetValue<long>());
            Assert.Equal(9.84m, aliceProfile["stats"]!["cumulativeCredits"]!.GetValue<decimal>());
            Assert.Equal(1, aliceProfile["stats"]!["currentStreakDays"]!.GetValue<int>());
            Assert.Equal("xhigh", (string?)aliceProfile["stats"]!["topReasoningEffort"]);
            Assert.Equal("trial-mini", (string?)aliceProfile["quota"]!["tierId"]);
            Assert.Equal(900_000L, aliceProfile["quota"]!["tokenLimit"]!.GetValue<long>());
            Assert.NotEmpty(aliceProfile["heatmapDays"]!.AsArray());

            // 4. 核验 DSH 运行时版本灰度与默认启用插件补丁下发
            var runtimeView = await GetJson("/api/model-gateway/dsh-runtime", adminToken);
            Assert.Equal("0.2.2-rc.5", (string?)runtimeView["policy"]!["defaultVersion"]);
            var existingPlugins = runtimeView["policy"]!["plugins"]!.AsArray();

            await SendOp(HttpMethod.Put, "dsh-runtime", new
            {
                tenantId = (string?)null,
                defaultVersion = "0.2.2-rc.5",
                minCompatibleVersion = "0.2.2-rc.5",
                canaryVersion = "0.2.3-rc.1",
                canaryTenants = Array.Empty<string>(),
                canarySubjects = CanaryAlice,
                releases = new object[]
                {
                    new
                    {
                        version = "0.2.2-rc.5",
                        channel = "stable-rc",
                        status = "active",
                        sandboxTemplate = "jx-sandbox-workstation-dsh-0-2-2-rc5",
                        sandboxImage = "jx-sandbox:workstation-dsh-0.2.2-rc.5",
                        desktopDownloadUrl = (string?)null,
                        desktopSha256 = (string?)null,
                        releaseNotes = "当前生产稳定版",
                        publishedAt = "2026-12-10"
                    },
                    new
                    {
                        version = "0.2.3-rc.1",
                        channel = "canary-rc",
                        status = "canary",
                        sandboxTemplate = "jx-sandbox-workstation-dsh-0-2-3-rc1",
                        sandboxImage = "jx-sandbox:workstation-dsh-0.2.3-rc.1",
                        desktopDownloadUrl = "https://downloads.zcclaw.cn/jiangxin-0.2.3-rc.1.dmg",
                        desktopSha256 = new string('a', 64),
                        releaseNotes = "下一代灰度候选版",
                        publishedAt = "2026-12-10"
                    }
                },
                sandbox = new
                {
                    mode = "embedded_workstation",
                    dshPort = 3180,
                    desktopVerifyPort = 6081,
                    idlePauseMinutes = 30,
                    maxInstances = 200,
                    disableUserPluginInstall = true
                },
                plugins = existingPlugins,
                revision = 0
            });

            var aliceEffective = await GetJson("/api/models/dsh-runtime/effective", S2s("alice", TenantA));
            Assert.Equal("0.2.3-rc.1", (string?)aliceEffective["targetVersion"]);
            Assert.Equal("canary", (string?)aliceEffective["channel"]);
            Assert.Equal("jx-sandbox-workstation-dsh-0-2-3-rc1", (string?)aliceEffective["sandboxTemplate"]);
            Assert.Contains("jx-user-profile", aliceEffective["enabledPluginIds"]!.AsArray().Select(x => (string?)x));
            Assert.Contains("jx-context-insights", aliceEffective["enabledPluginIds"]!.AsArray().Select(x => (string?)x));
            Assert.Contains("id: jx-user-profile", (string?)aliceEffective["patchYaml"], StringComparison.Ordinal);

            var bobEffective = await GetJson("/api/models/dsh-runtime/effective", S2s("bob", TenantA));
            Assert.Equal("0.2.2-rc.5", (string?)bobEffective["targetVersion"]);
            Assert.Equal("default", (string?)bobEffective["channel"]);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }
}
