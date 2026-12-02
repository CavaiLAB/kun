using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Kun.Errors;

namespace Kun.Configuration.Secrets;

/// <summary>
/// 主密钥：包裹与解包每条记录的数据密钥。主密钥不进库；缺省实现读文件，以后可以接密钥管理服务，
/// 所以接口只做包裹与解包，不交出主密钥本身。
/// </summary>
public interface ISecretMasterKey
{
    /// <summary>当前用来包裹的主密钥编号，写进每条记录。</summary>
    string CurrentKeyId { get; }
    /// <summary>用当前主密钥包裹数据密钥。<paramref name="context"/> 是密文绑定的上下文，解包时要给同样的值。</summary>
    ValueTask<WrappedSecretKey> WrapAsync(ReadOnlyMemory<byte> dataKey, ReadOnlyMemory<byte> context, CancellationToken cancellationToken = default);
    /// <summary>
    /// 用记录里的主密钥编号解包。编号没有配置、主密钥读不出来报 SECRET_UNAVAILABLE；主密钥不对、包裹被改或上下文不同报
    /// SECRET_INTEGRITY_FAILED。返回的数据密钥由调用方用完清零。
    /// </summary>
    ValueTask<byte[]> UnwrapAsync(string keyId, ReadOnlyMemory<byte> wrappedKey, ReadOnlyMemory<byte> context, CancellationToken cancellationToken = default);
}

/// <summary>包裹后的数据密钥与所用主密钥的编号，不含明文。</summary>
public sealed class WrappedSecretKey
{
    /// <summary>复制包裹后的字节。</summary>
    public WrappedSecretKey(string keyId, ReadOnlySpan<byte> value)
    {
        if (!FileSecretMasterKey.ValidKeyId(keyId) || value.IsEmpty) throw new ArgumentException("包裹结果无效。", nameof(value));
        KeyId = keyId; _value = value.ToArray();
    }
    private readonly byte[] _value;
    /// <summary>包裹所用主密钥的编号。</summary>
    public string KeyId { get; }
    /// <summary>包裹后的字节：随机数、密文与标签，没有主密钥解不开。</summary>
    public ReadOnlyMemory<byte> Value => _value;
    /// <inheritdoc />
    public override string ToString() => "WrappedSecretKey(" + KeyId + ")";
}

