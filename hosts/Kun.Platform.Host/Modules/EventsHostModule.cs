using Kun.EventBus;
using Kun.EventBus.EntityFrameworkCore;
using Kun.EventBus.RabbitMQ;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StackExchange.Redis;

namespace Kun.Platform.Host;

internal sealed class EventsHostModule : IPlatformHostModule
{
    public PlatformComponent Component { get; } = new("qian.events", "Kun.EventBus.EntityFrameworkCore.EventsPlugin, Kun.EventBus.EntityFrameworkCore", _ => new EventsPlugin(), RegisterEvents);

    // Outbox 的领取方式与 broker 引用由条目配置决定，宿主装配必须与之一致（EventsPlugin 挂载时核对）：redis 领取要 Redis 连接，broker 要 AMQP 地址的 Secret 文件。
    private static void RegisterEvents(PlatformServices services)
    {
        var mode = services.ConfigString("outbox", "lock") ?? "skip-locked";
        if (mode == "redis")
        {
            var settings = services.Settings;
            services.Services.TryAddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(settings.Connection("Redis")));
        }
        services.Services.AddKunEvents(options => options.OutboxLock = mode == "redis" ? OutboxLockMode.Redis : OutboxLockMode.SkipLocked);
        if (services.ConfigString("broker") is { } broker)
        {
            var settings = services.Settings;
            services.Services.AddKunEventsBroker(_ => settings.Connection("EventsBroker"), broker);
            services.Services.AddKunOutboxRelay();
        }
    }
}
