using System.Data.Common;
using Kun.Plugin.Sdk;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server;

internal sealed partial class ConnectionService
{
    private const string CreateOperation = "connections.connect";

    // 已核验的账号会话和成员是唯一的作用域来源。回调请求和连接器参数不能选择功能项、身份或产品。
    internal async ValueTask<bool> FeatureAsync(string operation, Guid person, Guid tenant, Guid membership, string? resource,
        CancellationToken ct, DbTransaction? transaction = null)
    {
        var gate = _context.Plugin.Services.GetService<IFeatureGate>();
        if (gate is null) return true;
        using var scope = _context.TenantScope(tenant);
        var request = new FeatureRequest(operation, gate.BindingFor(operation),
            new FeatureSubject(person.ToString("D"), tenant.ToString("D"), "user", membership.ToString("D")), resource);
        try
        {
            var decision = transaction is null ? await gate.CheckAsync(request, ct).ConfigureAwait(false)
                : await gate.CheckForCommitAsync(request, transaction, ct).ConfigureAwait(false);
            return decision.Allowed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return false; }
    }
}
