using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kun.Authorization.Rbac;
using Kun.Core.MultiTenancy;
using Kun.EntityFrameworkCore;
using Kun.ModelGateway;
using Kun.Platform.Host;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace Kun.Sample.Crm.Tests;

public sealed class ModelCatalogHostTests(PostgresFixture postgres) : CustomerCommandTests(postgres), IClassFixture<PostgresFixture>
{
    private static readonly string[] VisibleFields = ["capacity", "kind", "label", "name"];

    [Fact]
    public async Task 管理操作按平台角色授权_出口经评审_开放目录按租户投影_重试与过期更新不覆盖()
    {
        await using var business = await Start(identity: true, relyingParty: new Uri("https://localhost/auth/callback"));
        var signing = business.ManagementSigningKey;
        await using var jwks = await JwksServer(signing);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var upstream = builder.Build();
        upstream.MapGet("/v1/models", () => new { data = new[] { new { id = "fixture-chat" } } });
        var calls = 0;
        upstream.MapPost("/v1/chat/completions", async (HttpContext http) =>
        {
            var body = (await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted))!;
            Assert.Equal("fixture-chat", (string?)body["model"]);
            Assert.False(http.Request.Headers.ContainsKey("Authorization"));
            Interlocked.Increment(ref calls);
            if ((bool?)body["stream"] == true)
            {
                http.Response.ContentType = "text/event-stream";
                await http.Response.WriteAsync("data: {\"model\":\"fixture-chat\",\"choices\":[{\"delta\":{\"content\":\"你好\"}}]}\n\ndata: [DONE]\n\n", http.RequestAborted);
            }
            else await http.Response.WriteAsJsonAsync(new { model = "fixture-chat", choices = new[] { new { message = new { content = "你好" } } }, provider_private = "not-public" }, http.RequestAborted);
        });
        await upstream.StartAsync(Ct);
        var address = upstream.Urls.Single() + "/v1";
        var patch = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(patch, $$$"""
            [{"id":"model-gateway","disabled":false,"config":{"approvedUpstreams":[{"id":"fixture","provider":"openai-compatible","baseUrl":"{{{address}}}"}]}}]
            """, Ct);
            await using var platform = await StartPlatformHost(business, new Uri(new Uri(jwks.Urls.Single()), ".well-known/jwks.json"),
                extend: composition => composition.AddPatch(patch));
            using var scope = platform.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ModelCatalogDbContext>();
            await Admin(db.Database.GenerateCreateScript() + $"GRANT USAGE ON SCHEMA {ModelCatalogDbContext.Schema} TO \"{platform.AppRole}\"; GRANT SELECT,INSERT,UPDATE,DELETE ON ALL TABLES IN SCHEMA {ModelCatalogDbContext.Schema} TO \"{platform.AppRole}\";");
            await new PostgresPlatformRoleStore(platform.Services.GetRequiredService<IDataService>(), platform.Services.GetRequiredService<ITenantContext>(), platform.AuthzRole)
                .AssignSuperadminAsync("catalog-root", "operator", Ct);
            using var client = new HttpClient { BaseAddress = platform.Address };
            string Operations(string subject, string? tenant = null) => PlatformS2s(signing, tenant, subject, audience: PlatformHostSettings.OperationsAudience);
            var root = Operations("catalog-root");
            const string Prefix = "/api/model-gateway", Visible = "/api/models/available";
            platform.Services.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get("kun-provider-directory")
                .HttpClientActions.Add(_ => throw new HttpRequestException("公开目录离线"));
            var reference = JsonNode.Parse(await PlatformText(client, Prefix + "/provider-catalog/deepseek", root))!;
            Assert.True((bool)reference["stale"]!);
            Assert.Equal("https://api.deepseek.com", (string?)reference["baseUrl"]);
            Assert.NotEmpty(reference["models"]!.AsArray());
            foreach (var providerId in new[] { "openai", "minimax" })
            {
                var fallback = JsonNode.Parse(await PlatformText(client, Prefix + "/provider-catalog/" + providerId, root))!;
                Assert.Null(fallback["baseUrl"]);
                Assert.NotEmpty(fallback["models"]!.AsArray());
            }
            await AssertHttp(await PlatformGet(client, Prefix + "/models", null), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
            await AssertHttp(await PlatformGet(client, Prefix + "/models", Operations("unprivileged")), HttpStatusCode.Forbidden, "AUTHZ_DENIED");
            var provider = new { id = "fixture", label = "测试服务", provider = "openai-compatible", baseUrl = address, credentialRef = (string?)null, revision = 0 };
            await Send("upstreams", provider, HttpStatusCode.Forbidden, token: Operations("member", A));
            var key = Guid.NewGuid();
            await Send("upstreams", provider, key: key);
            await Send("upstreams", provider, key: key);
            await Send("upstreams", provider with { label = "不同请求" }, HttpStatusCode.Conflict, key: key);
            await Send("upstreams/fixture:sync", new { revision = 1 });
            var sources = JsonNode.Parse(await PlatformText(client, Prefix + "/upstreams", root))!.AsArray();
            Assert.Equal("healthy", (string?)sources.Single()!["health"]);
            Assert.Equal("fixture-chat", (string?)sources.Single()!["discovered"]![0]);
            Assert.Empty(sources.Single()!["candidateModels"]!.AsArray());

            var selection = new { id = "selection", provider.label, provider.provider, provider.baseUrl, provider.credentialRef, revision = 0, candidateModels = new[] { "owner/Chat", "embed-v1", "owner/Chat" } };
            await Send("upstreams", selection);
            await Send("upstreams/selection", provider with { id = "selection", revision = 1 }, method: HttpMethod.Put);
            await Send("upstreams/selection", selection with { revision = 2, candidateModels = [new string('a', 201)] }, HttpStatusCode.BadRequest, method: HttpMethod.Put);
            await Send("upstreams/selection", selection with { revision = 2, candidateModels = Enumerable.Repeat("same", 4097).ToArray() }, HttpStatusCode.BadRequest, method: HttpMethod.Put);
            var persisted = await SelectedCandidates();
            Assert.Collection(persisted, id => Assert.Equal("owner/Chat", (string?)id), id => Assert.Equal("embed-v1", (string?)id));
            Assert.Empty(JsonNode.Parse(await PlatformText(client, Prefix + "/models", root))!.AsArray());
            Assert.Empty(JsonNode.Parse(await PlatformText(client, Visible, PlatformS2s(signing, A, "member")))!.AsArray());
            await Send("upstreams/selection", selection with { revision = 2, candidateModels = ["replacement"] }, method: HttpMethod.Put);
            Assert.Equal("replacement", (string?)Assert.Single(await SelectedCandidates()));
            await Send("upstreams/selection", selection with { revision = 3, candidateModels = [] }, method: HttpMethod.Put);
            Assert.Empty(await SelectedCandidates());

            async Task<JsonArray> SelectedCandidates() =>
                JsonNode.Parse(await PlatformText(client, Prefix + "/upstreams", root))!.AsArray().Single(x => (string?)x!["id"] == "selection")!["candidateModels"]!.AsArray();

            var model = new
            {
                name = "chat",
                label = "测试模型",
                upstreamId = "fixture",
                remoteName = "fixture-chat",
                kind = "chat",
                capacity = 1024,
                capabilities = new { input = new[] { "text" }, contextTokens = 1024, reasoning = false },
                allTenants = false,
                tenants = new[] { A },
                revision = 0
            };
            await Send("models", model);
            var saved = JsonNode.Parse(await PlatformText(client, Prefix + "/models", root))!.AsArray().Single()!;
            Assert.Equal(1024, (int?)saved["capabilities"]!["contextTokens"]);
            var text = new[] { "text" };
            var lowHigh = new[] { "low", "high" };
            var noneOnly = new[] { "none" };
            var pricedModel = new
            {
                name = "priced",
                model.label,
                model.upstreamId,
                model.remoteName,
                model.kind,
                model.capacity,
                capabilities = new
                {
                    input = text,
                    contextTokens = 1024,
                    reasoning = true,
                    efforts = lowHigh,
                    tpm = 0m,
                    credits = new { mode = "unified", unified = new { input = 10.25m, output = 20m, cache = 1.5m } }
                },
                model.allTenants,
                model.tenants,
                model.revision
            };
            var overCredit = new
            {
                name = "over-credit",
                model.label,
                model.upstreamId,
                model.remoteName,
                model.kind,
                model.capacity,
                capabilities = new { contextTokens = 1024, credits = new { mode = "unified", unified = new { input = 5001m } } },
                model.allTenants,
                model.tenants,
                model.revision
            };
            var onlyNone = new
            {
                name = "only-none",
                model.label,
                model.upstreamId,
                model.remoteName,
                model.kind,
                model.capacity,
                capabilities = new { contextTokens = 1024, reasoning = true, efforts = noneOnly },
                model.allTenants,
                model.tenants,
                model.revision
            };
            await Send("models", pricedModel);
            var priced = JsonNode.Parse(await PlatformText(client, Prefix + "/models", root))!.AsArray().Single(x => (string?)x!["name"] == "priced")!;
            Assert.Equal(10.25m, priced["capabilities"]!["credits"]!["unified"]!["input"]!.GetValue<decimal>());
            Assert.True(priced["capabilities"]!["tpm"] is null || priced["capabilities"]!["tpm"]!.GetValueKind() == JsonValueKind.Null);
            await Send("models", overCredit, HttpStatusCode.BadRequest);
            await Send("models", onlyNone, HttpStatusCode.BadRequest);
            var pricedTargets = new[] { new { name = "priced", revision = 1 } };
            var tpmModule = new[] { "tpm" };
            await Send("models:batch", new { models = pricedTargets, modules = tpmModule, capabilities = new { tpm = 2.5m } });
            priced = JsonNode.Parse(await PlatformText(client, Prefix + "/models", root))!.AsArray().Single(x => (string?)x!["name"] == "priced")!;
            Assert.Equal(2.5m, priced["capabilities"]!["tpm"]!.GetValue<decimal>());
            Assert.Equal(10.25m, priced["capabilities"]!["credits"]!["unified"]!["input"]!.GetValue<decimal>());
            var bundleModels = new[] { model with { name = "bundle-chat", upstreamId = "bundle", label = "成组模型" } };
            await Send("upstreams:configure", new { upstream = provider with { id = "bundle", label = "成组供应商" }, models = bundleModels });
            Assert.Equal("bundle-chat", (string?)JsonNode.Parse(await PlatformText(client, Prefix + "/models", root))!.AsArray().Single(x => (string?)x!["upstreamId"] == "bundle")!["name"]);
            await Send("models/chat:enable", new { revision = 1 });
            await Send("models/chat:disable", new { revision = 1 }, HttpStatusCode.Conflict);
            var visible = JsonNode.Parse(await PlatformText(client, Visible, PlatformS2s(signing, A, "member")))!.AsArray();
            var single = Assert.Single(visible)!.AsObject();
            Assert.Equal("chat", (string?)single["name"]);
            Assert.Equal(VisibleFields, single.Select(x => x.Key).Order(StringComparer.Ordinal));
            Assert.Empty(JsonNode.Parse(await PlatformText(client, Visible, PlatformS2s(signing, B, "member")))!.AsArray());
            const string Models = "/api/models/v1/models";
            var listed = JsonNode.Parse(await PlatformText(client, Models, PlatformS2s(signing, A, "member")))!["data"]!.AsArray();
            Assert.Equal("chat", (string?)Assert.Single(listed)!["id"]);
            Assert.Empty(JsonNode.Parse(await PlatformText(client, Models, PlatformS2s(signing, B, "member")))!["data"]!.AsArray());
            using var excluded = await Chat(B, "chat");
            using var unpublished = await Chat(A, "no-such-model");
            Assert.Equal(HttpStatusCode.NotFound, excluded.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, unpublished.StatusCode);
            Assert.Equal(0, calls);
            using var message = await Chat(A, "chat");
            Assert.Equal(HttpStatusCode.OK, message.StatusCode);
            var reply = JsonNode.Parse(await message.Content.ReadAsStringAsync(Ct))!;
            Assert.Equal("chat", (string?)reply["model"]);
            Assert.Equal("你好", (string?)reply["choices"]![0]!["message"]!["content"]);
            Assert.Null(reply["provider_private"]);
            using var stream = await Chat(A, "chat", true);
            Assert.Equal("text/event-stream", stream.Content.Headers.ContentType?.MediaType);
            var events = await stream.Content.ReadAsStringAsync(Ct);
            Assert.Contains("data: [DONE]", events, StringComparison.Ordinal);
            Assert.DoesNotContain("fixture-chat", events, StringComparison.Ordinal);
            Assert.Equal("chat", (string?)JsonNode.Parse(events.Split('\n')[0][6..])!["model"]);
            await Send("models/chat", new { revision = 2 }, HttpStatusCode.Conflict, method: HttpMethod.Delete);
            await Send("models/chat:disable", new { revision = 2 });
            Assert.Empty(JsonNode.Parse(await PlatformText(client, Visible, PlatformS2s(signing, A, "member")))!.AsArray());
            using var revoked = await Chat(A, "chat");
            Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
            Assert.Equal(2, calls);
            await Send("upstreams", provider with { id = "pending" });
            await Send("upstreams/pending:sync", new { revision = 1 }, HttpStatusCode.Conflict);
            await Send("models", model with { name = "draft", upstreamId = "pending" });
            await Send("models/draft:enable", new { revision = 1 }, HttpStatusCode.Conflict);

            await Send("upstreams/fixture", new { revision = 2 }, HttpStatusCode.Conflict, method: HttpMethod.Delete);
            var probe = new { remoteName = "fixture-chat", kind = "chat", revision = 2 };
            var probeKey = Guid.NewGuid();
            await Send("upstreams/fixture:test-model", probe, key: probeKey);
            await Send("upstreams/fixture:test-model", probe, key: probeKey);
            Assert.Equal(3, calls);
            var tested = JsonNode.Parse(await PlatformText(client, Prefix + "/upstreams", root))!.AsArray().Single(x => (string?)x!["id"] == "fixture")!["probe"];
            Assert.Equal("ok", (string?)tested!["outcome"]);
            Assert.Equal("你好", (string?)tested["answer"]);
            await Send("upstreams/pending:test-model", probe with { revision = 1 }, HttpStatusCode.Conflict);
            var deletion = Guid.NewGuid();
            await Send("models/chat", new { revision = 3 }, key: deletion, method: HttpMethod.Delete);
            await Send("models/chat", new { revision = 3 }, key: deletion, method: HttpMethod.Delete);
            await Send("models/priced", new { revision = 2 }, method: HttpMethod.Delete);
            await Send("upstreams/fixture", new { revision = 3 }, method: HttpMethod.Delete);

            async Task<HttpResponseMessage> Chat(string tenant, string name, bool stream = false)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/api/models/v1/chat/completions")
                {
                    Content = JsonContent.Create(new { model = name, messages = new[] { new { role = "user", content = "你好" } }, stream })
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", PlatformS2s(signing, tenant, "member"));
                return await client.SendAsync(request, Ct);
            }

            async Task Send(string path, object value, HttpStatusCode expected = HttpStatusCode.NoContent, Guid? key = null, string? token = null, HttpMethod? method = null)
            {
                using var request = new HttpRequestMessage(method ?? HttpMethod.Post, Prefix + "/" + path) { Content = JsonContent.Create(value) };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? root);
                request.Headers.Add("Idempotency-Key", (key ?? Guid.NewGuid()).ToString("D"));
                using var result = await client.SendAsync(request, Ct);
                Assert.True(result.StatusCode == expected, path + " " + result.StatusCode + " " + await result.Content.ReadAsStringAsync(Ct));
            }
        }
        finally { File.Delete(patch); }
    }
}
