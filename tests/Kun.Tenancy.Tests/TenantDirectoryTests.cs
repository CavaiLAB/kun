using System.Text.Json;
using Kun.Core.MultiTenancy;
using Kun.Data;
using Kun.EntityFrameworkCore;
using Kun.EntityFrameworkCore.Conventions;
using Kun.EntityFrameworkCore.Extensions;
using Kun.Errors;
using Kun.EventBus;
using Kun.EventBus.DependencyInjection;
using Kun.Mediator.DependencyInjection;
using Kun.MultiTenancy;
using Kun.Runtime;
using Kun.Testing.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Kun.Tenancy.Tests;

public sealed partial class TenantDirectoryTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static PostgresTenantDirectory Store(IHost host) => new(host.Services.GetRequiredService<IDataService>(), host.Services.GetRequiredService<Kun.Core.MultiTenancy.ITenantContext>());

    [Fact]
    public async Task 缺少租户事件处理器时主档与Outbox一起回滚()
    {
        using var host = Host(withTenantEvents: false); await Prepare(host); await host.StartAsync(Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Store(host).CreateAsync(new("rollback", "回滚"), Ct));
        Assert.Null(await Store(host).GetAsync("rollback", Ct));
    }

    [Fact]
    public async Task 真库创建待激活租户_目录跨宿主读取_并发同号只能创建一个()
    {
        using var first = Host(); using var second = Host(); await Prepare(first); await first.StartAsync(Ct); await second.StartAsync(Ct);
        var results = await Task.WhenAll(Create(Store(first)), Create(Store(second)));
        Assert.Single(results, x => x is null); Assert.Single(results, x => x == "CONFLICT");
        var descriptor = await Store(second).GetAsync("tenant1", Ct); Assert.NotNull(descriptor);
        Assert.Equal(TenantStatus.Pending, descriptor.Status); Assert.Equal(TenantIsolation.Row, descriptor.Isolation); Assert.NotEqual(Guid.Empty, descriptor.Id);
        Assert.Null(await Store(second).GetAsync("unknown", Ct));
        await using var session = await first.Services.GetRequiredService<IDataService>().OpenAsync<TenancyDbContext>(Ct);
        Assert.Equal(1, await session.Context.Tenants.CountAsync(Ct));
        async Task<string?> Create(PostgresTenantDirectory store)
        {
            try { await store.CreateAsync(new("tenant1", "租户一"), Ct); return null; }
            catch (ErrorException error) { return error.Error.Code.Code; }
        }
    }

    [Fact]
    public async Task 按名称分页列出主档_按名称与租户号排序_名称片段不区分大小写且通配符按字面_参数越界被拒()
    {
        using var host = Host(); await Prepare(host); await host.StartAsync(Ct); var store = Store(host);
        foreach (var (code, name) in new[] { ("b1", "示例智能装备"), ("a1", "示例精工"), ("c1", "别的企业"), ("d1", "Demo 100% 企业"), ("e1", "demo_x 企业"), ("f1", "Demo Works") })
            await store.CreateAsync(new(code, name), Ct);
        ITenantDirectory directory = store;
        string[] Codes(IReadOnlyList<TenantDescriptor> page) => [.. page.Select(item => item.Code)];
        // 不给名称片段时列出全部，按名称（再按租户号）排序；分页按 offset 与 limit。
        var all = Codes(await directory.ListAsync(null, 0, 500, Ct));
        Assert.Equal(6, all.Length);
        Assert.Equal(all[2..4], Codes(await directory.ListAsync(null, 2, 2, Ct)));
        Assert.Empty(await directory.ListAsync(null, 6, 10, Ct));
        Assert.Equal(["a1", "b1"], Codes(await directory.ListAsync("示例", 0, 10, Ct)).Order(StringComparer.Ordinal));
        // 不区分大小写；百分号与下划线按字面，不当通配符。
        Assert.Equal(["d1", "e1", "f1"], Codes(await directory.ListAsync("DEMO", 0, 10, Ct)).Order(StringComparer.Ordinal));
        Assert.Equal(["d1"], Codes(await directory.ListAsync("0%", 0, 10, Ct)));
        Assert.Equal(["e1"], Codes(await directory.ListAsync("o_x", 0, 10, Ct)));
        Assert.Empty(await directory.ListAsync("o_ ", 0, 10, Ct));
        var described = Assert.Single(await directory.ListAsync("精工", 0, 10, Ct));
        Assert.Equal(("a1", "示例精工", TenantStatus.Pending), (described.Code, described.Name, described.Status));
        Assert.NotEqual(0u, described.Revision);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await directory.ListAsync(null, -1, 10, Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await directory.ListAsync(null, 0, 0, Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await directory.ListAsync(null, 0, PostgresTenantDirectory.MaxListLimit + 1, Ct));
        Assert.Equal("INPUT_INVALID", (await Assert.ThrowsAsync<ErrorException>(async () => await directory.ListAsync(new string('a', 201), 0, 10, Ct))).Error.Code.Code);
    }

    [Fact]
    public async Task 主档编辑有并发令牌_过期版本失败_持久化后号与隔离不可变()
    {
        using var host = Host(); await Prepare(host); await host.StartAsync(Ct); var store = Store(host);
        var created = await store.CreateAsync(new("tenant1", "旧名称"), Ct);
        await using var session = await host.Services.GetRequiredService<IDataService>().OpenAsync<TenancyDbContext>(Ct);
        var row = await session.Context.Tenants.SingleAsync(Ct); var revision = session.Context.Entry(row).Property<uint>(KunDataConventions.RowVersionPropertyName).CurrentValue;
        await store.UpdateAsync(created.Id, new("新名称", revision), Ct);
        var conflict = await Assert.ThrowsAsync<ErrorException>(() => store.UpdateAsync(created.Id, new("过期名称", revision), Ct));
        Assert.Equal("PRECONDITION_FAILED", conflict.Error.Code.Code); Assert.Equal("新名称", (await store.GetAsync("tenant1", Ct))!.Name);
        row.Code = "mutated"; await Assert.ThrowsAsync<InvalidOperationException>(() => session.SaveChangesAsync(Ct));
        await using var other = await host.Services.GetRequiredService<IDataService>().OpenAsync<TenancyDbContext>(Ct);
        (await other.Context.Tenants.SingleAsync(Ct)).Isolation = "schema";
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task 非法租户号或尚未支持的隔离策略不写入数据库()
    {
        using var host = Host(); await Prepare(host); await host.StartAsync(Ct); var store = Store(host);
        foreach (var code in new[] { "", "TENANT", "a-b", "租户", "has space", new string('a', 65) })
            Assert.Equal("INPUT_INVALID", (await Assert.ThrowsAsync<ErrorException>(() => store.CreateAsync(new(code, "name"), Ct))).Error.Code.Code);
        foreach (var isolation in new[] { TenantIsolation.Schema, TenantIsolation.Database, (TenantIsolation)99 })
            await Assert.ThrowsAsync<ErrorException>(() => store.CreateAsync(new("tenant1", "name", isolation), Ct));
        await using var session = await host.Services.GetRequiredService<IDataService>().OpenAsync<TenancyDbContext>(Ct);
        Assert.Empty(await session.Context.Tenants.ToArrayAsync(Ct));
    }

    [Fact]
    public async Task 管理员只保留成员指针_唯一管理员_ORM与原生SQL都隔离租户()
    {
        var tenant = new AsyncLocalTenantContext(); using var host = Host(tenant); await Prepare(host); await host.StartAsync(Ct);
        var a = await Store(host).CreateAsync(new("a", "A"), Ct); var b = await Store(host).CreateAsync(new("b", "B"), Ct);
        foreach (var id in new[] { a.Id, b.Id })
        {
            using var scope = tenant.BeginScope(id);
            await using var session = await host.Services.GetRequiredService<IDataService>().OpenAsync<TenancyDbContext>(Ct);
            session.Context.Administrators.Add(new TenantAdminRow { MembershipId = Guid.CreateVersion7() }); await session.SaveChangesAsync(Ct);
        }
        using (tenant.BeginScope(a.Id))
        {
            await using var session = await host.Services.GetRequiredService<IDataService>().OpenAsync<TenancyDbContext>(Ct);
            Assert.Equal(a.Id.ToString(), (await session.Context.Administrators.SingleAsync(Ct)).TenantId);
            Assert.Null(await session.Context.Administrators.SingleOrDefaultAsync(x => x.TenantId == b.Id.ToString(), Ct));
            session.Context.Administrators.Add(new TenantAdminRow { TenantId = b.Id.ToString(), MembershipId = Guid.CreateVersion7() });
            var denied = await Assert.ThrowsAsync<DbUpdateException>(() => session.SaveChangesAsync(Ct));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, Assert.IsType<PostgresException>(denied.InnerException).SqlState);
        }
        using (tenant.BeginScope(a.Id))
        {
            await using var duplicate = await host.Services.GetRequiredService<IDataService>().OpenAsync<TenancyDbContext>(Ct);
            duplicate.Context.Administrators.Add(new TenantAdminRow { MembershipId = Guid.CreateVersion7() });
            var conflict = await Assert.ThrowsAsync<DbUpdateException>(() => duplicate.SaveChangesAsync(Ct));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(conflict.InnerException).SqlState);
        }
        await using var app = new NpgsqlConnection(postgres.AppConnectionString); await app.OpenAsync(Ct);
        await using (var read = new NpgsqlCommand("SELECT count(*) FROM plugin_qian_tenancy.tenant_admins", app)) Assert.Equal(0L, await read.ExecuteScalarAsync(Ct));
        await using (var set = new NpgsqlCommand("SELECT set_config('app.current_tenant_id', @tenant, false)", app)) { set.Parameters.AddWithValue("tenant", a.Id.ToString()); await set.ExecuteNonQueryAsync(Ct); }
        await using (var read = new NpgsqlCommand("SELECT tenant_id FROM plugin_qian_tenancy.tenant_admins", app)) Assert.Equal(a.Id.ToString(), await read.ExecuteScalarAsync(Ct));
        await using var cross = new NpgsqlCommand("UPDATE plugin_qian_tenancy.tenant_admins SET tenant_id = @tenant", app); cross.Parameters.AddWithValue("tenant", b.Id.ToString());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => cross.ExecuteNonQueryAsync(Ct))).SqlState);
    }

    [Fact]
    public async Task 真实Data与Tenancy插件挂载目录_卸载后旧消费者失效()
    {
        using var host = Host(); await Prepare(host); await host.StartAsync(Ct); await Store(host).CreateAsync(new("a", "A"), Ct);
        await using var runtime = new PluginLoader(host.Services); var consumer = new Consumer();
        await runtime.MountAsync([Definition("data", new DataPlugin(), [DataDefinition.Key]), Definition("tenancy", new TenancyPlugin(), [TenancyDefinition.Key]), Definition("consumer", consumer, [])], Ct);
        var directory = consumer.Context!.Tenancy();
        Assert.Equal("A", (await directory.GetAsync("a", Ct))!.Name);
        await runtime.UnmountAsync("tenancy", ScopeKey.Global, Ct);
        Assert.ThrowsAny<Exception>(() => consumer.Context!.Tenancy());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => directory.GetAsync("a", Ct).AsTask());
    }
    private static PluginDefinition Definition(string id, IKunPlugin plugin, IReadOnlyList<ServiceKey> provides) => new(
        new PluginEntry(id, "qian." + id, "1.0.0", ScopeKey.Global, 0, JsonSerializer.SerializeToElement(new { })), plugin, provides);
    private sealed class Consumer : IKunPlugin
    {
        public IPluginContext? Context { get; private set; }
        public IReadOnlyList<ServiceKey> Inject => [TenancyDefinition.Key];
        public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct) { Context = ctx; return ValueTask.CompletedTask; }
    }
    private IHost Host(Kun.Core.MultiTenancy.ITenantContext? tenant = null, bool withTenantEvents = true)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<Kun.Core.MultiTenancy.ITenantContext>(tenant ?? new AsyncLocalTenantContext()); builder.Services.AddKunEventBus(registrar => registrar.RegisterTenancyEvents()); builder.Services.AddKunMediator(builder => { if (withTenantEvents) builder.AddKunTenancyEvents(); }); builder.Services.AddKunEvents();
        builder.Services.AddKunData<TenancyDbContext>((_, options) => options.UseNpgsql(postgres.AppConnectionString).UseKunSchema(TenancyDbContext.Schema));
        return builder.Build();
    }
    private async Task Prepare(IHost host)
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
        var sql = db.GetService<IMigrator>().GenerateScript();
        await using var admin = new NpgsqlConnection(postgres.ConnectionString); await admin.OpenAsync(Ct);
        await using var create = new NpgsqlCommand("DROP SCHEMA IF EXISTS plugin_qian_tenancy CASCADE;\n" + sql + "\nGRANT USAGE ON SCHEMA plugin_qian_tenancy TO qian_app; GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA plugin_qian_tenancy TO qian_app;", admin);
        await create.ExecuteNonQueryAsync(Ct);
    }
}
