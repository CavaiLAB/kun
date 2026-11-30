using System.Text;
using Kun.Authorization.Rbac;
using Kun.Core.MultiTenancy;
using Kun.EntityFrameworkCore;
using Kun.EventBus;
using Kun.Testing.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Kun.Sample.Crm.Tests;

// 消费端联调（S1-EVT-002）：参考宿主（Kun 多租户生产模式、受限应用角色 + RLS）经真实 RabbitMQ 与 Redis 消费自己发布的客户建档事件。
public sealed partial class EventTests
{
    [Fact]
    public async Task 消费端handler内租户为事件租户_EF查询自动带tenant_id过滤且只读到本租户_两个租户并发互不串()
    {
        await using var rabbit = new RabbitMqFixture();
        await rabbit.InitializeAsync(TestContext.Current.CancellationToken);
        await using var redis = new RedisFixture();
        await redis.InitializeAsync(TestContext.Current.CancellationToken);
        var probe = new TenantProbe();
        await using var host = await Start(events: rabbit.ConnectionString, configure: builder => ConsumeWithProbe(builder, redis, probe, peer: true));
        await ConsumingAsync(rabbit, CustomerCreatedQueue, TenantProbeQueue, TenantPeerQueue);
        var receipts = host.App.Services.GetRequiredService<CustomerCreatedReceipts>();
        // 测试宿主只给 B 的写客户端使用者角色；这里经同一个真实角色存储授予 Owner，B 才能建客户、发出自己的事件。
        var tenancy = host.App.Services.GetRequiredService<ITenantContext>();
        using (tenancy.BeginScope(Guid.ParseExact(B, "D")))
            await new PostgresTenantRoleStore(host.App.Services.GetRequiredService<IDataService>(), tenancy).AssignAsync("tenant.owner", "service", Writer, "test-bootstrap", Ct);

        // B 先有一位客户；随后 A、B 并发各建一位，三条事件经 Outbox → RabbitMQ → 订阅器各自回到自己的租户。
        var seed = await CreateAsync(host, B, "consumer-b-seed");
        await UntilAsync(() => probe.Seen.Count == 1 && probe.PeerSeen.Count == 1 && receipts.Items.Count == 1, "B 的第一条事件没有处理完\n" + host.FailureEvidence);
        // 同一订阅内的消息依次处理，两个租户的事件只能在不同订阅里同时处理：探针与对端两个订阅之间设屏障，
        // 让一边停在一个租户的事件里、另一边进入另一个租户的事件，两边在重叠期间各自读租户上下文并做 EF 查询。
        probe.Overlap.Arm();
        var concurrent = await Task.WhenAll(CreateAsync(host, A, "consumer-a"), CreateAsync(host, B, "consumer-b"));
        await UntilAsync(() => probe.Seen.Count == 3 && probe.PeerSeen.Count == 3 && receipts.Items.Count == 3, "并发的两条事件没有处理完\n" + host.FailureEvidence);
        var owners = new Dictionary<Guid, string> { [seed.Id] = B, [concurrent[0].Id] = A, [concurrent[1].Id] = B };

        foreach (var seen in probe.Seen.Concat(probe.PeerSeen))
        {
            var tenant = owners[seen.CustomerId];
            Assert.Equal((tenant, tenant, Guid.Parse(tenant)), (seen.Tenant, seen.ContextTenant, seen.EnvelopeTenant));
            // EF 全局过滤器按回灌的租户生成条件：WHERE 里有 tenant_id 与参数的比较，参数值就是该租户。去掉全局过滤器时 SQL 没有这条谓词，
            // 而行级安全照样只返回本租户的行，所以结果断言区分不了，必须看 SQL。
            Assert.True(FilterTenant(seen.Sql) == tenant, "WHERE 里没有以本租户为参数值的 tenant_id 谓词：\n" + seen.Sql);
            Assert.All(seen.Rows, row => Assert.Equal(tenant, row.TenantId));
            Assert.Contains(seen.Rows, row => row.Id == seen.CustomerId);
            Assert.DoesNotContain(seen.Rows, row => owners.TryGetValue(row.Id, out var owner) && owner != tenant);
            Assert.Equal(("qian.sample.crm", Writer), (seen.Producer, seen.Actor));
        }
        // 重叠确实发生：探针停在一个租户的事件里时，对端处理着另一个租户的事件，两边的观察都取自重叠期间，且各自只见本租户。
        var overlapping = probe.Seen.Concat(probe.PeerSeen).Where(seen => seen.DuringOverlap).ToArray();
        Assert.Equal(2, overlapping.Length);
        Assert.Equal([A, B], overlapping.Select(seen => owners[seen.CustomerId]).Order());
        Assert.Equal(1, probe.Seen.Count(seen => seen.DuringOverlap));
        Assert.Empty(probe.Overlap.Timeouts);
        // 参考宿主自己的订阅同样在事件租户里读回了客户；每条事件在三个订阅里都经 ITenantContextPropagator 进入，授权租户即信封租户。
        // 瞬时重试会让同一订阅再进入一次，所以按事件去重比较，不比总次数。
        Assert.Equal(owners.OrderBy(pair => pair.Key), receipts.Items.Select(receipt => KeyValuePair.Create(receipt.CustomerId, receipt.TenantId)).OrderBy(pair => pair.Key));
        Assert.All(probe.Scopes, scope => Assert.Null(scope.Rejected));
        Assert.Equal(probe.Seen.Select(seen => (seen.EventId, Guid.Parse(owners[seen.CustomerId]))).Order(),
            probe.Scopes.Select(scope => (scope.EventId!.Value, scope.Authorized)).Distinct().Order());
        Assert.All(probe.Scopes.GroupBy(scope => scope.EventId), entries => Assert.True(entries.Count() >= 3, entries.Key + " 只经传播器进入了 " + entries.Count() + " 次"));
        // 幂等记录在 handler 返回之后才写入，handler 里记下观察不代表键已经写好：等到键出现再断言。
        await using var keys = await ConnectionMultiplexer.ConnectAsync(redis.ConnectionString);
        var expected = probe.Seen.SelectMany(seen => ProbedSubscriptions.Select(subscription => "idemp:qian.sample.crm." + subscription + ":" + seen.EventId)).ToArray();
        await UntilAsync(async () => (await Task.WhenAll(expected.Select(key => keys.GetDatabase().KeyExistsAsync(key)))).All(exists => exists), "幂等记录没有全部写入");
    }

