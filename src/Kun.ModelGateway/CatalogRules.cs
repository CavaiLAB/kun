using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Kun.Configuration;
using Kun.Errors;

namespace Kun.ModelGateway;

internal sealed record Binding(string Provider, string BaseUrl, string? CredentialRef);
internal sealed record UpstreamInput(string Id, string Label, string Provider, string BaseUrl, string? CredentialRef, int Revision, string? CatalogId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? CandidateModels = null);
internal sealed record ModelInput(string Name, string Label, string UpstreamId, string RemoteName, string Kind, int Capacity, bool AllTenants, Guid[] Tenants, int Revision, ModelCapabilities? Capabilities = null);
internal sealed record UpstreamBundle(UpstreamInput Upstream, ModelInput[] Models);
internal sealed record ModelBatchTarget(string Name, int Revision);
internal sealed record ModelBatchInput(ModelBatchTarget[] Models, string[] Modules, ModelCapabilities? Capabilities = null, bool? AllTenants = null, Guid[]? Tenants = null);
internal sealed record RevisionInput(int Revision);
internal sealed record PublishedModel(string Name, string Label, string Kind, int Capacity);

internal static partial class CatalogRules
{
    internal const int MaxModelIds = 4096;

    internal static string Id(string? value) => IsId(value) ? value! : throw Invalid("id");
    internal static bool IsId(string? value) => value is not null && Identifier().IsMatch(value);
    internal static string Remote(string? value) => value is not null && RemoteIdentifier().IsMatch(value) ? value : throw Invalid("remoteName");
    internal static string Label(string? value) => value?.Trim() is { Length: > 0 and <= 100 } label && !label.Any(char.IsControl) ? label : throw Invalid("label");
    internal static Binding Binding(string? provider, string? url, string? credential)
    {
        if (provider is not ("openai-compatible" or "gpustack")) throw Invalid("provider");
        if (url is not { Length: > 0 and <= 1024 } || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            url.Contains('\\', StringComparison.Ordinal) || !string.Equals(url.Trim(), url, StringComparison.Ordinal)) throw Invalid("baseUrl");
        if (credential is not null && (!SecretReference.IsValid(credential) || !credential.StartsWith("secretRef://platform/models/", StringComparison.Ordinal) ||
            credential.Length > 200 || uri.Scheme != "https" || SecretReference.Parse(credential).ToString() != credential)) throw Invalid("credentialRef");
        return new Binding(provider, uri.AbsoluteUri.TrimEnd('/'), credential);
    }
    internal static bool IsRemote(string? value) => value is not null && RemoteIdentifier().IsMatch(value);
    internal static string[] Candidates(string[] values)
    {
        if (values.Length > MaxModelIds || values.Any(id => !IsRemote(id))) throw Invalid("candidateModels");
        return values.Distinct(StringComparer.Ordinal).ToArray();
    }
    internal static ErrorException Invalid(string field) => new(new Error(PlatformErrors.InputInvalid) { Pointer = "#/" + field });
    internal static ErrorException Conflict(string field) => new(new Error(PlatformErrors.Conflict) { Pointer = "#/" + field });
    internal static ErrorException Missing() => new(new Error(PlatformErrors.NotFound));
    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._-]{0,95}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();
    [GeneratedRegex(@"\A[A-Za-z0-9~][A-Za-z0-9_./:@~+-]{0,199}\z", RegexOptions.CultureInvariant)]
    private static partial Regex RemoteIdentifier();
}
