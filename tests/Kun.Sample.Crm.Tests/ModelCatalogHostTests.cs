using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Kun.Authorization.Rbac;
using Kun.Core.MultiTenancy;
using Kun.EntityFrameworkCore;
using Kun.ModelGateway;
using Kun.Platform.Host;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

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
            var model = new
            {
                name = "chat",
                label = "测试模型",
                upstreamId = "fixture",
                remoteName = "fixture-chat",
                kind = "chat",
                capacity = 1024,
                allTenants = false,
                tenants = new[] { A },
                revision = 0
            };
            await Send("models", model);
            await Send("models/chat:enable", new { revision = 1 });
            await Send("models/chat:disable", new { revision = 1 }, HttpStatusCode.Conflict);
            var visible = JsonNode.Parse(await PlatformText(client, Visible, PlatformS2s(signing, A, "member")))!.AsArray();
            var single = Assert.Single(visible)!.AsObject();
            Assert.Equal("chat", (string?)single["name"]);
            Assert.Equal(VisibleFields, single.Select(x => x.Key).Order(StringComparer.Ordinal));
            Assert.Empty(JsonNode.Parse(await PlatformText(client, Visible, PlatformS2s(signing, B, "member")))!.AsArray());
            await Send("models/chat", new { revision = 2 }, HttpStatusCode.Conflict, method: HttpMethod.Delete);
            await Send("models/chat:disable", new { revision = 2 });
            Assert.Empty(JsonNode.Parse(await PlatformText(client, Visible, PlatformS2s(signing, A, "member")))!.AsArray());
            await Send("upstreams", provider with { id = "pending" });
            await Send("upstreams/pending:sync", new { revision = 1 }, HttpStatusCode.Conflict);
            await Send("models", model with { name = "draft", upstreamId = "pending" });
            await Send("models/draft:enable", new { revision = 1 }, HttpStatusCode.Conflict);

            await Send("upstreams/fixture", new { revision = 2 }, HttpStatusCode.Conflict, method: HttpMethod.Delete);
            var deletion = Guid.NewGuid();
            await Send("models/chat", new { revision = 3 }, key: deletion, method: HttpMethod.Delete);
            await Send("models/chat", new { revision = 3 }, key: deletion, method: HttpMethod.Delete);
            await Send("upstreams/fixture", new { revision = 2 }, method: HttpMethod.Delete);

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