    [Fact]
    public async Task 消费端经ITenantContextPropagator回灌信封租户_缺失重复与头不一致及平台级都fail_closed_不进handler不记幂等不重投()
    {
        await using var rabbit = new RabbitMqFixture();
        await rabbit.InitializeAsync(TestContext.Current.CancellationToken);
        await using var redis = new RedisFixture();
        await redis.InitializeAsync(TestContext.Current.CancellationToken);
        var probe = new TenantProbe();
        await using var host = await Start(events: rabbit.ConnectionString, configure: builder => ConsumeWithProbe(builder, redis, probe));
        await ConsumingAsync(rabbit, CustomerCreatedQueue, TenantProbeQueue);

        // 正例：handler 内读到的租户就是发送方的租户上下文（A 的令牌），经传播器进入。
        var customer = await CreateAsync(host, A, "propagated");
        await UntilAsync(() => probe.Seen.Count == 1, "A 的事件没有处理完\n" + host.FailureEvidence);
        var positive = Assert.Single(probe.Seen);
        Assert.Equal(A, positive.Tenant);
        Assert.Contains(probe.Scopes, scope => scope.EventId == positive.EventId && scope.Authorized == Guid.Parse(A) && scope.Rejected is null);

        // 反例：绕过 Outbox 发布器直接发到 qian.events，消息体或 AMQP 头的 tenant_id 不满足契约。
        var crafted = new (string Name, KunEventEnvelope Envelope, Func<string, string> Body, string? Header)[]
        {
            ("missing", Envelope(customer.Id, A), json => Without(json, "tenant_id"), A),
            ("missing-header", Envelope(customer.Id, A), json => json, null),
            ("duplicate", Envelope(customer.Id, A), json => WithDuplicateTenant(json, A), A),
            ("mismatch", Envelope(customer.Id, A), json => json, B),
            ("platform", Envelope(customer.Id, null), json => json, null),
        };
        foreach (var (_, envelope, body, header) in crafted) await RawPublishAsync(rabbit, envelope, body(envelope.ToJson()), header);
        var probeDeadLetter = KunEventTopology.DeadLetterQueue("qian.sample.crm", "tenant-probe");
        await UntilAsync(async () => await MessagesAsync(rabbit, probeDeadLetter) == crafted.Length, "反例没有全部进死信队列");
        await UntilAsync(async () => await MessagesAsync(rabbit, KunEventTopology.DeadLetterQueue("qian.sample.crm", "customer-created")) == crafted.Length,
            "参考宿主自己的订阅没有拒绝反例");
        // 结束态：两个主队列的 messages（就绪加未确认）都为 0，反例在死信队列里，之后不会再有投递。
        await UntilAsync(async () => await MessagesAsync(rabbit, TenantProbeQueue) == 0 && await MessagesAsync(rabbit, CustomerCreatedQueue) == 0, "主队列没有清空");

        Assert.Single(probe.Seen);
        Assert.Equal(0, await MessagesAsync(rabbit, TenantProbeQueue));
        var dead = await DrainAsync(rabbit, probeDeadLetter);
        Assert.Equal(crafted.Select(item => item.Envelope.EventId.ToString("D")).Order(), dead.Select(message => message.BasicProperties.MessageId!).Order());
        var reasons = dead.ToDictionary(message => Guid.Parse(message.BasicProperties.MessageId!), message => Encoding.UTF8.GetString((byte[])message.BasicProperties.Headers!["x-qian-reason"]!));
        Assert.Equal(["invalid_envelope", "tenant_mismatch", "tenant_rejected", "tenant_mismatch", "platform_event"], crafted.Select(item => reasons[item.Envelope.EventId]));
        // 原文里两个 tenant_id 的那条由传播器判定拒绝（两个订阅各进入一次）；其余在进入租户之前就被信封或 AMQP 头的核对拦下，传播器没有被调用。
        var duplicate = crafted[2].Envelope.EventId;
        var denied = probe.Scopes.Where(scope => scope.EventId == duplicate).ToArray();
        Assert.Equal(2, denied.Length);
        Assert.All(denied, scope => Assert.Equal((Guid.Parse(A), nameof(Kun.Errors.ErrorException)), (scope.Authorized, scope.Rejected)));
        Assert.DoesNotContain(probe.Scopes, scope => crafted.Where(item => item.Name != "duplicate").Any(item => item.Envelope.EventId == scope.EventId));
        await using var keys = await ConnectionMultiplexer.ConnectAsync(redis.ConnectionString);
        foreach (var (_, envelope, _, _) in crafted)
        {
            Assert.False(await keys.GetDatabase().KeyExistsAsync("idemp:qian.sample.crm.tenant-probe:" + envelope.EventId));
            Assert.False(await keys.GetDatabase().KeyExistsAsync("idemp:qian.sample.crm.customer-created:" + envelope.EventId));
        }
    }
}
