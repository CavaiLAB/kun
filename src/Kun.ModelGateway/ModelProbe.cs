using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Kun.Errors;

namespace Kun.ModelGateway;

internal sealed record ProbeInput(string RemoteName, string Kind, int Revision);
internal sealed record ProbeResult(string RemoteName, string Kind, DateTimeOffset At, long ElapsedMs, string Outcome, string? Answer);

internal sealed partial class ModelCatalog
{
    internal async Task ProbeAsync(ModelCatalogDbContext db, string id, ProbeInput input, CancellationToken ct)
    {
        var row = await db.Upstreams.FindAsync([id], ct).ConfigureAwait(false) ?? throw CatalogRules.Missing();
        CheckRevision(true, row.Revision, input.Revision);
        var binding = CurrentBinding(row);
        var remote = CatalogRules.Remote(input.RemoteName);
        if (input.Kind is not ("chat" or "embedding")) throw CatalogRules.Invalid("kind");
        bool chat = input.Kind == "chat";
        using var request = new HttpRequestMessage(HttpMethod.Post, binding.BaseUrl + (chat ? "/chat/completions" : "/embeddings"));
        if (chat)
        {
            var payload = new Dictionary<string, object>
            {
                ["model"] = remote,
                ["messages"] = new[] { new { role = "user", content = "Reply with only the number: 17 + 26." } },
                ["stream"] = false
            };
            var host = request.RequestUri!.Host;
            payload[host == "api.openai.com" ? "max_completion_tokens" : "max_tokens"] = 128;
            if (host == "api.deepseek.com") payload["thinking"] = new { type = "disabled" };
            request.Content = JsonContent.Create(payload);
        }
        else request.Content = JsonContent.Create(new { model = remote, input = "connection test" });
        var timer = Stopwatch.StartNew();
        string outcome;
        string? answer = null;
        try
        {
            await AuthorizeUpstreamAsync(request, binding, ct).ConfigureAwait(false);
            using var client = clients.CreateClient("kun-model-probe");
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
                var root = json.RootElement;
                if (chat)
                {
                    var content = root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()?.Trim();
                    if (string.IsNullOrWhiteSpace(content)) throw new JsonException();
                    answer = content[..Math.Min(content.Length, 120)];
                }
                else
                {
                    var vector = root.GetProperty("data")[0].GetProperty("embedding");
                    if (vector.ValueKind != JsonValueKind.Array || vector.GetArrayLength() < 1 || vector[0].ValueKind != JsonValueKind.Number) throw new JsonException();
                    answer = vector.GetArrayLength().ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                outcome = "ok";
            }
            else outcome = (int)response.StatusCode switch { 401 or 403 => "credentials", 402 => "balance", 404 => "model", 429 => "rate", _ => "rejected" };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { outcome = "timeout"; }
        catch (Exception e) when (e is HttpRequestException or JsonException or KeyNotFoundException or IndexOutOfRangeException or InvalidOperationException or ErrorException or FormatException)
        { outcome = "unavailable"; }
        var result = new ProbeResult(remote, input.Kind, DateTimeOffset.UtcNow, timer.ElapsedMilliseconds, outcome, answer);
        row.ProbeJson = JsonSerializer.Serialize(result, JsonSerializerOptions.Web);
        row.ProbeBinding = Digest(binding);
        row.Revision++;
    }

    private ModelUpstreamBinding CurrentBinding(Upstream row)
    {
        if (!approved.TryGetValue(row.Id, out var binding) || binding != new ModelUpstreamBinding(row.Provider, row.BaseUrl, row.CredentialRef))
            throw CatalogRules.Conflict("approval");
        return binding;
    }
}
