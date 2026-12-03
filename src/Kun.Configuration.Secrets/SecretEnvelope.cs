using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Kun.Configuration.Secrets;

/// <summary>密钥库里一条密钥的位置：租户（平台与开发引用为 null）、scope 与租户内的相对路径。</summary>
internal readonly record struct SecretLocator(string? TenantId, string Scope, string Path)
{
    internal const int MaximumPathLength = 512;
    // 完整形式的租户引用在相对路径前多一段租户编号（36 个字符加一个分隔符）。
    private const int MaximumReferencePathLength = MaximumPathLength + 37;

    /// <summary>
    /// 审计里记的引用：解析得了、长度在上限以内就记规范引用（被拒的也记，事后看得出想动哪一把），否则记占位符，
    /// 不把任意长的输入写进审计。
    /// </summary>
    internal static string Audited(SecretReference reference) =>
        reference.Path.Length <= MaximumReferencePathLength ? reference.ToString() : InvalidReference;

    internal const string InvalidReference = "[invalid-reference]";

    internal bool IsCanonical
    {
        get
        {
            if (Path.Length is 0 or > MaximumPathLength || (Scope == "tenant") != (TenantId is not null) ||
                TenantId is not null && (!Guid.TryParseExact(TenantId, "D", out var id) || id.ToString("D") != TenantId)) return false;
            try { return Create(SecretReference.Parse(Reference), TenantId) == this; }
            catch (FormatException) { return false; }
        }
    }

    /// <summary>审计与回执里用的规范引用；租户引用写成带租户编号的完整形式。</summary>
    internal string Reference => TenantId is null ? "secretRef://" + Scope + "/" + Path : "secretRef://tenant/" + TenantId + "/" + Path;

    /// <summary>
    /// 按调用方绑定的租户定位。租户引用必须有租户；路径第一段是带连字符的 UUID 时视为完整形式，只能是当前租户自己的
    /// 规范编号（小写），别的 UUID（含大小写变体）一律拒绝，不当作相对路径。平台与开发引用不能在租户上下文里用。拒绝时返回 null。
    /// </summary>
    internal static SecretLocator? Create(SecretReference reference, string? tenantId)
    {
        var path = reference.Path;
        if (reference.Scope == "tenant")
        {
            if (tenantId is null) return null;
            var separator = path.IndexOf('/', StringComparison.Ordinal);
            var first = separator < 0 ? path : path[..separator];
            if (Guid.TryParseExact(first, "D", out _))
            {
                if (separator < 0 || !string.Equals(first, tenantId, StringComparison.Ordinal)) return null;
                path = path[(separator + 1)..];
            }
        }
        else if (tenantId is not null) return null;
        return path.Length == 0 ? null : new SecretLocator(reference.Scope == "tenant" ? tenantId : null, reference.Scope, path);
    }
}

/// <summary>信封加密：每个版本一把随机数据密钥加密值，数据密钥再由主密钥包裹；两层都绑定同一个上下文。</summary>
internal static class SecretEnvelope
{
    private static readonly byte[] LegacyFormat = "kun.secret.v1"u8.ToArray();
    private static readonly byte[] VersionedFormat = "kun.secret.v2"u8.ToArray();

    /// <summary>
    /// 密文绑定的上下文：格式版本、租户、scope、路径、版本号与算法名，逐段带长度前缀，任一段不同都解不开。
    /// 主密钥编号不在其中，换主密钥只重新包裹数据密钥，密文不动。
    /// </summary>
    internal static byte[] Context(SecretLocator locator, long version, string algorithm, short envelopeFormat = 1)
    {
        var parts = new[] { locator.TenantId ?? "", locator.Scope, locator.Path, version.ToString(CultureInfo.InvariantCulture), algorithm };
        var buffer = new MemoryStream();
        Write(buffer, envelopeFormat switch { 1 => LegacyFormat, 2 => VersionedFormat, _ => throw new CryptographicException() });
        foreach (var part in parts) Write(buffer, Encoding.UTF8.GetBytes(part));
        return buffer.ToArray();
    }

    internal static (byte[] Nonce, byte[] Sealed) Seal(ISecretCipher cipher, ReadOnlySpan<byte> dataKey, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> context)
    {
        var nonce = RandomNumberGenerator.GetBytes(cipher.NonceSize);
        var sealedData = new byte[plaintext.Length + cipher.TagSize];
        cipher.Encrypt(dataKey, nonce, plaintext, sealedData.AsSpan(0, plaintext.Length), sealedData.AsSpan(plaintext.Length), context);
        return (nonce, sealedData);
    }

    /// <summary>解开密文；标签不对抛 <see cref="CryptographicException"/>，明文缓冲用完即清零。</summary>
    internal static SecretValue Open(ISecretCipher cipher, ReadOnlySpan<byte> dataKey, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> context)
    {
        if (nonce.Length != cipher.NonceSize || sealedData.Length <= cipher.TagSize) throw new CryptographicException();
        var length = sealedData.Length - cipher.TagSize;
        var plaintext = new byte[length];
        try
        {
            cipher.Decrypt(dataKey, nonce, sealedData[..length], sealedData[length..], plaintext, context);
            return new SecretValue(plaintext);
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private static void Write(MemoryStream buffer, ReadOnlySpan<byte> value)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, value.Length);
        buffer.Write(length);
        buffer.Write(value);
    }
}
