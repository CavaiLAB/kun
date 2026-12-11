namespace Kun.Gateway.Host.AotTests;

// 不起容器。与引导用例同在一组，组内不并行：这里要换进程的当前目录。
[Collection(GatewayHostGroup.Name)]
public sealed class GatewayContentRootTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 从别的工作目录启动_内容根仍是程序目录_读到交付的路由表(bool contentRootArgument)
    {
        // 测试输出目录里有网关宿主交付的 appsettings.json（见项目文件），它就是这个进程的程序目录。
        var elsewhere = Directory.CreateTempSubdirectory("jiangxin-gateway-cwd-").FullName;
        // 当前目录里放另一份路由表：内容根要是跟着当前目录或 --contentRoot 走，读到的就是这一份。
        File.WriteAllText(Path.Combine(elsewhere, "appsettings.json"),
            """{"Gateway":{"Routes":[{"Id":"elsewhere","Path":"/elsewhere/{**rest}","Cluster":"elsewhere","RateLimiterPolicy":"user"}]}}""");
        var previous = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = elsewhere;
            // 配置源取 host：只读宿主配置，不连 Apollo。
            string[] args = contentRootArgument
                ? ["--contentRoot=" + elsewhere, "--" + GatewayBootstrap.ConfigSourceKey + "=" + GatewayBootstrap.HostSource]
                : ["--" + GatewayBootstrap.ConfigSourceKey + "=" + GatewayBootstrap.HostSource];
            var (builder, options) = GatewayBootstrap.CreateBuilder(args);
            using var configuration = builder.Configuration;
            Assert.Equal(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), Path.TrimEndingDirectorySeparator(builder.Environment.ContentRootPath));
            Assert.Equal(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), Path.TrimEndingDirectorySeparator(options.BasePath));
            Assert.False(options.UseApollo);
            var delivered = new ConfigurationBuilder().AddJsonFile(Path.Combine(Root(), "hosts/Kun.Gateway.Host/appsettings.json"), optional: false, reloadOnChange: false).Build();
            Assert.NotEmpty(Routes(delivered));
            Assert.Equal(Routes(delivered), Routes(configuration));
        }
        finally
        {
            Environment.CurrentDirectory = previous;
            Directory.Delete(elsewhere, recursive: true);
        }
    }

    private static string[] Routes(IConfiguration configuration) => configuration.GetSection("Gateway:Routes").GetChildren()
        .Select(route => string.Join(' ', route["Id"], route["Path"], route["Cluster"], route["RateLimiterPolicy"])).ToArray();

    private static string Root()
    {
        var path = AppContext.BaseDirectory; while (!File.Exists(Path.Combine(path, "Kun.slnx"))) path = Directory.GetParent(path)!.FullName; return path;
    }
}
