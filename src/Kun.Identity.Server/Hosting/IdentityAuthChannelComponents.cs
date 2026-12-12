using System.Text.Json;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Kun.Plugin.Sdk;
using Kun.Runtime;

namespace Kun.Identity.Server;

internal static class IdentityExtensionSchemas
{
    internal const string EmptyObject = """{"$schema":"https://json-schema.org/draft/2020-12/schema","type":"object","additionalProperties":false}""";

    internal static void RequireEmptyConfig(JsonElement config)
    {
        if (config.ValueKind != JsonValueKind.Object || config.EnumerateObject().Any())
            throw new ErrorException(new Error(PlatformErrors.InputInvalid));
    }
}

/// <summary>账号密码登录渠道组件（对应前端 <c>@jx/auth-password</c>）。</summary>
[KunPlugin("kun.identity.auth.password")]
[KunConfigSchema(IdentityExtensionSchemas.EmptyObject)]
[Contributes(typeof(IdentityDefinition), nameof(IdentityDefinition.AuthChannelsKey), LoginMethodIds.Password)]
public sealed class PasswordAuthChannelComponent : IKunPlugin
{
    /// <inheritdoc />
    public IReadOnlyList<ServiceKey> Inject => [IdentityDefinition.Key];

    /// <inheritdoc />
    public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (ctx.Scope != ScopeKey.Global) throw new ErrorException(new Error(PlatformErrors.InputInvalid));
        IdentityExtensionSchemas.RequireEmptyConfig(config);
        ctx.Provide(IdentityDefinition.AuthChannelsKey, LoginMethodIds.Password, new IdentityAuthChannelDescriptor(LoginMethodIds.Password, "kun.identity.auth.password"));
        return ValueTask.CompletedTask;
    }
}

/// <summary>邮箱验证码登录与自助邮箱注册渠道组件（对应前端 <c>@jx/auth-email</c>）。</summary>
[KunPlugin("kun.identity.auth.email")]
[KunConfigSchema(IdentityExtensionSchemas.EmptyObject)]
[Contributes(typeof(IdentityDefinition), nameof(IdentityDefinition.AuthChannelsKey), LoginMethodIds.Email)]
public sealed class EmailAuthChannelComponent : IKunPlugin
{
    /// <inheritdoc />
    public IReadOnlyList<ServiceKey> Inject => [IdentityDefinition.Key];

    /// <inheritdoc />
    public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (ctx.Scope != ScopeKey.Global) throw new ErrorException(new Error(PlatformErrors.InputInvalid));
        IdentityExtensionSchemas.RequireEmptyConfig(config);
        ctx.Provide(IdentityDefinition.AuthChannelsKey, LoginMethodIds.Email, new IdentityAuthChannelDescriptor(LoginMethodIds.Email, "kun.identity.auth.email", SupportsRegistration: true));
        return ValueTask.CompletedTask;
    }
}

/// <summary>手机短信验证码登录渠道组件（对应前端 <c>@jx/auth-sms</c>）。</summary>
[KunPlugin("kun.identity.auth.sms")]
[KunConfigSchema(IdentityExtensionSchemas.EmptyObject)]
[Contributes(typeof(IdentityDefinition), nameof(IdentityDefinition.AuthChannelsKey), LoginMethodIds.Sms)]
public sealed class SmsAuthChannelComponent : IKunPlugin
{
    /// <inheritdoc />
    public IReadOnlyList<ServiceKey> Inject => [IdentityDefinition.Key];

    /// <inheritdoc />
    public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (ctx.Scope != ScopeKey.Global) throw new ErrorException(new Error(PlatformErrors.InputInvalid));
        IdentityExtensionSchemas.RequireEmptyConfig(config);
        ctx.Provide(IdentityDefinition.AuthChannelsKey, LoginMethodIds.Sms, new IdentityAuthChannelDescriptor(LoginMethodIds.Sms, "kun.identity.auth.sms"));
        return ValueTask.CompletedTask;
    }
}

/// <summary>微信小程序扫码登录渠道组件（对应前端 <c>@jx/auth-wechat</c>）。</summary>
[KunPlugin("kun.identity.auth.wechat")]
[KunConfigSchema(IdentityExtensionSchemas.EmptyObject)]
[Contributes(typeof(IdentityDefinition), nameof(IdentityDefinition.AuthChannelsKey), LoginMethodIds.Wechat)]
public sealed class WechatAuthChannelComponent : IKunPlugin
{
    /// <inheritdoc />
    public IReadOnlyList<ServiceKey> Inject => [IdentityDefinition.Key];

    /// <inheritdoc />
    public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (ctx.Scope != ScopeKey.Global) throw new ErrorException(new Error(PlatformErrors.InputInvalid));
        IdentityExtensionSchemas.RequireEmptyConfig(config);
        ctx.Provide(IdentityDefinition.AuthChannelsKey, LoginMethodIds.Wechat, new IdentityAuthChannelDescriptor(LoginMethodIds.Wechat, "kun.identity.auth.wechat"));
        return ValueTask.CompletedTask;
    }
}

/// <summary>企业单点登录（SSO 连接器）渠道组件（对应前端 <c>@jx/auth-sso</c>）。</summary>
[KunPlugin("kun.identity.auth.sso")]
[KunConfigSchema(IdentityExtensionSchemas.EmptyObject)]
[Contributes(typeof(IdentityDefinition), nameof(IdentityDefinition.AuthChannelsKey), LoginMethodIds.Sso)]
public sealed class SsoAuthChannelComponent : IKunPlugin
{
    /// <inheritdoc />
    public IReadOnlyList<ServiceKey> Inject => [IdentityDefinition.Key];

    /// <inheritdoc />
    public ValueTask ApplyAsync(IPluginContext ctx, JsonElement config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (ctx.Scope != ScopeKey.Global) throw new ErrorException(new Error(PlatformErrors.InputInvalid));
        IdentityExtensionSchemas.RequireEmptyConfig(config);
        ctx.Provide(IdentityDefinition.AuthChannelsKey, LoginMethodIds.Sso, new IdentityAuthChannelDescriptor(LoginMethodIds.Sso, "kun.identity.auth.sso"));
        return ValueTask.CompletedTask;
    }
}
