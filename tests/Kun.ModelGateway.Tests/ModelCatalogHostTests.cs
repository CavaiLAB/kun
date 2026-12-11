using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kun.Authorization.Rbac;
using Kun.Authorization.Rbac.Abstractions;
using Kun.Platform.Host;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace Kun.ModelGateway.Tests;

public sealed class ModelCatalogHostTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string A = "01900000-0000-7000-8000-000000000001";
    private const string B = "01900000-0000-7000-8000-000000000002";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string[] VisibleFields = ["capacity", "kind", "label", "name"];

    [Fact]
    public async Task 管理操作按平台角色授权_出口经评审_开放目录按租户投影_重试与过期更新不覆盖()
    {
        using var rsa = RSA.Create(2048);
        var signing = new RsaSecurityKey(rsa) { KeyId = Guid.NewGuid().ToString("N") };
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
        var directory = Directory.CreateTempSubdirectory("kun-model-host-");
        try
        {
            var fixture = await ModelGatewayHost.CreateAsync(postgres, directory.FullName, new Uri(new Uri(jwks.Urls.Single()), ".well-known/jwks.json"), address, Ct, gpuWorks: true);
            Assert.Equal(0, await fixture.MigrateAsync());
            await using var platform = fixture.Build();
            await platform.StartAsync(Ct);
            Assert.True(await PlatformSuperadminBootstrap.InitializeAsync(platform.Services, ModelGatewayHost.AuthzRole, _ => Task.FromResult("catalog-root"), "operator", Ct));
            using var client = new HttpClient { BaseAddress = new Uri(platform.Urls.Single()) };
            string Operations(string subject, string? tenant = null) => PlatformS2s(signing, tenant, subject, audience: PlatformHostSettings.OperationsAudience);
            var root = Operations("catalog-root");
            const string Prefix = "/api/model-gateway", Visible = "/api/models/available";
            platform.Services.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get("kun-provider-directory")
                .HttpClientActions.Add(_ => throw new HttpRequestException("公开目录离线"));
            var managed = new GpuWorksFixtureHandler();
            platform.Services.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get("kun-gpuworks-management")
                .HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = managed);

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
            var unapprovedSecret = new
            {
                id = "pending",
                label = "未获批挂载凭据连接",
                provider = "openai-compatible",
                baseUrl = "https://unapproved.example/v1",
                credentialRef = "secretRef://platform/models/unapproved",
                revision = 0
            };
            await Send("upstreams", unapprovedSecret);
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

            // 在线多密钥接入：不在部署 approvedUpstreams 列表中的新供应商填好 API Key 保存即生效，勾选模型同事务自动上线，多 Key 遇失效自动切换。
            var authedBuilder = WebApplication.CreateSlimBuilder();
            authedBuilder.WebHost.UseUrls("http://127.0.0.1:0");
            await using var authedUpstream = authedBuilder.Build();
            authedUpstream.MapGet("/v1/models", (HttpContext http) =>
                http.Request.Headers.Authorization.ToString() == "Bearer sk-valid-online-2222"
                    ? Results.Ok(new { data = new[] { new { id = "online-reasoner" } } })
                    : Results.Unauthorized());
            authedUpstream.MapPost("/v1/chat/completions", async (HttpContext http) =>
            {
                if (http.Request.Headers.Authorization.ToString() != "Bearer sk-valid-online-2222")
                {
                    http.Response.StatusCode = 401;
                    return;
                }

                var body = (await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted))!.AsObject();
                Assert.Equal("online-reasoner", (string?)body["model"]);
                Assert.False(http.Request.Headers.ContainsKey("X-Tenant-ID"));
                if ((bool?)body["stream"] == true)
                {
                    Assert.True((bool?)body["stream_options"]?["include_usage"]);
                    http.Response.Headers["X-Request-ID"] = "r-fixture-stream";
                    http.Response.ContentType = "text/event-stream";
                    await http.Response.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"43\"}}]}\n\ndata: {\"choices\":[],\"usage\":{\"prompt_tokens\":11,\"completion_tokens\":5}}\n\ndata: [DONE]\n\n", http.RequestAborted);
                }
                else
                {
                    http.Response.Headers["X-Request-ID"] = "r-fixture-sync";
                    await http.Response.WriteAsJsonAsync(new
                    {
                        model = "online-reasoner",
                        choices = new[] { new { message = new { content = (string?)null, reasoning_content = "43" } } },
                        usage = new { prompt_tokens = 11, completion_tokens = 5 }
                    }, http.RequestAborted);
                }
            });
            await authedUpstream.StartAsync(Ct);
            var authedAddress = authedUpstream.Urls.Single() + "/v1";
            var onlineBundle = new
            {
                upstream = new
                {
                    id = "online-provider",
                    label = "在线接入供应商",
                    provider = "openai-compatible",
                    baseUrl = authedAddress,
                    credentialRef = (string?)null,
                    connectionMode = "internal",
                    apiKeys = new[]
                    {
                        new { name = "失效密钥", apiKey = "sk-expired-online-1111" },
                        new { name = "有效密钥", apiKey = "sk-valid-online-2222" }
                    },
                    candidateModels = new[] { "online-reasoner" },
                    revision = 0
                },
                models = new[]
                {
                    new
                    {
                        name = "online-reasoner",
                        label = "在线推理模型",
                        upstreamId = "online-provider",
                        remoteName = "online-reasoner",
                        kind = "chat",
                        capacity = 131072,
                        capabilities = new
                        {
                            input = new[] { "text", "image" },
                            output = new[] { "text" },
                            contextTokens = 131072,
                            credits = new { mode = "unified", unified = new { input = 2m, output = 8m, cache = 0.035m } }
                        },
                        allTenants = true,
                        tenants = Array.Empty<string>(),
                        enabled = true,
                        revision = 0
                    }
                }
            };
            await Send("upstreams:configure", onlineBundle);
            var onlineView = JsonNode.Parse(await PlatformText(client, Prefix + "/upstreams", root))!.AsArray()
                .Single(x => (string?)x!["id"] == "online-provider")!;
            Assert.True((bool)onlineView["reviewed"]!);
            Assert.True((bool)onlineView["hasApiKey"]!);
            Assert.Equal("internal", (string?)onlineView["connectionMode"]);
            Assert.DoesNotContain("sk-valid-online-2222", onlineView.ToJsonString(), StringComparison.Ordinal);
            Assert.Equal(2, onlineView["apiKeys"]!.AsArray().Count);
            await Send("upstreams/online-provider:sync", new { revision = 1 });
            await Send("upstreams/online-provider:test-model", new { remoteName = "online-reasoner", kind = "chat", revision = 2 });
            var onlineAfterProbe = JsonNode.Parse(await PlatformText(client, Prefix + "/upstreams", root))!.AsArray()
                .Single(x => (string?)x!["id"] == "online-provider")!;
            Assert.Equal("healthy", (string?)onlineAfterProbe["health"]);
            Assert.Equal("ok", (string?)onlineAfterProbe["probe"]!["outcome"]);
            Assert.Equal("43", (string?)onlineAfterProbe["probe"]!["answer"]);
            using var onlineChat = await Chat(B, "online-reasoner");
            Assert.Equal(HttpStatusCode.OK, onlineChat.StatusCode);

            var gpuWorksBundle = new
            {
                upstream = new UpstreamInput("gpuworks-fixture", "在线 GPUWorks", "gpuworks", authedAddress, null, 0,
                    CandidateModels: ["online-reasoner"], ConnectionMode: "internal",
                    ApiKeys: [new(Name: "推理凭据", ApiKey: "sk-valid-online-2222")],
                    ManagementBaseUrl: "http://management.example.test:18800", ManagementToken: managed.OnlineToken),
                models = new[] { onlineBundle.models[0] with { name = "gpuworks-chat", upstreamId = "gpuworks-fixture" } }
            };
            await Send("upstreams:configure", gpuWorksBundle);
            using var gpuWorksChat = await Chat(B, "gpuworks-chat");
            Assert.Equal(HttpStatusCode.OK, gpuWorksChat.StatusCode);
            using var gpuWorksStream = await Chat(B, "gpuworks-chat", true);
            var gpuWorksEvents = await gpuWorksStream.Content.ReadAsStringAsync(Ct);
            Assert.Contains("data: [DONE]", gpuWorksEvents, StringComparison.Ordinal);
            Assert.DoesNotContain("prompt_tokens", gpuWorksEvents, StringComparison.Ordinal);
            const string onlineGpuPath = "upstreams/gpuworks-fixture";
            Assert.Contains("fixture-node", await PlatformText(client, Prefix + "/" + onlineGpuPath + "/nodes", root), StringComparison.Ordinal);
            var nowDay = DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var compared = JsonNode.Parse(await PlatformText(client, Prefix + "/" + onlineGpuPath + "/usage?day=" + nowDay, root))!;
            var comparedRow = Assert.Single(compared["rows"]!.AsArray())!;
            Assert.Equal(22, (int?)comparedRow["kun"]!["inputTokens"]);
            Assert.Equal(22, (int?)comparedRow["gpuWorks"]!["inputTokens"]);
            var onlineGpuUpstreams = await PlatformText(client, Prefix + "/upstreams", root);
            Assert.DoesNotContain(managed.OnlineToken, onlineGpuUpstreams, StringComparison.Ordinal);
            var onlineGpu = JsonNode.Parse(onlineGpuUpstreams)!.AsArray().Single(row => (string?)row!["id"] == "gpuworks-fixture")!;
            Assert.Equal("http://management.example.test:18800", (string?)onlineGpu["managementBaseUrl"]);
            Assert.Contains("••••", (string?)onlineGpu["managementTokenMask"], StringComparison.Ordinal);
            var keepManagement = gpuWorksBundle.upstream with { Revision = 1, ManagementToken = null, ApiKeys = null };
            await Send(onlineGpuPath, keepManagement with { ManagementBaseUrl = "http://another.example.test:18800" }, HttpStatusCode.BadRequest, method: HttpMethod.Put);
            await Send(onlineGpuPath, keepManagement with { ConnectionMode = "public" }, HttpStatusCode.BadRequest, method: HttpMethod.Put);
            await Send(onlineGpuPath, keepManagement, method: HttpMethod.Put);
            Assert.Contains("fixture-node", await PlatformText(client, Prefix + "/" + onlineGpuPath + "/nodes", root), StringComparison.Ordinal);
            const string rotated = "gwp_fixture-online-rotated";
            await Send(onlineGpuPath, keepManagement with { Revision = 2, ManagementToken = rotated }, method: HttpMethod.Put);
            managed.OnlineToken = rotated;
            Assert.Contains("fixture-node", await PlatformText(client, Prefix + "/" + onlineGpuPath + "/nodes", root), StringComparison.Ordinal);
            await using (var usageDb = new NpgsqlConnection(postgres.AppConnectionString))
            {
                await usageDb.OpenAsync(Ct);
                await using var stored = new NpgsqlCommand("SELECT management::text FROM plugin_qian_model_gateway.upstreams WHERE id='gpuworks-fixture'", usageDb);
                var storedManagement = Assert.IsType<string>(await stored.ExecuteScalarAsync(Ct));
                Assert.DoesNotContain(rotated, storedManagement, StringComparison.Ordinal);
                await using var receipts = new NpgsqlCommand("""
                    SELECT request_id, prompt_and_completion
                    FROM (
                       SELECT request_id, input_tokens + output_tokens AS prompt_and_completion
                       FROM plugin_qian_model_gateway.gpuworks_usage
                       WHERE upstream_id = 'gpuworks-fixture' AND actor = 'member' AND served_name = 'online-reasoner'
                    ) entries ORDER BY request_id
                    """, usageDb);
                await using var observed = await receipts.ExecuteReaderAsync(Ct);
                Assert.True(await observed.ReadAsync(Ct));
                Assert.Equal(("r-fixture-stream", 16L), (observed.GetString(0), observed.GetInt64(1)));
                Assert.True(await observed.ReadAsync(Ct));
                Assert.Equal(("r-fixture-sync", 16L), (observed.GetString(0), observed.GetInt64(1)));
                Assert.False(await observed.ReadAsync(Ct));
            }

            var deletion = Guid.NewGuid();
            await Send("models/chat", new { revision = 3 }, key: deletion, method: HttpMethod.Delete);
            await Send("models/chat", new { revision = 3 }, key: deletion, method: HttpMethod.Delete);
            await Send("models/priced", new { revision = 2 }, method: HttpMethod.Delete);
            await Send("upstreams/fixture", new { revision = 3 }, method: HttpMethod.Delete);

            var managedId = GpuWorksFixtureHandler.Upstream;
            await Send("upstreams", provider with
            {
                id = managedId,
                provider = "gpuworks",
                baseUrl = GpuWorksFixtureHandler.InferenceUrl,
                credentialRef = GpuWorksFixtureHandler.InferenceReference
            });
            var access = JsonNode.Parse(await PlatformText(client, Prefix + "/inference/access", root))!;
            Assert.Contains(access["permissions"]!.AsArray(), permission => (string?)permission == "qian.model-gateway:compute:read");
            var path = "upstreams/" + managedId;
            using var blocked = await PlatformGet(client, Prefix + "/" + path + "/nodes", Operations("unprivileged"));
            Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
            Assert.Contains("#/permissions/qian.model-gateway:compute:read", await blocked.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            const string roleCode = "platform.inference-observer";
            const string observerId = "inference-observer";
            var grant = new PlatformRoleGrant(roleCode, ["qian.model-gateway:compute:read"], [observerId]);
            var observer = Operations(observerId);
            await Send("platform-roles/" + roleCode, grant, method: HttpMethod.Put);
            var visibleToObserver = JsonNode.Parse(await PlatformText(client, Prefix + "/inference/access", observer))!;
            Assert.Equal("qian.model-gateway:compute:read", (string?)Assert.Single(visibleToObserver["permissions"]!.AsArray()));
            Assert.Contains("fixture-node", await PlatformText(client, Prefix + "/" + path + "/nodes", observer), StringComparison.Ordinal);
            using var observerDenied = await PlatformGet(client, Prefix + "/" + path + "/deployments", observer);
            Assert.Equal(HttpStatusCode.Forbidden, observerDenied.StatusCode);
            await Send("platform-roles/" + roleCode, grant, HttpStatusCode.Forbidden, token: observer, method: HttpMethod.Put);
            await Send("platform-roles/" + roleCode, grant, HttpStatusCode.Forbidden, token: Operations(observerId, A), method: HttpMethod.Put);
            using var tenantAccess = await PlatformGet(client, Prefix + "/inference/access", Operations(observerId, A));
            Assert.Equal(HttpStatusCode.Forbidden, tenantAccess.StatusCode);
            await Send("platform-roles/" + roleCode, grant with { Members = [] }, method: HttpMethod.Put);
            using var revokedRole = await PlatformGet(client, Prefix + "/" + path + "/nodes", observer);
            Assert.Equal(HttpStatusCode.Forbidden, revokedRole.StatusCode);
            Assert.Contains("fixture-node", await PlatformText(client, Prefix + "/" + path + "/nodes", root), StringComparison.Ordinal);
            Assert.Contains("fixture-gpu", await PlatformText(client, Prefix + "/" + path + "/accelerators", root), StringComparison.Ordinal);
            Assert.Contains("fixture-node", await PlatformText(client, Prefix + "/" + path + "/overview", root), StringComparison.Ordinal);
            await PlatformText(client, Prefix + "/" + path + "/metrics?range=15m", root);
            var input = new GpuWorksDeployInput("托管测试", "managed-route", 6, 7, "upstream", "cuda", "vllm",
                GpuWorksFixtureHandler.NodeId, [0], 1, VramLimitMiB: 512);
            await Send(path + "/deployments:evaluate", input, HttpStatusCode.OK);
            var deploymentKey = Guid.NewGuid();
            await Send(path + "/deployments", input, HttpStatusCode.OK, key: deploymentKey);
            await Send(path + "/deployments", input, HttpStatusCode.OK, key: deploymentKey);
            Assert.Equal(1, managed.Creates);
            var managedPath = path + "/deployments/11";
            Assert.Contains("fixture-instance", await PlatformText(client, Prefix + "/" + managedPath + "/instances", root), StringComparison.Ordinal);
            Assert.Contains("启动完成", await PlatformText(client, Prefix + "/" + managedPath + "/logs", root), StringComparison.Ordinal);
            var scheduling = JsonNode.Parse(await PlatformText(client, Prefix + "/" + managedPath + "/scheduling", root))!;
            var candidateNode = Assert.Single(scheduling["candidates"]!.AsArray())!;
            Assert.Equal("fixture-node", (string?)candidateNode["name"]);
            Assert.Equal("node does not satisfy the placement labels", (string?)candidateNode["detail"]);
            Assert.Contains("测试模型文件", await PlatformText(client, Prefix + "/" + path + "/model-files", root), StringComparison.Ordinal);
            var file = JsonNode.Parse(await PlatformText(client, Prefix + "/" + path + "/model-files?modelId=27", root))!;
            var copy = Assert.Single(file["nodes"]!.AsArray())!;
            Assert.Equal(("fixture-node", "registered"), ((string?)copy["node_name"], (string?)copy["state"]));
            await Send(path + "/model-files:download", new DownloadModelInput("huggingface", "fixture/model", "测试下载", GpuWorksFixtureHandler.NodeId), HttpStatusCode.OK);
            await Send(path + "/model-files:register", new RegisterModelPathInput("测试登记", "fixture/local", GpuWorksFixtureHandler.NodeId, "/data/models/test"), HttpStatusCode.OK);
            var receiptId = Guid.NewGuid();
            await using (var usageDb = new NpgsqlConnection(postgres.AppConnectionString))
            {
                await usageDb.OpenAsync(Ct);
                await using var insert = new NpgsqlCommand("""
                    INSERT INTO plugin_qian_model_gateway.gpuworks_usage
                        (id, at, upstream_id, served_name, request_id, tenant_id, actor, input_tokens, output_tokens)
                    VALUES (@id, now(), 'managed-gpuworks', 'managed-route', 'r-fixture-trace', @tenant, 'member', 11, 5)
                    """, usageDb);
                insert.Parameters.AddWithValue("id", receiptId);
                insert.Parameters.AddWithValue("tenant", Guid.Parse(A));
                await insert.ExecuteNonQueryAsync(Ct);
            }
            var receiptPath = Prefix + "/inference/usage/requests";
            var day = DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var receiptList = await PlatformText(client, receiptPath + "?day=" + day, root);
            Assert.Contains(receiptId.ToString("D"), receiptList, StringComparison.Ordinal);
            Assert.Contains("r-fixture-sync", receiptList, StringComparison.Ordinal);
            Assert.Contains("r-fixture-stream", receiptList, StringComparison.Ordinal);
            Assert.Contains("ttft_ms", await PlatformText(client, receiptPath + "/" + receiptId.ToString("D") + "/trace", root), StringComparison.Ordinal);
            await Send(managedPath + ":publish", new { });
            var candidate = await ManagedSource();
            Assert.Equal(("managed-route", "healthy"), ((string?)candidate["servedName"], (string?)candidate["health"]));
            await Send(managedPath + ":scale", new { replicas = 0 });
            Assert.Equal("degraded", (string?)(await ManagedSource())["health"]);
            await Send(managedPath + ":scale", new { replicas = 1 });
            Assert.Equal("healthy", (string?)(await ManagedSource())["health"]);
            await Send(managedPath + ":retire", new { operation = "stop" });
            await Send(managedPath + ":retire", new { operation = "delete" });
            Assert.Equal("degraded", (string?)(await ManagedSource())["health"]);
            await Send(path + "/nodes/" + GpuWorksFixtureHandler.NodeId + ":cordon", new { });
            await Send(path + "/nodes/" + GpuWorksFixtureHandler.NodeId + ":uncordon", new { });
            await using (var auditDb = new NpgsqlConnection(postgres.AppConnectionString))
            {
                await auditDb.OpenAsync(Ct);
                await using var query = new NpgsqlCommand("""
                    SELECT count(*) FROM plugin_qian_model_gateway.changes
                    WHERE (resource='11' OR resource='0906d17d2e0d42fc89481b5a7dfbb450')
                      AND (action LIKE 'deployment.%' OR action LIKE 'node.%')
                    """, auditDb);
                Assert.Equal(8L, await query.ExecuteScalarAsync(Ct));
            }

            async Task<JsonNode> ManagedSource()
            {
                var upstreams = JsonNode.Parse(await PlatformText(client, Prefix + "/upstreams", root))!.AsArray();
                var row = upstreams.Single(value => (string?)value!["id"] == managedId)!;
                Assert.Equal("managed-route", (string?)Assert.Single(row["candidateModels"]!.AsArray()));
                return Assert.Single(row["deploymentSources"]!.AsArray())!;
            }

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
        finally { directory.Delete(recursive: true); }
    }
}
