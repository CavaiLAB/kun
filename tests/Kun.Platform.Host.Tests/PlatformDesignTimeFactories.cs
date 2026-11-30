using Kun.Audit;
using Kun.Authorization.Rbac;
using Kun.Core.MultiTenancy;
using Kun.Data;
using Kun.EntityFrameworkCore;
using Kun.EntityFrameworkCore.Extensions;
using Kun.EventBus.DependencyInjection;
using Kun.MultiTenancy;
using Kun.Registry;
using Kun.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Platform.Host.Tests;

// 迁移设计时也走宿主使用的命名约定、租户与 RLS 生成器。连接仅用于选定 PostgreSQL 提供程序。
internal abstract class PlatformDesignTimeFactory<T>(string schema) : IDesignTimeDbContextFactory<T> where T : KunStrictDbContext
{
    public T CreateDbContext(string[] args)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ITenantContext>(new AsyncLocalTenantContext());
        services.AddKunEventBus();
        services.AddKunData<T>((_, options) => options.UseNpgsql("Host=localhost;Database=design;Username=design").UseKunSchema(schema));
        return services.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<T>();
    }
}

internal sealed class TenancyDesignTimeFactory() : PlatformDesignTimeFactory<TenancyDbContext>(TenancyDbContext.Schema);
internal sealed class AuditDesignTimeFactory() : PlatformDesignTimeFactory<AuditDbContext>(AuditDbContext.Schema);
internal sealed class AuthzDesignTimeFactory() : PlatformDesignTimeFactory<AuthzDbContext>(AuthzDbContext.Schema);
internal sealed class RegistryDesignTimeFactory() : PlatformDesignTimeFactory<RegistryDbContext>(RegistryDbContext.Schema);
