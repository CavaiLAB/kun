using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kun.Authorization.Rbac;
using Kun.Data;
using Kun.EntityFrameworkCore.Extensions;
using Kun.Runtime;
using Kun.Surfaces;
using Kun.Tenancy.Signup;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    // 平台控制台的验收宿主：生命周期平台（管理面：Authz 带平台角色登录与 Tenancy / 开通申请两份权限目录，引导时给 root 授平台超管）+ 内置账号模型；
    // Tenancy 以带 UI 清单的包装重挂，开通申请组件（数据上下文与建表脚本同 S1-TEN-019 的验收宿主）带 UI 清单挂在全局 scope；平台表面参考宿主复用同一 Runtime。
    private protected async Task<ConsoleHost> StartConsole(Uri? relyingParty = null, ConcurrentQueue<string>? seen = null, string? signupUi = null)
    {
        var platform = new LifecyclePlatform { Management = true, Console = true, SignupUi = signupUi };
        RunningApp? business = null; WebApplication? management = null; WebApplication? surface = null;
        try
        {
            business = await Start(lifecycle: platform, identity: true, relyingParty: relyingParty, configure: builder =>
                builder.Services.AddKunData<TenancySignupDbContext>((services, options) => options.UseNpgsql(services.GetRequiredService<IConfiguration>().GetConnectionString("Tenancy"))
                    .UseKunSchema(TenancySignupDbContext.Schema)), schema: SignupSchemaSql);
            var catalog = new PermissionCatalogCompiler(new SurfaceValidator()).FromMetadata(TenancySignupDefinition.ComponentId, "1.0.0",
                JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(RepositoryRoot(), "plugins/qian.tenancy.signup/metadata/permissions.json"))),
                JsonSerializer.SerializeToElement(Array.Empty<object>()));
            management = await ManagementHost(business, platform, catalogs: [catalog]);
            var loader = Runtime(business).Loader;
            await loader.MountAsync([platform.Signup!], Ct);
            Assert.True(loader.GetState("signup", ScopeKey.Global) == PluginState.Ready, loader.GetFailure("signup", ScopeKey.Global)?.ToString());
            surface = PlatformSurfaceHost.Build(id => loader.GetContext(id, ScopeKey.Global), new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = ShellGatewayIssuer,
                ValidateAudience = true,
                ValidAudience = PlatformSurfaceHost.Audience,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = business.ManagementSigningKey,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                RequireSignedTokens = true,
                RequireExpirationTime = true,
                ClockSkew = TimeSpan.Zero
            }, builder =>
            {
                builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
                if (seen is not null) builder.Services.AddSingleton<IStartupFilter>(new RequestLog(seen));
            });
            await surface.StartAsync(Ct);
            return new ConsoleHost(platform, business, management, surface);
        }
        catch
        {
            if (surface is not null) await surface.DisposeAsync();
            if (management is not null) { await management.StopAsync(Ct); await management.DisposeAsync(); }
            if (business is not null) await business.DisposeAsync();
            platform.Dispose(); throw;
        }
    }

    // 开通申请组件的建表脚本：生产同一套迁移，授权给与身份服务相同的应用登录（同 S1-TEN-019 的验收宿主）。
    private static string SignupSchemaSql(IServiceProvider services) =>
        $"DROP SCHEMA IF EXISTS {TenancySignupDbContext.Schema} CASCADE;" + services.GetRequiredService<TenancySignupDbContext>().GetService<IMigrator>().GenerateScript() +
        $"GRANT USAGE ON SCHEMA {TenancySignupDbContext.Schema} TO qian_app; GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA {TenancySignupDbContext.Schema} TO qian_app;";

    // 全部审计行（租户链、平台链与决策日志同一张表，管理员连接不受 RLS 限制）。
    private protected async Task<long> AuditRows()
    {
        await using var connection = new NpgsqlConnection(postgres.ConnectionString); await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM plugin_qian_audit.audit_entries", connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    // 平台主体（tenant_id 为 null）的同形令牌：没有成员与身份修订；用户、服务与 Agent 都只能这样构造（身份服务在 S1 不签发 Agent 令牌）。
    private protected static string SurfacePlatformToken(RunningApp host, string kind, string subject) =>
        SignSurfaceToken(host, new Dictionary<string, object?> { ["sub"] = subject, ["principal_kind"] = kind, ["tenant_id"] = null });

    // 租户用户主体的同形令牌（不经身份服务，没有成员与身份修订）。
    private protected static string SurfaceUserToken(RunningApp host, string subject, string tenant) =>
        SignSurfaceToken(host, new Dictionary<string, object?> { ["sub"] = subject, ["principal_kind"] = "user", ["tenant_id"] = tenant });

    private protected static async Task<HttpResponseMessage> SurfaceGet(HttpClient client, string path, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request, Ct);
    }

    private protected static async Task<string> SurfaceText(HttpClient client, string path, string token)
    {
        using var response = await SurfaceGet(client, path, token);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, path + " " + body);
        Assert.True(response.Headers.CacheControl is { Private: true, NoStore: true });
        return body;
    }

    private protected static async Task<JsonNode> ConsoleCatalog(HttpClient client, string token) => JsonNode.Parse(await SurfaceText(client, "/api/capabilities/console", token))!;

    private protected sealed record ConsoleHost(LifecyclePlatform Platform, RunningApp Business, WebApplication Management, WebApplication Surface) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Surface.DisposeAsync(); await Management.StopAsync(Ct); await Management.DisposeAsync(); await Business.DisposeAsync(); Platform.Dispose();
        }
    }
}
