using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Kun.Configuration;
using Kun.Core.MultiTenancy;
using Kun.EntityFrameworkCore;
using Kun.Errors;
using Kun.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Kun.ModelGateway;

internal sealed partial class ModelCatalog(IPluginContext context, IDataService data, IReadOnlyDictionary<string, ModelUpstreamBinding> approved, IHttpClientFactory clients, ProviderDirectory directory) : IModelCatalog, IModelRouter, IModelCredentialBindings
{
    internal ProviderDirectory Directory { get; } = directory;

    private static string Digest<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    internal async Task<object> UpstreamsAsync(CancellationToken ct)
    {
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var rows = await session.Context.Upstreams.AsNoTracking().OrderBy(x => x.Id).ToListAsync(ct).ConfigureAwait(false);
        return rows.Select(row =>
        {
            var active = approved.GetValueOrDefault(row.Id);
            var currentCheck = active != null && Digest(active) == row.CheckedBinding;
            return new
            {
                row.Id,
                row.Label,
                row.Provider,
                row.BaseUrl,
                row.CredentialRef,
                row.CatalogId,
                row.CandidateModels,
                row.Revision,
                Probe = active != null && active == new ModelUpstreamBinding(row.Provider, row.BaseUrl, row.CredentialRef) && Digest(active) == row.ProbeBinding && row.ProbeJson != null
                    ? JsonSerializer.Deserialize<ProbeResult>(row.ProbeJson, JsonSerializerOptions.Web) : null,
                Active = active,
                Reviewed = active == new ModelUpstreamBinding(row.Provider, row.BaseUrl, row.CredentialRef),
                Health = currentCheck ? row.Health : "unknown",
                CheckedAt = currentCheck ? row.CheckedAt : null,
                Discovered = currentCheck ? row.Discovered : []
            };
        }).ToArray();
    }

    internal async Task<object> ModelsAsync(CancellationToken ct)
    {
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        return await session.Context.Models.AsNoTracking().OrderBy(x => x.Name).ToListAsync(ct).ConfigureAwait(false);
    }

    private IQueryable<CatalogModel> Visible(ModelCatalogDbContext db, Guid tenant)
    {
        var ids = approved.Keys.ToArray();
        return db.Models.AsNoTracking().Where(x => x.Enabled && ids.Contains(x.UpstreamId) && (x.AllTenants || x.Tenants.Contains(tenant)));
    }

