using System.Reflection;
using System.Runtime.CompilerServices;
using Kun.Observability.Abstractions;
using Kun.Observability.Buffering;
using Kun.Observability.Enrichment;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Kun.Observability.Extensions;

/// <summary>Service-collection extensions that register unified Kun observability.</summary>
public static class KunObservabilityServiceCollectionExtensions
{
    /// <summary>
    /// Registers traces, metrics, and logs via OpenTelemetry with all
    /// Kun ActivitySources pre-wired and OTLP export enabled. Safe to
    /// call multiple times against the same service collection — the
    /// second invocation is a no-op guarded by an internal marker.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection"/> to configure.</param>
    /// <param name="configure">Optional callback to customize <see cref="KunObservabilityOptions"/>.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddKunObservability(
        this IServiceCollection services,
        Action<KunObservabilityOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Idempotency: subsequent calls only re-apply the options so callers
        // that forward-configure before picking up a prior caller's wiring
        // keep a consistent final state without double-registering exporters.
        if (configure is not null)
        {
            services.Configure(configure);
        }
        else
        {
            services.AddOptions<KunObservabilityOptions>();
        }

        if (services.Any(d => d.ServiceType == typeof(KunObservabilityMarker)))
        {
            return services;
        }
        services.AddSingleton<KunObservabilityMarker>(KunObservabilityMarker.Instance);

        var snapshot = new KunObservabilityOptions();
        configure?.Invoke(snapshot);
        var resolvedServiceName = string.IsNullOrWhiteSpace(snapshot.ServiceName)
            ? Assembly.GetEntryAssembly()?.GetName().Name ?? "kun-service"
            : snapshot.ServiceName;

        var resolvedOtlp = snapshot.OtlpEndpoint?.ToString()
            ?? Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
        var buffer = new KunInMemoryTelemetryBuffer(resolvedServiceName, snapshot, resolvedOtlp);
        services.AddSingleton<IKunTelemetryBuffer>(buffer);

        var otelBuilder = services.AddOpenTelemetry()
            .ConfigureResource(resource =>
            {
                if (snapshot.ServiceVersion is { Length: > 0 })
                {
                    resource.AddService(resolvedServiceName, serviceVersion: snapshot.ServiceVersion);
                }
                else
                {
                    resource.AddService(resolvedServiceName);
                }
            });

        if (snapshot.TracingEnabled)
        {
            otelBuilder.WithTracing(tracing =>
            {
                foreach (var source in KunActivitySources.All)
                {
                    tracing.AddSource(source);
                }

                if (snapshot.IncludeAspNetCore)
                {
                    tracing.AddAspNetCoreInstrumentation();
                }
                if (snapshot.IncludeHttpClient)
                {
                    tracing.AddHttpClientInstrumentation();
                }
                if (snapshot.IncludeEfCore)
                {
                    // 配置开关不是链接期常量。运行时特性守卫使 Native AOT 真正裁掉
                    // EF instrumentation 的反射路径；不能只把 IncludeEfCore 设为 false。
                    if (RuntimeFeature.IsDynamicCodeSupported)
                    {
                        tracing.AddEntityFrameworkCoreInstrumentation();
                    }
                    else
                    {
                        throw new NotSupportedException("EF Core instrumentation is unavailable in Native AOT. Set IncludeEfCore to false.");
                    }
                }

                if (snapshot.EnrichActivitiesFromBaggage)
                {
                    tracing.AddProcessor(new KunBaggageActivityProcessor());
                }
                if (snapshot.CaptureInMemoryBuffer)
                {
                    tracing.AddProcessor(new KunBufferingActivityProcessor(buffer));
                }
                if (snapshot.OtlpExportEnabled)
                {
                    tracing.AddOtlpExporter(ConfigureOtlp(snapshot));
                }
            });
        }

        if (snapshot.MetricsEnabled)
        {
            otelBuilder.WithMetrics(metrics =>
            {
                if (snapshot.IncludeAspNetCore)
                {
                    metrics.AddAspNetCoreInstrumentation();
                }
                if (snapshot.IncludeHttpClient)
                {
                    metrics.AddHttpClientInstrumentation();
                }
                if (snapshot.IncludeRuntime)
                {
                    metrics.AddRuntimeInstrumentation();
                }

                if (snapshot.OtlpExportEnabled)
                {
                    metrics.AddOtlpExporter(ConfigureOtlp(snapshot));
                }
            });
        }

        if (snapshot.LoggingEnabled)
        {
            services.AddLogging(logging =>
            {
                logging.AddOpenTelemetry(options =>
                {
                    options.IncludeFormattedMessage = true;
                    options.IncludeScopes = true;
                    options.ParseStateValues = true;

                    if (snapshot.EnrichLogsFromBaggage)
                    {
                        options.AddProcessor(new KunBaggageLogRecordProcessor());
                    }
                    if (snapshot.CaptureInMemoryBuffer)
                    {
                        options.AddProcessor(new KunBufferingLogRecordProcessor(buffer));
                    }
                    if (snapshot.OtlpExportEnabled)
                    {
                        options.AddOtlpExporter(ConfigureOtlp(snapshot));
                    }
                });
            });
        }

