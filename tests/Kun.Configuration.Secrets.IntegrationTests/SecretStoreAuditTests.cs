using System.Security.Cryptography;
using System.Text;
using Kun.Runtime;
using Kun.Testing.Containers;
using static Kun.Configuration.Secrets.IntegrationTests.EncryptedSecretStoreTests;
using static Kun.Configuration.Secrets.IntegrationTests.SecretStoreTestHost;

namespace Kun.Configuration.Secrets.IntegrationTests;

// 访问审计进现有的审计链（原生审计组件，真实 PostgreSQL），以及日志、审计、错误里都搜不到明文与主密钥。
public sealed class SecretStoreAuditTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IDisposable
{
    private const string Table = SecretStoreStorage.Schema + "." + SecretStoreStorage.Table;
    private readonly string _keys = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "kun-secret-keys-" + Guid.NewGuid().ToString("N"))).FullName;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task 写读轮换删各记一笔进审计链_链可验证_审计与日志里没有明文与主密钥()
    {
        var masterKey = Key();
        var keys = Keys(_keys, "k1", ("k1", masterKey));
        await using var host = await SecretStoreTestHost.Create(await SecretStoreDatabase.Create(postgres, Ct), keys, Ct);
        var tenantReference = $"secretRef://tenant/{TenantA}/db/token";
        var failures = new List<Kun.Errors.ErrorException>();
        using (host.In(TenantA))
        {
            var store = host.ForTenant();
            await store.WriteAsync("secretRef://tenant/db/token", Value("synthetic-audit-first"), Ct);
            Assert.Equal("synthetic-audit-first", await Resolve(host.Resolver(), "secretRef://tenant/db/token"));
            await store.RotateAsync("secretRef://tenant/db/token", Value("synthetic-audit-second"), 1, Ct);
            Assert.Equal("synthetic-audit-second", await Resolve(host.Resolver(), "secretRef://tenant/db/token"));
            Assert.True(await store.DeleteAsync("secretRef://tenant/db/token", Ct));
            failures.Add(await Assert.ThrowsAsync<Kun.Errors.ErrorException>(async () => await host.Resolver().ResolveAsync("secretRef://tenant/db/token", Ct)));
            failures.Add(await Assert.ThrowsAsync<Kun.Errors.ErrorException>(async () =>
                await store.WriteAsync($"secretRef://tenant/{TenantB}/db/token", Value("synthetic-audit-denied"), Ct)));
            // 宿主照常把密钥库的对象记进日志（Debug 级）：只会出现脱敏后的形式。
            var sample = Value("synthetic-audit-first");
            HostLog.Objects(host.Logger, keys, sample, store);

            var entries = await host.Audit.ReadAsync(0, 100, cancellationToken: Ct);
            var expected = new (string Capability, string Actor, string Result, bool Allowed, long? Version, string Reference)[]
            {
                (ConfigEvents.SecretWriteCapabilityId, "qian.host", "written", true, 1, tenantReference),
                (ConfigEvents.SecretResolveCapabilityId, Consumer, "resolved", true, 1, tenantReference),
                (ConfigEvents.SecretRotateCapabilityId, "qian.host", "rotated", true, 2, tenantReference),
                (ConfigEvents.SecretResolveCapabilityId, Consumer, "resolved", true, 2, tenantReference),
                (ConfigEvents.SecretDeleteCapabilityId, "qian.host", "deleted", true, 2, tenantReference),
                (ConfigEvents.SecretResolveCapabilityId, Consumer, "SECRET_NOT_FOUND", false, null, tenantReference),
                (ConfigEvents.SecretWriteCapabilityId, "qian.host", "SECRET_ACCESS_DENIED", false, null, "[invalid-reference]"),
            };
            Assert.Equal(expected.Length, entries.Count);
            foreach (var (entry, want) in entries.Zip(expected))
            {
                var record = entry.Record;
                Assert.Equal((want.Capability, "service", want.Actor, want.Result, TenantA, "api"),
                    (record.CapabilityId, record.ActorType, record.ActorId, record.Result, record.TenantId, record.Channel));
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(want.Reference))), record.InputHash);
                Assert.Equal(want.Reference, record.Payload.GetProperty("reference").GetString());
                Assert.Equal(want.Allowed, record.Payload.GetProperty("allowed").GetBoolean());
                Assert.Equal(want.Version, record.Payload.TryGetProperty("version", out var version) ? version.GetInt64() : null);
            }
            Assert.True((await host.Audit.VerifyAsync(Ct)).Valid);
        }

        await host.Platform.WriteAsync("secretRef://platform/models/key", Value("synthetic-audit-platform"), Ct);
        Assert.Equal("synthetic-audit-platform", await Resolve(host.Resolvers.ForHost(Consumer), "secretRef://platform/models/key"));
        Assert.True(await host.Platform.DeleteAsync("secretRef://platform/models/key", Ct));
        var platform = await host.Audit.ReadPlatformAsync(host.Owner, 0, 100, cancellationToken: Ct);
        Assert.Equal([ConfigEvents.SecretWriteCapabilityId, ConfigEvents.SecretResolveCapabilityId, ConfigEvents.SecretDeleteCapabilityId],
            platform.Select(entry => entry.Record.CapabilityId).ToArray());
        Assert.All(platform, entry => Assert.Null(entry.Record.TenantId));
        Assert.True((await host.Audit.VerifyPlatformAsync(host.Owner, Ct)).Valid);

        // 整库（密钥表与审计表）、日志与错误文本里都搜不到值与主密钥。宿主照常把失败的异常（连同堆栈）记进日志，
        // 日志从 Trace 级起全收；先记一条对照，证明日志确实收到了。
        var errors = failures.Select(failure => failure.ToString()).ToArray();
        HostLog.Canary(host.Logger, "log-capture-canary");
        foreach (var failure in failures) HostLog.OperationFailed(host.Logger, failure.Error.Code.Code, failure);
        var dump = await host.DumpAsync(Ct);
        var logs = string.Join('\n', host.Logs);
        Assert.Contains("log-capture-canary", logs, StringComparison.Ordinal);
        Assert.Contains("SECRET_NOT_FOUND", logs, StringComparison.Ordinal);
        Assert.Contains("SecretValue(redacted)", logs, StringComparison.Ordinal);
        Assert.Contains("FileSecretMasterKey(redacted)", logs, StringComparison.Ordinal);
        foreach (var secret in new[] { "synthetic-audit-first", "synthetic-audit-second", "synthetic-audit-denied", "synthetic-audit-platform" })
        {
            Assert.Equal(-1, dump.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)));
            Assert.DoesNotContain(secret, logs, StringComparison.Ordinal);
            Assert.All(errors, error => Assert.DoesNotContain(secret, error, StringComparison.Ordinal));
        }
        foreach (var key in new[] { Convert.ToBase64String(masterKey), Convert.ToHexString(masterKey) })
        {
            Assert.Equal(-1, dump.AsSpan().IndexOf(Encoding.ASCII.GetBytes(key)));
            Assert.DoesNotContain(key, logs, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(-1, dump.AsSpan().IndexOf(masterKey.AsSpan(0, 16)));
    }

    [Fact]
    public async Task 审计写不进去时写入轮换删除都不提交_解析不返回值()
    {
        await using var host = await SecretStoreTestHost.Create(await SecretStoreDatabase.Create(postgres, Ct), Keys(_keys, "k1", ("k1", Key())), Ct);
        using (host.In(TenantA)) await host.ForTenant().WriteAsync("secretRef://tenant/db/token", Value("synthetic-kept"), Ct);
        await host.Loader.UnmountAsync("audit", ScopeKey.Global, Ct);
        using (host.In(TenantA))
        {
            await Expect("SECRET_UNAVAILABLE", async () => await host.ForTenant().WriteAsync("secretRef://tenant/db/other", Value("synthetic-lost"), Ct));
            await Expect("SECRET_UNAVAILABLE", async () => await host.ForTenant().RotateAsync("secretRef://tenant/db/token", Value("synthetic-lost"), cancellationToken: Ct));
            await Expect("SECRET_UNAVAILABLE", async () => await host.ForTenant().DeleteAsync("secretRef://tenant/db/token", Ct));
            await Expect("SECRET_UNAVAILABLE", async () => await host.Resolver().ResolveAsync("secretRef://tenant/db/token", Ct));
        }
        await Expect("SECRET_UNAVAILABLE", async () => await host.Platform.WriteAsync("secretRef://platform/models/key", Value("synthetic-lost"), Ct));
        var rows = await host.AdminRowsAsync($"SELECT path, version, state FROM {Table}", Ct);
        var row = Assert.Single(rows);
        Assert.Equal(("db/token", 1L, "current"), ((string)row[0]!, (long)row[1]!, (string)row[2]!));
    }

    public void Dispose() => Directory.Delete(_keys, true);
}
