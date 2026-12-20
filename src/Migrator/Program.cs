// One-shot: wait for the database, apply migrations, exit. The Api does not start until
// this exits 0 (WaitForCompletion; Spike C), so a non-zero exit keeps the Api down - which
// is the point: an Api running against a half-migrated schema is worse than no Api.
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Portfolio.Infrastructure;

var builder = Host.CreateApplicationBuilder(args);
builder.AddServiceDefaults();

// Slice 05 (R2-DBS-3): the Migrator's own sessions are UTC, whatever the server's zone. A restored
// older backup is migrated forward before DatabaseSettings has put the database's setting back, and a
// pooled session would keep the server's zone even after it had (EXECUTED 2026-12-20).
var connectionString = builder.Configuration.GetConnectionString("portfolio") is { } configured
    ? new Npgsql.NpgsqlConnectionStringBuilder(configured) { Timezone = "UTC" }.ConnectionString
    : null;
builder.Services.AddDbContext<PortfolioDbContext>(options =>
    PortfolioDbContext.Configure(options, connectionString));
// Aspire's client integration adds health checks, tracing and a retrying execution strategy
// to the context registered above, without owning its provider configuration.
builder.EnrichNpgsqlDbContext<PortfolioDbContext>();
// The context is also Identity's store; without this the Migrator would model a different
// Identity schema than the snapshot holds, and MigrateAsync refuses pending model changes.
PortfolioDbContext.AddIdentitySchema(builder.Services);

using var host = builder.Build();
await host.StartAsync();

var log = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Migrator");
var connectTimeout = builder.Configuration.GetValue("Migrator:ConnectTimeoutSeconds", 60);
var exitCode = 0;

try
{
    await using var scope = host.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<PortfolioDbContext>();

    await WaitForDatabaseAsync(db, TimeSpan.FromSeconds(connectTimeout), log);

    // Slice 05: a database from newer code, such as a newer backup restored here, is refused before
    // anything touches it. Without this, MigrateAsync finds nothing pending and the Api starts on a
    // schema it was not built for. Safe on a database that does not exist yet: it reads none.
    var unknown = DatabaseSettings.Unknown(await db.Database.GetAppliedMigrationsAsync(), db.Database.GetMigrations());
    if (unknown.Count > 0)
        throw new InvalidOperationException(
            $"The database holds {unknown.Count} migration(s) this build does not know: {string.Join(", ", unknown)}. " +
            "Run the code it was written by, or restore an older backup.");

    var pending = (await db.Database.GetPendingMigrationsAsync()).ToList();
    log.LogInformation("Applying {Count} migration(s): {Migrations}", pending.Count, pending);
    await db.Database.MigrateAsync();

    var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
    log.LogInformation("Database at {Latest} ({Count} applied).", applied.LastOrDefault(), applied.Count);

    // Slice 04 step 1a: the API's and the reporting login, provisioned on EVERY run, pending
    // migrations or not, so a new table is granted in the same run and a reused volume takes a new
    // password (R2-TST-3). The passwords come from the AppHost's parameters; without them the API
    // could not connect, so their absence fails the run.
    var logins = builder.Configuration.GetSection("DatabaseLogins");
    await db.Database.OpenConnectionAsync();
    var connection = (Npgsql.NpgsqlConnection)db.Database.GetDbConnection();
    await using (var zone = new Npgsql.NpgsqlCommand("SELECT current_setting('TimeZone')", connection))
        log.LogInformation("Session time zone: {Zone}.", await zone.ExecuteScalarAsync());
    await DatabaseLogins.EnsureAsync(
        connection,
        logins["ApiPassword"] ?? throw new InvalidOperationException("DatabaseLogins:ApiPassword is not set."),
        logins["ReportingPassword"] ?? throw new InvalidOperationException("DatabaseLogins:ReportingPassword is not set."),
        // Step 3: the reporting login's role defaults, from the same section the Api reads.
        builder.Configuration.GetSection(ReportingLimits.Section).Get<ReportingLimits>() ?? new ReportingLimits());
    // Slice 05 (S5-3): the database's own settings, which a restore does not bring back.
    await DatabaseSettings.EnsureAsync(connection);
    await db.Database.CloseConnectionAsync();
    log.LogInformation("Logins {Api} and {Reporting} provisioned; database settings re-asserted.", DatabaseLogins.Api, DatabaseLogins.Reporting);
}
catch (Exception ex)
{
    log.LogCritical(ex, "Migration failed; the Api will not start.");
    exitCode = 1;
}

await host.StopAsync();
return exitCode;

// Waits for the SERVER, not the database. Spike C: in compose this process may start before
// Postgres accepts connections (step 7 now adds a healthcheck, but the wait stays - it is the
// Migrator's own guarantee). And in compose NOTHING creates the database: Aspire's AddDatabase
// creates it only under `aspire run`, and the image creates only POSTGRES_DB. So "database does
// not exist" (3D000) means the server is up; MigrateAsync then creates the database.
// CanConnectAsync cannot be used here: it returns false for both cases, and the first version
// of this loop retried a missing database for 60s and then reported it as "not reachable".
static async Task WaitForDatabaseAsync(PortfolioDbContext db, TimeSpan timeout, ILogger log)
{
    var deadline = DateTime.UtcNow + timeout;
    for (var attempt = 1; ; attempt++)
    {
        try
        {
            await db.Database.OpenConnectionAsync();
            await db.Database.CloseConnectionAsync();
            log.LogInformation("Database reachable after {Attempts} attempt(s).", attempt);
            return;
        }
        catch (Npgsql.PostgresException e) when (e.SqlState == Npgsql.PostgresErrorCodes.InvalidCatalogName)
        {
            log.LogInformation("Server reachable after {Attempts} attempt(s); the database does not exist yet, and migrating will create it.", attempt);
            return;
        }
        catch (Exception e) when (e is Npgsql.NpgsqlException or System.Net.Sockets.SocketException or TimeoutException
                                  && DateTime.UtcNow < deadline)
        {
            log.LogWarning("Server not reachable yet (attempt {Attempt}: {Reason}); retrying.", attempt, e.GetBaseException().Message);
            await Task.Delay(TimeSpan.FromSeconds(2));
        }
    }
}
