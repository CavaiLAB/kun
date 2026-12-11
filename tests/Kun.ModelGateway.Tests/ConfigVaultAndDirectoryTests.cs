using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kun.Authorization.Rbac;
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

public sealed class ConfigVaultAndDirectoryTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string TenantA = "01900000-0000-7000-8000-000000000011";
    private static readonly string[] InputModalities = ["text", "image"];
    private static readonly string[] OutputModalities = ["text"];
    private static readonly string[] VaultTags = ["llm", "core"];
    private static readonly string[] CandidateLiveModels = ["deepseek-v5-live"];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task 公开目录实时刷新并落库持久化_保存前上游预览探测_配置保险库版本回滚与多密钥故障切换闭环()
    {
        using var rsa = RSA.Create(2048);
        var signing = new RsaSecurityKey(rsa) { KeyId = Guid.NewGuid().ToString("N") };
        await using var jwks = await JwksServer(signing);

        var activeValidTokens = new HashSet<string>(StringComparer.Ordinal) { "sk-vault-backup-2222", "sk-inline-preview-9999" };
        var seenAuthTokens = new List<string>();

        var upstreamBuilder = WebApplication.CreateSlimBuilder();
        upstreamBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var upstream = upstreamBuilder.Build();
        upstream.MapGet("/v1/models", (HttpContext http) =>
        {
            var auth = http.Request.Headers.Authorization.ToString();
            var bearer = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : "";
            lock (seenAuthTokens) seenAuthTokens.Add(bearer);
            if (!activeValidTokens.Contains(bearer))
                return Results.Unauthorized();
            return Results.Ok(new
            {
                data = new[]
                {
                    new { id = "deepseek-v5-live" },
                    new { id = "deepseek-v4-pro" }
                }
            });
        });
        upstream.MapPost("/v1/chat/completions", (HttpContext http) =>
        {
            var auth = http.Request.Headers.Authorization.ToString();
            var bearer = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : "";
            lock (seenAuthTokens) seenAuthTokens.Add(bearer);
            if (!activeValidTokens.Contains(bearer))
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            return Results.Ok(new
            {
                model = "deepseek-v5-live",
                choices = new[] { new { message = new { content = "43" } } },
                usage = new { prompt_tokens = 12, completion_tokens = 4, total_tokens = 16 }
            });
        });
        await upstream.StartAsync(Ct);

        var address = upstream.Urls.Single() + "/v1";
        var tempDir = Directory.CreateTempSubdirectory("kun-vault-directory-");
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
                platform.Services, ModelGatewayHost.AuthzRole, _ => Task.FromResult("vault-root"), "operator", Ct));

            // 模拟实时 Models.dev 返回全新供应商与最新模型
            var liveCatalogJson = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["openai"] = new
                {
                    name = "OpenAI",
                    npm = "@ai-sdk/openai",
                    models = new Dictionary<string, object>
                    {
                        ["gpt-6-live-check"] = new { name = "GPT-6 Live", limit = new { context = 1048576, output = 131072 }, reasoning = true, tool_call = true }
                    }
                },
                ["deepseek"] = new
                {
                    name = "DeepSeek",
                    npm = "@ai-sdk/openai-compatible",
                    api = "https://api.deepseek.com",
                    doc = "https://api-docs.deepseek.com/",
                    models = new Dictionary<string, object>
                    {
                        ["deepseek-v5-live"] = new
                        {
                            name = "DeepSeek V5 Live",
                            modalities = new { input = InputModalities, output = OutputModalities },
                            limit = new { context = 1048576, output = 393216 },
                            reasoning = true,
                            tool_call = true,
                            structured_output = true,
                            cost = new { input = 0.15, output = 0.6, cache_read = 0.003 }
                        }
                    }
                },
                ["new-cloud-ai"] = new
                {
                    name = "NewCloud AI",
                    npm = "@ai-sdk/openai-compatible",
                    api = "https://api.newcloud.example/v1",
                    doc = "https://docs.newcloud.example/",
                    models = new Dictionary<string, object>
                    {
                        ["newcloud-pro-1"] = new { name = "NewCloud Pro 1", limit = new { context = 262144, output = 65536 }, tool_call = true }
                    }
                }
            });

            platform.Services.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get("kun-provider-directory")
                .HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = new StubCatalogHandler(liveCatalogJson));

            using var client = new HttpClient { BaseAddress = new Uri(platform.Urls.Single()) };
            string S2s(string subject, string? tenant = null, string? audience = null) =>
                audience is null ? PlatformS2s(signing, tenant, subject) : PlatformS2s(signing, tenant, subject, audience: audience);
            var adminToken = S2s("vault-root", audience: PlatformHostSettings.OperationsAudience);

            async Task<HttpResponseMessage> SendOpRaw(HttpMethod method, string path, object? body = null, string? token = null)
            {
                using var req = new HttpRequestMessage(method, "/api/model-gateway/" + path);
                if (body is not null) req.Content = JsonContent.Create(body);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? adminToken);
                req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
                return await client.SendAsync(req, Ct);
            }

            async Task SendOp(HttpMethod method, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.NoContent)
            {
                using var resp = await SendOpRaw(method, path, body);
                Assert.Equal(expected, resp.StatusCode);
            }

            async Task<JsonNode> GetJson(string path, string? token = null)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, path);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? adminToken);
                using var resp = await client.SendAsync(req, Ct);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                return JsonNode.Parse(await resp.Content.ReadAsStringAsync(Ct))!;
            }

            // 1. 首次查询公开目录即实时等待拉取最新数据并落库，不再返回旧快照
            var catalogList = await GetJson("/api/model-gateway/provider-catalog");
            Assert.False((bool)catalogList["stale"]!);
            Assert.Contains(catalogList["providers"]!.AsArray(), p => (string?)p!["id"] == "new-cloud-ai" && (string?)p!["baseUrl"] == "https://api.newcloud.example/v1");

            var deepseekDir = await GetJson("/api/model-gateway/provider-catalog/deepseek");
            Assert.False((bool)deepseekDir["stale"]!);
            Assert.Contains(deepseekDir["models"]!.AsArray(), m => (string?)m!["id"] == "deepseek-v5-live");

            // 手动强制刷新接口返回成功并将最新快照持久化到 provider_directory_snapshots 表
            using (var refreshResp = await SendOpRaw(HttpMethod.Post, "provider-catalog:refresh", new { }))
            {
                Assert.Equal(HttpStatusCode.OK, refreshResp.StatusCode);
                var refreshBody = JsonNode.Parse(await refreshResp.Content.ReadAsStringAsync(Ct))!;
                Assert.True((bool)refreshBody["refreshed"]!);
            }

            await using (var dbConn = new NpgsqlConnection(postgres.AppConnectionString))
            {
                await dbConn.OpenAsync(Ct);
                await using var checkCmd = new NpgsqlCommand("SELECT provider_count FROM plugin_qian_model_gateway.provider_directory_snapshots WHERE source_key = 'models.dev'", dbConn);
                Assert.Equal(3, Convert.ToInt32(await checkCmd.ExecuteScalarAsync(Ct), CultureInfo.InvariantCulture));
            }

            // 2. 保存供应商前实时探测上游 /models（直填有效密钥成功，错误密钥返回 400 #/credentials）
            using (var badPreview = await SendOpRaw(HttpMethod.Post, "upstreams:discover-preview", new
            {
                provider = "openai-compatible",
                baseUrl = address,
                connectionMode = "internal",
                apiKeys = new[] { new { name = "错误密钥", apiKey = "sk-wrong-0000" } }
            }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, badPreview.StatusCode);
            }

            using (var okPreview = await SendOpRaw(HttpMethod.Post, "upstreams:discover-preview", new
            {
                provider = "openai-compatible",
                baseUrl = address,
                connectionMode = "internal",
                apiKeys = new[] { new { name = "测试密钥", apiKey = "sk-inline-preview-9999" } }
            }))
            {
                Assert.Equal(HttpStatusCode.OK, okPreview.StatusCode);
                var previewNode = JsonNode.Parse(await okPreview.Content.ReadAsStringAsync(Ct))!;
                Assert.Equal(2, (int)previewNode["count"]!);
                Assert.Contains("deepseek-v5-live", previewNode["models"]!.AsArray().Select(x => (string?)x));
            }

            // 3. 创建配置保险库项目（加密存库、掩码返回、版本历史、轮换、回滚、审计查看）
            const string SecretKey1 = "sk-vault-exhausted-1111";
            const string SecretKey2 = "sk-vault-backup-2222";
            await SendOp(HttpMethod.Post, "vault/items", new
            {
                id = "deepseek-prod",
                name = "DeepSeek 生产密钥组",
                category = "model-provider",
                environment = "production",
                folderPath = "/models/deepseek",
                description = "生产环境双密钥自动故障切换",
                targetUrl = address,
                providerPreset = "deepseek",
                tags = VaultTags,
                entries = new object[]
                {
                    new { key = "BASE_URL", value = address, isSecret = false, comment = "接口地址" },
                    new { key = "API_KEY", value = SecretKey1, isSecret = true, comment = "主密钥" },
                    new { key = "API_KEY_2", value = SecretKey2, isSecret = true, comment = "备用密钥" }
                },
                revision = 0
            });

            // 校验数据库绝无明文落盘
            await using (var dbConn = new NpgsqlConnection(postgres.AppConnectionString))
            {
                await dbConn.OpenAsync(Ct);
                await using var rawCmd = new NpgsqlCommand("SELECT entries::text FROM plugin_qian_model_gateway.vault_items WHERE id = 'deepseek-prod'", dbConn);
                var rawEntriesText = (string)(await rawCmd.ExecuteScalarAsync(Ct))!;
                Assert.DoesNotContain(SecretKey1, rawEntriesText, StringComparison.Ordinal);
                Assert.DoesNotContain(SecretKey2, rawEntriesText, StringComparison.Ordinal);
            }

            var vaultList = await GetJson("/api/model-gateway/vault/items");
            var vaultItem = vaultList["items"]!.AsArray().Single(x => (string?)x!["id"] == "deepseek-prod")!;
            Assert.Equal("vault://production/deepseek-prod", (string?)vaultItem["referenceUri"]);
            Assert.Equal(1, (int)vaultItem["currentVersion"]!);
            var apiKeyEntry = vaultItem["entries"]!.AsArray().Single(e => (string?)e!["key"] == "API_KEY")!;
            Assert.Null(apiKeyEntry["value"]);
            Assert.Equal("sk-••••1111", (string?)apiKeyEntry["maskedValue"]);

            // 普通无超管权限主体调用 :reveal 被 403 拦截；超管调用 :reveal 成功并写入 vault.reveal 审计
            using (var deniedReveal = await SendOpRaw(HttpMethod.Post, "vault/items/deepseek-prod:reveal", new { key = "API_KEY" }, S2s("normal-operator", audience: PlatformHostSettings.OperationsAudience)))
            {
                Assert.Equal(HttpStatusCode.Forbidden, deniedReveal.StatusCode);
            }

            using (var okReveal = await SendOpRaw(HttpMethod.Post, "vault/items/deepseek-prod:reveal", new { key = "API_KEY" }))
            {
                Assert.Equal(HttpStatusCode.OK, okReveal.StatusCode);
                var revealed = JsonNode.Parse(await okReveal.Content.ReadAsStringAsync(Ct))!;
                Assert.Equal(SecretKey1, (string?)revealed["values"]!["API_KEY"]);
            }

            // 4. 绑定保险库项目创建供应商并上线模型，验证多密钥自动故障切换（主密钥 429 自动切换备用密钥成功）
            await SendOp(HttpMethod.Post, "upstreams:configure", new
            {
                upstream = new
                {
                    id = "ds-vault-upstream",
                    label = "DeepSeek 保险库连接",
                    provider = "openai-compatible",
                    baseUrl = address,
                    credentialRef = (string?)null,
                    catalogId = "deepseek",
                    connectionMode = "internal",
                    vaultItemId = "deepseek-prod",
                    revision = 0,
                    candidateModels = CandidateLiveModels
                },
                models = new[]
                {
                    new
                    {
                        name = "deepseek-v5",
                        label = "DeepSeek V5",
                        upstreamId = "ds-vault-upstream",
                        remoteName = "deepseek-v5-live",
                        kind = "chat",
                        capacity = 1048576,
                        allTenants = true,
                        tenants = Array.Empty<Guid>(),
                        revision = 0,
                        enabled = true
                    }
                }
            });

            // 工作区真实调用对话：即使主密钥失效返回 429，自动故障切换到保险库里的备用密钥并返回 200
            using (var chatReq = new HttpRequestMessage(HttpMethod.Post, "/api/models/v1/chat/completions")
            {
                Content = JsonContent.Create(new
                {
                    model = "deepseek-v5",
                    messages = new[] { new { role = "user", content = "17 + 26?" } },
                    stream = false
                })
            })
            {
                chatReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", S2s("alice", TenantA));
                using var chatResp = await client.SendAsync(chatReq, Ct);
                Assert.Equal(HttpStatusCode.OK, chatResp.StatusCode);
                var chatBody = JsonNode.Parse(await chatResp.Content.ReadAsStringAsync(Ct))!;
                Assert.Equal("43", (string?)chatBody["choices"]![0]!["message"]!["content"]);
            }

            // 被上游引用的保险库项目拒绝直接删除（409 #/inUse）
            using (var deleteInUse = await SendOpRaw(HttpMethod.Delete, "vault/items/deepseek-prod", new { revision = 1 }))
            {
                Assert.Equal(HttpStatusCode.Conflict, deleteInUse.StatusCode);
            }

            // 5. 轮换保险库密钥到 v2（全部改成无效密钥）-> 对话失败 -> 一键回滚到 v1 -> 对话立即恢复！
            await SendOp(HttpMethod.Put, "vault/items/deepseek-prod", new
            {
                id = "deepseek-prod",
                name = "DeepSeek 生产密钥组",
                category = "model-provider",
                environment = "production",
                folderPath = "/models/deepseek",
                targetUrl = address,
                providerPreset = "deepseek",
                entries = new object[]
                {
                    new { key = "BASE_URL", value = address, isSecret = false, comment = "接口地址" },
                    new { key = "API_KEY", value = "sk-rotated-broken-3333", isSecret = true, comment = "误轮换密钥" }
                },
                changeSummary = "轮换为新密钥",
                revision = 1
            });

            var versions = await GetJson("/api/model-gateway/vault/items/deepseek-prod/versions");
            Assert.Equal(2, (int)versions["currentVersion"]!);
            Assert.Equal(2, versions["versions"]!.AsArray().Count);

            using (var brokenChatReq = new HttpRequestMessage(HttpMethod.Post, "/api/models/v1/chat/completions")
            {
                Content = JsonContent.Create(new
                {
                    model = "deepseek-v5",
                    messages = new[] { new { role = "user", content = "test" } },
                    stream = false
                })
            })
            {
                brokenChatReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", S2s("alice", TenantA));
                using var brokenResp = await client.SendAsync(brokenChatReq, Ct);
                Assert.Equal(HttpStatusCode.TooManyRequests, brokenResp.StatusCode);
            }

            // 回滚到 v1，模型调用无需重新编辑供应商即可立即恢复
            await SendOp(HttpMethod.Post, "vault/items/deepseek-prod:rollback", new { targetVersion = 1, revision = 2 });

            using (var recoveredReq = new HttpRequestMessage(HttpMethod.Post, "/api/models/v1/chat/completions")
            {
                Content = JsonContent.Create(new
                {
                    model = "deepseek-v5",
                    messages = new[] { new { role = "user", content = "17 + 26?" } },
                    stream = false
                })
            })
            {
                recoveredReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", S2s("alice", TenantA));
                using var recoveredResp = await client.SendAsync(recoveredReq, Ct);
                Assert.Equal(HttpStatusCode.OK, recoveredResp.StatusCode);
            }

            // 6. 验证添加供应商时勾选「同时存入保险库」（saveToVault）在同一事务自动创建并绑定保险库项目
            await SendOp(HttpMethod.Post, "upstreams", new
            {
                id = "inline-to-vault",
                label = "一键入库供应商",
                provider = "openai-compatible",
                baseUrl = address,
                credentialRef = (string?)null,
                catalogId = "deepseek",
                connectionMode = "internal",
                apiKeys = new[] { new { name = "默认密钥", apiKey = "sk-inline-preview-9999" } },
                saveToVault = new { id = "inline-saved-vault", name = "一键入库凭据", environment = "staging", folderPath = "/models" },
                revision = 0
            });

            var upstreamsAfter = await GetJson("/api/model-gateway/upstreams");
            var autoBound = upstreamsAfter.AsArray().Single(x => (string?)x!["id"] == "inline-to-vault")!;
            Assert.Equal("inline-saved-vault", (string?)autoBound["vaultItemId"]);
            Assert.Equal("staging", (string?)autoBound["vaultEnvironment"]);
            Assert.Equal("sk-••••9999", (string?)autoBound["apiKeys"]![0]!["maskedKey"]);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private sealed class StubCatalogHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
    }
}
