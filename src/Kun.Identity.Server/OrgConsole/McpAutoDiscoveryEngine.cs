using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server;

internal sealed record McpDiscoverInput(
    string? RawInput,
    IReadOnlyList<string>? AllowedInternalIps = null);

internal sealed record McpDiscoverResultView(
    string SuggestedId,
    string SuggestedName,
    string SuggestedSummary,
    string SuggestedBrandColor,
    string SuggestedCategory,
    IReadOnlyList<string> SuggestedTags,
    string SuggestedPublisher,
    string InstallKind,
    string ResourceUrl,
    string NormalizedMcpServersJson,
    bool HasEmbeddedSecret,
    string RecommendedAuthMode,
    [property: JsonPropertyName("oauthSupported")] bool OAuthSupported,
    bool DynamicRegistrationSupported,
    bool ManualClientIdRequired,
    string? DiscoveredIssuer,
    IReadOnlyList<string> DiscoveredScopes,
    string CallbackPath,
    string CallbackUrl,
    string ReachabilityStatus,
    string StatusMessage,
    IReadOnlyList<McpToolPolicyView> ToolsPreview);

internal sealed record DiscoveredOAuthMetadata(
    string? ResourceName,
    string Issuer,
    Uri? RegistrationEndpoint,
    string[] Scopes,
    string[] TokenAuthMethods);

internal sealed record DynamicOAuthRegistrationResult(
    OrgConsoleMcpServices.StoredOAuthConfig OAuthConfig,
    string? IssuedClientSecret,
    string? DiscoveredResourceName);

/// <summary>
/// MCP 服务零配置自动发现与 RFC 7591 动态客户端注册引擎：
/// 支持单网址、命令行或 JSON 自动解析，经受控出网组件自动识别免鉴权直连、企业共享密钥或 RFC 9728 / RFC 8414 OAuth 元数据，
/// 并在上架时自动向对方 <c>registration_endpoint</c> 动态注册本平台回调地址。
/// </summary>
internal sealed partial class OrgConsoleService
{
    private static readonly string[] DcrGrantTypes = ["authorization_code", "refresh_token"];
    private static readonly string[] DcrResponseTypes = ["code"];

    private static readonly JsonDocumentOptions SafeJsonDoc = new()
    {
        MaxDepth = 32,
        AllowDuplicateProperties = false
    };

