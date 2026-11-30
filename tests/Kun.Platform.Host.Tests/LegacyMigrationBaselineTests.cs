using Kun.Core.MultiTenancy;
using Kun.Data;
using Kun.EntityFrameworkCore;
using Kun.EntityFrameworkCore.Extensions;
using Kun.MultiTenancy;
using Kun.Testing;
using Kun.Testing.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Kun.Platform.Host.Tests;

public sealed class LegacyMigrationBaselineTests(PostgresFixture postgres) : PlatformTestFixture(postgres), IClassFixture<PostgresFixture>
{
    private const string Schema = "plugin_baseline_evolution";
    private const string InitialId = "20260101000000_Legacy";
    private const string NextId = "20260201000000_NewTable";

    [Fact]
    public async Task 接管旧库只移交现有表_后续迁移由受限属主建新表()
    {
        var ct = Ct;
        await using var admin = NpgsqlDataSource.Create(Postgres.ConnectionString);
        await using (var install = admin.CreateCommand($"""
            CREATE SCHEMA {Schema};
            CREATE TABLE {Schema}.existing (id integer PRIMARY KEY);
            INSERT INTO {Schema}.existing VALUES (17);
            """))
            await install.ExecuteNonQueryAsync(ct);

        var services = new ServiceCollection();
        services.AddSingleton<ITenantContext>(new AsyncLocalTenantContext());
        services.AddKunData<EvolvingContext>((_, options) => options.UseNpgsql(Postgres.AppConnectionString).UseKunSchema(Schema));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EvolvingContext>();
        Assert.Contains(db.Model.GetRelationalModel().Tables, table => table.Name == "future");
        await LegacyMigrationBaseline.AdoptAsync(db, InitialId, Postgres.ConnectionString, Postgres.AppConnectionString, [], ct);
        Assert.Equal([InitialId], await db.Database.GetAppliedMigrationsAsync(ct));
        await using (var current = admin.CreateCommand($"SELECT to_regclass('{Schema}.future') IS NULL"))
            Assert.Equal(true, await current.ExecuteScalarAsync(ct));

        await db.GetService<IMigrator>().MigrateAsync(NextId, ct);
        await LegacyMigrationBaseline.AdoptAsync(db, InitialId, Postgres.ConnectionString, Postgres.AppConnectionString, [], ct);
        Assert.Equal([InitialId, NextId], await db.Database.GetAppliedMigrationsAsync(ct));
        await using var verify = admin.CreateCommand($"""
            SELECT (SELECT id FROM {Schema}.existing) = 17
                AND (SELECT count(*) = 3 AND bool_and(tableowner = @role)
                     FROM pg_catalog.pg_tables WHERE schemaname = @schema)
            """);
        verify.Parameters.AddWithValue("schema", Schema);
        verify.Parameters.AddWithValue("role", PostgresFixture.AppRoleName);
        Assert.Equal(true, await verify.ExecuteScalarAsync(ct));
    }

    internal sealed class EvolvingContext(DbContextOptions<EvolvingContext> options, ITenantContext tenant) : KunStrictDbContext(options, tenant)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            MapTable<ExistingRow>(model, "existing");
            MapTable<FutureRow>(model, "future");
        }
    }

    private sealed class ExistingRow { public int Id { get; set; } }
    private sealed class FutureRow { public int Id { get; set; } }

    private static void MapTable<T>(ModelBuilder model, string name) where T : class =>
        model.Entity<T>(row =>
        {
            row.Property<int>("Id").HasColumnName("id").HasColumnType("integer").ValueGeneratedNever();
            row.HasKey("Id");
            row.ToTable(name, Schema);
        });

    [DbContext(typeof(EvolvingContext)), Migration(InitialId)]
    internal sealed class Legacy : Migration
    {
        protected override void BuildTargetModel(ModelBuilder modelBuilder) => MapTable<ExistingRow>(modelBuilder, "existing");

        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(Schema);
            migrationBuilder.CreateTable(name: "existing", schema: Schema,
                columns: table => new { id = table.Column<int>(nullable: false) },
                constraints: table => table.PrimaryKey("existing_pkey", row => row.id));
        }
    }

    [DbContext(typeof(EvolvingContext)), Migration(NextId)]
    internal sealed class NewTable : Migration
    {
        protected override void BuildTargetModel(ModelBuilder modelBuilder)
        {
            MapTable<ExistingRow>(modelBuilder, "existing");
            MapTable<FutureRow>(modelBuilder, "future");
        }

        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.CreateTable(name: "future", schema: Schema,
                columns: table => new { id = table.Column<int>(nullable: false) },
                constraints: table => table.PrimaryKey("future_pkey", row => row.id));
    }
}
