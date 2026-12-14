using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kun.Audit;
using Kun.Authorization.Rbac;
using Kun.Identity.Server;

namespace Kun.Platform.Host;

internal sealed class PlatformFirstRun(IServiceProvider services, PlatformRuntime runtime) : IIdentityFirstRun
{
    internal const string Actor = "platform-bootstrap";
    private volatile bool completed;

    private string? PlatformRole
    {
        get
        {
            var entry = runtime.Profile.Entries.SingleOrDefault(item => item.Id == "authz");
            return entry is not null && entry.Config.TryGetProperty("platformRole", out var role) && role.ValueKind == JsonValueKind.String ? role.GetString() : null;
        }
    }

    public async Task<bool> IsInitializedAsync(CancellationToken cancellationToken)
    {
        if (completed || PlatformRole is not { Length: > 0 } role) return true;
        if (!await PlatformSuperadminBootstrap.ExistsAsync(services, role, cancellationToken).ConfigureAwait(false)) return false;
        await IdentityBootstrapEndpoints.BindEnterpriseAsync(services, null, cancellationToken).ConfigureAwait(false);
        completed = true;
        return true;
    }

    public Task<bool> InitializeAsync(Func<CancellationToken, Task<Guid>> prepareAccount, CancellationToken cancellationToken) =>
        InitializeAsync(prepareAccount, "api", false, cancellationToken);

    internal async Task<bool> InitializeAsync(Func<CancellationToken, Task<Guid>> prepareAccount, string channel, bool mustChange, CancellationToken ct)
    {
        var role = PlatformRole ?? throw new InvalidOperationException("引导首个平台运营账号要求 authz 条目配置 platformRole。");
        var created = await PlatformSuperadminBootstrap.InitializeAsync(services, role, async token =>
        {
            var firstOperator = await prepareAccount(token).ConfigureAwait(false);
            await IdentityBootstrapEndpoints.BindEnterpriseAsync(services, firstOperator, token).ConfigureAwait(false);
            var subject = firstOperator.ToString("D");
            var producer = runtime.Global("authz");
            using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new { subject, role = "platform.superadmin", passwordChangeRequired = mustChange }));
            var trace = Activity.Current?.TraceId.ToHexString() ?? ActivityTraceId.CreateRandom().ToHexString();
            await producer.Audit().AppendPlatformAsync(producer, new AuditRecord(Guid.CreateVersion7(), null, "service", Actor, null, "kun.authz:platform-role:bootstrap", "1.0.0",
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(subject))), channel, "platform:superadmin/" + subject, "allowed", trace, DateTimeOffset.UtcNow,
                payload.RootElement), token).ConfigureAwait(false);
            return subject;
        }, Actor, ct).ConfigureAwait(false);
        if (!created) await IdentityBootstrapEndpoints.BindEnterpriseAsync(services, null, ct).ConfigureAwait(false);
        completed = true;
        return created;
    }
}
