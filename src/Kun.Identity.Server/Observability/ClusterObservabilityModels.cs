using System.Text.Json;

namespace Kun.Identity.Server;

internal sealed record ClusterObservabilityConfigInput(
    long Revision,
    bool ResetToPreset = false,
    string? Edition = null,
    string? ClusterName = null,
    K3sConnectionInput? K3s = null,
    OtelCollectorInput? Otel = null,
    PrometheusConfigInput? Prometheus = null,
    GrafanaConfigInput? Grafana = null,
    ElkConfigInput? Elk = null,
    TracingConfigInput? Tracing = null,
    AspireConfigInput? Aspire = null);

internal sealed record K3sConnectionInput(
    bool Enabled = true,
    bool UseInCluster = true,
    string? ApiServerUrl = null,
    string? BearerToken = null,
    bool ClearBearerToken = false,
    string? DefaultNamespace = "default");

internal sealed record OtelCollectorInput(
    bool Enabled = true,
    string? OtlpEndpoint = null,
    string? Protocol = "grpc",
    bool ExportTraces = true,
    bool ExportMetrics = true,
    bool ExportLogs = true,
    bool EnrichBaggage = true);

internal sealed record PrometheusConfigInput(
    bool Enabled = false,
    string? EndpointUrl = null,
    string? ExternalUrl = null);

internal sealed record GrafanaConfigInput(
    bool Enabled = false,
    string? ExternalUrl = null,
    string? NodeDashboardPath = "/d/k3s-nodes",
    string? MicroserviceDashboardPath = "/d/kun-otel-apm",
    string? ApiToken = null,
    bool ClearApiToken = false);

internal sealed record ElkConfigInput(
    bool Enabled = false,
    string? ElasticsearchUrl = null,
    string? KibanaUrl = null,
    string? IndexPattern = "k3s-logs-*,kun-logs-*",
    string? ApiKey = null,
    bool ClearApiKey = false);

internal sealed record TracingConfigInput(
    bool Enabled = false,
    string? Provider = "jaeger",
    string? QueryUrl = null,
    string? ExternalUiUrl = null);

internal sealed record AspireConfigInput(
    string? ActivationMode = "on_demand",
    string? DashboardUrl = null,
    string? OtlpEndpoint = null);

internal sealed record ClusterObservabilityProbeInput(
    K3sConnectionInput? K3s = null,
    OtelCollectorInput? Otel = null,
    PrometheusConfigInput? Prometheus = null,
    GrafanaConfigInput? Grafana = null,
    ElkConfigInput? Elk = null,
    TracingConfigInput? Tracing = null,
    AspireConfigInput? Aspire = null);

internal sealed record ClusterObservabilityDocument(
    string Edition,
    string ClusterName,
    K3sStoredConfig K3s,
    OtelStoredConfig Otel,
    PrometheusStoredConfig Prometheus,
    GrafanaStoredConfig Grafana,
    ElkStoredConfig Elk,
    TracingStoredConfig Tracing,
    AspireStoredConfig Aspire,
    DateTimeOffset? UpdatedAt)
{
    internal const int ConfigRowId = 3;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static ClusterObservabilityDocument Empty => new(
        Edition: "auto",
        ClusterName: "",
        K3s: new(true, true, null, null, "default"),
        Otel: new(true, null, "grpc", true, true, true, true),
        Prometheus: new(false, null, null),
        Grafana: new(false, null, "/d/k3s-nodes", "/d/kun-otel-apm", null),
        Elk: new(false, null, null, "k3s-logs-*,kun-logs-*", null),
        Tracing: new(false, "jaeger", null, null),
        Aspire: new("on_demand", null, null),
        UpdatedAt: null);

    internal static ClusterObservabilityDocument Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Empty;
        }
        try
        {
            return JsonSerializer.Deserialize<ClusterObservabilityDocument>(json, Json) ?? Empty;
        }
        catch (JsonException)
        {
            return Empty;
        }
    }

    internal static string Serialize(ClusterObservabilityDocument doc) =>
        JsonSerializer.Serialize(doc, Json);
}

internal sealed record K3sStoredConfig(
    bool Enabled,
    bool UseInCluster,
    string? ApiServerUrl,
    string? ProtectedBearerToken,
    string DefaultNamespace);

internal sealed record OtelStoredConfig(
    bool Enabled,
    string? OtlpEndpoint,
    string Protocol,
    bool ExportTraces,
    bool ExportMetrics,
    bool ExportLogs,
    bool EnrichBaggage);

internal sealed record PrometheusStoredConfig(
    bool Enabled,
    string? EndpointUrl,
    string? ExternalUrl);

internal sealed record GrafanaStoredConfig(
    bool Enabled,
    string? ExternalUrl,
    string NodeDashboardPath,
    string MicroserviceDashboardPath,
    string? ProtectedApiToken);

internal sealed record ElkStoredConfig(
    bool Enabled,
    string? ElasticsearchUrl,
    string? KibanaUrl,
    string IndexPattern,
    string? ProtectedApiKey);

internal sealed record TracingStoredConfig(
    bool Enabled,
    string Provider,
    string? QueryUrl,
    string? ExternalUiUrl);

internal sealed record AspireStoredConfig(
    string ActivationMode,
    string? DashboardUrl,
    string? OtlpEndpoint);
