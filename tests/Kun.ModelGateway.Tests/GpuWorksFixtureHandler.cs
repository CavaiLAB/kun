using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Kun.ModelGateway.Tests;

internal sealed class GpuWorksFixtureHandler : HttpMessageHandler
{
    internal const string Upstream = "managed-gpuworks";
    internal const string InferenceUrl = "https://inference.example.test/v1";
    internal const string InferenceReference = "secretRef://platform/models/inference-fixture";
    internal const string NodeId = "0906d17d2e0d42fc89481b5a7dfbb450";
    private const string Deployment = "/api/v1/deployments/11";
    private bool _enabled;
    private bool _exists;
    private int _replicas = 1;
    internal int Creates { get; private set; }
    internal string OnlineToken { get; set; } = "gwp_fixture-online-management";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Assert.Equal("management.example.test", request.RequestUri!.Host);
        var path = request.RequestUri.AbsolutePath;
        if (path == "/healthz")
        {
            Assert.Null(request.Headers.Authorization);
            return Json(new { version = "v26.12.0" });
        }
        Assert.Equal(request.RequestUri.Scheme == "http" ? OnlineToken : "gwp_fixture-management", request.Headers.Authorization?.Parameter);
        Assert.False(request.Headers.Contains("X-Tenant-ID"));

        if (request.Method == HttpMethod.Get)
        {
            return path switch
            {
                "/api/v1/nodes" => Json(new { items = new[] { new { uuid = NodeId, name = "fixture-node", state = "online" } } }),
                "/api/v1/gpus" => Json(new { items = new[] { new { uuid = "fixture-gpu", node_uuid = NodeId, utilization = 15 } } }),
                "/api/v1/deployments" => Json(new { items = _exists ? new[] { Status() } : [], total = _exists ? 1 : 0 }),
                Deployment => _exists ? Json(Status()) : new HttpResponseMessage(HttpStatusCode.NotFound),
                Deployment + "/events" => Json(new { items = new[] { new { code = "STARTED" } } }),
                "/api/v1/logs/search" => Json(new { items = new[] { new { line = "启动完成", level = "info" } } }),
                "/api/v1/models" => Json(new { items = new[] { new { id = 27, source = "huggingface", source_id = "fixture/model", name = "测试模型文件" } } }),
                "/api/v1/models/27" => Json(new
                {
                    id = 27,
                    name = "测试模型文件",
                    nodes = new[] { new { node_uuid = NodeId, node_name = "fixture-node", state = "registered", size_bytes = 2147483648L } }
                }),
                Deployment + "/candidates" => Json(new
                {
                    items = new[] { new { uuid = NodeId, name = "fixture-node", status = "unmet", detail = "node does not satisfy the placement labels" } }
                }),
                "/api/v1/monitor/requests/lookup" => Json(new { requests = new[] { new { id = "r-fixture-trace", ttft_ms = 12 } } }),
                "/api/v1/data-retention" => Json(new { value = new { time_zone = "UTC" } }),
                "/api/v1/analytics/usage" => Json(new
                {
                    rows = new[] { new { api_key_prefix = "sk-valid-onl", served_name = "online-reasoner", requests = 2, prompt_tokens = 22, completion_tokens = 10, no_usage = 0 } }
                }),
                "/api/v1/monitor/overview" => Json(new { stale = false }),
                "/api/v1/monitor/distributions" or "/api/v1/monitor/series" => Json(new { items = Array.Empty<object>() }),
                _ => throw new InvalidOperationException(path)
            };
        }

        JsonElement body = request.Content is null ? default : await request.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
        switch (path)
        {
            case "/api/v1/evaluate":
            case "/api/v1/deployments":
                Assert.Equal("managed-route", body.GetProperty("served_name").GetString());
                Assert.Equal(NodeId, body.GetProperty("node_uuid").GetString());
                Assert.Equal("cuda", body.GetProperty("template_spec_name").GetString());
                Assert.Equal("nvidia-dgpu", body.GetProperty("partition_backend").GetString());
                Assert.Equal(0.5m, body.GetProperty("vram_limit_gib").GetDecimal());
                if (path == "/api/v1/evaluate") return Json(new { ok = true });
                _exists = _enabled = true;
                Creates++;
                return Json(Status());
            case "/api/v1/models/27/download":
                Assert.Equal(NodeId, body.GetProperty("node_uuid").GetString());
                break;
            case "/api/v1/models/local/preview":
            case "/api/v1/models/local":
                Assert.Equal(NodeId, body.GetProperty("node_uuid").GetString());
                Assert.Equal("/data/models/test", body.GetProperty("path").GetString());
                return Json(new { id = 28 });
            case Deployment + "/stop": _enabled = false; break;
            case Deployment + "/start": _enabled = true; break;
            case Deployment + "/replicas": _replicas = body.GetProperty("replicas").GetInt32(); break;
            case Deployment when request.Method == HttpMethod.Delete: _exists = _enabled = false; break;
            case "/api/v1/nodes/" + NodeId + "/scheduling":
                Assert.True(body.GetProperty("scheduling").GetString() is "cordoned" or "schedulable");
                break;
            default: throw new InvalidOperationException(path);
        }
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    private object Status() => new
    {
        id = 11,
        name = "托管测试",
        served_name = "managed-route",
        replicas = _replicas,
        ready_replicas = _enabled ? _replicas : 0,
        state = _enabled ? "running" : "stopped",
        instances = _enabled ? new[] { new { uuid = NodeId, node_uuid = NodeId, state = "fixture-instance" } } : []
    };

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
}
