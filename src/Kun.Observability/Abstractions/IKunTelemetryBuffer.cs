namespace Kun.Observability.Abstractions;

/// <summary>
/// Runtime snapshot of the active Kun observability pipeline for the current host process.
/// </summary>
public sealed class KunObservabilityRuntimeStatus
{
    /// <summary>Initializes a new <see cref="KunObservabilityRuntimeStatus"/> snapshot.</summary>
    public KunObservabilityRuntimeStatus(
        string serviceName,
        string edition,
        bool otlpExportEnabled,
        string? otlpEndpoint,
        bool tracingEnabled,
        bool metricsEnabled,
        bool loggingEnabled,
        bool captureInMemoryBuffer,
        int bufferCapacity,
        int capturedSpanCount,
        int capturedLogCount)
    {
        ServiceName = serviceName;
        Edition = edition;
        OtlpExportEnabled = otlpExportEnabled;
        OtlpEndpoint = otlpEndpoint;
        TracingEnabled = tracingEnabled;
        MetricsEnabled = metricsEnabled;
        LoggingEnabled = loggingEnabled;
        CaptureInMemoryBuffer = captureInMemoryBuffer;
        BufferCapacity = bufferCapacity;
        CapturedSpanCount = capturedSpanCount;
        CapturedLogCount = capturedLogCount;
    }

    /// <summary>Resolved OpenTelemetry <c>service.name</c> resource attribute.</summary>
    public string ServiceName { get; }

    /// <summary>Resolved deployment edition (<c>k3s</c>, <c>standalone-aspire</c>, or <c>standalone</c>).</summary>
    public string Edition { get; }

    /// <summary>Whether OTLP export is active on the pipeline.</summary>
    public bool OtlpExportEnabled { get; }

    /// <summary>Configured or environment-resolved OTLP endpoint, if any.</summary>
    public string? OtlpEndpoint { get; }

    /// <summary>Whether Activity tracing is enabled.</summary>
    public bool TracingEnabled { get; }

    /// <summary>Whether Metrics collection is enabled.</summary>
    public bool MetricsEnabled { get; }

    /// <summary>Whether OpenTelemetry log capture is enabled.</summary>
    public bool LoggingEnabled { get; }

    /// <summary>Whether recent spans and logs are retained in memory.</summary>
    public bool CaptureInMemoryBuffer { get; }

    /// <summary>Maximum retained entries per telemetry signal.</summary>
    public int BufferCapacity { get; }

    /// <summary>Current number of buffered spans.</summary>
    public int CapturedSpanCount { get; }

    /// <summary>Current number of buffered log records.</summary>
    public int CapturedLogCount { get; }
}

/// <summary>
/// Immutable snapshot of a completed OpenTelemetry <see cref="System.Diagnostics.Activity"/> span.
/// </summary>
public sealed class KunCapturedSpan
{
    /// <summary>Initializes a new <see cref="KunCapturedSpan"/> snapshot.</summary>
    public KunCapturedSpan(
        string traceId,
        string spanId,
        string? parentSpanId,
        string serviceName,
        string sourceName,
        string operationName,
        string kind,
        string status,
        string? statusDescription,
        DateTimeOffset startTimeUtc,
        double durationMs,
        IReadOnlyDictionary<string, string> tags)
    {
        TraceId = traceId;
        SpanId = spanId;
        ParentSpanId = parentSpanId;
        ServiceName = serviceName;
        SourceName = sourceName;
        OperationName = operationName;
        Kind = kind;
        Status = status;
        StatusDescription = statusDescription;
        StartTimeUtc = startTimeUtc;
        DurationMs = durationMs;
        Tags = tags;
    }

    /// <summary>32-hex-character W3C trace identifier.</summary>
    public string TraceId { get; }

    /// <summary>16-hex-character W3C span identifier.</summary>
    public string SpanId { get; }

    /// <summary>Optional 16-hex-character parent span identifier.</summary>
    public string? ParentSpanId { get; }

    /// <summary>Logical service name that emitted the span.</summary>
    public string ServiceName { get; }

    /// <summary>ActivitySource name.</summary>
    public string SourceName { get; }

    /// <summary>Display name of the operation.</summary>
    public string OperationName { get; }

    /// <summary>Span kind (<c>Server</c>, <c>Client</c>, <c>Internal</c>, <c>Producer</c>, <c>Consumer</c>).</summary>
    public string Kind { get; }

