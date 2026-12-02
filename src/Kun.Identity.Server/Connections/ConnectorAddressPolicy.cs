using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;

namespace Kun.Identity.Server;

/// <summary>出网地址核对的结论。</summary>
internal enum AddressVerdict
{
    /// <summary>放行：不在缺省拒绝的范围里，或者明写在这个连接器的放行名单里。</summary>
    Allowed,
    /// <summary>落在缺省拒绝的范围里（回环、链路本地、私有网段等），又没有明写在这个连接器的放行名单里。</summary>
    Internal,
    /// <summary>云元数据地址：写进放行名单也不放行。</summary>
    CloudMetadata
}

// 连接器出网的地址规则（ADR-025 D25.13：内网地址只放行登记里明写的，云元数据地址一律不放行；落到实现的细节照契约草案第 7.7 节）。
// 一个连接器一份：放行名单只对登记它的那个连接器有效，给 A 放行的内网地址 B 用不了。
//
// 先把地址换成「按哪个地址判」：IPv4 映射的 IPv6（::ffff:a.b.c.d）与 NAT64 知名前缀（64:ff9b::/96）里嵌的 IPv4，按里面的 IPv4 判，
// 换个写法绕不过去；连的时候照旧连原来的地址（NAT64 由网关转成里面那个 IPv4，目的地相同）。其余嵌了 IPv4 的过渡写法
// （IPv4 兼容 ::/96、SIIT ::ffff:0:0:0/96、本地用途的 NAT64 64:ff9b:1::/48、Teredo 2001::/32、6to4 2002::/16）整段当内网，
// 放行名单里也写不进这些写法（启动校验拒绝），所以它们一律不连。
internal sealed class ConnectorAddressPolicy
{
    // 缺省拒绝的 IPv4：整理者读法里的三类（回环、链路本地、私有网段），契约草案第 7.7 节另加的 0.0.0.0/8、共享地址段、组播与广播；
    // 另加非公网可达段 192.0.0.0/24（RFC 6890 协议保留，含 OCI 旧元数据地址）、198.18.0.0/15（RFC 2544 基准测试）、192.88.99.0/24（弃用 6to4 中继）
    // 与 240.0.0.0/4（保留段，含受限广播 255.255.255.255）。文档示例段（192.0.2.0/24、198.51.100.0/24、203.0.113.0/24）保留给测试充当公网地址。
    private static readonly System.Net.IPNetwork[] DeniedV4 =
    [
        Net("127.0.0.0/8"), Net("169.254.0.0/16"), Net("10.0.0.0/8"), Net("172.16.0.0/12"), Net("192.168.0.0/16"),
        Net("0.0.0.0/8"), Net("100.64.0.0/10"), Net("192.0.0.0/24"), Net("192.88.99.0/24"), Net("198.18.0.0/15"),
        Net("224.0.0.0/4"), Net("240.0.0.0/4")
    ];

    // 缺省拒绝的 IPv6：回环与未指定地址（都在 ::/96 里）、链路本地、唯一本地（fc00::/7）、已废弃的站点本地、组播，
    // 另加丢弃段 100::/64、基准段 2001:2::/48、ORCHID 2001:10::/28 与 2001:20::/28，以及上面说的过渡写法。
    private static readonly System.Net.IPNetwork[] DeniedV6 =
    [
        Net("::/96"), Net("fe80::/10"), Net("fc00::/7"), Net("fec0::/10"), Net("ff00::/8"),
        Net("100::/64"), Net("2001:2::/48"), Net("2001:10::/28"), Net("2001:20::/28"),
        Net("::ffff:0:0:0/96"), Net("64:ff9b:1::/48"), Net("2001::/32"), Net("2002::/16")
    ];

    // 不能作为连接目标的地址：放行名单里写了它们，启动校验拒绝（Linux 上连 0.0.0.0 就是连本机）。
    private static readonly System.Net.IPNetwork[] Unroutable = [Net("0.0.0.0/8"), Net("224.0.0.0/4"), Net("240.0.0.0/4"), Net("::/128"), Net("ff00::/8")];

    // IPv6 的过渡写法：放行名单里只收它代表的 IPv4 本身（::1 除外，它是 IPv6 的回环）。IPv4 映射的写法另外认，见 AllowListProblem。
    private static readonly System.Net.IPNetwork[] Transition =
        [Net("::/96"), Net("::ffff:0:0:0/96"), Net("64:ff9b::/96"), Net("64:ff9b:1::/48"), Net("2001::/32"), Net("2002::/16")];

    private static readonly System.Net.IPNetwork Nat64 = Net("64:ff9b::/96");

    // 云元数据地址：写进放行名单也不放行（D25.13）。名单至少有 169.254.169.254、fd00:ec2::254、100.100.100.200（契约草案第 7.7 节），可以加，不能减。
    // 另加的几个：169.254.170.2 是 AWS ECS 容器的凭据端点，169.254.170.23 与 fd00:ec2::23 是 Amazon EKS Pod Identity 发凭据的代理，
    // 169.254.0.23 是腾讯云的实例元数据，168.63.129.16 是 Azure 虚拟机与宿主通信的地址（虚拟的公网地址，缺省拒绝的范围管不到它，所以单列），
    // 192.0.0.192 是 Oracle Cloud 旧实例元数据地址，100.96.0.96 是火山引擎实例元数据地址。
    private static readonly IPAddress[] Metadata =
    [
        IPAddress.Parse("169.254.169.254"), IPAddress.Parse("fd00:ec2::254"), IPAddress.Parse("100.100.100.200"),
        IPAddress.Parse("169.254.170.2"), IPAddress.Parse("169.254.170.23"), IPAddress.Parse("fd00:ec2::23"),
        IPAddress.Parse("169.254.0.23"), IPAddress.Parse("168.63.129.16"),
        IPAddress.Parse("192.0.0.192"), IPAddress.Parse("100.96.0.96")
    ];