    public async Task<IReadOnlyList<PublishedModel>> VisibleAsync(Guid tenant, CancellationToken ct)
    {
        RequireTenant(tenant);
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        return await Visible(session.Context, tenant).OrderBy(x => x.Name)
            .Select(x => new PublishedModel(x.Name, x.Label, x.Kind, x.Capacity)).ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<ModelRoute> ChatRouteAsync(Guid tenant, string name, CancellationToken ct)
    {
        RequireTenant(tenant);
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var row = await Visible(session.Context, tenant).Where(x => x.Kind == "chat" && x.Name == name)
            .Select(x => new { x.UpstreamId, x.RemoteName }).SingleOrDefaultAsync(ct).ConfigureAwait(false) ?? throw CatalogRules.Missing();
        return new ModelRoute(row.UpstreamId, row.RemoteName);
    }

    public ModelUpstreamBinding GetApprovedBinding(string upstreamId) =>
        approved.TryGetValue(upstreamId, out var binding) ? binding : throw CatalogRules.Missing();

    private void RequireTenant(Guid tenant)
    {
        if (tenant == Guid.Empty || context.Services.GetRequiredService<ITenantContext>().TenantId != tenant)
            throw new ErrorException(new Error(PlatformErrors.AuthzDenied));
    }

    internal async Task AuthorizeUpstreamAsync(HttpRequestMessage request, ModelUpstreamBinding binding, CancellationToken ct)
    {
        if (binding.CredentialRef is null) return;
        // 按真实租户完成路由查找后，由平台组件解析该评审出口的凭据，秘密访问写入平台审计。
        using var platform = context.Services.GetRequiredService<ITenantContext>().BeginScope(null);
        using var secret = await context.ResolveSecretAsync(binding.CredentialRef, ct).ConfigureAwait(false);
        var token = secret.RevealUtf8().TrimEnd('\r', '\n');
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (request.RequestUri?.Host.Equals("api.anthropic.com", StringComparison.OrdinalIgnoreCase) == true)
        {
            request.Headers.Add("anthropic-version", "2023-06-01");
            request.Headers.Add("x-api-key", token);
        }
    }

    internal static async Task SaveUpstreamAsync(ModelCatalogDbContext db, string? id, UpstreamInput input, CancellationToken ct)
    {
        var key = CatalogRules.Id(input.Id);
        if (id != null && id != key) throw CatalogRules.Invalid("id");
        var row = await db.Upstreams.FindAsync([key], ct).ConfigureAwait(false);
        CheckRevision(id != null, row?.Revision, input.Revision);
        var binding = CatalogRules.Binding(input.Provider, input.BaseUrl, input.CredentialRef);
        if (row == null) { row = new Upstream { Id = key }; db.Upstreams.Add(row); }
        if (input.CatalogId is not null) row.CatalogId = CatalogRules.Id(input.CatalogId);
        if (input.CandidateModels is not null) row.CandidateModels = CatalogRules.Candidates(input.CandidateModels);
        row.Label = CatalogRules.Label(input.Label);
        row.Provider = binding.Provider;
        row.BaseUrl = binding.BaseUrl;
        row.CredentialRef = binding.CredentialRef;
        row.Revision++;
    }

    internal static async Task SaveModelAsync(ModelCatalogDbContext db, string? id, ModelInput input, CancellationToken ct)
    {
        var key = CatalogRules.Id(input.Name);
        if (id != null && id != key) throw CatalogRules.Invalid("name");
        var row = await db.Models.FindAsync([key], ct).ConfigureAwait(false);
        CheckRevision(id != null, row?.Revision, input.Revision);
        var upstream = CatalogRules.Id(input.UpstreamId);
        var remote = CatalogRules.Remote(input.RemoteName);
        if (db.Upstreams.Local.All(x => x.Id != upstream) && !await db.Upstreams.AnyAsync(x => x.Id == upstream, ct).ConfigureAwait(false)) throw CatalogRules.Invalid("upstreamId");
        if (row == null)
        {
            row = new CatalogModel { Name = key, UpstreamId = upstream, RemoteName = remote };
            db.Models.Add(row);
        }
        if (row.UpstreamId != upstream || row.RemoteName != remote) throw CatalogRules.Conflict("routing");
        if (input.Kind is not ("chat" or "embedding") || (row.Enabled && row.Kind != input.Kind)) throw CatalogRules.Invalid("kind");
        if (input.Capacity is < 1 or > 100000000) throw CatalogRules.Invalid("capacity");
        if (input.Tenants is not { Length: <= 256 } || input.Tenants.Contains(Guid.Empty) ||
            (input.AllTenants ? input.Tenants.Length != 0 : input.Tenants.Length == 0)) throw CatalogRules.Invalid("tenants");
        row.Label = CatalogRules.Label(input.Label);
        if (input.Capabilities is { } raw)
        {
            var capabilities = raw.Normalize();
            capabilities.Validate();
            if (capabilities.Fallback == key) throw CatalogRules.Invalid("capabilities");
            if (input.Kind == "chat" && capabilities.ContextTokens.HasValue && input.Capacity != capabilities.ContextTokens) throw CatalogRules.Invalid("capacity");
            row.CapabilityJson = JsonSerializer.Serialize(capabilities, JsonSerializerOptions.Web);
        }
        row.Kind = input.Kind;
        row.Capacity = input.Capacity;
        row.AllTenants = input.AllTenants;
        row.Tenants = input.Tenants.Distinct().Order().ToArray();
        row.Revision++;
    }

    internal static async Task SaveBundleAsync(ModelCatalogDbContext db, string? id, UpstreamBundle input, CancellationToken ct)
    {
        if (input.Models is not { Length: > 0 and <= 64 }) throw CatalogRules.Invalid("models");
        var upstreamId = CatalogRules.Id(input.Upstream.Id);
        if (id != null && id != upstreamId) throw CatalogRules.Invalid("id");
        await SaveUpstreamAsync(db, id, input.Upstream, ct).ConfigureAwait(false);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var remotes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in input.Models)
        {
            var name = CatalogRules.Id(model.Name);
            var remote = CatalogRules.Remote(model.RemoteName);
            if (model.UpstreamId != upstreamId || !names.Add(name) || !remotes.Add(remote)) throw CatalogRules.Invalid("models");
            await SaveModelAsync(db, model.Revision == 0 ? null : name, model, ct).ConfigureAwait(false);
        }
    }

