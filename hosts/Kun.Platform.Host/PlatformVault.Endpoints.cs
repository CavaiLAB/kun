using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kun.Authorization;
using Kun.Authorization.Rbac.Abstractions;
using Kun.Configuration;
using Kun.Configuration.Secrets;
using Kun.Core.MultiTenancy;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Kun.Security;

namespace Kun.Platform.Host;

internal sealed partial class PlatformVault
{
    private sealed record Publish(string Purpose, string DisplayName, string Reason, VaultChange[] Changes);
    private sealed record Remove(string Reason);
    private sealed record Binding(string Reference, string Consumer, string Slot, bool Bound);

    private void Map(IEndpointRouteBuilder endpoints, PlatformRuntime runtime)
    {
        var routes = endpoints.MapGroup("/api/integrations/vault").RequireAuthorization();
        routes.AddEndpointFilter(async (call, next) =>
        {
            var http = call.HttpContext;
            var ct = http.RequestAborted;
            http.Response.Headers.CacheControl = "private, no-store";
            var current = http.RequestServices.GetRequiredService<ICurrentUser>();
            if (http.User.Identity?.IsAuthenticated != true || !current.IsAuthenticated || current.Principal is not { } principal ||
                current.UserId != principal.Subject || http.User.FindFirst("sub")?.Value != principal.Subject)
                throw new ErrorException(new Error(PlatformErrors.Unauthenticated));
            if (principal.Kind != PrincipalKind.User || principal.Actor is not null) throw Denied();
            var source = runtime.Global("identity");
            var scope = http.RequestServices.GetRequiredService<ITenantContext>().TenantId;
            if (principal.TenantId is { } raw)
            {
                if (!Guid.TryParseExact(raw, "D", out var id) || id == Guid.Empty || scope != id ||
                    !Guid.TryParse(principal.Subject, out var person) || !Guid.TryParse(principal.MembershipId, out var membership) ||
                    membership == Guid.Empty || !await source.Identity().IsWorkspaceAdministratorAsync(person, ct).ConfigureAwait(false)) throw Denied();
            }
            else
            {
                if (scope is not null || http.User.FindAll("tenant_id").Any(c => c.Value.Length != 0)) throw Denied();
                var permission = HttpMethods.IsGet(http.Request.Method) ? "read" : "write";
                var decision = await source.Inject<ISuperadminBypass>(AuthzDefinition.SuperadminBypassKey)
                    .AuthorizeAsync(new SuperadminAccess(new AuthorizationSubject(principal.Subject, null, "user"),
                        "kun.identity.server:integration:" + permission, null, http.Request.Path, "api"), ct).ConfigureAwait(false);
                if (!decision.Allow) throw Denied();
            }
            return await next(call).ConfigureAwait(false);
        });

        routes.MapGet("/entries", (CancellationToken ct) => Directory().ListAsync(ct));
        routes.MapPost("/entries/{entryId}", async (HttpContext http, string entryId, CancellationToken ct) =>
        {
            var id = Operation(http);
            if (!http.Request.HasJsonContentType()) throw BadInput();
            // 使用一次性的读取器管理所有输入副本，连反序列化中途失败也清零。
            using var input = new SecretInput();
            Publish? request;
            try { request = await JsonSerializer.DeserializeAsync<Publish>(http.Request.Body, input.Options, ct).ConfigureAwait(false); }
            catch (JsonException) { throw BadInput(); }
            if (request?.Changes is null) throw BadInput();
            var result = await Directory().PublishAsync(request.Purpose, entryId, request.DisplayName, id, request.Changes,
                Subject(http), request.Reason, ct).ConfigureAwait(false);
            return Results.Ok(new { operationId = id, versions = result });
        });
        routes.MapPost("/entries/{entryId}/recover", async (HttpContext http, string entryId, CancellationToken ct) =>
        {
            var id = Operation(http);
            var versions = await Directory().RecoverAsync(entryId, id, ct).ConfigureAwait(false);
            return versions is null ? Results.StatusCode(StatusCodes.Status202Accepted) : Results.Ok(new { operationId = id, versions });
        });
        routes.MapPost("/entries/{entryId}/delete", async (HttpContext http, string entryId, Remove request, CancellationToken ct) =>
        {
            await Directory().DeleteAsync(entryId, Operation(http), Subject(http), request.Reason, ct).ConfigureAwait(false);
            return Results.NoContent();
        });
        routes.MapPut("/bindings", async (Binding request, CancellationToken ct) =>
        {
            if (request.Bound)
            {
                if (string.IsNullOrEmpty(request.Consumer) || !_consumers.TryGetValue(request.Consumer, out var policy)) throw Denied();
                SecretReference reference;
                try { reference = SecretReference.Parse(request.Reference); }
                catch (Exception error) when (error is FormatException or ArgumentException) { throw BadInput(); }
                bool Allows(SecretGrant grant) => grant.Scope == reference.Scope && (grant.Name == reference.Path ||
                    grant.Name.EndsWith("/*", StringComparison.Ordinal) && reference.Path.StartsWith(grant.Name[..^1], StringComparison.Ordinal));
                if (!policy.Declared.Any(Allows) || !policy.Approved.Any(Allows)) throw Denied();
            }
            await Directory().SetReferenceAsync(request.Reference, request.Consumer, request.Slot, request.Bound, ct).ConfigureAwait(false);
            return Results.NoContent();
        });
    }

    private VaultDirectory Directory() => Current ?? throw new ErrorException(new Error(SecretErrors.Unavailable));
    private static string Subject(HttpContext http) => http.User.FindFirst("sub")?.Value ?? throw Denied();
    private static Guid Operation(HttpContext http) =>
        Guid.TryParseExact(http.Request.Headers["Idempotency-Key"], "D", out var id) && id != Guid.Empty ? id : throw BadInput();
    private static ErrorException BadInput() => new(new Error(PlatformErrors.InputInvalid));
    private static ErrorException Denied() => new(new Error(PlatformErrors.AuthzDenied));

    private sealed class SecretInput : JsonConverter<SecretValue>, IDisposable
    {
        private readonly List<SecretValue> _values = [];
        internal JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
        {
            MaxDepth = 6,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false
        };

        internal SecretInput() => Options.Converters.Add(this);
        public override SecretValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String || _values.Count >= 100) throw new JsonException();
            var length = reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length;
            if (length is 0 or > 6 * EncryptedSecretStore.MaximumValueBytes) throw new JsonException();
            var bytes = new byte[length];
            try
            {
                var value = new SecretValue(bytes.AsSpan(0, reader.CopyString(bytes)));
                _values.Add(value);
                return value;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        public override void Write(Utf8JsonWriter writer, SecretValue value, JsonSerializerOptions options) => throw new NotSupportedException();
        public void Dispose() { foreach (var value in _values) value.Dispose(); }
    }
}
