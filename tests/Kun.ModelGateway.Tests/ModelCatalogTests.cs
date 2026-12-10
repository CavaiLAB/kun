using Kun.Errors;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Kun.ModelGateway.Tests;

public sealed class ModelCatalogTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task 新建后保留候选列表并加密存储多组在线密钥_拒绝过期修订和修改模型路由()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var admin = NpgsqlDataSource.Create(postgres.ConnectionString);
        await using (var create = admin.CreateCommand("CREATE SCHEMA plugin_qian_model_gateway AUTHORIZATION qian_app"))
            await create.ExecuteNonQueryAsync(ct);
        await using var services = ModelCatalogDesignTimeFactory.Services(postgres.AppConnectionString);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ModelCatalogDbContext>();
        await db.Database.MigrateAsync(ct);
        var protection = new EphemeralDataProtectionProvider();
        var rawKey1 = "sk-live-primary-secret-1111";
        var rawKey2 = "sk-live-backup-secret-2222";
        var upstream = new UpstreamInput(
            "source",
            "来源",
            "gpustack",
            "http://localhost",
            null,
            0,
            CandidateModels: ["one", "two"],
            ConnectionMode: "internal",
            ApiKeys: [new UpstreamApiKeyInput(null, "主密钥", rawKey1), new UpstreamApiKeyInput(null, "备用密钥", rawKey2)]);
        await ModelCatalog.SaveUpstreamAsync(db, null, upstream, ct, protection);
        var model = new ModelInput("chat", "对话", "source", "one", "chat", 32, true, [], 0, Enabled: true);
        await ModelCatalog.SaveModelAsync(db, null, model, ct, _ => true);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        var persisted = await db.Upstreams.AsNoTracking().SingleAsync(ct);
        Assert.Equal("internal", persisted.ConnectionMode);
        Assert.DoesNotContain(rawKey1, persisted.ApiKeysJson ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain(rawKey2, persisted.ApiKeysJson ?? "", StringComparison.Ordinal);
        var storedKeys = ModelCatalog.ParseKeys(persisted.ApiKeysJson);
        Assert.Equal(2, storedKeys.Length);
        Assert.Equal("sk-••••1111", storedKeys[0].MaskedKey);
        Assert.True((await db.Models.AsNoTracking().SingleAsync(ct)).Enabled);

        // 编辑时未重新填写密钥明文但保留 Id，可改名且密文不变；省略 ApiKeys 亦保留现有密钥。
        await ModelCatalog.SaveUpstreamAsync(
            db,
            "source",
            upstream with
            {
                CandidateModels = null,
                Revision = 1,
                ApiKeys = [new UpstreamApiKeyInput(storedKeys[0].Id, "重命名主密钥", null)]
            },
            ct,
            protection);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        var updated = await db.Upstreams.AsNoTracking().SingleAsync(ct);
        Assert.Equal(["one", "two"], updated.CandidateModels);
        var updatedKeys = ModelCatalog.ParseKeys(updated.ApiKeysJson);
        var keptKey = Assert.Single(updatedKeys);
        Assert.Equal("重命名主密钥", keptKey.Name);
        Assert.Equal(storedKeys[0].ProtectedKey, keptKey.ProtectedKey);

        var stale = await Assert.ThrowsAsync<ErrorException>(() => ModelCatalog.SaveUpstreamAsync(db, "source", upstream with { Revision = 1 }, ct, protection));
        Assert.Equal(409, stale.Error.Code.Status);
        var routing = await Assert.ThrowsAsync<ErrorException>(() => ModelCatalog.SaveModelAsync(db, "chat", model with { Revision = 1, RemoteName = "two" }, ct));
        Assert.Equal("#/routing", routing.Error.Pointer);
    }
}
