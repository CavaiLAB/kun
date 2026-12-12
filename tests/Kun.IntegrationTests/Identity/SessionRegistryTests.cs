using Kun.Identity;
using Kun.Identity.Implementations.Session;
using Kun.Testing.Containers;
using NSubstitute;
using StackExchange.Redis;
using Xunit;

namespace Kun.IntegrationTests.Identity;

public sealed class SessionRegistryTests(RedisFixture redis) : IClassFixture<RedisFixture>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevokeUser_AllSessionsGone_RenewCannotResurrect(bool distributed)
    {
        await using var connection = await ConnectionMultiplexer.ConnectAsync(redis.ConnectionString);
        var prefix = "test:" + Guid.NewGuid().ToString("N") + ":";
        ISessionRegistry first = distributed ? new RedisSessionStore(connection, TimeProvider.System, prefix) : new InMemorySessionStore();
        ISessionRegistry second = distributed ? new RedisSessionStore(connection, TimeProvider.System, prefix) : first;
        var ct = TestContext.Current.CancellationToken;
        await Task.WhenAll(Enumerable.Range(0, 12).Select(index => first.SetAsync("session-" + index, Data("user-a"), TimeSpan.FromMinutes(2), ct)));
        await first.SetAsync("other-user", Data("user-b"), TimeSpan.FromMinutes(2), ct);
        await Task.WhenAll(Enumerable.Range(0, 12).Select(index => second.RenewAsync("session-" + index, TimeSpan.FromMinutes(3), ct)));
        Assert.Equal(12, await first.RevokeUserAsync("user-a", ct));
        foreach (var index in Enumerable.Range(0, 12))
        {
            Assert.False(await second.RenewAsync("session-" + index, TimeSpan.FromMinutes(3), ct));
            Assert.Null(await first.GetAsync("session-" + index, ct));
        }
        Assert.NotNull(await second.GetAsync("other-user", ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Logout_IsScopedToIssuerAndProviderSid_AndReplayDoesNotKillNewSession(bool distributed)
    {
        await using var connection = await ConnectionMultiplexer.ConnectAsync(redis.ConnectionString);
        ISessionRegistry store = distributed ? new RedisSessionStore(connection, TimeProvider.System, "test:" + Guid.NewGuid().ToString("N") + ":") : new InMemorySessionStore();
        var ct = TestContext.Current.CancellationToken;
        await store.SetAsync("a", Data("user-a"), TimeSpan.FromMinutes(2), ct);
        await store.SetAsync("b", Data("user-a") with { ProviderSessionId = "another-device" }, TimeSpan.FromMinutes(2), ct);
        await store.SetAsync("c", Data("user-a") with { Issuer = "https://other.test" }, TimeSpan.FromMinutes(2), ct);
        var logout = new OidcLogoutToken("https://idp.test", "user-a", "provider-session", "logout-jti", DateTimeOffset.UtcNow.AddMinutes(2));
        Assert.Equal(1, await store.ApplyLogoutAsync(logout, ct));
        Assert.Null(await store.GetAsync("a", ct)); Assert.NotNull(await store.GetAsync("b", ct)); Assert.NotNull(await store.GetAsync("c", ct));
        await store.SetAsync("new-login", Data("user-a"), TimeSpan.FromMinutes(2), ct);
        Assert.Equal(0, await store.ApplyLogoutAsync(logout, ct));
        Assert.NotNull(await store.GetAsync("new-login", ct));
        Assert.Equal(2, await store.ApplyLogoutAsync(logout with { SessionId = null, TokenId = "second-logout" }, ct));
        Assert.NotNull(await store.GetAsync("c", ct));
    }

    [Theory]
    [InlineData("committed")]
    [InlineData("not-sent")]
    [InlineData("unavailable")]
    [InlineData("revoked")]
    [InlineData("replaced")]
    public async Task LostWriteReply_OnlyConfirmsThisCommittedSessionAndNeverReplays(string outcome)
    {
        await using var connection = await ConnectionMultiplexer.ConnectAsync(redis.ConnectionString);
        var ct = TestContext.Current.CancellationToken;
        var prefix = "test:" + Guid.NewGuid().ToString("N") + ":";
        var live = new RedisSessionStore(connection, TimeProvider.System, prefix);
        var db = connection.GetDatabase();
        // Only inject the lost response. The Lua script, reads and concurrent operations all hit real Redis.
        var proxy = Substitute.For<IDatabase>();
        var fault = Substitute.For<IConnectionMultiplexer>();
        fault.GetDatabase().Returns(proxy);
        var store = new RedisSessionStore(fault, TimeProvider.System, prefix);
        var ttl = TimeSpan.FromMinutes(2);
        var data = Data("user-a");
        if (outcome == "not-sent") await live.SetAsync("session", data, ttl, ct);
        proxy.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>())
            .Returns(async Task<RedisResult> (NSubstitute.Core.CallInfo call) =>
            {
                if (outcome != "not-sent")
                    await db.ScriptEvaluateAsync(call.Arg<string>(), call.Arg<RedisKey[]>(), call.Arg<RedisValue[]>());
                if (outcome == "revoked") await live.RevokeUserAsync(data.UserId, ct);
                if (outcome == "replaced") await live.SetAsync("session", Data("user-b"), ttl, ct);
                throw new InvalidOperationException("lost reply");
            });
        proxy.HashGetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), CommandFlags.DemandMaster)
            .Returns(call => outcome == "unavailable"
                ? Task.FromException<RedisValue>(new TimeoutException())
                : db.HashGetAsync(call.Arg<RedisKey>(), call.Arg<RedisValue>(), CommandFlags.DemandMaster));

        var write = store.SetAsync("session", data, ttl, ct);
        if (outcome == "unavailable")
        {
            await Assert.ThrowsAsync<TimeoutException>(() => write);
        }
        else if (outcome == "committed")
        {
            await write;
            Assert.Equal(data.UserId, (await live.GetAsync("session", ct))?.UserId);
            Assert.Equal(1, await live.RevokeUserAsync(data.UserId, ct));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => write);
            var expected = outcome switch { "not-sent" => data.UserId, "replaced" => "user-b", _ => null };
            Assert.Equal(expected, (await live.GetAsync("session", ct))?.UserId);
        }
        await proxy.Received(1).ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>());
        await proxy.Received(1).HashGetAsync(Arg.Any<RedisKey>(), "write_id", CommandFlags.DemandMaster);
    }

    [Fact]
    public async Task RedisNonce_ConsumedExactlyOnceAcrossRegistryInstances()
    {
        await using var connection = await ConnectionMultiplexer.ConnectAsync(redis.ConnectionString);
        var prefix = "test:" + Guid.NewGuid().ToString("N") + ":";
        var stores = new[] { new RedisSessionStore(connection, TimeProvider.System, prefix), new RedisSessionStore(connection, TimeProvider.System, prefix) };
        var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(index => stores[index % 2].TryUseNonceAsync("login", "transaction-state", TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken)));
        Assert.Single(results, success => success);
    }

    private static SessionData Data(string userId) => new(userId, null, null, userId, [], "access", "refresh", DateTimeOffset.UtcNow.AddMinutes(2))
    { Issuer = "https://idp.test", ProviderSessionId = "provider-session" };
}
