using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server;

internal sealed partial class ConnectionService
{
    internal ConnectionSecretVault Vault => _vault;

    internal async Task<string?> ResolveStaticCredentialPlaintextAsync(ConnectorRegistration connector, CancellationToken ct)
    {
        if (connector.AuthMode != "static_credential") return null;
        if (!string.IsNullOrEmpty(connector.StaticSecretRef) && _vault.HasPlatformVault)
        {
            using var secret = await _vault.ResolvePlatformSecretAsync(connector.StaticSecretRef, ct).ConfigureAwait(false);
            if (secret is null) throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
            return Encoding.UTF8.GetString(secret.Bytes.Span);
        }
        if (!string.IsNullOrEmpty(connector.ProtectedSecret) &&
            _context.Plugin.Services.GetService<IDataProtectionProvider>() is { } protection)
        {
            try
            {
                return protection.CreateProtector("Kun.Identity.McpConnector." + connector.Id).Unprotect(connector.ProtectedSecret);
            }
            catch (Exception)
            {
                throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
            }
        }
        throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
    }

    internal async Task<Dictionary<string, string>> ResolveSecretBundleAsync(ConnectorRegistration connector, CancellationToken ct)
    {
        string? rawJson = null;
        if (!string.IsNullOrEmpty(connector.SecretBundleRef) && _vault.HasPlatformVault)
        {
            using var secret = await _vault.ResolvePlatformSecretAsync(connector.SecretBundleRef, ct).ConfigureAwait(false);
            if (secret is null) throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
            rawJson = Encoding.UTF8.GetString(secret.Bytes.Span);
        }
        else if (!string.IsNullOrEmpty(connector.ProtectedSecretBundle) &&
                 _context.Plugin.Services.GetService<IDataProtectionProvider>() is { } protection)
        {
            try
            {
                rawJson = protection.CreateProtector("Kun.Identity.McpConnectorBundle." + connector.Id).Unprotect(connector.ProtectedSecretBundle);
            }
            catch (Exception)
            {
                throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
            }
        }

        if (string.IsNullOrWhiteSpace(rawJson))
            return new Dictionary<string, string>(StringComparer.Ordinal);

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(rawJson, OrgConsoleService.Json)
                   ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private async Task<IReadOnlyList<McpToolPolicyView>?> LoadApprovedToolsAsync(string connectorId, CancellationToken ct)
    {
        using var neutral = _context.TenantScope(null);
        await using var session = await _context.OpenAsync(ct).ConfigureAwait(false);
        var row = await session.Context.Set<McpManagedConnectorRow>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == connectorId, ct).ConfigureAwait(false);
        if (row?.ApprovedSnapshotId is not { } snapId)
            return null;
        var snap = await session.Context.Set<McpToolSnapshotRow>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == snapId, ct).ConfigureAwait(false);
        return snap is null ? null : OrgConsoleMcpServices.ParseTools(snap.ToolsJson);
    }

    private static HttpResponseMessage BuildJsonRpcHttpResponse(HttpStatusCode status, byte[] jsonBytes)
    {
        var msg = new HttpResponseMessage(status);
        if (jsonBytes.Length > 0)
        {
            msg.Content = new ByteArrayContent(jsonBytes);
            msg.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        }
        return msg;
    }

    internal async Task BrokerAsync(GatewayMember member, string connectorId, HttpContext http)
    {
        var connector = _registry.Find(connectorId) ?? throw IdentityAccountContext.Error(PlatformErrors.NotFound);
        var day = Today;
        ConnectionStreamLease? slot = null;
        HttpResponseMessage? reply = null;
        byte[] body = [];
        try
        {
            try
            {
                if (http.Request.QueryString.HasValue) throw IdentityAccountContext.Error(PlatformErrors.InputInvalid);
                if (http.Request.Method is not ("POST" or "GET" or "DELETE")) throw IdentityAccountContext.Error(PlatformErrors.MethodNotAllowed);
                slot = await ConnectionStreamLease.OpenAsync(_context, member, http.RequestAborted).ConfigureAwait(false);
                body = await ConnectionBrokerTransport.ReadBodyAsync(http.Request, slot.Token).ConfigureAwait(false);

                if (connector.InstallKind is "npx" or "uvx")
                {
                    if (!HttpMethods.IsPost(http.Request.Method))
                        throw IdentityAccountContext.Error(PlatformErrors.MethodNotAllowed);
                    if (await EnabledRevisionAsync(member.TenantId, connector.Id, slot.Token).ConfigureAwait(false) is null)
                        throw IdentityAccountContext.Error(IdentityErrors.ConnectionNotEnabled);

                    var storedCfg = McpConfigParser.ParseStoredConfig(connector.ConfigJson);
                    var secretBundle = await ResolveSecretBundleAsync(connector, slot.Token).ConfigureAwait(false);
                    var stdioEnv = McpConfigParser.ResolveStdioEnv(storedCfg, secretBundle);
                    var runner = _context.Plugin.Services.GetRequiredService<McpStdioRunnerClient>();
                    var (runnerStatus, runnerBody) = await runner.ForwardRpcAsync(
                        connector.Id, connector.InstallKind, connector.DeploymentMode, storedCfg, stdioEnv, body, slot.Token).ConfigureAwait(false);
                    reply = BuildJsonRpcHttpResponse(runnerStatus, runnerBody);
                }
                else if (connector.InstallKind == "api_to_mcp")
                {
                    if (!HttpMethods.IsPost(http.Request.Method))
                        throw IdentityAccountContext.Error(PlatformErrors.MethodNotAllowed);
                    if (await EnabledRevisionAsync(member.TenantId, connector.Id, slot.Token).ConfigureAwait(false) is null)
                        throw IdentityAccountContext.Error(IdentityErrors.ConnectionNotEnabled);

                    var apiSpec = HttpApiToMcpEngine.ParseStoredSpec(connector.ApiSpecJson);
                    var secretBundle = await ResolveSecretBundleAsync(connector, slot.Token).ConfigureAwait(false);
                    secretBundle.TryGetValue("API_AUTH", out var downstreamSecret);
                    if (string.IsNullOrEmpty(downstreamSecret) && connector.AuthMode == "static_credential")
                        downstreamSecret = await ResolveStaticCredentialPlaintextAsync(connector, slot.Token).ConfigureAwait(false);

                    var approvedTools = await LoadApprovedToolsAsync(connector.Id, slot.Token).ConfigureAwait(false);
                    var egress = _context.Plugin.Services.GetRequiredService<ConnectorEgress>();
                    var (rpcStatus, rpcBody) = await HttpApiToMcpEngine.ExecuteRpcAsync(
                        connector, egress, apiSpec, downstreamSecret, approvedTools, body, slot.Token).ConfigureAwait(false);
                    reply = BuildJsonRpcHttpResponse(rpcStatus, rpcBody);
                }
                else if (connector.AuthMode is "none" or "static_credential")
                {
                    if (await EnabledRevisionAsync(member.TenantId, connector.Id, slot.Token).ConfigureAwait(false) is null)
                        throw IdentityAccountContext.Error(IdentityErrors.ConnectionNotEnabled);
                    string? headerName = null, headerValue = null;
                    if (connector.AuthMode == "static_credential")
                    {
                        var secret = await ResolveStaticCredentialPlaintextAsync(connector, slot.Token).ConfigureAwait(false)
                            ?? throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
                        headerName = string.IsNullOrWhiteSpace(connector.CredentialHeader) ? "Authorization" : connector.CredentialHeader;
                        headerValue = (connector.CredentialPrefix ?? "Bearer ") + secret;
                    }

                    var storedCfg = McpConfigParser.ParseStoredConfig(connector.ConfigJson);
                    Uri? overrideUri = null;
                    Dictionary<string, string>? extraHeaders = null;
                    if (storedCfg.QueryParams is { Count: > 0 } || storedCfg.Headers is { Count: > 0 })
                    {
                        var secretBundle = await ResolveSecretBundleAsync(connector, slot.Token).ConfigureAwait(false);
                        overrideUri = McpConfigParser.BuildOutboundHttpUri(connector.ResourceUri, storedCfg, secretBundle);
                        extraHeaders = McpConfigParser.ResolveOutboundHeaders(storedCfg, secretBundle);
                    }

                    reply = await ConnectionBrokerTransport.SendWithOptionsAsync(
                        _context.Plugin.Services.GetRequiredService<ConnectorEgress>(), connector, http.Request, body,
                        headerName, headerValue, overrideUri, extraHeaders, slot.Token).ConfigureAwait(false);
                    if (reply.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        throw IdentityAccountContext.Error(PlatformErrors.BadGateway);
                    }
                }
                else
                {
                    var exchange = await DispatchAsync(null, slot.Token).ConfigureAwait(false);
                    reply = exchange.Response;
                    if (reply.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        reply.Dispose();
                        exchange = await DispatchAsync(exchange.Grant, slot.Token).ConfigureAwait(false);
                        reply = exchange.Response;
                        if (reply.StatusCode == HttpStatusCode.Unauthorized)
                        {
                            var rejected = await RejectBearerAsync(member, exchange.Grant, slot.Token).ConfigureAwait(false);
                            throw IdentityAccountContext.Error(rejected ? IdentityErrors.ConnectionReauthRequired : PlatformErrors.BadGateway);
                        }
                    }
                }
                if (reply.StatusCode == HttpStatusCode.ServiceUnavailable) ConnectionBrokerTransport.CopyRetryAfter(reply, http.Response);
                await ConnectionBrokerTransport.ValidateAsync(reply, slot.Token).ConfigureAwait(false);
            }
            catch (ErrorException error)
            {
                var code = error.Error.Code;
                if (code != PlatformErrors.Unauthenticated && code != PlatformErrors.AuthzDenied && code != PlatformErrors.NotFound)
                    await CountAsync(member, connectorId, day, code == PlatformErrors.BadGateway || code == PlatformErrors.GatewayTimeout ?
                        BrokerOutcome.UpstreamError : BrokerOutcome.Refused).ConfigureAwait(false);
                throw;
            }
            catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested && slot?.Token.IsCancellationRequested == true)
            {
                await CountAsync(member, connectorId, day, BrokerOutcome.Refused).ConfigureAwait(false);
                throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
            }
            catch (OperationCanceledException)
            {
                await CountAsync(member, connectorId, day, BrokerOutcome.Forwarded).ConfigureAwait(false);
                throw;
            }
            await CountAsync(member, connectorId, day, BrokerOutcome.Forwarded).ConfigureAwait(false);
            await ConnectionBrokerTransport.CopyAsync(reply, http.Response, slot.Token).ConfigureAwait(false);
        }
        finally
        {
            reply?.Dispose();
            CryptographicOperations.ZeroMemory(body);
            if (slot is not null) await slot.DisposeAsync().ConfigureAwait(false);
        }

        async Task<(HttpResponseMessage Response, ConnectionGrantRow Grant)> DispatchAsync(ConnectionGrantRow? unauthorized, CancellationToken ct)
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var credentials = await BearerAsync(member, connector, ct, unauthorized).ConfigureAwait(false);
                var live = await ActiveGrantAsync(member, connector, ct, credentials.Grant.Id).ConfigureAwait(false);
                if (live.TokenVersion != credentials.Grant.TokenVersion || live.RefreshStartedAt is not null) continue;
                var response = await ConnectionBrokerTransport.SendAsync(_context.Plugin.Services.GetRequiredService<ConnectorEgress>(), connector,
                    http.Request, body, credentials.Token, ct).ConfigureAwait(false);
                return (response, live);
            }
            throw IdentityAccountContext.Error(PlatformErrors.Unavailable);
        }
    }
}
