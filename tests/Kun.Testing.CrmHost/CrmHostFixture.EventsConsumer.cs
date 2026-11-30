using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Kun.Core.MultiTenancy;
using Kun.EntityFrameworkCore;
using Kun.EventBus;
using Kun.EventBus.RabbitMQ;
using Kun.MultiTenancy;
using Kun.MultiTenancy.Abstractions;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using StackExchange.Redis;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    private protected static readonly string CustomerCreatedQueue = KunEventTopology.SubscriptionQueue("qian.sample.crm", "customer-created");
    private protected static readonly string TenantProbeQueue = KunEventTopology.SubscriptionQueue("qian.sample.crm", "tenant-probe");
    private protected static readonly string TenantPeerQueue = KunEventTopology.SubscriptionQueue("qian.sample.crm", "tenant-peer");
    private protected static readonly string[] ProbedSubscriptions = ["tenant-probe", "tenant-peer", "customer-created"];
}

public abstract partial class CrmHostFixture
{
    // 用例的探针订阅与计数传播器先于参考宿主自己的装配登记：同一服务名追加订阅，传播器以 TryAdd 让位给这里的包装。peer 再加一个对端订阅，与探针之间设屏障。
    private protected static void ConsumeWithProbe(WebApplicationBuilder builder, RedisFixture redis, TenantProbe probe, bool peer = false)
    {
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Redis"] = redis.ConnectionString });
        builder.Services.AddSingleton(probe);
        builder.Services.AddSingleton<ITenantContextPropagator>(sp => new RecordingPropagator(new TenantContextPropagator(sp.GetRequiredService<ITenantContext>()), probe));
        builder.Services.AddKunEventsSubscriber("qian.sample.crm", subscriber =>
        {
            subscriber.Subscribe<CrmCustomerCreated, TenantProbeHandler>("tenant-probe");
            if (peer) subscriber.Subscribe<CrmCustomerCreated, TenantPeerHandler>("tenant-peer");
        }, options => options.RetryBaseDelay = TimeSpan.FromMilliseconds(100));
    }

    // ToQueryString 把参数写成「-- @名字='值'」注释行；取 WHERE 里与 tenant_id 比较的参数，返回它的值，没有这条谓词时为 null。
    private protected static string? FilterTenant(string sql)
    {
        var where = Regex.Match(sql, @"\bWHERE\b(?<predicate>[\s\S]*?)(?:\bORDER BY\b|$)");
        var comparison = Regex.Match(where.Success ? where.Groups["predicate"].Value : "", @"\btenant_id\b\s*=\s*(?<parameter>@\w+)");
        if (!comparison.Success) return null;
        var value = Regex.Match(sql, "^-- " + Regex.Escape(comparison.Groups["parameter"].Value) + "='(?<value>[^']*)'", RegexOptions.Multiline);
        return value.Success ? value.Groups["value"].Value : null;
    }

