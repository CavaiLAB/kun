using System.Security.Cryptography;
using System.Text.Json;
using Kun.Platform.Host;
using Kun.Testing;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Kun.ModelGateway.Tests;

internal sealed class ModelGatewayHost(string patch, Dictionary<string, string?> settings)
{
    internal const string AuthzRole = "model_authz";
    internal const string MigrationRole = "model_migrator";

    internal static async Task<ModelGatewayHost> CreateAsync(PostgresFixture postgres, string directory, Uri jwks, string upstream, CancellationToken ct, bool gpuWorks = false)
    {
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        await using var db = new NpgsqlConnection(postgres.ConnectionString);
        await db.OpenAsync(ct);
        await using var roles = new NpgsqlCommand($"""
            CREATE ROLE {AuthzRole} LOGIN NOINHERIT PASSWORD '{password}';
            CREATE ROLE model_audit LOGIN NOINHERIT PASSWORD '{password}';
            CREATE ROLE model_writer NOLOGIN NOINHERIT;
            CREATE ROLE {MigrationRole} LOGIN NOINHERIT PASSWORD '{password}';
            GRANT CREATE ON DATABASE {PostgresFixture.DatabaseName} TO {MigrationRole};
            """, db);
        await roles.ExecuteNonQueryAsync(ct);
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Kun.slnx"))) root = root.Parent;
        var config = new Dictionary<string, string?>
        {
            ["Root"] = root?.FullName ?? throw new DirectoryNotFoundException("找不到 Kun.slnx"),
            ["S2S:Issuer"] = PlatformHttp.Issuer,
            ["S2S:JwksUri"] = jwks.AbsoluteUri,
            ["S2S:AllowHttpJwks"] = "true",
            ["Secrets:MountRoot"] = directory,
            ["Migrations:AppRole"] = PostgresFixture.AppRoleName,
            ["Migrations:AuditWriterRole"] = "model_writer"
        };
        foreach (var (name, value) in new Dictionary<string, string>
        {
            ["MigrationAdmin"] = postgres.ConnectionString,
            ["Migrations"] = Login(MigrationRole),
            ["App"] = postgres.AppConnectionString,
            ["PlatformAuthz"] = Login(AuthzRole),
            ["PlatformAudit"] = Login("model_audit")
        })
        {
            var path = Path.Combine(directory, name);
            await File.WriteAllTextAsync(path, value, ct);
            config["ConnectionFiles:" + name] = path;
        }
        var bindings = new List<object> { new { id = "fixture", provider = "openai-compatible", baseUrl = upstream } };
        if (gpuWorks)
        {
            var secretDirectory = Path.Combine(directory, "qian", "model-upstreams");
            Directory.CreateDirectory(secretDirectory);
            await File.WriteAllTextAsync(Path.Combine(secretDirectory, "inference-fixture"), "sk-fixture-inference", ct);
            await File.WriteAllTextAsync(Path.Combine(secretDirectory, "platform-fixture"), "gwp_fixture-management", ct);
            config["ModelGateway:SecretKeys:0"] = "inference-fixture";
            config["ModelGateway:SecretKeys:1"] = "platform-fixture";
            bindings.Add(new
            {
                id = GpuWorksFixtureHandler.Upstream,
                provider = "gpuworks",
                baseUrl = GpuWorksFixtureHandler.InferenceUrl,
                credentialRef = GpuWorksFixtureHandler.InferenceReference,
                managementBaseUrl = "https://management.example.test",
                managementCredentialRef = "secretRef://platform/models/platform-fixture"
            });
        }

        var overlay = Path.Combine(directory, "environment.yml");
        await File.WriteAllTextAsync(overlay, JsonSerializer.Serialize(new object[]
        {
            new { id = "authz", config = new { advancedMode = false, platformRole = AuthzRole } },
            new { id = "audit", config = new { chain = new { store = "pg", platformRole = "model_audit" } } },
            new { id = "events", config = new { } },
            new { id = "model-gateway", disabled = false, config = new { approvedUpstreams = bindings } }
        }), ct);
        return new ModelGatewayHost(overlay, config);

        string Login(string user) => new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Username = user, Password = password }.ConnectionString;
    }

    internal Task<int> MigrateAsync() => PlatformHost.RunAsync(["--migrate-only", "--patch", patch], configure: Configure);
    internal WebApplication Build() => PlatformHost.Build(["--patch", patch], configure: Configure);

    private void Configure(WebApplicationBuilder builder)
    {
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(settings);
    }
}
