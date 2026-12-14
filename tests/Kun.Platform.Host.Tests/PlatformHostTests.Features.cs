using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kun.Authorization.AspNetCore;
using Kun.Authorization.Rbac;
using Kun.Capabilities;
using Kun.Core.MultiTenancy;
using Kun.EntityFrameworkCore;
using Kun.Identity.Abstractions;
using Kun.Plugin.Sdk;
using Kun.Plugin.Sdk.AspNetCore;
using Kun.Registry;
using Kun.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Platform.Host.Tests;

public sealed partial class PlatformHostTests
{
    private sealed class RemoteClock : TimeProvider
    {
        private long _now;
        public override long GetTimestamp() => _now;
        public override long TimestampFrequency => 1000;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(_now);
        internal void Move() => _now += 3000;
    }

    private const string CustomerDelivery = """
        {
          "deployment":"release-a",
          "components":[{
            "pluginId":"kun.sample.crm","version":"1.0.0","provider":"kun.sample.crm","providerVersion":"1.0.0","preinstalled":true,
            "features":{
              "create":{"meaning":"create","required":false,"default":true,"configurableBy":["platform","tenant"],"capabilities":["kun.sample.crm/customer.create"]},
              "public":{"meaning":"public","required":true,"default":true,"configurableBy":[],"capabilities":[]}
            },
            "allowed":["create","public"],
            "operations":{
              "customer.create":{"featureId":"create","permission":"kun.sample.crm:customer:write","service":"orders"},
              "customer.help":{"featureId":"public","anonymous":true}
            }
          }]
        }
        """;