    internal async Task<McpDiscoverResultView> DiscoverMcpServiceAsync(
        Guid? callerTenant,
        McpDiscoverInput input,
        CancellationToken ct)
    {
        _ = callerTenant;
        if (input is null || string.IsNullOrWhiteSpace(input.RawInput))
            throw Invalid();

        var (allowedIps, addressPolicy) = ParseAllowedIps(input.AllowedInternalIps);
        var normalizedJson = McpConfigParser.NormalizeAnyMcpInputToJson(input.RawInput);
        var parsed = McpConfigParser.ParseAndSanitize(normalizedJson, "", null, null);
        var maskedJson = McpConfigParser.RenderMaskedMcpServersJson(
            parsed.DerivedId, parsed.InstallKind, parsed.ResourceUrl, parsed.SanitizedConfig);

        var (presetName, presetSummary, presetColor, presetCategory, presetTags, presetPublisher) =
            ResolveKnownConnectorProfile(parsed.DerivedId, parsed.ResourceUrl, parsed.InstallKind);
        var callbackPath = IdentityConnectionEndpoints.CallbackPrefix + parsed.DerivedId;
        var callbackUrl = BuildConnectorCallbackUri(parsed.DerivedId).AbsoluteUri;
        var hasEmbeddedSecret = parsed.SecretBundle.Count > 0;

        if (parsed.InstallKind is "npx" or "uvx")
        {
            return new McpDiscoverResultView(
                SuggestedId: parsed.DerivedId,
                SuggestedName: presetName,
                SuggestedSummary: presetSummary,
                SuggestedBrandColor: presetColor,
                SuggestedCategory: presetCategory,
                SuggestedTags: presetTags,
                SuggestedPublisher: presetPublisher,
                InstallKind: parsed.InstallKind,
                ResourceUrl: parsed.ResourceUrl,
                NormalizedMcpServersJson: normalizedJson,
                HasEmbeddedSecret: hasEmbeddedSecret,
                RecommendedAuthMode: "none",
                OAuthSupported: false,
                DynamicRegistrationSupported: false,
                ManualClientIdRequired: false,
                DiscoveredIssuer: null,
                DiscoveredScopes: [],
                CallbackPath: callbackPath,
                CallbackUrl: callbackUrl,
                ReachabilityStatus: "sandbox_ready",
                StatusMessage: hasEmbeddedSecret
                    ? $"已识别 {parsed.InstallKind} 代码包配置，环境变量中的密钥将在入库时自动加密托管，并在服务器隔离沙箱运行。"
                    : $"已识别 {parsed.InstallKind} 代码包配置，上架后将在服务器隔离沙箱按需唤醒运行。",
                ToolsPreview: []);
        }

        if (!ConnectorRegistry.TryValidateManagedUrl(parsed.ResourceUrl, ConnectorReg.AllowLoopbackHttp, addressPolicy, out var resourceUri))
            throw Invalid();

        var tempId = "discover-" + Guid.NewGuid().ToString("N")[..12];
        var tempRow = new McpManagedConnectorRow
        {
            Id = tempId,
            DisplayName = presetName,
            InstallKind = "http",
            DeploymentMode = "direct",
            ResourceUrl = parsed.ResourceUrl,
            AuthMode = "none",
            AllowedInternalIpsJson = JsonSerializer.Serialize(allowedIps, Json)
        };
        var tempConnector = ConnectorRegistry.BuildManaged(tempRow, ConnectorReg.AllowLoopbackHttp);
        ConnectorReg.UpsertManaged(tempConnector);
        try
        {
            var outboundUri = McpConfigParser.BuildOutboundHttpUri(resourceUri, parsed.SanitizedConfig, parsed.SecretBundle);
            var extraHeaders = McpConfigParser.ResolveOutboundHeaders(parsed.SanitizedConfig, parsed.SecretBundle);

            using var probeReq = BuildToolsListProbeRequest(outboundUri, extraHeaders);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));

