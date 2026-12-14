using System.Text;
using Kun.Errors;
using Kun.Testing.Containers;
using Npgsql;
using static Kun.Configuration.Secrets.IntegrationTests.EncryptedSecretStoreTests;
using static Kun.Configuration.Secrets.IntegrationTests.SecretStoreTestHost;

namespace Kun.Configuration.Secrets.IntegrationTests;

public sealed class VaultDirectoryTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _keys = Directory.CreateTempSubdirectory("kun-vault-");
    private const string First = "secretRef://platform/vault/model/e1/KEY_1";
    private const string Second = "secretRef://platform/vault/model/e1/KEY_2";
    private const string Relative = "secretRef://tenant/vault/model/e1/KEY_1";

    public void Dispose() => _keys.Delete(true);

    private async Task<SecretStoreTestHost> Start() => await SecretStoreTestHost.Create(await SecretStoreDatabase.Create(postgres, Ct),
        Keys(_keys.FullName, "active", ("active", Key())), Ct);

    private static async Task<IReadOnlyDictionary<string, long>> Write(VaultDirectory vault, Guid id, long expected = 0, string text = "private-alpha")
    {
        using var one = Value(text);
        using var two = Value("private-beta");
        return await vault.PublishAsync("model", "e1", "模型接入", id,
            [new("KEY_2", expected, two), new("KEY_1", expected, one)], "operator", "rotate", Ct);
    }

    private static Action<int> InterruptAt(int point) => count =>
    {
        if (count == point) throw new OperationCanceledException();
    };

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task 首次提交在各阶段中断_跨进程精确查回执_缺失时绝不推测成功(int point)
    {
        var database = await SecretStoreDatabase.Create(postgres, Ct);
        var keys = Keys(_keys.FullName, "master", ("master", Key()));
        var op = Guid.NewGuid();
        await using (var before = await SecretStoreTestHost.Create(database, keys, Ct))
        {
            var vault = before.DirectoryHandle();
            vault.AfterCommit = InterruptAt(point);
            await Assert.ThrowsAsync<OperationCanceledException>(() => Write(vault, op));
            Assert.All(await vault.ListAsync(Ct), k => Assert.Equal(("Pending", 0L), (k.State, k.PublishedVersion)));
            await Expect("SECRET_ACCESS_DENIED", () => Resolve(before.VaultResolver(vault, "platform"), First));
            await Expect("CONFLICT", () => vault.SetReferenceAsync(First, Consumer, "pool", true, Ct));
        }
        await using var host = await SecretStoreTestHost.Create(database, keys, Ct);
        var after = host.DirectoryHandle();
        var recovered = await after.RecoverAsync("e1", op, Ct);
        if (point < 2) Assert.Null(recovered);
        else Assert.Equal(1, recovered!["KEY_1"]);
        Assert.Equal(1, (await Write(after, op))["KEY_2"]);
        Assert.Equal(1, (await Write(after, op))["KEY_1"]);
        Assert.Equal(2, (await host.AdminRowsAsync("SELECT * FROM plugin_kun_config_secrets.operation_receipts", Ct)).Count);
        Assert.Equal(2, (await host.AdminRowsAsync("SELECT * FROM plugin_kun_config_secrets.secret_versions", Ct)).Count);
        await Expect("CONFLICT", () => Write(after, op, 1));
        await Expect("CONFLICT", () => Write(after, Guid.NewGuid(), 0));
        await Expect("SECRET_ACCESS_DENIED", () => Resolve(host.VaultResolver(after, "platform"), First));
        await after.SetReferenceAsync(First, Consumer, "pool", true, Ct);
        Assert.Equal("private-alpha", await Resolve(host.VaultResolver(after, "platform"), First));
        var metadata = await host.AdminRowsAsync("""
            SELECT row_to_json(t)::text FROM plugin_kun_vault.entries t
            UNION ALL SELECT row_to_json(k)::text FROM plugin_kun_vault.keys k
            UNION ALL SELECT row_to_json(o)::text FROM plugin_kun_vault.operations o
            UNION ALL SELECT row_to_json(v)::text FROM plugin_kun_vault.versions v
            UNION ALL SELECT row_to_json(r)::text FROM plugin_kun_config_secrets.operation_receipts r
            UNION ALL SELECT row_to_json(u)::text FROM plugin_kun_vault.uses u
            """, Ct);
        Assert.DoesNotContain("private-alpha", string.Join("\n", metadata.Select(r => r[0]).Concat(host.Logs)), StringComparison.Ordinal);
        Assert.DoesNotContain("private-beta", Encoding.UTF8.GetString(await host.DumpAsync(Ct)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task 缺回执重试必须是同一批输入_不能拼接新旧密钥或更换经办人_发布后清除校验值()
    {
        await using var host = await Start();
        var vault = host.DirectoryHandle();
        var id = Guid.NewGuid();
        vault.AfterCommit = InterruptAt(1);
        await Assert.ThrowsAsync<OperationCanceledException>(() => Write(vault, id));
        vault.AfterCommit = null;
        using var first = Value("private-alpha");
        using var next = Value("another-beta");
        using var second = Value("private-beta");
        await Expect("CONFLICT", () => Write(vault, id, 0, "another-alpha"));
        await Expect("CONFLICT", () => vault.PublishAsync("model", "e1", "模型接入", id,
            [new("KEY_1", 0, first), new("KEY_2", 0, next)], "operator", "rotate", Ct));
        await Expect("CONFLICT", () => vault.PublishAsync("model", "e1", "模型接入", id,
            [new("KEY_1", 0, first), new("KEY_2", 0, second)], "other", "rotate", Ct));
        Assert.Single(await host.AdminRowsAsync("SELECT * FROM plugin_kun_config_secrets.operation_receipts", Ct));
        Assert.Null(await vault.RecoverAsync("e1", id, Ct));
        Assert.Single(await host.AdminRowsAsync("SELECT 1 FROM plugin_kun_vault.entries WHERE proof_id IS NOT NULL AND proof IS NOT NULL", Ct));
        var values = await vault.PublishAsync("model", "e1", "模型接入", id,
            [new("KEY_1", 0, first), new("KEY_2", 0, second)], "operator", "rotate", Ct);
        Assert.Equal(1, values["KEY_2"]);
        Assert.Empty(await host.AdminRowsAsync("SELECT 1 FROM plugin_kun_vault.entries WHERE proof_id IS NOT NULL OR proof IS NOT NULL", Ct));
        await vault.SetReferenceAsync(Second, Consumer, "pool", true, Ct);
        Assert.Equal("private-beta", await Resolve(host.VaultResolver(vault, "platform"), Second));
    }

    [Fact]
    public async Task 未发布版本不可见_交接最多一天_只保留上一版_重复轮换不增版()
    {
        await using var host = await Start();
        var vault = host.DirectoryHandle();
        await Write(vault, Guid.NewGuid());
        await vault.SetReferenceAsync(First, Consumer, "model", true, Ct);
        await vault.SetReferenceAsync(Second, Consumer, "model", true, Ct);
        var resolver = host.VaultResolver(vault, "platform");
        var rotation = Guid.NewGuid();
        vault.AfterCommit = InterruptAt(1);
        await Assert.ThrowsAsync<OperationCanceledException>(() => Write(vault, rotation, 1, "rotated-alpha"));
        Assert.Equal("private-alpha", await Resolve(resolver, First));
        Assert.Equal("private-beta", await Resolve(resolver, Second));
        await Expect("SECRET_ACCESS_DENIED", async () => await resolver.ResolveVersionAsync(First, 2, Ct));
        await Expect("CONFLICT", () => Write(vault, Guid.NewGuid(), 1));
        vault.AfterCommit = null;
        await Task.WhenAll(Write(vault, rotation, 1, "rotated-alpha"), Write(vault, rotation, 1, "rotated-alpha"));
        Assert.Equal("rotated-alpha", await Resolve(resolver, First));
        using (var old = await resolver.ResolveVersionAsync(First, 1, Ct)) Assert.Equal("private-alpha", old.RevealUtf8());
        Assert.Empty(await host.AdminRowsAsync("SELECT * FROM plugin_kun_config_secrets.secret_versions WHERE previous_until > clock_timestamp() + interval '24 hours'", Ct));
        await host.AdminAsync("UPDATE plugin_kun_config_secrets.secret_versions SET previous_until=now()-interval '1 second' WHERE state='previous'", Ct);
        await Expect("SECRET_NOT_FOUND", async () => await resolver.ResolveVersionAsync(First, 1, Ct));
        await Write(vault, Guid.NewGuid(), 2, "third");
        await Expect("SECRET_ACCESS_DENIED", async () => await resolver.ResolveVersionAsync(First, 1, Ct));
        Assert.Equal(2, (await Write(vault, rotation, 1))["KEY_1"]);
        Assert.All(await vault.ListAsync(Ct), k => Assert.Equal(3, k.PublishedVersion));
    }

    [Fact]
    public async Task 引用与删除互斥_删除中断只续清理_同名新建不能复用旧地址()
    {
        await using var host = await Start();
        var vault = host.DirectoryHandle();
        await Write(vault, Guid.NewGuid());
        await vault.SetReferenceAsync(First, Consumer, "slot", true, Ct);
        await Expect("CONFLICT", () => vault.DeleteAsync("e1", Guid.NewGuid(), "admin", "cleanup", Ct));
        await vault.SetReferenceAsync(First, Consumer, "slot", false, Ct);
        var deletion = Guid.NewGuid();
        vault.AfterCommit = InterruptAt(1);
        await Assert.ThrowsAsync<OperationCanceledException>(() => vault.DeleteAsync("e1", deletion, "admin", "cleanup", Ct));
        await Expect("CONFLICT", () => vault.SetReferenceAsync(Second, Consumer, "new", true, Ct));
        Assert.All(await vault.ListAsync(Ct), k => Assert.Equal("Deleting", k.State));
        Assert.Single(await host.AdminRowsAsync("SELECT * FROM plugin_kun_config_secrets.secret_versions", Ct));
        var restarted = host.DirectoryHandle();
        Assert.NotNull(await restarted.RecoverAsync("e1", deletion, Ct));
        await restarted.DeleteAsync("e1", deletion, "admin", "cleanup", Ct);
        Assert.Empty(await restarted.ListAsync(Ct));
        Assert.Empty(await host.AdminRowsAsync("SELECT * FROM plugin_kun_config_secrets.secret_versions", Ct));
        await Expect("CONFLICT", () => Write(restarted, Guid.NewGuid()));
        using var fresh = Value("new");
        await restarted.PublishAsync("model", "e2", "模型接入", Guid.NewGuid(), [new("KEY_1", 0, fresh)], "admin", "new", Ct);
        Assert.Equal("e2", Assert.Single(await restarted.ListAsync(Ct)).EntryId);
        await Expect("SECRET_ACCESS_DENIED", () => Resolve(host.VaultResolver(restarted, "platform"), First));
    }

    [Fact]
    public async Task 新增引用与删除真实并发_只允许一方成功()
    {
        await using var host = await Start();
        var vault = host.DirectoryHandle();
        await Write(vault, Guid.NewGuid());
        async Task<bool> Attempt(Func<Task> action)
        {
            try { await action(); return true; }
            catch (ErrorException e) when (e.Error.Code == PlatformErrors.Conflict) { return false; }
        }
        var result = await Task.WhenAll(Attempt(() => vault.DeleteAsync("e1", Guid.NewGuid(), "admin", "cleanup", Ct)),
            Attempt(() => host.DirectoryHandle().SetReferenceAsync(First, Consumer, "slot", true, Ct)));
        Assert.NotEqual(result[0], result[1]);
        Assert.Empty(await host.AdminRowsAsync("""
            SELECT FROM plugin_kun_vault.bindings b JOIN plugin_kun_vault.entries e ON e.entry_id=b.entry_id
            WHERE e.state IN ('Deleting','Deleted')
            """, Ct));
    }

    [Fact]
    public async Task 租户相对地址不跨域_审批和绑定缺一不可_成员令牌不可读_目录登录不能读密文()
    {
        await using var host = await Start();
        var vault = host.DirectoryHandle();
        var op = Guid.NewGuid();
        await Write(vault, op);
        await vault.SetReferenceAsync(First, Consumer, "platform", true, Ct);
        using var data = Value("member");
        await Expect("SECRET_ACCESS_DENIED", async () => await host.Platform.WriteAsync(First, data, Ct));
        foreach (var id in new[] { TenantA, TenantB })
        {
            using var scope = host.In(id);
            var resolver = host.VaultResolver(vault, "tenant");
            Assert.Empty(await vault.ListAsync(Ct));
            await Expect("SECRET_ACCESS_DENIED", () => Resolve(resolver, Relative));
            await Write(vault, op, 0, id);
            await vault.SetReferenceAsync(Relative, Consumer, "pool", true, Ct);
            Assert.Equal(id, await Resolve(resolver, Relative));
            await Expect("SECRET_ACCESS_DENIED", () => Resolve(resolver, First));
            await Expect("SECRET_ACCESS_DENIED", () => Resolve(host.VaultResolver(vault, "tenant", approved: "vault/model/e2/KEY_1"), Relative));
            await Expect("SECRET_ACCESS_DENIED", () => Resolve(host.VaultResolver(vault, "tenant", privateHost: false), Relative));
            await Expect("SECRET_ACCESS_DENIED", () => Resolve(host.VaultResolver(vault, "tenant", policy: "vault/model/e2/KEY_1"), Relative));
            await host.ForTenant().WriteAsync("secretRef://tenant/connections/member/refresh", data, Ct);
            await Expect("SECRET_ACCESS_DENIED", () => Resolve(resolver, "secretRef://tenant/connections/member/refresh"));
            Assert.Equal(2, (await vault.ListAsync(Ct)).Count);
        }
        using (host.In(TenantA)) Assert.Equal(TenantA, await Resolve(host.VaultResolver(vault, "tenant"), Relative));
        Assert.Equal("private-alpha", await Resolve(host.VaultResolver(vault, "platform"), First));
        await Assert.ThrowsAsync<PostgresException>(() => AdminRowsAsync(host.Database.DirectoryConnection(true),
            "SELECT * FROM plugin_kun_config_secrets.secret_versions", Ct));
        await Assert.ThrowsAsync<PostgresException>(() => AdminRowsAsync(host.Database.PlatformConnection, "SELECT * FROM plugin_kun_vault.keys", Ct));
    }

    [Fact]
    public async Task 非规范路径_复合值与业务配置不进目录()
    {
        await using var host = await Start();
        var vault = host.DirectoryHandle();
        foreach (var suffix in new[] { "model/e1", "model/e1/K/x", "model/../K", "model/e1/K#x", "model/e1/K?x", "model/e1/%4B", "model/e1/", "model/e1/" + new string('X', 512) })
            await Expect("SECRET_REFERENCE_INVALID", () => vault.SetReferenceAsync("secretRef://platform/vault/" + suffix, Consumer, "slot", true, Ct));
        using var plain = Value("value");
        using var compound = Value("{\"key\":\"test\"}");
        foreach (var key in new[] { "AppId", "BaseUrl", "ManagementBaseUrl", "SMTP_HOST" })
            await Expect("INPUT_INVALID", () => vault.PublishAsync("model", "e1", "标题", Guid.NewGuid(), [new(key, 0, plain)], "operator", "reason", Ct));
        await Expect("INPUT_INVALID", () => vault.PublishAsync("model", "e1", "标题", Guid.NewGuid(), [new("KEY", 0, compound)], "operator", "reason", Ct));
        Assert.Empty(await vault.ListAsync(Ct));
    }
}
