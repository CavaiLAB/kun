using System.Net;

namespace Kun.Identity.Server.Tests;

// 连接器出网的地址规则（ADR-025 D25.13：内网地址只放行登记里明写的，云元数据地址一律不放行；细节照契约草案第 7.7 节）。
// 这里只核规则本身：每一类缺省拒绝的地址、嵌了 IPv4 的各种 IPv6 写法、云元数据地址、放行名单只认逐个地址、只对自己的连接器有效。
// 连的时候怎么用这套规则（解析与连接之间没有空子、只连核过的地址）见 ConnectorEgressTests。
public sealed class ConnectorAddressPolicyTests
{
    private static readonly ConnectorAddressPolicy Nothing = new([]);

    [Theory]
    // 回环
    [InlineData("127.0.0.1")]
    [InlineData("127.255.255.254")]
    [InlineData("::1")]
    // 链路本地（含 IPv6 带 zone 的写法，见下一个用例）
    [InlineData("169.254.1.1")]
    [InlineData("fe80::1")]
    // 私有网段
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.1")]
    [InlineData("fc00::1")]
    [InlineData("fd12:3456::1")]
    // 契约草案第 7.7 节另加的：0.0.0.0/8、共享地址段、组播与广播；另有保留段 240.0.0.0/4、已废弃的站点本地与未指定地址
    [InlineData("0.0.0.0")]
    [InlineData("0.1.2.3")]
    [InlineData("100.64.0.1")]
    [InlineData("100.127.255.254")]
    [InlineData("224.0.0.1")]
    [InlineData("239.255.255.250")]
    [InlineData("255.255.255.255")]
    [InlineData("240.0.0.1")]
    [InlineData("192.0.0.1")]
    [InlineData("192.88.99.1")]
    [InlineData("198.18.0.1")]
    [InlineData("198.19.255.254")]
    [InlineData("ff02::1")]
    [InlineData("fec0::1")]
    [InlineData("::")]
    [InlineData("100::1")]
    [InlineData("2001:2::1")]
    [InlineData("2001:10::1")]
    [InlineData("2001:20::1")]
    // IPv4 映射与 NAT64 知名前缀：按里面的 IPv4 判
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:10.0.0.1")]
    [InlineData("::ffff:100.64.0.1")]
    [InlineData("64:ff9b::7f00:1")]
    [InlineData("64:ff9b::a00:1")]
    [InlineData("64:ff9b::c0a8:101")]
    // 其余嵌了 IPv4 的过渡写法整段当内网：IPv4 兼容、SIIT、本地用途的 NAT64、6to4、Teredo（嵌的是公网地址也一样）
    [InlineData("::7f00:1")]
    [InlineData("::c000:20a")]
    [InlineData("::ffff:0:7f00:1")]
    [InlineData("64:ff9b:1::a00:1")]
    [InlineData("2002:7f00:1::1")]
    [InlineData("2002:c000:20a::1")]
    [InlineData("2001:0:4136:e378:8000:63bf:3fff:fdd2")]
    [InlineData("2001:db8:1:2:0:5efe:c000:201")]
    [InlineData("2001:db8:1:2:200:5efe:c000:201")]
    public void 缺省拒绝的地址没有明写就不放行(string text)
    {
        Assert.Equal(AddressVerdict.Internal, Nothing.Judge(IPAddress.Parse(text)));
        Assert.True(ConnectorAddressPolicy.IsDefaultDenied(IPAddress.Parse(text)));
    }

    [Fact]
    public void 带zone的链路本地地址照样拒绝()
    {
        var scoped = IPAddress.Parse("fe80::1%2");
        Assert.NotEqual(0, scoped.ScopeId);
        Assert.Equal(AddressVerdict.Internal, Nothing.Judge(scoped));
    }

