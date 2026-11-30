using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kun.Storage.Local.DependencyInjection;

/// <summary>DI extension methods for registering <see cref="LocalFileSystemStorage"/>.</summary>
public static class StorageServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="LocalFileSystemStorage"/> as the <see cref="IFileStorage"/> implementation.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures <see cref="LocalFileStorageOptions"/>.</param>
    public static IServiceCollection AddKunLocalFileStorage(
        this IServiceCollection services,
        Action<LocalFileStorageOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.AddKunLocalStorageMounts();
        services.Configure(configure);
        services.TryAddSingleton<IFileStorage, LocalFileSystemStorage>();
        return services;
    }

    /// <summary>按宿主选择登记 local 签名传输工厂。每个挂载独立使用自己的路径、时钟与密钥。</summary>
    public static IServiceCollection AddKunLocalStorageMounts(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISignedStorageMountFactory, LocalStorageMountFactory>());
        return services;
    }
}
