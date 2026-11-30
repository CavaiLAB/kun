using System.Text.Json.Nodes;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    private protected static JsonObject Normalize(string json) { var value = JsonNode.Parse(json)!.AsObject(); value.Remove("trace_id"); value.Remove("instance"); return value; }
}