    private readonly ImmutableArray<IPAddress> _allowed;

    /// <param name="allowedInternal">这个连接器明写放行的内网地址；启动校验已经把网段、主机名、云元数据地址与过渡写法挡在外面。</param>
    internal ConnectorAddressPolicy(IEnumerable<IPAddress> allowedInternal) => _allowed = [.. allowedInternal];

    /// <summary>明写放行的内网地址。</summary>
    internal ImmutableArray<IPAddress> AllowedInternal => _allowed;

    /// <summary>
    /// 核一个要连的地址。云元数据地址一律不放行；不在缺省拒绝范围里的放行；在范围里的，只有明写在这个连接器的放行名单里才放行。
    /// 放行名单按地址的字节比，不看 IPv6 的 zone。
    /// </summary>
    internal AddressVerdict Judge(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var judged = Judged(address);
        if (IsCloudMetadata(judged)) return AddressVerdict.CloudMetadata;
        if (!IsDefaultDenied(judged)) return AddressVerdict.Allowed;
        foreach (var allowed in _allowed)
            if (Same(allowed, judged)) return AddressVerdict.Allowed;
        return AddressVerdict.Internal;
    }

    /// <summary>按哪个地址判：IPv4 映射的 IPv6 与 NAT64 知名前缀里嵌的 IPv4 换成那个 IPv4，其余照原样。</summary>
    internal static IPAddress Judged(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address;
        if (address.IsIPv4MappedToIPv6) return address.MapToIPv4();
        if (!Nat64.Contains(address)) return address;
        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out _);
        return new IPAddress(bytes[12..]);
    }

    /// <summary>是不是云元数据地址（先换成按哪个地址判）。</summary>
    internal static bool IsCloudMetadata(IPAddress address)
    {
        var judged = Judged(address);
        foreach (var metadata in Metadata)
            if (Same(metadata, judged)) return true;
        return false;
    }

    /// <summary>是不是落在缺省拒绝的范围里（先换成按哪个地址判）。认不出的地址族一律当拒绝。</summary>
    internal static bool IsDefaultDenied(IPAddress address)
    {
        var judged = Judged(address);
        var ranges = judged.AddressFamily switch
        {
            AddressFamily.InterNetwork => DeniedV4,
            AddressFamily.InterNetworkV6 => DeniedV6,
            _ => null
        };
        if (ranges is null || IsIsatap(judged)) return true;
        foreach (var range in ranges)
            if (range.Contains(judged)) return true;
        return false;
    }

    /// <summary>
    /// 放行名单的一项只收单个 IP 地址的标准写法：IPv4 是四段十进制（不带前导零，十六进制、八进制、缩写的写法都不收），
    /// IPv6 只有十六进制数字与冒号（不带方括号、端口、网段、zone 与内嵌的点分 IPv4）。主机名与网段一律不收。
    /// </summary>
    internal static bool TryParseSingle(string? text, out IPAddress address)
    {
        address = IPAddress.None;
        if (string.IsNullOrEmpty(text) || text.Length > 39) return false;
        if (text.Contains(':', StringComparison.Ordinal))
        {
            foreach (var character in text)
                if (!char.IsAsciiHexDigit(character) && character != ':') return false;
            if (!IPAddress.TryParse(text, out var v6) || v6.AddressFamily != AddressFamily.InterNetworkV6 || v6.ScopeId != 0) return false;
            address = v6;
            return true;
        }
        if (!IPAddress.TryParse(text, out var v4) || v4.AddressFamily != AddressFamily.InterNetwork || v4.ToString() != text) return false;
        address = v4;
        return true;
    }

    /// <summary>放行名单里的一项为什么不收；收的返回 null。</summary>
    internal static string? AllowListProblem(IPAddress address)
    {
        const string transition = "是 IPv6 的过渡写法（IPv4 映射、IPv4 兼容、NAT64、6to4、Teredo 等），要放行就写它代表的 IPv4 地址";
        if (IsCloudMetadata(address)) return "是云元数据地址，写进放行名单也不放行（D25.13）";
        // IPNetwork.Contains 会先把 IPv4 映射的 IPv6 换成 IPv4 再比，所以映射写法要单独认，不能指望 ::ffff:0:0/96 这一段。
        if (address.IsIPv4MappedToIPv6 || IsIsatap(address)) return transition;
        foreach (var range in Unroutable)
            if (range.Contains(address)) return "不能作为连接的目标（本网络段、组播、保留段与未指定地址）";
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && !address.Equals(IPAddress.IPv6Loopback))
            foreach (var range in Transition)
                if (range.Contains(address)) return transition;
        return null;
    }

    private static bool IsIsatap(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out _);
        // RFC 5214 的接口标识可以出现在不同前缀下。
        return bytes[8] is 0 or 2 && bytes[9] == 0 && bytes[10] == 0x5e && bytes[11] == 0xfe;
    }

    private static bool Same(IPAddress left, IPAddress right)
    {
        if (left.AddressFamily != right.AddressFamily) return false;
        Span<byte> a = stackalloc byte[16], b = stackalloc byte[16];
        left.TryWriteBytes(a, out var written); right.TryWriteBytes(b, out _);
        return a[..written].SequenceEqual(b[..written]);
    }

    private static System.Net.IPNetwork Net(string text) => System.Net.IPNetwork.Parse(text);
}
