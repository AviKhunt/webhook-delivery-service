using Hookline.Infrastructure.Persistence;
using Hookline.IntegrationTests.Harness;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(PostgresFixture))]

namespace Hookline.IntegrationTests.Harness;

/// <summary>One Postgres server for the whole run, with a freshly cloned database for every test.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private const string Template = "hookline_template";
    private const int MaxConnections = 500;
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine")
        .WithCommand("-c", "fsync=off", "-c", $"max_connections={MaxConnections}")
        .Build();

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        var template = ConnectionStringFor(Template);
        await using var context = new HooklineDbContext(new DbContextOptionsBuilder<HooklineDbContext>()
            .UseNpgsql(template)
            .UseSnakeCaseNamingConvention()
            .Options);
        await context.Database.MigrateAsync();
    }

    public async Task<string> CreateDatabaseAsync()
    {
        var name = $"test_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(_container.GetConnectionString());
        await connection.OpenAsync();

        // Identifiers cannot be parameters. Both names are generated here, never supplied from outside.
        await using var command = new NpgsqlCommand($"CREATE DATABASE {name} TEMPLATE {Template}", connection);
        await command.ExecuteNonQueryAsync();
        return ConnectionStringFor(name);
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    private string ConnectionStringFor(string database) =>
        new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Database = database,
            Pooling = database != Template,
        }.ConnectionString;
}
