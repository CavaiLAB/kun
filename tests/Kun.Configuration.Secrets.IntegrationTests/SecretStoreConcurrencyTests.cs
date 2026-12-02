using System.Collections.Concurrent;
using Kun.Errors;
using Kun.Testing.Containers;
using static Kun.Configuration.Secrets.IntegrationTests.EncryptedSecretStoreTests;
using static Kun.Configuration.Secrets.IntegrationTests.SecretStoreTestHost;

namespace Kun.Configuration.Secrets.IntegrationTests;

// 两个宿主共用一个库（相当于两个副本），并发写入与轮换。
public sealed class SecretStoreConcurrencyTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IDisposable
{
    private const string Table = SecretStoreStorage.Schema + "." + SecretStoreStorage.Table;
    private readonly string _keys = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "kun-secret-keys-" + Guid.NewGuid().ToString("N"))).FullName;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task 两个宿主并发写同一引用只有一个成功_并发轮换版本连续不重不漏_不同引用互不阻塞()
    {
        var database = await SecretStoreDatabase.Create(postgres, Ct);
        var key = Key();
        await using var first = await SecretStoreTestHost.Create(database, Keys(_keys, "k1", ("k1", key)), Ct);
        await using var second = await SecretStoreTestHost.Create(database, Keys(_keys, "k1", ("k1", key)), Ct);
        SecretStoreTestHost Pick(int index) => index % 2 == 0 ? first : second;

        var outcomes = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(Enumerable.Range(0, 16), new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = Ct }, async (index, ct) =>
        {
            var host = Pick(index);
            using var tenant = host.In(TenantA);
            try { await host.ForTenant().WriteAsync("secretRef://tenant/db/token", Value("synthetic-race-" + index), ct); outcomes.Add("written"); }
            catch (ErrorException error) { outcomes.Add(error.Error.Code.Code); }
        });
        Assert.Equal(1, outcomes.Count(item => item == "written"));
        Assert.Equal(15, outcomes.Count(item => item == "CONFLICT"));

        var versions = new ConcurrentDictionary<long, string>();
        await Parallel.ForEachAsync(Enumerable.Range(0, 24), new ParallelOptions { MaxDegreeOfParallelism = 12, CancellationToken = Ct }, async (index, ct) =>
        {
            var host = Pick(index);
            using var tenant = host.In(TenantA);
            var value = "synthetic-rotation-" + index;
            var receipt = await host.ForTenant().RotateAsync("secretRef://tenant/db/token", Value(value), cancellationToken: ct);
            Assert.True(versions.TryAdd(receipt.Version, value));
        });
        Assert.Equal(Enumerable.Range(2, 24).Select(item => (long)item), versions.Keys.Order());
        using (first.In(TenantA)) Assert.Equal(versions[25], await Resolve(first.Resolver(), "secretRef://tenant/db/token"));
        using (second.In(TenantA)) Assert.Equal(versions[25], await Resolve(second.Resolver(), "secretRef://tenant/db/token"));
        var rows = await first.AdminRowsAsync($"SELECT version, state FROM {Table} WHERE path = 'db/token' ORDER BY version", Ct);
        Assert.Equal(new[] { (24L, "previous"), (25L, "current") }, rows.Select(row => ((long)row[0]!, (string)row[1]!)));

        await Parallel.ForEachAsync(Enumerable.Range(0, 20), new ParallelOptions { MaxDegreeOfParallelism = 10, CancellationToken = Ct }, async (index, ct) =>
        {
            var host = Pick(index);
            using var tenant = host.In(TenantA);
            Assert.Equal(1, (await host.ForTenant().WriteAsync("secretRef://tenant/db/item-" + index, Value("synthetic-item-" + index), ct)).Version);
        });
        using (first.In(TenantA))
        {
            for (var index = 0; index < 20; index++) Assert.Equal("synthetic-item-" + index, await Resolve(first.Resolver(), "secretRef://tenant/db/item-" + index));
            // 两个宿主并发追加的审计链仍然完整：1 次写入成功、15 次冲突、24 次轮换、20 次写入与随后的解析。
            var entries = await first.Audit.ReadAsync(0, 1000, cancellationToken: Ct);
            Assert.Equal(1 + 15 + 24 + 20 + 2 + 20, entries.Count);
            Assert.True((await first.Audit.VerifyAsync(Ct)).Valid);
        }
    }

    public void Dispose() => Directory.Delete(_keys, true);
}
