using Kun.Testing;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

namespace Kun.Platform.Host.Tests;

public sealed class LegacyNamingMigrationTests(PostgresFixture postgres) : PlatformTestFixture(postgres), IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task 接管旧库保留绑定和身份主键_缺少密钥时整笔回滚_重跑无变化()
    {
        var ct = Ct;
        var directory = Directory.CreateTempSubdirectory("kun-naming-");
        try
        {
            var previous = DataProtectionProvider.Create(directory, builder => builder.SetApplicationName("qian.identity"));
            const string upstream = "migration-test";
            const string endpoint = "http://192.0.2.7:18800";
            var inferenceKey = previous.CreateProtector("Kun.ModelGateway.UpstreamApiKeys.v1", upstream).Protect("example-inference-key");
            var managementToken = previous.CreateProtector("Kun.ModelGateway.GpuWorksManagementToken.v1", upstream, endpoint).Protect("gwp_example");
            await using var db = NpgsqlDataSource.Create(Postgres.ConnectionString);
            await using (var create = db.CreateCommand("""
                CREATE SCHEMA plugin_qian_model_gateway;
                CREATE TABLE plugin_qian_model_gateway.upstreams (id text PRIMARY KEY, api_keys jsonb, management jsonb);
                INSERT INTO plugin_qian_model_gateway.upstreams VALUES ('migration-test',
                    jsonb_build_array(jsonb_build_object('protectedKey', @inference::text)),
                    jsonb_build_object('baseUrl', 'http://192.0.2.7:18800', 'protectedToken', @management::text));
                CREATE SCHEMA plugin_qian_identity;
                CREATE TABLE plugin_qian_identity.open_iddict_applications (id text PRIMARY KEY, client_id text UNIQUE, permissions text);
                INSERT INTO plugin_qian_identity.open_iddict_applications VALUES ('the-existing-app', 'qian-gateway', '["scp:qian.api"]');
                CREATE TABLE plugin_qian_identity.open_iddict_authorizations (
                    id text, application_id text REFERENCES plugin_qian_identity.open_iddict_applications(id), scopes text);
                INSERT INTO plugin_qian_identity.open_iddict_authorizations VALUES ('the-existing-grant', 'the-existing-app', '["qian.api"]');
                CREATE SCHEMA plugin_qian_authz;
                CREATE TABLE plugin_qian_authz.permission_catalogs (plugin_id text, version int, PRIMARY KEY (plugin_id, version));
                CREATE TABLE plugin_qian_authz.permission_definitions (plugin_id text, version int, code text,
                    FOREIGN KEY (plugin_id, version) REFERENCES plugin_qian_authz.permission_catalogs ON DELETE CASCADE);
                CREATE TABLE plugin_qian_authz.policy_packs (plugin_id text, version int,
                    FOREIGN KEY (plugin_id, version) REFERENCES plugin_qian_authz.permission_catalogs ON DELETE CASCADE);
                CREATE TABLE plugin_qian_authz.resource_types (plugin_id text, version int, code text,
                    FOREIGN KEY (plugin_id, version) REFERENCES plugin_qian_authz.permission_catalogs ON DELETE CASCADE);
                INSERT INTO plugin_qian_authz.permission_catalogs VALUES ('qian.model-gateway', 1);
                INSERT INTO plugin_qian_authz.permission_definitions VALUES ('qian.model-gateway', 1, 'qian.model-gateway:compute:read');
                INSERT INTO plugin_qian_authz.policy_packs VALUES ('qian.model-gateway', 1);
                INSERT INTO plugin_qian_authz.resource_types VALUES ('qian.model-gateway', 1, 'qian.model-gateway:deployment');
                CREATE TABLE plugin_qian_authz.roles (id text, platform_permissions text[]);
                INSERT INTO plugin_qian_authz.roles VALUES ('existing-role', ARRAY['qian.model-gateway:compute:read','example:use']);
                ALTER TABLE plugin_qian_authz.roles ENABLE ROW LEVEL SECURITY;
                CREATE POLICY qian_tenant_guard ON plugin_qian_authz.roles AS RESTRICTIVE
                    USING (current_setting('qian.tenant_id', true) IS NOT NULL);
                CREATE SCHEMA plugin_qian_lifecycle;
                CREATE TABLE plugin_qian_lifecycle.plugin_revisions (plugin_id text, state text, row_version integer);
                INSERT INTO plugin_qian_lifecycle.plugin_revisions VALUES ('qian.identity.server','Active',1);
                """))
            {
                create.Parameters.AddWithValue("inference", inferenceKey);
                create.Parameters.AddWithValue("management", managementToken);
                await create.ExecuteNonQueryAsync(ct);
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() => LegacyNamingMigration.MigrateAsync(Postgres.ConnectionString, null, ct));
            await using (var verifyRollback = db.CreateCommand("""
                SELECT to_regnamespace('plugin_kun_identity') IS NULL AND
                    (SELECT client_id = 'qian-gateway' FROM plugin_qian_identity.open_iddict_applications)
                """))
                Assert.Equal(true, await verifyRollback.ExecuteScalarAsync(ct));

            await LegacyNamingMigration.MigrateAsync(Postgres.ConnectionString, directory.FullName, ct);
            await LegacyNamingMigration.MigrateAsync(Postgres.ConnectionString, directory.FullName, ct);
            await using (var verify = db.CreateCommand("""
                SELECT (SELECT client_id = 'jiangxin-gateway' AND permissions = '["scp:kun.api"]'
                    FROM plugin_kun_identity.open_iddict_applications WHERE id = 'the-existing-app')
                  AND (SELECT scopes = '["kun.api"]' AND application_id = 'the-existing-app'
                    FROM plugin_kun_identity.open_iddict_authorizations WHERE id = 'the-existing-grant')
                  AND (SELECT platform_permissions = ARRAY['kun.model-gateway:compute:read','example:use']
                    FROM plugin_kun_authz.roles WHERE id = 'existing-role')
                  AND EXISTS (SELECT FROM plugin_kun_authz.permission_catalogs c
                    JOIN plugin_kun_authz.permission_definitions d USING (plugin_id, version)
                    JOIN plugin_kun_authz.policy_packs p USING (plugin_id, version)
                    JOIN plugin_kun_authz.resource_types r USING (plugin_id, version)
                    WHERE c.plugin_id = 'kun.model-gateway' AND c.version = 1
                      AND d.code = 'kun.model-gateway:compute:read' AND r.code = 'kun.model-gateway:deployment')
                  AND (SELECT count(*) = 3 AND bool_and(NOT condeferrable AND convalidated AND confdeltype = 'c')
                    FROM pg_constraint WHERE contype = 'f' AND confrelid = 'plugin_kun_authz.permission_catalogs'::regclass)
                  AND EXISTS (SELECT FROM pg_policies WHERE schemaname = 'plugin_kun_authz'
                    AND policyname = 'kun_tenant_guard' AND qual LIKE '%kun.tenant_id%')
                  AND (SELECT state = 'Retired' AND row_version = 2 FROM plugin_kun_lifecycle.plugin_revisions)
                """))
                Assert.Equal(true, await verify.ExecuteScalarAsync(ct));

            var current = DataProtectionProvider.Create(directory, builder => builder.SetApplicationName(LegacyNamingMigration.ApplicationName));
            await using var read = db.CreateCommand("""
                SELECT api_keys->0->>'protectedKey', management->>'protectedToken'
                FROM plugin_kun_model_gateway.upstreams WHERE id = 'migration-test'
                """);
            await using var binding = await read.ExecuteReaderAsync(ct);
            Assert.True(await binding.ReadAsync(ct));
            Assert.Equal("example-inference-key", current.CreateProtector("Kun.ModelGateway.UpstreamApiKeys.v1", upstream).Unprotect(binding.GetString(0)));
            Assert.Equal("gwp_example", current.CreateProtector("Kun.ModelGateway.GpuWorksManagementToken.v1", upstream, endpoint).Unprotect(binding.GetString(1)));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
