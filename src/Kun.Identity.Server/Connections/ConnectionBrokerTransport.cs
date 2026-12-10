using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Kun.Identity.Server;

internal static class ConnectionBrokerTransport
{
    private const int MaximumBody = 4 * 1024 * 1024;
    private static readonly HashSet<string> RequestHeaders = new(StringComparer.OrdinalIgnoreCase)
        { "Accept", "MCP-Protocol-Version", "Mcp-Method", "Mcp-Name", "Mcp-Session-Id", "Last-Event-ID" };

    internal static async Task<byte[]> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > MaximumBody) throw IdentityAccountContext.Error(PlatformErrors.PayloadTooLarge);
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = MaximumBody;
        using var buffered = new MemoryStream();
        var block = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            int count;
            while ((count = await request.Body.ReadAsync(block.AsMemory(0, block.Length), ct).ConfigureAwait(false)) != 0)
            {
                if (buffered.Length + count > MaximumBody) throw IdentityAccountContext.Error(PlatformErrors.PayloadTooLarge);
                buffered.Write(block, 0, count);
            }
            return buffered.ToArray();
        }
        catch (BadHttpRequestException error) when (error.StatusCode == 413) { throw IdentityAccountContext.Error(PlatformErrors.PayloadTooLarge); }
        finally
        {
            if (buffered.TryGetBuffer(out var bytes)) CryptographicOperations.ZeroMemory(bytes.AsSpan());
            ArrayPool<byte>.Shared.Return(block, clearArray: true);
        }
    }

    internal static Task<HttpResponseMessage> SendAsync(ConnectorEgress egress, ConnectorRegistration connector, HttpRequest input,
        byte[] body, string bearer, CancellationToken ct) =>
        SendWithHeaderAsync(egress, connector, input, body, "Authorization", "Bearer " + bearer, ct);

    internal static Task<HttpResponseMessage> SendWithHeaderAsync(ConnectorEgress egress, ConnectorRegistration connector, HttpRequest input,
        byte[] body, string? authHeaderName, string? authHeaderValue, CancellationToken ct) =>
        SendWithOptionsAsync(egress, connector, input, body, authHeaderName, authHeaderValue, overrideUri: null, extraHeaders: null, ct);

    internal static async Task<HttpResponseMessage> SendWithOptionsAsync(ConnectorEgress egress, ConnectorRegistration connector, HttpRequest input,
        byte[] body, string? authHeaderName, string? authHeaderValue, Uri? overrideUri, IReadOnlyDictionary<string, string>? extraHeaders, CancellationToken ct)
    {
        using var outgoing = new HttpRequestMessage(new HttpMethod(input.Method), overrideUri ?? connector.ResourceUri);
        var hop = input.Headers.Connection.ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (body.Length > 0 || HttpMethods.IsPost(input.Method) || input.ContentType is not null)
        {
            outgoing.Content = new ByteArrayContent(body);
            if (!hop.Contains("Content-Type") && input.ContentType is { } type) outgoing.Content.Headers.TryAddWithoutValidation("Content-Type", type);
        }
        foreach (var (name, values) in input.Headers)
        {
            if (!hop.Contains(name) && (RequestHeaders.Contains(name) || name.StartsWith("Mcp-Param-", StringComparison.OrdinalIgnoreCase) && name.Length > 10))
                outgoing.Headers.TryAddWithoutValidation(name, values.ToArray());
        }
        if (extraHeaders is { Count: > 0 })
        {
            foreach (var (hk, hv) in extraHeaders)
            {
                if (hk.Equals("Authorization", StringComparison.OrdinalIgnoreCase) &&
                    hv.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    outgoing.Headers.Authorization = new AuthenticationHeaderValue("Bearer", hv["Bearer ".Length..]);
                }
                else
                {
                    outgoing.Headers.Remove(hk);
                    outgoing.Headers.TryAddWithoutValidation(hk, hv);
                }
            }
        }
        if (!string.IsNullOrEmpty(authHeaderName) && authHeaderValue is not null)
        {
            if (authHeaderName.Equals("Authorization", StringComparison.OrdinalIgnoreCase) &&
                authHeaderValue.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                outgoing.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authHeaderValue["Bearer ".Length..]);
            }
            else
            {
                outgoing.Headers.Remove(authHeaderName);
                outgoing.Headers.TryAddWithoutValidation(authHeaderName, authHeaderValue);
            }
        }
        using var headers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headers.CancelAfter(TimeSpan.FromSeconds(60));
        try { return await egress.SendAsync(connector, outgoing, headers.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw IdentityAccountContext.Error(PlatformErrors.GatewayTimeout); }
    }

    internal static async Task ValidateAsync(HttpResponseMessage reply, CancellationToken ct)
    {
        var status = (int)reply.StatusCode;
        if (status < 200 || status is >= 300 and < 400 or >= 500 || reply.Content.Headers.ContentEncoding.Count != 0)
            throw IdentityAccountContext.Error(PlatformErrors.BadGateway);
        if (reply.StatusCode == HttpStatusCode.Forbidden && reply.Headers.WwwAuthenticate.Any(challenge =>
            challenge.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) && challenge.Parameter is { } parameters &&
            Microsoft.Net.Http.Headers.NameValueHeaderValue.TryParseStrictList([parameters], out var fields) &&
            fields.Any(field => field.Name.Equals("error", StringComparison.OrdinalIgnoreCase) &&
                Microsoft.Net.Http.Headers.HeaderUtilities.RemoveQuotes(field.Value).Equals("insufficient_scope", StringComparison.Ordinal))))
            throw IdentityAccountContext.Error(IdentityErrors.ConnectionScopeInsufficient);
        var media = reply.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        if (media is null || reply.Headers.Connection.Contains("Content-Type", StringComparer.OrdinalIgnoreCase))
        {
            if (reply.Content.Headers.ContentLength == 0) return;
            if (reply.Content.Headers.ContentLength is null)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                idle.CancelAfter(TimeSpan.FromSeconds(60));
                try
                {
                    var stream = await reply.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
                    if (await stream.ReadAsync(new byte[1], idle.Token).ConfigureAwait(false) == 0) return;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw IdentityAccountContext.Error(PlatformErrors.GatewayTimeout); }
                catch (IOException) { throw IdentityAccountContext.Error(PlatformErrors.BadGateway); }
                catch (HttpRequestException) { throw IdentityAccountContext.Error(PlatformErrors.BadGateway); }
            }
            throw IdentityAccountContext.Error(PlatformErrors.BadGateway);
        }
        if (media is not ("application/json" or "text/event-stream") && !(status >= 400 && media == "application/problem+json"))
            throw IdentityAccountContext.Error(PlatformErrors.BadGateway);
    }

    internal static void CopyRetryAfter(HttpResponseMessage reply, HttpResponse output)
    {
        if (reply.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable &&
            !reply.Headers.Connection.Contains("Retry-After", StringComparer.OrdinalIgnoreCase) && reply.Headers.RetryAfter is { } retry)
            output.Headers.RetryAfter = retry.ToString();
    }

    internal static async Task CopyAsync(HttpResponseMessage reply, HttpResponse output, CancellationToken ct)
    {
        output.StatusCode = (int)reply.StatusCode;
        output.Headers.CacheControl = "no-store";
        var hop = reply.Headers.Connection;
        if (reply.Headers.TryGetValues("Mcp-Session-Id", out var ids) && !hop.Contains("Mcp-Session-Id", StringComparer.OrdinalIgnoreCase))
            output.Headers["Mcp-Session-Id"] = ids.ToArray();
        CopyRetryAfter(reply, output);
        if (reply.Content.Headers.ContentType is not { } type || hop.Contains("Content-Type", StringComparer.OrdinalIgnoreCase)) return;
        output.ContentType = type.ToString();
        if (type.MediaType?.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) == true)
        {
            output.Headers["X-Accel-Buffering"] = "no";
            output.HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        }
        await output.StartAsync(ct).ConfigureAwait(false);
        await output.Body.FlushAsync(ct).ConfigureAwait(false);
        await using var source = await reply.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(16384);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            while (true)
            {
                idle.CancelAfter(TimeSpan.FromMinutes(5));
                var count = await source.ReadAsync(buffer.AsMemory(), idle.Token).ConfigureAwait(false);
                if (count == 0) break;
                await output.Body.WriteAsync(buffer.AsMemory(0, count), idle.Token).ConfigureAwait(false);
                await output.Body.FlushAsync(idle.Token).ConfigureAwait(false);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
