using System.Text;
using Kun.EventBus.RabbitMQ;
using Kun.Testing.Containers;
using RabbitMQ.Client;

namespace Kun.EventBus.IntegrationTests;

/// <summary>死信拓扑的 broker 侧行为（真实 RabbitMQ 4）：投递上限触发的死信按死信队列名转入本订阅的死信队列；at-least-once 下死信目标不可达时消息滞留源队列。</summary>
public sealed class DeadLetterTopologyTests(RabbitMqFixture rabbit) : IClassFixture<RabbitMqFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task 竞争队列被反复放回达到投递上限后_broker只把消息转入本订阅的死信队列()
    {
        var service = "kun.events-tests.d" + Guid.NewGuid().ToString("N")[..8];
        await using var connection = await new ConnectionFactory { Uri = new Uri(rabbit.ConnectionString) }.CreateConnectionAsync(Ct);
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), Ct);
        var crashing = await RabbitTopology.DeclareSubscriptionAsync(channel, service, "crashing", ["tests.ping.sent"], Ct);
        var healthy = await RabbitTopology.DeclareSubscriptionAsync(channel, service, "healthy", ["tests.ping.sent"], Ct);
        await channel.BasicPublishAsync(KunEventTopology.Exchange, "tests.ping.sent", mandatory: true, new BasicProperties { MessageId = "crash-loop" },
            Encoding.UTF8.GetBytes("{}"), Ct);

        // 崩溃循环：每次取到消息后通道直接断开、不确认（等价于处理中途进程退出）。RabbitMQ 4 的 quorum 队列只对这种「消费者消失」计投递次数，
        // basic.nack 放回不计（只记 x-acquired-count），所以消费端停机时的放回不会耗掉投递上限。
        var deliveries = 0;
        var deadLetter = KunEventTopology.DeadLetterQueue(service, "crashing");
        for (var round = 0; round < 50 && await CountAsync(channel, deadLetter) == 0; round++)
        {
            await using var consumer = await connection.CreateChannelAsync(cancellationToken: Ct);
            if (await consumer.BasicGetAsync(crashing, autoAck: false, Ct) is not null) deliveries++;
            else await Task.Delay(50, Ct);
        }
        Assert.Equal(RabbitTopology.DeliveryLimit + 1, deliveries);
        Assert.Equal(1, await CountAsync(channel, KunEventTopology.DeadLetterQueue(service, "crashing")));
        // 死信按死信队列名精确路由：订阅同一 subject 的另一个订阅既不会收到这条死信，自己的副本也不受影响。
        Assert.Equal(0, await CountAsync(channel, KunEventTopology.DeadLetterQueue(service, "healthy")));
        Assert.Equal(1, await CountAsync(channel, healthy));
        var dead = await channel.BasicGetAsync(KunEventTopology.DeadLetterQueue(service, "crashing"), autoAck: true, Ct);
        Assert.Equal(("crash-loop", KunEventTopology.DeadLetterExchange), (dead!.BasicProperties.MessageId, dead.Exchange));
    }

    [Fact]
    public async Task 竞争队列的nack放回不计入投递上限_放回投递上限三倍次数后消息仍在源队列_死信队列为空()
    {
        // 这是消费端要自己给「转发失败 → 放回」加上界的依据（S1-EVT-004）：broker 的 x-delivery-limit 兜不住 nack 放回的循环。
        var service = "kun.events-tests.n" + Guid.NewGuid().ToString("N")[..8];
        await using var connection = await new ConnectionFactory { Uri = new Uri(rabbit.ConnectionString) }.CreateConnectionAsync(Ct);
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), Ct);
        var queue = await RabbitTopology.DeclareSubscriptionAsync(channel, service, "requeue", ["tests.ping.sent"], Ct);
        await channel.BasicPublishAsync(KunEventTopology.Exchange, "tests.ping.sent", mandatory: true, new BasicProperties { MessageId = "requeue-loop" },
            Encoding.UTF8.GetBytes("{}"), Ct);

        var rounds = RabbitTopology.DeliveryLimit * 3;
        for (var round = 0; round < rounds; round++)
        {
            // 放回由 quorum 队列异步处理，取不到时稍等再取；deadline 防止消息真被死信后无限等待。
            var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
            BasicGetResult? message;
            while ((message = await channel.BasicGetAsync(queue, autoAck: false, Ct)) is null)
            {
                Assert.True(DateTimeOffset.UtcNow < deadline, "第 " + (round + 1) + " 次没有取到被放回的消息");
                await Task.Delay(20, Ct);
            }
            Assert.Equal("requeue-loop", message.BasicProperties.MessageId);
            await channel.BasicNackAsync(message.DeliveryTag, multiple: false, requeue: true, Ct);
        }
        // 最后一次放回同样是异步的：等它回到就绪状态。消息在源队列里就不可能同时在死信队列里，此后死信队列为空才有意义。
        var settled = DateTimeOffset.UtcNow.AddSeconds(30);
        while (await CountAsync(channel, queue) != 1)
        {
            Assert.True(DateTimeOffset.UtcNow < settled, "最后一次放回的消息没有回到源队列");
            await Task.Delay(20, Ct);
        }
        Assert.Equal(0, await CountAsync(channel, KunEventTopology.DeadLetterQueue(service, "requeue")));
    }

    [Fact]
    public async Task at_least_once死信目标没有绑定队列时_消息滞留在源队列而不是丢失_所以死信队列先于主队列声明()
    {
        var service = "kun.events-tests.o" + Guid.NewGuid().ToString("N")[..8];
        var queue = KunEventTopology.SubscriptionQueue(service, "orphan");
        await using var connection = await new ConnectionFactory { Uri = new Uri(rabbit.ConnectionString) }.CreateConnectionAsync(Ct);
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), Ct);
        await RabbitTopology.DeclareExchangesAsync(channel, Ct);
        // 与竞争队列同样的死信参数，但死信路由键指向一个没有任何队列绑定的名字。
        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, new Dictionary<string, object?>
        {
            ["x-queue-type"] = "quorum",
            ["x-dead-letter-exchange"] = KunEventTopology.DeadLetterExchange,
            ["x-dead-letter-routing-key"] = KunEventTopology.DeadLetterQueue(service, "orphan"),
            ["x-dead-letter-strategy"] = "at-least-once",
            ["x-overflow"] = "reject-publish",
        }, cancellationToken: Ct);
        await channel.BasicPublishAsync("", queue, mandatory: true, new BasicProperties { MessageId = "orphan" }, Encoding.UTF8.GetBytes("{}"), Ct);
        var message = await channel.BasicGetAsync(queue, autoAck: false, Ct);
        await channel.BasicRejectAsync(message!.DeliveryTag, requeue: false, Ct);

        // quorum 队列的两个统计值异步更新。拒绝后可能短暂同时读到 messages=1、messages_dlx=1。
        // rabbitmqctl list_queues 没有 messages_dlx 一列，必须在同一次 eval 中核对两个最终值。
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        string snapshot;
        do
        {
            var info = await rabbit.Container.ExecAsync(["rabbitmqctl", "eval",
                "{ok, Q} = rabbit_amqqueue:lookup(rabbit_misc:r(<<\"/\">>, queue, <<\"" + queue + "\">>)), rabbit_amqqueue:info(Q, [messages, messages_dlx])."], Ct);
            Assert.Equal(0, info.ExitCode);
            snapshot = info.Stdout;
            if (snapshot.Contains("{messages,0}", StringComparison.Ordinal) && snapshot.Contains("{messages_dlx,1}", StringComparison.Ordinal))
                break;
            await Task.Delay(250, Ct);
        } while (DateTimeOffset.UtcNow < deadline);
        Assert.Contains("{messages,0}", snapshot, StringComparison.Ordinal);
        Assert.Contains("{messages_dlx,1}", snapshot, StringComparison.Ordinal);
    }

    private static async Task<long> CountAsync(IChannel channel, string queue) => (await channel.QueueDeclarePassiveAsync(queue, Ct)).MessageCount;
}
