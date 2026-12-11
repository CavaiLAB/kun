using System.Diagnostics;
using Kun.Observability.Abstractions;
using Kun.Observability.Enrichment;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace Kun.Observability.Buffering;

internal sealed class KunInMemoryTelemetryBuffer : IKunTelemetryBuffer
{
    private readonly object _gate = new();
    private readonly int _capacity;
    private readonly Queue<KunCapturedSpan> _spans;
    private readonly Queue<KunCapturedLog> _logs;
    private readonly string _serviceName;
    private readonly string _edition;
    private readonly bool _otlpExportEnabled;
    private readonly string? _otlpEndpoint;
    private readonly bool _tracingEnabled;
    private readonly bool _metricsEnabled;
    private readonly bool _loggingEnabled;
    private readonly bool _captureEnabled;

    public KunInMemoryTelemetryBuffer(
        string serviceName,
        KunObservabilityOptions options,
        string? resolvedOtlpEndpoint)
    {
        _serviceName = serviceName;
        _edition = string.IsNullOrWhiteSpace(options.Edition) ? "auto" : options.Edition;
        _otlpExportEnabled = options.OtlpExportEnabled;
        _otlpEndpoint = resolvedOtlpEndpoint;
        _tracingEnabled = options.TracingEnabled;
        _metricsEnabled = options.MetricsEnabled;
        _loggingEnabled = options.LoggingEnabled;
        _captureEnabled = options.CaptureInMemoryBuffer;
        _capacity = Math.Clamp(options.InMemoryBufferCapacity, 16, 4096);
        _spans = new Queue<KunCapturedSpan>(_capacity);
        _logs = new Queue<KunCapturedLog>(_capacity);
    }

    public string ServiceName => _serviceName;

    public void RecordSpan(Activity activity)
    {
        if (!_captureEnabled)
        {
            return;
        }

        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tag in activity.TagObjects)
        {
            if (tags.Count >= 24)
            {
                break;
            }

            if (!string.IsNullOrEmpty(tag.Key) && tag.Value is not null)
            {
                var text = tag.Value.ToString();
                if (!string.IsNullOrEmpty(text))
                {
                    tags[tag.Key] = text.Length > 256 ? text[..256] : text;
                }
            }
        }

        foreach (var key in KunBaggageKeys.All)
        {
            if (!tags.ContainsKey(key))
            {
                var baggage = activity.GetBaggageItem(key);
                if (!string.IsNullOrEmpty(baggage))
                {
                    tags[key] = baggage.Length > 128 ? baggage[..128] : baggage;
                }
            }
        }

        var status = activity.Status switch
        {
            ActivityStatusCode.Ok => "Ok",
            ActivityStatusCode.Error => "Error",
            _ => tags.TryGetValue("http.response.status_code", out var code) &&
                 int.TryParse(code, out var statusCode) && statusCode >= 500
                ? "Error"
                : "Unset"
        };

        var parentSpanId = activity.ParentSpanId == default
            ? null
            : activity.ParentSpanId.ToHexString();

        var captured = new KunCapturedSpan(
            traceId: activity.TraceId == default ? string.Empty : activity.TraceId.ToHexString(),
            spanId: activity.SpanId == default ? string.Empty : activity.SpanId.ToHexString(),
            parentSpanId: parentSpanId,
            serviceName: _serviceName,
            sourceName: activity.Source.Name,
            operationName: string.IsNullOrWhiteSpace(activity.DisplayName) ? activity.OperationName : activity.DisplayName,
            kind: activity.Kind.ToString(),
            status: status,
            statusDescription: activity.StatusDescription,
            startTimeUtc: new DateTimeOffset(DateTime.SpecifyKind(activity.StartTimeUtc, DateTimeKind.Utc)),
            durationMs: Math.Round(activity.Duration.TotalMilliseconds, 3),
            tags: tags);

