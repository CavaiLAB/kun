using System.Net;
using System.Security.Cryptography;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server;

internal sealed partial class ConnectionService
{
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
