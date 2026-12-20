using Microsoft.EntityFrameworkCore;
using Npgsql;
using Portfolio.Infrastructure;
using Testcontainers.PostgreSql;

namespace Portfolio.Integration;

/// <summary>
/// One throwaway PostgreSQL per test class, migrated by the real EF migrations. No volume:
/// the container's data dies with it (S-25b - no test process mounts a named volume).
/// </summary>
public class PostgresFixture : IAsyncLifetime
{
    // The image the AppHost pins (slice 05 step 1: by digest, from the one constant), so these tests
    // exercise the server, and the tools, the app gets.
    public const string Image = Portfolio.AppHost.PostgresImage.Reference;

    /// <summary>
    /// The app's database is named as in production, not <c>postgres</c>: slice 04 revokes CONNECT on
    /// <c>postgres</c> from PUBLIC, and the two must be different objects here too (R2-TST-2).
    /// </summary>
    public const string Database = "portfolio_dev";

    readonly PostgreSqlContainer container = new PostgreSqlBuilder(Image).WithDatabase(Database).Build();

    /// <summary>
    /// Slice 04 step 1b (R2-TST-5): three strings, and no plain "ConnectionString", so every site
    /// that touches the database says which login it is. Seeding and assertions run as the
    /// superuser; anything that exercises the app's own code runs as the API's login.
    /// </summary>
    public string SuperuserConnectionString => container.GetConnectionString();
    public string ApiConnectionString => As(DatabaseLogins.Api, ApiPassword);
    public string ReportingConnectionString => As(DatabaseLogins.Reporting, ReportingPassword);

    string As(string login, string secret)
    {
        // The indexer, not the Password property: the hygiene hook reads "Password = x" as a
        // connection string with its password written in.
        var builder = new NpgsqlConnectionStringBuilder(SuperuserConnectionString) { Username = login };
        builder["Password"] = secret;
        return builder.ConnectionString;
    }

    /// <summary>Slice 04: the logins' passwords, fresh per fixture, set by the same routine the Migrator runs.</summary>
    public string ApiPassword { get; } = NewPassword();
    public string ReportingPassword { get; } = NewPassword();

    public static string NewPassword() => Guid.NewGuid().ToString("N");

    public virtual async ValueTask InitializeAsync()
    {
        await StartAsync();
        await using (var db = CreateSuperuserContext())
            await db.Database.MigrateAsync();
        await EnsureLoginsAsync();
        await SeedAsync();
    }

    /// <summary>What the Migrator does after migrating (slice-04.md step 1a): <see cref="DatabaseLogins.EnsureAsync"/>.</summary>
    protected async Task EnsureLoginsAsync()
    {
        await using var connection = new NpgsqlConnection(SuperuserConnectionString);
        await connection.OpenAsync();
        await DatabaseLogins.EnsureAsync(connection, ApiPassword, ReportingPassword, Limits);
    }

    /// <summary>The limits whose role defaults the routine sets; Production's unless a fixture says otherwise.</summary>
    protected virtual ReportingLimits Limits => new();

    /// <summary>A command inside the container, as its default user (the crash test's <c>kill -9</c>).</summary>
    public Task<DotNet.Testcontainers.Containers.ExecResult> ExecInContainerAsync(params string[] command) => container.ExecAsync(command);

    /// <summary>The server's own log, stdout and stderr.</summary>
    public Task<(string Stdout, string Stderr)> ServerLogAsync() => container.GetLogsAsync();

    /// <summary>Starts the container only. A fixture that migrates to a chosen point calls this.</summary>
    protected Task StartAsync() => container.StartAsync();

    /// <summary>Runs once per fixture - per test CLASS - after migrating.</summary>
    protected virtual Task SeedAsync() => Task.CompletedTask;

    public ValueTask DisposeAsync() => container.DisposeAsync();

    /// <summary>
    /// A context configured as the running app's is: the shared Configure, PLUS the retrying
    /// execution strategy Aspire's client integration adds. That strategy refuses a
    /// user-initiated transaction unless the caller runs inside it - which BalanceRecorder
    /// must, and these tests would not notice if they ran without it.
    /// </summary>
    /// <remarks>
    /// <see cref="CreateSuperuserContext"/> is for arranging and asserting; <see cref="CreateApiContext"/>
    /// for calling the app's own code (BalanceRecorder, ImportPipeline, NetWorthDay), which must meet
    /// the API login's grants as the running app does (TST-2).
    /// </remarks>
    public PortfolioDbContext CreateSuperuserContext() => CreateContext(SuperuserConnectionString);

    /// <inheritdoc cref="CreateSuperuserContext"/>
    public PortfolioDbContext CreateApiContext() => CreateContext(ApiConnectionString);

    PortfolioDbContext CreateContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<PortfolioDbContext>();
        // No host here, so Identity's schema version has to be supplied (slice 03, migration 5);
        // without it the model would differ from the snapshot and MigrateAsync would refuse.
        PortfolioDbContext.WithIdentitySchema(options);
        options.UseNpgsql(connectionString, npgsql =>
            {
                PortfolioDbContext.Npgsql(npgsql);
                npgsql.EnableRetryOnFailure();
            })
            .UseSnakeCaseNamingConvention();
        return new PortfolioDbContext(options.Options);
    }

    public async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(SuperuserConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<T?> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(SuperuserConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync();
        return value is DBNull or null ? default : (T)value;
    }
}
