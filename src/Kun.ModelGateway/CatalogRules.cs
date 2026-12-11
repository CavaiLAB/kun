using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Kun.Configuration;
using Kun.Errors;
using Microsoft.AspNetCore.DataProtection;

namespace Kun.ModelGateway;

internal sealed record UpstreamApiKeyInput(string? Id = null, string? Name = null, string? ApiKey = null);
internal sealed record StoredApiKey(string Id, string Name, string ProtectedKey, string MaskedKey);
internal sealed record UpstreamApiKeyView(string Id, string Name, string MaskedKey);

internal sealed record UpstreamInput(
    string Id,
    string Label,
    string Provider,
    string BaseUrl,
    string? CredentialRef,
    int Revision,
    string? CatalogId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? CandidateModels = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ConnectionMode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UpstreamApiKeyInput[]? ApiKeys = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ManagementBaseUrl = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ManagementToken = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? VaultItemId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SaveToVaultInput? SaveToVault = null);

internal sealed record ModelInput(
    string Name,
    string Label,
    string UpstreamId,
    string RemoteName,
    string Kind,
    int Capacity,
    bool AllTenants,
    Guid[] Tenants,
    int Revision,
    ModelCapabilities? Capabilities = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Enabled = null);

internal sealed record UpstreamBundle(UpstreamInput Upstream, ModelInput[] Models);
internal sealed record ModelBatchTarget(string Name, int Revision);
internal sealed record ModelBatchInput(ModelBatchTarget[] Models, string[] Modules, ModelCapabilities? Capabilities = null, bool? AllTenants = null, Guid[]? Tenants = null);
internal sealed record RevisionInput(int Revision);

internal static partial class CatalogRules
{
    internal const int MaxModelIds = 4096;
    internal const int MaxApiKeys = 16;
    internal const string ApiKeyPurpose = "Kun.ModelGateway.UpstreamApiKeys.v1";

    internal static string Id(string? value) => IsId(value) ? value! : throw Invalid("id");
    internal static bool IsId(string? value) => value is not null && Identifier().IsMatch(value);
    internal static string Remote(string? value) => value is not null && RemoteIdentifier().IsMatch(value) ? value : throw Invalid("remoteName");
    internal static string Label(string? value) => value?.Trim() is { Length: > 0 and <= 100 } label && !label.Any(char.IsControl) ? label : throw Invalid("label");

    internal static string ConnectionMode(string? mode, string provider, string? existing) => mode switch
    {
        null => !string.IsNullOrEmpty(existing) ? existing : (provider is "gpustack" or "gpuworks" ? "internal" : "public"),
        "public" or "internal" => mode,
        _ => throw Invalid("connectionMode")
    };

    internal static StoredApiKey[] ApiKeys(string upstreamId, UpstreamApiKeyInput[] inputs, StoredApiKey[] existing, IDataProtectionProvider protection)
    {
        if (inputs.Length > MaxApiKeys) throw Invalid("apiKeys");
        var protector = protection.CreateProtector(ApiKeyPurpose, upstreamId);
        var existingById = existing.ToDictionary(x => x.Id, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<StoredApiKey>(inputs.Length);
        for (var i = 0; i < inputs.Length; i++)
        {
            var item = inputs[i] ?? throw Invalid("apiKeys");
            var name = string.IsNullOrWhiteSpace(item.Name) ? $"密钥 {i + 1}" : KeyLabel(item.Name);
            var raw = item.ApiKey?.Trim();
            if (!string.IsNullOrEmpty(raw))
            {
                if (raw.Length > 4096 || raw.Any(char.IsControl)) throw Invalid("apiKeys");
                var keyId = !string.IsNullOrWhiteSpace(item.Id) ? KeyId(item.Id) : "key-" + Guid.NewGuid().ToString("N")[..12];
                if (!seen.Add(keyId)) throw Invalid("apiKeys");
                result.Add(new StoredApiKey(keyId, name, protector.Protect(raw), MaskApiKey(raw)));
            }
            else
            {
                if (string.IsNullOrWhiteSpace(item.Id) || !existingById.TryGetValue(item.Id, out var kept) || !seen.Add(kept.Id))
                    throw Invalid("apiKeys");
                result.Add(kept with { Name = name });
            }
        }
        return [.. result];
    }

    internal static string MaskApiKey(string key)
    {
        if (key.Length <= 8) return "••••••••";
        var prefix = key.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) ? 3 : 2;
        return string.Concat(key.AsSpan(0, prefix), "••••", key.AsSpan(key.Length - 4));
    }

    private static string KeyId(string? value) => IsId(value) ? value! : throw Invalid("apiKeys");
    private static string KeyLabel(string? value) => value?.Trim() is { Length: > 0 and <= 64 } label && !label.Any(char.IsControl) ? label : throw Invalid("apiKeys");

    internal static ModelUpstreamBinding Binding(string? provider, string? url, string? credential, string urlField = "baseUrl")
    {
        if (provider is not ("openai-compatible" or "gpustack" or "gpuworks")) throw Invalid("provider");
        if (url is not { Length: > 0 and <= 1024 } || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            url.Contains('\\', StringComparison.Ordinal) || !string.Equals(url.Trim(), url, StringComparison.Ordinal)) throw Invalid(urlField);
        if (credential is not null && (!SecretReference.IsValid(credential) || !credential.StartsWith("secretRef://platform/models/", StringComparison.Ordinal) ||
            credential.Length > 200 || uri.Scheme != "https" || SecretReference.Parse(credential).ToString() != credential)) throw Invalid("credentialRef");
        return new ModelUpstreamBinding(provider, uri.AbsoluteUri.TrimEnd('/'), credential);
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