    [Fact]
    public async Task 功能发布不重挂_受限角色分层_普通端点目录提示词回放和独立服务一致收窄()
    {
        await using var business = await Start(identity: true, relyingParty: new Uri("https://localhost/auth/callback"));
        var signing = business.ManagementSigningKey;
        await using var jwks = await JwksServer(signing);
        var uri = new Uri(new Uri(jwks.Urls.Single()), ".well-known/jwks.json");
        var target = new FeatureBinding("kun.sample.crm", "1.0.0", "create");
        var declaration = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(declaration, CustomerDelivery, Ct);
            await using var platform = await StartPlatformHost(business, uri, extend: composition =>
            {
                composition.Builder.Configuration["Features:Deployment"] = "release-a";
                composition.Builder.Configuration["Features:DeliveryFile"] = declaration;
                composition.MapEndpoints((routes, runtime) =>
                {
                    routes.MapGet("/customer/create", () => Results.Text("create")).RequireKunPermission("kun.sample.crm:customer:write")
                        .RequireKunFeature("customer.create", target);
                    routes.MapGet("/customer/help", () => Results.Text("help")).AllowAnonymous()
                        .RequireKunFeature("customer.help", target with { FeatureId = "public" });
                    routes.MapGet("/customer/error", () => Results.Text("never")).RequireKunPermission("kun.sample.crm:customer:write")
                        .RequireKunFeature("customer.create", target with { FeatureId = "public" });
                    routes.MapGet("/customer/tools", async (ICurrentUser user, CancellationToken ct) =>
                    {
                        var ctx = runtime.Global("capabilities").Scoped(new ScopeKey("tenant", user.Principal!.TenantId!));
                        return Results.Text(await ctx.Capabilities().ComposePromptAsync(ctx, user, ct));
                    }).RequireKunPermission("kun.sample.crm:customer:read");
                });
            }, bindCustomerCreation: true);
            await File.WriteAllTextAsync(declaration, "{}", Ct); // 已运行的进程不能通过文件重载切换清单。
            var tenant = platform.Services.GetRequiredService<ITenantContext>();
            var data = platform.Services.GetRequiredService<IDataService>();
            var registry = platform.Runtime.Global("registry").Registry();
            var version = registry.GetInstalledComponents().Single(s => s.PluginId == "kun.registry").Version;
            const string owner = "feature-owner";
            foreach (var id in new[] { A, B })
            {
                using var scope = tenant.BeginScope(Guid.Parse(id));
                var roles = new PostgresTenantRoleStore(data, tenant);
                await roles.InstallDefaultsAsync("kun.registry", version, null, "test-bootstrap", Ct);
                await roles.AssignAsync("tenant.owner", "user", owner, "test-bootstrap", Ct);
            }
            await new PostgresPlatformRoleStore(data, tenant, platform.AuthzRole).AssignSuperadminAsync("root", "operator", Ct);
            var root = PlatformS2s(signing, null, "root");
            var first = PlatformS2s(signing, A, owner);
            var second = PlatformS2s(signing, B, owner);
            var member = PlatformS2s(signing, A, "nobody");
            var machine = PlatformS2s(signing, A, "orders", "service");
            var original = platform.Runtime.Global("crm");
            using var client = new HttpClient { BaseAddress = platform.Address };
            const string platformPath = "/api/registry/features/platform/kun.sample.crm/1.0.0/create";
            const string tenantPath = "/api/registry/features/tenant/kun.sample.crm/1.0.0/create";
            const string action = "/customer/create";
            Task<HttpResponseMessage> Put(string path, string actor, int revision, bool enabled) =>
                client.SendAsync(Bearer(HttpMethod.Put, path, actor, JsonSerializer.Serialize(new { revision, enabled })), Ct);
            var key = Guid.NewGuid();
            Task<HttpResponseMessage> Run() => client.SendAsync(Bearer(HttpMethod.Post,
                "/api/capabilities/" + CreateId + "/invoke", first, CustomerInput(key, "关闭前创建"), key), Ct);
            Task<string> Get(string path, string actor) => PlatformText(client, path, actor);
            async Task<FeatureDecision> Remote(string user, string service, bool owns = true, string revision = "1.0.0")
            {
                using var remote = new RemoteFeatureClient(platform.Address, _ => ValueTask.FromResult(new FeatureCredentials(user, service)));
                return await remote.CheckAsync("customer.create", target with { Version = revision }, "customer-1",
                    (resource, _) => ValueTask.FromResult(owns && resource == "customer-1"), Ct);
            }

            Assert.Equal("help", await client.GetStringAsync("/customer/help", Ct));
            Assert.Equal("create", await Get(action + "?deployment=other", first));
            await AssertHttp(await PlatformGet(client, "/customer/error", first), HttpStatusCode.NotFound, "NOT_FOUND");
            Assert.Contains(CreateId, await Get("/api/capabilities", first), StringComparison.Ordinal);
            Assert.Contains(CreateId, await Get("/api/capabilities/openapi.json", first), StringComparison.Ordinal);
            var prompt = await Get("/customer/tools", first);
            using (var response = await Run()) Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
            await AssertHttp(await Run(), HttpStatusCode.Conflict, "CAPABILITY_REPLAY_UNAVAILABLE");
            var allowed = await Remote(first, machine);
            Assert.True(allowed.Allowed, allowed.ToString());
            Assert.Equal((0L, 0L, 32), (allowed.PlatformRevision, allowed.TenantRevision, allowed.TraceId.Length));
            Assert.False((await Remote(first, machine, false)).Allowed);
            Assert.False((await Remote(second, machine)).Allowed);
            Assert.False((await Remote(first, first)).Allowed);
            Assert.False((await Remote(member, machine)).Allowed);
            Assert.False((await Remote(first, Tampered(machine, "sub", "forged"))).Allowed);
            Assert.False((await Remote(first, PlatformS2s(signing, A, "other", "service"))).Allowed);
            Assert.False((await Remote(first, machine, revision: "2.0.0")).Allowed);
            // 前一次的成功不能供超时、失联或资源归属在往返期间发生变化的下一次使用。
            var clock = new RemoteClock();
            var checks = 0;
            using (var live = new RemoteFeatureClient(platform.Address, _ => ValueTask.FromResult(new FeatureCredentials(first, machine)), clock))
            {
                Assert.True((await live.CheckAsync("customer.create", target, "customer-1", (_, _) => ValueTask.FromResult(true), Ct)).Allowed);
                var late = await live.CheckAsync("customer.create", target, "customer-1", (_, _) =>
                {
                    if (++checks == 2) clock.Move();
                    return ValueTask.FromResult(true);
                }, Ct);
                Assert.Equal(2, checks);
                Assert.False(late.Allowed);
                Assert.False((await live.CheckAsync("customer.create", target, "customer-1", (_, _) => ValueTask.FromResult(++checks == 3), Ct)).Allowed);
            }
            using (var offline = new RemoteFeatureClient(platform.Address, _ => throw new HttpRequestException()))
                Assert.False((await offline.CheckAsync("customer.create", target, "customer-1", (_, _) => ValueTask.FromResult(true), Ct)).Allowed);

            await AssertHttp(await Put(platformPath, first, 0, false), HttpStatusCode.NotFound, "NOT_FOUND");
            await AssertHttp(await Put(tenantPath, root, 0, false), HttpStatusCode.NotFound, "NOT_FOUND");
            await AssertHttp(await Put(tenantPath, member, 0, false), HttpStatusCode.NotFound, "NOT_FOUND");
            await AssertHttp(await Put(tenantPath, machine, 0, false), HttpStatusCode.NotFound, "NOT_FOUND");
            await AssertHttp(await PlatformGet(client, platformPath + "/status/0", member), HttpStatusCode.NotFound, "NOT_FOUND");
            var attempts = await Task.WhenAll(Put(tenantPath, first, 0, false), Put(tenantPath, first, 0, false));
            var outcomes = await Task.WhenAll(attempts.Select(async r => r.StatusCode + await r.Content.ReadAsStringAsync(Ct)));
            Assert.True(attempts.Count(r => r.StatusCode == HttpStatusCode.OK) == 1 && attempts.Count(r => r.StatusCode == HttpStatusCode.Conflict) == 1,
                string.Join(" / ", outcomes));
            foreach (var attempt in attempts) attempt.Dispose();
            Assert.False((bool)JsonNode.Parse(await Get(tenantPath, first))!["enabled"]!);
            Assert.Equal(0, (int)JsonNode.Parse(await Get(tenantPath, second))!["revision"]!);
            await AssertHttp(await PlatformGet(client, action, first), HttpStatusCode.NotFound, "NOT_FOUND");
            await AssertHttp(await Run(), HttpStatusCode.NotFound, "NOT_FOUND");
            Assert.Equal("create", await Get(action, second));
            foreach (var path in new[] { "/api/capabilities", "/api/capabilities/openapi.json", "/customer/tools" })
                Assert.DoesNotContain(CreateId, await Get(path, first), StringComparison.Ordinal);
            Assert.Contains(ListId, await Get("/api/capabilities", first), StringComparison.Ordinal);
            Assert.Contains(CreateId, prompt, StringComparison.Ordinal);
            var refused = await Remote(first, machine);
            Assert.False(refused.Allowed);
            Assert.Equal(1, refused.TenantRevision);
            Assert.Equal("denied", refused.Reason);
            using (var closed = await Put(platformPath, root, 0, false))
                Assert.True(closed.IsSuccessStatusCode, await closed.Content.ReadAsStringAsync(Ct));
            await AssertHttp(await Put(tenantPath, first, 1, true), HttpStatusCode.NotFound, "NOT_FOUND");
            await AssertHttp(await PlatformGet(client, action, second), HttpStatusCode.NotFound, "NOT_FOUND");
            Assert.Equal("help", await client.GetStringAsync("/customer/help", Ct));
            using (var opened = await Put(platformPath, root, 1, true))
                Assert.Contains("feature_policy_unconfirmed", await opened.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            Assert.Equal("create", await Get(action, second));
            await AssertHttp(await PlatformGet(client, action, first), HttpStatusCode.NotFound, "NOT_FOUND");
            Assert.Same(original, platform.Runtime.Global("crm"));

            foreach (var id in new[] { A, B })
            {
                using var scope = tenant.BeginScope(Guid.Parse(id));
                await using var session = await data.OpenAsync<RegistryDbContext>(Ct);
                var owners = await session.Context.Database.SqlQueryRaw<string>("SELECT tenant_id AS \"Value\" FROM plugin_kun_registry.tenant_feature_policies").ToListAsync(Ct);
                if (id == A) Assert.Equal([A], owners);
                else Assert.Empty(owners);
            }
            // 只让目标审计失败，真实数据修改必须随之回滚，不能留下“已打开”的新修订。
            await Admin("""
                CREATE FUNCTION plugin_kun_audit.fail_feature() RETURNS trigger LANGUAGE plpgsql AS $$
                    BEGIN RAISE EXCEPTION 'feature audit failure'; END $$;
                CREATE TRIGGER fail_feature BEFORE INSERT ON plugin_kun_audit.audit_entries
                    FOR EACH ROW WHEN (NEW.capability_id = 'kun.registry/feature.tenant')
                    EXECUTE FUNCTION plugin_kun_audit.fail_feature();
                """);
            using (var failed = await Put(tenantPath, first, 1, true))
                Assert.False(failed.IsSuccessStatusCode);
            await Admin("DROP TRIGGER fail_feature ON plugin_kun_audit.audit_entries; DROP FUNCTION plugin_kun_audit.fail_feature();");
            Assert.Equal(1, (int)JsonNode.Parse(await Get(tenantPath, first))!["revision"]!);
            await AssertHttp(await PlatformGet(client, action, first), HttpStatusCode.NotFound, "NOT_FOUND");
            var trail = await PlatformTrail(platform, A, 1);
            Assert.Single(trail.Records, entry => entry.CapabilityId == "kun.registry/feature.tenant");

            // 真实装配、补偿和导出视图不混入策略，停用不重置原值。
            using (tenant.BeginScope(Guid.Parse(A)))
            {
                var scope = new ScopeKey("tenant", A);
                Assert.Empty(await registry.GetScopePatchesAsync(scope, Ct));
                // 新实例没有旧进程的水位或缓存，仍须从权威数据读到关闭。
                var restarted = new RegistryFeatures(platform.Services.GetRequiredService<FeatureDelivery>(),
                    () => platform.Runtime.Global("registry"), () => new FeatureSubject(owner, A, "user"), (_, _) => true);
                var afterRestart = await restarted.CheckAsync(new FeatureRequest("customer.create", target, null), Ct);
                Assert.Equal("feature_disabled_tenant", afterRestart.Reason);
                var entry = JsonSerializer.SerializeToElement(new { id = "crm", config = new { } });
                var mounted = await registry.MountAsync(scope, entry, 0, "test", Ct);
                var exported = Assert.Single(await registry.GetScopePatchesAsync(scope, Ct));
                Assert.Equal("crm", exported.EntryId);
                Assert.False(exported.Patch.TryGetProperty("features", out _));
                var removed = await registry.UnmountAsync(scope, "crm", mounted.Revision, "test", Ct);
                Assert.DoesNotContain(await registry.GetConfigurationViewAsync(scope, Ct), entry => entry.EntryId == "crm");
                await registry.RestoreScopePatchAsync(scope, "crm", null, removed, "test", Ct);
                Assert.Empty(await registry.GetScopePatchesAsync(scope, Ct));
                Assert.Contains(await registry.GetConfigurationViewAsync(scope, Ct), entry => entry.EntryId == "crm");
            }
            Assert.False((bool)JsonNode.Parse(await Get(tenantPath, first))!["enabled"]!);
            using (var closeOther = await Put(tenantPath, second, 0, false))
                Assert.True(closeOther.IsSuccessStatusCode, await closeOther.Content.ReadAsStringAsync(Ct));
            // 生命周期使用同一事务端口，跨租户参数不生效，回滚不清除，提交仅清除目标选择。
            var purge = platform.Services.GetRequiredService<IFeaturePolicyPurge>();
            foreach (var commit in new[] { false, true })
            {
                using (tenant.BeginScope(Guid.Parse(A)))
                {
                    await using var session = await data.OpenAsync<RegistryDbContext>(Ct);
                    await using var tx = await session.Context.Database.BeginTransactionAsync(Ct);
                    await Assert.ThrowsAsync<Kun.Errors.ErrorException>(() => purge.PurgeAsync(B, target.PluginId, tx.GetDbTransaction(), Ct).AsTask());
                    await purge.PurgeAsync(A, target.PluginId, tx.GetDbTransaction(), Ct);
                    if (commit) await tx.CommitAsync(Ct);
                    else await tx.RollbackAsync(Ct);
                }
                var chosen = JsonNode.Parse(await Get(tenantPath, first))!;
                Assert.Equal(commit ? 2 : 1, (int)chosen["revision"]!);
                Assert.Equal(commit ? null : false, (bool?)chosen["enabled"]);
                Assert.False((bool)JsonNode.Parse(await Get(tenantPath, second))!["enabled"]!);
                Assert.Equal(2, (int)JsonNode.Parse(await Get(platformPath, root))!["revision"]!);
            }
        }
        finally { File.Delete(declaration); }
    }
}
