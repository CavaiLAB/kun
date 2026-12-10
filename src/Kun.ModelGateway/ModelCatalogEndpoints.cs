using Kun.Authorization;
using Kun.Authorization.Rbac.Abstractions;
using Kun.Core.MultiTenancy;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Kun.Runtime;
using Kun.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.ModelGateway;

/// <summary>模型管理面与用户可见的只读投影，均由网关提供已验证的主体。</summary>
public static class ModelCatalogEndpoints
{
    /// <summary>仅在运营受众的路由组内挂载。</summary>
    public static void MapModelOperations(this IEndpointRouteBuilder endpoints, Func<IPluginContext> source)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(source);
        var group = endpoints.MapGroup("/api/model-gateway").RequireAuthorization();
        group.AddEndpointFilter(async (call, next) =>
        {
            var http = call.HttpContext;
            var principal = User(http);
            if (principal.TenantId != null || http.RequestServices.GetRequiredService<ITenantContext>().TenantId != null ||
                http.User.FindAll("tenant_id").Any(x => !string.IsNullOrEmpty(x.Value))) throw Denied();
            var ctx = source();
            var access = http.GetEndpoint()!.Metadata.GetRequiredMetadata<Operation>();
            var subject = new AuthorizationSubject(principal.Subject, null, "user");
            var allowed = await ctx.Inject<ISuperadminBypass>(AuthzDefinition.SuperadminBypassKey)
                .AuthorizeAsync(new SuperadminAccess(subject, "qian.model-gateway:" + access.Permission, null, http.Request.Path, "api"), http.RequestAborted).ConfigureAwait(false);
            if (!allowed.Allow) throw Denied();
            http.Response.Headers.CacheControl = "no-store";
            return await next(call).ConfigureAwait(false);
        });

        group.MapGet("/upstreams", (CancellationToken ct) => Catalog().UpstreamsAsync(ct)).WithMetadata(new Operation("upstream:read"));
        group.MapGet("/provider-catalog/{provider}", (string provider) => Catalog().Directory.Read(provider)).WithMetadata(new Operation("model:read"));
        group.MapPost("/upstreams/{id}:test-model", (HttpContext h, string id, ProbeInput input) =>
            Write(h, "upstream.test-model", id, input, (db, ct) => Catalog().ProbeAsync(db, id, input, ct))).WithMetadata(new Operation("upstream:test"));
        group.MapGet("/models", (CancellationToken ct) => Catalog().ModelsAsync(ct)).WithMetadata(new Operation("model:read"));
        group.MapPost("/upstreams", (HttpContext h, UpstreamInput input) =>
            Write(h, "upstream.create", input.Id, input, (db, ct) =>
            {
                var catalog = Catalog();
                return ModelCatalog.SaveUpstreamAsync(db, null, input, ct, catalog.Protection);
            })).WithMetadata(new Operation("upstream:write"));
        group.MapPost("/upstreams:configure", (HttpContext h, UpstreamBundle input) =>
            Write(h, "upstream.configure", input.Upstream.Id, input, (db, ct) =>
            {
                var catalog = Catalog();
                return ModelCatalog.SaveBundleAsync(db, null, input, ct, catalog.Protection, catalog.IsReviewed);
            })).WithMetadata(new Operation("upstream:write"));
        group.MapPut("/upstreams/{id}", (HttpContext h, string id, UpstreamInput input) =>
            Write(h, "upstream.update", id, input, (db, ct) =>
            {
                var catalog = Catalog();
                return ModelCatalog.SaveUpstreamAsync(db, id, input, ct, catalog.Protection);
            })).WithMetadata(new Operation("upstream:write"));
        group.MapPut("/upstreams/{id}:configure", (HttpContext h, string id, UpstreamBundle input) =>
            Write(h, "upstream.configure", id, input, (db, ct) =>
            {
                var catalog = Catalog();
                return ModelCatalog.SaveBundleAsync(db, id, input, ct, catalog.Protection, catalog.IsReviewed);
            })).WithMetadata(new Operation("upstream:write"));
        group.MapPost("/upstreams/{id}:sync", (HttpContext h, string id, RevisionInput input) =>
            Write(h, "upstream.sync", id, input, (db, ct) => Catalog().DiscoverAsync(db, id, input, ct))).WithMetadata(new Operation("upstream:test"));
        group.MapPost("/models", (HttpContext h, ModelInput input) =>
            Write(h, "model.create", input.Name, input, (db, ct) => ModelCatalog.SaveModelAsync(db, null, input, ct, Catalog().IsReviewed))).WithMetadata(new Operation("model:write"));
        group.MapPost("/models:batch", (HttpContext h, ModelBatchInput input) =>
            Write(h, "model.batch", "batch", input, (db, ct) => ModelCatalog.SaveBatchAsync(db, input, ct))).WithMetadata(new Operation("model:write"));
        group.MapPut("/models/{name}", (HttpContext h, string name, ModelInput input) =>
            Write(h, "model.update", name, input, (db, ct) => ModelCatalog.SaveModelAsync(db, name, input, ct, Catalog().IsReviewed))).WithMetadata(new Operation("model:write"));
        group.MapDelete("/models/{name}", (HttpContext h, string name, [Microsoft.AspNetCore.Mvc.FromBody] RevisionInput input) =>
            Write(h, "model.delete", name, input, (db, ct) => ModelCatalog.RemoveAsync(db, name, input, true, ct))).WithMetadata(new Operation("model:write"));
        group.MapDelete("/upstreams/{id}", (HttpContext h, string id, [Microsoft.AspNetCore.Mvc.FromBody] RevisionInput input) =>
            Write(h, "upstream.delete", id, input, (db, ct) => ModelCatalog.RemoveAsync(db, id, input, false, ct))).WithMetadata(new Operation("upstream:write"));
        foreach (var enable in new[] { true, false })
        {
            var verb = enable ? "enable" : "disable";
            group.MapPost("/models/{name}:" + verb, (HttpContext h, string name, RevisionInput input) =>
                Write(h, "model." + verb, name, input, (db, ct) => Catalog().PublishAsync(db, name, input, enable, ct))).WithMetadata(new Operation("model:publish"));
        }

