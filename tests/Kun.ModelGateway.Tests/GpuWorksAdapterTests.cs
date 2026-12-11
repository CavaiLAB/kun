using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Kun.Errors;

namespace Kun.ModelGateway.Tests;

public sealed class GpuWorksAdapterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Management = "gwp_fixture-management";
    private const string InferencePrefix = "sk-fixture00";
    private static readonly string[] DisplayNodeNames = ["worker"];
    private static readonly string[] DisplayModalities = ["text", "image"];
    private static readonly string[] DeploymentWrites =
    [
        "POST /api/v1/deployments/7/stop", "PUT /api/v1/deployments/7/replicas", "POST /api/v1/deployments/7/start",
        "POST /api/v1/deployments/7/stop", "DELETE /api/v1/deployments/7", "DELETE /api/v1/deployments/7"
    ];

    [Fact]
    public async Task 按发布线分页读取部署_停止与零就绪均报告降级()
    {
        var seen = new List<string>();
        var adapter = Adapter(request =>
        {
            var endpoint = request.RequestUri!.PathAndQuery;
            seen.Add(endpoint);
            return endpoint switch
            {
                "/healthz" => Api(new { version = "v26.12.0" }),
                "/api/v1/deployments?page=1&page_size=100" => Api(new
                {
                    total = 102,
                    items = Enumerable.Range(1, 100).Select(i => Deployment(i, "running", 1)).ToArray()
                }),
                "/api/v1/deployments?page=2&page_size=100" => Api(new
                {
                    total = 102,
                    items = new[] { Deployment(101, "starting", 0), Deployment(102, "stopped", 0) }
                }),
                _ => throw new InvalidOperationException()
            };
        });

        var rows = await adapter.ListDeploymentsAsync(Ct);
        Assert.Equal(3, seen.Count);
        Assert.Equal(102, rows.Count);
        Assert.Equal("route-1", rows[0].ServedName);
        Assert.Equal("healthy", rows[0].Health);
        Assert.Equal(("degraded", 0, 0), (rows[^1].Health, rows[^1].DesiredReplicas, rows[^1].ReadyReplicas));
        Assert.Equal("degraded", rows[^2].Health);
    }

    [Fact]
    public async Task 对账按部署汇总且使用服务方统计时区_忽略其他密钥()
    {
        var adapter = Adapter(request => request.RequestUri!.AbsolutePath switch
        {
            "/healthz" => Api(new { version = "v26.12.4" }),
            "/api/v1/data-retention" => Api(new { value = new { time_zone = "Asia/Shanghai" } }),
            "/api/v1/analytics/usage" => Usage(request),
            _ => throw new InvalidOperationException()
        });

        var day = new DateOnly(2026, 10, 1);
        var result = await adapter.ReadUsageAsync(day, new HashSet<string>(StringComparer.Ordinal) { InferencePrefix, "sk-second000" }, Ct);
        Assert.Equal(new DateTimeOffset(2026, 9, 30, 16, 0, 0, TimeSpan.Zero), result.From);
        Assert.Equal(TimeSpan.FromDays(1), result.To - result.From);
        Assert.Equal(new GpuWorksUsageRow("route", 3, 11, 13, 1), Assert.Single(result.Rows));

        static HttpResponseMessage Usage(HttpRequestMessage request)
        {
            Assert.Contains("granularity=day", request.RequestUri!.Query, StringComparison.Ordinal);
            Assert.Contains("source=api", request.RequestUri!.Query, StringComparison.Ordinal);
            Assert.DoesNotContain(InferencePrefix, request.RequestUri!.Query, StringComparison.Ordinal);
            return Api(new
            {
                rows = new[]
                {
                    new { api_key_prefix = InferencePrefix, served_name = "route", requests = 1, prompt_tokens = 4, completion_tokens = 5, no_usage = 0 },
                    new { api_key_prefix = "sk-second000", served_name = "route", requests = 2, prompt_tokens = 7, completion_tokens = 8, no_usage = 1 },
                    new { api_key_prefix = "different-id", served_name = "route", requests = 9, prompt_tokens = 70, completion_tokens = 80, no_usage = 0 }
                }
            });
        }
    }

    [Fact]
    public async Task 非约定发布线不发送管理令牌()
    {
        var calls = 0;
        var adapter = Adapter(request =>
        {
            Assert.Equal("/healthz", request.RequestUri!.AbsolutePath);
            calls++;
            return Api(new { version = "v26.13.0" });
        });
        await Assert.ThrowsAsync<ErrorException>(() => adapter.ListDeploymentsAsync(Ct));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task 调整到零通过停止释放实例_恢复后能发布并安全重复删除()
    {
        var replicas = 1;
        var stopped = false;
        var deleted = false;
        var writes = new List<string>();
        var adapter = Adapter(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
                return deleted ? new HttpResponseMessage(HttpStatusCode.NotFound) : Api(new
                {
                    id = 7,
                    name = "fixture",
                    served_name = "fixture-route",
                    state = stopped ? "stopped" : "running",
                    replicas,
                    ready_replicas = stopped ? 0 : replicas
                });
            writes.Add(request.Method.Method + " " + path);
            switch (path)
            {
                case "/api/v1/deployments/7/stop": stopped = true; break;
                case "/api/v1/deployments/7/start": stopped = false; break;
                case "/api/v1/deployments/7/replicas": replicas = 1; break;
                case "/api/v1/deployments/7":
                    if (deleted) return new HttpResponseMessage(HttpStatusCode.NotFound);
                    deleted = true; break;
                default: throw new InvalidOperationException();
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var row = new Upstream();
        var zero = await adapter.ScaleAsync(7, 0, Ct);
        Assert.Equal(("degraded", 0, 0), (zero.Health, zero.DesiredReplicas, zero.ReadyReplicas));
        Assert.Throws<ErrorException>(() => ModelCatalog.PublishDeployment(row, zero));

        var active = await adapter.ScaleAsync(7, 1, Ct);
        Assert.Equal(("healthy", 1, 1), (active.Health, active.DesiredReplicas, active.ReadyReplicas));
        ModelCatalog.PublishDeployment(row, active);
        Assert.Equal("fixture-route", Assert.Single(row.CandidateModels));
        Assert.Contains("deploymentId", row.DeploymentSourcesJson, StringComparison.Ordinal);

        await adapter.RetireAsync(7, false, Ct);
        await adapter.RetireAsync(7, true, Ct);
        await adapter.RetireAsync(7, true, Ct);
        Assert.Equal(DeploymentWrites, writes);
        Assert.Single(row.CandidateModels);
    }

    private static object Deployment(int id, string state, int ready) =>
        new { id, name = $"deployment-{id}", served_name = $"route-{id}", state, replicas = 1, ready_replicas = ready };

    [Fact]
    public void 展示元数据补全且不改变必填契约校验()
    {
        var full = JsonSerializer.SerializeToElement(new
        {
            id = 7,
            name = "service",
            served_name = "route",
            state = "running",
            replicas = 1,
            ready_replicas = 1,
            model_name = "Example",
            engine = "callable",
            image = "example/engine:v1",
            node_names = DisplayNodeNames,
            gpus_per_replica = 1,
            vram_limit_bytes = 536870912L,
            placement_strategy = "spread",
            created_at = "2026-12-11T00:00:00Z"
        });
        var deployment = GpuWorksAdapter.ParseDeployment(full);
        Assert.Equal("Example", deployment.ModelName);
        Assert.Equal("callable", deployment.Engine);
        Assert.Equal("example/engine:v1", deployment.Image);
        Assert.Equal("worker", Assert.Single(deployment.NodeNames!));
        Assert.Equal(1, deployment.GpusPerReplica);
        Assert.Equal(536870912, deployment.VramLimitBytes);
        Assert.Equal("spread", deployment.PlacementStrategy);
        Assert.Equal("2026-12-11T00:00:00Z", deployment.CreatedAt);

        var missing = GpuWorksAdapter.ParseDeployment(JsonSerializer.SerializeToElement(Deployment(7, "running", 1)));
        Assert.Null(missing.ModelName);
        Assert.Null(missing.NodeNames);
        Assert.Null(missing.VramLimitBytes);
        var malformed = GpuWorksAdapter.ParseDeployment(JsonSerializer.SerializeToElement(new
        {
            id = 7,
            name = "service",
            served_name = "route",
            state = "running",
            replicas = 1,
            ready_replicas = 1,
            engine = 12,
            node_names = false,
            gpus_per_replica = "unknown",
            vram_limit_bytes = -1
        }));
        Assert.Null(malformed.Engine);
        Assert.Null(malformed.NodeNames);
        Assert.Null(malformed.GpusPerReplica);
        Assert.Null(malformed.VramLimitBytes);
        Assert.Throws<JsonException>(() => GpuWorksAdapter.ParseDeployment(JsonSerializer.SerializeToElement(new
        {
            id = -1,
            name = "service",
            served_name = "route",
            state = "running",
            replicas = 1,
            ready_replicas = 1
        })));
    }

    [Fact]
    public async Task 只读资源保留显存运行时和副本字段_裁掉凭据与未知遥测字段()
    {
        var adapter = Adapter(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/nodes" => Api(new { items = new[] { new { uuid = "worker", name = "worker", hostname = "host", gpu_driver = "driver", labels = new { pool = "test" }, token = "sensitive" } } }),
            "/api/v1/gpus" => Api(new
            {
                items = new[] { new
                {
                    uuid = "gpu", name = "Test GPU", memory_total_bytes = 1024, allocated_bytes = 256, available_bytes = 512,
                    load = new { utilization_pct = 15, temperature_c = 42, power_watts = 100, token = "sensitive" },
                    occupants = new[] { new { instance_uuid = "instance", limit_bytes = 128, env = "sensitive" } }
                } }
            }),
            "/api/v1/models" => Api(new
            {
                items = new[] { new
            {
                id = 7, name = "model", source = "modelscope", source_id = "example/model",
                context_length = 8192, input_modalities = DisplayModalities, presence = new { present = 1 }, credentials = "sensitive"
            } }
            }),
            "/api/v1/deployments/7" => Api(new
            {
                id = 7,
                name = "service",
                served_name = "route",
                state = "running",
                replicas = 1,
                ready_replicas = 1,
                instances = new[] { new
                {
                    uuid = "instance", node_uuid = "worker", model_progress = new { node_name = "worker" },
                    container_id = "container", limit_bytes = 512, restart_count = 2, started_at = "2026-12-11", env = "sensitive"
                } }
            }),
            _ => throw new InvalidOperationException()
        });
        var node = Assert.Single((await adapter.NodesAsync(Ct)).GetProperty("items").EnumerateArray());
        Assert.Equal("host", node.GetProperty("hostname").GetString());
        Assert.Equal("driver", node.GetProperty("gpu_driver").GetString());
        Assert.Equal(JsonValueKind.Null, node.GetProperty("framework").ValueKind);
        Assert.False(node.TryGetProperty("token", out _));

        var card = Assert.Single((await adapter.AcceleratorsAsync(Ct)).GetProperty("items").EnumerateArray());
        Assert.Equal(1024, card.GetProperty("memoryTotalBytes").GetInt64());
        Assert.Equal(42, card.GetProperty("load").GetProperty("temperature_c").GetInt32());
        Assert.DoesNotContain("sensitive", card.GetRawText(), StringComparison.Ordinal);
        var allocation = JsonSerializer.SerializeToElement(await adapter.CardAllocationAsync("gpu", Ct));
        Assert.Equal(128, allocation.GetProperty("Occupants")[0].GetProperty("limit_bytes").GetInt32());
        Assert.Equal(1024, allocation.GetProperty("Accelerator").GetProperty("memory_total_bytes").GetInt32());
        Assert.DoesNotContain("sensitive", allocation.GetRawText(), StringComparison.Ordinal);

        var files = JsonSerializer.SerializeToElement(await adapter.ModelFilesAsync(null, Ct));
        Assert.Equal(8192, files.GetProperty("Items")[0].GetProperty("Model").GetProperty("context_length").GetInt32());
        Assert.DoesNotContain("sensitive", files.GetRawText(), StringComparison.Ordinal);
        var instances = JsonSerializer.SerializeToElement(await adapter.InstancesAsync(7, Ct));
        var instance = instances.GetProperty("Items")[0];
        Assert.Equal("worker", instance.GetProperty("node_name").GetString());
        Assert.Equal(512, instance.GetProperty("vram_limit_bytes").GetInt32());
        Assert.Equal(2, instance.GetProperty("restart_count").GetInt32());
        Assert.DoesNotContain("sensitive", instances.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task 预检返回显存构成与容量_不返回上游私有配置()
    {
        var adapter = Adapter(_ => Api(new
        {
            ok = true,
            model_weight_bytes = 128,
            breakdown = new { weight_bytes = 128, kv_pool_bytes = 64, reserve_bytes = 32, per_gpu_bytes = 224, capacity_bytes = 512 },
            credentials = "sensitive"
        }));
        var input = new GpuWorksDeployInput("test", "route", 1, 1, "user", "cuda", "callable",
            "0906d17d2e0d42fc89481b5a7dfbb450", [0], 1, 512);
        var report = JsonSerializer.SerializeToElement(await adapter.EvaluateAsync(input, Ct));
        Assert.Equal(64, report.GetProperty("breakdown").GetProperty("kv_pool_bytes").GetInt32());
        Assert.Equal(512, report.GetProperty("breakdown").GetProperty("capacity_bytes").GetInt32());
        Assert.DoesNotContain("sensitive", report.GetRawText(), StringComparison.Ordinal);
    }

    private static HttpResponseMessage Api(object content) => new(HttpStatusCode.OK) { Content = JsonContent.Create(content) };

    private static GpuWorksAdapter Adapter(Func<HttpRequestMessage, HttpResponseMessage> route) =>
        new(new TestClients(route), new ModelUpstreamBinding("gpuworks", "https://management.example.test", "secretRef://platform/models/gpuworks-management"),
            (request, _, _) =>
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Management);
                return Task.CompletedTask;
            });

    private sealed class TestClients(Func<HttpRequestMessage, HttpResponseMessage> route) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal("kun-gpuworks-management", name);
            return new HttpClient(new TestHandler(route));
        }
    }

    private sealed class TestHandler(Func<HttpRequestMessage, HttpResponseMessage> route) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("management.example.test", request.RequestUri!.Host);
            Assert.Equal(request.RequestUri.AbsolutePath == "/healthz" ? null : Management, request.Headers.Authorization?.Parameter);
            Assert.False(request.Headers.Contains("X-Tenant-ID"));
            return Task.FromResult(route(request));
        }
    }
}
