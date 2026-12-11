using Kun.Testing.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Kun.ModelGateway.Tests;

public sealed class ModelCatalogMigrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task 模型目录接管三版离线库_保留数据并可由受限迁移属主重复运行()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("kun-model-migrations-");
        await using var admin = NpgsqlDataSource.Create(postgres.ConnectionString);
        async Task Install(string sql, CancellationToken token)
        {
            await using var command = admin.CreateCommand(sql);
            await command.ExecuteNonQueryAsync(token);
        }
        try
        {
            var fixture = await ModelGatewayHost.CreateAsync(postgres, directory.FullName, new Uri("http://localhost/jwks"), "http://localhost/v1", ct);
            await using var services = ModelCatalogDesignTimeFactory.Services(postgres.AppConnectionString);
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ModelCatalogDbContext>();
            var oldInstaller = db.Database.GenerateCreateScript();
            foreach (var version in new[] { 1, 2, 3 })
            {
                await Install("DROP SCHEMA IF EXISTS plugin_kun_model_gateway CASCADE", ct);
                await Install(oldInstaller, ct);
                await Install("DROP TABLE plugin_kun_model_gateway.gpuworks_usage", ct);
                await Install("ALTER TABLE plugin_kun_model_gateway.upstreams DROP COLUMN vault_item_id", ct);
                await Install("""
                    DROP TABLE plugin_kun_model_gateway.model_limits,
                        plugin_kun_model_gateway.meter_events,
                        plugin_kun_model_gateway.model_usage_reservations,
                        plugin_kun_model_gateway.quota_tiers,
                        plugin_kun_model_gateway.tenant_quota_policies,
                        plugin_kun_model_gateway.user_quotas,
                        plugin_kun_model_gateway.model_usage_daily,
                        plugin_kun_model_gateway.model_usage_events,
                        plugin_kun_model_gateway.credit_ledger_entries,
                        plugin_kun_model_gateway.dsh_session_summaries,
                        plugin_kun_model_gateway.dsh_tool_invocations,
                        plugin_kun_model_gateway.dsh_member_daily_activities,
                        plugin_kun_model_gateway.dsh_runtime_policies,
                        plugin_kun_model_gateway.provider_directory_snapshots,
                        plugin_kun_model_gateway.vault_versions,
                        plugin_kun_model_gateway.vault_items
                    """, ct);
                await Install("ALTER TABLE plugin_kun_model_gateway.upstreams DROP COLUMN deployment_sources, DROP COLUMN management", ct);
                await Install("ALTER TABLE plugin_kun_model_gateway.upstreams DROP COLUMN connection_mode, DROP COLUMN api_keys", ct);
                await Install("""
                    INSERT INTO plugin_kun_model_gateway.upstreams(id,label,provider,base_url,revision,health,discovered)
                    VALUES ('existing','原有上游','gpustack','http://localhost',7,'healthy',ARRAY['remote'])
                    """, ct);
                if (version < 3)
                    await Install("ALTER TABLE plugin_kun_model_gateway.upstreams DROP COLUMN candidate_models", ct);
                if (version == 1)
                    await Install("""
                        ALTER TABLE plugin_kun_model_gateway.upstreams DROP COLUMN catalog_id, DROP COLUMN probe, DROP COLUMN probe_binding;
                        ALTER TABLE plugin_kun_model_gateway.models DROP COLUMN capabilities;
                        """, ct);
                Assert.Equal(0, await fixture.MigrateAsync());
                Assert.Equal(0, await fixture.MigrateAsync());
                Assert.Equal(db.Database.GetMigrations(), await db.Database.GetAppliedMigrationsAsync(ct));
                var row = await db.Upstreams.AsNoTracking().SingleAsync(ct);
                Assert.Equal(("existing", "原有上游", 7), (row.Id, row.Label, row.Revision));
                Assert.Null(row.ManagementJson);
                Assert.Empty(row.CandidateModels);
                await using var app = new NpgsqlConnection(postgres.AppConnectionString);
                await app.OpenAsync(ct);
                await using var privilege = new NpgsqlCommand("""
                    SELECT has_table_privilege(current_user,'plugin_kun_model_gateway.upstreams','UPDATE')
                        AND NOT has_table_privilege(current_user,'plugin_kun_model_gateway."__EFMigrationsHistory"','INSERT')
                    """, app);
                Assert.Equal(true, await privilege.ExecuteScalarAsync(ct));
            }
            await Install("""DROP TABLE plugin_kun_model_gateway."__EFMigrationsHistory"; ALTER TABLE plugin_kun_model_gateway.models DROP CONSTRAINT pk_models""", ct);
            Assert.Equal(1, await fixture.MigrateAsync());
            Assert.Empty(await db.Database.GetAppliedMigrationsAsync(ct));
        }
        finally { directory.Delete(recursive: true); }
    }
}
