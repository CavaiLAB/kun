using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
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
    /// <summary>
    /// 用当前主密钥包裹数据密钥。<paramref name="context"/> 是密文绑定的上下文，解包时要给同样的值。包裹结果要自描述
    /// （格式与算法写在结果里），以后换包裹算法时旧结果照旧能解。主密钥读不出来报 SECRET_UNAVAILABLE。
    /// </summary>
    ValueTask<WrappedSecretKey> WrapAsync(ReadOnlyMemory<byte> dataKey, ReadOnlyMemory<byte> context, CancellationToken cancellationToken = default);
    /// <summary>
    /// 用记录里的主密钥编号解包。编号没有配置、主密钥读不出来或与登记时不同报 SECRET_UNAVAILABLE；主密钥不对、包裹被改、
    /// 格式不认识或上下文不同报 SECRET_INTEGRITY_FAILED。返回的数据密钥由调用方用完清零。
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
    /// <summary>包裹后的字节：格式、算法、随机盐、随机数、密文与标签，没有主密钥解不开。</summary>
    public ReadOnlyMemory<byte> Value => _value;
    /// <inheritdoc />
    public override string ToString() => "WrappedSecretKey(" + KeyId + ")";
}

/// <summary>
/// 从文件读主密钥：集群里是投射成文件的 Kubernetes Secret，单机版是部署者私有目录里的文件。每个编号一个文件，内容是
/// 32 字节随机数的 Base64 文本（首尾空白不算），不收原始字节，全零拒绝；没有缺省值，也不读环境变量。构造时读一遍每个文件、
/// 核对格式，并给每个编号记下一个校验值（HMAC-SHA256 截断，推不出主密钥）；缺了或不对就抛 CONFIG_BOOTSTRAP_INVALID，宿主
/// 启动失败。之后每次使用都重新读、核对校验值、用完清零；同一编号的内容在运行中变了，这个编号的包裹与解包都报 SECRET_UNAVAILABLE，
/// 不会悄悄分成两套。密钥库还使用离线登记的包裹检查值跨进程核验编号，内容变化时拒绝读写。
/// 用过的编号内容永远不改，换主密钥只能加新编号。
/// <para>
/// 包裹格式 1：格式字节、算法名（带长度）、32 字节随机盐、随机数、密文、标签。包裹密钥每次用 HKDF-SHA256 从主密钥、随机盐与
/// 「固定标签、格式头、上下文」派生，只用一次；格式头与上下文同时作认证加密的附加数据。包裹算法缺省是 AES-256-GCM。
/// </para>
/// </summary>
public sealed partial class FileSecretMasterKey : ISecretMasterKey
{
    private const int MasterKeyBytes = 32;
    private const int MaximumFileBytes = 256;
    private const int CheckBytes = 16;
    private const int SaltBytes = 32;
    private const byte FormatVersion = 1;
    private readonly Dictionary<string, KeyFile> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ISecretCipher> _ciphers = new(StringComparer.Ordinal);
    private readonly ISecretCipher _cipher;
    private readonly bool _projected;
    private readonly byte[] _header;

    /// <summary>登记主密钥文件；<paramref name="keyFiles"/> 是编号到绝对路径的映射，必须含 <paramref name="currentKeyId"/>。旧编号留到全部记录重新包裹以后再去掉。</summary>
    public FileSecretMasterKey(string currentKeyId, IReadOnlyDictionary<string, string> keyFiles, ISecretCipher? cipher = null)
        : this(currentKeyId, keyFiles, cipher, projected: false) { }

    /// <summary>从集群的只读投射卷读取，Unix 要求文件为 0400。单机文件可使用公开构造方法并设置 0400 或 0600。</summary>
    public static FileSecretMasterKey FromProjectedVolume(string currentKeyId, IReadOnlyDictionary<string, string> keyFiles, ISecretCipher? cipher = null) =>
        new(currentKeyId, keyFiles, cipher, projected: true);

