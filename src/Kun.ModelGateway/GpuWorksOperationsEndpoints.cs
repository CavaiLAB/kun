using System.Globalization;
using Kun.Authorization;
using Kun.Authorization.Rbac.Abstractions;
using Kun.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kun.ModelGateway;

public static partial class ModelCatalogEndpoints
{
    private static readonly string[] InferencePermissions =
        ["compute:read", "compute:manage", "usage:read", "deployment:read", "deployment:write", "deployment:retire", "deployment:logs", "model:write", "model-file:read", "model-file:write", "trace:read", "limit:read", "limit:write"];
    private static readonly string[] GrantableModelPermissions = InferencePermissions
        .Concat(["model:read", "model:publish", "upstream:read", "upstream:write", "upstream:test", "vault:read", "vault:write"])
        .Select(PermissionName).ToArray();

    private static void MapInferenceOperations(RouteGroupBuilder group, Func<IPluginContext> context, Func<ModelCatalog> catalog)
    {
        group.MapGet("/inference/access", async (HttpContext http, CancellationToken ct) =>
        {
            var subject = new AuthorizationSubject(User(http).Subject, null, "user");
            var permissions = InferencePermissions.Select(PermissionName).ToArray();
            var roles = context().TryInject<IPlatformRoleAccess>(AuthzDefinition.PlatformRoleAccessKey);
            var check = context().TryInject<ISuperadminCheck>(AuthzDefinition.SuperadminCheckKey);
            IReadOnlyList<string> allowed = roles is not null ? await roles.AllowedAsync(subject, permissions, ct).ConfigureAwait(false)
                : check is null ? [] : await check.AllowedAsync(subject, permissions, ct).ConfigureAwait(false);
            return new { Permissions = allowed, Upstreams = allowed.Count == 0 ? Array.Empty<object>() : await catalog().InferenceConnectionsAsync(ct).ConfigureAwait(false) };
        }).WithMetadata(new Operation(null));

        group.MapGet("/platform-roles", async (HttpContext http, CancellationToken ct) =>
        {
            var roles = context().Inject<IPlatformRoleAccess>(AuthzDefinition.PlatformRoleAccessKey);
            var actor = new AuthorizationSubject(User(http).Subject, null, "user");
            return new { Permissions = GrantableModelPermissions, Roles = await roles.ListAsync(actor, ct).ConfigureAwait(false) };
        }).WithMetadata(new Operation("platform-role:manage", SuperadminOnly: true));
        group.MapPut("/platform-roles/{code}", async (HttpContext http, string code, PlatformRoleGrant input, CancellationToken ct) =>
        {
            if (code != input.Code || input.Permissions is null ||
                input.Permissions.Any(permission => !GrantableModelPermissions.Contains(permission, StringComparer.Ordinal)))
                throw CatalogRules.Invalid("permissions");
            if (!Guid.TryParseExact(http.Request.Headers["Idempotency-Key"], "D", out var key) || key == Guid.Empty)
                throw CatalogRules.Invalid("idempotencyKey");
            var roles = context().Inject<IPlatformRoleAccess>(AuthzDefinition.PlatformRoleAccessKey);
            await roles.SaveAsync(new AuthorizationSubject(User(http).Subject, null, "user"), input, ct).ConfigureAwait(false);
            return Results.NoContent();
        }).WithMetadata(new Operation("platform-role:manage", SuperadminOnly: true));

        group.MapGet("/inference/usage/requests", (DateOnly day, string? upstream, CancellationToken ct) =>
            catalog().InferenceReceiptsAsync(day, upstream, ct)).WithMetadata(new Operation("usage:read"));
        group.MapGet("/inference/usage/requests/{receipt:guid}/trace", (Guid receipt, CancellationToken ct) =>
            catalog().InferenceTraceAsync(receipt, ct)).WithMetadata(new Operation("trace:read"));
        group.MapGet("/upstreams/{id}/model-files/nodes", (string id, CancellationToken ct) =>
            Read(id, (adapter, token) => adapter.NodesAsync(token), ct)).WithMetadata(new Operation("model-file:read"));
        group.MapGet("/upstreams/{id}/model-files", (string id, long? modelId, CancellationToken ct) =>
            Read(id, (adapter, token) => adapter.ModelFilesAsync(modelId, token), ct)).WithMetadata(new Operation("model-file:read"));
        group.MapPost("/upstreams/{id}/model-files:download", async (HttpContext http, string id, DownloadModelInput input) =>
        {
            var model = await Write(http, id, "model-file.download", input, async (adapter, _, token) =>
                Id(await adapter.DownloadModelAsync(input, token).ConfigureAwait(false))).ConfigureAwait(false);
            return Results.Ok(new { ModelId = long.Parse(model, CultureInfo.InvariantCulture) });
        }).WithMetadata(new Operation("model-file:write"));
        group.MapPost("/upstreams/{id}/model-files:register", async (HttpContext http, string id, RegisterModelPathInput input) =>
        {
            var model = await Write(http, id, "model-file.register", input, async (adapter, _, token) =>
                Id(await adapter.RegisterModelPathAsync(input, token).ConfigureAwait(false))).ConfigureAwait(false);
            return Results.Ok(new { ModelId = long.Parse(model, CultureInfo.InvariantCulture) });
        }).WithMetadata(new Operation("model-file:write"));
        group.MapGet("/upstreams/{id}/accelerators/{gpu}/scheduling", (string id, string gpu, CancellationToken ct) =>
            Read(id, (adapter, token) => adapter.CardAllocationAsync(gpu, token), ct)).WithMetadata(new Operation("compute:read"));
        group.MapGet("/upstreams/{id}/deployments/{dep:long}/scheduling", (string id, long dep, CancellationToken ct) =>
            Read(id, (adapter, token) => adapter.DeploymentPlacementAsync(dep, token), ct)).WithMetadata(new Operation("deployment:read"));

        group.MapGet("/inference/usage", (string groupBy, DateOnly day, CancellationToken ct) =>
            catalog().InferenceUsageAsync(groupBy, day, ct)).WithMetadata(new Operation("usage:read"));
        group.MapGet("/upstreams/{id}/nodes", (string id, CancellationToken ct) =>
            Read(id, (adapter, token) => adapter.NodesAsync(token), ct)).WithMetadata(new Operation("compute:read"));
        group.MapGet("/upstreams/{id}/accelerators", (string id, CancellationToken ct) =>
            Read(id, (adapter, token) => adapter.AcceleratorsAsync(token), ct)).WithMetadata(new Operation("compute:read"));
        group.MapGet("/upstreams/{id}/overview", (string id, CancellationToken ct) =>
            Read(id, (adapter, token) => adapter.OverviewAsync(token), ct)).WithMetadata(new Operation("compute:read"));
        group.MapGet("/upstreams/{id}/metrics", (string id, string? range, CancellationToken ct) =>
            Read(id, (adapter, token) => adapter.MetricsAsync(range, token), ct)).WithMetadata(new Operation("compute:read"));
        group.MapGet("/upstreams/{id}/templates", (string id, int? page, string? q, CancellationToken ct) =>
            Read(id, (adapter, token) => adapter.TemplatesAsync(page ?? 1, q, token), ct)).WithMetadata(new Operation("deployment:read"));
        group.MapGet("/upstreams/{id}/deployment-models", (string id, CancellationToken ct) =>
            Read(id, (adapter, token) => adapter.ModelsAsync(token), ct)).WithMetadata(new Operation("deployment:read"));
        group.MapGet("/upstreams/{id}/deployments/{dep:long}/instances", (string id, long dep, CancellationToken ct) =>
            Read(id, (adapter, token) => adapter.InstancesAsync(dep, token), ct)).WithMetadata(new Operation("deployment:read"));
        group.MapGet("/upstreams/{id}/deployments/{dep:long}/logs", (string id, long dep, CancellationToken ct) =>
            Read(id, (adapter, token) => adapter.LogsAsync(dep, token), ct)).WithMetadata(new Operation("deployment:logs"));

        group.MapPost("/upstreams/{id}/deployments:evaluate", (string id, GpuWorksDeployInput input, CancellationToken ct) =>
            Read(id, (adapter, token) => adapter.EvaluateAsync(input, token), ct)).WithMetadata(new Operation("deployment:write"));
        group.MapPost("/upstreams/{id}/deployments", async (HttpContext http, string id, GpuWorksDeployInput input) =>
        {
            var body = GpuWorksAdapter.DeploymentPayload(input);
            var resource = await Write(http, id, "deployment.create", input, async (adapter, _, ct) =>
                Id((await adapter.DeployAsync(body, ct).ConfigureAwait(false)).Id)).ConfigureAwait(false);
            return Results.Ok(new { DeploymentId = long.Parse(resource, CultureInfo.InvariantCulture) });
        }).WithMetadata(new Operation("deployment:write"));
        group.MapPost("/upstreams/{id}/deployments/{dep}:scale", async (HttpContext http, string id, long dep, GpuWorksScaleInput input) =>
        {
            await Write(http, id, "deployment.scale", new { dep, input }, async (adapter, _, ct) =>
            {
                await adapter.ScaleAsync(dep, input.Replicas, ct).ConfigureAwait(false);
                return Id(dep);
            }).ConfigureAwait(false);
            return Results.NoContent();
        }).WithMetadata(new Operation("deployment:write"));
        group.MapPost("/upstreams/{id}/deployments/{dep}:retire", async (HttpContext http, string id, long dep, GpuWorksRetireInput input) =>
        {
            if (input.Operation is not ("stop" or "delete")) throw CatalogRules.Invalid("operation");
            await Write(http, id, "deployment." + input.Operation, new { dep }, async (adapter, _, ct) =>
            {
                await adapter.RetireAsync(dep, input.Operation == "delete", ct).ConfigureAwait(false);
                return Id(dep);
            }).ConfigureAwait(false);
            return Results.NoContent();
        }).WithMetadata(new Operation("deployment:retire"));
        group.MapPost("/upstreams/{id}/deployments/{dep}:publish", async (HttpContext http, string id, long dep) =>
        {
            await Write(http, id, "deployment.publish", new { dep }, async (adapter, row, ct) =>
            {
                ModelCatalog.PublishDeployment(row, await adapter.GetDeploymentAsync(dep, ct).ConfigureAwait(false));
                return Id(dep);
            }).ConfigureAwait(false);
            return Results.NoContent();
        }).WithMetadata(new Operation("model:write"));
        foreach (var cordon in new[] { true, false })
        {
            var operation = cordon ? "cordon" : "uncordon";
            group.MapPost("/upstreams/{id}/nodes/{node}:" + operation, async (HttpContext http, string id, string node) =>
            {
                await Write(http, id, "node." + operation, new { node }, async (adapter, _, ct) =>
                {
                    await adapter.SetNodeSchedulingAsync(node, cordon, ct).ConfigureAwait(false);
                    return node;
                }).ConfigureAwait(false);
                return Results.NoContent();
            }).WithMetadata(new Operation("compute:manage"));
        }

        async Task<T> Read<T>(string id, Func<GpuWorksAdapter, CancellationToken, Task<T>> operation, CancellationToken ct)
        {
            var adapter = await catalog().RequireGpuWorksAsync(id, ct).ConfigureAwait(false);
            await adapter.CheckVersionAsync(ct).ConfigureAwait(false);
            return await operation(adapter, ct).ConfigureAwait(false);
        }

        Task<string> Write<T>(HttpContext http, string id, string action, T input, Func<GpuWorksAdapter, Upstream, CancellationToken, Task<string>> operation)
        {
            if (!Guid.TryParseExact(http.Request.Headers["Idempotency-Key"], "D", out var key) || key == Guid.Empty)
                throw CatalogRules.Invalid("idempotencyKey");
            return catalog().WriteInferenceAsync(User(http).Subject, key, id, action, input, operation, http.RequestAborted);
        }
    }

    private static string Id(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static string PermissionName(string value) => "qian.model-gateway:" + value;
}