        return services;
    }

    /// <summary>
    /// Registers edition-aware Kun host observability (<c>k3s</c>, <c>standalone-aspire</c>, or <c>standalone</c>)
    /// driven by host configuration keys (<c>Observability:*</c>) and standard OpenTelemetry / Aspire environment variables.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection"/> to configure.</param>
    /// <param name="getSetting">Configuration key lookup delegate (e.g. <c>key =&gt; configuration[key]</c>).</param>
    /// <param name="defaultServiceName">Fallback OpenTelemetry <c>service.name</c> when none is configured.</param>
    /// <param name="isNativeAot">When <see langword="true"/>, forces <see cref="KunObservabilityOptions.IncludeEfCore"/> off for Native AOT hosts.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddKunHostObservability(
        this IServiceCollection services,
        Func<string, string?> getSetting,
        string defaultServiceName,
        bool isNativeAot = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(getSetting);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultServiceName);

        var enabledRaw = getSetting("Observability:Enabled");
        if (bool.TryParse(enabledRaw, out var explicitlyEnabled) && !explicitlyEnabled)
        {
            return services.AddKunObservability(options =>
            {
                options.ServiceName = ResolveServiceName(getSetting, defaultServiceName);
                options.Edition = "disabled";
                options.OtlpExportEnabled = false;
                options.TracingEnabled = false;
                options.MetricsEnabled = false;
                options.LoggingEnabled = false;
                options.IncludeEfCore = false;
                options.CaptureInMemoryBuffer = false;
            });
        }

        var configuredEdition = (getSetting("Observability:Edition") ?? "auto").Trim().ToLowerInvariant();
        var configuredOtlp = getSetting("Observability:OtlpEndpoint");
        var envOtlp = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
        var effectiveOtlp = !string.IsNullOrWhiteSpace(configuredOtlp) ? configuredOtlp.Trim() : envOtlp?.Trim();

        var inK3s = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST"))
            || File.Exists("/var/run/secrets/kubernetes.io/serviceaccount/token");
        var inAspire = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOTNET_DASHBOARD_OTLP_ENDPOINT_URL"))
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL"))
            || (!inK3s && !string.IsNullOrWhiteSpace(effectiveOtlp));

        var resolvedEdition = configuredEdition switch
        {
            "k3s" or "cluster" => "k3s",
            "standalone-aspire" or "aspire" => "standalone-aspire",
            "standalone" or "minimal" => "standalone",
            _ => inK3s ? "k3s" : (inAspire ? "standalone-aspire" : "standalone")
        };

        var defaultOtlpExport = !string.IsNullOrWhiteSpace(effectiveOtlp) || resolvedEdition == "k3s";
        var otlpExportEnabled = ParseBool(getSetting("Observability:OtlpExportEnabled"), defaultOtlpExport);
        var enrichBaggage = ParseBool(getSetting("Observability:EnrichBaggage"), defaultValue: true);
        var captureBuffer = ParseBool(getSetting("Observability:CaptureInMemoryBuffer"), defaultValue: true);
        var bufferCapacity = int.TryParse(getSetting("Observability:InMemoryBufferCapacity"), out var cap) ? cap : 250;

        Uri? explicitEndpoint = null;
        if (!string.IsNullOrWhiteSpace(configuredOtlp) && Uri.TryCreate(configuredOtlp.Trim(), UriKind.Absolute, out var parsedUri))
        {
            explicitEndpoint = parsedUri;
        }
        else if (resolvedEdition == "k3s" && string.IsNullOrWhiteSpace(envOtlp) && otlpExportEnabled)
        {
            explicitEndpoint = new Uri("http://otel-collector.observability.svc.cluster.local:4317");
        }

        return services.AddKunObservability(options =>
        {
            options.ServiceName = ResolveServiceName(getSetting, defaultServiceName);
            options.ServiceVersion = getSetting("Observability:ServiceVersion");
            options.Edition = resolvedEdition;
            options.OtlpEndpoint = explicitEndpoint;
            options.OtlpExportEnabled = otlpExportEnabled;
            options.IncludeEfCore = !isNativeAot && RuntimeFeature.IsDynamicCodeSupported && ParseBool(getSetting("Observability:IncludeEfCore"), defaultValue: true);
            options.IncludeAspNetCore = ParseBool(getSetting("Observability:IncludeAspNetCore"), defaultValue: true);
            options.IncludeHttpClient = ParseBool(getSetting("Observability:IncludeHttpClient"), defaultValue: true);
            options.IncludeRuntime = ParseBool(getSetting("Observability:IncludeRuntime"), defaultValue: true);
            options.TracingEnabled = ParseBool(getSetting("Observability:TracingEnabled"), defaultValue: true);
            options.MetricsEnabled = ParseBool(getSetting("Observability:MetricsEnabled"), defaultValue: true);
            options.LoggingEnabled = ParseBool(getSetting("Observability:LoggingEnabled"), defaultValue: true);
            options.EnrichActivitiesFromBaggage = enrichBaggage;
            options.EnrichLogsFromBaggage = enrichBaggage;
            options.CaptureInMemoryBuffer = captureBuffer;
            options.InMemoryBufferCapacity = bufferCapacity;
        });
    }

    private static string ResolveServiceName(Func<string, string?> getSetting, string defaultServiceName)
    {
        var configured = getSetting("Observability:ServiceName");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }

        var envName = Environment.GetEnvironmentVariable("OTEL_SERVICE_NAME");
        return !string.IsNullOrWhiteSpace(envName) ? envName.Trim() : defaultServiceName;
    }

    private static bool ParseBool(string? raw, bool defaultValue)
        => bool.TryParse(raw, out var parsed) ? parsed : defaultValue;

    private static Action<OpenTelemetry.Exporter.OtlpExporterOptions> ConfigureOtlp(KunObservabilityOptions options)
        => otlp =>
        {
            if (options.OtlpEndpoint is not null)
            {
                otlp.Endpoint = options.OtlpEndpoint;
            }
        };

    private sealed class KunObservabilityMarker
    {
        public static readonly KunObservabilityMarker Instance = new();
        private KunObservabilityMarker() { }
    }
}