    private FileSecretMasterKey(string currentKeyId, IReadOnlyDictionary<string, string> keyFiles, ISecretCipher? cipher, bool projected)
    {
        ArgumentNullException.ThrowIfNull(keyFiles);
        _projected = projected;
        _cipher = cipher ?? SecretCiphers.Aes256Gcm;
        SecretCiphers.Check(_cipher);
        _ciphers[_cipher.Algorithm] = _cipher;
        _ciphers.TryAdd(SecretCiphers.Aes256Gcm.Algorithm, SecretCiphers.Aes256Gcm);
        _header = Header(_cipher.Algorithm);
        if (!ValidKeyId(currentKeyId) || !keyFiles.ContainsKey(currentKeyId)) throw Bootstrap("secrets.masterKey.current");
        foreach (var (id, path) in keyFiles)
        {
            if (!ValidKeyId(id) || string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) throw Bootstrap("secrets.masterKey." + (ValidKeyId(id) ? id : "id"));
            byte[]? key = null;
            try
            {
                key = ReadKey(path);
                var check = new byte[CheckBytes];
                Check(key, check);
                _files.Add(id, new KeyFile(path, check));
            }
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
        var header = _header.Length;
        var wrapped = new byte[header + SaltBytes + _cipher.NonceSize + dataKey.Length + _cipher.TagSize];
        _header.CopyTo(wrapped, 0);
        var salt = wrapped.AsSpan(header, SaltBytes);
        var nonce = wrapped.AsSpan(header + SaltBytes, _cipher.NonceSize);
        RandomNumberGenerator.Fill(salt);
        RandomNumberGenerator.Fill(nonce);
        var master = Use(CurrentKeyId);
        var wrappingKey = new byte[_cipher.KeySize];
        try
        {
            var associated = Associated(_header, context.Span);
            Derive(master, salt, associated, wrappingKey);
            var start = header + SaltBytes + _cipher.NonceSize;
            _cipher.Encrypt(wrappingKey, nonce, dataKey.Span, wrapped.AsSpan(start, dataKey.Length), wrapped.AsSpan(start + dataKey.Length), associated);
            return ValueTask.FromResult(new WrappedSecretKey(CurrentKeyId, wrapped));
        }
        catch (CryptographicException) { throw Error(SecretErrors.Unavailable); }
        finally { CryptographicOperations.ZeroMemory(master); CryptographicOperations.ZeroMemory(wrappingKey); CryptographicOperations.ZeroMemory(wrapped); }
    }

    /// <inheritdoc />
    public ValueTask<byte[]> UnwrapAsync(string keyId, ReadOnlyMemory<byte> wrappedKey, ReadOnlyMemory<byte> context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (keyId is null || !_files.ContainsKey(keyId)) throw Error(SecretErrors.Unavailable);
        // 格式损坏与滚动升级期间尚未装配该算法分开报告。
        var span = wrappedKey.Span;
        if (span.Length < 2 || span[0] != FormatVersion || span[1] is 0 or > 64 || span.Length < 2 + span[1]) throw Error(SecretErrors.IntegrityFailed);
        var header = 2 + span[1];
        var algorithm = Encoding.ASCII.GetString(span[2..header]);
        if (span.Length < header + SaltBytes + 8 + 12 + 1 || !SecretCiphers.ValidName(algorithm)) throw Error(SecretErrors.IntegrityFailed);
        if (!_ciphers.TryGetValue(algorithm, out var cipher)) throw Error(SecretErrors.Unavailable);
        var length = span.Length - header - SaltBytes - cipher.NonceSize - cipher.TagSize;
        if (length is <= 0 or > 64) throw Error(SecretErrors.IntegrityFailed);
        var master = Use(keyId);
        var wrappingKey = new byte[cipher.KeySize];
        var dataKey = new byte[length];
        try
        {
            var associated = Associated(span[..header], context.Span);
            Derive(master, span.Slice(header, SaltBytes), associated, wrappingKey);
            var start = header + SaltBytes + cipher.NonceSize;
            cipher.Decrypt(wrappingKey, span.Slice(header + SaltBytes, cipher.NonceSize), span.Slice(start, length), span[(start + length)..], dataKey, associated);
            return ValueTask.FromResult(dataKey);
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(dataKey);
            throw Error(SecretErrors.IntegrityFailed);
        }
        finally { CryptographicOperations.ZeroMemory(master); CryptographicOperations.ZeroMemory(wrappingKey); }
    }

    /// <inheritdoc />
    public override string ToString() => "FileSecretMasterKey(redacted)";

    internal static bool ValidKeyId(string? keyId) => keyId is not null && KeyIdPattern().IsMatch(keyId);

    // 读出编号对应的主密钥，并与构造时记下的校验值比对；内容变了就当作不可用，不拿新内容包裹或解包。
    private byte[] Use(string keyId)
    {
        var file = _files[keyId];
        var key = ReadKey(file.Path);
        Span<byte> check = stackalloc byte[CheckBytes];
        Check(key, check);
        if (CryptographicOperations.FixedTimeEquals(check, file.Check)) return key;
        CryptographicOperations.ZeroMemory(key);
        throw Error(SecretErrors.Unavailable);
    }

    // 文件内容只收 Base64 文本，解出来恰好 32 字节、而且不是全零。读不出、格式不对一律报不可用，不带路径与内容。
    private void CheckFileAccess(FileStream stream)
    {
        if (OperatingSystem.IsWindows())
        {
            var acl = stream.GetAccessControl();
            using var identity = WindowsIdentity.GetCurrent();
            var owner = acl.GetOwner(typeof(SecurityIdentifier));
            if (owner is null || !owner.Equals(identity.User)) throw Error(SecretErrors.Unavailable);
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                if (!owner.Equals(rule.IdentityReference) && (rule.FileSystemRights & FileSystemRights.ReadData) != 0 ||
                    _projected && (rule.FileSystemRights & FileSystemRights.WriteData) != 0) throw Error(SecretErrors.Unavailable);
            }
            return;
        }
        const UnixFileMode read = UnixFileMode.UserRead;
        var mode = File.GetUnixFileMode(stream.SafeFileHandle);
        if (mode != read && (_projected || mode != (read | UnixFileMode.UserWrite))) throw Error(SecretErrors.Unavailable);
    }

