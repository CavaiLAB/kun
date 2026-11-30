using System.Collections.Concurrent;
using System.Text.Json;
using Kun.Runtime;
using Microsoft.Extensions.Logging;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    private protected sealed class ScanSchedulerProbe : IKunPlugin
    {
        public IReadOnlyList<ServiceKey> Inject => [];
        public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct) => ValueTask.CompletedTask;
    }
    private protected sealed class CompletionLogs : ILoggerProvider
    {
        internal ConcurrentQueue<IReadOnlyDictionary<string, object?>> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Sink(categoryName, Entries);
        public void Dispose() { }
        private sealed class Sink(string category, ConcurrentQueue<IReadOnlyDictionary<string, object?>> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (category == "Kun.Tenancy.AuditCompletion" && eventId.Id == 1002 && state is IEnumerable<KeyValuePair<string, object?>> values)
                { Assert.Null(exception); Assert.Equal(LogLevel.Error, level); entries.Enqueue(values.ToDictionary(pair => pair.Key, pair => pair.Value)); }
            }
        }
    }
}