        lock (_gate)
        {
            if (_spans.Count >= _capacity)
            {
                _spans.Dequeue();
            }
            _spans.Enqueue(captured);
        }
    }

    public void RecordLog(LogRecord record)
    {
        if (!_captureEnabled)
        {
            return;
        }

        var attrs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (record.Attributes is not null)
        {
            foreach (var pair in record.Attributes)
            {
                if (attrs.Count >= 24)
                {
                    break;
                }

                if (!string.IsNullOrEmpty(pair.Key) && pair.Key != "{OriginalFormat}" && pair.Value is not null)
                {
                    var text = pair.Value.ToString();
                    if (!string.IsNullOrEmpty(text))
                    {
                        attrs[pair.Key] = text.Length > 256 ? text[..256] : text;
                    }
                }
            }
        }

        var message = record.FormattedMessage;
        if (string.IsNullOrWhiteSpace(message) && record.Attributes is not null)
        {
            foreach (var pair in record.Attributes)
            {
                if (pair.Key == "{OriginalFormat}" && pair.Value is not null)
                {
                    message = pair.Value.ToString();
                    break;
                }
            }
        }

        var timestamp = record.Timestamp == default
            ? DateTimeOffset.UtcNow
            : new DateTimeOffset(DateTime.SpecifyKind(record.Timestamp, DateTimeKind.Utc));

        var captured = new KunCapturedLog(
            timestampUtc: timestamp,
            level: MapLevel(record.LogLevel),
            serviceName: _serviceName,
            category: record.CategoryName ?? "Kun",
            message: message ?? string.Empty,
            traceId: record.TraceId == default ? null : record.TraceId.ToHexString(),
            spanId: record.SpanId == default ? null : record.SpanId.ToHexString(),
            exceptionType: record.Exception?.GetType().FullName,
            exceptionMessage: record.Exception?.Message,
            attributes: attrs);

        lock (_gate)
        {
            if (_logs.Count >= _capacity)
            {
                _logs.Dequeue();
            }
            _logs.Enqueue(captured);
        }
    }

    public KunObservabilityRuntimeStatus GetStatus()
    {
        int spanCount;
        int logCount;
        lock (_gate)
        {
            spanCount = _spans.Count;
            logCount = _logs.Count;
        }

        return new KunObservabilityRuntimeStatus(
            serviceName: _serviceName,
            edition: _edition,
            otlpExportEnabled: _otlpExportEnabled,
            otlpEndpoint: _otlpEndpoint,
            tracingEnabled: _tracingEnabled,
            metricsEnabled: _metricsEnabled,
            loggingEnabled: _loggingEnabled,
            captureInMemoryBuffer: _captureEnabled,
            bufferCapacity: _capacity,
            capturedSpanCount: spanCount,
            capturedLogCount: logCount);
    }

    public IReadOnlyList<KunCapturedSpan> GetRecentSpans(
        int limit = 100,
        string? serviceName = null,
        string? traceId = null,
        bool errorsOnly = false)
    {
        var max = Math.Clamp(limit, 1, 1000);
        KunCapturedSpan[] snapshot;
        lock (_gate)
        {
            snapshot = _spans.ToArray();
        }

        var result = new List<KunCapturedSpan>(Math.Min(max, snapshot.Length));
        for (var i = snapshot.Length - 1; i >= 0 && result.Count < max; i--)
        {
            var item = snapshot[i];
            if (errorsOnly && !string.Equals(item.Status, "Error", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(traceId) &&
                !string.Equals(item.TraceId, traceId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(serviceName) &&
                !item.ServiceName.Contains(serviceName.Trim(), StringComparison.OrdinalIgnoreCase) &&
                !item.SourceName.Contains(serviceName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add(item);
        }

        return result;
    }

    public IReadOnlyList<KunCapturedLog> GetRecentLogs(
        int limit = 100,
        string? level = null,
        string? serviceName = null,
        string? traceId = null,
        string? keyword = null)
    {
        var max = Math.Clamp(limit, 1, 1000);
        KunCapturedLog[] snapshot;
        lock (_gate)
        {
            snapshot = _logs.ToArray();
        }

        var result = new List<KunCapturedLog>(Math.Min(max, snapshot.Length));
        for (var i = snapshot.Length - 1; i >= 0 && result.Count < max; i--)
        {
            var item = snapshot[i];
            if (!string.IsNullOrWhiteSpace(level) &&
                !string.Equals(level, "ALL", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(item.Level, level.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(traceId) &&
                !string.Equals(item.TraceId, traceId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(serviceName) &&
                !item.ServiceName.Contains(serviceName.Trim(), StringComparison.OrdinalIgnoreCase) &&
                !item.Category.Contains(serviceName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                var needle = keyword.Trim();
                if (!item.Message.Contains(needle, StringComparison.OrdinalIgnoreCase) &&
                    !item.Category.Contains(needle, StringComparison.OrdinalIgnoreCase) &&
                    (item.ExceptionMessage is null || !item.ExceptionMessage.Contains(needle, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
            }

            result.Add(item);
        }

        return result;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _spans.Clear();
            _logs.Clear();
        }
    }

    private static string MapLevel(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRACE",
        LogLevel.Debug => "DEBUG",
        LogLevel.Information => "INFO",
        LogLevel.Warning => "WARN",
        LogLevel.Error => "ERROR",
        LogLevel.Critical => "CRITICAL",
        _ => "INFO"
    };
}

internal sealed class KunBufferingActivityProcessor(KunInMemoryTelemetryBuffer buffer) : BaseProcessor<Activity>
{
    public override void OnEnd(Activity data) => buffer.RecordSpan(data);
}

internal sealed class KunBufferingLogRecordProcessor(KunInMemoryTelemetryBuffer buffer) : BaseProcessor<LogRecord>
{
    public override void OnEnd(LogRecord data) => buffer.RecordLog(data);
}
