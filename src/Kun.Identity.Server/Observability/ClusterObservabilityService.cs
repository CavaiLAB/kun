using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kun.Errors;
using Kun.Observability.Abstractions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server;

internal sealed class ClusterObservabilityService(IdentityAccountContext context)
{
    private const string ProtectorPurpose = "Kun.Identity.ClusterObservability.Secrets.v1";
    private const string InClusterTokenPath = "/var/run/secrets/kubernetes.io/serviceaccount/token";
    private const string InClusterCaPath = "/var/run/secrets/kubernetes.io/serviceaccount/ca.crt";
    private const string InClusterDefaultApi = "https://kubernetes.default.svc";
    private static readonly Regex NodeNamePattern = new(@"^[a-z0-9]([-a-z0-9.]*[a-z0-9])?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly string[] EsTraceFields = ["trace.id", "TraceId", "traceId"];
    private static readonly string[] EsLevelFields = ["log.level", "SeverityText", "level"];
    private static readonly string[] EsServiceFields = ["service.name", "Resource.service.name", "kubernetes.labels.app"];
    private static readonly string[] EsMessageFields = ["message", "Body", "error.message"];

    /// <summary>测试注入点：替换出站 HTTP 处理器以确定性验证 K3s、Prometheus、ELK、Grafana 与链路追踪交互。</summary>
    internal HttpMessageHandler? HttpHandlerOverride { get; set; }

    /// <summary>测试注入点：模拟集群内 ServiceAccount 令牌读取。</summary>
    internal Func<string?>? InClusterTokenReaderOverride { get; set; }

    private IConfiguration? Configuration => context.Plugin.Services.GetService<IConfiguration>();
    private IKunTelemetryBuffer? TelemetryBuffer => context.Plugin.Services.GetService<IKunTelemetryBuffer>();

    private IDataProtector Protector() =>
        context.Plugin.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector(ProtectorPurpose);

    internal async Task<bool> CanWriteAsync(bool isPlatformOperator, Guid? tenantId, Guid? personId, string requiredButton, CancellationToken ct)
    {
        if (isPlatformOperator)
        {
            return true;
        }
        if (tenantId is null || personId is null)
        {
            return false;
        }

        // 多租户集群版写操作（节点 Cordon/Uncordon 与全局监控栈配置）仅允许平台运营超管；
        // 单租户单机版允许拥有对应按钮权限的唯一空间超级管理员操作。
        var (_, effective, _) = await ResolveEffectiveConfigAsync(ct).ConfigureAwait(false);
        if (string.Equals(effective.DetectedEdition, "k3s", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        using var neutral = context.TenantScope(null);
        await using var session = await context.OpenAsync(ct).ConfigureAwait(false);
        var spaceCount = await session.Context.Set<OrgSpaceRow>().AsNoTracking().CountAsync(ct).ConfigureAwait(false);
        if (spaceCount > 1)
        {
            return false;
        }

        var orgConsole = context.Plugin.Services.GetService<IdentityAccountGate>()?.Service?.OrgConsole;
        if (orgConsole is null)
        {
            return false;
        }
        var (snapshot, err) = await orgConsole.GetAppPermissionsSnapshotAsync(
            "k3s_observability", personId.Value, tenantId, null, null, 0, ct).ConfigureAwait(false);
        return err is null && snapshot is not null &&
            (snapshot.IsAdministrator || snapshot.Buttons.Contains(requiredButton, StringComparer.OrdinalIgnoreCase));
    }

    internal async Task<object> GetOverviewAsync(bool canManageNodes, bool canManageStack, CancellationToken ct)
    {
        var (revision, effective, hasOverride) = await ResolveEffectiveConfigAsync(ct).ConfigureAwait(false);
        var nodesPayload = await LoadNodesCoreAsync(effective, ct).ConfigureAwait(false);
        var nodes = nodesPayload.Nodes;

        var totalNodes = nodes.Count;
        var readyNodes = nodes.Count(n => n.Status is "Ready" or "SchedulingDisabled");
        var cordonedNodes = nodes.Count(n => !n.Schedulable);
        var notReadyNodes = Math.Max(0, totalNodes - readyNodes);

        var totalCpu = Math.Round(nodes.Sum(n => n.Cpu.CapacityCores), 2);
        var usedCpu = Math.Round(nodes.Sum(n => n.Cpu.UsedCores), 2);
        var cpuPct = totalCpu > 0 ? Math.Round(Math.Clamp(usedCpu / totalCpu * 100.0, 0, 100), 1) : 0;

        var totalMem = nodes.Sum(n => n.Memory.CapacityBytes);
        var usedMem = nodes.Sum(n => n.Memory.UsedBytes);
        var memPct = totalMem > 0 ? Math.Round(Math.Clamp((double)usedMem / totalMem * 100.0, 0, 100), 1) : 0;

        var totalDisk = nodes.Sum(n => n.Disk.CapacityBytes);
        var usedDisk = nodes.Sum(n => n.Disk.UsedBytes);
        var diskPct = totalDisk > 0 ? Math.Round(Math.Clamp((double)usedDisk / totalDisk * 100.0, 0, 100), 1) : 0;

        var runningWorkloads = nodes.Sum(n => n.Pods.Running);
        var totalWorkloads = nodes.Sum(n => n.Pods.Running + n.Pods.Pending + n.Pods.Failed);

        var otelStatus = TelemetryBuffer?.GetStatus() ?? new KunObservabilityRuntimeStatus(
            "kun-platform", effective.DetectedEdition, !string.IsNullOrWhiteSpace(effective.Otel.OtlpEndpoint),
            effective.Otel.OtlpEndpoint, true, true, true, false, 250, 0, 0);

        var components = BuildComponentTopology(effective, nodesPayload.SourceMode, nodesPayload.Warning, otelStatus);

        return new
        {
            revision,
            hasRuntimeOverride = hasOverride,
            detectedEdition = effective.DetectedEdition,
            configuredEdition = effective.Doc.Edition,
            editionLabel = EditionLabel(effective.DetectedEdition),
            sourceMode = nodesPayload.SourceMode,
            clusterName = effective.ClusterName,
            canManageNodes,
            canManageStack,
            warning = nodesPayload.Warning,
            collectedAt = context.Now,
            summary = new
            {
                totalNodes,
                readyNodes,
                cordonedNodes,
                notReadyNodes,
                cpuCores = totalCpu,
                cpuUsedCores = usedCpu,
                cpuUsagePercent = cpuPct,
                memoryTotalBytes = totalMem,
                memoryUsedBytes = usedMem,
                memoryUsagePercent = memPct,
                diskTotalBytes = totalDisk,
                diskUsedBytes = usedDisk,
                diskUsagePercent = diskPct,
                runningWorkloads,
                totalWorkloads
            },
            otelRuntime = new
            {
                serviceName = otelStatus.ServiceName,
                edition = otelStatus.Edition,
                otlpExportEnabled = otelStatus.OtlpExportEnabled,
                otlpEndpoint = otelStatus.OtlpEndpoint ?? effective.Otel.OtlpEndpoint,
                tracingEnabled = otelStatus.TracingEnabled,
                metricsEnabled = otelStatus.MetricsEnabled,
                loggingEnabled = otelStatus.LoggingEnabled,
                captureInMemoryBuffer = otelStatus.CaptureInMemoryBuffer,
                capturedSpanCount = otelStatus.CapturedSpanCount,
                capturedLogCount = otelStatus.CapturedLogCount
            },
            components
        };
    }

    internal async Task<object> GetNodesAsync(bool canCordon, CancellationToken ct)
    {
        var (_, effective, _) = await ResolveEffectiveConfigAsync(ct).ConfigureAwait(false);
        var payload = await LoadNodesCoreAsync(effective, ct).ConfigureAwait(false);
        return new
        {
            edition = effective.DetectedEdition,
            editionLabel = EditionLabel(effective.DetectedEdition),
            sourceMode = payload.SourceMode,
            clusterName = effective.ClusterName,
            canCordon = canCordon && payload.SourceMode == "k3s_api",
            warning = payload.Warning,
            collectedAt = context.Now,
            nodes = payload.Nodes
        };
    }

    internal async Task<object> SetNodeSchedulableAsync(string nodeName, bool schedulable, string actor, CancellationToken ct)
    {
        var normalized = nodeName?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(normalized) || normalized.Length > 253 || !NodeNamePattern.IsMatch(normalized))
        {
            throw Invalid("#/nodeName", "节点名称格式无效。");
        }

        var (_, effective, _) = await ResolveEffectiveConfigAsync(ct).ConfigureAwait(false);
        var k3sCreds = ResolveK3sCredentials(effective);
        if (k3sCreds is null)
        {
            throw new ErrorException(new Error(PlatformErrors.BusinessRuleViolated));
        }

        using var client = CreateHttpClient(k3sCreds.Value.CaCertPath);
        var url = CombineUrl(k3sCreds.Value.BaseUrl, "/api/v1/nodes/" + Uri.EscapeDataString(normalized));
        using var req = new HttpRequestMessage(HttpMethod.Patch, url);
        if (!string.IsNullOrWhiteSpace(k3sCreds.Value.Token))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", k3sCreds.Value.Token);
        }
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var patchJson = JsonSerializer.Serialize(new { spec = new { unschedulable = !schedulable } });
        req.Content = new StringContent(patchJson, Encoding.UTF8);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/strategic-merge-patch+json");

        HttpResponseMessage res;
        try
        {
            res = await client.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new ErrorException(new Error(PlatformErrors.Unavailable));
        }

        using (res)
        {
            if (res.StatusCode == HttpStatusCode.NotFound)
            {
                throw IdentityAccountContext.Error(PlatformErrors.NotFound);
            }
            if (!res.IsSuccessStatusCode)
            {
                throw new ErrorException(new Error(PlatformErrors.BadGateway));
            }
        }

        await WritePlatformAuditAsync(
            actor,
            schedulable ? "cluster.node.uncordoned" : "cluster.node.cordoned",
            $"{(schedulable ? "恢复节点调度" : "封锁节点调度")}：{normalized}",
            ct).ConfigureAwait(false);

        return new
        {
            nodeName = normalized,
            schedulable,
            status = schedulable ? "Ready" : "SchedulingDisabled",
            updatedAt = context.Now
        };
    }

    internal async Task<object> GetMetricsAsync(CancellationToken ct)
    {
        var (_, effective, _) = await ResolveEffectiveConfigAsync(ct).ConfigureAwait(false);
        using var proc = Process.GetCurrentProcess();
        var gcInfo = GC.GetGCMemoryInfo();
        var uptimeSec = Math.Max(1L, Environment.TickCount64 / 1000L);
        var cpuPct = Math.Round(Math.Clamp(proc.TotalProcessorTime.TotalSeconds / (uptimeSec * Math.Max(1, Environment.ProcessorCount)) * 100.0, 0, 100), 2);

        var recentSpans = TelemetryBuffer?.GetRecentSpans(200) ?? [];
        var windowSpans = recentSpans.Where(s => (context.Now - s.StartTimeUtc).TotalMinutes <= 5).ToArray();
        var rps = windowSpans.Length > 0 ? Math.Round(windowSpans.Length / 300.0, 2) : 0.0;
        var errRate = recentSpans.Count > 0
            ? Math.Round(recentSpans.Count(s => s.Status == "Error") * 100.0 / recentSpans.Count, 2)
            : 0.0;
        var durations = recentSpans.Select(s => s.DurationMs).OrderBy(d => d).ToArray();
        var p95 = durations.Length > 0 ? Math.Round(durations[(int)Math.Floor((durations.Length - 1) * 0.95)], 2) : 0.0;

        var source = "runtime";
        var scrapeTargets = new List<object>();
        var series = new List<object>();

        if (effective.Prometheus.Enabled && !string.IsNullOrWhiteSpace(effective.Prometheus.EndpointUrl))
        {
            var promResult = await TryQueryPrometheusOverviewAsync(effective.Prometheus.EndpointUrl!, ct).ConfigureAwait(false);
            if (promResult is not null)
            {
                source = "prometheus";
                scrapeTargets.AddRange(promResult.Value.Targets);
                series.AddRange(promResult.Value.Series);
                if (promResult.Value.RequestsPerSecond is { } promRps) rps = promRps;
                if (promResult.Value.ErrorRatePercent is { } promErr) errRate = promErr;
                if (promResult.Value.P95LatencyMs is { } promP95) p95 = promP95;
            }
        }

        if (series.Count == 0)
        {
            var memTotal = gcInfo.TotalAvailableMemoryBytes > 0 ? gcInfo.TotalAvailableMemoryBytes : proc.WorkingSet64 * 4;
            var memPct = memTotal > 0 ? Math.Round(proc.WorkingSet64 * 100.0 / memTotal, 1) : 0;
            series.AddRange([
                new { key = "process_cpu_percent", label = "宿主进程 CPU 使用率", unit = "%", current = cpuPct, threshold = 80.0, status = cpuPct >= 80 ? "warn" : "healthy" },
                new { key = "working_set_mb", label = "进程物理内存 (Working Set)", unit = "MB", current = Math.Round(proc.WorkingSet64 / 1048576.0, 1), threshold = Math.Round(memTotal / 1048576.0 * 0.85, 1), status = memPct >= 85 ? "warn" : "healthy" },
                new { key = "gc_heap_mb", label = ".NET 托管堆大小", unit = "MB", current = Math.Round(GC.GetTotalMemory(false) / 1048576.0, 1), threshold = 2048.0, status = "healthy" },
                new { key = "http_p95_ms", label = "请求 P95 响应延迟", unit = "ms", current = p95, threshold = 1000.0, status = p95 >= 1000 ? "warn" : "healthy" },
                new { key = "span_error_rate", label = "追踪异常 Span 比例", unit = "%", current = errRate, threshold = 5.0, status = errRate >= 5 ? "warn" : "healthy" },
                new { key = "threadpool_threads", label = "线程池活动线程数", unit = "个", current = (double)ThreadPool.ThreadCount, threshold = 256.0, status = "healthy" }
            ]);
        }

        var dashboards = BuildDashboardLinks(effective);

        return new
        {
            source,
            edition = effective.DetectedEdition,
            prometheusUrl = effective.Prometheus.ExternalUrl ?? effective.Prometheus.EndpointUrl,
            grafanaUrl = effective.Grafana.ExternalUrl,
            aspireDashboardUrl = effective.Aspire.DashboardUrl,
            collectedAt = context.Now,
            goldenSignals = new
            {
                requestsPerSecond = rps,
                errorRatePercent = errRate,
                p95LatencyMs = p95,
                activeThreads = ThreadPool.ThreadCount
            },
            runtimeMetrics = new
            {
                processCpuPercent = cpuPct,
                workingSetBytes = proc.WorkingSet64,
                gcHeapBytes = GC.GetTotalMemory(false),
                totalAvailableMemoryBytes = gcInfo.TotalAvailableMemoryBytes,
                gen0Collections = GC.CollectionCount(0),
                gen1Collections = GC.CollectionCount(1),
                gen2Collections = GC.CollectionCount(2),
                threadCount = ThreadPool.ThreadCount,
                threadPoolPendingWorkItems = ThreadPool.PendingWorkItemCount,
                uptimeSeconds = uptimeSec
            },
            scrapeTargets,
            series,
            dashboards
        };
    }

    internal async Task<object> GetLogsAsync(string? level, string? service, string? traceId, string? keyword, int limit, CancellationToken ct)
    {
        var clampedLimit = Math.Clamp(limit <= 0 ? 100 : limit, 1, 300);
        var (_, effective, _) = await ResolveEffectiveConfigAsync(ct).ConfigureAwait(false);

        var items = new List<LogEntryView>();
        var elkLoaded = false;

        if (effective.Elk.Enabled && !string.IsNullOrWhiteSpace(effective.Elk.ElasticsearchUrl))
        {
            var apiKey = UnprotectOrNull(effective.Elk.ProtectedApiKey) ?? effective.PresetElkApiKey;
            var elkLogs = await TryQueryElasticsearchLogsAsync(
                effective.Elk.ElasticsearchUrl!,
                effective.Elk.IndexPattern,
                apiKey,
                level,
                service,
                traceId,
                keyword,
                clampedLimit,
                ct).ConfigureAwait(false);
            if (elkLogs is not null)
            {
                elkLoaded = true;
                items.AddRange(elkLogs);
            }
        }

        var buffered = TelemetryBuffer?.GetRecentLogs(clampedLimit, level, service, traceId, keyword) ?? [];
        foreach (var log in buffered)
        {
            if (items.Count >= clampedLimit)
            {
                break;
            }
            items.Add(new LogEntryView(
                Timestamp: log.TimestampUtc,
                Level: log.Level,
                Service: log.ServiceName,
                Category: log.Category,
                Message: log.Message,
                TraceId: log.TraceId,
                SpanId: log.SpanId,
                ExceptionType: log.ExceptionType,
                ExceptionMessage: log.ExceptionMessage,
                Host: Environment.MachineName,
                Pod: Environment.GetEnvironmentVariable("HOSTNAME"),
                Origin: "otel_buffer",
                Attributes: log.Attributes));
        }

        var ordered = items
            .OrderByDescending(x => x.Timestamp)
            .Take(clampedLimit)
            .Select(log => log with
            {
                Message = ConsoleLogProjection.Message(log.Message),
                ExceptionMessage = log.ExceptionMessage is null ? null : ConsoleLogProjection.Message(log.ExceptionMessage),
                Attributes = ConsoleLogProjection.Attributes(log.Attributes)
            })
            .ToArray();

        var source = elkLoaded && buffered.Count > 0 ? "hybrid" : (elkLoaded ? "elk" : "in_memory_otel");

        return new
        {
            source,
            edition = effective.DetectedEdition,
            kibanaUrl = effective.Elk.KibanaUrl,
            aspireLogsUrl = BuildAspirePath(effective.Aspire.DashboardUrl, "/structuredlogs"),
            indexPattern = effective.Elk.IndexPattern,
            total = ordered.Length,
            items = ordered
        };
    }

    internal async Task<object> GetTracesAsync(string? service, string? traceId, string? status, string? keyword, int limit, CancellationToken ct)
    {
        var clampedLimit = Math.Clamp(limit <= 0 ? 40 : limit, 1, 100);
        var errorsOnly = string.Equals(status, "error", StringComparison.OrdinalIgnoreCase);
        var slowOnly = string.Equals(status, "slow", StringComparison.OrdinalIgnoreCase);
        var (_, effective, _) = await ResolveEffectiveConfigAsync(ct).ConfigureAwait(false);

        var allSpans = new List<KunCapturedSpan>();
        var externalLoaded = false;

        if (effective.Tracing.Enabled && !string.IsNullOrWhiteSpace(effective.Tracing.QueryUrl))
        {
            var remoteSpans = await TryQueryJaegerSpansAsync(
                effective.Tracing.QueryUrl!, service, traceId, clampedLimit, ct).ConfigureAwait(false);
            if (remoteSpans is not null)
            {
                externalLoaded = true;
                allSpans.AddRange(remoteSpans);
            }
        }

        var localSpans = TelemetryBuffer?.GetRecentSpans(500, null, traceId, false) ?? [];
        foreach (var s in localSpans)
        {
            if (!allSpans.Any(existing => existing.TraceId == s.TraceId && existing.SpanId == s.SpanId))
            {
                allSpans.Add(s);
            }
        }

        var grouped = allSpans
            .Where(s => !string.IsNullOrEmpty(s.TraceId))
            .GroupBy(s => s.TraceId, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var orderedSpans = group.OrderBy(s => s.StartTimeUtc).ToArray();
                var spanIds = new HashSet<string>(orderedSpans.Select(s => s.SpanId), StringComparer.OrdinalIgnoreCase);
                var root = orderedSpans.FirstOrDefault(s => string.IsNullOrEmpty(s.ParentSpanId) || !spanIds.Contains(s.ParentSpanId!))
                    ?? orderedSpans[0];
                var minStart = orderedSpans.Min(s => s.StartTimeUtc);
                var maxEnd = orderedSpans.Max(s => s.StartTimeUtc.AddMilliseconds(Math.Max(0, s.DurationMs)));
                var totalDuration = Math.Round(Math.Max(root.DurationMs, (maxEnd - minStart).TotalMilliseconds), 2);
                var errorCount = orderedSpans.Count(s => string.Equals(s.Status, "Error", StringComparison.OrdinalIgnoreCase));
                var services = orderedSpans.Select(s => s.ServiceName).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

                string? tenantId = null;
                string? userId = null;
                foreach (var sp in orderedSpans)
                {
                    if (tenantId is null && sp.Tags.TryGetValue("tenant.id", out var tid)) tenantId = tid;
                    if (userId is null && sp.Tags.TryGetValue("user.id", out var uid)) userId = uid;
                }

                var waterfall = orderedSpans.Select(sp => new
                {
                    spanId = sp.SpanId,
                    parentSpanId = sp.ParentSpanId,
                    serviceName = sp.ServiceName,
                    sourceName = sp.SourceName,
                    operationName = sp.OperationName,
                    kind = sp.Kind,
                    status = sp.Status,
                    statusDescription = sp.StatusDescription,
                    startTime = sp.StartTimeUtc,
                    offsetMs = Math.Round(Math.Max(0, (sp.StartTimeUtc - minStart).TotalMilliseconds), 2),
                    durationMs = sp.DurationMs,
                    tags = sp.Tags
                }).ToArray();

                return new
                {
                    traceId = group.Key,
                    rootService = root.ServiceName,
                    rootOperation = root.OperationName,
                    startTime = minStart,
                    durationMs = totalDuration,
                    spanCount = orderedSpans.Length,
                    errorCount,
                    status = errorCount > 0 ? "Error" : "Ok",
                    services,
                    tenantId,
                    userId,
                    spans = waterfall
                };
            })
            .Where(t =>
            {
                if (errorsOnly && t.errorCount == 0) return false;
                if (slowOnly && t.durationMs < 300) return false;
                if (!string.IsNullOrWhiteSpace(service) &&
                    !t.services.Any(s => s.Contains(service.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }
                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    var needle = keyword.Trim();
                    if (!t.rootOperation.Contains(needle, StringComparison.OrdinalIgnoreCase) &&
                        !t.traceId.Contains(needle, StringComparison.OrdinalIgnoreCase) &&
                        !t.spans.Any(sp => sp.operationName.Contains(needle, StringComparison.OrdinalIgnoreCase)))
                    {
                        return false;
                    }
                }
                return true;
            })
            .OrderByDescending(t => t.startTime)
            .Take(clampedLimit)
            .ToArray();

        var source = externalLoaded && localSpans.Count > 0 ? "hybrid" : (externalLoaded ? "jaeger_tempo" : "in_memory_otel");

        return new
        {
            source,
            edition = effective.DetectedEdition,
            provider = effective.Tracing.Provider,
            tracingUiUrl = effective.Tracing.ExternalUiUrl,
            aspireTracesUrl = BuildAspirePath(effective.Aspire.DashboardUrl, "/traces"),
            total = grouped.Length,
            traces = grouped
        };
    }

    internal async Task<object> GetConfigViewAsync(bool canManageStack, CancellationToken ct)
    {
        var (revision, effective, hasOverride) = await ResolveEffectiveConfigAsync(ct).ConfigureAwait(false);
        var preset = ReadDeploymentPreset();

        return new
        {
            revision,
            canManageStack,
            hasRuntimeOverride = hasOverride,
            detectedEdition = effective.DetectedEdition,
            editionLabel = EditionLabel(effective.DetectedEdition),
            updatedAt = effective.Doc.UpdatedAt,
            preset = new
            {
                edition = preset.Doc.Edition,
                clusterName = preset.ClusterName,
                inClusterServiceAccountDetected = HasInClusterServiceAccount(),
                k3sApiServerUrl = preset.K3s.ApiServerUrl,
                hasK3sToken = !string.IsNullOrWhiteSpace(preset.PresetK3sToken) || HasInClusterServiceAccount(),
                otlpEndpoint = preset.Otel.OtlpEndpoint,
                prometheusUrl = preset.Prometheus.EndpointUrl,
                grafanaUrl = preset.Grafana.ExternalUrl,
                elasticsearchUrl = preset.Elk.ElasticsearchUrl,
                kibanaUrl = preset.Elk.KibanaUrl,
                tracingProvider = preset.Tracing.Provider,
                tracingQueryUrl = preset.Tracing.QueryUrl,
                tracingUiUrl = preset.Tracing.ExternalUiUrl,
                aspireDashboardUrl = preset.Aspire.DashboardUrl,
                aspireOtlpEndpoint = preset.Aspire.OtlpEndpoint
            },
            config = new
            {
                edition = effective.Doc.Edition,
                clusterName = effective.ClusterName,
                k3s = new
                {
                    enabled = effective.K3s.Enabled,
                    useInCluster = effective.K3s.UseInCluster,
                    apiServerUrl = effective.K3s.ApiServerUrl,
                    hasBearerToken = !string.IsNullOrWhiteSpace(effective.K3s.ProtectedBearerToken)
                        || !string.IsNullOrWhiteSpace(effective.PresetK3sToken)
                        || (effective.K3s.UseInCluster && HasInClusterServiceAccount()),
                    defaultNamespace = effective.K3s.DefaultNamespace
                },
                otel = new
                {
                    enabled = effective.Otel.Enabled,
                    otlpEndpoint = effective.Otel.OtlpEndpoint,
                    protocol = effective.Otel.Protocol,
                    exportTraces = effective.Otel.ExportTraces,
                    exportMetrics = effective.Otel.ExportMetrics,
                    exportLogs = effective.Otel.ExportLogs,
                    enrichBaggage = effective.Otel.EnrichBaggage
                },
                prometheus = new
                {
                    enabled = effective.Prometheus.Enabled,
                    endpointUrl = effective.Prometheus.EndpointUrl,
                    externalUrl = effective.Prometheus.ExternalUrl
                },
                grafana = new
                {
                    enabled = effective.Grafana.Enabled,
                    externalUrl = effective.Grafana.ExternalUrl,
                    nodeDashboardPath = effective.Grafana.NodeDashboardPath,
                    microserviceDashboardPath = effective.Grafana.MicroserviceDashboardPath,
                    hasApiToken = !string.IsNullOrWhiteSpace(effective.Grafana.ProtectedApiToken) || !string.IsNullOrWhiteSpace(effective.PresetGrafanaToken)
                },
                elk = new
                {
                    enabled = effective.Elk.Enabled,
                    elasticsearchUrl = effective.Elk.ElasticsearchUrl,
                    kibanaUrl = effective.Elk.KibanaUrl,
                    indexPattern = effective.Elk.IndexPattern,
                    hasApiKey = !string.IsNullOrWhiteSpace(effective.Elk.ProtectedApiKey) || !string.IsNullOrWhiteSpace(effective.PresetElkApiKey)
                },
                tracing = new
                {
                    enabled = effective.Tracing.Enabled,
                    provider = effective.Tracing.Provider,
                    queryUrl = effective.Tracing.QueryUrl,
                    externalUiUrl = effective.Tracing.ExternalUiUrl
                },
                aspire = new
                {
                    activationMode = effective.Aspire.ActivationMode,
                    dashboardUrl = effective.Aspire.DashboardUrl,
                    otlpEndpoint = effective.Aspire.OtlpEndpoint
                }
            }
        };
    }

    internal async Task<object> SaveConfigAsync(ClusterObservabilityConfigInput input, string actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var now = context.Now;

        using var platform = context.TenantScope(null);
        await using var session = await context.OpenAsync(ct).ConfigureAwait(false);
        var db = session.Context;
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync(
            "SELECT pg_advisory_xact_lock(hashtextextended('kun.identity:cluster_observability', 0))", ct)
            .ConfigureAwait(false);

        var row = await db.EnterpriseProfileConfig
            .SingleOrDefaultAsync(x => x.Id == ClusterObservabilityDocument.ConfigRowId, ct)
            .ConfigureAwait(false);

        var currentRevision = row?.Revision ?? 0L;
        if (input.Revision != currentRevision)
        {
            throw new ErrorException(new Error(PlatformErrors.Conflict) { Pointer = "#/revision" });
        }

        if (input.ResetToPreset)
        {
            if (row is not null)
            {
                db.EnterpriseProfileConfig.Remove(row);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
            await WritePlatformAuditAsync(actor, "observability.config.reset", "恢复节点与可观测中心配置为部署预置值", ct).ConfigureAwait(false);
            return await GetConfigViewAsync(canManageStack: true, ct).ConfigureAwait(false);
        }

        var existing = row is not null && row.Revision > 0
            ? ClusterObservabilityDocument.Parse(row.Document)
            : ReadDeploymentPreset().Doc;

        var normalized = NormalizeConfigInput(input, existing, now);
        var serialized = ClusterObservabilityDocument.Serialize(normalized);
        var nextRevision = currentRevision + 1;

        if (row is null)
        {
            db.EnterpriseProfileConfig.Add(new EnterpriseProfileConfigRow
            {
                Id = ClusterObservabilityDocument.ConfigRowId,
                Revision = nextRevision,
                Document = serialized
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        else
        {
            var changed = await db.EnterpriseProfileConfig
                .Where(x => x.Id == ClusterObservabilityDocument.ConfigRowId && x.Revision == currentRevision)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(x => x.Document, serialized)
                    .SetProperty(x => x.Revision, nextRevision), ct)
                .ConfigureAwait(false);
            if (changed != 1)
            {
                throw new ErrorException(new Error(PlatformErrors.Conflict) { Pointer = "#/revision" });
            }
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        await WritePlatformAuditAsync(actor, "observability.config.updated", $"更新节点与可观测中心连接配置（形态：{normalized.Edition}）", ct).ConfigureAwait(false);
        return await GetConfigViewAsync(canManageStack: true, ct).ConfigureAwait(false);
    }

    internal async Task<object> ProbeStackAsync(ClusterObservabilityProbeInput? draft, CancellationToken ct)
    {
        var (_, effective, _) = await ResolveEffectiveConfigAsync(ct).ConfigureAwait(false);
        if (draft is not null)
        {
            var mergedDoc = NormalizeConfigInput(
                new ClusterObservabilityConfigInput(
                    0, false, effective.Doc.Edition, effective.ClusterName,
                    draft.K3s, draft.Otel, draft.Prometheus, draft.Grafana, draft.Elk, draft.Tracing, draft.Aspire),
                effective.Doc,
                context.Now);
            effective = effective with
            {
                Doc = mergedDoc,
                K3s = mergedDoc.K3s,
                Otel = mergedDoc.Otel,
                Prometheus = mergedDoc.Prometheus,
                Grafana = mergedDoc.Grafana,
                Elk = mergedDoc.Elk,
                Tracing = mergedDoc.Tracing,
                Aspire = mergedDoc.Aspire
            };
        }

        var results = new List<object>();

        // 1. K3s API Server
        var k3sCreds = ResolveK3sCredentials(effective);
        if (effective.K3s.Enabled && k3sCreds is not null)
        {
            results.Add(await ProbeHttpTargetAsync(
                "k3s", "K3s API Server", CombineUrl(k3sCreds.Value.BaseUrl, "/version"),
                k3sCreds.Value.Token is { Length: > 0 } t ? new AuthenticationHeaderValue("Bearer", t) : null,
                k3sCreds.Value.CaCertPath, ct).ConfigureAwait(false));
        }
        else
        {
            results.Add(new
            {
                id = "k3s",
                name = "K3s API Server",
                configured = false,
                reachable = false,
                status = "standalone_host",
                httpStatus = (int?)null,
                latencyMs = 0.0,
                message = "未配置 K3s API，当前使用单机宿主实时状态探针。"
            });
        }

        // 2. Prometheus
        if (effective.Prometheus.Enabled && !string.IsNullOrWhiteSpace(effective.Prometheus.EndpointUrl))
        {
            results.Add(await ProbeHttpTargetAsync(
                "prometheus", "Prometheus", CombineUrl(effective.Prometheus.EndpointUrl!, "/-/healthy"),
                null, null, ct).ConfigureAwait(false));
        }
        else
        {
            results.Add(SkippedProbe("prometheus", "Prometheus", effective.Prometheus.Enabled));
        }

        // 3. Grafana
        if (effective.Grafana.Enabled && !string.IsNullOrWhiteSpace(effective.Grafana.ExternalUrl))
        {
            var token = UnprotectOrNull(effective.Grafana.ProtectedApiToken) ?? effective.PresetGrafanaToken;
            results.Add(await ProbeHttpTargetAsync(
                "grafana", "Grafana", CombineUrl(effective.Grafana.ExternalUrl!, "/api/health"),
                !string.IsNullOrWhiteSpace(token) ? new AuthenticationHeaderValue("Bearer", token) : null,
                null, ct).ConfigureAwait(false));
        }
        else
        {
            results.Add(SkippedProbe("grafana", "Grafana", effective.Grafana.Enabled));
        }

        // 4. ELK (Elasticsearch)
        if (effective.Elk.Enabled && !string.IsNullOrWhiteSpace(effective.Elk.ElasticsearchUrl))
        {
            var apiKey = UnprotectOrNull(effective.Elk.ProtectedApiKey) ?? effective.PresetElkApiKey;
            results.Add(await ProbeHttpTargetAsync(
                "elk", "Elasticsearch (ELK)", CombineUrl(effective.Elk.ElasticsearchUrl!, "/_cluster/health"),
                !string.IsNullOrWhiteSpace(apiKey) ? new AuthenticationHeaderValue("ApiKey", apiKey) : null,
                null, ct).ConfigureAwait(false));
        }
        else
        {
            results.Add(SkippedProbe("elk", "Elasticsearch (ELK)", effective.Elk.Enabled));
        }

        // 5. Distributed Tracing (Jaeger / Tempo)
        if (effective.Tracing.Enabled && !string.IsNullOrWhiteSpace(effective.Tracing.QueryUrl))
        {
            results.Add(await ProbeHttpTargetAsync(
                "tracing", $"OTel 链路追踪 ({effective.Tracing.Provider})",
                CombineUrl(effective.Tracing.QueryUrl!, "/api/services"),
                null, null, ct).ConfigureAwait(false));
        }
        else
        {
            results.Add(SkippedProbe("tracing", "OTel 链路追踪", effective.Tracing.Enabled));
        }

        // 6. Aspire Dashboard (Standalone)
        if (!string.IsNullOrWhiteSpace(effective.Aspire.DashboardUrl))
        {
            results.Add(await ProbeHttpTargetAsync(
                "aspire", "Aspire Dashboard", effective.Aspire.DashboardUrl!, null, null, ct).ConfigureAwait(false));
        }
        else
        {
            results.Add(SkippedProbe("aspire", "Aspire Dashboard", effective.DetectedEdition == "standalone-aspire"));
        }

        return new
        {
            probedAt = context.Now,
            detectedEdition = effective.DetectedEdition,
            results
        };
    }

    // -------------------------------------------------------------------------
    // K3s API + Host Server Fallback Implementation
    // -------------------------------------------------------------------------

    private async Task<(string SourceMode, string? Warning, IReadOnlyList<ClusterNodeView> Nodes)> LoadNodesCoreAsync(
        EffectiveConfig effective,
        CancellationToken ct)
    {
        var k3sCreds = ResolveK3sCredentials(effective);
        string? k3sWarning = null;
        if (effective.K3s.Enabled && k3sCreds is not null)
        {
            try
            {
                var k3sNodes = await FetchK3sNodesAsync(k3sCreds.Value, effective.Prometheus, ct).ConfigureAwait(false);
                if (k3sNodes.Count > 0)
                {
                    return ("k3s_api", null, k3sNodes);
                }
                k3sWarning = "K3s API 未返回任何节点，已回退显示当前宿主服务器运行状态。";
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                k3sWarning = "连接 K3s API 失败（" + ex.Message + "），已回退显示当前宿主服务器运行状态。";
            }
        }

        var localNode = CollectLocalHostNode(effective);
        return ("host_runtime", k3sWarning, [localNode]);
    }

    private async Task<IReadOnlyList<ClusterNodeView>> FetchK3sNodesAsync(
        (string BaseUrl, string? Token, string? CaCertPath) creds,
        PrometheusStoredConfig prometheus,
        CancellationToken ct)
    {
        using var client = CreateHttpClient(creds.CaCertPath);
        using var nodesDoc = await GetK8sJsonAsync(client, creds, "/api/v1/nodes", required: true, ct).ConfigureAwait(false);
        if (nodesDoc is null || !nodesDoc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        // 并行尝试获取 Metrics Server 节点指标、集群 Pod 分布与节点事件（任一可选接口无权限或未安装时优雅降级）
        using var metricsDoc = await GetK8sJsonAsync(client, creds, "/apis/metrics.k8s.io/v1beta1/nodes", required: false, ct).ConfigureAwait(false);
        using var podsDoc = await GetK8sJsonAsync(client, creds, "/api/v1/pods?limit=500", required: false, ct).ConfigureAwait(false);
        using var eventsDoc = await GetK8sJsonAsync(client, creds, "/api/v1/events?fieldSelector=involvedObject.kind=Node&limit=200", required: false, ct).ConfigureAwait(false);

        var metricsByNode = new Dictionary<string, (double CpuCores, long MemoryBytes)>(StringComparer.Ordinal);
        if (metricsDoc is not null && metricsDoc.RootElement.TryGetProperty("items", out var metricItems) && metricItems.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in metricItems.EnumerateArray())
            {
                var name = JsonString(m, "metadata", "name");
                if (string.IsNullOrEmpty(name)) continue;
                var cpu = ParseCpuCores(JsonString(m, "usage", "cpu"));
                var mem = ParseByteQuantity(JsonString(m, "usage", "memory"));
                metricsByNode[name] = (cpu, mem);
            }
        }

        var podsByNode = new Dictionary<string, List<(string Name, string Namespace, string Phase, double ReqCpu, long ReqMem, int Restarts, long AgeSec)>>(StringComparer.Ordinal);
        if (podsDoc is not null && podsDoc.RootElement.TryGetProperty("items", out var podItems) && podItems.ValueKind == JsonValueKind.Array)
        {
            foreach (var pod in podItems.EnumerateArray())
            {
                var nodeName = JsonString(pod, "spec", "nodeName");
                if (string.IsNullOrEmpty(nodeName)) continue;
                var podName = JsonString(pod, "metadata", "name") ?? "pod";
                var ns = JsonString(pod, "metadata", "namespace") ?? "default";
                var phase = JsonString(pod, "status", "phase") ?? "Unknown";
                var created = ParseTime(JsonString(pod, "metadata", "creationTimestamp"));
                var ageSec = created.HasValue ? Math.Max(0L, (long)(context.Now - created.Value).TotalSeconds) : 0L;

                double reqCpu = 0;
                long reqMem = 0;
                if (pod.TryGetProperty("spec", out var spec) && spec.TryGetProperty("containers", out var containers) && containers.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in containers.EnumerateArray())
                    {
                        reqCpu += ParseCpuCores(JsonString(c, "resources", "requests", "cpu"));
                        reqMem += ParseByteQuantity(JsonString(c, "resources", "requests", "memory"));
                    }
                }

                var restarts = 0;
                if (pod.TryGetProperty("status", out var st) && st.TryGetProperty("containerStatuses", out var cStatuses) && cStatuses.ValueKind == JsonValueKind.Array)
                {
                    foreach (var cs in cStatuses.EnumerateArray())
                    {
                        if (cs.TryGetProperty("restartCount", out var rc) && rc.TryGetInt32(out var count))
                        {
                            restarts += count;
                        }
                    }
                }

                if (!podsByNode.TryGetValue(nodeName, out var list))
                {
                    list = [];
                    podsByNode[nodeName] = list;
                }
                list.Add((podName, ns, phase, reqCpu, reqMem, restarts, ageSec));
            }
        }

        var eventsByNode = new Dictionary<string, List<NodeEventView>>(StringComparer.Ordinal);
        if (eventsDoc is not null && eventsDoc.RootElement.TryGetProperty("items", out var eventItems) && eventItems.ValueKind == JsonValueKind.Array)
        {
            foreach (var ev in eventItems.EnumerateArray())
            {
                var targetNode = JsonString(ev, "involvedObject", "name");
                if (string.IsNullOrEmpty(targetNode)) continue;
                if (!eventsByNode.TryGetValue(targetNode, out var evList))
                {
                    evList = [];
                    eventsByNode[targetNode] = evList;
                }
                if (evList.Count < 10)
                {
                    var count = ev.TryGetProperty("count", out var cProp) && cProp.TryGetInt32(out var cVal) ? cVal : 1;
                    evList.Add(new NodeEventView(
                        Type: JsonString(ev, "type") ?? "Normal",
                        Reason: JsonString(ev, "reason") ?? "",
                        Message: JsonString(ev, "message") ?? "",
                        Count: count,
                        LastTimestamp: ParseTime(JsonString(ev, "lastTimestamp") ?? JsonString(ev, "eventTime"))));
                }
            }
        }

        Dictionary<string, double>? promLoadByInstance = null;
        if (prometheus.Enabled && !string.IsNullOrWhiteSpace(prometheus.EndpointUrl))
        {
            promLoadByInstance = await TryQueryPrometheusNodeLoadAsync(prometheus.EndpointUrl!, ct).ConfigureAwait(false);
        }

        var result = new List<ClusterNodeView>();
        foreach (var node in items.EnumerateArray())
        {
            var name = JsonString(node, "metadata", "name") ?? "unknown-node";
            var unschedulable = node.TryGetProperty("spec", out var specEl) &&
                specEl.TryGetProperty("unschedulable", out var unsEl) && unsEl.ValueKind == JsonValueKind.True;
            var createdAt = ParseTime(JsonString(node, "metadata", "creationTimestamp"));
            var uptimeSec = createdAt.HasValue ? Math.Max(0L, (long)(context.Now - createdAt.Value).TotalSeconds) : 0L;

            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            var roles = new List<string>();
            if (node.TryGetProperty("metadata", out var meta) && meta.TryGetProperty("labels", out var lbls) && lbls.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in lbls.EnumerateObject())
                {
                    var val = prop.Value.GetString() ?? "";
                    labels[prop.Name] = val;
                    if (prop.Name.StartsWith("node-role.kubernetes.io/", StringComparison.Ordinal))
                    {
                        var role = prop.Name["node-role.kubernetes.io/".Length..];
                        if (!string.IsNullOrWhiteSpace(role) && !roles.Contains(role, StringComparer.OrdinalIgnoreCase))
                        {
                            roles.Add(role);
                        }
                    }
                }
            }
            if (roles.Count == 0)
            {
                roles.Add("worker");
            }

            string internalIp = "";
            string? externalIp = null;
            if (node.TryGetProperty("status", out var statusEl) && statusEl.TryGetProperty("addresses", out var addrs) && addrs.ValueKind == JsonValueKind.Array)
            {
                foreach (var addr in addrs.EnumerateArray())
                {
                    var type = JsonString(addr, "type");
                    var address = JsonString(addr, "address");
                    if (string.IsNullOrEmpty(address)) continue;
                    if (type == "InternalIP") internalIp = address;
                    else if (type == "ExternalIP") externalIp = address;
                }
            }

            var conditions = new List<NodeConditionView>();
            var isReady = false;
            if (node.TryGetProperty("status", out var st2) && st2.TryGetProperty("conditions", out var conds) && conds.ValueKind == JsonValueKind.Array)
            {
                foreach (var cond in conds.EnumerateArray())
                {
                    var cType = JsonString(cond, "type") ?? "";
                    var cStatus = JsonString(cond, "status") ?? "Unknown";
                    if (cType == "Ready" && cStatus == "True")
                    {
                        isReady = true;
                    }
                    conditions.Add(new NodeConditionView(
                        Type: cType,
                        Status: cStatus,
                        Reason: JsonString(cond, "reason") ?? "",
                        Message: JsonString(cond, "message") ?? "",
                        LastTransitionTime: ParseTime(JsonString(cond, "lastTransitionTime"))));
                }
            }

            var taints = new List<NodeTaintView>();
            if (node.TryGetProperty("spec", out var sp2) && sp2.TryGetProperty("taints", out var taintsEl) && taintsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in taintsEl.EnumerateArray())
                {
                    taints.Add(new NodeTaintView(
                        Key: JsonString(t, "key") ?? "",
                        Value: JsonString(t, "value"),
                        Effect: JsonString(t, "effect") ?? ""));
                }
            }

            var capCpu = Math.Max(0.1, ParseCpuCores(JsonString(node, "status", "capacity", "cpu")));
            var allocCpu = Math.Max(0.1, ParseCpuCores(JsonString(node, "status", "allocatable", "cpu")));
            var capMem = Math.Max(1L, ParseByteQuantity(JsonString(node, "status", "capacity", "memory")));
            var allocMem = Math.Max(1L, ParseByteQuantity(JsonString(node, "status", "allocatable", "memory")));
            var capDisk = ParseByteQuantity(JsonString(node, "status", "capacity", "ephemeral-storage"));
            var allocDisk = ParseByteQuantity(JsonString(node, "status", "allocatable", "ephemeral-storage"));
            var capPods = int.TryParse(JsonString(node, "status", "allocatable", "pods") ?? JsonString(node, "status", "capacity", "pods"), out var pCap) ? pCap : 110;

            podsByNode.TryGetValue(name, out var nodePods);
            nodePods ??= [];

            double usedCpu;
            long usedMem;
            if (metricsByNode.TryGetValue(name, out var liveUsage))
            {
                usedCpu = Math.Round(liveUsage.CpuCores, 3);
                usedMem = liveUsage.MemoryBytes;
            }
            else
            {
                usedCpu = Math.Round(nodePods.Where(p => p.Phase == "Running").Sum(p => p.ReqCpu), 3);
                usedMem = nodePods.Where(p => p.Phase == "Running").Sum(p => p.ReqMem);
            }

            var usedDisk = capDisk > allocDisk && allocDisk > 0 ? capDisk - allocDisk : 0L;
            var runningPods = nodePods.Count(p => p.Phase == "Running");
            var pendingPods = nodePods.Count(p => p.Phase == "Pending");
            var failedPods = nodePods.Count(p => p.Phase is "Failed" or "Unknown");

            double? load1 = null;
            if (promLoadByInstance is not null)
            {
                if (!string.IsNullOrEmpty(internalIp) && promLoadByInstance.TryGetValue(internalIp, out var lVal)) load1 = lVal;
                else if (promLoadByInstance.TryGetValue(name, out var nVal)) load1 = nVal;
            }

            var nodeStatus = !isReady
                ? "NotReady"
                : (unschedulable ? "SchedulingDisabled" : "Ready");

            var workloads = nodePods
                .OrderByDescending(p => p.ReqMem)
                .Take(25)
                .Select(p => new NodeWorkloadView(p.Name, p.Namespace, p.Phase, Math.Round(p.ReqCpu, 3), p.ReqMem, p.Restarts, p.AgeSec))
                .ToArray();

            eventsByNode.TryGetValue(name, out var nodeEvents);

            result.Add(new ClusterNodeView(
                Name: name,
                Status: nodeStatus,
                Schedulable: !unschedulable,
                Roles: roles.ToArray(),
                InternalIp: internalIp,
                ExternalIp: externalIp,
                OsImage: JsonString(node, "status", "nodeInfo", "osImage") ?? "Linux",
                Architecture: JsonString(node, "status", "nodeInfo", "architecture") ?? "amd64",
                KernelVersion: JsonString(node, "status", "nodeInfo", "kernelVersion") ?? "",
                KubeletVersion: JsonString(node, "status", "nodeInfo", "kubeletVersion") ?? "k3s",
                ContainerRuntime: JsonString(node, "status", "nodeInfo", "containerRuntimeVersion") ?? "containerd",
                UptimeSeconds: uptimeSec,
                CreatedAt: createdAt,
                Cpu: new NodeCpuMetrics(
                    CapacityCores: Math.Round(capCpu, 2),
                    AllocatableCores: Math.Round(allocCpu, 2),
                    UsedCores: Math.Round(usedCpu, 2),
                    UsagePercent: Math.Round(Math.Clamp(usedCpu / capCpu * 100.0, 0, 100), 1),
                    Load1: load1),
                Memory: new NodeByteMetrics(
                    CapacityBytes: capMem,
                    AllocatableBytes: allocMem,
                    UsedBytes: usedMem,
                    UsagePercent: Math.Round(Math.Clamp((double)usedMem / capMem * 100.0, 0, 100), 1)),
                Disk: new NodeByteMetrics(
                    CapacityBytes: capDisk,
                    AllocatableBytes: allocDisk,
                    UsedBytes: usedDisk,
                    UsagePercent: capDisk > 0 ? Math.Round(Math.Clamp((double)usedDisk / capDisk * 100.0, 0, 100), 1) : 0),
                Pods: new NodePodMetrics(
                    Capacity: capPods,
                    Running: runningPods,
                    Pending: pendingPods,
                    Failed: failedPods,
                    UsagePercent: capPods > 0 ? Math.Round(Math.Clamp(runningPods * 100.0 / capPods, 0, 100), 1) : 0),
                Network: new NodeNetworkMetrics(0, 0, 1),
                Conditions: conditions.ToArray(),
                Labels: labels,
                Taints: taints.ToArray(),
                Workloads: workloads,
                Events: (nodeEvents ?? []).ToArray()));
        }

        return result;
    }

    private ClusterNodeView CollectLocalHostNode(EffectiveConfig effective)
    {
        using var proc = Process.GetCurrentProcess();
        var gcInfo = GC.GetGCMemoryInfo();
        var cores = Math.Max(1, Environment.ProcessorCount);
        var uptimeSec = Math.Max(1L, Environment.TickCount64 / 1000L);
        var usedCpuCores = Math.Round(Math.Clamp(proc.TotalProcessorTime.TotalSeconds / uptimeSec, 0.02, cores), 2);
        var cpuPct = Math.Round(Math.Clamp(usedCpuCores / cores * 100.0, 0, 100), 1);

        var totalMem = gcInfo.TotalAvailableMemoryBytes > 0 ? gcInfo.TotalAvailableMemoryBytes : Math.Max(proc.WorkingSet64 * 4, 4L * 1024 * 1024 * 1024);
        var usedMem = gcInfo.MemoryLoadBytes > 0 && gcInfo.MemoryLoadBytes <= totalMem
            ? gcInfo.MemoryLoadBytes
            : Math.Min(totalMem, proc.WorkingSet64);
        var memPct = totalMem > 0 ? Math.Round(Math.Clamp((double)usedMem / totalMem * 100.0, 0, 100), 1) : 0;

        long totalDisk = 0;
        long freeDisk = 0;
        try
        {
            var rootDrive = DriveInfo.GetDrives()
                .Where(d => d.IsReady && d.DriveType == DriveType.Fixed && d.TotalSize > 0)
                .OrderByDescending(d => d.TotalSize)
                .FirstOrDefault();
            if (rootDrive is not null)
            {
                totalDisk = rootDrive.TotalSize;
                freeDisk = rootDrive.AvailableFreeSpace;
            }
        }
        catch (IOException)
        {
            // 受限沙箱文件系统不可枚举时保持 0。
        }
        catch (UnauthorizedAccessException)
        {
        }
        var usedDisk = Math.Max(0L, totalDisk - freeDisk);
        var diskPct = totalDisk > 0 ? Math.Round(Math.Clamp((double)usedDisk / totalDisk * 100.0, 0, 100), 1) : 0;

        long rxBytes = 0;
        long txBytes = 0;
        var nicCount = 0;
        var localIp = "127.0.0.1";
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }
                nicCount++;
                var stats = nic.GetIPStatistics();
                rxBytes += stats.BytesReceived;
                txBytes += stats.BytesSent;
                if (localIp == "127.0.0.1")
                {
                    var ipv4 = nic.GetIPProperties().UnicastAddresses
                        .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address));
                    if (ipv4 is not null)
                    {
                        localIp = ipv4.Address.ToString();
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
        }

        var procAge = Math.Max(1L, (long)(context.Now - new DateTimeOffset(proc.StartTime.ToUniversalTime())).TotalSeconds);
        var workloads = new List<NodeWorkloadView>
        {
            new("kun-platform", "standalone", "Running", usedCpuCores, proc.WorkingSet64, 0, procAge)
        };
        if (effective.DetectedEdition == "standalone-aspire")
        {
            workloads.Add(new("aspire-dashboard", "aspire", "Running", 0.05, 128L * 1024 * 1024, 0, procAge));
        }

        return new ClusterNodeView(
            Name: Environment.MachineName.ToLowerInvariant(),
            Status: "Ready",
            Schedulable: true,
            Roles: [effective.DetectedEdition == "standalone-aspire" ? "standalone-aspire" : "standalone-host"],
            InternalIp: localIp,
            ExternalIp: null,
            OsImage: RuntimeInformation.OSDescription.Trim(),
            Architecture: RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
            KernelVersion: Environment.OSVersion.VersionString,
            KubeletVersion: effective.DetectedEdition == "standalone-aspire" ? "Aspire Host" : "Standalone Host",
            ContainerRuntime: RuntimeInformation.FrameworkDescription,
            UptimeSeconds: uptimeSec,
            CreatedAt: context.Now.AddSeconds(-uptimeSec),
            Cpu: new NodeCpuMetrics(cores, cores, usedCpuCores, cpuPct, null),
            Memory: new NodeByteMetrics(totalMem, totalMem, usedMem, memPct),
            Disk: new NodeByteMetrics(totalDisk, freeDisk, usedDisk, diskPct),
            Pods: new NodePodMetrics(64, workloads.Count, 0, 0, Math.Round(workloads.Count * 100.0 / 64.0, 1)),
            Network: new NodeNetworkMetrics(rxBytes, txBytes, Math.Max(1, nicCount)),
            Conditions:
            [
                new("Ready", "True", "HostHealthy", "单机宿主进程与运行时健康探针正常", context.Now.AddSeconds(-uptimeSec)),
                new("MemoryPressure", memPct >= 90 ? "True" : "False", "HostMemoryCheck", $"内存使用率 {memPct}%", context.Now),
                new("DiskPressure", diskPct >= 90 ? "True" : "False", "HostDiskCheck", $"磁盘使用率 {diskPct}%", context.Now)
            ],
            Labels: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["kun.io/edition"] = effective.DetectedEdition,
                ["kubernetes.io/arch"] = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
                ["kubernetes.io/os"] = OperatingSystem.IsLinux() ? "linux" : (OperatingSystem.IsMacOS() ? "darwin" : "windows")
            },
            Taints: [],
            Workloads: workloads.ToArray(),
            Events: []);
    }

    // -------------------------------------------------------------------------
    // Prometheus / ELK / Jaeger / Probe Helpers
    // -------------------------------------------------------------------------

    private async Task<(double? RequestsPerSecond, double? ErrorRatePercent, double? P95LatencyMs, List<object> Targets, List<object> Series)?> TryQueryPrometheusOverviewAsync(
        string baseUrl,
        CancellationToken ct)
    {
        try
        {
            using var client = CreateHttpClient();
            var targets = new List<object>();
            using var targetsRes = await client.GetAsync(CombineUrl(baseUrl, "/api/v1/targets?state=active"), ct).ConfigureAwait(false);
            if (targetsRes.IsSuccessStatusCode)
            {
                await using var stream = await targetsRes.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("data", out var data) &&
                    data.TryGetProperty("activeTargets", out var active) &&
                    active.ValueKind == JsonValueKind.Array)
                {
                    foreach (var t in active.EnumerateArray().Take(30))
                    {
                        var job = JsonString(t, "labels", "job") ?? "unknown";
                        var instance = JsonString(t, "labels", "instance") ?? "";
                        var health = JsonString(t, "health") ?? "unknown";
                        var lastScrape = JsonString(t, "lastScrape");
                        var lastErr = JsonString(t, "lastError") ?? "";
                        var durSec = t.TryGetProperty("lastScrapeDuration", out var dProp) && dProp.TryGetDouble(out var dVal) ? dVal : 0.0;
                        targets.Add(new
                        {
                            job,
                            instance,
                            health,
                            lastScrape,
                            scrapeDurationMs = Math.Round(durSec * 1000.0, 2),
                            lastError = lastErr
                        });
                    }
                }
            }

            var cpuScalar = await QueryPromScalarAsync(client, baseUrl, "100 - (avg(rate(node_cpu_seconds_total{mode=\"idle\"}[5m])) * 100)", ct).ConfigureAwait(false);
            var memScalar = await QueryPromScalarAsync(client, baseUrl, "(1 - sum(node_memory_MemAvailable_bytes) / sum(node_memory_MemTotal_bytes)) * 100", ct).ConfigureAwait(false);
            var rpsScalar = await QueryPromScalarAsync(client, baseUrl, "sum(rate(http_server_request_duration_seconds_count[5m]))", ct).ConfigureAwait(false);

            var series = new List<object>();
            if (cpuScalar.HasValue)
            {
                var v = Math.Round(cpuScalar.Value, 1);
                series.Add(new { key = "cluster_cpu_percent", label = "集群节点平均 CPU 使用率", unit = "%", current = v, threshold = 80.0, status = v >= 80 ? "warn" : "healthy" });
            }
            if (memScalar.HasValue)
            {
                var v = Math.Round(memScalar.Value, 1);
                series.Add(new { key = "cluster_memory_percent", label = "集群节点总体内存使用率", unit = "%", current = v, threshold = 85.0, status = v >= 85 ? "warn" : "healthy" });
            }
            if (targets.Count == 0 && series.Count == 0 && !rpsScalar.HasValue)
            {
                return null;
            }

            return (rpsScalar.HasValue ? Math.Round(rpsScalar.Value, 2) : null, null, null, targets, series);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    private static async Task<double?> QueryPromScalarAsync(HttpClient client, string baseUrl, string promQl, CancellationToken ct)
    {
        using var res = await client.GetAsync(CombineUrl(baseUrl, "/api/v1/query?query=" + Uri.EscapeDataString(promQl)), ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode) return null;
        await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        if (doc.RootElement.TryGetProperty("data", out var data) &&
            data.TryGetProperty("result", out var arr) &&
            arr.ValueKind == JsonValueKind.Array &&
            arr.GetArrayLength() > 0)
        {
            var first = arr[0];
            if (first.TryGetProperty("value", out var valArr) && valArr.ValueKind == JsonValueKind.Array && valArr.GetArrayLength() >= 2)
            {
                var str = valArr[1].GetString();
                if (double.TryParse(str, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed))
                {
                    return parsed;
                }
            }
        }
        return null;
    }

    private async Task<Dictionary<string, double>?> TryQueryPrometheusNodeLoadAsync(string baseUrl, CancellationToken ct)
    {
        try
        {
            using var client = CreateHttpClient();
            using var res = await client.GetAsync(CombineUrl(baseUrl, "/api/v1/query?query=node_load1"), ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;
            await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("result", out var result) ||
                result.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var dict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in result.EnumerateArray())
            {
                var inst = JsonString(item, "metric", "instance") ?? JsonString(item, "metric", "node") ?? "";
                var hostPart = inst.Split(':', 2)[0];
                if (!string.IsNullOrEmpty(hostPart) &&
                    item.TryGetProperty("value", out var vArr) &&
                    vArr.ValueKind == JsonValueKind.Array &&
                    vArr.GetArrayLength() >= 2 &&
                    double.TryParse(vArr[1].GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                {
                    dict[hostPart] = Math.Round(val, 2);
                }
            }
            return dict;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<LogEntryView>?> TryQueryElasticsearchLogsAsync(
        string esBaseUrl,
        string indexPattern,
        string? apiKey,
        string? level,
        string? service,
        string? traceId,
        string? keyword,
        int limit,
        CancellationToken ct)
    {
        try
        {
            using var client = CreateHttpClient();
            var idx = string.IsNullOrWhiteSpace(indexPattern) ? "k3s-logs-*,kun-logs-*" : indexPattern.Trim();
            var url = CombineUrl(esBaseUrl, "/" + Uri.EscapeDataString(idx) + "/_search");

            var filters = new List<object>();
            if (!string.IsNullOrWhiteSpace(traceId))
            {
                filters.Add(new { multi_match = new { query = traceId.Trim(), fields = EsTraceFields } });
            }
            if (!string.IsNullOrWhiteSpace(level) && !string.Equals(level, "ALL", StringComparison.OrdinalIgnoreCase))
            {
                filters.Add(new { multi_match = new { query = level.Trim(), fields = EsLevelFields } });
            }
            if (!string.IsNullOrWhiteSpace(service))
            {
                filters.Add(new { multi_match = new { query = service.Trim(), fields = EsServiceFields } });
            }
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                filters.Add(new { multi_match = new { query = keyword.Trim(), fields = EsMessageFields } });
            }

            object queryObj = filters.Count == 0
                ? new { match_all = new { } }
                : new { @bool = new { must = filters } };

            var payload = JsonSerializer.Serialize(new
            {
                size = limit,
                sort = new object[] { new Dictionary<string, string> { ["@timestamp"] = "desc" } },
                query = queryObj
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("ApiKey", apiKey);
            }

            using var res = await client.SendAsync(req, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;

            await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("hits", out var hitsObj) ||
                !hitsObj.TryGetProperty("hits", out var hitsArr) ||
                hitsArr.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var logs = new List<LogEntryView>();
            foreach (var hit in hitsArr.EnumerateArray())
            {
                if (!hit.TryGetProperty("_source", out var src) || src.ValueKind != JsonValueKind.Object) continue;
                var ts = ParseTime(JsonString(src, "@timestamp") ?? JsonString(src, "Timestamp")) ?? context.Now;
                var lvl = (JsonString(src, "log", "level") ?? JsonString(src, "SeverityText") ?? JsonString(src, "level") ?? "INFO").ToUpperInvariant();
                var svc = JsonString(src, "service", "name") ?? JsonString(src, "Resource", "service.name") ?? JsonString(src, "kubernetes", "container", "name") ?? "k3s-workload";
                var msg = JsonString(src, "message") ?? JsonString(src, "Body") ?? "";
                var trId = JsonString(src, "trace", "id") ?? JsonString(src, "TraceId");
                var spId = JsonString(src, "span", "id") ?? JsonString(src, "SpanId");
                var host = JsonString(src, "host", "name") ?? JsonString(src, "kubernetes", "node", "name");
                var pod = JsonString(src, "kubernetes", "pod", "name");

                logs.Add(new LogEntryView(
                    Timestamp: ts,
                    Level: lvl,
                    Service: svc,
                    Category: JsonString(src, "log", "logger") ?? "ELK",
                    Message: msg,
                    TraceId: trId,
                    SpanId: spId,
                    ExceptionType: JsonString(src, "error", "type"),
                    ExceptionMessage: JsonString(src, "error", "message"),
                    Host: host,
                    Pod: pod,
                    Origin: "elk",
                    Attributes: new Dictionary<string, string>(StringComparer.Ordinal)));
            }
            return logs;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<KunCapturedSpan>?> TryQueryJaegerSpansAsync(
        string queryBaseUrl,
        string? service,
        string? traceId,
        int limit,
        CancellationToken ct)
    {
        try
        {
            using var client = CreateHttpClient();
            string path;
            if (!string.IsNullOrWhiteSpace(traceId))
            {
                path = "/api/traces/" + Uri.EscapeDataString(traceId.Trim());
            }
            else
            {
                var svc = string.IsNullOrWhiteSpace(service) ? "kun-platform" : service.Trim();
                path = $"/api/traces?service={Uri.EscapeDataString(svc)}&limit={limit}";
            }

            using var res = await client.GetAsync(CombineUrl(queryBaseUrl, path), ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;

            await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("data", out var dataArr) || dataArr.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var spans = new List<KunCapturedSpan>();
            foreach (var traceObj in dataArr.EnumerateArray())
            {
                var processes = new Dictionary<string, string>(StringComparer.Ordinal);
                if (traceObj.TryGetProperty("processes", out var procObj) && procObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in procObj.EnumerateObject())
                    {
                        processes[p.Name] = JsonString(p.Value, "serviceName") ?? "service";
                    }
                }

                if (!traceObj.TryGetProperty("spans", out var spanArr) || spanArr.ValueKind != JsonValueKind.Array) continue;
                foreach (var sp in spanArr.EnumerateArray())
                {
                    var tId = JsonString(sp, "traceID") ?? "";
                    var sId = JsonString(sp, "spanID") ?? "";
                    if (string.IsNullOrEmpty(tId) || string.IsNullOrEmpty(sId)) continue;

                    string? parentId = null;
                    if (sp.TryGetProperty("references", out var refs) && refs.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var r in refs.EnumerateArray())
                        {
                            if (JsonString(r, "refType") == "CHILD_OF")
                            {
                                parentId = JsonString(r, "spanID");
                                break;
                            }
                        }
                    }

                    var pId = JsonString(sp, "processID") ?? "";
                    var svcName = processes.GetValueOrDefault(pId, "kun-service");
                    var startMicros = sp.TryGetProperty("startTime", out var stProp) && stProp.TryGetInt64(out var stVal) ? stVal : 0L;
                    var durMicros = sp.TryGetProperty("duration", out var dProp) && dProp.TryGetInt64(out var dVal) ? dVal : 0L;

                    var tags = new Dictionary<string, string>(StringComparer.Ordinal);
                    var isError = false;
                    if (sp.TryGetProperty("tags", out var tagArr) && tagArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var tg in tagArr.EnumerateArray())
                        {
                            var k = JsonString(tg, "key");
                            if (string.IsNullOrEmpty(k)) continue;
                            var valText = tg.TryGetProperty("value", out var vEl) ? vEl.ToString() : "";
                            tags[k] = valText;
                            if ((k == "error" && string.Equals(valText, "true", StringComparison.OrdinalIgnoreCase)) ||
                                (k == "otel.status_code" && string.Equals(valText, "ERROR", StringComparison.OrdinalIgnoreCase)))
                            {
                                isError = true;
                            }
                        }
                    }

                    spans.Add(new KunCapturedSpan(
                        traceId: tId,
                        spanId: sId,
                        parentSpanId: parentId,
                        serviceName: svcName,
                        sourceName: "OTLP",
                        operationName: JsonString(sp, "operationName") ?? "span",
                        kind: tags.GetValueOrDefault("span.kind", "Internal"),
                        status: isError ? "Error" : "Ok",
                        statusDescription: tags.GetValueOrDefault("otel.status_description"),
                        startTimeUtc: startMicros > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(startMicros / 1000) : context.Now,
                        durationMs: Math.Round(durMicros / 1000.0, 3),
                        tags: tags));
                }
            }

            return spans;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    private async Task<object> ProbeHttpTargetAsync(
        string id,
        string name,
        string url,
        AuthenticationHeaderValue? auth,
        string? caCertPath,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var client = CreateHttpClient(caCertPath, timeoutSeconds: 5);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (auth is not null)
            {
                req.Headers.Authorization = auth;
            }
            using var res = await client.SendAsync(req, ct).ConfigureAwait(false);
            sw.Stop();
            var ok = res.IsSuccessStatusCode;
            return new
            {
                id,
                name,
                configured = true,
                reachable = ok,
                status = ok ? "healthy" : "unhealthy",
                httpStatus = (int?)res.StatusCode,
                latencyMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
                message = ok ? $"连通正常（HTTP {(int)res.StatusCode}）" : $"端点响应异常（HTTP {(int)res.StatusCode}）"
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            sw.Stop();
            return new
            {
                id,
                name,
                configured = true,
                reachable = false,
                status = "unreachable",
                httpStatus = (int?)null,
                latencyMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
                message = "连接失败：" + ex.Message
            };
        }
    }

    private static object SkippedProbe(string id, string name, bool enabled) => new
    {
        id,
        name,
        configured = false,
        reachable = false,
        status = enabled ? "missing_endpoint" : "disabled",
        httpStatus = (int?)null,
        latencyMs = 0.0,
        message = enabled ? "尚未配置组件访问地址" : "当前版本/配置未启用该组件"
    };

    private static async Task<JsonDocument?> GetK8sJsonAsync(
        HttpClient client,
        (string BaseUrl, string? Token, string? CaCertPath) creds,
        string relativePath,
        bool required,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, CombineUrl(creds.BaseUrl, relativePath));
        if (!string.IsNullOrWhiteSpace(creds.Token))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", creds.Token);
        }
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var res = await client.SendAsync(req, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            if (required)
            {
                throw new HttpRequestException($"K3s API HTTP {(int)res.StatusCode}");
            }
            return null;
        }
        await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
    }

    // -------------------------------------------------------------------------
    // Configuration Resolution, Encryption, Validation & Quantity Parsers
    // -------------------------------------------------------------------------

    private sealed record EffectiveConfig(
        ClusterObservabilityDocument Doc,
        string DetectedEdition,
        string ClusterName,
        K3sStoredConfig K3s,
        OtelStoredConfig Otel,
        PrometheusStoredConfig Prometheus,
        GrafanaStoredConfig Grafana,
        ElkStoredConfig Elk,
        TracingStoredConfig Tracing,
        AspireStoredConfig Aspire,
        string? PresetK3sToken,
        string? PresetGrafanaToken,
        string? PresetElkApiKey);

    private EffectiveConfig ReadDeploymentPreset()
    {
        var cfg = Configuration;
        string? Get(string key) => cfg?[key];

        var inCluster = HasInClusterServiceAccount();
        var envOtlp = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
        var envAspireUi = Environment.GetEnvironmentVariable("ASPIRE_DASHBOARD_URL")
            ?? Environment.GetEnvironmentVariable("DOTNET_DASHBOARD_FRONTEND_ENDPOINT_URL")?.Split(';', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        var envAspireOtlp = Environment.GetEnvironmentVariable("DOTNET_DASHBOARD_OTLP_ENDPOINT_URL")
            ?? Environment.GetEnvironmentVariable("ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL");

        var rawEdition = (Get("Observability:Edition") ?? "auto").Trim().ToLowerInvariant();
        var k3sApiUrl = NullIfWhiteSpace(Get("Observability:K3s:ApiServerUrl"))
            ?? (inCluster ? InClusterDefaultApi : null);
        var k3sEnabled = ParseBool(Get("Observability:K3s:Enabled"), inCluster || !string.IsNullOrWhiteSpace(k3sApiUrl));
        var useInCluster = ParseBool(Get("Observability:K3s:UseInCluster"), inCluster || string.IsNullOrWhiteSpace(Get("Observability:K3s:ApiServerUrl")));

        var detectedEdition = ResolveDetectedEdition(rawEdition, inCluster, k3sApiUrl, envOtlp, envAspireOtlp, Get("Observability:Aspire:DashboardUrl") ?? envAspireUi);
        var isK3s = detectedEdition == "k3s";

        var otlpEndpoint = NullIfWhiteSpace(Get("Observability:OtlpEndpoint"))
            ?? NullIfWhiteSpace(envOtlp)
            ?? (isK3s ? "http://otel-collector.observability.svc.cluster.local:4317" : null);

        var promUrl = NullIfWhiteSpace(Get("Observability:Prometheus:EndpointUrl"))
            ?? (isK3s ? "http://prometheus.observability.svc.cluster.local:9090" : null);
        var promExt = NullIfWhiteSpace(Get("Observability:Prometheus:ExternalUrl"));
        var promEnabled = ParseBool(Get("Observability:Prometheus:Enabled"), isK3s || !string.IsNullOrWhiteSpace(promUrl));

        var grafanaExt = NullIfWhiteSpace(Get("Observability:Grafana:ExternalUrl"));
        var grafanaEnabled = ParseBool(Get("Observability:Grafana:Enabled"), isK3s || !string.IsNullOrWhiteSpace(grafanaExt));

        var esUrl = NullIfWhiteSpace(Get("Observability:Elk:ElasticsearchUrl"))
            ?? (isK3s ? "http://elasticsearch.observability.svc.cluster.local:9200" : null);
        var kibanaUrl = NullIfWhiteSpace(Get("Observability:Elk:KibanaUrl"));
        var elkIndex = NullIfWhiteSpace(Get("Observability:Elk:IndexPattern")) ?? "k3s-logs-*,kun-logs-*";
        var elkEnabled = ParseBool(Get("Observability:Elk:Enabled"), isK3s || !string.IsNullOrWhiteSpace(esUrl));

        var traceProvider = NullIfWhiteSpace(Get("Observability:Tracing:Provider")) ?? "jaeger";
        var traceQueryUrl = NullIfWhiteSpace(Get("Observability:Tracing:QueryUrl"))
            ?? (isK3s ? "http://jaeger-query.observability.svc.cluster.local:16686" : null);
        var traceUiUrl = NullIfWhiteSpace(Get("Observability:Tracing:ExternalUiUrl"));
        var traceEnabled = ParseBool(Get("Observability:Tracing:Enabled"), isK3s || !string.IsNullOrWhiteSpace(traceQueryUrl));

        var aspireMode = NullIfWhiteSpace(Get("Observability:Aspire:ActivationMode"))
            ?? (detectedEdition == "standalone-aspire" ? "enabled" : "on_demand");
        var aspireUi = NullIfWhiteSpace(Get("Observability:Aspire:DashboardUrl")) ?? NullIfWhiteSpace(envAspireUi);
        var aspireOtlp = NullIfWhiteSpace(Get("Observability:Aspire:OtlpEndpoint"))
            ?? NullIfWhiteSpace(envAspireOtlp)
            ?? (detectedEdition == "standalone-aspire" ? otlpEndpoint : null);

        var clusterName = NullIfWhiteSpace(Get("Observability:ClusterName"))
            ?? (isK3s ? "k3s-production" : Environment.MachineName.ToLowerInvariant());

        var doc = new ClusterObservabilityDocument(
            Edition: rawEdition,
            ClusterName: clusterName,
            K3s: new(k3sEnabled, useInCluster, k3sApiUrl, null, NullIfWhiteSpace(Get("Observability:K3s:DefaultNamespace")) ?? "default"),
            Otel: new(
                Enabled: ParseBool(Get("Observability:Enabled"), true),
                OtlpEndpoint: otlpEndpoint,
                Protocol: NullIfWhiteSpace(Get("Observability:Protocol")) ?? "grpc",
                ExportTraces: ParseBool(Get("Observability:TracingEnabled"), true),
                ExportMetrics: ParseBool(Get("Observability:MetricsEnabled"), true),
                ExportLogs: ParseBool(Get("Observability:LoggingEnabled"), true),
                EnrichBaggage: ParseBool(Get("Observability:EnrichBaggage"), true)),
            Prometheus: new(promEnabled, promUrl, promExt),
            Grafana: new(
                grafanaEnabled,
                grafanaExt,
                NullIfWhiteSpace(Get("Observability:Grafana:NodeDashboardPath")) ?? "/d/k3s-nodes",
                NullIfWhiteSpace(Get("Observability:Grafana:MicroserviceDashboardPath")) ?? "/d/kun-otel-apm",
                null),
            Elk: new(elkEnabled, esUrl, kibanaUrl, elkIndex, null),
            Tracing: new(traceEnabled, traceProvider, traceQueryUrl, traceUiUrl),
            Aspire: new(aspireMode, aspireUi, aspireOtlp),
            UpdatedAt: null);

        return new EffectiveConfig(
            Doc: doc,
            DetectedEdition: detectedEdition,
            ClusterName: clusterName,
            K3s: doc.K3s,
            Otel: doc.Otel,
            Prometheus: doc.Prometheus,
            Grafana: doc.Grafana,
            Elk: doc.Elk,
            Tracing: doc.Tracing,
            Aspire: doc.Aspire,
            PresetK3sToken: NullIfWhiteSpace(Get("Observability:K3s:BearerToken")),
            PresetGrafanaToken: NullIfWhiteSpace(Get("Observability:Grafana:ApiToken")),
            PresetElkApiKey: NullIfWhiteSpace(Get("Observability:Elk:ApiKey")));
    }

    private async Task<(long Revision, EffectiveConfig Effective, bool HasOverride)> ResolveEffectiveConfigAsync(CancellationToken ct)
    {
        var preset = ReadDeploymentPreset();
        using var platform = context.TenantScope(null);
        await using var session = await context.OpenAsync(ct).ConfigureAwait(false);
        var row = await session.Context.EnterpriseProfileConfig.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == ClusterObservabilityDocument.ConfigRowId, ct)
            .ConfigureAwait(false);

        if (row is null || row.Revision == 0)
        {
            return (0L, preset, false);
        }

        var doc = ClusterObservabilityDocument.Parse(row.Document);
        var envOtlp = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
        var envAspireOtlp = Environment.GetEnvironmentVariable("DOTNET_DASHBOARD_OTLP_ENDPOINT_URL");
        var detected = ResolveDetectedEdition(
            doc.Edition,
            HasInClusterServiceAccount(),
            doc.K3s.ApiServerUrl ?? preset.K3s.ApiServerUrl,
            doc.Otel.OtlpEndpoint ?? envOtlp,
            doc.Aspire.OtlpEndpoint ?? envAspireOtlp,
            doc.Aspire.DashboardUrl ?? preset.Aspire.DashboardUrl);

        var clusterName = string.IsNullOrWhiteSpace(doc.ClusterName) ? preset.ClusterName : doc.ClusterName;
        var effective = new EffectiveConfig(
            Doc: doc,
            DetectedEdition: detected,
            ClusterName: clusterName,
            K3s: doc.K3s with { ApiServerUrl = doc.K3s.ApiServerUrl ?? preset.K3s.ApiServerUrl },
            Otel: doc.Otel with { OtlpEndpoint = doc.Otel.OtlpEndpoint ?? preset.Otel.OtlpEndpoint },
            Prometheus: doc.Prometheus with
            {
                EndpointUrl = doc.Prometheus.EndpointUrl ?? preset.Prometheus.EndpointUrl,
                ExternalUrl = doc.Prometheus.ExternalUrl ?? preset.Prometheus.ExternalUrl
            },
            Grafana: doc.Grafana with { ExternalUrl = doc.Grafana.ExternalUrl ?? preset.Grafana.ExternalUrl },
            Elk: doc.Elk with
            {
                ElasticsearchUrl = doc.Elk.ElasticsearchUrl ?? preset.Elk.ElasticsearchUrl,
                KibanaUrl = doc.Elk.KibanaUrl ?? preset.Elk.KibanaUrl
            },
            Tracing: doc.Tracing with
            {
                QueryUrl = doc.Tracing.QueryUrl ?? preset.Tracing.QueryUrl,
                ExternalUiUrl = doc.Tracing.ExternalUiUrl ?? preset.Tracing.ExternalUiUrl
            },
            Aspire: doc.Aspire with
            {
                DashboardUrl = doc.Aspire.DashboardUrl ?? preset.Aspire.DashboardUrl,
                OtlpEndpoint = doc.Aspire.OtlpEndpoint ?? preset.Aspire.OtlpEndpoint
            },
            PresetK3sToken: preset.PresetK3sToken,
            PresetGrafanaToken: preset.PresetGrafanaToken,
            PresetElkApiKey: preset.PresetElkApiKey);

        return (row.Revision, effective, true);
    }

    private ClusterObservabilityDocument NormalizeConfigInput(
        ClusterObservabilityConfigInput input,
        ClusterObservabilityDocument previous,
        DateTimeOffset now)
    {
        var edition = (input.Edition ?? previous.Edition ?? "auto").Trim().ToLowerInvariant();
        if (edition is not ("auto" or "k3s" or "standalone-aspire" or "standalone"))
        {
            throw Invalid("#/edition", "部署形态仅支持 auto、k3s、standalone-aspire 或 standalone。");
        }

        var clusterName = (input.ClusterName ?? previous.ClusterName ?? "").Trim();
        if (clusterName.Length > 120 || clusterName.Any(char.IsControl))
        {
            throw Invalid("#/clusterName", "集群或节点标识长度不能超过 120 个字符。");
        }

        var protector = Protector();

        var k3sIn = input.K3s;
        var k3sToken = previous.K3s.ProtectedBearerToken;
        if (k3sIn?.ClearBearerToken == true) k3sToken = null;
        else if (!string.IsNullOrWhiteSpace(k3sIn?.BearerToken)) k3sToken = protector.Protect(ValidateSecret(k3sIn.BearerToken, "#/k3s/bearerToken"));
        var k3s = new K3sStoredConfig(
            Enabled: k3sIn?.Enabled ?? previous.K3s.Enabled,
            UseInCluster: k3sIn?.UseInCluster ?? previous.K3s.UseInCluster,
            ApiServerUrl: ValidateOptionalHttpUrl(k3sIn is not null ? k3sIn.ApiServerUrl : previous.K3s.ApiServerUrl, "#/k3s/apiServerUrl"),
            ProtectedBearerToken: k3sToken,
            DefaultNamespace: ValidateSimpleLabel(k3sIn?.DefaultNamespace ?? previous.K3s.DefaultNamespace, "default", 63, "#/k3s/defaultNamespace"));

        var otelIn = input.Otel;
        var protocol = (otelIn?.Protocol ?? previous.Otel.Protocol ?? "grpc").Trim().ToLowerInvariant();
        if (protocol is not ("grpc" or "http/protobuf"))
        {
            throw Invalid("#/otel/protocol", "OTLP 协议仅支持 grpc 或 http/protobuf。");
        }
        var otel = new OtelStoredConfig(
            Enabled: otelIn?.Enabled ?? previous.Otel.Enabled,
            OtlpEndpoint: ValidateOptionalHttpUrl(otelIn is not null ? otelIn.OtlpEndpoint : previous.Otel.OtlpEndpoint, "#/otel/otlpEndpoint"),
            Protocol: protocol,
            ExportTraces: otelIn?.ExportTraces ?? previous.Otel.ExportTraces,
            ExportMetrics: otelIn?.ExportMetrics ?? previous.Otel.ExportMetrics,
            ExportLogs: otelIn?.ExportLogs ?? previous.Otel.ExportLogs,
            EnrichBaggage: otelIn?.EnrichBaggage ?? previous.Otel.EnrichBaggage);

        var promIn = input.Prometheus;
        var prom = new PrometheusStoredConfig(
            Enabled: promIn?.Enabled ?? previous.Prometheus.Enabled,
            EndpointUrl: ValidateOptionalHttpUrl(promIn is not null ? promIn.EndpointUrl : previous.Prometheus.EndpointUrl, "#/prometheus/endpointUrl"),
            ExternalUrl: ValidateOptionalHttpUrl(promIn is not null ? promIn.ExternalUrl : previous.Prometheus.ExternalUrl, "#/prometheus/externalUrl"));

        var grafIn = input.Grafana;
        var grafToken = previous.Grafana.ProtectedApiToken;
        if (grafIn?.ClearApiToken == true) grafToken = null;
        else if (!string.IsNullOrWhiteSpace(grafIn?.ApiToken)) grafToken = protector.Protect(ValidateSecret(grafIn.ApiToken, "#/grafana/apiToken"));
        var grafana = new GrafanaStoredConfig(
            Enabled: grafIn?.Enabled ?? previous.Grafana.Enabled,
            ExternalUrl: ValidateOptionalHttpUrl(grafIn is not null ? grafIn.ExternalUrl : previous.Grafana.ExternalUrl, "#/grafana/externalUrl"),
            NodeDashboardPath: ValidateRelativePath(grafIn?.NodeDashboardPath ?? previous.Grafana.NodeDashboardPath, "/d/k3s-nodes", "#/grafana/nodeDashboardPath"),
            MicroserviceDashboardPath: ValidateRelativePath(grafIn?.MicroserviceDashboardPath ?? previous.Grafana.MicroserviceDashboardPath, "/d/kun-otel-apm", "#/grafana/microserviceDashboardPath"),
            ProtectedApiToken: grafToken);

        var elkIn = input.Elk;
        var elkKey = previous.Elk.ProtectedApiKey;
        if (elkIn?.ClearApiKey == true) elkKey = null;
        else if (!string.IsNullOrWhiteSpace(elkIn?.ApiKey)) elkKey = protector.Protect(ValidateSecret(elkIn.ApiKey, "#/elk/apiKey"));
        var elk = new ElkStoredConfig(
            Enabled: elkIn?.Enabled ?? previous.Elk.Enabled,
            ElasticsearchUrl: ValidateOptionalHttpUrl(elkIn is not null ? elkIn.ElasticsearchUrl : previous.Elk.ElasticsearchUrl, "#/elk/elasticsearchUrl"),
            KibanaUrl: ValidateOptionalHttpUrl(elkIn is not null ? elkIn.KibanaUrl : previous.Elk.KibanaUrl, "#/elk/kibanaUrl"),
            IndexPattern: ValidateIndexPattern(elkIn?.IndexPattern ?? previous.Elk.IndexPattern),
            ProtectedApiKey: elkKey);

        var trIn = input.Tracing;
        var provider = (trIn?.Provider ?? previous.Tracing.Provider ?? "jaeger").Trim().ToLowerInvariant();
        if (provider is not ("jaeger" or "tempo" or "elastic-apm" or "aspire"))
        {
            throw Invalid("#/tracing/provider", "链路追踪后端仅支持 jaeger、tempo、elastic-apm 或 aspire。");
        }
        var tracing = new TracingStoredConfig(
            Enabled: trIn?.Enabled ?? previous.Tracing.Enabled,
            Provider: provider,
            QueryUrl: ValidateOptionalHttpUrl(trIn is not null ? trIn.QueryUrl : previous.Tracing.QueryUrl, "#/tracing/queryUrl"),
            ExternalUiUrl: ValidateOptionalHttpUrl(trIn is not null ? trIn.ExternalUiUrl : previous.Tracing.ExternalUiUrl, "#/tracing/externalUiUrl"));

        var aspIn = input.Aspire;
        var aspMode = (aspIn?.ActivationMode ?? previous.Aspire.ActivationMode ?? "on_demand").Trim().ToLowerInvariant();
        if (aspMode is not ("enabled" or "on_demand" or "disabled"))
        {
            throw Invalid("#/aspire/activationMode", "单机 Aspire 激活策略仅支持 enabled、on_demand 或 disabled。");
        }
        var aspire = new AspireStoredConfig(
            ActivationMode: aspMode,
            DashboardUrl: ValidateOptionalHttpUrl(aspIn is not null ? aspIn.DashboardUrl : previous.Aspire.DashboardUrl, "#/aspire/dashboardUrl"),
            OtlpEndpoint: ValidateOptionalHttpUrl(aspIn is not null ? aspIn.OtlpEndpoint : previous.Aspire.OtlpEndpoint, "#/aspire/otlpEndpoint"));

        return new ClusterObservabilityDocument(
            Edition: edition,
            ClusterName: clusterName,
            K3s: k3s,
            Otel: otel,
            Prometheus: prom,
            Grafana: grafana,
            Elk: elk,
            Tracing: tracing,
            Aspire: aspire,
            UpdatedAt: now);
    }

    private (string BaseUrl, string? Token, string? CaCertPath)? ResolveK3sCredentials(EffectiveConfig effective)
    {
        var token = UnprotectOrNull(effective.K3s.ProtectedBearerToken) ?? effective.PresetK3sToken;
        if (effective.K3s.UseInCluster)
        {
            var inClusterToken = InClusterTokenReaderOverride is not null
                ? InClusterTokenReaderOverride()
                : (File.Exists(InClusterTokenPath) ? File.ReadAllText(InClusterTokenPath).Trim() : null);
            if (!string.IsNullOrWhiteSpace(inClusterToken))
            {
                var api = effective.K3s.ApiServerUrl ?? InClusterDefaultApi;
                var ca = File.Exists(InClusterCaPath) ? InClusterCaPath : null;
                return (api, inClusterToken, ca);
            }
        }

        if (!string.IsNullOrWhiteSpace(effective.K3s.ApiServerUrl))
        {
            return (effective.K3s.ApiServerUrl!, token, null);
        }
        return null;
    }

    private bool HasInClusterServiceAccount()
    {
        if (InClusterTokenReaderOverride is not null)
        {
            return !string.IsNullOrWhiteSpace(InClusterTokenReaderOverride());
        }
        return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST"))
            && File.Exists(InClusterTokenPath);
    }

    private static string ResolveDetectedEdition(
        string configuredEdition,
        bool inCluster,
        string? k3sApiUrl,
        string? otlpEndpoint,
        string? aspireOtlp,
        string? aspireDashboardUrl)
    {
        return configuredEdition switch
        {
            "k3s" => "k3s",
            "standalone-aspire" => "standalone-aspire",
            "standalone" => "standalone",
            _ => (inCluster || !string.IsNullOrWhiteSpace(k3sApiUrl))
                ? "k3s"
                : (!string.IsNullOrWhiteSpace(aspireOtlp) || !string.IsNullOrWhiteSpace(aspireDashboardUrl) || !string.IsNullOrWhiteSpace(otlpEndpoint)
                    ? "standalone-aspire"
                    : "standalone")
        };
    }

    private static string EditionLabel(string edition) => edition switch
    {
        "k3s" => "K3s 集群版",
        "standalone-aspire" => "单机版（Aspire 遥测）",
        _ => "单机版（本机监控）"
    };

    private static object[] BuildComponentTopology(
        EffectiveConfig effective,
        string nodeSourceMode,
        string? k3sWarning,
        KunObservabilityRuntimeStatus otelStatus)
    {
        var isK3s = effective.DetectedEdition == "k3s";
        var isAspire = effective.DetectedEdition == "standalone-aspire";

        return
        [
            new
            {
                id = "k3s",
                name = isK3s ? "K3s 节点控制面" : "单机服务器探针",
                category = "infrastructure",
                role = isK3s ? "节点运行状态、Pod 容量与 Cordon 调度管理" : "本机 CPU、内存、磁盘、网络与进程实时状态",
                enabled = true,
                configured = nodeSourceMode == "k3s_api" || !isK3s,
                status = nodeSourceMode == "k3s_api" ? "connected" : (k3sWarning is not null ? "degraded" : "local_active"),
                endpoint = effective.K3s.ApiServerUrl ?? "host://local-runtime",
                externalUrl = (string?)null,
                summary = nodeSourceMode == "k3s_api" ? "已连接 K3s API Server" : "采集当前宿主服务器指标"
            },
            new
            {
                id = "otel-collector",
                name = "OpenTelemetry 采集管线",
                category = "telemetry",
                role = "统一采集应用 Traces、Metrics、Logs 并注入租户/用户上下文",
                enabled = effective.Otel.Enabled,
                configured = otelStatus.OtlpExportEnabled || otelStatus.CaptureInMemoryBuffer,
                status = otelStatus.OtlpExportEnabled ? "exporting" : (otelStatus.CaptureInMemoryBuffer ? "local_buffer" : "disabled"),
                endpoint = otelStatus.OtlpEndpoint ?? effective.Otel.OtlpEndpoint ?? "in-memory://ring-buffer",
                externalUrl = (string?)null,
                summary = otelStatus.OtlpExportEnabled
                    ? $"OTLP 导出已启用（已缓存 {otelStatus.CapturedSpanCount} Span / {otelStatus.CapturedLogCount} 日志）"
                    : $"进程内环形缓冲运行中（{otelStatus.CapturedSpanCount} Span / {otelStatus.CapturedLogCount} 日志）"
            },
            new
            {
                id = "prometheus",
                name = "Prometheus 指标库",
                category = "metrics",
                role = "拉取 node-exporter、kube-state-metrics 与微服务 OTel 指标",
                enabled = effective.Prometheus.Enabled,
                configured = !string.IsNullOrWhiteSpace(effective.Prometheus.EndpointUrl),
                status = effective.Prometheus.Enabled && !string.IsNullOrWhiteSpace(effective.Prometheus.EndpointUrl) ? "configured" : (isK3s ? "pending" : "optional"),
                endpoint = effective.Prometheus.EndpointUrl,
                externalUrl = effective.Prometheus.ExternalUrl,
                summary = effective.Prometheus.Enabled && !string.IsNullOrWhiteSpace(effective.Prometheus.EndpointUrl)
                    ? "已配置 PromQL 查询与抓取目标监控"
                    : (isK3s ? "待配置集群 Prometheus 地址" : "单机版按需选配，默认使用运行时指标")
            },
            new
            {
                id = "grafana",
                name = "Grafana 可视化大盘",
                category = "visualization",
                role = "K3s 节点硬件监控大盘与微服务黄金指标看板",
                enabled = effective.Grafana.Enabled,
                configured = !string.IsNullOrWhiteSpace(effective.Grafana.ExternalUrl),
                status = effective.Grafana.Enabled && !string.IsNullOrWhiteSpace(effective.Grafana.ExternalUrl) ? "configured" : (isK3s ? "pending" : "optional"),
                endpoint = effective.Grafana.ExternalUrl,
                externalUrl = effective.Grafana.ExternalUrl,
                summary = !string.IsNullOrWhiteSpace(effective.Grafana.ExternalUrl) ? "支持一键跳转节点与微服务监控大盘" : "单机版可由 Aspire 面板替代，集群版建议配置"
            },
            new
            {
                id = "elk",
                name = "ELK 日志中心",
                category = "logging",
                role = "集中存储与检索 K3s 容器日志与微服务结构化 OTel 日志",
                enabled = effective.Elk.Enabled,
                configured = !string.IsNullOrWhiteSpace(effective.Elk.ElasticsearchUrl),
                status = effective.Elk.Enabled && !string.IsNullOrWhiteSpace(effective.Elk.ElasticsearchUrl) ? "configured" : (isK3s ? "pending" : "optional"),
                endpoint = effective.Elk.ElasticsearchUrl,
                externalUrl = effective.Elk.KibanaUrl,
                summary = effective.Elk.Enabled && !string.IsNullOrWhiteSpace(effective.Elk.ElasticsearchUrl)
                    ? $"索引模式 {effective.Elk.IndexPattern}"
                    : "未连接外部 ELK 时自动检索进程内结构化日志"
            },
            new
            {
                id = "tracing",
                name = "OTel 全链路追踪",
                category = "tracing",
                role = "跨网关、平台宿主、数据库与消息总线的分布式调用链追踪",
                enabled = effective.Tracing.Enabled || otelStatus.TracingEnabled,
                configured = !string.IsNullOrWhiteSpace(effective.Tracing.QueryUrl) || otelStatus.CaptureInMemoryBuffer,
                status = !string.IsNullOrWhiteSpace(effective.Tracing.QueryUrl) ? "configured" : "local_buffer",
                endpoint = effective.Tracing.QueryUrl ?? "in-memory://otel-spans",
                externalUrl = effective.Tracing.ExternalUiUrl,
                summary = !string.IsNullOrWhiteSpace(effective.Tracing.QueryUrl)
                    ? $"已对接 {effective.Tracing.Provider} 追踪查询后端"
                    : "实时展示进程内捕获的 W3C Trace 瀑布流"
            },
            new
            {
                id = "aspire",
                name = "Aspire Dashboard（单机按需）",
                category = "standalone",
                role = "单机版与本地联调轻量一体化 OTLP 日志、指标与链路面板",
                enabled = isAspire || effective.Aspire.ActivationMode == "enabled",
                configured = !string.IsNullOrWhiteSpace(effective.Aspire.DashboardUrl) || !string.IsNullOrWhiteSpace(effective.Aspire.OtlpEndpoint),
                status = isAspire ? "active" : (effective.Aspire.ActivationMode == "disabled" ? "disabled" : "on_demand"),
                endpoint = effective.Aspire.OtlpEndpoint,
                externalUrl = effective.Aspire.DashboardUrl,
                summary = isAspire ? "已激活 Aspire OTLP 遥测汇聚" : "单机版视情况按需挂载独立 Aspire 容器或宿主"
            }
        ];
    }

    private static object[] BuildDashboardLinks(EffectiveConfig effective)
    {
        var list = new List<object>();
        if (!string.IsNullOrWhiteSpace(effective.Grafana.ExternalUrl))
        {
            list.Add(new
            {
                id = "grafana-nodes",
                title = "Grafana · K3s 节点与服务器资源大盘",
                category = "Grafana",
                description = "查看集群各节点 CPU、内存、磁盘 I/O、网络带宽与系统负载时序曲线。",
                url = CombineUrl(effective.Grafana.ExternalUrl!, effective.Grafana.NodeDashboardPath)
            });
            list.Add(new
            {
                id = "grafana-apm",
                title = "Grafana · Kun 微服务黄金指标与 OTel APM",
                category = "Grafana",
                description = "查看网关与平台宿主吞吐量、错误率、P95/P99 延迟与数据库连接池状态。",
                url = CombineUrl(effective.Grafana.ExternalUrl!, effective.Grafana.MicroserviceDashboardPath)
            });
        }
        if (!string.IsNullOrWhiteSpace(effective.Prometheus.ExternalUrl))
        {
            list.Add(new
            {
                id = "prometheus-ui",
                title = "Prometheus · PromQL 表达式与抓取目标",
                category = "Prometheus",
                description = "直接执行自定义 PromQL 查询并检查各 Exporter Target 健康状态。",
                url = effective.Prometheus.ExternalUrl!
            });
        }
        if (!string.IsNullOrWhiteSpace(effective.Elk.KibanaUrl))
        {
            list.Add(new
            {
                id = "kibana-logs",
                title = "Kibana · K3s 与微服务集中日志检索",
                category = "ELK",
                description = "按容器、命名空间、租户标识与 TraceId 检索全量结构化日志。",
                url = effective.Elk.KibanaUrl!
            });
        }
        if (!string.IsNullOrWhiteSpace(effective.Tracing.ExternalUiUrl))
        {
            list.Add(new
            {
                id = "tracing-ui",
                title = $"全链路追踪控制台（{effective.Tracing.Provider}）",
                category = "OTel Tracing",
                description = "跨服务依赖拓扑分析与慢调用分布式火焰图。",
                url = effective.Tracing.ExternalUiUrl!
            });
        }
        if (!string.IsNullOrWhiteSpace(effective.Aspire.DashboardUrl))
        {
            list.Add(new
            {
                id = "aspire-dashboard",
                title = "Aspire Dashboard · 单机版一体化遥测工作台",
                category = "Aspire",
                description = "单机与开发环境下查看实时结构化日志、OTel 追踪与 .NET 指标。",
                url = effective.Aspire.DashboardUrl!
            });
        }
        return list.ToArray();
    }

    private HttpClient CreateHttpClient(string? caCertPath = null, int timeoutSeconds = 8)
    {
        if (HttpHandlerOverride is not null)
        {
            return new HttpClient(HttpHandlerOverride, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(timeoutSeconds),
                MaxResponseContentBufferSize = 4 * 1024 * 1024
            };
        }

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(4)
        };

        if (!string.IsNullOrWhiteSpace(caCertPath) && File.Exists(caCertPath))
        {
            var caBundle = new X509Certificate2Collection();
            caBundle.ImportFromPemFile(caCertPath);
            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, chain, errors) =>
            {
                if (errors == System.Net.Security.SslPolicyErrors.None) return true;
                if (cert is null || chain is null) return false;
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.AddRange(caBundle);
                using var cert2 = new X509Certificate2(cert);
                return chain.Build(cert2);
            };
        }

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(timeoutSeconds),
            MaxResponseContentBufferSize = 4 * 1024 * 1024
        };
    }

    private string? UnprotectOrNull(string? protectedValue)
    {
        if (string.IsNullOrWhiteSpace(protectedValue)) return null;
        try
        {
            return Protector().Unprotect(protectedValue);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    private async Task WritePlatformAuditAsync(string actor, string action, string summary, CancellationToken ct)
    {
        using var platform = context.TenantScope(null);
        await using var session = await context.OpenAsync(ct).ConfigureAwait(false);
        var db = session.Context;
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await IdentitySql.LockAsync(db, "org-console:write", ct).ConfigureAwait(false);

        var previous = await db.Set<OperationAuditEntryRow>()
            .OrderByDescending(x => x.Sequence)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var occurredAt = DateTimeOffset.FromUnixTimeMilliseconds(context.Now.ToUnixTimeMilliseconds());
        var payloadJson = JsonSerializer.Serialize(new
        {
            category = "observability",
            resourceId = (Guid?)null,
            status = "succeeded",
            summary,
            tenantId = (string?)null
        }, OrgConsoleService.Json);

        var row = new OperationAuditEntryRow
        {
            Id = Guid.CreateVersion7(),
            TenantId = null,
            Sequence = (previous?.Sequence ?? 0) + 1,
            OccurredAt = occurredAt,
            Actor = string.IsNullOrWhiteSpace(actor) ? "platform-operator" : actor,
            Category = "observability",
            Action = action,
            Summary = summary,
            PreviousHash = previous?.EntryHash ?? "",
            PayloadJson = payloadJson
        };
        row.EntryHash = OrgConsoleService.AuditHash(row);
        db.Add(row);
        await session.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    internal static double ParseCpuCores(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        var s = raw.Trim();
        if (s.EndsWith('n') && double.TryParse(s[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var nano))
            return nano / 1_000_000_000.0;
        if (s.EndsWith('u') && double.TryParse(s[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var micro))
            return micro / 1_000_000.0;
        if (s.EndsWith('m') && double.TryParse(s[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var milli))
            return milli / 1000.0;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var cores) ? cores : 0;
    }

    internal static long ParseByteQuantity(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        var s = raw.Trim();
        (string suffix, double mult)[] units =
        [
            ("Ki", 1024d),
            ("Mi", 1024d * 1024d),
            ("Gi", 1024d * 1024d * 1024d),
            ("Ti", 1024d * 1024d * 1024d * 1024d),
            ("Pi", 1024d * 1024d * 1024d * 1024d * 1024d),
            ("K", 1000d),
            ("k", 1000d),
            ("M", 1_000_000d),
            ("G", 1_000_000_000d),
            ("T", 1_000_000_000_000d)
        ];

        foreach (var (suffix, mult) in units)
        {
            if (s.EndsWith(suffix, StringComparison.Ordinal) &&
                double.TryParse(s[..^suffix.Length], NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
            {
                return (long)Math.Round(val * mult);
            }
        }

        return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes) ? bytes : 0;
    }

    private static string? ValidateOptionalHttpUrl(string? raw, string pointer)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.Length > 512 || trimmed.Any(char.IsControl) ||
            !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            throw Invalid(pointer, "监控组件地址必须是合法的 http:// 或 https:// 地址，且不得内嵌账号凭据。");
        }

        var host = uri.Host.ToLowerInvariant();
        if (host is "metadata.google.internal" or "metadata" or "169.254.169.254")
        {
            throw Invalid(pointer, "禁止将监控组件地址指向云元数据保留地址。");
        }
        if (IPAddress.TryParse(host, out var ip))
        {
            var bytes = ip.GetAddressBytes();
            if (ip.AddressFamily == AddressFamily.InterNetwork && bytes[0] == 169 && bytes[1] == 254)
            {
                throw Invalid(pointer, "禁止访问链路本地元数据网段。");
            }
            if (ip.IsIPv6LinkLocal)
            {
                throw Invalid(pointer, "禁止访问 IPv6 链路本地地址。");
            }
        }

        return trimmed.TrimEnd('/');
    }

    private static string ValidateSecret(string raw, string pointer)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length is 0 or > 4096 || trimmed.Any(char.IsControl))
        {
            throw Invalid(pointer, "凭据格式不合法或超出长度限制。");
        }
        return trimmed;
    }

    private static string ValidateSimpleLabel(string? raw, string fallback, int maxLen, string pointer)
    {
        var val = string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim();
        if (val.Length > maxLen || !val.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
        {
            throw Invalid(pointer, "命名空间或标签仅允许字母、数字、连字符与点号。");
        }
        return val;
    }

    private static string ValidateRelativePath(string? raw, string fallback, string pointer)
    {
        var val = string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim();
        if (!val.StartsWith('/') || val.StartsWith("//", StringComparison.Ordinal) || val.Length > 256 || val.Any(char.IsControl))
        {
            throw Invalid(pointer, "大盘路径必须以单斜杠 / 开头。");
        }
        return val;
    }

    private static string ValidateIndexPattern(string? raw)
    {
        var val = string.IsNullOrWhiteSpace(raw) ? "k3s-logs-*,kun-logs-*" : raw.Trim();
        if (val.Length > 128 || !val.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '*' or ',' or '.'))
        {
            throw Invalid("#/elk/indexPattern", "ELK 索引模式仅允许字母、数字、通配符 *、连字符、点号与逗号。");
        }
        return val;
    }

    private static string CombineUrl(string baseUrl, string path) =>
        baseUrl.TrimEnd('/') + "/" + path.TrimStart('/');

    private static string? BuildAspirePath(string? baseUrl, string path) =>
        string.IsNullOrWhiteSpace(baseUrl) ? null : CombineUrl(baseUrl, path);

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool ParseBool(string? raw, bool fallback) =>
        bool.TryParse(raw, out var b) ? b : fallback;

    private static DateTimeOffset? ParseTime(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
            ? dt.ToUniversalTime()
            : null;

    private static string? JsonString(JsonElement element, params string[] path)
    {
        var cur = element;
        foreach (var segment in path)
        {
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(segment, out cur))
            {
                return null;
            }
        }
        return cur.ValueKind switch
        {
            JsonValueKind.String => cur.GetString(),
            JsonValueKind.Number => cur.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static ErrorException Invalid(string pointer, string _) =>
        new(new Error(PlatformErrors.InputInvalid) { Pointer = pointer });
}

internal sealed record ClusterNodeView(
    string Name,
    string Status,
    bool Schedulable,
    string[] Roles,
    string InternalIp,
    string? ExternalIp,
    string OsImage,
    string Architecture,
    string KernelVersion,
    string KubeletVersion,
    string ContainerRuntime,
    long UptimeSeconds,
    DateTimeOffset? CreatedAt,
    NodeCpuMetrics Cpu,
    NodeByteMetrics Memory,
    NodeByteMetrics Disk,
    NodePodMetrics Pods,
    NodeNetworkMetrics Network,
    NodeConditionView[] Conditions,
    IReadOnlyDictionary<string, string> Labels,
    NodeTaintView[] Taints,
    NodeWorkloadView[] Workloads,
    NodeEventView[] Events);

internal sealed record NodeCpuMetrics(
    double CapacityCores,
    double AllocatableCores,
    double UsedCores,
    double UsagePercent,
    double? Load1);

internal sealed record NodeByteMetrics(
    long CapacityBytes,
    long AllocatableBytes,
    long UsedBytes,
    double UsagePercent);

internal sealed record NodePodMetrics(
    int Capacity,
    int Running,
    int Pending,
    int Failed,
    double UsagePercent);

internal sealed record NodeNetworkMetrics(
    long RxBytes,
    long TxBytes,
    int Interfaces);

internal sealed record NodeConditionView(
    string Type,
    string Status,
    string Reason,
    string Message,
    DateTimeOffset? LastTransitionTime);

internal sealed record NodeTaintView(
    string Key,
    string? Value,
    string Effect);

internal sealed record NodeWorkloadView(
    string Name,
    string Namespace,
    string Status,
    double CpuCores,
    long MemoryBytes,
    int Restarts,
    long AgeSeconds);

internal sealed record NodeEventView(
    string Type,
    string Reason,
    string Message,
    int Count,
    DateTimeOffset? LastTimestamp);

internal sealed record LogEntryView(
    DateTimeOffset Timestamp,
    string Level,
    string Service,
    string Category,
    string Message,
    string? TraceId,
    string? SpanId,
    string? ExceptionType,
    string? ExceptionMessage,
    string? Host,
    string? Pod,
    string Origin,
    IReadOnlyDictionary<string, string> Attributes);
