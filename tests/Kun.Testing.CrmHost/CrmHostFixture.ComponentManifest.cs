using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kun.Plugin.Sdk;
using Kun.Runtime;
using Kun.Surfaces;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    private protected static ComponentCodeMetadata Metadata(Type component, string id) => component.Assembly.GetCustomAttributes<KunCodeMetadataAttribute>()
        .Select(attribute => ((IComponentCodeMetadataFactory)Activator.CreateInstance(attribute.FactoryType)!).Create()).Single(code => code.ComponentId == id);

    private protected static void AssertTools(ComponentCodeMetadata code, IPluginContext context, string componentDirectory)
    {
        Assert.NotEmpty(code.Capabilities);
        foreach (var contract in code.Capabilities)
        {
            var bound = context.Inject<IExecutableCapability>(CapabilityBindingRegistration.Key, contract.Id);
            Assert.Same(contract, bound.Contract);
            using var tool = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), componentDirectory, "tools", contract.Name + ".json")));
            var expected = JsonNode.Parse(bound.Contract.Metadata.GetRawText())!.AsObject();
            expected["inputSchema"] = bound.Contract.InputSchema;
            expected["outputSchema"] = bound.Contract.OutputSchema;
            using var actualContract = JsonDocument.Parse(expected.ToJsonString());
            Assert.Equal(ToolContractHash.Compute(actualContract.RootElement), tool.RootElement.GetProperty("schemaSha256").GetString());
            Assert.Equal(contract.Id, tool.RootElement.GetProperty("binding").GetProperty("id").GetString());
        }
    }
}
