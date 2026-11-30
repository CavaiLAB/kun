using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kun.Audit;
using Kun.Authorization.Rbac;
using Kun.Core.MultiTenancy;
using Kun.EntityFrameworkCore;
using Kun.Runtime;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Kun.Sample.Crm.Tests;

public sealed partial class CommandTests(PostgresFixture postgres) : CrmHostFixture(postgres), IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task 真实HTTP创建经租户RBAC与审计监听_客户回执Outbox和审计同时提交_重复输入幂等()
    {
        await using var host = await Start();
        var key = Guid.CreateVersion7(); var input = new CreateCustomerCommand(key, "customer-private-sentinel");
        using var response = await host.Post(A, input); Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        var customer = await response.Content.ReadFromJsonAsync<CustomerItem>(Ct); Assert.NotNull(customer); Assert.Equal(A, customer.TenantId);
        var data = host.App.Services.GetRequiredService<IDataService>(); var tenant = host.App.Services.GetRequiredService<ITenantContext>();
        using (tenant.BeginScope(Guid.ParseExact(A, "D")))
        {
            await using var session = await data.OpenAsync<CrmDbContext>(Ct);
            Assert.Equal(customer.Id, Assert.Single(await session.Context.Customers.ToListAsync(Ct)).Id);
            Assert.Single(await session.Context.CustomerReceipts.ToListAsync(Ct)); Assert.Single(await session.Context.OutboxMessages.ToListAsync(Ct));
            var audit = host.App.Services.GetRequiredService<CrmCommandRuntime>().Source().Audit();
            var record = Assert.Single(await audit.ReadAsync(0, 10, cancellationToken: Ct));
            Assert.Equal("qian.sample.crm/customer.create", record.Record.CapabilityId); Assert.Equal("service", record.Record.ActorType); Assert.Equal(Writer, record.Record.ActorId);
            var projected = JsonSerializer.SerializeToElement(new { idempotencyKey = key, name = "[REDACTED]" });
            var expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(AuditCanonicalizer.Canonicalize(projected))));
            Assert.Equal(expectedHash, record.Record.InputHash);
            Assert.DoesNotContain("customer-private-sentinel", JsonSerializer.Serialize(record.Record));
            Assert.Equal(new AuditChainVerification(true, 1, null, null), await audit.VerifyAsync(Ct));
        }
        using var retry = await host.Post(A, input); Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal(customer.Id, (await retry.Content.ReadFromJsonAsync<CustomerItem>(Ct))!.Id);
        using var conflict = await host.Post(A, input with { Name = "changed" }); Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using (tenant.BeginScope(Guid.ParseExact(A, "D")))
        {
            await using var session = await data.OpenAsync<CrmDbContext>(Ct);
            Assert.Single(await session.Context.Customers.ToListAsync(Ct)); Assert.Single(await session.Context.CustomerReceipts.ToListAsync(Ct));
            Assert.Single(await session.Context.OutboxMessages.ToListAsync(Ct));
            Assert.Equal(new AuditChainVerification(true, 2, null, null), await host.App.Services.GetRequiredService<CrmCommandRuntime>().Source().Audit().VerifyAsync(Ct));
        }
    }

    [Fact]
    public async Task 审计失败时真实HTTP命令的客户回执和Outbox全部回滚_恢复后链不跳号()
    {
        await using var host = await Start();
        await Admin("CREATE FUNCTION plugin_qian_audit.reject_command() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'forced audit rollback'; END $$; CREATE TRIGGER reject_command BEFORE INSERT ON plugin_qian_audit.audit_entries FOR EACH ROW EXECUTE FUNCTION plugin_qian_audit.reject_command();");
        var input = new CreateCustomerCommand(Guid.CreateVersion7(), "rollback customer");
        using var failed = await host.Post(A, input); Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        using (host.App.Services.GetRequiredService<ITenantContext>().BeginScope(Guid.ParseExact(A, "D")))
        {
            await using var session = await host.App.Services.GetRequiredService<IDataService>().OpenAsync<CrmDbContext>(Ct);
            Assert.Empty(await session.Context.Customers.ToListAsync(Ct)); Assert.Empty(await session.Context.CustomerReceipts.ToListAsync(Ct)); Assert.Empty(await session.Context.OutboxMessages.ToListAsync(Ct));
            Assert.Equal(new AuditChainVerification(true, 0, null, null), await host.App.Services.GetRequiredService<CrmCommandRuntime>().Source().Audit().VerifyAsync(Ct));
        }
        await Admin("DROP TRIGGER reject_command ON plugin_qian_audit.audit_entries;");
        using var recovered = await host.Post(A, input); Assert.Equal(HttpStatusCode.Created, recovered.StatusCode);
        using (host.App.Services.GetRequiredService<ITenantContext>().BeginScope(Guid.ParseExact(A, "D")))
            Assert.Equal(new AuditChainVerification(true, 1, null, null), await host.App.Services.GetRequiredService<CrmCommandRuntime>().Source().Audit().VerifyAsync(Ct));
    }

    [Fact]
    public async Task 正常签名但无授权或租户冻结均不能写入_移除审计后整个入口不可用()
    {
        await using var host = await Start(); var input = new CreateCustomerCommand(Guid.CreateVersion7(), "denied customer");
        using var denied = await host.Post(B, input); Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        await Admin($"UPDATE plugin_qian_tenancy.tenants SET status = 'suspended' WHERE id = '{A}'::uuid;");
        using var suspended = await host.Post(A, input); Assert.Equal(HttpStatusCode.Forbidden, suspended.StatusCode);
        await Admin($"UPDATE plugin_qian_tenancy.tenants SET status = 'active' WHERE id = '{A}'::uuid;");
        await host.App.Services.GetRequiredService<CrmCommandRuntime>().Loader.UnmountAsync("audit", ScopeKey.Global, Ct);
        using var unmounted = await host.Post(A, input); Assert.Equal(HttpStatusCode.NotFound, unmounted.StatusCode);
        using (host.App.Services.GetRequiredService<ITenantContext>().BeginScope(Guid.ParseExact(A, "D")))
        {
            await using var session = await host.App.Services.GetRequiredService<IDataService>().OpenAsync<CrmDbContext>(Ct);
            Assert.Empty(await session.Context.Customers.ToListAsync(Ct)); Assert.Empty(await session.Context.OutboxMessages.ToListAsync(Ct));
        }
    }

    [Fact]
    public async Task 两租户并发使用同一幂等键_业务和审计隔离_事件租户匹配()
    {
        await using var host = await Start(concurrentWrites: true); var tenant = host.App.Services.GetRequiredService<ITenantContext>();
        var data = host.App.Services.GetRequiredService<IDataService>();
        using (tenant.BeginScope(Guid.ParseExact(B, "D"))) await new PostgresTenantRoleStore(data, tenant).AssignAsync("tenant.owner", "service", Writer, "test-bootstrap", Ct);
        var input = new CreateCustomerCommand(Guid.CreateVersion7(), "two tenants");
        var responses = await Task.WhenAll(host.Post(A, input), host.Post(B, input));
        try
        {
            foreach (var response in responses)
            {
                var body = await response.Content.ReadAsStringAsync(Ct);
                using var json = JsonDocument.Parse(body);
                var errorCode = json.RootElement.TryGetProperty("code", out var code) ? code.GetString() : "";
                Assert.True(response.StatusCode == HttpStatusCode.Created, errorCode + "\n" + host.FailureEvidence);
            }
            var first = (await responses[0].Content.ReadFromJsonAsync<CustomerItem>(Ct))!;
            var second = (await responses[1].Content.ReadFromJsonAsync<CustomerItem>(Ct))!;
            Assert.Equal(A, first.TenantId); Assert.Equal(B, second.TenantId); Assert.NotEqual(first.Id, second.Id);
            foreach (var id in new[] { A, B })
            {
                using var scope = tenant.BeginScope(Guid.ParseExact(id, "D")); await using var session = await data.OpenAsync<CrmDbContext>(Ct);
                var row = Assert.Single(await session.Context.Customers.ToListAsync(Ct)); Assert.Equal(id, row.TenantId);
                Assert.Equal(id == A ? first.Id : second.Id, row.Id);
                Assert.Single(await session.Context.CustomerReceipts.ToListAsync(Ct));
                // Kun Outbox 是发布器按服务扫描的传输表；逐项核验路由租户与实际客户，不套用业务列表语义。
                var messages = await session.Context.OutboxMessages.ToListAsync(Ct);
                Assert.Equal(2, messages.Count);
                var message = Assert.Single(messages, item => item.TenantId == id);
                Assert.Contains(row.Id.ToString(), message.Payload, StringComparison.Ordinal);
                Assert.Equal(new AuditChainVerification(true, 1, null, null), await host.App.Services.GetRequiredService<CrmCommandRuntime>().Source().Audit().VerifyAsync(Ct));
            }
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [Fact]
    public async Task 数据库序列化失败经EF包装后仍重试整笔真实HTTP命令()
    {
        await using var host = await Start();
        // 故障注入只验证实际 PG -> EF 包装 -> HTTP 重试路径；真正并发另有保存屏障用例。
        await Admin($"""
            CREATE SEQUENCE plugin_qian_sample_crm.retry_probe;
            GRANT USAGE ON SEQUENCE plugin_qian_sample_crm.retry_probe TO "{host.BusinessRole}";
            CREATE FUNCTION plugin_qian_sample_crm.fail_first_save() RETURNS trigger LANGUAGE plpgsql AS $f$
            BEGIN
              IF nextval('plugin_qian_sample_crm.retry_probe') = 1 THEN
                RAISE EXCEPTION 'test serialization failure' USING ERRCODE = '40001';
              END IF;
              RETURN NEW;
            END $f$;
            CREATE TRIGGER retry_probe BEFORE INSERT ON plugin_qian_sample_crm.customers FOR EACH ROW EXECUTE FUNCTION plugin_qian_sample_crm.fail_first_save();
            """);
        using var response = await host.Post(A, new CreateCustomerCommand(Guid.CreateVersion7(), "retry wrapped failure"));
        Assert.True(response.StatusCode == HttpStatusCode.Created, host.FailureEvidence);
        using var scope = host.App.Services.GetRequiredService<ITenantContext>().BeginScope(Guid.ParseExact(A, "D"));
        await using var session = await host.App.Services.GetRequiredService<IDataService>().OpenAsync<CrmDbContext>(Ct);
        Assert.Single(await session.Context.Customers.ToListAsync(Ct)); Assert.Single(await session.Context.CustomerReceipts.ToListAsync(Ct)); Assert.Single(await session.Context.OutboxMessages.ToListAsync(Ct));
        Assert.Equal(new AuditChainVerification(true, 1, null, null), await host.App.Services.GetRequiredService<CrmCommandRuntime>().Source().Audit().VerifyAsync(Ct));
    }

    [Fact]
    public async Task 同租户同一幂等键并发争用后仍返回同一客户_整笔失败重试()
    {
        await using var host = await Start(concurrentWrites: true);
        var input = new CreateCustomerCommand(Guid.CreateVersion7(), "same tenant race");
        var responses = await Task.WhenAll(host.Post(A, input), host.Post(A, input));
        try
        {
            Assert.All(responses, response => Assert.True(response.StatusCode == HttpStatusCode.Created, host.FailureEvidence));
            var first = (await responses[0].Content.ReadFromJsonAsync<CustomerItem>(Ct))!;
            var second = (await responses[1].Content.ReadFromJsonAsync<CustomerItem>(Ct))!; Assert.Equal(first.Id, second.Id);
            using var scope = host.App.Services.GetRequiredService<ITenantContext>().BeginScope(Guid.ParseExact(A, "D"));
            await using var data = await host.App.Services.GetRequiredService<IDataService>().OpenAsync<CrmDbContext>(Ct);
            Assert.Single(await data.Context.Customers.ToListAsync(Ct)); Assert.Single(await data.Context.CustomerReceipts.ToListAsync(Ct)); Assert.Single(await data.Context.OutboxMessages.ToListAsync(Ct));
            Assert.Equal(new AuditChainVerification(true, 2, null, null), await host.App.Services.GetRequiredService<CrmCommandRuntime>().Source().Audit().VerifyAsync(Ct));
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [Fact]
    public async Task 真实HTTP等待审计链锁时卸载审计会取消执行并回滚业务()
    {
        await using var host = await Start();
        await using var holder = new NpgsqlConnection(Postgres.ConnectionString); await holder.OpenAsync(Ct);
        await using (var acquire = new NpgsqlCommand("SELECT pg_advisory_lock(hashtextextended(@key, 0))", holder))
        { acquire.Parameters.AddWithValue("key", "qian.audit:tenant:" + A); await acquire.ExecuteNonQueryAsync(Ct); }
        var pending = host.Post(A, new CreateCustomerCommand(Guid.CreateVersion7(), "cancelled customer"));
        try
        {
            var waiting = false; var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!waiting && DateTime.UtcNow < deadline)
            {
                await using var inspect = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE wait_event = 'advisory' AND query LIKE '%transaction_tip%')", holder);
                waiting = (bool)(await inspect.ExecuteScalarAsync(Ct))!;
                if (!waiting) await Task.Delay(20, Ct);
            }
            Assert.True(waiting, "必须观察到实际命令已经完成业务保存并在审计函数内等待链锁。");
            await host.App.Services.GetRequiredService<CrmCommandRuntime>().Loader.UnmountAsync("audit", ScopeKey.Global, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
            using var response = await pending.WaitAsync(TimeSpan.FromSeconds(10), Ct); Assert.False(response.IsSuccessStatusCode);
            using var scope = host.App.Services.GetRequiredService<ITenantContext>().BeginScope(Guid.ParseExact(A, "D"));
            var data = host.App.Services.GetRequiredService<IDataService>();
            await using var session = await data.OpenAsync<CrmDbContext>(Ct);
            Assert.Empty(await session.Context.Customers.ToListAsync(Ct)); Assert.Empty(await session.Context.CustomerReceipts.ToListAsync(Ct)); Assert.Empty(await session.Context.OutboxMessages.ToListAsync(Ct));
            await using var audit = await data.OpenAsync<AuditDbContext>(Ct);
            Assert.Equal(0L, await audit.Context.Database.SqlQueryRaw<long>("SELECT count(*) AS \"Value\" FROM plugin_qian_audit.audit_entries").SingleAsync(Ct));
        }
        finally
        {
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock_all()", holder); await release.ExecuteNonQueryAsync(CancellationToken.None);
            if (!pending.IsCompleted) { using var response = await pending.WaitAsync(TimeSpan.FromSeconds(10), Ct); }
        }
    }

    [Fact]
    public async Task 真实查询默认不审计_详情显式Audit后入链_跨租户仍是404()
    {
        await using var host = await Start();
        using var created = await host.Post(A, new CreateCustomerCommand(Guid.CreateVersion7(), "query customer")); Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var customer = (await created.Content.ReadFromJsonAsync<CustomerItem>(Ct))!;
        using var list = await host.Get(A, "/api/customers"); Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Single((await list.Content.ReadFromJsonAsync<CustomerPage>(Ct))!.Items);
        var tenant = host.App.Services.GetRequiredService<ITenantContext>();
        using (tenant.BeginScope(Guid.ParseExact(A, "D"))) Assert.Equal(new AuditChainVerification(true, 1, null, null), await host.App.Services.GetRequiredService<CrmCommandRuntime>().Source().Audit().VerifyAsync(Ct));
        using var detail = await host.Get(A, "/api/customers/" + customer.Id); Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        using var cross = await host.Get(B, "/api/customers/" + customer.Id); Assert.Equal(HttpStatusCode.NotFound, cross.StatusCode);
        using (tenant.BeginScope(Guid.ParseExact(A, "D")))
        {
            var audit = host.App.Services.GetRequiredService<CrmCommandRuntime>().Source().Audit();
            var rows = await audit.ReadAsync(0, 10, cancellationToken: Ct); Assert.Equal(2, rows.Count);
            Assert.Equal("qian.sample.crm/customer.get", rows[1].Record.CapabilityId);
            Assert.Equal(new AuditChainVerification(true, 2, null, null), await audit.VerifyAsync(Ct));
            await using var data = await host.App.Services.GetRequiredService<IDataService>().OpenAsync<CrmDbContext>(Ct);
            Assert.Single(await data.Context.OutboxMessages.ToListAsync(Ct));
        }
        await Admin($"UPDATE plugin_qian_tenancy.tenants SET status = 'suspended' WHERE id = '{A}'::uuid;");
        using var suspended = await host.Get(A, "/api/customers"); Assert.Equal(HttpStatusCode.Forbidden, suspended.StatusCode);
    }
}