    /// <summary>Span status (<c>Unset</c>, <c>Ok</c>, <c>Error</c>).</summary>
    public string Status { get; }

    /// <summary>Optional status or error description.</summary>
    public string? StatusDescription { get; }

    /// <summary>Span start timestamp in UTC.</summary>
    public DateTimeOffset StartTimeUtc { get; }

    /// <summary>Span duration in milliseconds.</summary>
    public double DurationMs { get; }

    /// <summary>Captured stringified span attributes and whitelisted baggage tags.</summary>
    public IReadOnlyDictionary<string, string> Tags { get; }
}

/// <summary>
/// Immutable snapshot of a captured OpenTelemetry structured log record.
/// </summary>
public sealed class KunCapturedLog
{
    /// <summary>Initializes a new <see cref="KunCapturedLog"/> snapshot.</summary>
    public KunCapturedLog(
        DateTimeOffset timestampUtc,
        string level,
        string serviceName,
        string category,
        string message,
        string? traceId,
        string? spanId,
        string? exceptionType,
        string? exceptionMessage,
        IReadOnlyDictionary<string, string> attributes)
    {
        TimestampUtc = timestampUtc;
        Level = level;
        ServiceName = serviceName;
        Category = category;
        Message = message;
        TraceId = traceId;
        SpanId = spanId;
        ExceptionType = exceptionType;
        ExceptionMessage = exceptionMessage;
        Attributes = attributes;
    }

    /// <summary>Log record timestamp in UTC.</summary>
    public DateTimeOffset TimestampUtc { get; }

    /// <summary>Normalized severity level (<c>TRACE</c>, <c>DEBUG</c>, <c>INFO</c>, <c>WARN</c>, <c>ERROR</c>, <c>CRITICAL</c>).</summary>
    public string Level { get; }

    /// <summary>Logical service name that emitted the log.</summary>
    public string ServiceName { get; }

    /// <summary>Logger category name.</summary>
    public string Category { get; }

    /// <summary>Formatted log message.</summary>
    public string Message { get; }

    /// <summary>Correlated W3C trace identifier, when emitted inside an active trace.</summary>
    public string? TraceId { get; }

    /// <summary>Correlated W3C span identifier, when emitted inside an active span.</summary>
    public string? SpanId { get; }

    /// <summary>Exception type name if an exception was attached.</summary>
    public string? ExceptionType { get; }

    /// <summary>Exception message if an exception was attached.</summary>
    public string? ExceptionMessage { get; }

    /// <summary>Captured structured log attributes.</summary>
    public IReadOnlyDictionary<string, string> Attributes { get; }
}

/// <summary>
/// Bounded in-memory telemetry buffer providing recent OpenTelemetry spans and structured logs
/// for operational diagnostics across both K3s and standalone/Aspire deployments.
/// </summary>
public interface IKunTelemetryBuffer
{
    /// <summary>Returns the current runtime status of the observability pipeline.</summary>
    KunObservabilityRuntimeStatus GetStatus();

    /// <summary>Returns recent captured spans ordered from newest to oldest.</summary>
    /// <param name="limit">Maximum number of spans to return.</param>
    /// <param name="serviceName">Optional exact or substring service filter.</param>
    /// <param name="traceId">Optional exact W3C trace ID filter.</param>
    /// <param name="errorsOnly">When <see langword="true"/>, returns only spans with <c>Error</c> status.</param>
    IReadOnlyList<KunCapturedSpan> GetRecentSpans(
        int limit = 100,
        string? serviceName = null,
        string? traceId = null,
        bool errorsOnly = false);

    /// <summary>Returns recent captured structured logs ordered from newest to oldest.</summary>
    /// <param name="limit">Maximum number of log records to return.</param>
    /// <param name="level">Optional severity filter (e.g. <c>ERROR</c>, <c>WARN</c>, <c>INFO</c>).</param>
    /// <param name="serviceName">Optional service filter.</param>
    /// <param name="traceId">Optional correlated W3C trace ID filter.</param>
    /// <param name="keyword">Optional case-insensitive substring match against message or category.</param>
    IReadOnlyList<KunCapturedLog> GetRecentLogs(
        int limit = 100,
        string? level = null,
        string? serviceName = null,
        string? traceId = null,
        string? keyword = null);

    /// <summary>Clears buffered spans and log records.</summary>
    void Clear();
}
