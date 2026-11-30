using Kun.Errors;

namespace Kun.ModelGateway.Tests;

public sealed class CatalogRulesTests
{
    [Fact]
    public void 候选模型按首次出现去重并保留远端大小写()
    {
        Assert.Equal(["org/Chat", "org/chat"], CatalogRules.Candidates(["org/Chat", "org/chat", "org/Chat"]));
        Assert.Equal("#/candidateModels", Assert.Throws<ErrorException>(() => CatalogRules.Candidates([" "])).Error.Pointer);
        Assert.Equal("#/candidateModels", Assert.Throws<ErrorException>(() => CatalogRules.Candidates(new string[4097])).Error.Pointer);
    }

    [Fact]
    public void 凭据绑定要求平台模型范围和加密传输()
    {
        const string secret = "secretRef://platform/models/key";
        Assert.Equal(new ModelUpstreamBinding("gpustack", "https://models.example/v1", secret), CatalogRules.Binding("gpustack", "https://models.example/v1/", secret));
        Assert.Equal("#/credentialRef", Assert.Throws<ErrorException>(() => CatalogRules.Binding("gpustack", "http://models.example", secret)).Error.Pointer);
    }
}
