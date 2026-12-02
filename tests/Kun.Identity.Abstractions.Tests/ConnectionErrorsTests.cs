using System.Text.Json;
using Kun.Errors;

namespace Kun.Identity.Abstractions.Tests;

// 连接器代持授权的七个错误码（S1-IDP-051；ADR-025 取舍十六的六个业务码，加地址不放行的协议码）：在 IdentityErrors 定义并随它登记，
// 归身份组件，名字与身份组件、平台内置目录里已有的码都不重；导出与契约 fixture 逐项一致，防漂移。契约里怎么用见 ConnectionContractTests。
public sealed class ConnectionErrorsTests
{
    private static readonly ErrorCode[] Codes =
    [
        IdentityErrors.ConnectionNotEnabled, IdentityErrors.ConnectionRequired, IdentityErrors.ConnectionReauthRequired, IdentityErrors.ConnectionScopeInsufficient,
        IdentityErrors.ConnectionFlowStateInvalid, IdentityErrors.ConnectionDenied, IdentityErrors.ConnectionAddressNotAllowed
    ];

    [Fact]
    public void 七个错误码的类别状态码与归属_随IdentityErrors登记_名字不与已有的重()
    {
        Assert.Equal(
        [
            ("CONNECTION_NOT_ENABLED", ErrorKind.Business, 409), ("CONNECTION_REQUIRED", ErrorKind.Business, 409), ("CONNECTION_REAUTH_REQUIRED", ErrorKind.Business, 409),
            ("CONNECTION_SCOPE_INSUFFICIENT", ErrorKind.Business, 409), ("CONNECTION_FLOW_STATE_INVALID", ErrorKind.Business, 422), ("CONNECTION_DENIED", ErrorKind.Business, 422),
            ("CONNECTION_ADDRESS_NOT_ALLOWED", ErrorKind.Protocol, 502)
        ], Codes.Select(code => (code.Code, code.Kind, code.Status ?? 0)));
        // 都归身份组件，都不可原样重试；文案没有占位符（地址不放行的文案不带地址），中英两种语言都有。
        Assert.All(Codes, code => Assert.Equal(("qian.identity", false), (code.Owner, code.Retryable)));
        Assert.All(Codes, code => Assert.Empty(code.Parameters));
        Assert.All(Codes, code => Assert.Equal(["en", "zh-CN"], code.Message.Keys.Order(StringComparer.Ordinal)));
        Assert.All(Codes, code => Assert.Contains(code, IdentityErrors.All));

        // 名字全局唯一：身份组件的码互不重名，也不与平台内置目录重名；前缀是 CONNECTION_，与登录连接器的 AUTH_CONNECTOR_* 分开。
        Assert.Equal(IdentityErrors.All.Count, IdentityErrors.All.Select(code => code.Code).Distinct(StringComparer.Ordinal).Count());
        Assert.All(Codes, code => Assert.DoesNotContain(PlatformErrors.All, platform => platform.Code == code.Code));
        Assert.All(Codes, code => Assert.StartsWith("CONNECTION_", code.Code, StringComparison.Ordinal));
        var catalog = ErrorCatalog.CreateDefault();
        using (IdentityErrors.Register(catalog))
            Assert.All(Codes, code => Assert.True(catalog.Contains(code), code.Code));
        Assert.All(Codes, code => Assert.False(catalog.TryGet(code.Code, out _), code.Code + " 卸载以后还在目录里"));
    }

    [Fact]
    public void 七个错误码的导出与契约fixture逐项一致_不进平台内置目录()
    {
        var catalog = new ErrorCatalog();
        foreach (var code in Codes) catalog.Register(code);
        using var exported = JsonDocument.Parse(catalog.ExportJson());
        using var fixtures = JsonDocument.Parse(File.ReadAllText(Path.Combine(FindRoot(), "contracts/v0/fixtures/error-catalog.valid.json")));
        var fixture = fixtures.RootElement.EnumerateArray().Single(item => item.GetProperty("name").GetString()!.StartsWith("身份组件登记的连接器代持授权错误码", StringComparison.Ordinal));
        Assert.True(JsonElement.DeepEquals(exported.RootElement, fixture.GetProperty("data")), catalog.ExportJson());
        using var platform = JsonDocument.Parse(File.ReadAllText(Path.Combine(FindRoot(), "contracts/v0/error-codes.json")));
        Assert.DoesNotContain(platform.RootElement.GetProperty("codes").EnumerateArray(), entry => entry.GetProperty("code").GetString()!.StartsWith("CONNECTION_", StringComparison.Ordinal));
    }

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Kun.slnx"))) return directory.FullName;
        throw new InvalidOperationException("找不到仓库根目录。");
    }
}
