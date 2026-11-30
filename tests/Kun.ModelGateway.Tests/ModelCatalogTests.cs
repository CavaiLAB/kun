using Kun.Errors;
using Kun.Testing.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Kun.ModelGateway.Tests;

public sealed class ModelCatalogTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task 新建后保留候选列表并拒绝过期修订和修改模型路由()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var admin = NpgsqlDataSource.Create(postgres.ConnectionString);
        await using (var create = admin.CreateCommand("CREATE SCHEMA plugin_qian_model_gateway AUTHORIZATION qian_app"))
            await create.ExecuteNonQueryAsync(ct);
        await using var services = ModelCatalogDesignTimeFactory.Services(postgres.AppConnectionString);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ModelCatalogDbContext>();
        await db.Database.MigrateAsync(ct);
        var upstream = new UpstreamInput("source", "来源", "gpustack", "http://localhost", null, 0, CandidateModels: ["one", "two"]);
        await ModelCatalog.SaveUpstreamAsync(db, null, upstream, ct);
        var model = new ModelInput("chat", "对话", "source", "one", "chat", 32, true, [], 0);
        await ModelCatalog.SaveModelAsync(db, null, model, ct);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        await ModelCatalog.SaveUpstreamAsync(db, "source", upstream with { CandidateModels = null, Revision = 1 }, ct);
        await db.SaveChangesAsync(ct);
        Assert.Equal(["one", "two"], (await db.Upstreams.SingleAsync(ct)).CandidateModels);
        var stale = await Assert.ThrowsAsync<ErrorException>(() => ModelCatalog.SaveUpstreamAsync(db, "source", upstream with { Revision = 1 }, ct));
        Assert.Equal(409, stale.Error.Code.Status);
        var routing = await Assert.ThrowsAsync<ErrorException>(() => ModelCatalog.SaveModelAsync(db, "chat", model with { Revision = 1, RemoteName = "two" }, ct));
        Assert.Equal("#/routing", routing.Error.Pointer);
    }
}
