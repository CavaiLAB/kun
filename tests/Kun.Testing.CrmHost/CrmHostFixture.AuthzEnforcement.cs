using System.Net.Http.Headers;
using System.Text;
using Grpc.Core;
using Kun.Audit;
using Kun.Authorization;
using Kun.Authorization.AspNetCore;
using Kun.Authorization.Rbac.Abstractions;
using Kun.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    private protected const string Reader = "crm-command-reader";
    private protected const string CustomerRead = "qian.sample.crm:customer:read";
    private protected const string CustomerWrite = "qian.sample.crm:customer:write";
}

public abstract partial class CrmHostFixture
{
    private protected static HttpRequestMessage Get(string path, string token)
    {
        var message = new HttpRequestMessage(HttpMethod.Get, path);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return message;
    }
    private protected static CallOptions Call(string token) => new(new Metadata { { "authorization", "Bearer " + token } }, cancellationToken: Ct);
    private protected static void AssertDenied(RpcException error, string code, int status, StatusCode grpc = StatusCode.PermissionDenied)
    {
        Assert.Equal(grpc, error.StatusCode); Assert.Equal(code, error.Status.Detail);
        var trailer = Assert.Single(error.Trailers, entry => entry.Key == AuthzGrpcServerInterceptor.ErrorDetailTrailer);
        var detail = ErrorDetailJson.Deserialize(Encoding.UTF8.GetString(trailer.ValueBytes)); Assert.NotNull(detail);
        Assert.Equal((code, status), (detail.Code, detail.Status));
    }
    private protected static CrmCommandRuntime Runtime(RunningApp host) => host.App.Services.GetRequiredService<CrmCommandRuntime>();
    private protected static Kun.Runtime.IPluginContext Source(RunningApp host) => Runtime(host).Source();
    // 当前租户链里的决策日志（按链序）。
    private protected static async Task<(string Actor, string Result, string EntryPoint, string Target, string Reason)[]> Decisions(RunningApp host, string tenantId)
    {
        var records = await ReadTenantChain(Runtime(host).Loader.GetContext("authz", Kun.Runtime.ScopeKey.Global).Scoped(new Kun.Runtime.ScopeKey("tenant", tenantId)).Audit());
        return [.. records.Select(entry => entry.Record).Where(record => record.CapabilityId == AuthzEnforcement.DecisionCapabilityId)
            .Select(record => (record.ActorId, record.Result, record.Payload.GetProperty("entryPoint").GetString()!, record.Payload.GetProperty("target").GetString()!, record.Payload.GetProperty("reason").GetString()!))];
    }

    // 手工绑定的验收 gRPC 服务：Read / Stream 声明 customer:read，Open 故意不声明。
    [BindServiceMethod(typeof(AcceptanceBindings), nameof(AcceptanceBindings.BindService))]
    public class AcceptanceEcho
    {
        [RequiresPermission(CustomerRead)]
        public virtual Task<string> Read(string request, ServerCallContext context) => Task.FromResult("read:" + request);
        [RequiresPermission(CustomerRead)]
        public virtual async Task Stream(string request, IServerStreamWriter<string> stream, ServerCallContext context) => await stream.WriteAsync("stream:" + request, context.CancellationToken);
        public virtual Task<string> Open(string request, ServerCallContext context) => Task.FromResult("open:" + request);
    }
    public static class AcceptanceBindings
    {
        private static readonly Marshaller<string> Marshaller = Marshallers.Create(Encoding.UTF8.GetBytes, Encoding.UTF8.GetString);
        public static readonly Method<string, string> Read = new(MethodType.Unary, "crm.acceptance.Echo", "Read", Marshaller, Marshaller);
        public static readonly Method<string, string> Stream = new(MethodType.ServerStreaming, "crm.acceptance.Echo", "Stream", Marshaller, Marshaller);
        public static readonly Method<string, string> Open = new(MethodType.Unary, "crm.acceptance.Echo", "Open", Marshaller, Marshaller);
        public static void BindService(ServiceBinderBase binder, AcceptanceEcho? service)
        {
            binder.AddMethod(Read, service is null ? null : service.Read); binder.AddMethod(Stream, service is null ? null : service.Stream);
            binder.AddMethod(Open, service is null ? null : service.Open);
        }
    }
}
