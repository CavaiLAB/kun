using System.Globalization;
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
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace Kun.ModelGateway.Tests;

public sealed class ModelCreditHostTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Tenant = "01900000-0000-7000-8000-000000000001";
    private const string Admin = "/api/model-gateway";
    private const string Chat = "/api/models/v1/chat/completions";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void 峰谷缓存定价与北京时间周期边界()
    {
        var capabilities = new ModelCapabilities(Credits: new CreditPolicy("peak", Peak: new CreditRates(2m, 4m, 1m),
            OffPeak: new CreditRates(1m, 2m, .5m), Windows: [new CreditWindow([1], "08:00", "09:00")]));
        var peak = DateTimeOffset.Parse("2026-12-07T00:00:00Z", CultureInfo.InvariantCulture);
        Assert.Equal(.0055m, ModelCreditCalculation.Credits(capabilities, 1000, 1000, 500, peak));
        Assert.Equal(.00275m, ModelCreditCalculation.Credits(capabilities, 1000, 1000, 500, peak.AddHours(1)));
        Assert.Equal(.00275m, ModelCreditCalculation.Credits(capabilities, 1000, 1000, 500, peak.AddDays(1)));
        var monday = peak.AddHours(-8);
        Assert.Equal((monday, monday.AddDays(7)), ModelCreditCalculation.Period(null, peak));
        Assert.Equal((monday, monday.AddDays(1)), ModelCreditCalculation.Period("day", peak));
        Assert.Equal(monday, ModelCreditCalculation.Period("week", monday.AddTicks(-1)).Reset);
        Assert.Equal(new DateTimeOffset(2026, 12, 31, 16, 0, 0, TimeSpan.Zero), ModelCreditCalculation.Period("month", peak).Reset);
    }

    [Fact]
    public async Task 双副本共用积分与限流_应用和模型组独立_断流标示估算()
    {
        using var rsa = RSA.Create(2048);
        var signing = new RsaSecurityKey(rsa) { KeyId = Guid.NewGuid().ToString("N") };
        await using var jwks = await JwksServer(signing);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var embeddingValues = new[] { .25, .75 };
        var calls = 0;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var upstream = builder.Build();
        upstream.MapPost("/v1/chat/completions", async (HttpContext http) =>
        {
            Interlocked.Increment(ref calls);
            var input = (await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted))!;
            if ((bool?)input["stream"] == true)
            {
                http.Response.ContentType = "text/event-stream";
                await http.Response.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n", http.RequestAborted);
                await http.Response.Body.FlushAsync(http.RequestAborted);
                return;
            }
            if ((string?)input["messages"]![0]!["content"] == "x")
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(http.RequestAborted);
            }
            await http.Response.WriteAsJsonAsync(new
            {
                choices = new[] { new { message = new { content = "y" } } },
                usage = new { prompt_tokens = 9, completion_tokens = 3 }
            }, http.RequestAborted);
        });
        upstream.MapPost("/v1/embeddings", () => new
        {
            data = new[] { new { embedding = embeddingValues, index = 0 } },
            usage = new { prompt_tokens = 4, total_tokens = 4 }
        });
        await upstream.StartAsync(Ct);
        var directory = Directory.CreateTempSubdirectory("kun-credits-host-");
        try
        {
            var upstreamUrl = upstream.Urls.Single() + "/v1";
            var fixture = await ModelGatewayHost.CreateAsync(postgres, directory.FullName,
                new Uri(new Uri(jwks.Urls.Single()), ".well-known/jwks.json"), upstreamUrl, Ct);
            Assert.Equal(0, await fixture.MigrateAsync());
            await using var first = fixture.Build();
            await using var second = fixture.Build();
            await first.StartAsync(Ct);
            await second.StartAsync(Ct);
            Assert.True(await PlatformSuperadminBootstrap.InitializeAsync(first.Services, ModelGatewayHost.AuthzRole,
                _ => Task.FromResult("credits-root"), "operator", Ct));
            using var primary = new HttpClient { BaseAddress = new Uri(first.Urls.Single()) };
            using var replica = new HttpClient { BaseAddress = new Uri(second.Urls.Single()) };
            string Root() => PlatformS2s(signing, null, "credits-root", audience: PlatformHostSettings.OperationsAudience);
            string Member(string actor = "member") => PlatformS2s(signing, Tenant, actor);
            string App() => PlatformS2s(signing, Tenant, "indexer", kind: "service");
            await Write("/upstreams", new UpstreamInput("fixture", "积分测试", "openai-compatible", upstreamUrl, null, 0));
            var rates = new CreditPolicy("unified", new CreditRates(5000m, 5000m));
            foreach (var (name, kind, group) in new[] { ("alpha", "chat", "chat-group"), ("beta", "chat", "other-group"), ("embed", "embedding", "embed") })
            {
                await Write("/models", new ModelInput(name, name, "fixture", name, kind, 1024, false, [Guid.Parse(Tenant)], 0,
                    new ModelCapabilities(Credits: rates, QuotaGroup: group)));
                await Write("/models/" + name + ":enable", new RevisionInput(1));
            }
            await Limit(new ModelLimitInput(null, null, true, null, null, .12m, null));
            var rules = JsonNode.Parse(await PlatformText(primary, Admin + "/limits", Root()))!["items"]!.AsArray();
            var rule = Assert.Single(rules)!;
            Assert.Equal(Tenant, (string?)rule["scope"]);
            Assert.Equal(.12m, (decimal?)rule["defaultMemberCredits"]);
            using var deniedAssignment = await Send(primary, "/api/models/limits", HttpMethod.Put, Member(),
                new ModelLimitInput(null, null, null, null, null, 100, null));
            Assert.Equal(HttpStatusCode.Forbidden, deniedAssignment.StatusCode);

            var firstCall = Send(primary, Chat, HttpMethod.Post, Member(), Prompt("alpha", "x"));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            try
            {
                Assert.Equal(0m, (decimal?)await Used("chat-group"));
                using var concurrent = await Send(replica, Chat, HttpMethod.Post, Member(), Prompt("alpha", "x"));
                await AssertLimit(concurrent, "insufficient_quota");
                Assert.Equal(1, Volatile.Read(ref calls));
            }
            finally { release.TrySetResult(); }
            using var allowed = await firstCall;
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
            Assert.Equal(.06m, (decimal?)await Used("chat-group"));

            await Limit(new ModelLimitInput("member", "chat-group", null, null, .06m, null, null));
            using var noCredits = await Send(replica, Chat, HttpMethod.Post, Member(), Prompt("alpha"));
            await AssertLimit(noCredits, "insufficient_quota");
            using var other = await Send(replica, Chat, HttpMethod.Post, Member(), Prompt("beta"));
            Assert.Equal(HttpStatusCode.OK, other.StatusCode);

            await Limit(new ModelLimitInput(null, null, false, "day", 0, .12m, null));
            using var disabled = await Send(replica, Chat, HttpMethod.Post, Member(), Prompt("alpha"));
            Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
            Assert.Equal(.12m, (decimal?)await Used("chat-group"));
            using var appChat = await Send(primary, Chat, HttpMethod.Post, App(), Prompt("alpha"));
            Assert.Equal(HttpStatusCode.OK, appChat.StatusCode);
            using var embed = await Send(primary, "/api/models/v1/embeddings", HttpMethod.Post, App(), new { model = "embed", input = "example" });
            Assert.Equal(HttpStatusCode.OK, embed.StatusCode);
            Assert.Equal(.02m, (decimal?)await Used("embed", App()));

            using (var interrupted = new HttpRequestMessage(HttpMethod.Post, Chat) { Content = JsonContent.Create(Prompt("beta", stream: true)) })
            {
                interrupted.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Member("stream-user"));
                try
                {
                    using var partial = await replica.SendAsync(interrupted, HttpCompletionOption.ResponseHeadersRead, Ct);
                    _ = await partial.Content.ReadAsStringAsync(Ct);
                }
                catch (HttpRequestException) { }
            }
            await Limit(new ModelLimitInput(null, null, false, "month", 0, .12m, 1));
            using var tpm = await Send(replica, Chat, HttpMethod.Post, Member(), Prompt("alpha"));
            await AssertLimit(tpm, "rate_limit_exceeded");
            var quota = JsonNode.Parse(await PlatformText(replica, "/me/quota", Member()))!;
            Assert.False((bool)quota["enabled"]!);
            Assert.Equal("month", (string?)quota["period"]);
            var summary = JsonNode.Parse(await PlatformText(primary, Admin + "/inference/usage?groupBy=model&day=" +
                DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Root()))!["items"]!.AsArray();
            Assert.Equal(.18m, (decimal?)summary.Single(row => (string?)row!["id"] == "alpha")!["credits"]);

            await using var db = new NpgsqlConnection(postgres.AppConnectionString);
            await db.OpenAsync(Ct);
            await using var usage = new NpgsqlCommand("""
                SELECT actor, model_name, unit, source, input_tokens, output_tokens, credits
                FROM plugin_qian_model_gateway.meter_events WHERE tenant_id = @tenant
                AND (actor = 'service/indexer' OR actor = 'stream-user')
                ORDER BY actor, model_name
                """, db);
            usage.Parameters.AddWithValue("tenant", Guid.Parse(Tenant));
            await using var rows = await usage.ExecuteReaderAsync(Ct);
            Assert.True(await rows.ReadAsync(Ct));
            Assert.Equal(("service/indexer", "alpha", "token", "reported", 9L, 3L, .06m), Read());
            Assert.True(await rows.ReadAsync(Ct));
            Assert.Equal(("service/indexer", "embed", "token", "reported", 4L, 0L, .02m), Read());
            Assert.True(await rows.ReadAsync(Ct));
            Assert.Equal(("stream-user", "beta", "token", "estimated"), (rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3)));
            Assert.True(rows.GetDecimal(6) > 0);
            Assert.False(await rows.ReadAsync(Ct));

            (string, string, string, string, long, long, decimal) Read() => (rows.GetString(0), rows.GetString(1), rows.GetString(2),
                rows.GetString(3), rows.GetInt64(4), rows.GetInt64(5), rows.GetDecimal(6));

            async Task<decimal?> Used(string group, string? bearer = null)
            {
                var data = JsonNode.Parse(await PlatformText(replica, "/api/models/me/quota", bearer ?? Member()))!["items"]!.AsArray();
                return (decimal?)data.Single(row => (string?)row!["group"] == group)!["usedCredits"];
            }

            Task Limit(ModelLimitInput input) => Write("/limits/" + Tenant, input, HttpMethod.Put);
            async Task Write<T>(string path, T body, HttpMethod? method = null)
            {
                using var response = await Send(primary, Admin + path, method ?? HttpMethod.Post, Root(), body);
                Assert.True(response.StatusCode == HttpStatusCode.NoContent, path + " " + await response.Content.ReadAsStringAsync(Ct));
            }
        }
        finally { directory.Delete(true); }
    }

    private static object Prompt(string model, string content = "ask", bool stream = false) =>
        new { model, messages = new[] { new { role = "user", content } }, max_tokens = 8, stream };

    private static async Task<HttpResponseMessage> Send<T>(HttpClient client, string route, HttpMethod method, string token, T body)
    {
        using var request = new HttpRequestMessage(method, route) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
        return await client.SendAsync(request, Ct);
    }

    private static async Task AssertLimit(HttpResponseMessage response, string code)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.True(response.Headers.Contains("X-Quota-Reset"));
        Assert.True(response.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        Assert.Equal(code, (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!["error"]!["code"]);
    }
}
