using System.Text.Json;
using Kun.Configuration;
using Kun.Configuration.Secrets;
using Kun.Errors;
using Kun.Runtime;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Kun.Platform.Host.Tests;

public sealed class ConnectionVaultTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task 首次只认空库_重复迁移与只读在线登录必须匹配固定用途()
    {
        const string platform = "vault_platform";
        const string tenant = PostgresFixture.AppRoleName;
        await using var db = new NpgsqlConnection(postgres.ConnectionString);
        await db.OpenAsync(Ct);
        await Run(db, "CREATE ROLE vault_platform NOLOGIN");
        await Run(db, "CREATE DATABASE connection_generic");
        await using var generic = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = "connection_generic" }.ConnectionString);
        await generic.OpenAsync(Ct);
        await SecretStoreStorage.MigrateAsync(generic, tenant, platform, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ConnectionVaultDatabase.VerifyAsync(generic, tenant, platform, true, Ct));
        await using (var check = new NpgsqlCommand("SELECT to_regnamespace('kun_identity_vault') IS NULL AND to_regclass('plugin_qian_config_secrets.secret_versions') IS NOT NULL", generic))
            Assert.True(await check.ExecuteScalarAsync(Ct) is true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ConnectionVaultDatabase.VerifyAsync(db, tenant, platform, false, Ct));
        await ConnectionVaultDatabase.VerifyAsync(db, tenant, platform, true, Ct);
        await ConnectionVaultDatabase.VerifyAsync(db, tenant, platform, true, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ConnectionVaultDatabase.VerifyAsync(db, platform, tenant, true, Ct));
        await using var online = new NpgsqlConnection(postgres.AppConnectionString);
        await online.OpenAsync(Ct);
        await ConnectionVaultDatabase.VerifyAsync(online, tenant, platform, false, Ct);
        var denied = await Assert.ThrowsAsync<PostgresException>(() => Run(online, "DELETE FROM kun_identity_vault.purpose"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);

        static async Task Run(NpgsqlConnection connection, string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, connection);
            await cmd.ExecuteNonQueryAsync(Ct);
        }
    }

    [Fact]
    public async Task 组件工厂只接受当前宿主的原始身份上下文()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Identity:Connections:Connectors:0:Id"] = "example",
            ["Identity:Connections:Vault:TenantRole"] = "vault_tenant",
            ["Identity:Connections:Vault:PlatformRole"] = "vault_platform",
            ["Identity:Connections:Vault:CurrentKeyId"] = "example"
        });
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var host = new PluginLoader(services);
        await using var other = new PluginLoader(services);
        var cfg = JsonSerializer.SerializeToElement(new { });
        var entry = new PluginDefinition(new PluginEntry("identity", "qian.identity.server", "1.0.0", ScopeKey.Global, 0, cfg), new EmptyPlugin(), []);
        await host.MountAsync([entry], Ct);
        await other.MountAsync([entry], Ct);
        var plugin = PlatformConnectionVault.Component(builder.Configuration, builder.Environment, host);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => plugin.ApplyAsync(other.GetContext("identity", ScopeKey.Global), cfg, Ct).AsTask());
        Assert.Contains("身份专用连接器凭据库", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 凭据拒绝记在实际租户_已核验的本租户成员保留_所有引用脱敏()
    {
        var tenant = Guid.NewGuid().ToString("D");
        var member = Guid.NewGuid().ToString("D");
        var reference = $"secretRef://tenant/{tenant}/connections/example/{member}/{Guid.NewGuid():D}";
        var access = new SecretAccessEvent("qian.identity.server", reference, tenant, false, SecretErrors.IntegrityFailed.Code);
        var record = ConnectionVaultObserver.Record(access, tenant);
        Assert.Equal(member, record.OnBehalfOf);
        Assert.Equal(SecretErrors.IntegrityFailed.Code, record.Result);
        Assert.DoesNotContain(reference, record.Payload.GetRawText(), StringComparison.Ordinal);
        var other = Guid.NewGuid().ToString("D");
        var mismatch = ConnectionVaultObserver.Record(access with { Version = 15 }, other);
        Assert.Equal(other, mismatch.TenantId);
        Assert.Null(mismatch.OnBehalfOf);
        Assert.Equal(SecretErrors.AccessDenied.Code, mismatch.Result);
        Assert.Equal(JsonValueKind.Null, mismatch.Payload.GetProperty("version").ValueKind);
        Assert.Throws<ErrorException>(() => ConnectionVaultObserver.Record(access with { Allowed = true }, other));
    }

    private sealed class EmptyPlugin : IKunPlugin
    {
        public IReadOnlyList<ServiceKey> Inject => [];
        public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct) => ValueTask.CompletedTask;
    }
}
