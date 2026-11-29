namespace Kun.ModelGateway;

// null 表示供应商未声明或管理员尚未设置。能力记录供管理端描述模型，公开目录不会授权路由。
internal sealed record ModelCapabilities(
    string[]? Input = null, string[]? Output = null, int? ContextTokens = null,
    int? MaxInputTokens = null, int? MaxOutputTokens = null, bool? Streaming = null,
    bool? ToolCalling = null, bool? Reasoning = null, bool? StructuredOutput = null,
    bool? Gui = null, string[]? Efforts = null)
{
    private static readonly string[] Modalities = ["text", "image", "audio", "video", "pdf", "embedding"];
    private static readonly string[] ReasoningLevels = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];

    internal void Validate()
    {
        CheckList(Input, Modalities);
        CheckList(Output, Modalities);
        CheckList(Efforts, ReasoningLevels);
        if (ContextTokens is < 1 or > 100_000_000 || MaxInputTokens is < 1 or > 100_000_000 ||
            MaxOutputTokens is < 1 or > 100_000_000 || MaxInputTokens > ContextTokens || MaxOutputTokens > ContextTokens ||
            (Reasoning == false && Efforts is { Length: > 0 }))
            throw CatalogRules.Invalid("capabilities");
    }

    private static void CheckList(string[]? items, string[] allowed)
    {
        if (items is not null && (items.Length > allowed.Length || items.Distinct(StringComparer.Ordinal).Count() != items.Length ||
            items.Any(x => !allowed.Contains(x, StringComparer.Ordinal)))) throw CatalogRules.Invalid("capabilities");
    }
}