    private byte[] ReadKey(string path)
    {
        byte[]? content = null;
        var key = new byte[MasterKeyBytes];
        Span<char> characters = stackalloc char[MaximumFileBytes];
        try
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.None))
            {
                CheckFileAccess(stream);
                if (stream.Length is 0 or > MaximumFileBytes) throw Error(SecretErrors.Unavailable);
                content = new byte[stream.Length];
                stream.ReadExactly(content);
            }
            var text = Trim(content);
            for (var index = 0; index < text.Length; index++) characters[index] = (char)text[index];
            if (Convert.TryFromBase64Chars(characters[..text.Length], key, out var written) && written == MasterKeyBytes && key.AsSpan().ContainsAnyExcept((byte)0))
                return key;
            CryptographicOperations.ZeroMemory(key);
            throw Error(SecretErrors.Unavailable);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            CryptographicOperations.ZeroMemory(key);
            throw Error(SecretErrors.Unavailable);
        }
        finally
        {
            characters.Clear();
            if (content is not null) CryptographicOperations.ZeroMemory(content);
        }
    }

    // 校验值：以主密钥为键对固定标签做 HMAC-SHA256，取前 16 字节；只用来比对，推不出主密钥。
    private static void Check(ReadOnlySpan<byte> key, Span<byte> destination)
    {
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(key, "kun.secret.master-key.check.v1"u8, mac);
        mac[..CheckBytes].CopyTo(destination);
        mac.Clear();
    }

    // 包裹密钥 = HKDF-SHA256(主密钥, 随机盐, 固定标签 + 格式头 + 上下文)，长度按包裹算法；每次包裹的盐都不同，派生出的密钥只用一次。
    private static void Derive(ReadOnlySpan<byte> master, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> associated, Span<byte> destination)
    {
        var label = "kun.secret.wrap.v1"u8;
        var info = new byte[label.Length + associated.Length];
        label.CopyTo(info);
        associated.CopyTo(info.AsSpan(label.Length));
        HKDF.DeriveKey(HashAlgorithmName.SHA256, master, destination, salt, info);
    }

    // 格式头（格式字节、算法名长度与算法名）加上下文，既进派生，也作认证加密的附加数据。
    private static byte[] Associated(ReadOnlySpan<byte> header, ReadOnlySpan<byte> context)
    {
        var associated = new byte[header.Length + context.Length];
        header.CopyTo(associated);
        context.CopyTo(associated.AsSpan(header.Length));
        return associated;
    }

    private static byte[] Header(string algorithm)
    {
        var name = Encoding.ASCII.GetBytes(algorithm);
        var header = new byte[2 + name.Length];
        header[0] = FormatVersion; header[1] = (byte)name.Length;
        name.CopyTo(header, 2);
        return header;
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

    private sealed record KeyFile(string Path, byte[] Check);
}
