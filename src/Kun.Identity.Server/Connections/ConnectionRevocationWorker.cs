using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kun.Identity.Server;

/// <summary>
/// 进程内唤醒信号：关闭连接器、成员删除或密钥库删除失败后立即唤醒 <see cref="ConnectionRevocationWorker"/>，
/// 其余副本靠 1 秒轮询兜底。
/// </summary>
internal sealed class ConnectionRevocationSignal : IDisposable
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    internal void Notify()
    {
        try { if (_signal.CurrentCount == 0) _signal.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    internal async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        try { await _signal.WaitAsync(timeout, ct).ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose() => _signal.Dispose();
}

/// <summary>
/// 连接器代持授权的后台收回处理器：按批领取 <c>connection_revocations</c>（<c>FOR UPDATE SKIP LOCKED</c>），
/// 在各租户作用域内到对方吊销（刷新令牌优先再访问令牌）、删除密钥库条目、删除授权记录并记审计。
/// </summary>
internal sealed partial class ConnectionRevocationWorker(IdentityProtocolGate protocol, IdentityAccountGate accounts,
    ConnectionRevocationSignal signal, ILogger<ConnectionRevocationWorker> logger) : BackgroundService
{
    private const int BatchSize = 50;
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (protocol.Active && accounts.Service is { } service)
                {
                    var processed = await service.Connections.ProcessPendingRevocationsAsync(BatchSize, stoppingToken).ConfigureAwait(false);
                    if (processed == BatchSize) continue;
                }
                await signal.WaitAsync(Idle, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                CycleFailed(logger, error.GetType().Name);
                await Task.Delay(Idle, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(EventId = 2407, Level = LogLevel.Error, Message = "连接收回的后台处理器一轮失败，下一轮重试；ErrorType={ErrorType}")]
    private static partial void CycleFailed(ILogger logger, string errorType);
}