            using var response = await Egress.SendAsync(tempConnector, probeReq, timeout.Token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 200 and < 300)
            {
                var body = await ConnectorEgress.ReadBodyAsync(response, 1024 * 1024, timeout.Token).ConfigureAwait(false);
                List<McpToolPolicyView> tools = [];
                try
                {
                    (tools, _, _) = ParseRpcToolsResponse(body, "live_rpc");
                }
                catch (JsonException)
                {
                    tools = [];
                }

                return new McpDiscoverResultView(
                    SuggestedId: parsed.DerivedId,
                    SuggestedName: presetName,
                    SuggestedSummary: presetSummary,
                    SuggestedBrandColor: presetColor,
                    SuggestedCategory: presetCategory,
                    SuggestedTags: presetTags,
                    SuggestedPublisher: presetPublisher,
                    InstallKind: "http",
                    ResourceUrl: parsed.ResourceUrl,
                    NormalizedMcpServersJson: maskedJson == normalizedJson ? normalizedJson : input.RawInput.Trim().StartsWith('{') ? input.RawInput.Trim() : normalizedJson,
                    HasEmbeddedSecret: hasEmbeddedSecret,
                    RecommendedAuthMode: "none",
                    OAuthSupported: false,
                    DynamicRegistrationSupported: false,
                    ManualClientIdRequired: false,
                    DiscoveredIssuer: null,
                    DiscoveredScopes: [],
                    CallbackPath: callbackPath,
                    CallbackUrl: callbackUrl,
                    ReachabilityStatus: "connected",
                    StatusMessage: tools.Count > 0
                        ? $"服务连通正常，已自动发现 {tools.Count} 个可用工具。"
                        : "服务连通正常，成员无需单独登录即可使用。",
                    ToolsPreview: tools);
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                var challengeLocation = ExtractChallengeResourceMetadataUri(response, resourceUri);
                var oauthMeta = await TryDiscoverOAuthMetadataAsync(tempConnector, resourceUri, challengeLocation, ct).ConfigureAwait(false);
                if (oauthMeta is not null)
                {
                    var cleanName = CleanResourceDisplayName(oauthMeta.ResourceName) ?? presetName;
                    var suggestedId = parsed.DerivedId;
                    var suggestedSummary = presetSummary;
                    var suggestedColor = presetColor;
                    var suggestedCategory = presetCategory;
                    var suggestedTags = presetTags;
                    var suggestedPublisher = presetPublisher;
                    if (suggestedId is "internal-mcp" or "remote-mcp" or "custom-mcp" && !string.IsNullOrWhiteSpace(cleanName))
                    {
                        var cleanSlug = McpConfigParser.NormalizeConnectorId(cleanName);
                        if (!string.IsNullOrWhiteSpace(cleanSlug) && cleanSlug.Length >= 2)
                        {
                            suggestedId = cleanSlug;
                            (_, suggestedSummary, suggestedColor, suggestedCategory, suggestedTags, suggestedPublisher) =
                                ResolveKnownConnectorProfile(suggestedId, parsed.ResourceUrl, "http");
                        }
                    }

                    var dcr = oauthMeta.RegistrationEndpoint is not null;
                    return new McpDiscoverResultView(
                        SuggestedId: suggestedId,
                        SuggestedName: cleanName,
                        SuggestedSummary: suggestedSummary,
                        SuggestedBrandColor: suggestedColor,
                        SuggestedCategory: suggestedCategory,
                        SuggestedTags: suggestedTags,
                        SuggestedPublisher: suggestedPublisher,
                        InstallKind: "http",
                        ResourceUrl: parsed.ResourceUrl,
                        NormalizedMcpServersJson: normalizedJson,
                        HasEmbeddedSecret: hasEmbeddedSecret,
                        RecommendedAuthMode: "oauth_delegated",
                        OAuthSupported: true,
                        DynamicRegistrationSupported: dcr,
                        ManualClientIdRequired: !dcr,
                        DiscoveredIssuer: oauthMeta.Issuer,
                        DiscoveredScopes: oauthMeta.Scopes,
                        CallbackPath: IdentityConnectionEndpoints.CallbackPrefix + suggestedId,
                        CallbackUrl: BuildConnectorCallbackUri(suggestedId).AbsoluteUri,
                        ReachabilityStatus: "oauth_discovered",
                        StatusMessage: dcr
                            ? "已自动识别标准 OAuth 2.1 授权服务并支持自动客户端注册，无需填写 Client ID，员工使用个人账号登录即可连接。"
                            : "已识别标准 OAuth 2.1 授权服务；该服务需手动填写预注册的 Client ID。",
                        ToolsPreview: []);
                }

                return new McpDiscoverResultView(
                    SuggestedId: parsed.DerivedId,
                    SuggestedName: presetName,
                    SuggestedSummary: presetSummary,
                    SuggestedBrandColor: presetColor,
                    SuggestedCategory: presetCategory,
                    SuggestedTags: presetTags,
                    SuggestedPublisher: presetPublisher,
                    InstallKind: "http",
                    ResourceUrl: parsed.ResourceUrl,
                    NormalizedMcpServersJson: normalizedJson,
                    HasEmbeddedSecret: hasEmbeddedSecret,
                    RecommendedAuthMode: "static_credential",
                    OAuthSupported: false,
                    DynamicRegistrationSupported: false,
                    ManualClientIdRequired: false,
                    DiscoveredIssuer: null,
                    DiscoveredScopes: [],
                    CallbackPath: callbackPath,
                    CallbackUrl: callbackUrl,
                    ReachabilityStatus: "token_required",
                    StatusMessage: "该服务要求访问令牌（Bearer Token），填入企业统一密钥后全空间成员即可免登录使用。",
                    ToolsPreview: []);
            }

