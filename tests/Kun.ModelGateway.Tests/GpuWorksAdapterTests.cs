using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Kun.Errors;

namespace Kun.ModelGateway.Tests;

public sealed class GpuWorksAdapterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Management = "gwp_fixture-management";
    private const string InferencePrefix = "sk-fixture00";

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
        var result = await adapter.ReadUsageAsync(day, InferencePrefix, Ct);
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
                    new { api_key_prefix = InferencePrefix, served_name = "route", requests = 2, prompt_tokens = 7, completion_tokens = 8, no_usage = 1 },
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

    private static object Deployment(int id, string state, int ready) =>
        new { id, name = $"deployment-{id}", served_name = $"route-{id}", state, replicas = 1, ready_replicas = ready };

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
