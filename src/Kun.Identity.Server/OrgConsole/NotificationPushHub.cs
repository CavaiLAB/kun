using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Kun.Identity.Server;

internal sealed record NotificationView(Guid Id, string Category, string Title, string Body, string? LinkRoute, string? AuditRef,
    bool IsRead, string EmailStatus, DateTimeOffset CreatedAt)
{
    internal static NotificationView From(NotificationMessageRow row) =>
        new(row.Id, row.Category, row.Title, row.Body, row.LinkRoute, row.AuditRef, row.IsRead, row.EmailStatus, row.CreatedAt);
}

internal sealed record NotificationPush(string? TenantId, Guid? RecipientPersonId, NotificationView? Notification, string? InvitationHash = null, string? Status = null);

internal sealed class NotificationPushHub(IServiceProvider services) : IAsyncDisposable
{
    private static readonly RedisChannel Topic = RedisChannel.Literal("jx:notifications:v1");
    private readonly ConcurrentDictionary<Guid, Subscription> _subscriptions = new();
    private readonly SemaphoreSlim _redisInit = new(1);
    private readonly Guid _instance = Guid.NewGuid();
    private ChannelMessageQueue? _redisQueue;

    internal int Count(string? tenant) => _subscriptions.Values.Count(s => s.Admin && (tenant is null || s.TenantId == tenant));

    internal async Task<Subscription> SubscribeAsync(string? tenantId, bool admin, Func<NotificationPush, bool> filter, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var subscription = new Subscription(this, id, tenantId, admin, filter);
        _subscriptions.TryAdd(id, subscription);
        try
        {
            await EnsureRedisAsync(ct).ConfigureAwait(false);
            return subscription;
        }
        catch
        {
            subscription.Dispose();
            throw;
        }
    }

    private async Task EnsureRedisAsync(CancellationToken ct)
    {
        if (_redisQueue is not null) return;
        await _redisInit.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_redisQueue is not null || services.GetService<IConnectionMultiplexer>() is not { } redis) return;
            _redisQueue = await redis.GetSubscriber().SubscribeAsync(Topic).ConfigureAwait(false);
            _redisQueue.OnMessage(message =>
            {
                try
                {
                    if (JsonSerializer.Deserialize<Envelope>(message.Message.ToString(), OrgConsoleService.Json) is { } envelope &&
                        envelope.Source != _instance) Dispatch(envelope.Push);
                }
                catch (JsonException) { /* 忽略格式不符合当前协议的消息。 */ }
            });
        }
        catch (RedisException) { /* Redis 暂不可用时继续使用进程内通道。 */ }
        finally { _redisInit.Release(); }
    }

    internal async Task PublishAsync(NotificationPush push)
    {
        Dispatch(push);
        try
        {
            if (services.GetService<IConnectionMultiplexer>() is { } redis)
                await redis.GetSubscriber().PublishAsync(Topic, JsonSerializer.Serialize(new Envelope(_instance, push), OrgConsoleService.Json)).ConfigureAwait(false);
        }
        catch (RedisException) { /* 本地订阅已收件，持久消息仍可查询。 */ }
    }

    private void Dispatch(NotificationPush push)
    {
        foreach (var subscription in _subscriptions.Values)
            if (subscription.Filter(push)) subscription.Channel.Writer.TryWrite(push);
    }

    public async ValueTask DisposeAsync()
    {
        if (_redisQueue is not null)
        {
            try { await _redisQueue.UnsubscribeAsync().ConfigureAwait(false); }
            catch (RedisException) { /* 连接关闭时 Redis 会移除订阅。 */ }
        }
        foreach (var subscription in _subscriptions.Values) subscription.Dispose();
        _redisInit.Dispose();
    }

    private sealed record Envelope(Guid Source, NotificationPush Push);

    internal sealed class Subscription(NotificationPushHub owner, Guid id, string? tenantId, bool admin, Func<NotificationPush, bool> filter) : IDisposable
    {
        internal string? TenantId { get; } = tenantId;
        internal bool Admin { get; } = admin;
        internal Func<NotificationPush, bool> Filter { get; } = filter;
        internal Channel<NotificationPush> Channel { get; } = System.Threading.Channels.Channel.CreateBounded<NotificationPush>(
            new BoundedChannelOptions(128) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

        public void Dispose()
        {
            owner._subscriptions.TryRemove(id, out _);
            Channel.Writer.TryComplete();
        }
    }

    internal static async Task StreamAsync(HttpContext http, Subscription subscription, Func<NotificationPush, (string Event, object Data)> format,
        string initialEvent, object initialData, bool terminal = false, Func<Task<(string Event, object Data)?>>? check = null)
    {
        var ct = http.RequestAborted;
        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache, no-store";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        async Task Send(string name, object data)
        {
            await http.Response.WriteAsync($"event: {name}\ndata: {JsonSerializer.Serialize(data, OrgConsoleService.Json)}\n\n", ct).ConfigureAwait(false);
            await http.Response.Body.FlushAsync(ct).ConfigureAwait(false);
        }

        try
        {
            await Send(initialEvent, initialData).ConfigureAwait(false);
            if (terminal) return;
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            var ping = timer.WaitForNextTickAsync(ct).AsTask();
            var readable = subscription.Channel.Reader.WaitToReadAsync(ct).AsTask();
            while (!ct.IsCancellationRequested)
            {
                await Task.WhenAny(readable, ping).ConfigureAwait(false);
                if (ping.IsCompleted)
                {
                    if (!await ping.ConfigureAwait(false)) return;
                    if (check is not null && await check().ConfigureAwait(false) is { } update)
                    {
                        await Send(update.Event, update.Data).ConfigureAwait(false);
                        return;
                    }
                    await Send("ping", new { }).ConfigureAwait(false);
                    ping = timer.WaitForNextTickAsync(ct).AsTask();
                }
                if (!readable.IsCompleted) continue;
                if (!await readable.ConfigureAwait(false)) return;
                while (subscription.Channel.Reader.TryRead(out var push))
                {
                    var (eventName, data) = format(push);
                    await Send(eventName, data).ConfigureAwait(false);
                    if (eventName == "status" && push.Status is "approved" or "rejected" or "revoked") return;
                }
                readable = subscription.Channel.Reader.WaitToReadAsync(ct).AsTask();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