    internal static async Task SaveBatchAsync(ModelCatalogDbContext db, ModelBatchInput input, CancellationToken ct)
    {
        if (input.Models is not { Length: > 0 and <= 256 }) throw CatalogRules.Invalid("models");
        string[] allowed = ["metadata", "credits", "tpm", "access"];
        var modules = input.Modules ?? throw CatalogRules.Invalid("modules");
        if (modules.Length is < 1 or > 4 || modules.Distinct(StringComparer.Ordinal).Count() != modules.Length ||
            modules.Any(x => !allowed.Contains(x, StringComparer.Ordinal))) throw CatalogRules.Invalid("modules");
        var metadata = modules.Contains("metadata", StringComparer.Ordinal);
        var credits = modules.Contains("credits", StringComparer.Ordinal);
        var tpm = modules.Contains("tpm", StringComparer.Ordinal);
        var access = modules.Contains("access", StringComparer.Ordinal);
        if ((metadata || credits || tpm) && input.Capabilities is null) throw CatalogRules.Invalid("capabilities");
        var patch = (input.Capabilities ?? new ModelCapabilities()).Normalize();
        if (metadata) new ModelCapabilities(patch.Input, patch.Output, patch.ContextTokens, patch.MaxInputTokens, patch.MaxOutputTokens, patch.Streaming, patch.ToolCalling, patch.Reasoning, patch.StructuredOutput, patch.Gui, patch.Efforts).Validate();
        if (credits) new ModelCapabilities(Credits: patch.Credits).Validate();
        if (tpm) new ModelCapabilities(Tpm: patch.Tpm).Validate();
        Guid[] tenants = [];
        var allTenants = false;
        if (access)
        {
            if (input.AllTenants is not bool scope || input.Tenants is not { Length: <= 256 } specified || specified.Contains(Guid.Empty) ||
                (scope ? specified.Length != 0 : specified.Length == 0)) throw CatalogRules.Invalid("tenants");
            allTenants = scope;
            tenants = specified.Distinct().Order().ToArray();
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<CatalogModel>(input.Models.Length);
        foreach (var target in input.Models)
        {
            var key = CatalogRules.Id(target.Name);
            if (!seen.Add(key)) throw CatalogRules.Invalid("models");
            var row = await db.Models.FindAsync([key], ct).ConfigureAwait(false) ?? throw CatalogRules.Missing();
            CheckRevision(true, row.Revision, target.Revision);
            rows.Add(row);
        }
        foreach (var row in rows)
        {
            var current = row.Capabilities ?? new ModelCapabilities();
            if (metadata) current = current with
            {
                Input = patch.Input,
                Output = patch.Output,
                ContextTokens = patch.ContextTokens,
                MaxInputTokens = patch.MaxInputTokens,
                MaxOutputTokens = patch.MaxOutputTokens,
                Streaming = patch.Streaming,
                ToolCalling = patch.ToolCalling,
                Reasoning = patch.Reasoning,
                StructuredOutput = patch.StructuredOutput,
                Gui = patch.Gui,
                Efforts = patch.Efforts
            };
            if (credits) current = current with { Credits = patch.Credits };
            if (tpm) current = current with { Tpm = patch.Tpm };
            current = current.Normalize();
            current.Validate();
            if (current.Fallback == row.Name) throw CatalogRules.Invalid("capabilities");
            if (metadata && row.Kind == "chat" && current.ContextTokens is int tokens) row.Capacity = tokens;
            row.CapabilityJson = JsonSerializer.Serialize(current, JsonSerializerOptions.Web);
            if (access)
            {
                row.AllTenants = allTenants;
                row.Tenants = tenants;
            }
            row.Revision++;
        }
    }

    internal async Task PublishAsync(ModelCatalogDbContext db, string name, RevisionInput input, bool enable, CancellationToken ct)
    {
        var row = await db.Models.FindAsync([name], ct).ConfigureAwait(false) ?? throw CatalogRules.Missing();
        CheckRevision(true, row.Revision, input.Revision);
        if (enable && !approved.ContainsKey(row.UpstreamId)) throw CatalogRules.Conflict("approval");
        row.Enabled = enable;
        row.Revision++;
    }

    internal static async Task RemoveAsync(ModelCatalogDbContext db, string id, RevisionInput input, bool model, CancellationToken ct)
    {
        if (model)
        {
            var row = await db.Models.FindAsync([id], ct).ConfigureAwait(false) ?? throw CatalogRules.Missing();
            CheckRevision(true, row.Revision, input.Revision);
            if (row.Enabled) throw CatalogRules.Conflict("enabled");
            db.Models.Remove(row);
        }
        else
        {
            var row = await db.Upstreams.FindAsync([id], ct).ConfigureAwait(false) ?? throw CatalogRules.Missing();
            CheckRevision(true, row.Revision, input.Revision);
            if (await db.Models.AnyAsync(x => x.UpstreamId == id, ct).ConfigureAwait(false)) throw CatalogRules.Conflict("inUse");
            db.Upstreams.Remove(row);
        }
    }

    internal async Task DiscoverAsync(ModelCatalogDbContext db, string id, RevisionInput input, CancellationToken ct)
    {
        var row = await db.Upstreams.FindAsync([id], ct).ConfigureAwait(false) ?? throw CatalogRules.Missing();
        CheckRevision(true, row.Revision, input.Revision);
        var binding = CurrentBinding(row);
        using var request = new HttpRequestMessage(HttpMethod.Get, binding.BaseUrl + "/models");
        try
        {
            await AuthorizeUpstreamAsync(request, binding, ct).ConfigureAwait(false);
            using var client = clients.CreateClient("kun-model-discovery");
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("data", out var models) || models.ValueKind != JsonValueKind.Array || models.GetArrayLength() > CatalogRules.MaxModelIds)
                throw new JsonException();
            var ids = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var model in models.EnumerateArray())
            {
                if (model.ValueKind != JsonValueKind.Object || !model.TryGetProperty("id", out var value) ||
                    value.ValueKind != JsonValueKind.String || !CatalogRules.IsRemote(value.GetString())) throw new JsonException();
                ids.Add(value.GetString()!);
            }
            row.Discovered = [.. ids];
            row.Health = "healthy";
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or JsonException or ErrorException or FormatException)
        {
            row.Discovered = [];
            row.Health = "unavailable";
        }
        row.CheckedBinding = Digest(binding);
        row.CheckedAt = DateTimeOffset.UtcNow;
        row.Revision++;
    }

    // 版本与幂等键是两道独立的保护：重放已成功的请求仍成功，旧表单与复用键的不同请求返回冲突。
    internal async Task WriteAsync<T>(string actor, Guid key, string action, string resource, T input,
        Func<ModelCatalogDbContext, CancellationToken, Task> edit, CancellationToken ct)
    {
        var digest = Digest(new { action, resource, input });
        await using var session = await data.OpenAsync<ModelCatalogDbContext>(ct).ConfigureAwait(false);
        var db = session.Context;
        async Task<bool> ReplayedAsync()
        {
            var saved = await db.Changes.AsNoTracking().SingleOrDefaultAsync(x => x.Actor == actor && x.Key == key, ct).ConfigureAwait(false);
            if (saved != null && saved.Digest != digest) throw CatalogRules.Conflict("idempotencyKey");
            return saved != null;
        }
        if (await ReplayedAsync().ConfigureAwait(false)) return;
        try
        {
            await edit(db, ct).ConfigureAwait(false);
            db.Changes.Add(new CatalogChange { Actor = actor, Key = key, Action = action, Resource = resource, Digest = digest, At = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is DbUpdateConcurrencyException or DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ForeignKeyViolation } }
            || e is ErrorException protocol && (protocol.Error.Code.Equals(PlatformErrors.Conflict) || protocol.Error.Code.Equals(PlatformErrors.NotFound)))
        {
            if (await ReplayedAsync().ConfigureAwait(false)) return;
            if (e is ErrorException) throw;
            throw CatalogRules.Conflict("revision");
        }
    }

    private static void CheckRevision(bool update, int? current, int requested)
    {
        if (update && current == null) throw CatalogRules.Missing();
        if (requested != (current ?? 0) || update != current.HasValue) throw CatalogRules.Conflict("revision");
    }
}