        group.MapGet("/quotas", (HttpContext h, CancellationToken ct) =>
            ModelUsageAndQuotas.ReadQuotasAsync(Catalog().Data, OptionalTenantQuery(h), ct)).WithMetadata(new Operation("model:read"));
        group.MapPost("/quotas/tiers", (HttpContext h, QuotaTierInput input) =>
            Write(h, "quota.tier.create", input.Id, input, (db, ct) => ModelUsageAndQuotas.SaveTierAsync(db, null, input, ct))).WithMetadata(new Operation("model:write"));
        group.MapPut("/quotas/tiers/{id}", (HttpContext h, string id, QuotaTierInput input) =>
            Write(h, "quota.tier.update", id, input, (db, ct) => ModelUsageAndQuotas.SaveTierAsync(db, id, input, ct))).WithMetadata(new Operation("model:write"));
        group.MapDelete("/quotas/tiers/{id}", (HttpContext h, string id, [Microsoft.AspNetCore.Mvc.FromBody] RevisionInput input) =>
            Write(h, "quota.tier.delete", id, input, (db, ct) => ModelUsageAndQuotas.DeleteTierAsync(db, id, input, ct))).WithMetadata(new Operation("model:write"));
        group.MapPut("/quotas/policy", (HttpContext h, QuotaPolicyInput input) =>
            WriteResource(h, "quota.policy.save", input.TenantId?.ToString("D") ?? "platform", input, (db, ct) => ModelUsageAndQuotas.SaveQuotaPolicyAsync(db, input, ct))).WithMetadata(new Operation("model:write"));
        group.MapPut("/quotas/users/{subject}", (HttpContext h, string subject, UserQuotaInput input) =>
            WriteResource(h, "quota.user.save", subject, input, (db, ct) => ModelUsageAndQuotas.SaveUserQuotaAsync(db, subject, input, ct))).WithMetadata(new Operation("model:write"));

        group.MapGet("/usage/overview", (HttpContext h, CancellationToken ct) =>
            ModelUsageAndQuotas.UsageOverviewAsync(Catalog().Data, OptionalTenantQuery(h), OptionalIntQuery(h, "days", 30), ct)).WithMetadata(new Operation("model:read"));
        group.MapGet("/usage/users/{subject}", (HttpContext h, string subject, CancellationToken ct) =>
            ModelUsageAndQuotas.UserUsageProfileAsync(Catalog().Data, OptionalTenantQuery(h), subject, OptionalNullableIntQuery(h, "year"), ct)).WithMetadata(new Operation("model:read"));

        group.MapGet("/dsh-runtime", (HttpContext h, CancellationToken ct) =>
            DshRuntimeGovernance.ReadPolicyAsync(Catalog().Data, OptionalTenantQuery(h), ct)).WithMetadata(new Operation("model:read"));
        group.MapGet("/dsh-runtime/patch", async (HttpContext h, CancellationToken ct) =>
        {
            var yaml = await DshRuntimeGovernance.ReadPatchYamlAsync(Catalog().Data, OptionalTenantQuery(h), ct).ConfigureAwait(false);
            return Results.Text(yaml, "text/yaml; charset=utf-8");
        }).WithMetadata(new Operation("model:read"));
        group.MapPut("/dsh-runtime", (HttpContext h, DshRuntimePolicyInput input) =>
            WriteResource(h, "dsh-runtime.save", input.TenantId?.ToString("D") ?? "platform", input, (db, ct) => DshRuntimeGovernance.SavePolicyAsync(db, input, ct))).WithMetadata(new Operation("model:write"));

