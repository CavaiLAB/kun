using System.Data;
using System.Security.Cryptography;
using System.Text;
using Kun.Errors;
using Kun.Testing.Containers;
using Npgsql;
using static Kun.Configuration.Secrets.IntegrationTests.SecretStoreTestHost;

namespace Kun.Configuration.Secrets.IntegrationTests;

// 真实 PostgreSQL 16、真实 NativeData 受限登录与 RLS、真实原生审计链。
public sealed class EncryptedSecretStoreTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IDisposable
{
    private const string Table = SecretStoreStorage.Schema + "." + SecretStoreStorage.Table;
    private readonly string _keys = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "kun-secret-keys-" + Guid.NewGuid().ToString("N"))).FullName;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task 写读删与轮换_两个租户互不可见_回执与解析都不出明文()
    {
        await using var host = await SecretStoreTestHost.Create(await SecretStoreDatabase.Create(postgres, Ct), Keys(_keys, "k1", ("k1", Key())), Ct);
        using (host.In(TenantA))
        {
            var store = host.ForTenant();
            var written = await store.WriteAsync("secretRef://tenant/db/token", Value("synthetic-a-1"), Ct);
            Assert.Equal(new SecretVersion($"secretRef://tenant/{TenantA}/db/token", 1), written);
            Assert.Equal("synthetic-a-1", await Resolve(host.Resolver(), "secretRef://tenant/db/token"));
            Assert.Equal("synthetic-a-1", await Resolve(host.Resolver(), $"secretRef://tenant/{TenantA}/db/token"));
            await Expect("CONFLICT", async () => await store.WriteAsync($"secretRef://tenant/{TenantA}/db/token", Value("synthetic-a-x"), Ct));
            Assert.Equal(2, (await store.RotateAsync("secretRef://tenant/db/token", Value("synthetic-a-2"), 1, Ct)).Version);
            await Expect("CONFLICT", async () => await store.RotateAsync("secretRef://tenant/db/token", Value("synthetic-a-x"), 1, Ct));
            Assert.Equal(3, (await store.RotateAsync("secretRef://tenant/db/token", Value("synthetic-a-3"), cancellationToken: Ct)).Version);
            Assert.Equal("synthetic-a-3", await Resolve(host.Resolver(), "secretRef://tenant/db/token"));
            // 组件经 ctx.ResolveSecretAsync 在使用点解析，走同一套声明与审批。
            using (var value = await host.TenantConsumer(TenantA).ResolveSecretAsync("secretRef://tenant/db/token", Ct)) Assert.Equal("synthetic-a-3", value.RevealUtf8());
            await Expect("SECRET_NOT_FOUND", async () => await store.RotateAsync("secretRef://tenant/db/missing", Value("synthetic-a-x"), cancellationToken: Ct));
            await Expect("SECRET_ACCESS_DENIED", async () => await host.Resolver().ResolveAsync("secretRef://tenant/other/token", Ct));
        }
        // 轮换不留旧版本：每个引用只有当前一行。
        var rows = await host.AdminRowsAsync($"SELECT version, state FROM {Table} WHERE tenant_id = '{TenantA}' ORDER BY version", Ct);
        Assert.Equal(new[] { (3L, "current") }, rows.Select(row => ((long)row[0]!, (string)row[1]!)));

        using (host.In(TenantB))
        {
            await Expect("SECRET_NOT_FOUND", async () => await host.Resolver().ResolveAsync("secretRef://tenant/db/token", Ct));
            await Expect("SECRET_ACCESS_DENIED", async () => await host.Resolver().ResolveAsync($"secretRef://tenant/{TenantA}/db/token", Ct));
            await Expect("SECRET_ACCESS_DENIED", async () => await host.ForTenant().DeleteAsync($"secretRef://tenant/{TenantA}/db/token", Ct));
            Assert.Equal(1, (await host.ForTenant().WriteAsync("secretRef://tenant/db/token", Value("synthetic-b-1"), Ct)).Version);
            Assert.Equal("synthetic-b-1", await Resolve(host.Resolver(), "secretRef://tenant/db/token"));
            // 受限的租户登录在 RLS 下只看得见本租户的行。
            await using var session = await host.Data.OpenTenantAsync("secrets_tenant", Ct);
            await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, Ct);
            await using var count = session.Connection.CreateCommand();
            count.CommandText = $"SELECT count(*), count(*) FILTER (WHERE tenant_id = '{TenantB}') FROM {Table}"; count.Transaction = session.Transaction;
            await using var reader = await count.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));
            Assert.Equal((1L, 1L), (reader.GetInt64(0), reader.GetInt64(1)));
        }

        Assert.Equal(1, (await host.Platform.WriteAsync("secretRef://platform/models/key", Value("synthetic-platform"), Ct)).Version);
        Assert.Equal(1, (await host.Platform.WriteAsync("secretRef://dev/app/token", Value("synthetic-dev"), Ct)).Version);
        Assert.Equal("synthetic-platform", await Resolve(host.Resolvers.ForHost(Consumer), "secretRef://platform/models/key"));
        Assert.Equal("synthetic-dev", await Resolve(host.Resolvers.ForHost(Consumer), "secretRef://dev/app/token"));
        using (host.In(TenantA))
        {
            Assert.Equal("synthetic-a-3", await Resolve(host.Resolver(), "secretRef://tenant/db/token"));
            await Expect("SECRET_ACCESS_DENIED", async () => await host.Resolver().ResolveAsync("secretRef://platform/models/key", Ct));
            Assert.True(await host.ForTenant().DeleteAsync("secretRef://tenant/db/token", Ct));
            Assert.False(await host.ForTenant().DeleteAsync("secretRef://tenant/db/token", Ct));
            await Expect("SECRET_NOT_FOUND", async () => await host.Resolver().ResolveAsync("secretRef://tenant/db/token", Ct));
        }
        Assert.Empty(await host.AdminRowsAsync($"SELECT 1 FROM {Table} WHERE tenant_id = '{TenantA}'", Ct));
        Assert.Single(await host.AdminRowsAsync($"SELECT 1 FROM {Table} WHERE tenant_id = '{TenantB}'", Ct));
        Assert.Equal(2, (await host.AdminRowsAsync($"SELECT 1 FROM {Table} WHERE tenant_id IS NULL", Ct)).Count);
    }

    [Fact]
    public async Task 库被拿走而主密钥不在时读不出明文_换上下文或改记录都解不开()
    {
        var masterKey = Key();
        await using var host = await SecretStoreTestHost.Create(await SecretStoreDatabase.Create(postgres, Ct), Keys(_keys, "k1", ("k1", masterKey)), Ct);
        await host.Platform.WriteAsync("secretRef://platform/models/key", Value("synthetic-platform-value"), Ct);
        using (host.In(TenantA))
        {
            await host.ForTenant().WriteAsync("secretRef://tenant/db/token", Value("synthetic-tenant-value"), Ct);
            await host.ForTenant().WriteAsync("secretRef://tenant/db/second", Value("synthetic-second-value"), Ct);
        }
        // 整库导出：值、主密钥都不在里面；每条记录只有包裹过的数据密钥。
        var dump = await host.DumpAsync(Ct);
        foreach (var secret in new[] { "synthetic-platform-value", "synthetic-tenant-value", "synthetic-second-value" })
            Assert.Equal(-1, dump.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)));
        Assert.Equal(-1, dump.AsSpan().IndexOf(masterKey.AsSpan(0, 16)));
        Assert.Equal(-1, dump.AsSpan().IndexOf(Encoding.ASCII.GetBytes(Convert.ToBase64String(masterKey))));
        var stored = await host.AdminRowsAsync($"SELECT algorithm, key_id, length(wrapped_key), length(nonce), length(ciphertext) FROM {Table} WHERE path = 'db/token'", Ct);
        Assert.Equal(("aes-256-gcm", "k1", 2 + 11 + 32 + 12 + 32 + 16, 12, "synthetic-tenant-value".Length + 16),
            ((string)stored[0][0]!, (string)stored[0][1]!, (int)stored[0][2]!, (int)stored[0][3]!, (int)stored[0][4]!));

        var where = $"tenant_id = '{TenantA}' AND path = 'db/token'";
        var tampering = new (string Change, string Undo, string Tenant, string Reference, string Code)[]
        {
            ($"UPDATE {Table} SET ciphertext = set_byte(ciphertext, 0, get_byte(ciphertext, 0) # 1) WHERE {where}",
             $"UPDATE {Table} SET ciphertext = set_byte(ciphertext, 0, get_byte(ciphertext, 0) # 1) WHERE {where}", TenantA, "secretRef://tenant/db/token", "SECRET_INTEGRITY_FAILED"),
            ($"UPDATE {Table} SET wrapped_key = set_byte(wrapped_key, 20, get_byte(wrapped_key, 20) # 1) WHERE {where}",
             $"UPDATE {Table} SET wrapped_key = set_byte(wrapped_key, 20, get_byte(wrapped_key, 20) # 1) WHERE {where}", TenantA, "secretRef://tenant/db/token", "SECRET_INTEGRITY_FAILED"),
            // 包裹的格式字节改成不认识的值。
            ($"UPDATE {Table} SET wrapped_key = set_byte(wrapped_key, 0, 2) WHERE {where}",
             $"UPDATE {Table} SET wrapped_key = set_byte(wrapped_key, 0, 1) WHERE {where}", TenantA, "secretRef://tenant/db/token", "SECRET_INTEGRITY_FAILED"),
            ($"UPDATE {Table} SET nonce = set_byte(nonce, 0, get_byte(nonce, 0) # 1) WHERE {where}",
             $"UPDATE {Table} SET nonce = set_byte(nonce, 0, get_byte(nonce, 0) # 1) WHERE {where}", TenantA, "secretRef://tenant/db/token", "SECRET_INTEGRITY_FAILED"),
            ($"UPDATE {Table} SET version = 7 WHERE {where}", $"UPDATE {Table} SET version = 1 WHERE {where}", TenantA, "secretRef://tenant/db/token", "SECRET_INTEGRITY_FAILED"),
            // 整行搬到别的租户、别的路径：密文绑定的上下文变了，解不开。
            ($"UPDATE {Table} SET tenant_id = '{TenantB}' WHERE {where}", $"UPDATE {Table} SET tenant_id = '{TenantA}' WHERE tenant_id = '{TenantB}' AND path = 'db/token'",
             TenantB, "secretRef://tenant/db/token", "SECRET_INTEGRITY_FAILED"),
            ($"UPDATE {Table} SET path = 'db/moved' WHERE {where}", $"UPDATE {Table} SET path = 'db/token' WHERE tenant_id = '{TenantA}' AND path = 'db/moved'",
             TenantA, "secretRef://tenant/db/moved", "SECRET_INTEGRITY_FAILED"),
            // 把另一把密钥的密文与包裹抄过来：同一租户里也换不了值。
            ($"UPDATE {Table} t SET (wrapped_key, nonce, ciphertext) = (s.wrapped_key, s.nonce, s.ciphertext) FROM {Table} s WHERE t.tenant_id = '{TenantA}' AND t.path = 'db/token' AND s.path = 'db/second'",
             "", TenantA, "secretRef://tenant/db/token", "SECRET_INTEGRITY_FAILED"),
            ($"UPDATE {Table} SET algorithm = 'sm4-gcm' WHERE tenant_id IS NULL", $"UPDATE {Table} SET algorithm = 'aes-256-gcm' WHERE tenant_id IS NULL",
             "", "secretRef://platform/models/key", "SECRET_UNAVAILABLE"),
            ($"UPDATE {Table} SET key_id = 'k9' WHERE tenant_id IS NULL", $"UPDATE {Table} SET key_id = 'k1' WHERE tenant_id IS NULL",
             "", "secretRef://platform/models/key", "SECRET_UNAVAILABLE"),
        };
        foreach (var (change, undo, tenant, reference, code) in tampering)
        {
            Assert.Equal(1, await host.AdminAsync(change, Ct));
            using (tenant.Length == 0 ? null : host.In(tenant))
            {
                var resolver = tenant.Length == 0 ? host.Resolvers.ForHost(Consumer) : host.Resolver();
                var error = await Assert.ThrowsAsync<ErrorException>(async () => await resolver.ResolveAsync(reference, Ct));
                Assert.Equal(code, error.Error.Code.Code);
                Assert.DoesNotContain("synthetic", error.ToString(), StringComparison.Ordinal);
            }
            if (undo.Length > 0) Assert.Equal(1, await host.AdminAsync(undo, Ct));
        }
        using (host.In(TenantA))
        {
            await Expect("SECRET_INTEGRITY_FAILED", async () => await host.Resolver().ResolveAsync("secretRef://tenant/db/token", Ct));
            Assert.Equal("synthetic-second-value", await Resolve(host.Resolver(), "secretRef://tenant/db/second"));
        }
        Assert.Equal("synthetic-platform-value", await Resolve(host.Resolvers.ForHost(Consumer), "secretRef://platform/models/key"));
    }

    [Fact]
    public async Task 主密钥不对缺失或文件没了时的失败方式_换主密钥后重新包裹()
    {
        var database = await SecretStoreDatabase.Create(postgres, Ct);
        var first = Key();
        await using (var host = await SecretStoreTestHost.Create(database, Keys(_keys, "k1", ("k1", first)), Ct))
        {
            await host.Platform.WriteAsync("secretRef://platform/models/key", Value("synthetic-platform"), Ct);
            await host.Platform.RotateAsync("secretRef://platform/models/key", Value("synthetic-platform-2"), 1, Ct);
            using (host.In(TenantA)) await host.ForTenant().WriteAsync("secretRef://tenant/db/token", Value("synthetic-tenant"), Ct);
        }
        // 重新装配时先核查持久登记的编号，即使第一次写新引用也不能另开一套主密钥。
        await Expect("SECRET_UNAVAILABLE", async () =>
        {
            await using var wrong = await SecretStoreTestHost.Create(database, Keys(_keys, "k1", ("k1", Key())), Ct);
        });
        // 记录用的主密钥编号没有配置：报不可用，运维把旧主密钥补回来就能读。
        var second = Key();
        await using (var missing = await SecretStoreTestHost.Create(database, Keys(_keys, "k2", ("k2", second)), Ct))
        {
            await Expect("SECRET_UNAVAILABLE", async () => await missing.Resolvers.ForHost(Consumer).ResolveAsync("secretRef://platform/models/key", Ct));
            Assert.Equal(1, (await missing.Platform.WriteAsync("secretRef://platform/models/new", Value("synthetic-new"), Ct)).Version);
        }
        // 主密钥文件在运行中被删：写入失败，库里不多一行。
        var vanishing = Keys(_keys, "k1", ("k1", first));
        await using (var host = await SecretStoreTestHost.Create(database, vanishing, Ct))
        {
            foreach (var file in Directory.GetFiles(_keys)) File.Delete(file);
            await Expect("SECRET_UNAVAILABLE", async () => await host.Platform.WriteAsync("secretRef://platform/models/other", Value("synthetic-other"), Ct));
            Assert.Empty(await host.AdminRowsAsync($"SELECT 1 FROM {Table} WHERE path = 'models/other'", Ct));
        }
        // 换主密钥：k2 作当前、k1 留着；旧记录照读，新写入用 k2；重新包裹以后只留 k2 也全能读。
        await using (var rotating = await SecretStoreTestHost.Create(database, Keys(_keys, "k2", ("k1", first), ("k2", second)), Ct))
        {
            Assert.Equal("synthetic-platform-2", await Resolve(rotating.Resolvers.ForHost(Consumer), "secretRef://platform/models/key"));
            Assert.Equal(new SecretRewrapResult(1, 0), await rotating.Store.RewrapAsync("qian.host", cancellationToken: Ct));
            Assert.Equal(new SecretRewrapResult(0, 0), await rotating.Store.RewrapAsync("qian.host", cancellationToken: Ct));
            using (rotating.In(TenantA)) Assert.Equal(new SecretRewrapResult(1, 0), await rotating.Store.RewrapAsync("qian.host", rotating.Tenant, Ct));
            using (rotating.In(TenantA))
            {
                var entries = await rotating.Audit.ReadAsync(0, 100, cancellationToken: Ct);
                var rewrap = Assert.Single(entries, entry => entry.Record.CapabilityId == ConfigEvents.SecretRewrapCapabilityId);
                Assert.Equal(("rewrapped", "qian.host"), (rewrap.Record.Result, rewrap.Record.ActorId));
            }
        }
        Assert.Empty(await SecretStoreTestHost.AdminRowsAsync(database.Admin, $"SELECT key_id FROM {Table} WHERE key_id <> 'k2'", Ct));
        await using (var after = await SecretStoreTestHost.Create(database, Keys(_keys, "k2", ("k2", second)), Ct))
        {
            Assert.Equal("synthetic-platform-2", await Resolve(after.Resolvers.ForHost(Consumer), "secretRef://platform/models/key"));
            Assert.Equal("synthetic-new", await Resolve(after.Resolvers.ForHost(Consumer), "secretRef://platform/models/new"));
            using (after.In(TenantA)) Assert.Equal("synthetic-tenant", await Resolve(after.Resolver(), "secretRef://tenant/db/token"));
        }
    }

    [Fact]
    public async Task 同一编号的主密钥文件被改了内容时解析写入轮换都报不可用且库里不多行_改回去照旧能读()
    {
        var key = Key();
        await using var host = await SecretStoreTestHost.Create(await SecretStoreDatabase.Create(postgres, Ct), Keys(_keys, "k1", ("k1", key)), Ct);
        await host.Platform.WriteAsync("secretRef://platform/models/key", Value("synthetic-before"), Ct);
        // 运维直接改了同一个编号的内容：不拿新内容包裹，也不拿它去解旧行，免得悄悄分成两套主密钥。
        var file = Assert.Single(Directory.GetFiles(_keys, "k1-*.key"));
        WriteKey(file, Key());
        await Expect("SECRET_UNAVAILABLE", async () => await host.Resolvers.ForHost(Consumer).ResolveAsync("secretRef://platform/models/key", Ct));
        await Expect("SECRET_UNAVAILABLE", async () => await host.Platform.WriteAsync("secretRef://platform/models/other", Value("synthetic-during"), Ct));
        await Expect("SECRET_UNAVAILABLE", async () => await host.Platform.RotateAsync("secretRef://platform/models/key", Value("synthetic-during"), cancellationToken: Ct));
        var rows = await host.AdminRowsAsync($"SELECT path, version, key_id FROM {Table}", Ct);
        var row = Assert.Single(rows);
        Assert.Equal(("models/key", 1L, "k1"), ((string)row[0]!, (long)row[1]!, (string)row[2]!));
        WriteKey(file, key);
        Assert.Equal("synthetic-before", await Resolve(host.Resolvers.ForHost(Consumer), "secretRef://platform/models/key"));
    }

    [Fact]
    public async Task 重新包裹遇到坏行记失败审计后跳过_其余换成新编号_核对口按编号数整张表且只认能绕过行级安全的连接()
    {
        var database = await SecretStoreDatabase.Create(postgres, Ct);
        var first = Key(); var second = Key();
        await using (var host = await SecretStoreTestHost.Create(database, Keys(_keys, "k1", ("k1", first)), Ct))
        {
            await host.Platform.WriteAsync("secretRef://platform/models/good", Value("synthetic-good"), Ct);
            await host.Platform.WriteAsync("secretRef://platform/models/bad", Value("synthetic-bad"), Ct);
            using (host.In(TenantA)) await host.ForTenant().WriteAsync("secretRef://tenant/db/token", Value("synthetic-tenant"), Ct);
        }
        // 改坏一条平台引用的包裹（密文那一段）。
        Assert.Equal(1, await AdminAsync(database.Admin, $"UPDATE {Table} SET wrapped_key = set_byte(wrapped_key, 60, get_byte(wrapped_key, 60) # 1) WHERE path = 'models/bad'", Ct));
        await using (var rotating = await SecretStoreTestHost.Create(database, Keys(_keys, "k2", ("k1", first), ("k2", second)), Ct))
        {
            Assert.Equal(new SecretRewrapResult(1, 1), await rotating.Store.RewrapAsync("qian.host", cancellationToken: Ct));
            // 坏的那把还在旧编号上；重跑只失败它一把，不会卡住别的。
            Assert.Equal(new SecretRewrapResult(0, 1), await rotating.Store.RewrapAsync("qian.host", cancellationToken: Ct));
            var platform = await rotating.Audit.ReadPlatformAsync(rotating.Owner, 0, 100, cancellationToken: Ct);
            var rewraps = platform.Where(entry => entry.Record.CapabilityId == ConfigEvents.SecretRewrapCapabilityId)
                .Select(entry => (entry.Record.Payload.GetProperty("reference").GetString(), entry.Record.Result)).ToArray();
            Assert.Equal(new (string?, string)[] { ("secretRef://platform/models/bad", "SECRET_INTEGRITY_FAILED"), ("secretRef://platform/models/good", "rewrapped"),
                ("secretRef://platform/models/bad", "SECRET_INTEGRITY_FAILED") }, rewraps);
            Assert.Equal("synthetic-good", await Resolve(rotating.Resolvers.ForHost(Consumer), "secretRef://platform/models/good"));
        }
        var keys = await SecretStoreTestHost.AdminRowsAsync(database.Admin, $"SELECT path, key_id FROM {Table} ORDER BY path", Ct);
        Assert.Equal(new[] { ("db/token", "k1"), ("models/bad", "k1"), ("models/good", "k2") }, keys.Select(row => ((string)row[0]!, (string)row[1]!)));

        // 核对口：迁移连接（这里是超级用户）跨租户按编号数整张表；受限登录与普通应用角色绕不过行级安全，直接报错，不返回 0。
        await using (var admin = new NpgsqlConnection(database.Admin))
        {
            await admin.OpenAsync(Ct);
            var counts = await SecretStoreStorage.CountRowsByKeyIdAsync(admin, Ct);
            Assert.Equal(new Dictionary<string, long> { ["k1"] = 2, ["k2"] = 1 }, counts);
        }
        foreach (var restricted in new[] { database.TenantConnection, database.PlatformConnection, postgres.AppConnectionString })
        {
            await using var connection = new NpgsqlConnection(restricted);
            await connection.OpenAsync(Ct);
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await SecretStoreStorage.CountRowsByKeyIdAsync(connection, Ct));
        }
        // 两个登录只能改 key_id 与 wrapped_key 两列（重新包裹用），state 与密文都不能改。
        var privileges = await SecretStoreTestHost.AdminRowsAsync(database.Admin,
            $"SELECT has_column_privilege('{database.TenantRole}', '{Table}', 'state', 'UPDATE'), has_column_privilege('{database.PlatformRole}', '{Table}', 'state', 'UPDATE'), " +
            $"has_column_privilege('{database.TenantRole}', '{Table}', 'ciphertext', 'UPDATE'), has_column_privilege('{database.TenantRole}', '{Table}', 'key_id', 'UPDATE'), " +
            $"has_column_privilege('{database.PlatformRole}', '{Table}', 'wrapped_key', 'UPDATE')", Ct);
        Assert.Equal(new object?[] { false, false, false, true, true }, Assert.Single(privileges));
    }

    [Fact]
    public async Task 删除后重建继续计数_保存过的版本不能重新写入()
    {
        var database = await SecretStoreDatabase.Create(postgres, Ct);
        await using var host = await SecretStoreTestHost.Create(database, Keys(_keys, "v1", ("v1", Key())), Ct);
        const string reference = "secretRef://platform/models/test";
        using var value = new SecretValue(Key());
        Assert.Equal(1, (await host.Platform.WriteAsync(reference, value, Ct)).Version);
        await using var connection = new NpgsqlConnection(database.PlatformConnection);
        await connection.OpenAsync(Ct);
        await using var snapshot = new NpgsqlCommand($"CREATE TEMP TABLE saved AS SELECT * FROM {Table}", connection);
        await snapshot.ExecuteNonQueryAsync(Ct);
        await using var skipped = new NpgsqlCommand($"INSERT INTO {Table} SELECT * FROM saved ON CONFLICT DO NOTHING", connection);
        Assert.Equal(0, await skipped.ExecuteNonQueryAsync(Ct));
        using (var still = await host.Resolvers.ForHost(Consumer).ResolveAsync(reference, Ct))
            Assert.True(still.Bytes.Span.SequenceEqual(value.Bytes.Span));
        Assert.True(await host.Platform.DeleteAsync(reference, Ct));
        await using var stale = new NpgsqlCommand($"INSERT INTO {Table} SELECT * FROM saved", connection);
        Assert.Equal("23514", (await Assert.ThrowsAsync<PostgresException>(() => stale.ExecuteNonQueryAsync(Ct))).SqlState);
        Assert.Equal(2, (await host.Platform.WriteAsync(reference, value, Ct)).Version);
        // 同一语句内插入两版，行后触发器不能把仍待提升的兄弟行删掉。此处只检查元数据推进。
        const string columns = "id,tenant_id,scope,path,version,state,algorithm,key_id,wrapped_key,nonce,ciphertext,envelope_format";
        await using var batch = new NpgsqlCommand($"INSERT INTO {Table} ({columns}) " +
            "SELECT gen_random_uuid(),tenant_id,scope,path,v,'pending',algorithm,key_id,wrapped_key,nonce,ciphertext,2 " +
            "FROM saved CROSS JOIN generate_series(3,4) v ORDER BY v", connection);
        Assert.Equal(2, await batch.ExecuteNonQueryAsync(Ct));
        var current = await host.AdminRowsAsync($"SELECT v.version FROM {Table} v JOIN {SecretVersionHistory.Heads} h " +
            "ON h.current_id=v.id AND h.version=v.version WHERE v.state='current'", Ct);
        Assert.Equal(4L, Assert.Single(current)[0]);
        foreach (var role in new[] { database.PlatformRole, database.TenantRole })
        {
            var permissions = await host.AdminRowsAsync($"SELECT has_table_privilege('{role}', '{SecretVersionHistory.Heads}', 'UPDATE'), " +
                $"has_table_privilege('{role}', '{SecretMasterKeyRegistration.TableName}', 'INSERT')", Ct);
            Assert.Equal(new object?[] { false, false }, Assert.Single(permissions));
        }
    }

    [Fact]
    public async Task 重新包裹遇到不规范路径只审计占位符_继续处理合法行()
    {
        var database = await SecretStoreDatabase.Create(postgres, Ct);
        var old = Key();
        await using var first = await SecretStoreTestHost.Create(database, Keys(_keys, "v1", ("v1", old)), Ct);
        using var value = new SecretValue(Key());
        await first.Platform.WriteAsync("secretRef://platform/models/first", value, Ct);
        await first.Platform.WriteAsync("secretRef://platform/models/second", value, Ct);
        await first.AdminAsync($"UPDATE {Table} SET path = 'invalid:path' WHERE path = 'models/first'", Ct);
        await using var next = await SecretStoreTestHost.Create(database, Keys(_keys, "v2", ("v1", old), ("v2", Key())), Ct);
        Assert.Equal(new SecretRewrapResult(1, 1), await next.Store.RewrapAsync("qian.host", cancellationToken: Ct));
        var entries = await next.Audit.ReadPlatformAsync(next.Owner, 0, 100, cancellationToken: Ct);
        var failure = Assert.Single(entries, e => e.Record.CapabilityId == ConfigEvents.SecretRewrapCapabilityId &&
            e.Record.Result == SecretErrors.InvalidReference.Code).Record;
        Assert.Equal("[invalid-reference]", failure.Payload.GetProperty("reference").GetString());
        Assert.DoesNotContain("invalid:path", failure.Payload.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task 挂载切换检查既有密文_旧副本失败关闭_切回以后不会读到旧值()
    {
        var database = await SecretStoreDatabase.Create(postgres, Ct);
        var key = Keys(_keys, "v1", ("v1", Key()));
        await using var first = await SecretStoreTestHost.Create(database, key, Ct);
        await using var admin = new NpgsqlConnection(database.Admin);
        await admin.OpenAsync(Ct);
        using var value = new SecretValue(Key());
        const string reference = "secretRef://platform/models/mounted";
        await first.Platform.WriteAsync(reference, value, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SecretStoreStorage.ConfigureMountedReferencesAsync(admin, [reference], Ct));
        Assert.True(await first.Platform.DeleteAsync(reference, Ct));
        await SecretStoreStorage.ConfigureMountedReferencesAsync(admin, [reference], Ct);
        await Expect("SECRET_UNAVAILABLE", async () => await first.Platform.WriteAsync(reference, value, Ct));
        await Expect("SECRET_UNAVAILABLE", async () => await first.Resolvers.ForHost(Consumer).ResolveAsync(reference, Ct));
        await SecretStoreStorage.ConfigureMountedReferencesAsync(admin, [], Ct);
        await Expect("SECRET_NOT_FOUND", async () => await first.Resolvers.ForHost(Consumer).ResolveAsync(reference, Ct));
        Assert.Equal(2, (await first.Platform.WriteAsync(reference, value, Ct)).Version);
    }

    [Fact]
    public async Task 挂载与可写库装配后平台与租户错配都脱敏拒绝()
    {
        var database = await SecretStoreDatabase.Create(postgres, Ct);
        var mount = new KubernetesSecretLocation("fixtures", "files", "data");
        var bindings = new SecretBinding[] { new("secretRef://platform/models/mount", mount), new($"secretRef://tenant/{TenantA}/db/mount", mount, TenantA) };
        await using var admin = new NpgsqlConnection(database.Admin);
        await admin.OpenAsync(Ct);
        await SecretStoreStorage.ConfigureMountedReferencesAsync(admin, bindings.Select(b => b.Reference), Ct);
        await using var host = await SecretStoreTestHost.Create(database, Keys(_keys, "v1", ("v1", Key())), Ct, mounted: bindings);
        using (host.In(TenantA))
            await Expect("SECRET_ACCESS_DENIED", async () => await host.Resolvers.ForHost(Consumer).ResolveAsync(bindings[0].Reference, Ct));
        var other = new Kun.MultiTenancy.AsyncLocalTenantContext();
        using (other.BeginScope(Guid.Parse(TenantA)))
        {
            var resolver = host.Resolvers.ForHost(Consumer, other);
            await Expect("SECRET_ACCESS_DENIED", async () => await resolver.ResolveAsync(bindings[1].Reference, Ct));
            await Expect("SECRET_ACCESS_DENIED", async () => await resolver.ResolveVersionAsync(bindings[1].Reference, 1, Ct));
        }
    }

    [Fact]
    public async Task 过渡窗口只有显式上一版本可用_过期与删除都立即失效()
    {
        await using var host = await SecretStoreTestHost.Create(await SecretStoreDatabase.Create(postgres, Ct), Keys(_keys, "v1", ("v1", Key())), Ct);
        const string reference = "secretRef://tenant/db/window";
        using var tenant = host.In(TenantA);
        var store = host.ForTenant();
        var resolver = host.Resolver();
        using var before = new SecretValue(Key());
        using var after = new SecretValue(Key());
        await store.WriteAsync(reference, before, Ct);
        await Expect("INPUT_INVALID", async () => await store.RotateWithGraceAsync(reference, after, TimeSpan.FromDays(2), 1, Ct));
        await store.RotateWithGraceAsync(reference, after, TimeSpan.FromMinutes(3), 1, Ct);
        using (var previous = await resolver.ResolveVersionAsync(reference, 1, Ct)) Assert.True(previous.Bytes.Span.SequenceEqual(before.Bytes.Span));
        using (var current = await resolver.ResolveAsync(reference, Ct)) Assert.True(current.Bytes.Span.SequenceEqual(after.Bytes.Span));
        await host.AdminAsync($"UPDATE {Table} SET previous_until = clock_timestamp() - interval '1 second' WHERE state='previous'", Ct);
        await Expect("SECRET_NOT_FOUND", async () => await resolver.ResolveVersionAsync(reference, 1, Ct));
        await store.RotateWithGraceAsync(reference, before, TimeSpan.FromMinutes(3), 2, Ct);
        await Expect("SECRET_NOT_FOUND", async () => await resolver.ResolveVersionAsync(reference, 1, Ct));
        Assert.True(await store.DeleteAsync(reference, Ct));
        foreach (var version in new long[] { 2, 3 })
            await Expect("SECRET_NOT_FOUND", async () => await resolver.ResolveVersionAsync(reference, version, Ct));
        var entries = await host.Audit.ReadAsync(0, 100, cancellationToken: Ct);
        Assert.Contains(entries, e => e.Record.Payload.TryGetProperty("version", out var v) && v.GetInt64() == 1 && e.Record.Result == "resolved");
    }

    [Fact]
    public async Task 主密钥登记跨重启及清空后仍有效_升级旧库要核过所有租户()
    {
        var database = await SecretStoreDatabase.Create(postgres, Ct);
        var good = Keys(_keys, "enroll", ("enroll", Key()));
        var changed = Keys(_keys, "enroll", ("enroll", Key()));
        await using var host = await SecretStoreTestHost.Create(database, good, Ct);
        using var value = new SecretValue(Key());
        const string reference = "secretRef://tenant/db/check";
        using var tenant = host.In(TenantB);
        await host.ForTenant().WriteAsync(reference, value, Ct);
        await using var admin = new NpgsqlConnection(database.Admin);
        await admin.OpenAsync(Ct);
        // 旧版数据没有主密钥登记行；第一次登记必须能解开另一租户的包裹，失败的登记须回滚。
        await host.AdminAsync($"DELETE FROM {SecretMasterKeyRegistration.TableName}", Ct);
        await Expect("SECRET_INTEGRITY_FAILED", () => SecretStoreStorage.RegisterMasterKeyAsync(admin, changed, Ct));
        Assert.Empty(await host.AdminRowsAsync($"SELECT key_id FROM {SecretMasterKeyRegistration.TableName}", Ct));
        await SecretStoreStorage.RegisterMasterKeyAsync(admin, good, Ct);
        Assert.True(await host.ForTenant().DeleteAsync(reference, Ct));
        await Expect("SECRET_UNAVAILABLE", () => SecretStoreStorage.RegisterMasterKeyAsync(admin, changed, Ct));
        await SecretStoreStorage.RegisterMasterKeyAsync(admin, good, Ct);
        Assert.Equal(2, (await host.ForTenant().WriteAsync(reference, value, Ct)).Version);
    }

    [Fact]
    public async Task 绑定租户与环境租户不一致_写与解析都拒绝且只记实际租户()
    {
        await using var host = await SecretStoreTestHost.Create(await SecretStoreDatabase.Create(postgres, Ct), Keys(_keys, "v1", ("v1", Key())), Ct);
        var other = new Kun.MultiTenancy.AsyncLocalTenantContext();
        using var bound = other.BeginScope(Guid.Parse(TenantB));
        using var scope = host.In(TenantA);
        const string reference = "secretRef://tenant/db/context";
        using var value = new SecretValue(Key());
        await Expect("SECRET_ACCESS_DENIED", async () => await host.Store.ForHost("qian.host", other).WriteAsync(reference, value, Ct));
        await Expect("SECRET_ACCESS_DENIED", async () => await host.Resolvers.ForHost(Consumer, other).ResolveAsync(reference, Ct));
        await Expect("SECRET_ACCESS_DENIED", async () => await host.Store.RewrapAsync("qian.host", other, Ct));
        var entries = await host.Audit.ReadAsync(0, 10, cancellationToken: Ct);
        Assert.Equal(3, entries.Count);
        Assert.All(entries, e =>
        {
            Assert.Equal(TenantA, e.Record.TenantId);
            Assert.Equal("SECRET_ACCESS_DENIED", e.Record.Result);
            Assert.Equal("[tenant-context-mismatch]", e.Record.Payload.GetProperty("reference").GetString());
        });
        using (host.In(TenantB)) Assert.Empty(await host.Audit.ReadAsync(0, 10, cancellationToken: Ct));
    }

    public void Dispose() => Directory.Delete(_keys, true);

    internal static byte[] Key() => RandomNumberGenerator.GetBytes(32);
    internal static SecretValue Value(string value) => new(Encoding.UTF8.GetBytes(value));
    internal static async Task<string> Resolve(ISecretResolver resolver, string reference)
    {
        using var value = await resolver.ResolveAsync(reference, Ct);
        return value.RevealUtf8();
    }
    internal static async Task Expect(string code, Func<Task> action) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<ErrorException>(action)).Error.Code.Code);
}