    private protected static async Task<CustomerItem> CreateAsync(RunningApp host, string tenant, string name)
    {
        using var response = await host.Post(tenant, new CreateCustomerCommand(Guid.CreateVersion7(), name));
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct) + "\n" + host.FailureEvidence);
        return (await response.Content.ReadFromJsonAsync<CustomerItem>(Ct))!;
    }

    private protected static KunEventEnvelope Envelope(Guid customerId, string? tenant)
    {
        var occurredAt = DateTimeOffset.UtcNow;
        return new KunEventEnvelope
        {
            Version = KunEventEnvelope.CurrentVersion,
            EventId = Guid.CreateVersion7(occurredAt),
            Subject = "crm.customer.created",
            Type = CrmEvents.CustomerCreated,
            OccurredAt = occurredAt,
            TenantId = tenant is null ? null : Guid.Parse(tenant),
            Producer = "qian.sample.crm",
            Actor = EventActor.Service(Writer),
            TraceParent = "00-" + ActivityTraceId.CreateRandom().ToHexString() + "-" + ActivitySpanId.CreateRandom().ToHexString() + "-01",
            Payload = JsonSerializer.SerializeToElement(new CrmCustomerCreated(customerId), CrmCommandJson.Default.CrmCustomerCreated),
        };
    }

    private protected static string Without(string json, string field)
    {
        var node = JsonNode.Parse(json)!.AsObject();
        node.Remove(field);
        return node.ToJsonString();
    }

    private protected static string WithDuplicateTenant(string json, string tenant)
    {
        var text = Without(json, "tenant_id");
        return text[..^1] + ",\"tenant_id\":\"" + tenant + "\",\"tenant_id\":\"" + tenant + "\"}";
    }

    private protected static async Task RawPublishAsync(RabbitMqFixture rabbit, KunEventEnvelope envelope, string body, string? tenantHeader)
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(rabbit.ConnectionString) }.CreateConnectionAsync(Ct);
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), Ct);
        var headers = new Dictionary<string, object?> { ["traceparent"] = envelope.TraceParent };
        if (tenantHeader is not null) headers["tenant_id"] = tenantHeader;
        var properties = new BasicProperties
        {
            MessageId = envelope.EventId.ToString("D"),
            Type = envelope.Type,
            AppId = envelope.Producer,
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent,
            Headers = headers,
        };
        await channel.BasicPublishAsync(KunEventTopology.Exchange, envelope.Subject, mandatory: true, properties, Encoding.UTF8.GetBytes(body), Ct);
    }

    private protected static async Task ConsumingAsync(RabbitMqFixture rabbit, params string[] queues)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (true)
        {
            var listing = await rabbit.Container.ExecAsync(["rabbitmqctl", "list_queues", "-q", "name", "consumers"], Ct);
            var consumers = Rows(listing.Stdout).ToDictionary(row => row.Name, row => row.Count);
            if (queues.All(queue => consumers.GetValueOrDefault(queue) > 0)) return;
            if (DateTimeOffset.UtcNow > deadline) Assert.Fail("订阅器没有开始消费：\n" + listing.Stdout);
            await Task.Delay(100, Ct);
        }
    }

    private protected static async Task<long> MessagesAsync(RabbitMqFixture rabbit, string queue)
    {
        var listing = await rabbit.Container.ExecAsync(["rabbitmqctl", "list_queues", "-q", "name", "messages"], Ct);
        return Rows(listing.Stdout).ToDictionary(row => row.Name, row => row.Count).GetValueOrDefault(queue);
    }

    // rabbitmqctl 4 即使带 -q 也输出表头行，按第二列能否解析为数字跳过它。
    private protected static IEnumerable<(string Name, long Count)> Rows(string stdout) => stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(line => line.Split('\t', StringSplitOptions.TrimEntries))
        .Where(cells => cells.Length == 2 && long.TryParse(cells[1], System.Globalization.CultureInfo.InvariantCulture, out _))
        .Select(cells => (cells[0], long.Parse(cells[1], System.Globalization.CultureInfo.InvariantCulture)));

    private protected static async Task<List<BasicGetResult>> DrainAsync(RabbitMqFixture rabbit, string queue)
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(rabbit.ConnectionString) }.CreateConnectionAsync(Ct);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Ct);
        var messages = new List<BasicGetResult>();
        while (await channel.BasicGetAsync(queue, autoAck: true, Ct) is { } message) messages.Add(message);
        return messages;
    }

    private protected static Task UntilAsync(Func<bool> condition, string because) => UntilAsync(() => Task.FromResult(condition()), because);

    private protected static async Task UntilAsync(Func<Task<bool>> condition, string because)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (!await condition())
        {
            if (DateTimeOffset.UtcNow > deadline) Assert.Fail(because);
            await Task.Delay(50, Ct);
        }
    }

    private protected sealed record ProbeRow(Guid Id, string? TenantId);

    private protected sealed record TenantObservation(Guid EventId, Guid CustomerId, string? Tenant, string? ContextTenant, Guid? EnvelopeTenant, string Sql,
        IReadOnlyList<ProbeRow> Rows, string Producer, string Actor, bool DuringOverlap);

    private protected sealed record ScopeEntry(Guid? EventId, Guid Authorized, string? Rejected);

    private protected sealed class TenantProbe
    {
        public ConcurrentQueue<TenantObservation> Seen { get; } = new();
        public ConcurrentQueue<TenantObservation> PeerSeen { get; } = new();
        public ConcurrentQueue<ScopeEntry> Scopes { get; } = new();
        public OverlapBarrier Overlap { get; } = new();
    }

    /// <summary>
    /// 探针与对端两个订阅之间的屏障，Arm 之后生效一次：探针进入一个事件后等待，直到对端进入另一个租户的事件（重叠）；对端第一次进入时先等探针进入，
    /// 免得对端把两条事件都处理完探针还没开始；重叠时两边各自观察，都观察完才一起离开，于是两次观察都发生在对方仍在另一个租户的 handler 里时。
    /// 等待超过 30 秒只记一条超时并放行，由用例断言失败，不让 handler 抛出触发重试。
    /// </summary>
    private protected sealed class OverlapBarrier
    {
        private readonly Lock _gate = new();
        private readonly TaskCompletionSource _probeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _met = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _probeObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _peerObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _armed;
        private string? _probeInside;
        private string? _peerInside;

        public ConcurrentQueue<string> Timeouts { get; } = new();

        public void Arm() => _armed = true;

        // 探针：返回是否处在重叠里；观察完调用 ProbeObservedAsync 再离开。
        public async Task<bool> ProbeEnterAsync(string tenant)
        {
            if (!_armed || _met.Task.IsCompleted) return false;
            lock (_gate) { _probeInside = tenant; Check(); }
            _probeEntered.TrySetResult();
            await WaitAsync(_met.Task, "探针等对端进入另一个租户的事件");
            return true;
        }

        public async Task ProbeObservedAsync()
        {
            _probeObserved.TrySetResult();
            await WaitAsync(_peerObserved.Task, "探针等对端观察完");
            lock (_gate) _probeInside = null;
        }

        // 对端：返回是否处在重叠里；不重叠时照常处理并离开，让它能走到下一个租户的事件。
        public async Task<bool> PeerEnterAsync(string tenant)
        {
            if (!_armed || _met.Task.IsCompleted) return false;
            await WaitAsync(_probeEntered.Task, "对端等探针进入事件");
            lock (_gate) { _peerInside = tenant; Check(); }
            if (!_met.Task.IsCompleted)
            {
                lock (_gate) _peerInside = null;
                return false;
            }
            return true;
        }

        public async Task PeerObservedAsync()
        {
            _peerObserved.TrySetResult();
            await WaitAsync(_probeObserved.Task, "对端等探针观察完");
            lock (_gate) _peerInside = null;
        }

        private void Check()
        {
            if (_probeInside is not null && _peerInside is not null && _probeInside != _peerInside) _met.TrySetResult();
        }

        private async Task WaitAsync(Task task, string what)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (TimeoutException) { Timeouts.Enqueue(what); }
        }
    }

    // 探针 handler：在订阅器回灌的租户里查客户表，记下租户上下文、EF 生成的 SQL 与结果；与对端之间经屏障制造跨租户重叠。
    private protected sealed class TenantProbeHandler(IDataService data, ITenantContext tenant, KunEventDelivery delivery, TenantProbe probe) : IIntegrationEventHandler<CrmCustomerCreated>
    {
        public async ValueTask HandleAsync(CrmCustomerCreated @event, MessageContext context, CancellationToken cancellationToken = default)
        {
            var overlap = await probe.Overlap.ProbeEnterAsync(Assert.IsType<Guid>(tenant.TenantId).ToString("D"));
            probe.Seen.Enqueue(await ObserveAsync(data, tenant, delivery, @event, context, overlap, cancellationToken));
            if (overlap) await probe.Overlap.ProbeObservedAsync();
        }
    }

    // 对端 handler：与探针相同的观察，记在 PeerSeen。
    private protected sealed class TenantPeerHandler(IDataService data, ITenantContext tenant, KunEventDelivery delivery, TenantProbe probe) : IIntegrationEventHandler<CrmCustomerCreated>
    {
        public async ValueTask HandleAsync(CrmCustomerCreated @event, MessageContext context, CancellationToken cancellationToken = default)
        {
            var overlap = await probe.Overlap.PeerEnterAsync(Assert.IsType<Guid>(tenant.TenantId).ToString("D"));
            probe.PeerSeen.Enqueue(await ObserveAsync(data, tenant, delivery, @event, context, overlap, cancellationToken));
            if (overlap) await probe.Overlap.PeerObservedAsync();
        }
    }

    private protected static async Task<TenantObservation> ObserveAsync(IDataService data, ITenantContext tenant, KunEventDelivery delivery, CrmCustomerCreated @event, MessageContext context,
        bool overlap, CancellationToken cancellationToken)
    {
        await using var session = await data.OpenAsync<CrmDbContext>(cancellationToken);
        var query = session.Context.Customers.AsNoTracking().OrderBy(customer => customer.Id).Select(customer => new ProbeRow(customer.Id, customer.TenantId));
        var rows = await query.ToListAsync(cancellationToken);
        return new TenantObservation(context.MessageId, @event.CustomerId, tenant.TenantId?.ToString("D"), context.TenantId, delivery.Envelope.TenantId, query.ToQueryString(),
            rows, delivery.Envelope.Producer, delivery.Envelope.Actor.Id, overlap);
    }

    // 包装真实的 TenantContextPropagator，只记录消费端每次进入的授权租户与结果，判定仍由真实实现做。
    private protected sealed class RecordingPropagator(ITenantContextPropagator inner, TenantProbe probe) : ITenantContextPropagator
    {
        public JsonElement Write(JsonElement carrier) => inner.Write(carrier);

        public IReadOnlyDictionary<string, string> WriteHeaders() => inner.WriteHeaders();

        public IDisposable BeginScope(JsonElement carrier, Guid authorizedTenantId)
        {
            Guid? eventId = carrier.ValueKind == JsonValueKind.Object && carrier.TryGetProperty("event_id", out var id) && id.TryGetGuid(out var parsed) ? parsed : null;
            try
            {
                var scope = inner.BeginScope(carrier, authorizedTenantId);
                probe.Scopes.Enqueue(new ScopeEntry(eventId, authorizedTenantId, null));
                return scope;
            }
            catch (Exception error)
            {
                probe.Scopes.Enqueue(new ScopeEntry(eventId, authorizedTenantId, error.GetType().Name));
                throw;
            }
        }

        public IDisposable BeginScope(IEnumerable<KeyValuePair<string, string>> headers, Guid authorizedTenantId) => inner.BeginScope(headers, authorizedTenantId);
    }
}