/// <summary>
/// 从文件读主密钥：集群里是投射成文件的 Kubernetes Secret，单机版是部署者私有目录里的文件。每个编号一个文件，
/// 内容是恰好 <see cref="ISecretCipher.KeySize"/> 字节的随机数，或者它的 Base64 文本；没有缺省值，也不读环境变量。
/// 构造时读一遍每个文件、核对长度，缺了或不对就抛 CONFIG_BOOTSTRAP_INVALID，宿主启动失败。之后每次使用都重新读、
/// 用完清零，不在内存里常驻，换文件内容（Kubernetes 投射卷的原子轮换）不用重启。包裹用的算法缺省是 AES-256-GCM。
/// </summary>
public sealed partial class FileSecretMasterKey : ISecretMasterKey
{
    private const int MaximumFileBytes = 256;
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);
    private readonly ISecretCipher _cipher;

    /// <summary>登记主密钥文件；<paramref name="keyFiles"/> 是编号到绝对路径的映射，必须含 <paramref name="currentKeyId"/>。旧编号留到全部记录重新包裹以后再去掉。</summary>
    public FileSecretMasterKey(string currentKeyId, IReadOnlyDictionary<string, string> keyFiles, ISecretCipher? cipher = null)
    {
        ArgumentNullException.ThrowIfNull(keyFiles);
        _cipher = cipher ?? SecretCiphers.Aes256Gcm;
        SecretCiphers.Check(_cipher);
        if (!ValidKeyId(currentKeyId) || !keyFiles.ContainsKey(currentKeyId)) throw Bootstrap("secrets.masterKey.current");
        foreach (var (id, path) in keyFiles)
        {
            if (!ValidKeyId(id) || string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) throw Bootstrap("secrets.masterKey." + (ValidKeyId(id) ? id : "id"));
            _files.Add(id, path);
            byte[]? key = null;
            try { key = Read(path); }
            catch (ErrorException) { throw Bootstrap("secrets.masterKey." + id); }
            finally { if (key is not null) CryptographicOperations.ZeroMemory(key); }
        }
        CurrentKeyId = currentKeyId;
    }

    /// <inheritdoc />
    public string CurrentKeyId { get; }

    /// <inheritdoc />
    public ValueTask<WrappedSecretKey> WrapAsync(ReadOnlyMemory<byte> dataKey, ReadOnlyMemory<byte> context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (dataKey.Length is 0 or > 64) throw new ArgumentException("数据密钥长度无效。", nameof(dataKey));
        var key = Read(_files[CurrentKeyId]);
        var wrapped = new byte[_cipher.NonceSize + dataKey.Length + _cipher.TagSize];
        try
        {
            var nonce = wrapped.AsSpan(0, _cipher.NonceSize);
            RandomNumberGenerator.Fill(nonce);
            _cipher.Encrypt(key, nonce, dataKey.Span, wrapped.AsSpan(_cipher.NonceSize, dataKey.Length), wrapped.AsSpan(_cipher.NonceSize + dataKey.Length), context.Span);
            return ValueTask.FromResult(new WrappedSecretKey(CurrentKeyId, wrapped));
        }
        catch (CryptographicException) { throw Error(SecretErrors.Unavailable); }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(wrapped); }
    }

    /// <inheritdoc />
    public ValueTask<byte[]> UnwrapAsync(string keyId, ReadOnlyMemory<byte> wrappedKey, ReadOnlyMemory<byte> context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (keyId is null || !_files.TryGetValue(keyId, out var path)) throw Error(SecretErrors.Unavailable);
        var length = wrappedKey.Length - _cipher.NonceSize - _cipher.TagSize;
        if (length is <= 0 or > 64) throw Error(SecretErrors.IntegrityFailed);
        var key = Read(path);
        var dataKey = new byte[length];
        try
        {
            var span = wrappedKey.Span;
            _cipher.Decrypt(key, span[.._cipher.NonceSize], span.Slice(_cipher.NonceSize, length), span[(_cipher.NonceSize + length)..], dataKey, context.Span);
            return ValueTask.FromResult(dataKey);
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(dataKey);
            throw Error(SecretErrors.IntegrityFailed);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <inheritdoc />
    public override string ToString() => "FileSecretMasterKey(redacted)";

    internal static bool ValidKeyId(string? keyId) => keyId is not null && KeyIdPattern().IsMatch(keyId);

    // 先按 Base64 文本解，解出恰好一把密钥的长度才算；否则文件本身必须恰好是一把密钥的字节数。
    // 随机字节几乎不可能同时是合法的 Base64，两种写法不会混淆。读不出、长度不对一律报不可用，不带路径与内容。
    private byte[] Read(string path)
    {
        byte[]? content = null;
        try
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.None))
            {
                if (stream.Length is 0 or > MaximumFileBytes) throw Error(SecretErrors.Unavailable);
                content = new byte[stream.Length];
                stream.ReadExactly(content);
            }
            var key = new byte[_cipher.KeySize];
            var text = Trim(content);
            Span<char> characters = stackalloc char[MaximumFileBytes];
            for (var index = 0; index < text.Length; index++) characters[index] = (char)text[index];
            var decoded = Convert.TryFromBase64Chars(characters[..text.Length], key, out var written) && written == _cipher.KeySize;
            characters.Clear();
            if (decoded) return key;
            if (content.Length == _cipher.KeySize) { content.CopyTo(key, 0); return key; }
            CryptographicOperations.ZeroMemory(key);
            throw Error(SecretErrors.Unavailable);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            throw Error(SecretErrors.Unavailable);
        }
        finally { if (content is not null) CryptographicOperations.ZeroMemory(content); }
    }

    private static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> value)
    {
        static bool Space(byte item) => item is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';
        var start = 0; var end = value.Length;
        while (start < end && Space(value[start])) start++;
        while (end > start && Space(value[end - 1])) end--;
        return value[start..end];
    }

    private static ErrorException Error(ErrorCode code) => new(new Error(code));
    private static ErrorException Bootstrap(string key) => new(new Error(ConfigErrors.BootstrapInvalid, new Dictionary<string, string> { ["key"] = key }));
    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,64}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex KeyIdPattern();
}
