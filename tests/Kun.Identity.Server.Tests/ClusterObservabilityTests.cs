using System.Net;
using System.Text;
using System.Text.Json;
using Kun.Authorization;
using Kun.Authorization.Rbac.Abstractions;
using Kun.Core.MultiTenancy;
using Kun.Identity.Abstractions;
using Kun.Runtime;
using Kun.Security;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server.Tests;

public sealed class ClusterObservabilityTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly string[] JaegerServices = ["kun-platform", "kun-gateway"];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void 进程日志与外部日志使用相同的凭据遮蔽与属性白名单()
    {
        Assert.Equal("Request failed", ConsoleLogProjection.Message("Request failed"));
        Assert.Equal("[redacted]", ConsoleLogProjection.Message("Host=db;Password=hidden"));
        Assert.Equal("[redacted]", ConsoleLogProjection.Message("GET https://example.invalid/?id=hidden"));
        Assert.Equal("[redacted]", ConsoleLogProjection.Message("Authorization: Bearer hidden"));
        var attributes = ConsoleLogProjection.Attributes(new Dictionary<string, string>
        {
            ["env"] = "prod",
            ["StatusCode"] = "401",
            ["payload"] = "hidden",
            ["Cookie"] = "hidden"
        });
        Assert.Equal(2, attributes.Count);
        Assert.Equal("401", attributes["StatusCode"]);
        Assert.Equal("prod", attributes["env"]);
    }

    [Theory]
    [InlineData("250m", 0.25)]
    [InlineData("500000000n", 0.5)]
    [InlineData("150000u", 0.15)]
    [InlineData("8", 8.0)]
    [InlineData("", 0.0)]
    public void 解析_Kubernetes_CPU_数量单位(string raw, double expected) =>
        Assert.Equal(expected, ClusterObservabilityService.ParseCpuCores(raw), 4);

    [Theory]
    [InlineData("1024Ki", 1024L * 1024L)]
    [InlineData("512Mi", 512L * 1024L * 1024L)]
    [InlineData("16Gi", 16L * 1024L * 1024L * 1024L)]
    [InlineData("2000M", 2_000_000_000L)]
    [InlineData("4096", 4096L)]
    public void 解析_Kubernetes_字节容量单位(string raw, long expected) =>
        Assert.Equal(expected, ClusterObservabilityService.ParseByteQuantity(raw));

    [Fact]
    public async Task 内置原生插件默认启用_支持单机宿主回退与模拟K3s节点监控及Cordon调度和配置探测()
    {
        IPluginContext? authzContext = null;
        await using var host = await AccountsHost.Start(
            postgres,
            configure: builder =>
            {
                builder.Services.AddDeliveryIntegrations();
                builder.Services.AddHttpContextAccessor();
                builder.Services.AddSingleton<ICurrentUser, TestGatewayCurrentUser>();
                builder.Services.AddAuthentication()
                    .AddScheme<AuthenticationSchemeOptions, TestGatewayAuthHandler>(TestGatewayAuthHandler.SchemeName, _ => { });
                builder.Services.AddSingleton<IStartupFilter, TestIntegrationsGatewayFilter>();
            },
            mapEndpoints: app => app.MapDeliveryIntegrations(() => authzContext ?? throw new InvalidOperationException("缺少 authz 上下文。")));

        var operatorPerson = await AccountSupport.CreatePerson(host, "平台运营", platform: true);
        var stubAuthz = new StubSuperadminPlugin(operatorPerson.Person.Id.ToString("D"));
        await host.Loader.MountAsync(
            [new(new PluginEntry("authz", "kun.authz", "1.0.0", ScopeKey.Global, 0, JsonSerializer.SerializeToElement(new { })),
                stubAuthz, [AuthzDefinition.SuperadminBypassKey])],
            Ct);
        await host.Loader.WhenIdleAsync(Ct);
        authzContext = stubAuthz.CapturedContext;

        var (tenant, _, tenantAdmin) = await OrgConsoleTests.AdminAsync(host);
        // 新建第二个空间以覆盖多租户集群下写权限隔离
        _ = host.Tenants.Add("second-enterprise");

        var opBrowser = host.NewBrowser();
        OrgConsoleTests.Authenticate(opBrowser.Http, ConnectionHarness.MakePrincipal(
            operatorPerson.Person.Id.ToString("D"), null, PrincipalKind.User, null, Guid.NewGuid()));

        var runtimeLogs = await OrgConsoleTests.RequestAsync(opBrowser.Http, HttpMethod.Get, "api/integrations/audit/runtime-logs?limit=20");
        Assert.Equal(HttpStatusCode.OK, runtimeLogs.Status);
        Assert.False(string.IsNullOrWhiteSpace(runtimeLogs.Body.GetProperty("host").GetString()));
        Assert.True(runtimeLogs.Body.TryGetProperty("items", out _));

        // 1. 最低配置下 k3s_observability 作为 K8s 集群版应用插件默认未启用（6 个菜单、6 个按钮，builtin_plugin + embed_menu），平台运营可在应用中心一键安装启用
        var appsRes = await OrgConsoleTests.RequestAsync(tenantAdmin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/apps");
        Assert.Equal(HttpStatusCode.OK, appsRes.Status);
        var obsApp = appsRes.Body.GetProperty("items").EnumerateArray()
            .Single(a => a.GetProperty("code").GetString() == "k3s_observability");
        Assert.False(obsApp.GetProperty("enabled").GetBoolean());
        Assert.Equal("builtin_plugin", obsApp.GetProperty("deliveryMode").GetString());
        Assert.Equal("embed_menu", obsApp.GetProperty("openMode").GetString());
        Assert.Equal(6, obsApp.GetProperty("menuCount").GetInt32());
        Assert.Equal(6, obsApp.GetProperty("buttonCount").GetInt32());

        var disabled = await OrgConsoleTests.RequestAsync(tenantAdmin, HttpMethod.Get, "api/integrations/cluster-observability/nodes");
        Assert.Equal(HttpStatusCode.Forbidden, disabled.Status);

        var installObs = await OrgConsoleTests.RequestAsync(opBrowser.Http, HttpMethod.Put,
            $"api/integrations/org-console/{tenant}/apps/k3s_observability",
            new { name = "K3s 节点与可观测中心", enabled = true });
        Assert.Equal(HttpStatusCode.OK, installObs.Status);
        Assert.True(installObs.Body.GetProperty("enabled").GetBoolean());

        var permRes = await OrgConsoleTests.RequestAsync(opBrowser.Http, HttpMethod.Get, "api/integrations/apps/k3s_observability/me/permissions");
        Assert.Equal(HttpStatusCode.OK, permRes.Status);
        Assert.True(permRes.Body.GetProperty("isAdministrator").GetBoolean());
        Assert.Equal(6, permRes.Body.GetProperty("menus").GetArrayLength());

        // 2. 未连接外部 K3s 时自动回退单机宿主实时服务器状态
        var hostOverview = await OrgConsoleTests.RequestAsync(opBrowser.Http, HttpMethod.Get, "api/integrations/cluster-observability/overview");
        Assert.Equal(HttpStatusCode.OK, hostOverview.Status);
        Assert.Equal("host_runtime", hostOverview.Body.GetProperty("sourceMode").GetString());
        Assert.Equal(1, hostOverview.Body.GetProperty("summary").GetProperty("totalNodes").GetInt32());

        // 3. SSRF 防护：拒绝指向云元数据保留地址的监控端点
        var cfgInitial = await OrgConsoleTests.RequestAsync(opBrowser.Http, HttpMethod.Get, "api/integrations/cluster-observability/config");
        Assert.Equal(HttpStatusCode.OK, cfgInitial.Status);
        var rev0 = cfgInitial.Body.GetProperty("revision").GetInt64();

        var ssrfAttempt = await OrgConsoleTests.RequestAsync(opBrowser.Http, HttpMethod.Put, "api/integrations/cluster-observability/config",
            new
            {
                revision = rev0,
                edition = "k3s",
                prometheus = new { enabled = true, endpointUrl = "http://169.254.169.254/latest/meta-data" }
            });
        Assert.Equal(HttpStatusCode.BadRequest, ssrfAttempt.Status);
        Assert.Equal("INPUT_INVALID", ssrfAttempt.Body.GetProperty("code").GetString());

        // 4. 挂载模拟 K3s + Prometheus + ELK + Jaeger + Grafana 上游并保存配置（验证凭据加密落盘不回显明文）
        var fakeCluster = new FakeObservabilityUpstreamHandler();
        var obsService = host.Services.GetRequiredService<IdentityAccountGate>().Service!.ClusterObservability;
        obsService.HttpHandlerOverride = fakeCluster;

        var savedCfg = await OrgConsoleTests.RequestAsync(opBrowser.Http, HttpMethod.Put, "api/integrations/cluster-observability/config",
            new
            {
                revision = rev0,
                edition = "k3s",
                clusterName = "k3s-prod-cluster",
                k3s = new
                {
                    enabled = true,
                    useInCluster = false,
                    apiServerUrl = "https://k3s-api.observability.test:6443",
                    bearerToken = "k3s-sa-secret-token-xyz",
                    defaultNamespace = "kun"
                },
                otel = new
                {
                    enabled = true,
                    otlpEndpoint = "http://otel-collector.observability.test:4317",
                    protocol = "grpc",
                    exportTraces = true,
                    exportMetrics = true,
                    exportLogs = true,
                    enrichBaggage = true
                },
                prometheus = new
                {
                    enabled = true,
                    endpointUrl = "http://prometheus.observability.test:9090",
                    externalUrl = "https://prom.example.test"
                },
                grafana = new
                {
                    enabled = true,
                    externalUrl = "https://grafana.example.test",
                    nodeDashboardPath = "/d/k3s-nodes",
                    microserviceDashboardPath = "/d/kun-otel-apm"
                },
                elk = new
                {
                    enabled = true,
                    elasticsearchUrl = "http://elasticsearch.observability.test:9200",
                    kibanaUrl = "https://kibana.example.test",
                    indexPattern = "k3s-logs-*,kun-logs-*",
                    apiKey = "elk-api-key-secret"
                },
                tracing = new
                {
                    enabled = true,
                    provider = "jaeger",
                    queryUrl = "http://jaeger.observability.test:16686",
                    externalUiUrl = "https://jaeger.example.test"
                }
            });
        Assert.Equal(HttpStatusCode.OK, savedCfg.Status);
        Assert.Equal(1L, savedCfg.Body.GetProperty("revision").GetInt64());
        Assert.True(savedCfg.Body.GetProperty("hasRuntimeOverride").GetBoolean());
        Assert.True(savedCfg.Body.GetProperty("config").GetProperty("k3s").GetProperty("hasBearerToken").GetBoolean());
        Assert.DoesNotContain("k3s-sa-secret-token-xyz", savedCfg.Body.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("elk-api-key-secret", savedCfg.Body.GetRawText(), StringComparison.Ordinal);

        // 5. 多租户环境下普通空间管理员只读可看节点，但禁止执行集群 Cordon 调度与全局配置覆写
        var tenantReadNodes = await OrgConsoleTests.RequestAsync(tenantAdmin, HttpMethod.Get, "api/integrations/cluster-observability/nodes");
        Assert.Equal(HttpStatusCode.OK, tenantReadNodes.Status);
        Assert.Equal("k3s_api", tenantReadNodes.Body.GetProperty("sourceMode").GetString());
        Assert.False(tenantReadNodes.Body.GetProperty("canCordon").GetBoolean());
        Assert.Equal(2, tenantReadNodes.Body.GetProperty("nodes").GetArrayLength());

        var tenantForbiddenCordon = await OrgConsoleTests.RequestAsync(tenantAdmin, HttpMethod.Post, "api/integrations/cluster-observability/nodes/k3s-worker-01/cordon", new { });
        Assert.Equal(HttpStatusCode.Forbidden, tenantForbiddenCordon.Status);

        // 6. 平台运营超管执行 K3s 节点 Cordon 与 Uncordon，验证 PATCH Strategic Merge 请求与状态翻转
        var cordonRes = await OrgConsoleTests.RequestAsync(opBrowser.Http, HttpMethod.Post, "api/integrations/cluster-observability/nodes/k3s-worker-01/cordon", new { });
        Assert.Equal(HttpStatusCode.OK, cordonRes.Status);
        Assert.False(cordonRes.Body.GetProperty("schedulable").GetBoolean());
        Assert.Equal("SchedulingDisabled", cordonRes.Body.GetProperty("status").GetString());

        var nodesAfterCordon = await OrgConsoleTests.RequestAsync(opBrowser.Http, HttpMethod.Get, "api/integrations/cluster-observability/nodes");
        var workerNode = nodesAfterCordon.Body.GetProperty("nodes").EnumerateArray()
            .Single(n => n.GetProperty("name").GetString() == "k3s-worker-01");
        Assert.Equal("SchedulingDisabled", workerNode.GetProperty("status").GetString());
        Assert.Equal(1.45, workerNode.GetProperty("cpu").GetProperty("load1").GetDouble(), 2);

        var uncordonRes = await OrgConsoleTests.RequestAsync(opBrowser.Http, HttpMethod.Post, "api/integrations/cluster-observability/nodes/k3s-worker-01/uncordon", new { });
        Assert.Equal(HttpStatusCode.OK, uncordonRes.Status);
        Assert.True(uncordonRes.Body.GetProperty("schedulable").GetBoolean());

        // 7. 验证指标、ELK 日志、Jaeger 分布式调用链与连通性探测
        var metricsRes = await OrgConsoleTests.RequestAsync(opBrowser.Http, HttpMethod.Get, "api/integrations/cluster-observability/metrics");
        Assert.Equal(HttpStatusCode.OK, metricsRes.Status);
        Assert.Equal("prometheus", metricsRes.Body.GetProperty("source").GetString());
        Assert.NotEmpty(metricsRes.Body.GetProperty("scrapeTargets").EnumerateArray());
        Assert.NotEmpty(metricsRes.Body.GetProperty("dashboards").EnumerateArray());

        var logsRes = await OrgConsoleTests.RequestAsync(opBrowser.Http, HttpMethod.Get, "api/integrations/cluster-observability/logs?level=ERROR&service=kun-platform");
        Assert.Equal(HttpStatusCode.OK, logsRes.Status);
        Assert.Contains(logsRes.Body.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("origin").GetString() == "elk" && item.GetProperty("traceId").GetString() == "4bf92f3577b34da6a3ce929d0e0e4736");

        var tracesRes = await OrgConsoleTests.RequestAsync(opBrowser.Http, HttpMethod.Get, "api/integrations/cluster-observability/traces?service=kun-platform");
        Assert.Equal(HttpStatusCode.OK, tracesRes.Status);
        var trace = tracesRes.Body.GetProperty("traces").EnumerateArray()
            .Single(t => t.GetProperty("traceId").GetString() == "4bf92f3577b34da6a3ce929d0e0e4736");
        Assert.Equal(2, trace.GetProperty("spanCount").GetInt32());

        var probeRes = await OrgConsoleTests.RequestAsync(opBrowser.Http, HttpMethod.Post, "api/integrations/cluster-observability/probe", new { });
        Assert.Equal(HttpStatusCode.OK, probeRes.Status);
        Assert.All(probeRes.Body.GetProperty("results").EnumerateArray().Where(r => r.GetProperty("configured").GetBoolean()),
            r => Assert.True(r.GetProperty("reachable").GetBoolean()));

        // 8. 恢复部署预置配置
        var resetRes = await OrgConsoleTests.RequestAsync(opBrowser.Http, HttpMethod.Put, "api/integrations/cluster-observability/config",
            new { revision = 1L, resetToPreset = true });
        Assert.Equal(HttpStatusCode.OK, resetRes.Status);
        Assert.False(resetRes.Body.GetProperty("hasRuntimeOverride").GetBoolean());
    }

    private sealed class StubSuperadminPlugin(string allowedSubject) : IKunPlugin, ISuperadminBypass
    {
        public IReadOnlyList<ServiceKey> Inject => [];
        public IPluginContext? CapturedContext { get; private set; }

        public ValueTask ApplyAsync(IPluginContext context, JsonElement configuration, CancellationToken cancellationToken = default)
        {
            CapturedContext = context;
            context.Provide(AuthzDefinition.SuperadminBypassKey, this);
            return ValueTask.CompletedTask;
        }

        public ValueTask<PermissionDecision> AuthorizeAsync(SuperadminAccess access, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(access.Subject.Id == allowedSubject
                ? new PermissionDecision(true, "superadmin", [])
                : new PermissionDecision(false, "not_superadmin", []));
    }

    private sealed class TestIntegrationsGatewayFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (http, nextRequest) =>
            {
                if (!http.Request.Path.StartsWithSegments("/api/integrations"))
                {
                    await nextRequest(http);
                    return;
                }
                var auth = await http.AuthenticateAsync(TestGatewayAuthHandler.SchemeName);
                if (auth.Succeeded) http.User = auth.Principal;
                var tenant = Guid.TryParse(http.User.FindFirst("tenant_id")?.Value, out var id) ? id : (Guid?)null;
                using var scope = http.RequestServices.GetRequiredService<ITenantContext>().BeginScope(tenant);
                await nextRequest(http);
            });
            next(app);
        };
    }

    private sealed class FakeObservabilityUpstreamHandler : HttpMessageHandler
    {
        private bool _workerUnschedulable;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;

            if (uri.Host == "k3s-api.observability.test")
            {
                if (request.Headers.Authorization?.Parameter != "k3s-sa-secret-token-xyz")
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                if (request.Method == HttpMethod.Patch && path == "/api/v1/nodes/k3s-worker-01")
                {
                    var body = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    using var patch = JsonDocument.Parse(body);
                    _workerUnschedulable = patch.RootElement.GetProperty("spec").GetProperty("unschedulable").GetBoolean();
                    return Json(new { metadata = new { name = "k3s-worker-01" }, spec = new { unschedulable = _workerUnschedulable } });
                }

                if (path == "/version")
                {
                    return Json(new { gitVersion = "v1.31.4+k3s1" });
                }

                if (path == "/api/v1/nodes")
                {
                    return Json(new
                    {
                        items = new object[]
                        {
                            new
                            {
                                metadata = new
                                {
                                    name = "k3s-master-01",
                                    creationTimestamp = "2026-11-01T00:00:00Z",
                                    labels = new Dictionary<string, string>
                                    {
                                        ["node-role.kubernetes.io/control-plane"] = "true",
                                        ["node-role.kubernetes.io/etcd"] = "true"
                                    }
                                },
                                spec = new { unschedulable = false },
                                status = new
                                {
                                    addresses = new[] { new { type = "InternalIP", address = "10.20.0.11" } },
                                    nodeInfo = new
                                    {
                                        osImage = "Ubuntu 24.04.1 LTS",
                                        architecture = "amd64",
                                        kernelVersion = "6.8.0-48-generic",
                                        kubeletVersion = "v1.31.4+k3s1",
                                        containerRuntimeVersion = "containerd://1.7.23-k3s2"
                                    },
                                    capacity = new { cpu = "8", memory = "16Gi", pods = "110" },
                                    allocatable = new { cpu = "7800m", memory = "15Gi", pods = "110" },
                                    conditions = new[] { new { type = "Ready", status = "True", reason = "KubeletReady", message = "kubelet is posting ready status" } }
                                }
                            },
                            new
                            {
                                metadata = new
                                {
                                    name = "k3s-worker-01",
                                    creationTimestamp = "2026-11-02T00:00:00Z",
                                    labels = new Dictionary<string, string> { ["node-role.kubernetes.io/worker"] = "true" }
                                },
                                spec = new { unschedulable = _workerUnschedulable },
                                status = new
                                {
                                    addresses = new[] { new { type = "InternalIP", address = "10.20.0.12" } },
                                    nodeInfo = new
                                    {
                                        osImage = "Ubuntu 24.04.1 LTS",
                                        architecture = "amd64",
                                        kernelVersion = "6.8.0-48-generic",
                                        kubeletVersion = "v1.31.4+k3s1",
                                        containerRuntimeVersion = "containerd://1.7.23-k3s2"
                                    },
                                    capacity = new { cpu = "16", memory = "32Gi", pods = "110" },
                                    allocatable = new { cpu = "15800m", memory = "30Gi", pods = "110" },
                                    conditions = new[] { new { type = "Ready", status = "True", reason = "KubeletReady", message = "kubelet is posting ready status" } }
                                }
                            }
                        }
                    });
                }

                if (path == "/apis/metrics.k8s.io/v1beta1/nodes")
                {
                    return Json(new
                    {
                        items = new[]
                        {
                            new { metadata = new { name = "k3s-master-01" }, usage = new { cpu = "1200m", memory = "4Gi" } },
                            new { metadata = new { name = "k3s-worker-01" }, usage = new { cpu = "4500m", memory = "12Gi" } }
                        }
                    });
                }

                if (path == "/api/v1/pods")
                {
                    return Json(new
                    {
                        items = new[]
                        {
                            new
                            {
                                metadata = new { name = "kun-platform-0", @namespace = "kun", creationTimestamp = "2026-12-10T00:00:00Z" },
                                spec = new { nodeName = "k3s-worker-01", containers = new[] { new { resources = new { requests = new { cpu = "500m", memory = "512Mi" } } } } },
                                status = new { phase = "Running", containerStatuses = new[] { new { restartCount = 0 } } }
                            }
                        }
                    });
                }

                if (path == "/api/v1/events")
                {
                    return Json(new { items = Array.Empty<object>() });
                }
            }

            if (uri.Host == "prometheus.observability.test")
            {
                if (path == "/-/healthy") return new HttpResponseMessage(HttpStatusCode.OK);
                if (path == "/api/v1/targets")
                {
                    return Json(new
                    {
                        data = new
                        {
                            activeTargets = new[]
                            {
                                new { labels = new { job = "k3s-node-exporter", instance = "10.20.0.12:9100" }, health = "up", lastScrape = "2026-12-11T02:00:00Z", lastScrapeDuration = 0.012, lastError = "" }
                            }
                        }
                    });
                }
                if (path == "/api/v1/query" && uri.Query.Contains("node_load1", StringComparison.Ordinal))
                {
                    return Json(new
                    {
                        data = new
                        {
                            result = new[]
                            {
                                new { metric = new { instance = "10.20.0.12:9100" }, value = new object[] { 1765420000, "1.45" } }
                            }
                        }
                    });
                }
                if (path == "/api/v1/query")
                {
                    return Json(new
                    {
                        data = new
                        {
                            result = new[]
                            {
                                new { metric = new { }, value = new object[] { 1765420000, "34.5" } }
                            }
                        }
                    });
                }
            }

            if (uri.Host == "grafana.example.test" && path == "/api/health")
            {
                return Json(new { database = "ok" });
            }

            if (uri.Host == "elasticsearch.observability.test")
            {
                if (path == "/_cluster/health") return Json(new { status = "green" });
                if (path.EndsWith("/_search", StringComparison.Ordinal))
                {
                    return Json(new
                    {
                        hits = new
                        {
                            hits = new[]
                            {
                                new
                                {
                                    _source = new Dictionary<string, object>
                                    {
                                        ["@timestamp"] = "2026-12-11T02:05:00Z",
                                        ["level"] = "ERROR",
                                        ["service"] = new { name = "kun-platform" },
                                        ["message"] = "Simulated K3s upstream timeout",
                                        ["trace"] = new { id = "4bf92f3577b34da6a3ce929d0e0e4736" },
                                        ["span"] = new { id = "00f067aa0ba902b7" },
                                        ["host"] = new { name = "k3s-worker-01" }
                                    }
                                }
                            }
                        }
                    });
                }
            }

            if (uri.Host == "jaeger.observability.test")
            {
                if (path == "/api/services") return Json(new { data = JaegerServices });
                if (path == "/api/traces")
                {
                    return Json(new
                    {
                        data = new[]
                        {
                            new
                            {
                                traceID = "4bf92f3577b34da6a3ce929d0e0e4736",
                                processes = new { p1 = new { serviceName = "kun-gateway" }, p2 = new { serviceName = "kun-platform" } },
                                spans = new object[]
                                {
                                    new
                                    {
                                        traceID = "4bf92f3577b34da6a3ce929d0e0e4736",
                                        spanID = "1111111111111111",
                                        operationName = "GET /api/integrations/cluster-observability/nodes",
                                        processID = "p1",
                                        startTime = 1765420000000000L,
                                        duration = 42000L,
                                        references = Array.Empty<object>(),
                                        tags = new[] { new { key = "span.kind", value = "server" } }
                                    },
                                    new
                                    {
                                        traceID = "4bf92f3577b34da6a3ce929d0e0e4736",
                                        spanID = "00f067aa0ba902b7",
                                        operationName = "FetchK3sNodes",
                                        processID = "p2",
                                        startTime = 1765420000005000L,
                                        duration = 31000L,
                                        references = new[] { new { refType = "CHILD_OF", spanID = "1111111111111111" } },
                                        tags = new[] { new { key = "tenant.id", value = "platform" } }
                                    }
                                }
                            }
                        }
                    });
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(object payload) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
    }
}
