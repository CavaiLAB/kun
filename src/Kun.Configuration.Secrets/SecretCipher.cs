using System.Security.Cryptography;

namespace Kun.Configuration.Secrets;

/// <summary>
/// 密钥库用的认证加密算法：数据密钥加密值、主密钥包裹数据密钥都经它。每条记录写下算法名，读时按名取实现，
/// 换算法（例如以后加国密 SM4）以后旧记录照旧能读。实现不得记录或打印任何输入。
/// </summary>
public interface ISecretCipher
{
    /// <summary>写进记录的算法名：小写 ASCII 字母、数字与连字符，例如 <c>aes-256-gcm</c>。</summary>
    string Algorithm { get; }
    /// <summary>密钥的字节数。</summary>
    int KeySize { get; }
    /// <summary>随机数的字节数；每次加密都用新的随机数。</summary>
    int NonceSize { get; }
    /// <summary>认证标签的字节数。</summary>
    int TagSize { get; }
    /// <summary>加密：<paramref name="ciphertext"/> 与 <paramref name="plaintext"/> 等长，<paramref name="tag"/> 长 <see cref="TagSize"/>。</summary>
    void Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext, Span<byte> tag, ReadOnlySpan<byte> associatedData);
    /// <summary>解密并核对标签；密钥、密文、标签或附加数据任一不对都抛 <see cref="CryptographicException"/>，不写出部分明文。</summary>
    void Decrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, Span<byte> plaintext, ReadOnlySpan<byte> associatedData);
}

/// <summary>内置的算法。</summary>
public static class SecretCiphers
{
    /// <summary>缺省算法 AES-256-GCM：32 字节密钥、12 字节随机数、16 字节标签。</summary>
    public static ISecretCipher Aes256Gcm { get; } = new AesGcmCipher();

    internal static bool ValidName(string? algorithm) => algorithm is { Length: > 0 and <= 64 } &&
        algorithm[0] is >= 'a' and <= 'z' && algorithm.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    // 只接受常见的认证加密参数范围，挡住把非认证或参数异常的实现配进来。
    internal static void Check(ISecretCipher cipher)
    {
        ArgumentNullException.ThrowIfNull(cipher);
        if (!ValidName(cipher.Algorithm) || cipher.KeySize is not (16 or 24 or 32) || cipher.NonceSize is < 8 or > 32 || cipher.TagSize is < 12 or > 16)
            throw new ArgumentException("密钥库算法的名字或参数不合要求。", nameof(cipher));
    }

    private sealed class AesGcmCipher : ISecretCipher
    {
        public string Algorithm => "aes-256-gcm";
        public int KeySize => 32;
        public int NonceSize => 12;
        public int TagSize => 16;

        public void Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext, Span<byte> tag, ReadOnlySpan<byte> associatedData)
        {
            Sizes(key, nonce, tag);
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
        }

        public void Decrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, Span<byte> plaintext, ReadOnlySpan<byte> associatedData)
        {
            Sizes(key, nonce, tag);
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
        }

        private void Sizes(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> tag)
        {
            if (key.Length != KeySize || nonce.Length != NonceSize || tag.Length != TagSize) throw new CryptographicException();
        }
    }
}
