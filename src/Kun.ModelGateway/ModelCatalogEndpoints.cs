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
public static partial class ModelCatalogEndpoints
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
            http.Response.Headers.CacheControl = "no-store";
            if (access.Permission is null) return await next(call).ConfigureAwait(false);
            var subject = new AuthorizationSubject(principal.Subject, null, "user");
            var authorization = new SuperadminAccess(subject, PermissionName(access.Permission), null, http.Request.Path, "api");
            var roles = ctx.TryInject<IPlatformRoleAccess>(AuthzDefinition.PlatformRoleAccessKey);
            var allowed = !access.SuperadminOnly && roles is not null
                ? await roles.AuthorizeAsync(authorization, http.RequestAborted).ConfigureAwait(false)
                : await ctx.Inject<ISuperadminBypass>(AuthzDefinition.SuperadminBypassKey)
                    .AuthorizeAsync(authorization, http.RequestAborted).ConfigureAwait(false);
            if (!allowed.Allow) throw new ErrorException(new Error(PlatformErrors.AuthzDenied) { Pointer = "#/permissions/" + PermissionName(access.Permission) });
            return await next(call).ConfigureAwait(false);
        });

        MapInferenceOperations(group, source, Catalog);
        group.MapGet("/limits", (CancellationToken ct) => Catalog().ReadLimitsAsync(ct)).WithMetadata(new Operation("limit:read"));
        group.MapPut("/limits/{scope}", (HttpContext h, string scope, ModelLimitInput input) =>
        {
            var tenant = ModelCatalog.LimitScope(scope);
            var resource = tenant == Guid.Empty ? "platform" : tenant.ToString("D");
            return Write(h, "limit.update", resource, input, (db, ct) => ModelCatalog.SaveLimitAsync(db, tenant, input, ct), tenant);
        }).WithMetadata(new Operation("limit:write"));
        group.MapGet("/upstreams", (CancellationToken ct) => Catalog().UpstreamsAsync(ct)).WithMetadata(new Operation("upstream:read"));
        group.MapGet("/provider-catalog", (HttpContext h, CancellationToken ct) =>
            Catalog().Directory.ListProvidersAsync(string.Equals(h.Request.Query["refresh"], "true", StringComparison.OrdinalIgnoreCase), ct))
            .WithMetadata(new Operation("model:read"));
        group.MapPost("/provider-catalog:refresh", (HttpContext h, CancellationToken ct) =>
        {
            _ = WriteKey(h);
            return Catalog().Directory.RefreshCatalogAsync(User(h).Subject, ct);
        }).WithMetadata(new Operation("model:write"));
        group.MapGet("/provider-catalog/{provider}", (HttpContext h, string provider, CancellationToken ct) =>
            Catalog().Directory.ReadAsync(provider, string.Equals(h.Request.Query["refresh"], "true", StringComparison.OrdinalIgnoreCase), ct))
            .WithMetadata(new Operation("model:read"));
        group.MapPost("/upstreams:discover-preview", (HttpContext h, UpstreamPreviewInput input, CancellationToken ct) =>
        {
            _ = WriteKey(h);
            return Catalog().DiscoverPreviewAsync(input, ct);
        }).WithMetadata(new Operation("upstream:write"));
        group.MapPost("/upstreams/{id}:test-model", (HttpContext h, string id, ProbeInput input) =>
            Write(h, "upstream.test-model", id, input, (db, ct) => Catalog().ProbeAsync(db, id, input, ct))).WithMetadata(new Operation("upstream:test"));
        group.MapGet("/upstreams/{id}/deployments", async (string id, CancellationToken ct) =>
            await (await Catalog().RequireGpuWorksAsync(id, ct).ConfigureAwait(false)).ListDeploymentsAsync(ct).ConfigureAwait(false))
            .WithMetadata(new Operation("deployment:read"));
        group.MapGet("/upstreams/{id}/usage", (string id, DateOnly day, CancellationToken ct) =>
            Catalog().ReconcileGpuWorksUsageAsync(id, day, ct)).WithMetadata(new Operation("usage:read"));
        group.MapGet("/models", (CancellationToken ct) => Catalog().ModelsAsync(ct)).WithMetadata(new Operation("model:read"));
        group.MapPost("/upstreams", (HttpContext h, UpstreamInput input) =>
            Write(h, "upstream.create", input.Id, input, (db, ct) =>
            {
                var catalog = Catalog();
                return ModelCatalog.SaveUpstreamAsync(db, null, input, ct, catalog.Protection, User(h).Subject);
            })).WithMetadata(new Operation("upstream:write"));
        group.MapPost("/upstreams:configure", (HttpContext h, UpstreamBundle input) =>
            Write(h, "upstream.configure", input.Upstream.Id, input, (db, ct) =>
            {
                var catalog = Catalog();
                return ModelCatalog.SaveBundleAsync(db, null, input, ct, catalog.Protection, catalog.IsReviewed, User(h).Subject);
            })).WithMetadata(new Operation("upstream:write"));
        group.MapPut("/upstreams/{id}", (HttpContext h, string id, UpstreamInput input) =>
            Write(h, "upstream.update", id, input, (db, ct) =>
            {
                var catalog = Catalog();
                return ModelCatalog.SaveUpstreamAsync(db, id, input, ct, catalog.Protection, User(h).Subject);
            })).WithMetadata(new Operation("upstream:write"));
        group.MapPut("/upstreams/{id}:configure", (HttpContext h, string id, UpstreamBundle input) =>
            Write(h, "upstream.configure", id, input, (db, ct) =>
            {
                var catalog = Catalog();
                return ModelCatalog.SaveBundleAsync(db, id, input, ct, catalog.Protection, catalog.IsReviewed, User(h).Subject);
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

        group.MapGet("/reports/overview", (HttpContext h, CancellationToken ct) =>
            DataReportsAndAnalytics.ReadDataReportsOverviewAsync(
                Catalog().Data,
                new DataReportQuery(
                    TenantId: OptionalTenantQuery(h),
                    Days: OptionalIntQuery(h, "days", 30),
                    FromDay: OptionalStringQuery(h, "from"),
                    ToDay: OptionalStringQuery(h, "to"),
                    DshVersion: OptionalStringQuery(h, "dshVersion"),
                    RuntimeHost: OptionalStringQuery(h, "runtimeHost"),
                    TierId: OptionalStringQuery(h, "tierId"),
                    Subjects: OptionalCsvQuery(h, "subjects")),
                ct)).WithMetadata(new Operation("model:read"));

        group.MapGet("/analytics/ai-usage", (HttpContext h, CancellationToken ct) =>
            DataReportsAndAnalytics.ReadAiUsageAnalyticsAsync(
                Catalog().Data,
                new AiUsageQuery(
                    TenantId: OptionalTenantQuery(h),
                    Subject: OptionalStringQuery(h, "subject"),
                    Days: OptionalIntQuery(h, "days", 30),
                    FromDay: OptionalStringQuery(h, "from"),
                    ToDay: OptionalStringQuery(h, "to"),
                    LogicalModel: OptionalStringQuery(h, "model"),
                    DshVersion: OptionalStringQuery(h, "dshVersion"),
                    RuntimeHost: OptionalStringQuery(h, "runtimeHost"),
                    Granularity: OptionalStringQuery(h, "granularity"),
                    UpstreamId: OptionalStringQuery(h, "upstreamId"),
                    HttpStatus: OptionalNullableIntQuery(h, "httpStatus")),
                ct)).WithMetadata(new Operation("model:read"));

        group.MapGet("/analytics/users/{subject}/credits-ledger", (HttpContext h, string subject, CancellationToken ct) =>
            DataReportsAndAnalytics.ReadCreditsLedgerAsync(
                Catalog().Data,
                OptionalTenantQuery(h),
                subject,
                OptionalIntQuery(h, "days", 90),
                OptionalStringQuery(h, "kind"),
                OptionalStringQuery(h, "q"),
                ct)).WithMetadata(new Operation("model:read"));

        group.MapGet("/analytics/calls", (HttpContext h, CancellationToken ct) =>
            DataReportsAndAnalytics.ReadCallLogsAsync(
                Catalog().Data,
                new CallLogQuery(
                    TenantId: OptionalTenantQuery(h),
                    Subject: OptionalStringQuery(h, "subject"),
                    SessionId: OptionalStringQuery(h, "sessionId"),
                    LogicalModel: OptionalStringQuery(h, "model"),
                    UpstreamId: OptionalStringQuery(h, "upstreamId"),
                    ReasoningEffort: OptionalStringQuery(h, "effort"),
                    AgentRole: OptionalStringQuery(h, "agentRole"),
                    RuntimeHost: OptionalStringQuery(h, "runtimeHost"),
                    Status: OptionalStringQuery(h, "status"),
                    MinTtftMs: OptionalNullableIntQuery(h, "minTtftMs"),
                    Days: OptionalIntQuery(h, "days", 30),
                    Search: OptionalStringQuery(h, "q"),
                    Offset: OptionalIntQuery(h, "offset", 0),
                    Limit: OptionalIntQuery(h, "limit", 50),
                    FromDay: OptionalStringQuery(h, "from"),
                    ToDay: OptionalStringQuery(h, "to"),
                    HttpStatus: OptionalNullableIntQuery(h, "httpStatus")),
                ct)).WithMetadata(new Operation("model:read"));

        group.MapGet("/analytics/sessions/{sessionId}/trajectory", (HttpContext h, string sessionId, CancellationToken ct) =>
            DataReportsAndAnalytics.ReadSessionTrajectoryAsync(
                Catalog().Data,
                OptionalTenantQuery(h),
                callerSubject: null,
                sessionId,
                ct)).WithMetadata(new Operation("model:read"));

        group.MapGet("/dsh-runtime", (HttpContext h, CancellationToken ct) =>
            DshRuntimeGovernance.ReadPolicyAsync(Catalog().Data, OptionalTenantQuery(h), ct)).WithMetadata(new Operation("model:read"));
        group.MapGet("/dsh-runtime/patch", async (HttpContext h, CancellationToken ct) =>
        {
            var yaml = await DshRuntimeGovernance.ReadPatchYamlAsync(Catalog().Data, OptionalTenantQuery(h), ct).ConfigureAwait(false);
            return Results.Text(yaml, "text/yaml; charset=utf-8");
        }).WithMetadata(new Operation("model:read"));
        group.MapPut("/dsh-runtime", (HttpContext h, DshRuntimePolicyInput input) =>
            WriteResource(h, "dsh-runtime.save", input.TenantId?.ToString("D") ?? "platform", input, (db, ct) => DshRuntimeGovernance.SavePolicyAsync(db, input, ct))).WithMetadata(new Operation("model:write"));

        group.MapGet("/vault/items", (CancellationToken ct) =>
            ConfigVault.ListAsync(Catalog().Data, ct)).WithMetadata(new Operation("vault:read"));
        group.MapGet("/vault/upstream-options", (CancellationToken ct) =>
            ConfigVault.ListUpstreamOptionsAsync(Catalog().Data, Catalog().Protection, ct)).WithMetadata(new Operation("upstream:read"));
        group.MapGet("/vault/items/{id}/versions", (string id, CancellationToken ct) =>
            ConfigVault.ListVersionsAsync(Catalog().Data, id, ct)).WithMetadata(new Operation("vault:read"));
        group.MapPost("/vault/items", (HttpContext h, VaultItemInput input) =>
            Write(h, "vault.create", input.Id, input,
                (db, ct) => ConfigVault.SaveItemAsync(db, null, input, User(h).Subject, Catalog().Protection, ct)))
            .WithMetadata(new Operation("vault:write"));
        group.MapPut("/vault/items/{id}", (HttpContext h, string id, VaultItemInput input) =>
            Write(h, "vault.update", id, input,
                (db, ct) => ConfigVault.SaveItemAsync(db, id, input, User(h).Subject, Catalog().Protection, ct)))
            .WithMetadata(new Operation("vault:write"));
        group.MapPost("/vault/items/{id}:rollback", (HttpContext h, string id, VaultRollbackInput input) =>
            Write(h, "vault.rollback", id, input,
                (db, ct) => ConfigVault.RollbackAsync(db, id, input, User(h).Subject, Catalog().Protection, ct)))
            .WithMetadata(new Operation("vault:write"));
        group.MapPost("/vault/items/{id}:reveal", async (HttpContext h, string id, VaultRevealInput? input) =>
        {
            object? revealed = null;
            var requestedKey = input?.Key;
            await Catalog().WriteAsync(
                User(h).Subject,
                WriteKey(h),
                "vault.reveal",
                CatalogRules.Id(id),
                new { key = requestedKey },
                async (db, ct) =>
                {
                    revealed = await ConfigVault.RevealAsync(db, id, requestedKey, Catalog().Protection, ct).ConfigureAwait(false);
                },
                h.RequestAborted).ConfigureAwait(false);
            return Results.Ok(revealed);
        }).WithMetadata(new Operation("vault:reveal", SuperadminOnly: true));
        group.MapDelete("/vault/items/{id}", (HttpContext h, string id, [Microsoft.AspNetCore.Mvc.FromBody] RevisionInput input) =>
            Write(h, "vault.delete", id, input, (db, ct) => ConfigVault.DeleteItemAsync(db, id, input, ct)))
            .WithMetadata(new Operation("vault:write"));

        ModelCatalog Catalog() => source().Inject<ModelCatalog>(ModelGatewayComponent.CatalogKey);
        Task<IResult> Write<T>(HttpContext http, string action, string name, T input, Func<ModelCatalogDbContext, CancellationToken, Task> change,
            Guid? creditScope = null) =>
            WriteResource(http, action, CatalogRules.Id(name), input, change, creditScope);
        async Task<IResult> WriteResource<T>(HttpContext http, string action, string resource, T input, Func<ModelCatalogDbContext, CancellationToken, Task> change,
            Guid? creditScope = null)
        {
            if (string.IsNullOrWhiteSpace(resource) || resource.Length > 128 || resource.Any(char.IsControl))
                throw CatalogRules.Invalid("resource");
            await Catalog().WriteAsync(User(http).Subject, WriteKey(http), action, resource.Trim(), input, change, http.RequestAborted, creditScope).ConfigureAwait(false);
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
        group.MapGet("/me/credits-ledger", (HttpContext http, CancellationToken ct) =>
            DataReportsAndAnalytics.ReadCreditsLedgerAsync(
                Catalog().Data,
                WorkspaceTenant(http),
                User(http).Subject,
                OptionalIntQuery(http, "days", 90),
                OptionalStringQuery(http, "kind"),
                OptionalStringQuery(http, "q"),
                ct));
        group.MapGet("/me/sessions/{sessionId}/trajectory", (HttpContext http, string sessionId, CancellationToken ct) =>
            DataReportsAndAnalytics.ReadSessionTrajectoryAsync(
                Catalog().Data,
                WorkspaceTenant(http),
                User(http).Subject,
                sessionId,
                ct));
        group.MapPost("/telemetry/batches", (HttpContext http, TelemetryBatchInput input, CancellationToken ct) =>
            DataReportsAndAnalytics.IngestTelemetryBatchAsync(Catalog().Data, WorkspaceTenant(http), User(http).Subject, input, ct));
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
            WorkspaceChat.ForwardAsync(http, WorkspaceTenant(http), MeterSubject(http), Catalog()));
        group.MapPost("/v1/embeddings", (HttpContext http) =>
            WorkspaceChat.ForwardAsync(http, WorkspaceTenant(http), MeterSubject(http), Catalog(), embedding: true));
        group.MapGet("/me/quota", Quota);
        endpoints.MapGet("/me/quota", Quota).RequireAuthorization();
        group.MapGet("/limits", async (HttpContext http, CancellationToken ct) =>
            await Catalog().ReadLimitsAsync(ct, await QuotaAllocator(http, ct).ConfigureAwait(false)).ConfigureAwait(false));
        group.MapPut("/limits", async (HttpContext http, ModelLimitInput input, CancellationToken ct) =>
        {
            var tenant = await QuotaAllocator(http, ct).ConfigureAwait(false);
            var scope = tenant.ToString("D");
            await Catalog().WriteAsync(scope + "/" + User(http).Subject, WriteKey(http), "limit.allocate", scope, input,
                (db, token) => ModelCatalog.SaveLimitAsync(db, tenant, input, token, allocationOnly: true), ct, tenant).ConfigureAwait(false);
            return Results.NoContent();
        });

        Task<object> Quota(HttpContext http, CancellationToken ct) =>
            Catalog().ReadMyQuotaAsync(WorkspaceTenant(http), MeterSubject(http), ct);

        async Task<Guid> QuotaAllocator(HttpContext http, CancellationToken ct)
        {
            var principal = User(http);
            var tenant = WorkspaceTenant(http);
            var checker = http.RequestServices.GetService<IPermissionChecker>();
            var permission = PermissionName("limit:assign");
            var subject = new AuthorizationSubject(principal.Subject, tenant.ToString("D"), "user");
            if (checker is not null && (await checker.CheckAsync(new PermissionRequest(subject, permission), ct).ConfigureAwait(false)).Allow)
                return tenant;
            if (Guid.TryParse(principal.Subject, out var personId) &&
                source().TryInject<IIdentityService>(IdentityDefinition.Key) is { } identity &&
                await identity.IsWorkspaceAdministratorAsync(personId, ct).ConfigureAwait(false))
                return tenant;
            throw new ErrorException(new Error(PlatformErrors.AuthzDenied) { Pointer = "#/permissions/" + permission });
        }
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

    private static string? OptionalStringQuery(HttpContext http, string name)
    {
        var raw = (string?)http.Request.Query[name];
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.Length > 200 || s.Any(char.IsControl)) throw CatalogRules.Invalid(name);
        return s;
    }

    private static string[]? OptionalCsvQuery(HttpContext http, string name)
    {
        var raw = (string?)http.Request.Query[name];
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var items = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s.Length is > 0 and <= 128 && s.All(c => !char.IsControl(c)))
            .Take(2000)
            .ToArray();
        return items.Length == 0 ? null : items;
    }

    private static Guid WorkspaceTenant(HttpContext http)
    {
        var principal = Caller(http);
        if (!Guid.TryParse(principal.TenantId, out var tenant) || tenant == Guid.Empty ||
            http.RequestServices.GetRequiredService<ITenantContext>().TenantId != tenant) throw Denied();
        http.Response.Headers.CacheControl = "no-store";
        return tenant;
    }

    private sealed record Operation(string? Permission, bool SuperadminOnly = false);
    private static Guid WriteKey(HttpContext http) =>
        Guid.TryParseExact(http.Request.Headers["Idempotency-Key"], "D", out var key) && key != Guid.Empty
            ? key : throw CatalogRules.Invalid("idempotencyKey");

    private static string MeterSubject(HttpContext http)
    {
        var principal = Caller(http);
        return principal.Kind == PrincipalKind.Service ? "service/" + principal.Subject : principal.Subject;
    }
    private static ErrorException Denied() => new(new Error(PlatformErrors.AuthzDenied));
    private static Principal User(HttpContext http)
    {
        var principal = Caller(http);
        return principal.Kind == PrincipalKind.User ? principal : throw Denied();
    }

    private static Principal Caller(HttpContext http)
    {
        var current = http.RequestServices.GetRequiredService<ICurrentUser>();
        if (http.User.Identity?.IsAuthenticated != true || !current.IsAuthenticated || current.Principal is not { } principal ||
            principal.Subject != http.User.FindFirst("sub")?.Value || current.UserId != principal.Subject)
            throw new ErrorException(new Error(PlatformErrors.Unauthenticated));
        if (principal.Kind is not (PrincipalKind.User or PrincipalKind.Service) || principal.Actor != null) throw Denied();
        return principal;
    }
}
