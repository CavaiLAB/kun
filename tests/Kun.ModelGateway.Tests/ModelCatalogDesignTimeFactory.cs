using Kun.Core.MultiTenancy;
using Kun.Data;
using Kun.EntityFrameworkCore.Extensions;
using Kun.EventBus.DependencyInjection;
using Kun.MultiTenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.ModelGateway.Tests;

// dotnet ef 的设计时入口：经 AddKunData 的同一装配取上下文（命名约定、租户过滤、Qian 迁移生成器），迁移模型与运行时一致。
// 不连接数据库；连接串只用于选定 Npgsql 提供程序。用法见仓库根 src/Kun.Data/README.md「迁移执行与 RLS 核查」：
//   dotnet ef migrations has-pending-model-changes --project src/Kun.ModelGateway --startup-project tests/Kun.ModelGateway.Tests --context ModelCatalogDbContext
internal sealed class ModelCatalogDesignTimeFactory : IDesignTimeDbContextFactory<ModelCatalogDbContext>
{
    public ModelCatalogDbContext CreateDbContext(string[] args)
        => Services("Host=localhost;Database=design;Username=design").CreateScope().ServiceProvider.GetRequiredService<ModelCatalogDbContext>();

    internal static ServiceProvider Services(string connection)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ITenantContext>(new AsyncLocalTenantContext());
        services.AddKunEventBus();
        services.AddKunData<ModelCatalogDbContext>((_, options) => options.UseNpgsql(connection).UseKunSchema(ModelCatalogDbContext.Schema));
        return services.BuildServiceProvider();
    }
}
