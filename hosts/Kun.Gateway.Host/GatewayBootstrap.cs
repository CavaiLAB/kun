using Kun.Configuration.Apollo;

namespace Kun.Gateway.Host;

// Apollo 加入 ConfigurationManager 时会立即 Load；其签名回调不能再读取尚未合成的配置根。
internal static class GatewayBootstrap
{
    internal const string AccessKeyReference = "secretRef://platform/apollo/access-key";
    internal const string ConfigSourceKey = "Config:Source";
    internal const string ApolloSource = "apollo";
    internal const string HostSource = "host";

    // 宿主构建器与配置源。内容根固定为程序所在目录，与平台宿主相同：不论从哪个目录启动，都从程序目录读 appsettings.json
    // （交付的路由表在里面）与环境名文件。命令行的 --contentRoot 与 ASPNETCORE_CONTENTROOT、DOTNET_CONTENTROOT 环境变量不改变内容根。
    // 类型写全名：本文件也编进验收测试项目，那里没有 Web SDK 的隐式命名空间。
    internal static (Microsoft.AspNetCore.Builder.WebApplicationBuilder Builder, KunConfigurationOptions Options) CreateBuilder(string[] arguments)
    {
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder(
            new Microsoft.AspNetCore.Builder.WebApplicationOptions { Args = arguments, ContentRootPath = AppContext.BaseDirectory });
        var options = CreateOptions(builder.Environment.ContentRootPath, builder.Environment.EnvironmentName, arguments);
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddKunConfigurationSources(options);
        return (builder, options);
    }

    internal static KunConfigurationOptions CreateOptions(string basePath, string? environmentName, IReadOnlyList<string> arguments)
    {
        var root = Path.GetFullPath(basePath);
        if (environmentName is not null && (environmentName.Length == 0 || environmentName.IndexOfAny(['/', '\\']) >= 0))
            throw new ArgumentException("宿主环境名无效。", nameof(environmentName));
        // 目录本身只从宿主 JSON、带前缀环境变量及 CLI 获取；目录内的 Secret 文件不能递归改变目录。
        string? secretDirectory; string source;
        var initial = Sources().AddEnvironmentVariables("QIAN_").AddCommandLine(arguments.ToArray()).Build();
        using ((IDisposable)initial)
        {
            secretDirectory = initial["Secrets:Directory"] is { Length: > 0 } directory ? Path.GetFullPath(directory, root) : null;
            // 配置源（R150 ①）：缺省 apollo；host 只读宿主配置（JSON、Secret 目录、环境变量、命令行），是 staging 在 Apollo 联调（S1-DEP-005）之前的过渡形状。
            source = initial[ConfigSourceKey] ?? ApolloSource;
        }
        if (source is not (ApolloSource or HostSource)) throw new InvalidOperationException(ConfigSourceKey + " 只能是 " + ApolloSource + " 或 " + HostSource + "。");
        var bootstrapSources = Sources();
        if (secretDirectory is not null) bootstrapSources.AddKeyPerFile(secretDirectory, optional: false);
        var bootstrap = bootstrapSources.AddEnvironmentVariables("QIAN_").AddCommandLine(arguments.ToArray()).Build();
        using var bootstrapOwner = (IDisposable)bootstrap;
        var accessKeyPath = bootstrap["ConnectionFiles:ApolloAccessKey"];
        return new KunConfigurationOptions
        {
            BasePath = root,
            EnvironmentName = environmentName,
            SecretDirectory = secretDirectory,
            EnvironmentPrefix = "QIAN_",
            Arguments = arguments.ToArray(),
            UseApollo = source == ApolloSource,
            ResolveAccessKey = reference => reference == AccessKeyReference
                ? ReadCredential(accessKeyPath ?? throw new InvalidOperationException("缺少网关引导配置：ConnectionFiles:ApolloAccessKey。"))
                : throw new InvalidOperationException("Apollo 引导密钥引用未登记。")
        };

        IConfigurationBuilder Sources()
        {
            var source = new ConfigurationBuilder().SetBasePath(root).AddJsonFile("appsettings.json", optional: true, reloadOnChange: false);
            if (environmentName is not null) source.AddJsonFile("appsettings." + environmentName + ".json", optional: true, reloadOnChange: false);
            return source;
        }
    }
    internal static string ReadCredential(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidOperationException("引导凭据必须来自指定的 Secret 文件。");
        var value = File.ReadAllText(path).Trim();
        return value.Length > 0 ? value : throw new InvalidOperationException("引导凭据文件为空。");
    }
}
