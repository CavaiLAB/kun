using Kun.Errors;

namespace Kun.ModelGateway.Tests;

public sealed class ModelCapabilitiesTests
{
    [Fact]
    public void 规范化空积分和无限TPM并保留有值的备用模型()
    {
        var value = new ModelCapabilities(Credits: new CreditPolicy(), Tpm: 0, Fallback: "  spare  ").Normalize();
        Assert.Null(value.Credits);
        Assert.Null(value.Tpm);
        Assert.Equal("spare", value.Fallback);
        value.Validate();
    }

    [Fact]
    public void 能力校验拒绝矛盾的Token上限和思考档位()
    {
        foreach (var value in new[] { new ModelCapabilities(ContextTokens: 32, MaxOutputTokens: 33), new ModelCapabilities(Reasoning: false, Efforts: ["high"]) })
            Assert.Equal("#/capabilities", Assert.Throws<ErrorException>(value.Validate).Error.Pointer);
        new ModelCapabilities(ContextTokens: 32, MaxOutputTokens: 32, Reasoning: true, Efforts: ["high"]).Validate();
    }
}
