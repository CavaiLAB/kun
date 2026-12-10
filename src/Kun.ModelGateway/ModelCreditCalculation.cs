using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Kun.ModelGateway;

internal static class ModelCreditCalculation
{
    private static readonly TimeSpan BusinessOffset = TimeSpan.FromHours(8);

    internal static (DateTimeOffset Start, DateTimeOffset Reset) Period(string? period, DateTimeOffset now)
    {
        var local = now.ToOffset(BusinessOffset);
        var midnight = new DateTimeOffset(local.Date, BusinessOffset);
        var monday = midnight.AddDays(-((int)local.DayOfWeek + 6) % 7);
        var first = midnight.AddDays(1 - local.Day);
        return period switch
        {
            "day" => (midnight.ToUniversalTime(), midnight.AddDays(1).ToUniversalTime()),
            "month" => (first.ToUniversalTime(), first.AddMonths(1).ToUniversalTime()),
            _ => (monday.ToUniversalTime(), monday.AddDays(7).ToUniversalTime())
        };
    }

    internal static decimal Credits(ModelCapabilities? capabilities, long input, long output, long cached, DateTimeOffset now)
    {
        var policy = capabilities?.Credits;
        if (policy is null) return 0;
        var rates = policy.Unified;
        if (policy.Mode == "peak")
        {
            var local = now.ToOffset(BusinessOffset);
            var day = ((int)local.DayOfWeek + 6) % 7 + 1;
            var clock = local.ToString("HH:mm", CultureInfo.InvariantCulture);
            var peak = policy.Windows?.Any(window => window.Days.Contains(day) &&
                string.CompareOrdinal(clock, window.Start) >= 0 && string.CompareOrdinal(clock, window.End) < 0) == true;
            rates = peak ? policy.Peak : policy.OffPeak;
        }
        if (rates is null) return 0;
        var cachedInput = Math.Clamp(cached, 0, input);
        var inputRate = rates.Input ?? 0;
        return decimal.Round(((input - cachedInput) * inputRate + cachedInput * (rates.Cache ?? inputRate) +
            output * (rates.Output ?? 0)) / 1_000_000m, 12);
    }

    internal static long EstimateTokens(string? text) => text is null ? 0 : (Encoding.UTF8.GetByteCount(text) + 3L) / 4;

    internal static long? TokenValue(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var count) && count is >= 0 and <= 10_000_000_000 ? count : null;
}