    [Theory]
    [InlineData("192.0.2.10")]
    [InlineData("198.51.100.7")]
    [InlineData("203.0.113.9")]
    [InlineData("2001:db8::1")]
    [InlineData("::ffff:192.0.2.10")]
    [InlineData("64:ff9b::c000:20a")]
    // 各段的边界外侧
    [InlineData("172.15.255.255")]
    [InlineData("172.32.0.0")]
    [InlineData("100.63.255.255")]
    [InlineData("100.128.0.0")]
    [InlineData("223.255.255.255")]
    [InlineData("1.0.0.0")]
    public void 公网地址放行_嵌在映射与NAT64里的公网地址也放行(string text) =>
        Assert.Equal(AddressVerdict.Allowed, Nothing.Judge(IPAddress.Parse(text)));

    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("fd00:ec2::254")]
    [InlineData("100.100.100.200")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("::ffff:100.100.100.200")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("64:ff9b::6464:64c8")]
    [InlineData("169.254.170.2")]
    [InlineData("169.254.170.23")]
    [InlineData("fd00:ec2::23")]
    [InlineData("169.254.0.23")]
    [InlineData("168.63.129.16")]
    [InlineData("192.0.0.192")]
    [InlineData("100.96.0.96")]
    public void 云元数据地址明写进放行名单也不放行(string text)
    {
        var address = IPAddress.Parse(text);
        Assert.True(ConnectorAddressPolicy.IsCloudMetadata(address));
        // 绕过启动校验、直接把它放进名单，核的时候照样不放行。
        var careless = new ConnectorAddressPolicy([address, ConnectorAddressPolicy.Judged(address)]);
        Assert.Equal(AddressVerdict.CloudMetadata, careless.Judge(address));
        Assert.Equal(AddressVerdict.CloudMetadata, Nothing.Judge(address));
    }

    [Fact]
    public void 放行名单只认逐个地址_映射与NAT64写法跟着它代表的IPv4走_别的过渡写法不认()
    {
        var policy = new ConnectorAddressPolicy([IPAddress.Parse("10.0.0.5"), IPAddress.Parse("fd12::5"), IPAddress.Parse("127.0.0.1"), IPAddress.Parse("::1"), IPAddress.Parse("100.64.1.2")]);
        foreach (var allowed in new[] { "10.0.0.5", "::ffff:10.0.0.5", "64:ff9b::a00:5", "fd12::5", "127.0.0.1", "::ffff:127.0.0.1", "::1", "100.64.1.2" })
            Assert.Equal(AddressVerdict.Allowed, policy.Judge(IPAddress.Parse(allowed)));
        // 同一网段的邻居、IPv4 兼容与 6to4 写法都不算明写。
        foreach (var refused in new[] { "10.0.0.6", "10.0.0.4", "fd12::6", "127.0.0.2", "100.64.1.3", "::a00:5", "2002:a00:5::1", "64:ff9b:1::a00:5" })
            Assert.Equal(AddressVerdict.Internal, policy.Judge(IPAddress.Parse(refused)));
    }

    [Fact]
    public void 放行名单只对登记它的连接器有效()
    {
        var a = new ConnectorAddressPolicy([IPAddress.Parse("10.0.0.5")]);
        var b = new ConnectorAddressPolicy([IPAddress.Parse("10.0.0.6")]);
        Assert.Equal(AddressVerdict.Allowed, a.Judge(IPAddress.Parse("10.0.0.5")));
        Assert.Equal(AddressVerdict.Internal, b.Judge(IPAddress.Parse("10.0.0.5")));
        Assert.Equal(AddressVerdict.Internal, a.Judge(IPAddress.Parse("10.0.0.6")));
    }

    [Theory]
    [InlineData("10.0.0.5", "10.0.0.5")]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("fd12::5", "fd12::5")]
    [InlineData("FD12:0:0::5", "fd12::5")]
    [InlineData("::1", "::1")]
    [InlineData("2001:db8::1", "2001:db8::1")]
    public void 放行名单的一项只收单个IP的标准写法(string text, string expected)
    {
        Assert.True(ConnectorAddressPolicy.TryParseSingle(text, out var address));
        Assert.Equal(IPAddress.Parse(expected), address);
    }

    [Theory]
    [InlineData("10.0.0.0/8")]
    [InlineData("fd00::/8")]
    [InlineData("10.0.0.5/32")]
    [InlineData("internal.example.test")]
    [InlineData("localhost")]
    [InlineData("10.1")]
    [InlineData("10")]
    [InlineData("010.0.0.1")]
    [InlineData("0x0a.0.0.1")]
    [InlineData("0xa000005")]
    [InlineData("167772165")]
    [InlineData("10.0.0.256")]
    [InlineData("10.0.0.5:443")]
    [InlineData("[fd12::5]")]
    [InlineData("[::1]:80")]
    [InlineData("fe80::1%eth0")]
    [InlineData("fe80::1%2")]
    [InlineData("::ffff:10.0.0.5")]
    [InlineData(" 10.0.0.5")]
    [InlineData("10.0.0.5 ")]
    [InlineData("")]
    public void 网段主机名端口zone与变形写法都不收(string text) => Assert.False(ConnectorAddressPolicy.TryParseSingle(text, out _));

    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("fd00:ec2::254")]
    [InlineData("100.100.100.200")]
    [InlineData("0.0.0.0")]
    [InlineData("0.1.2.3")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("ff02::1")]
    [InlineData("::ffff:a00:5")]
    [InlineData("64:ff9b::a00:5")]
    [InlineData("64:ff9b:1::a00:5")]
    [InlineData("::a00:5")]
    [InlineData("2002:a00:5::1")]
    [InlineData("2001::1")]
    public void 放行名单不收云元数据地址_不能连的地址与过渡写法(string text) =>
        Assert.NotNull(ConnectorAddressPolicy.AllowListProblem(IPAddress.Parse(text)));

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("fd12::5")]
    [InlineData("100.64.1.2")]
    [InlineData("169.254.10.10")]
    [InlineData("192.0.2.10")]
    public void 放行名单收逐个的内网地址(string text) => Assert.Null(ConnectorAddressPolicy.AllowListProblem(IPAddress.Parse(text)));
}