            return new McpDiscoverResultView(
                SuggestedId: parsed.DerivedId,
                SuggestedName: presetName,
                SuggestedSummary: presetSummary,
                SuggestedBrandColor: presetColor,
                SuggestedCategory: presetCategory,
                SuggestedTags: presetTags,
                SuggestedPublisher: presetPublisher,
                InstallKind: "http",
                ResourceUrl: parsed.ResourceUrl,
                NormalizedMcpServersJson: normalizedJson,
                HasEmbeddedSecret: hasEmbeddedSecret,
                RecommendedAuthMode: hasEmbeddedSecret ? "none" : "static_credential",
                OAuthSupported: false,
                DynamicRegistrationSupported: false,
                ManualClientIdRequired: false,
                DiscoveredIssuer: null,
                DiscoveredScopes: [],
                CallbackPath: callbackPath,
                CallbackUrl: callbackUrl,
                ReachabilityStatus: "upstream_status",
                StatusMessage: $"目标服务返回 HTTP {(int)response.StatusCode}，请确认地址与认证方式。",
                ToolsPreview: []);
        }
        catch (ErrorException err) when (err.Error.Code == IdentityErrors.ConnectionAddressNotAllowed)
        {
            return new McpDiscoverResultView(
                SuggestedId: parsed.DerivedId,
                SuggestedName: presetName,
                SuggestedSummary: presetSummary,
                SuggestedBrandColor: presetColor,
                SuggestedCategory: presetCategory,
                SuggestedTags: presetTags,
                SuggestedPublisher: presetPublisher,
                InstallKind: "http",
                ResourceUrl: parsed.ResourceUrl,
                NormalizedMcpServersJson: normalizedJson,
                HasEmbeddedSecret: hasEmbeddedSecret,
                RecommendedAuthMode: "none",
                OAuthSupported: false,
                DynamicRegistrationSupported: false,
                ManualClientIdRequired: false,
                DiscoveredIssuer: null,
                DiscoveredScopes: [],
                CallbackPath: callbackPath,
                CallbackUrl: callbackUrl,
                ReachabilityStatus: "internal_ip_blocked",
                StatusMessage: "目标解析到企业私网地址，请在下方展开「高级网络设置」填入该机器的精确内网单 IP 放行。",
                ToolsPreview: []);
        }
        catch (Exception ex) when (ex is ErrorException or OperationCanceledException)
        {
            var isKnownOAuth = resourceUri.IdnHost.Contains("notion.", StringComparison.OrdinalIgnoreCase) ||
                               resourceUri.IdnHost.Contains("github", StringComparison.OrdinalIgnoreCase) ||
                               resourceUri.IdnHost.Contains("linear.", StringComparison.OrdinalIgnoreCase);
            return new McpDiscoverResultView(
                SuggestedId: parsed.DerivedId,
                SuggestedName: presetName,
                SuggestedSummary: presetSummary,
                SuggestedBrandColor: presetColor,
                SuggestedCategory: presetCategory,
                SuggestedTags: presetTags,
                SuggestedPublisher: presetPublisher,
                InstallKind: "http",
                ResourceUrl: parsed.ResourceUrl,
                NormalizedMcpServersJson: normalizedJson,
                HasEmbeddedSecret: hasEmbeddedSecret,
                RecommendedAuthMode: isKnownOAuth ? "oauth_delegated" : (hasEmbeddedSecret ? "none" : "static_credential"),
                OAuthSupported: isKnownOAuth,
                DynamicRegistrationSupported: isKnownOAuth,
                ManualClientIdRequired: false,
                DiscoveredIssuer: null,
                DiscoveredScopes: [],
                CallbackPath: callbackPath,
                CallbackUrl: callbackUrl,
                ReachabilityStatus: "offline_or_unverified",
                StatusMessage: "当前环境暂未直连远端探测，可先选择认证方式或使用企业统一令牌保存配置。",
                ToolsPreview: []);
        }
        finally
        {
            ConnectorReg.RemoveManaged(tempId);
        }
    }

    internal async Task<DynamicOAuthRegistrationResult> DiscoverAndRegisterDynamicOAuthClientAsync(
        string connectorId,
        string displayName,
        string resourceUrl,
        IReadOnlyList<string> allowedIps,
        string? explicitIssuer,
        IReadOnlyList<string>? explicitScopes,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(resourceUrl, UriKind.Absolute, out var resourceUri))
            throw Invalid();

        var tempId = "dcr-" + Guid.NewGuid().ToString("N")[..12];
        var tempRow = new McpManagedConnectorRow
        {
            Id = tempId,
            DisplayName = displayName,
            InstallKind = "http",
            DeploymentMode = "direct",
            ResourceUrl = resourceUrl,
            AuthMode = "none",
            AllowedInternalIpsJson = JsonSerializer.Serialize(allowedIps, Json)
        };
        var tempConnector = ConnectorRegistry.BuildManaged(tempRow, ConnectorReg.AllowLoopbackHttp);
        ConnectorReg.UpsertManaged(tempConnector);
        try
        {
            Uri? challengeLocation = null;
            using (var probeReq = BuildToolsListProbeRequest(resourceUri, null))
            using (var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                probeTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                using var probeResp = await Egress.SendAsync(tempConnector, probeReq, probeTimeout.Token).ConfigureAwait(false);
                if (probeResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    challengeLocation = ExtractChallengeResourceMetadataUri(probeResp, resourceUri);
                }
            }

            var discovered = await TryDiscoverOAuthMetadataAsync(tempConnector, resourceUri, challengeLocation, ct).ConfigureAwait(false);
            if (discovered is null || discovered.RegistrationEndpoint is null)
            {
                throw new ErrorException(new Error(PlatformErrors.InputInvalid) { Pointer = "#/oauthClientId" });
            }

            if (!string.IsNullOrWhiteSpace(explicitIssuer) &&
                !string.Equals(explicitIssuer.Trim(), discovered.Issuer, StringComparison.Ordinal))
            {
                throw new ErrorException(new Error(PlatformErrors.InputInvalid) { Pointer = "#/oauthIssuer" });
            }

            var callbackUri = BuildConnectorCallbackUri(connectorId);
            var preferredMethod = discovered.TokenAuthMethods.Length == 0 || discovered.TokenAuthMethods.Contains("none", StringComparer.Ordinal)
                ? "none"
                : (discovered.TokenAuthMethods.Contains("client_secret_basic", StringComparer.Ordinal)
                    ? "client_secret_basic"
                    : "client_secret_post");

            var registrationPayload = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
            {
                ["client_name"] = $"Jiangxin ({displayName})",
                ["redirect_uris"] = new[] { callbackUri.AbsoluteUri },
                ["grant_types"] = DcrGrantTypes,
                ["response_types"] = DcrResponseTypes,
                ["token_endpoint_auth_method"] = preferredMethod
            });

            using var dcrReq = new HttpRequestMessage(HttpMethod.Post, discovered.RegistrationEndpoint)
            {
                Content = new ByteArrayContent(registrationPayload)
            };
            dcrReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            dcrReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var dcrReply = await Egress.FetchAsync(tempConnector, dcrReq, 64 * 1024, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            if ((int)dcrReply.Status is < 200 or >= 300)
                throw IdentityAccountContext.Error(PlatformErrors.BadGateway);

            using var dcrDoc = JsonDocument.Parse(dcrReply.Body, SafeJsonDoc);
            var root = dcrDoc.RootElement;
            var clientId = root.TryGetProperty("client_id", out var cidEl) && cidEl.ValueKind == JsonValueKind.String
                ? cidEl.GetString()?.Trim()
                : null;
            if (string.IsNullOrEmpty(clientId) || clientId.Length > 256 || clientId.Any(c => c is < '\x20' or > '\x7e'))
                throw IdentityAccountContext.Error(PlatformErrors.BadGateway);

            var issuedSecret = root.TryGetProperty("client_secret", out var secEl) && secEl.ValueKind == JsonValueKind.String
                ? secEl.GetString()
                : null;
            if (string.IsNullOrEmpty(issuedSecret))
                issuedSecret = null;

            var returnedMethod = root.TryGetProperty("token_endpoint_auth_method", out var mEl) && mEl.ValueKind == JsonValueKind.String
                ? mEl.GetString()?.Trim()
                : null;

            string finalMethod;
            if (!string.IsNullOrEmpty(issuedSecret))
            {
                finalMethod = returnedMethod is "client_secret_basic" or "client_secret_post"
                    ? returnedMethod
                    : (preferredMethod is "client_secret_basic" or "client_secret_post" ? preferredMethod : "client_secret_basic");
            }
            else
            {
                finalMethod = "none";
            }

            var finalScopes = (explicitScopes is { Count: > 0 }
                    ? explicitScopes.Select(s => s?.Trim() ?? "").Where(s => s.Length > 0 && ConnectorRegistry.IsScopeToken(s))
                    : discovered.Scopes)
                .Distinct(StringComparer.Ordinal)
                .Take(32)
                .ToArray();

            var oauthCfg = new OrgConsoleMcpServices.StoredOAuthConfig(
                Issuer: discovered.Issuer,
                ClientId: clientId,
                TokenEndpointAuthMethod: finalMethod,
                Scopes: finalScopes);

            return new DynamicOAuthRegistrationResult(oauthCfg, issuedSecret, discovered.ResourceName);
        }
        finally
        {
            ConnectorReg.RemoveManaged(tempId);
        }
    }

    private Uri BuildConnectorCallbackUri(string connectorId)
    {
        var issuer = context.Plugin.Services.GetRequiredService<IdentityServerOptions>().Issuer.AbsoluteUri;
        return new Uri(
            new Uri(issuer.EndsWith('/') ? issuer : issuer + "/"),
            (IdentityConnectionEndpoints.CallbackPrefix + connectorId).TrimStart('/'));
    }

    private async Task<DiscoveredOAuthMetadata?> TryDiscoverOAuthMetadataAsync(
        ConnectorRegistration connector,
        Uri resourceUri,
        Uri? challengeLocation,
        CancellationToken ct)
    {
        var candidateResourceUrls = challengeLocation is not null
            ? [challengeLocation, .. BuildWellKnownProtectedResourceUris(resourceUri)]
            : BuildWellKnownProtectedResourceUris(resourceUri);

        string? issuer = null;
        string? resourceName = null;
        string[] scopes = [];

        foreach (var candidate in candidateResourceUrls)
        {
            using var doc = await TryFetchJsonDocumentAsync(connector, candidate, ct).ConfigureAwait(false);
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) continue;
            var root = doc.RootElement;

            var declaredResource = ReadJsonString(root, "resource");
            if (declaredResource is not null &&
                !string.Equals(declaredResource.TrimEnd('/'), resourceUri.AbsoluteUri.TrimEnd('/'), StringComparison.Ordinal) &&
                !resourceUri.AbsoluteUri.StartsWith(declaredResource.TrimEnd('/') + "/", StringComparison.Ordinal))
            {
                continue;
            }

            var servers = ReadJsonStringArray(root, "authorization_servers");
            if (servers is not { Length: > 0 }) continue;
            var firstServer = servers.FirstOrDefault(s => ConnectorRegistry.TryValidateManagedUrl(s, ConnectorReg.AllowLoopbackHttp, connector.Addresses, out _));
            if (firstServer is null) continue;

            issuer = firstServer;
            resourceName = ReadJsonString(root, "resource_name");
            scopes = ReadJsonStringArray(root, "scopes_supported")
                ?.Where(ConnectorRegistry.IsScopeToken)
                .Distinct(StringComparer.Ordinal)
                .ToArray() ?? [];
            break;
        }

        var fallbackOrigin = resourceUri.GetLeftPart(UriPartial.Authority);
        var issuerToCheck = issuer ?? fallbackOrigin;
        if (!Uri.TryCreate(issuerToCheck, UriKind.Absolute, out var issuerUri))
            return null;

        foreach (var asMetaUri in BuildWellKnownAuthServerUris(issuerUri))
        {
            using var asDoc = await TryFetchJsonDocumentAsync(connector, asMetaUri, ct).ConfigureAwait(false);
            if (asDoc is null || asDoc.RootElement.ValueKind != JsonValueKind.Object) continue;
            var meta = asDoc.RootElement;

            var metaIssuer = ReadJsonString(meta, "issuer");
            if (string.IsNullOrEmpty(metaIssuer)) continue;
            if (issuer is not null && !string.Equals(metaIssuer, issuer, StringComparison.Ordinal))
                continue;

            var challengeMethods = ReadJsonStringArray(meta, "code_challenge_methods_supported");
            if (challengeMethods is null || !challengeMethods.Contains("S256", StringComparer.Ordinal))
                continue;

            var authzEp = ReadJsonString(meta, "authorization_endpoint");
            var tokenEp = ReadJsonString(meta, "token_endpoint");
            if (string.IsNullOrEmpty(authzEp) || string.IsNullOrEmpty(tokenEp))
                continue;

            Uri? regUri = null;
            if (ReadJsonString(meta, "registration_endpoint") is { Length: > 0 } regStr &&
                ConnectorRegistry.TryValidateManagedUrl(regStr, ConnectorReg.AllowLoopbackHttp, connector.Addresses, out var parsedRegUri))
            {
                regUri = parsedRegUri;
            }

            if (scopes.Length == 0)
            {
                scopes = ReadJsonStringArray(meta, "scopes_supported")
                    ?.Where(s => ConnectorRegistry.IsScopeToken(s) && s != "ema_issuer:manage")
                    .Distinct(StringComparer.Ordinal)
                    .Take(8)
                    .ToArray() ?? [];
            }

            var authMethods = ReadJsonStringArray(meta, "token_endpoint_auth_methods_supported") ?? [];
            return new DiscoveredOAuthMetadata(resourceName, metaIssuer, regUri, scopes, authMethods);
        }

        return null;
    }

    private async Task<JsonDocument?> TryFetchJsonDocumentAsync(ConnectorRegistration connector, Uri uri, CancellationToken ct)
    {
        if (!ConnectorReg.IsAllowedEndpoint(uri))
            return null;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            var reply = await Egress.FetchAsync(connector, req, 64 * 1024, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            if (reply.Status != HttpStatusCode.OK) return null;
            return JsonDocument.Parse(reply.Body, SafeJsonDoc);
        }
        catch (Exception ex) when (ex is ErrorException or JsonException or OperationCanceledException)
        {
            return null;
        }
    }

    private static HttpRequestMessage BuildToolsListProbeRequest(Uri targetUri, IReadOnlyDictionary<string, string>? extraHeaders)
    {
        var rpc = JsonSerializer.SerializeToUtf8Bytes(new
        {
            jsonrpc = "2.0",
            id = "discover-1",
            method = "tools/list",
            @params = new { }
        });
        var req = new HttpRequestMessage(HttpMethod.Post, targetUri)
        {
            Content = new ByteArrayContent(rpc)
        };
        req.Headers.ConnectionClose = true;
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        req.Headers.TryAddWithoutValidation("MCP-Protocol-Version", "2025-06-18");
        if (extraHeaders is { Count: > 0 })
        {
            foreach (var (k, v) in extraHeaders)
                req.Headers.TryAddWithoutValidation(k, v);
        }
        return req;
    }

    private Uri? ExtractChallengeResourceMetadataUri(HttpResponseMessage response, Uri resourceUri)
    {
        foreach (var header in response.Headers.WwwAuthenticate)
        {
            if (!string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(header.Parameter))
            {
                continue;
            }
            var param = header.Parameter;
            var markerIdx = param.IndexOf("resource_metadata=", StringComparison.OrdinalIgnoreCase);
            if (markerIdx < 0) continue;
            var rest = param[(markerIdx + "resource_metadata=".Length)..].TrimStart();
            string candidate;
            if (rest.StartsWith('"'))
            {
                var closeQuote = rest.IndexOf('"', 1);
                if (closeQuote <= 1) continue;
                candidate = rest[1..closeQuote];
            }
            else
            {
                var commaIdx = rest.IndexOfAny([',', ' ']);
                candidate = commaIdx > 0 ? rest[..commaIdx] : rest;
            }

            if (Uri.TryCreate(resourceUri, candidate, out var resolved) &&
                ConnectorReg.IsAllowedEndpoint(resolved))
            {
                return resolved;
            }
        }
        return null;
    }

    private static Uri[] BuildWellKnownProtectedResourceUris(Uri resource)
    {
        var origin = resource.GetLeftPart(UriPartial.Authority);
        var path = resource.AbsolutePath is "/" or "" ? "" : resource.AbsolutePath;
        return path.Length > 0
            ? [new Uri(origin + "/.well-known/oauth-protected-resource" + path), new Uri(origin + "/.well-known/oauth-protected-resource")]
            : [new Uri(origin + "/.well-known/oauth-protected-resource")];
    }

    private static Uri[] BuildWellKnownAuthServerUris(Uri issuer)
    {
        var origin = issuer.GetLeftPart(UriPartial.Authority);
        var path = issuer.AbsolutePath.TrimEnd('/');
        return path.Length > 0
            ? [
                new Uri(origin + "/.well-known/oauth-authorization-server" + path),
                new Uri(origin + path + "/.well-known/openid-configuration")
            ]
            : [
                new Uri(origin + "/.well-known/oauth-authorization-server"),
                new Uri(origin + "/.well-known/openid-configuration")
            ];
    }

    private static string? CleanResourceDisplayName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return null;
        var cleaned = rawName.Trim();
        if (cleaned.EndsWith("(Beta)", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[..^6].Trim();
        if (cleaned.EndsWith("MCP", StringComparison.OrdinalIgnoreCase) && cleaned.Length > 4)
            cleaned = cleaned[..^3].Trim();
        return cleaned.Length is > 0 and <= 64 ? cleaned : null;
    }

    internal static (string Name, string Summary, string BrandColor) ResolveKnownConnectorBrand(
        string derivedId,
        string resourceUrl,
        string installKind)
    {
        var (name, summary, color, _, _, _) = ResolveKnownConnectorProfile(derivedId, resourceUrl, installKind);
        return (name, summary, color);
    }

    internal static (string Name, string Summary, string BrandColor, string Category, string[] Tags, string Publisher) ResolveKnownConnectorProfile(
        string derivedId,
        string resourceUrl,
        string installKind)
    {
        var lowerUrl = resourceUrl.ToLowerInvariant();
        if (derivedId == "notion" || lowerUrl.Contains("notion.com", StringComparison.Ordinal))
        {
            return ("Notion", "连接 Notion 工作空间，按成员权限检索、阅读与更新文档和数据库。", "#111827",
                "notes-memory", ["笔记与记忆", "文件与文档", "产品", "知识协同"], "DSH Market");
        }
        if (derivedId == "github" || lowerUrl.Contains("github", StringComparison.Ordinal))
        {
            return ("GitHub", "连接 GitHub 代码仓库、Issue 与合并请求，支持研发协同与问题整理。", "#24292F",
                "code-dev", ["代码", "拉取请求", "工程", "软件与 SaaS"], "DSH Market");
        }
        if (derivedId == "linear" || lowerUrl.Contains("linear.app", StringComparison.Ordinal))
        {
            return ("Linear", "连接 Linear 项目看板，检索与更新研发任务及迭代进度。", "#5E6AD2",
                "workorders-tasks", ["工单和任务", "工程", "产品"], "DSH Market");
        }
        if (derivedId == "figma" || lowerUrl.Contains("figma.com", StringComparison.Ordinal))
        {
            return ("Figma", "读取 Figma 设计稿结构、组件标注与界面规范。", "#F24E1E",
                "design-media", ["设计与媒体", "设计", "产品"], "DSH Market");
        }

        var friendlyName = string.Join(' ', derivedId
            .Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
        if (string.IsNullOrWhiteSpace(friendlyName))
            friendlyName = "自定义连接器";

        if (installKind == "api_to_mcp")
        {
            return (friendlyName, $"HTTP 接口包装连接器 · {resourceUrl}", "#6D28D9",
                "api-integration", ["API", "自动化与工作流", "IT 与安全"], "企业自建");
        }
        if (installKind is "npx" or "uvx")
        {
            return (friendlyName, $"在服务器隔离沙箱托管运行的 {installKind} 工具插件", "#D97706",
                "automation-workflow", ["依赖项与软件包", "自动化与工作流", "工程"], "企业自建");
        }
        return (friendlyName, "外部 MCP 工具连接器", "#2563EB",
            "api-integration", ["API", "自动化与工作流"], "企业自建");
    }

    private static string? ReadJsonString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString()?.Trim() : null;

    private static string[]? ReadJsonStringArray(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Array
            ? el.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!.Trim()).Where(x => x.Length > 0).ToArray()
            : null;
}
