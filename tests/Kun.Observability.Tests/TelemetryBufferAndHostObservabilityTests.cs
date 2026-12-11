using System.Diagnostics;
using FluentAssertions;
using Kun.Observability.Abstractions;
using Kun.Observability.Enrichment;
using Kun.Observability.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Trace;
using Xunit;

namespace Kun.Observability.Tests;

public sealed class TelemetryBufferAndHostObservabilityTests
{
    private static readonly Action<ILogger, string, int, Exception?> LogNodeDiskWarning =
        LoggerMessage.Define<string, int>(LogLevel.Warning, new EventId(1001, "NodeDisk"), "Node {NodeName} disk usage reached {Percent}%");

    private static readonly Action<ILogger, Exception?> LogNodeCordonError =
        LoggerMessage.Define(LogLevel.Error, new EventId(1002, "CordonError"), "Failed to patch node");
    [Fact]
    public void CaptureInMemoryBuffer_RecordsSpansAndCorrelatedStructuredLogs_WithBoundedEviction()
    {
        var services = new ServiceCollection();
        services.AddKunObservability(o =>
        {
            o.ServiceName = "kun-platform";
            o.Edition = "standalone-aspire";
            o.OtlpExportEnabled = false;
            o.IncludeAspNetCore = false;
            o.IncludeHttpClient = false;
            o.IncludeEfCore = false;
            o.IncludeRuntime = false;
            o.MetricsEnabled = false;
            o.EnrichActivitiesFromBaggage = false;
            o.EnrichLogsFromBaggage = true;
            o.CaptureInMemoryBuffer = true;
            o.InMemoryBufferCapacity = 16;
        });

        using var provider = services.BuildServiceProvider();
        _ = provider.GetRequiredService<TracerProvider>();
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("Kun.Test.Cluster");
        var buffer = provider.GetRequiredService<IKunTelemetryBuffer>();

        string capturedTraceId;
        using (var source = new ActivitySource("Kun.Mediator"))
        {
            using (var activity = source.StartActivity("QueryK3sNodes"))
            {
                activity.Should().NotBeNull();
                activity!.SetBaggage(KunBaggageKeys.TenantId, "tenant-alpha");
                activity.SetBaggage(KunBaggageKeys.UserId, "ops-01");
                activity.SetTag("k8s.cluster.name", "k3s-prod");
                capturedTraceId = activity.TraceId.ToHexString();

                LogNodeDiskWarning(logger, "k3s-worker-02", 82, null);
            }

            using (var errorActivity = source.StartActivity("CordonFailed"))
            {
                errorActivity.Should().NotBeNull();
                errorActivity!.SetStatus(ActivityStatusCode.Error, "K3s API timeout");
                LogNodeCordonError(logger, new InvalidOperationException("Upstream unreachable"));
            }
        }

        var status = buffer.GetStatus();
        status.ServiceName.Should().Be("kun-platform");
        status.Edition.Should().Be("standalone-aspire");
        status.OtlpExportEnabled.Should().BeFalse();
        status.CaptureInMemoryBuffer.Should().BeTrue();
        status.BufferCapacity.Should().Be(16);
        status.CapturedSpanCount.Should().BeGreaterThanOrEqualTo(2);
        status.CapturedLogCount.Should().BeGreaterThanOrEqualTo(2);

        var errorSpans = buffer.GetRecentSpans(limit: 10, errorsOnly: true);
        errorSpans.Should().Contain(s => s.OperationName == "CordonFailed" && s.Status == "Error");

        var traceSpans = buffer.GetRecentSpans(limit: 10, traceId: capturedTraceId);
        traceSpans.Should().ContainSingle(s => s.OperationName == "QueryK3sNodes");
        traceSpans[0].Tags.Should().ContainKey(KunBaggageKeys.TenantId).WhoseValue.Should().Be("tenant-alpha");
        traceSpans[0].Tags.Should().ContainKey("k8s.cluster.name").WhoseValue.Should().Be("k3s-prod");

        var correlatedLogs = buffer.GetRecentLogs(limit: 10, level: "WARN", traceId: capturedTraceId, keyword: "k3s-worker-02");
        correlatedLogs.Should().ContainSingle();
        correlatedLogs[0].Message.Should().Contain("k3s-worker-02");
        correlatedLogs[0].Attributes.Should().ContainKey(KunBaggageKeys.TenantId).WhoseValue.Should().Be("tenant-alpha");

        var errLogs = buffer.GetRecentLogs(limit: 10, level: "ERROR");
        errLogs.Should().ContainSingle();
        errLogs[0].ExceptionType.Should().Contain(nameof(InvalidOperationException));

        // Verify bounded capacity eviction (16 max)
        using (var source = new ActivitySource("Kun.Mediator"))
        {
            for (var i = 0; i < 25; i++)
            {
                using var a = source.StartActivity($"Span-{i}");
            }
        }
        buffer.GetStatus().CapturedSpanCount.Should().Be(16);

        buffer.Clear();
        buffer.GetStatus().CapturedSpanCount.Should().Be(0);
        buffer.GetStatus().CapturedLogCount.Should().Be(0);
    }

    [Theory]
    [InlineData("k3s", "http://otel-collector:4317", "k3s", true)]
    [InlineData("standalone-aspire", "http://127.0.0.1:18889", "standalone-aspire", true)]
    [InlineData("standalone", null, "standalone", false)]
    public void AddKunHostObservability_ResolvesEditionAndOtlpPosture(
        string configuredEdition,
        string? configuredOtlp,
        string expectedEdition,
        bool expectedOtlpExport)
    {
        var dict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Observability:Edition"] = configuredEdition,
            ["Observability:OtlpEndpoint"] = configuredOtlp,
            ["Observability:ServiceName"] = "kun-gateway"
        };

        var services = new ServiceCollection();
        services.AddKunHostObservability(
            key => key == "Observability:TracingEnabled" ? "false" : dict.GetValueOrDefault(key),
            "fallback-svc",
            isNativeAot: true);

        using var provider = services.BuildServiceProvider();
        var buffer = provider.GetRequiredService<IKunTelemetryBuffer>();
        var status = buffer.GetStatus();

        status.ServiceName.Should().Be("kun-gateway");
        status.Edition.Should().Be(expectedEdition);
        status.OtlpExportEnabled.Should().Be(expectedOtlpExport);
        status.CaptureInMemoryBuffer.Should().BeTrue();
    }
}
