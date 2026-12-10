using System.Text.RegularExpressions;

namespace Kun.ModelGateway;

internal sealed record CreditRates(decimal? Input = null, decimal? Output = null, decimal? Cache = null);

internal sealed record CreditWindow(int[] Days, string Start, string End);

// 积分是用量换算系数，不是供应商货币报价。空白倍率表示该部分不计入；TPM 空白或 0 表示不限制。
internal sealed record CreditPolicy(
    string? Mode = null, CreditRates? Unified = null, CreditRates? Peak = null,
    CreditRates? OffPeak = null, CreditWindow[]? Windows = null);

// null 表示供应商未声明或管理员尚未设置。能力记录供管理端描述模型，公开目录不会授权路由。
internal sealed partial record ModelCapabilities(
    string[]? Input = null, string[]? Output = null, int? ContextTokens = null,
    int? MaxInputTokens = null, int? MaxOutputTokens = null, bool? Streaming = null,
    bool? ToolCalling = null, bool? Reasoning = null, bool? StructuredOutput = null,
    bool? Gui = null, string[]? Efforts = null, CreditPolicy? Credits = null,
    decimal? Tpm = null, string? Fallback = null, string? QuotaGroup = null)
{
    private static readonly string[] Modalities = ["text", "image", "audio", "video", "pdf", "embedding"];
    private static readonly string[] ReasoningLevels = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];

    internal ModelCapabilities Normalize()
    {
        CreditPolicy? credits = Credits;
        if (credits is { } policy)
        {
            var windows = policy.Mode == "peak" ? policy.Windows : null;
            if (windows is { Length: 0 }) windows = null;
            var unset = Unset(policy.Unified) && Unset(policy.Peak) && Unset(policy.OffPeak);
            credits = policy.Mode is null && unset && windows is null ? null : policy with { Windows = windows };
        }
        return this with
        {
            Credits = credits,
            Tpm = Tpm is 0 ? null : Tpm,
            Fallback = string.IsNullOrWhiteSpace(Fallback) ? null : Fallback.Trim()
        };
    }

    internal void Validate()
    {
        CheckList(Input, Modalities);
        CheckList(Output, Modalities);
        CheckList(Efforts, ReasoningLevels);
        if (ContextTokens is < 1 or > 100_000_000 || MaxInputTokens is < 1 or > 100_000_000 ||
            MaxOutputTokens is < 1 or > 100_000_000 || MaxInputTokens > ContextTokens || MaxOutputTokens > ContextTokens ||
            (Reasoning == false && Efforts is { Length: > 0 }) ||
            (Efforts is { Length: 1 } only && only[0] == "none") ||
            (Fallback is not null && !CatalogRules.IsId(Fallback)))
            throw CatalogRules.Invalid("capabilities");
        CheckCredits();
        CheckTpm();
        if (QuotaGroup is not null && !CatalogRules.IsId(QuotaGroup)) throw CatalogRules.Invalid("capabilities");
    }

    private void CheckCredits()
    {
        if (Credits is not { } credits) return;
        if (credits.Mode is not ("unified" or "peak")) throw CatalogRules.Invalid("capabilities");
        CheckRates(credits.Unified);
        CheckRates(credits.Peak);
        CheckRates(credits.OffPeak);
        if (credits.Mode == "unified")
        {
            if (credits.Windows is not null) throw CatalogRules.Invalid("capabilities");
            return;
        }
        if (credits.Windows is not { Length: > 0 and <= 8 }) throw CatalogRules.Invalid("capabilities");
        foreach (var window in credits.Windows)
        {
            if (window.Days is not { Length: > 0 and <= 7 } || window.Days.Distinct().Count() != window.Days.Length ||
                window.Days.Any(day => day is < 1 or > 7) || !Clock().IsMatch(window.Start) || !Clock().IsMatch(window.End) ||
                string.CompareOrdinal(window.Start, window.End) >= 0)
                throw CatalogRules.Invalid("capabilities");
        }
    }

    private void CheckTpm()
    {
        if (Tpm is < 0 or > 1_000_000 || Tpm is { } tpm && tpm != decimal.Round(tpm, 2)) throw CatalogRules.Invalid("capabilities");
    }

    private static bool Unset(CreditRates? rates) => rates is null || rates.Input is null && rates.Output is null && rates.Cache is null;

    private static void CheckRates(CreditRates? rates)
    {
        if (rates is null) return;
        CheckMoney(rates.Input);
        CheckMoney(rates.Output);
        CheckMoney(rates.Cache);
    }

    private static void CheckMoney(decimal? value)
    {
        if (value is < 0 or > 5000 || value is { } money && money != decimal.Round(money, 3)) throw CatalogRules.Invalid("capabilities");
    }

    private static void CheckList(string[]? items, string[] allowed)
    {
        if (items is not null && (items.Length > allowed.Length || items.Distinct(StringComparer.Ordinal).Count() != items.Length ||
            items.Any(x => !allowed.Contains(x, StringComparer.Ordinal)))) throw CatalogRules.Invalid("capabilities");
    }

    [GeneratedRegex(@"\A(?:[01]\d|2[0-3]):[0-5]\d\z", RegexOptions.CultureInvariant)]
    private static partial Regex Clock();
}