        ModelCatalog Catalog() => source().Inject<ModelCatalog>(ModelGatewayComponent.CatalogKey);
        Task<IResult> Write<T>(HttpContext http, string action, string name, T input, Func<ModelCatalogDbContext, CancellationToken, Task> change) =>
            WriteResource(http, action, CatalogRules.Id(name), input, change);
        async Task<IResult> WriteResource<T>(HttpContext http, string action, string resource, T input, Func<ModelCatalogDbContext, CancellationToken, Task> change)
        {
            if (!Guid.TryParseExact(http.Request.Headers["Idempotency-Key"], "D", out var key) || key == Guid.Empty)
                throw CatalogRules.Invalid("idempotencyKey");
            if (string.IsNullOrWhiteSpace(resource) || resource.Length > 128 || resource.Any(char.IsControl))
                throw CatalogRules.Invalid("resource");
            await Catalog().WriteAsync(User(http).Subject, key, action, resource.Trim(), input, change, http.RequestAborted).ConfigureAwait(false);
            return Results.NoContent();
        }
    }

    /// <summary>工作区可选模型，按已验证的租户投影。</summary>
    public static void MapAvailableModels(this IEndpointRouteBuilder endpoints, Func<IPluginContext> source)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(source);
        ModelCatalog Catalog() => source().Inject<ModelCatalog>(ModelGatewayComponent.CatalogKey);
        var group = endpoints.MapGroup("/api/models").RequireAuthorization();
        group.MapGet("/available", (HttpContext http, CancellationToken ct) => source().ModelCatalog().VisibleAsync(WorkspaceTenant(http), ct));
        group.MapGet("/me/profile", (HttpContext http, CancellationToken ct) =>
            ModelUsageAndQuotas.UserUsageProfileAsync(Catalog().Data, WorkspaceTenant(http), User(http).Subject, OptionalNullableIntQuery(http, "year"), ct));
        group.MapGet("/dsh-runtime/effective", (HttpContext http, CancellationToken ct) =>
            DshRuntimeGovernance.ResolveEffectiveForMemberAsync(Catalog().Data, WorkspaceTenant(http), User(http).Subject, ct));
        group.MapGet("/v1/models", async (HttpContext http, CancellationToken ct) =>
        {
            var models = await source().ModelCatalog().VisibleAsync(WorkspaceTenant(http), ct).ConfigureAwait(false);
            return Results.Ok(new
            {
                @object = "list",
                data = models.Where(x => x.Kind == "chat")
                .Select(x => new { id = x.Name, @object = "model", owned_by = "platform" })
            });
        });
        group.MapPost("/v1/chat/completions", (HttpContext http) =>
            WorkspaceChat.ForwardAsync(http, WorkspaceTenant(http), User(http).Subject, Catalog()));
    }

    private static Guid? OptionalTenantQuery(HttpContext http)
    {
        var raw = (string?)http.Request.Query["tenantId"];
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!Guid.TryParse(raw, out var id) || id == Guid.Empty) throw CatalogRules.Invalid("tenantId");
        return id;
    }

    private static int OptionalIntQuery(HttpContext http, string name, int fallback)
    {
        var raw = (string?)http.Request.Query[name];
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        return int.TryParse(raw, out var v) ? v : throw CatalogRules.Invalid(name);
    }

    private static int? OptionalNullableIntQuery(HttpContext http, string name)
    {
        var raw = (string?)http.Request.Query[name];
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return int.TryParse(raw, out var v) ? v : throw CatalogRules.Invalid(name);
    }

    private static Guid WorkspaceTenant(HttpContext http)
    {
        var principal = User(http);
        if (!Guid.TryParse(principal.TenantId, out var tenant) || tenant == Guid.Empty ||
            http.RequestServices.GetRequiredService<ITenantContext>().TenantId != tenant) throw Denied();
        http.Response.Headers.CacheControl = "no-store";
        return tenant;
    }

    private sealed record Operation(string Permission);
    private static ErrorException Denied() => new(new Error(PlatformErrors.AuthzDenied));
    private static Principal User(HttpContext http)
    {
        var current = http.RequestServices.GetRequiredService<ICurrentUser>();
        if (http.User.Identity?.IsAuthenticated != true || !current.IsAuthenticated || current.Principal is not { } principal ||
            principal.Subject != http.User.FindFirst("sub")?.Value || current.UserId != principal.Subject)
            throw new ErrorException(new Error(PlatformErrors.Unauthenticated));
        if (principal.Kind != PrincipalKind.User || principal.Actor != null) throw Denied();
        return principal;
    }
}
