using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Kun.Common;

// 只用会话签发方核验过的事实。普通防伪头与视图证明必须取自同一次 CSRF 响应。
internal sealed class ConnectionBrowserBinding(Guid person, Guid session, Guid tenant, Guid member, long revision)
{
    internal const string Header = "X-Connection-Context";

    internal string Issue(string csrf, Func<byte[], byte[]> protect) => Convert.ToBase64String(protect(Digest(csrf)));

    internal bool Matches(string? csrf, string? proof, Func<byte[], byte[]> unprotect)
    {
        if (csrf is not { Length: > 0 and <= 8192 } || proof is not { Length: > 0 and <= 2048 }) return false;
        try { return CryptographicOperations.FixedTimeEquals(unprotect(Convert.FromBase64String(proof)), Digest(csrf)); }
        catch (Exception e) when (e is FormatException or CryptographicException) { return false; }
    }

    private byte[] Digest(string csrf) => SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|',
        person.ToString("D"), session.ToString("D"), tenant.ToString("D"), member.ToString("D"), revision.ToString(CultureInfo.InvariantCulture), csrf)));
}
