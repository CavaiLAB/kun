using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kun.Core.MultiTenancy;
using Kun.Errors;
using Kun.Runtime;

namespace Kun.Configuration.Secrets.Tests;

// 不连数据库的部分：算法、信封与上下文、文件主密钥、定位规则，以及写入端口与解析器在打开数据库之前的拒绝路径。
public sealed class SecretStoreUnitTests : IDisposable
{
    private const string TenantA = "01900000-0000-7000-8000-000000000001";
    private const string TenantB = "01900000-0000-7000-8000-000000000002";
    private static readonly byte[] Plaintext = Encoding.UTF8.GetBytes("synthetic-store-plaintext");
    private readonly string _directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "kun-secret-keys-" + Guid.NewGuid().ToString("N"))).FullName;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void 内置算法往返_密钥密文标签随机数与附加数据改任一字节都校验失败()
    {
        var cipher = SecretCiphers.Aes256Gcm;
        Assert.Equal(("aes-256-gcm", 32, 12, 16), (cipher.Algorithm, cipher.KeySize, cipher.NonceSize, cipher.TagSize));
        var key = RandomNumberGenerator.GetBytes(32); var nonce = RandomNumberGenerator.GetBytes(12); var aad = Encoding.UTF8.GetBytes("context");
        var sealedData = new byte[Plaintext.Length]; var tag = new byte[16];
        cipher.Encrypt(key, nonce, Plaintext, sealedData, tag, aad);
        Assert.False(sealedData.AsSpan().SequenceEqual(Plaintext));
        var opened = new byte[Plaintext.Length];
        cipher.Decrypt(key, nonce, sealedData, tag, opened, aad);
        Assert.Equal(Plaintext, opened);
        foreach (var target in new[] { key, nonce, sealedData, tag, aad })
        {
            target[0] ^= 1;
            Assert.ThrowsAny<CryptographicException>(() => cipher.Decrypt(key, nonce, sealedData, tag, new byte[Plaintext.Length], aad));
            target[0] ^= 1;
        }
        Assert.ThrowsAny<CryptographicException>(() => cipher.Encrypt(key.AsSpan(0, 16), nonce, Plaintext, sealedData, tag, aad));
    }

    [Fact]
    public void 上下文逐段带长度前缀_租户路径版本算法任一不同都不同()
    {
        var baseline = new SecretLocator(TenantA, "tenant", "db/token");
        var context = SecretEnvelope.Context(baseline, 1, "aes-256-gcm");
        var variants = new[]
        {
            SecretEnvelope.Context(baseline with { TenantId = TenantB }, 1, "aes-256-gcm"),
            SecretEnvelope.Context(baseline with { Path = "db/token2" }, 1, "aes-256-gcm"),
            SecretEnvelope.Context(baseline, 2, "aes-256-gcm"),
            SecretEnvelope.Context(baseline, 1, "sm4-gcm"),
            SecretEnvelope.Context(new SecretLocator(null, "platform", "db/token"), 1, "aes-256-gcm"),
        };
        Assert.All(variants, variant => Assert.False(variant.AsSpan().SequenceEqual(context)));
        // 没有长度前缀时，路径 a 加版本 12 与路径 a1 加版本 2 拼出来一样。
        Assert.False(SecretEnvelope.Context(new(null, "platform", "a"), 12, "x").AsSpan()
            .SequenceEqual(SecretEnvelope.Context(new(null, "platform", "a1"), 2, "x")));
    }

    [Fact]
    public void 信封密文不含明文_换上下文或改密文都解不开()
    {
        var cipher = SecretCiphers.Aes256Gcm; var dataKey = RandomNumberGenerator.GetBytes(32);
        var context = SecretEnvelope.Context(new(TenantA, "tenant", "db/token"), 1, cipher.Algorithm);
        var (nonce, sealedData) = SecretEnvelope.Seal(cipher, dataKey, Plaintext, context);
        Assert.Equal(-1, sealedData.AsSpan().IndexOf(Plaintext.AsSpan(0, 8)));
        using (var value = SecretEnvelope.Open(cipher, dataKey, nonce, sealedData, context)) Assert.Equal(Plaintext, value.Bytes.ToArray());
        var other = SecretEnvelope.Context(new(TenantB, "tenant", "db/token"), 1, cipher.Algorithm);
        Assert.ThrowsAny<CryptographicException>(() => SecretEnvelope.Open(cipher, dataKey, nonce, sealedData, other));
        sealedData[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => SecretEnvelope.Open(cipher, dataKey, nonce, sealedData, context));
        Assert.ThrowsAny<CryptographicException>(() => SecretEnvelope.Open(cipher, dataKey, nonce, sealedData.AsSpan(0, 16), context));
    }

    [Fact]
    public async Task 文件主密钥只收32字节的Base64_原始字节口令十六进制与全零都拒绝_缺文件或相对路径时启动即失败且不带路径与内容()
    {
        var first = WriteKey("first.key", RandomNumberGenerator.GetBytes(32));
        var second = Write("second.key", Encoding.ASCII.GetBytes("  " + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) + "\n"));
        var keys = new FileSecretMasterKey("k2", new Dictionary<string, string> { ["k1"] = first, ["k2"] = second });
        Assert.Equal("k2", keys.CurrentKeyId);
        Assert.Equal("FileSecretMasterKey(redacted)", keys.ToString());
        var wrapped = await keys.WrapAsync(RandomNumberGenerator.GetBytes(32), Encoding.UTF8.GetBytes("context"), Ct);
        Assert.Equal("k2", wrapped.KeyId);
        // 格式字节、算法名长度与 aes-256-gcm、32 字节盐、12 字节随机数、32 字节密文、16 字节标签。
        Assert.Equal(2 + 11 + 32 + 12 + 32 + 16, wrapped.Value.Length);
        Assert.Equal((byte)1, wrapped.Value.Span[0]);
        Assert.Equal("aes-256-gcm", Encoding.ASCII.GetString(wrapped.Value.Span.Slice(2, wrapped.Value.Span[1])));

        foreach (var files in new[]
        {
            new Dictionary<string, string> { ["k1"] = Path.Combine(_directory, "missing.key") },
            new Dictionary<string, string> { ["k1"] = Write("raw.key", RandomNumberGenerator.GetBytes(32)) },
            new Dictionary<string, string> { ["k1"] = Write("zero.key", new byte[32]) },
            new Dictionary<string, string> { ["k1"] = WriteKey("zero.txt", new byte[32]) },
            new Dictionary<string, string> { ["k1"] = Write("passphrase.key", Encoding.ASCII.GetBytes("correct-horse-battery-staple-123")) },
            new Dictionary<string, string> { ["k1"] = Write("alnum.key", Encoding.ASCII.GetBytes("CorrectHorseBatteryStaple1234567")) },
            new Dictionary<string, string> { ["k1"] = Write("hex.key", Encoding.ASCII.GetBytes(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant() + "\n")) },
            new Dictionary<string, string> { ["k1"] = WriteKey("short.txt", RandomNumberGenerator.GetBytes(16)) },
            new Dictionary<string, string> { ["k1"] = WriteKey("long.txt", RandomNumberGenerator.GetBytes(64)) },
            new Dictionary<string, string> { ["k1"] = "relative.key" },
            new Dictionary<string, string> { ["k1"] = first, ["bad id"] = first },
        })
        {
            var error = Assert.Throws<ErrorException>(() => new FileSecretMasterKey("k1", files));
            Assert.Equal("CONFIG_BOOTSTRAP_INVALID", error.Error.Code.Code);
            Assert.DoesNotContain(_directory, error.ToString(), StringComparison.Ordinal);
        }
        var noCurrent = Assert.Throws<ErrorException>(() => new FileSecretMasterKey("k9", new Dictionary<string, string> { ["k1"] = first }));
        Assert.Equal("CONFIG_BOOTSTRAP_INVALID", noCurrent.Error.Code.Code);
    }

    [Fact]
    public async Task 文件主密钥_每次包裹都不同_换上下文或改格式字节算法名盐报校验失败_编号未配置报不可用()
    {
        var keys = new FileSecretMasterKey("k1", new Dictionary<string, string> { ["k1"] = WriteKey("k1.key", RandomNumberGenerator.GetBytes(32)) });
        var dataKey = RandomNumberGenerator.GetBytes(32); var context = Encoding.UTF8.GetBytes("context");
        var wrapped = await keys.WrapAsync(dataKey, context, Ct);
        var again = await keys.WrapAsync(dataKey, context, Ct);
        Assert.False(wrapped.Value.Span.SequenceEqual(again.Value.Span));
        Assert.Equal(-1, wrapped.Value.Span.IndexOf(dataKey.AsSpan(0, 8)));
        Assert.Equal(dataKey, await keys.UnwrapAsync("k1", wrapped.Value, context, Ct));
        Assert.Equal(dataKey, await keys.UnwrapAsync("k1", again.Value, context, Ct));
        async Task Expect(string code, string keyId, byte[] value, byte[] bound) =>
            Assert.Equal(code, (await Assert.ThrowsAsync<ErrorException>(async () => await keys.UnwrapAsync(keyId, value, bound, Ct))).Error.Code.Code);
        await Expect("SECRET_INTEGRITY_FAILED", "k1", wrapped.Value.ToArray(), Encoding.UTF8.GetBytes("other"));
        await Expect("SECRET_UNAVAILABLE", "k9", wrapped.Value.ToArray(), context);
        await Expect("SECRET_INTEGRITY_FAILED", "k1", wrapped.Value[..20].ToArray(), context);
        // 格式字节（0）、算法名（2）、盐（13 起）与密文（57 起）任一字节被改都解不开；格式不认识也报校验失败。
        foreach (var (offset, value) in new[] { (0, (byte)2), (0, (byte)0), (2, (byte)'!'), (13, (byte)0), (57, (byte)0) })
        {
            var tampered = wrapped.Value.ToArray();
            tampered[offset] = tampered[offset] == value ? (byte)(value ^ 1) : value;
            await Expect("SECRET_INTEGRITY_FAILED", "k1", tampered, context);
        }
        var otherAlgorithm = wrapped.Value.ToArray();
        otherAlgorithm[2] = (byte)'b';
        await Expect("SECRET_UNAVAILABLE", "k1", otherAlgorithm, context);
        var renamed = wrapped.Value.ToArray(); renamed[1] = 64;
        await Expect("SECRET_INTEGRITY_FAILED", "k1", renamed, context);
    }

    [Fact]
    public async Task 文件主密钥_同一编号的内容变了包裹与解包都报不可用_改回去照旧能用_文件没了报不可用()
    {
        var first = RandomNumberGenerator.GetBytes(32);
        var path = WriteKey("k1.key", first);
        var keys = new FileSecretMasterKey("k1", new Dictionary<string, string> { ["k1"] = path });
        var dataKey = RandomNumberGenerator.GetBytes(32); var context = Encoding.UTF8.GetBytes("context");
        var wrapped = await keys.WrapAsync(dataKey, context, Ct);

        // 运维把同一个编号的内容换成了别的主密钥：这个编号的包裹与解包都不再进行，错误里没有主密钥与数据密钥。
        var replacement = RandomNumberGenerator.GetBytes(32);
        WriteKey("k1.key", replacement);
        var unwrap = await Assert.ThrowsAsync<ErrorException>(async () => await keys.UnwrapAsync("k1", wrapped.Value, context, Ct));
        var wrap = await Assert.ThrowsAsync<ErrorException>(async () => await keys.WrapAsync(dataKey, context, Ct));
        Assert.Equal(("SECRET_UNAVAILABLE", "SECRET_UNAVAILABLE"), (unwrap.Error.Code.Code, wrap.Error.Code.Code));
        foreach (var error in new[] { unwrap.ToString(), wrap.ToString() })
        {
            Assert.DoesNotContain(Convert.ToBase64String(first), error, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToBase64String(replacement), error, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToHexString(dataKey), error, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(_directory, error, StringComparison.Ordinal);
        }

        WriteKey("k1.key", first);
        Assert.Equal(dataKey, await keys.UnwrapAsync("k1", wrapped.Value, context, Ct));
        File.Delete(path);
        var gone = await Assert.ThrowsAsync<ErrorException>(async () => await keys.WrapAsync(dataKey, context, Ct));
        Assert.Equal("SECRET_UNAVAILABLE", gone.Error.Code.Code);
        Assert.DoesNotContain(_directory, gone.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("secretRef://tenant/db/token", TenantA, TenantA, "db/token")]
    [InlineData("secretRef://tenant/" + TenantA + "/db/token", TenantA, TenantA, "db/token")]
    [InlineData("secretRef://tenant/0123456789abcdef0123456789abcdef/token", TenantA, TenantA, "0123456789abcdef0123456789abcdef/token")]
    [InlineData("secretRef://platform/models/key", null, null, "models/key")]
    [InlineData("secretRef://dev/app/token", null, null, "app/token")]
    public void 定位_租户相对与完整形式落到同一位置(string reference, string? tenant, string? expectedTenant, string expectedPath)
    {
        var locator = SecretLocator.Create(SecretReference.Parse(reference), tenant);
        Assert.NotNull(locator);
        Assert.Equal(expectedTenant, locator.Value.TenantId);
        Assert.Equal(expectedPath, locator.Value.Path);
        Assert.StartsWith(expectedTenant is null ? "secretRef://" : "secretRef://tenant/" + expectedTenant + "/", locator.Value.Reference, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("secretRef://tenant/" + TenantB + "/db/token", TenantA)]
    [InlineData("secretRef://tenant/01900000-0000-7000-8000-00000000000A/db/token", "01900000-0000-7000-8000-00000000000a")]
    [InlineData("secretRef://tenant/" + TenantA, TenantA)]
    [InlineData("secretRef://tenant/db/token", null)]
    [InlineData("secretRef://platform/models/key", TenantA)]
    [InlineData("secretRef://dev/app/token", TenantA)]
    public void 定位_别的租户大小写变体缺租户与在租户里用平台引用都拒绝(string reference, string? tenant) =>
        Assert.Null(SecretLocator.Create(SecretReference.Parse(reference), tenant));

    [Fact]
    public void 定位_开发引用未开放与超长路径拒绝()
    {
        Assert.Equal("SECRET_ACCESS_DENIED", Assert.Throws<ErrorException>(() => EncryptedSecretStore.Locate("secretRef://dev/app/token", null, false)).Error.Code.Code);
        Assert.Equal("app/token", EncryptedSecretStore.Locate("secretRef://dev/app/token", null, true).Path);
        Assert.Equal("SECRET_REFERENCE_INVALID", Assert.Throws<ErrorException>(() => EncryptedSecretStore.Locate("secretRef://platform/" + new string('a', 513), null, false)).Error.Code.Code);
        Assert.Equal("SECRET_REFERENCE_INVALID", Assert.Throws<ErrorException>(() => EncryptedSecretStore.Locate("secretRef://platform/a/../b", null, false)).Error.Code.Code);
        Assert.Equal("SECRET_REFERENCE_INVALID", Assert.Throws<ErrorException>(() => EncryptedSecretStore.Locate((string)null!, null, false)).Error.Code.Code);
    }

    [Fact]
    public void 审计事件缺省记解析_没有版本()
    {
        var access = new SecretAccessEvent("qian.consumer", "secretRef://platform/a", null, true, "resolved");
        Assert.Equal(SecretOperations.Resolve, access.Operation);
        Assert.Null(access.Version);
        Assert.Equal("rotate", (access with { Operation = SecretOperations.Rotate, Version = 2 }).Operation);
    }

    [Fact]
    public void 装配项与调用方校验()
    {
        var keys = Keys();
        var observer = new Observer();
        Assert.Throws<ArgumentException>(() => new EncryptedSecretStore(Unused, new() { TenantBinding = " " }, keys, observer));
        Assert.Throws<ArgumentException>(() => new EncryptedSecretStore(Unused, new() { TenantBinding = "secrets_tenant", PlatformBinding = "" }, keys, observer));
        Assert.Throws<ArgumentException>(() => new EncryptedSecretStore(Unused, new() { TenantBinding = "secrets_tenant", Cipher = new BadCipher() }, keys, observer));
        Assert.Throws<ArgumentNullException>(() => new EncryptedSecretStore(Unused, new() { TenantBinding = "secrets_tenant" }, keys, null!));
        var store = new EncryptedSecretStore(Unused, new() { TenantBinding = "secrets_tenant" }, keys, observer);
        Assert.Throws<ArgumentException>(() => store.ForHost(""));
        Assert.Throws<ArgumentException>(() => store.ForHost("bad\ncaller"));
        Assert.Throws<ArgumentException>(() => store.ForHost(new string('c', 201)));
        Assert.Equal("SecretStore(qian.host)", store.ForHost("qian.host").ToString());
        Assert.Throws<ArgumentException>(() => SecretStoreStorage.ExpectedGuard("same", "same"));
        Assert.Throws<ArgumentException>(() => SecretStoreStorage.ExpectedGuard("Bad-Role", "platform"));
        Assert.Contains("'secrets_t'::name", SecretStoreStorage.ExpectedGuard("secrets_t", "secrets_p"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task 写入端口在打开数据库以前拒绝无效输入_每次都记审计且不含值()
    {
        var observer = new Observer(); var opened = 0;
        var store = new EncryptedSecretStore(() => { opened++; throw new InvalidOperationException("不应打开数据库"); },
            new() { TenantBinding = "secrets_tenant", PlatformBinding = "secrets_platform" }, Keys(), observer);
        var tenant = new Tenant { TenantId = new Guid(TenantA) };
        var tenantStore = store.ForHost("qian.host", tenant);
        var platformStore = store.ForHost("qian.host");
        using var value = new SecretValue(Plaintext);
        using var empty = new SecretValue([]);
        using var large = new SecretValue(new byte[EncryptedSecretStore.MaximumValueBytes + 1]);
        async Task Expect(string code, Func<Task> action) => Assert.Equal(code, (await Assert.ThrowsAsync<ErrorException>(action)).Error.Code.Code);
        await Expect("SECRET_REFERENCE_INVALID", async () => await tenantStore.WriteAsync("secretRef://k8s/ns/name#key", value, Ct));
        await Expect("SECRET_ACCESS_DENIED", async () => await tenantStore.WriteAsync($"secretRef://tenant/{TenantB}/db/token", value, Ct));
        await Expect("SECRET_ACCESS_DENIED", async () => await tenantStore.WriteAsync("secretRef://platform/models/key", value, Ct));
        await Expect("SECRET_ACCESS_DENIED", async () => await platformStore.WriteAsync("secretRef://tenant/db/token", value, Ct));
        await Expect("SECRET_ACCESS_DENIED", async () => await platformStore.WriteAsync("secretRef://dev/app/token", value, Ct));
        await Expect("INPUT_INVALID", async () => await tenantStore.WriteAsync("secretRef://tenant/db/token", empty, Ct));
        await Expect("INPUT_INVALID", async () => await tenantStore.WriteAsync("secretRef://tenant/db/token", large, Ct));
        await Expect("INPUT_INVALID", async () => await tenantStore.RotateAsync("secretRef://tenant/db/token", value, 0, Ct));
        await Expect("SECRET_ACCESS_DENIED", async () => await store.ForHost("qian.host", new Tenant { TenantId = Guid.Empty }).DeleteAsync("secretRef://tenant/db/token", Ct));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await tenantStore.WriteAsync("secretRef://tenant/db/token", null!, Ct));
        Assert.Equal(0, opened);
        Assert.Equal(9, observer.Events.Count);
        Assert.All(observer.Events, item => Assert.False(item.Allowed));
        // 只有解析不了的引用记占位符；解析得了、只是无权的记规范引用。
        Assert.Equal(["[invalid-reference]", "secretRef://tenant/" + TenantB + "/db/token", "secretRef://platform/models/key", "secretRef://tenant/db/token",
            "secretRef://dev/app/token"], observer.Events.Take(5).Select(item => item.Reference));
        Assert.Contains(observer.Events, item => item is { Operation: SecretOperations.Rotate, Reference: "secretRef://tenant/" + TenantA + "/db/token", Outcome: "INPUT_INVALID" });
        Assert.Contains(observer.Events, item => item is { Operation: SecretOperations.Delete, TenantId: null, Reference: "secretRef://tenant/db/token" });
        Assert.DoesNotContain("synthetic", JsonSerializer.Serialize(observer.Events), StringComparison.Ordinal);

        // 组件已卸载等运行时故障换成不可用；审计接收端写不进去时同样报不可用，不吞掉。
        await Expect("SECRET_UNAVAILABLE", async () => await platformStore.WriteAsync("secretRef://platform/models/key", value, Ct));
        Assert.Equal(1, opened);
        var failing = new EncryptedSecretStore(Unused, new() { TenantBinding = "secrets_tenant" }, Keys(), new FailingObserver()).ForHost("qian.host", tenant);
        await Expect("SECRET_UNAVAILABLE", async () => await failing.WriteAsync("secretRef://k8s/ns/name#key", value, Ct));
        using var canceled = new CancellationTokenSource(); await canceled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await tenantStore.DeleteAsync("secretRef://tenant/db/token", canceled.Token));
        Assert.Equal(10, observer.Events.Count);
    }

    [Fact]
    public async Task 解析器配了可写库_没有授权或定位不了时拒绝且不碰数据库()
    {
        var observer = new Observer(); var opened = 0;
        var store = new EncryptedSecretStore(() => { opened++; throw new ObjectDisposedException("owner"); },
            new() { TenantBinding = "secrets_tenant", PlatformBinding = "secrets_platform" }, Keys(), observer);
        using var files = new TemporaryDirectory();
        var factory = new SecretResolverFactory(new SecretResolverOptions
        {
            MountRoot = files.Path,
            Store = store,
            Policies = [new("qian.consumer", [new("db/*", "tenant"), new("models/*", "platform")], [new("db/*", "tenant"), new("models/*", "platform")]),
                new("qian.declared", [new("db/*", "tenant")], [])]
        }, observer);
        var tenant = new Tenant { TenantId = new Guid(TenantA) };
        async Task Expect(string code, ISecretResolver resolver, string reference) =>
            Assert.Equal(code, (await Assert.ThrowsAsync<ErrorException>(async () => await resolver.ResolveAsync(reference, Ct))).Error.Code.Code);
        await Expect("SECRET_ACCESS_DENIED", factory.ForHost("qian.declared", tenant), "secretRef://tenant/db/token");
        await Expect("SECRET_ACCESS_DENIED", factory.ForHost("qian.unknown", tenant), "secretRef://tenant/db/token");
        await Expect("SECRET_ACCESS_DENIED", factory.ForHost("qian.consumer", tenant), $"secretRef://tenant/{TenantB}/db/token");
        await Expect("SECRET_ACCESS_DENIED", factory.ForHost("qian.consumer", tenant), "secretRef://tenant/other/token");
        await Expect("SECRET_ACCESS_DENIED", factory.ForHost("qian.consumer", tenant), "secretRef://platform/models/key");
        await Expect("SECRET_ACCESS_DENIED", factory.ForHost("qian.consumer"), "secretRef://dev/app/token");
        Assert.Equal(0, opened);
        // 授权通过以后才去库里取；库的上下文已卸载时报不可用，审计照记。
        await Expect("SECRET_UNAVAILABLE", factory.ForHost("qian.consumer"), "secretRef://platform/models/key");
        Assert.Equal(1, opened);
        Assert.Equal(7, observer.Events.Count);
        Assert.All(observer.Events, item => Assert.Equal(SecretOperations.Resolve, item.Operation));
        Assert.Contains(observer.Events, item => item is { Caller: "[unknown-caller]", Reference: "secretRef://tenant/db/token" });
        Assert.Equal(["secretRef://tenant/" + TenantA + "/db/token", "secretRef://tenant/db/token", "secretRef://tenant/" + TenantB + "/db/token",
            "secretRef://tenant/" + TenantA + "/other/token", "secretRef://platform/models/key", "secretRef://dev/app/token", "secretRef://platform/models/key"],
            observer.Events.Select(item => item.Reference));
    }

    [Fact]
    public void 主密钥读取实际打开的文件权限_接受投射卷只读文件_拒绝组可读与执行位()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = WriteKey("projected", RandomNumberGenerator.GetBytes(32));
        var mounted = Path.Combine(_directory, "key-link");
        File.CreateSymbolicLink(mounted, path);
        var files = new Dictionary<string, string> { ["k1"] = mounted };
        Assert.Throws<ErrorException>(() => FileSecretMasterKey.FromProjectedVolume("k1", files));
        File.SetUnixFileMode(path, UnixFileMode.UserRead);
        _ = FileSecretMasterKey.FromProjectedVolume("k1", files);
        _ = new FileSecretMasterKey("k1", files);
        foreach (var extra in new[] { UnixFileMode.GroupRead, UnixFileMode.OtherRead, UnixFileMode.UserExecute })
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | extra);
            Assert.Equal("CONFIG_BOOTSTRAP_INVALID", Assert.Throws<ErrorException>(() => new FileSecretMasterKey("k1", files)).Error.Code.Code);
        }
    }

    [Fact]
    public async Task 挂载引用禁止库写_租户全称和相对写法都受约束_装配时核对两侧集合()
    {
        var tenant = new Tenant { TenantId = Guid.Parse(TenantA) };
        var observer = new Observer();
        var reference = $"secretRef://tenant/{TenantA}/db/mounted";
        var store = new EncryptedSecretStore(Unused, new() { TenantBinding = "tenant", MountedReferences = [reference] }, Keys(), observer);
        var mount = new SecretBinding(reference, new KubernetesSecretLocation("fixtures", "files", "data"), TenantA);
        _ = new SecretResolverFactory(new() { MountRoot = _directory, Bindings = [mount], Store = store }, observer);
        Assert.Throws<ErrorException>(() => new SecretResolverFactory(new() { MountRoot = _directory, Store = store }, observer));
        using var value = new SecretValue(RandomNumberGenerator.GetBytes(16));
        foreach (var name in new[] { reference, "secretRef://tenant/db/mounted" })
            Assert.Equal("SECRET_ACCESS_DENIED", (await Assert.ThrowsAsync<ErrorException>(async () =>
                await store.ForHost("test", tenant).WriteAsync(name, value, Ct))).Error.Code.Code);
    }

    public void Dispose() => Directory.Delete(_directory, true);

    private static IPluginContext Unused() => throw new InvalidOperationException("不应打开数据库");
    private FileSecretMasterKey Keys() => new("k1", new Dictionary<string, string> { ["k1"] = WriteKey("k1-" + Guid.NewGuid().ToString("N") + ".key", RandomNumberGenerator.GetBytes(32)) });
    private string WriteKey(string name, byte[] key) => Write(name, Encoding.ASCII.GetBytes(Convert.ToBase64String(key) + "\n"));
    private string Write(string name, byte[] content)
    {
        var path = Path.Combine(_directory, name);
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(path, options);
        stream.Write(content);
        return path;
    }

    private sealed class Tenant : ITenantContext { public Guid? TenantId { get; set; } public bool IsMultiTenant => true; }
    private sealed class Observer : ISecretAccessObserver
    {
        private readonly object _gate = new();
        public List<SecretAccessEvent> Events { get; } = [];
        public ValueTask RecordAsync(SecretAccessEvent access, CancellationToken cancellationToken = default)
        {
            lock (_gate) Events.Add(access);
            return ValueTask.CompletedTask;
        }
    }
    private sealed class FailingObserver : ISecretAccessObserver
    {
        public ValueTask RecordAsync(SecretAccessEvent access, CancellationToken cancellationToken = default) => throw new IOException("audit unavailable");
    }
    private sealed class BadCipher : ISecretCipher
    {
        public string Algorithm => "Bad Name";
        public int KeySize => 32;
        public int NonceSize => 12;
        public int TagSize => 16;
        public void Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext, Span<byte> tag, ReadOnlySpan<byte> associatedData) { }
        public void Decrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, Span<byte> plaintext, ReadOnlySpan<byte> associatedData) { }
    }
    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kun-secret-mount-" + Guid.NewGuid().ToString("N"))).FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}
