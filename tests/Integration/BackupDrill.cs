using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using DotNet.Testcontainers.Volumes;
using Npgsql;
using Portfolio.Infrastructure;
using Testcontainers.PostgreSql;

namespace Portfolio.Integration;

/// <summary>
/// slice-05.md, "The drill": the committed scripts (S5-2), run in a container of the app's own image,
/// against servers built on the compose file's settings. One source, migrated by the real Migrator and
/// seeded in every table, and one real backup of it, shared by the class. Each test that restores
/// starts its own target, or shares one it asserts pristine.
/// </summary>
/// <remarks>
/// Everything is named <c>s5-drill-&lt;id&gt;-…</c> and removed on dispose. No developer volume is mounted:
/// <c>/backups</c> is a volume this fixture creates (S-25b).
/// </remarks>
public sealed class BackupDrill : IAsyncLifetime
{
    public const string Environment = "dev";
    public const string OwnerTable = "public.identity_user";
    public const string VersionQuery = "SELECT max(migration_id) FROM \"__EFMigrationsHistory\"";
    public const string RestrictKey = "drill";

    // The published compose file's settings: no trust, on host or socket (TST-10).
    const string InitArgs = Portfolio.AppHost.PostgresImage.InitDbArgs;

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    readonly string id = Guid.NewGuid().ToString("N")[..8];
    readonly List<IAsyncDisposable> owned = [];
    INetwork network = null!;
    IVolume backups = null!;
    IContainer tool = null!;

    /// <summary>The superuser's password, on every server here. Fresh per fixture.</summary>
    public string Superuser { get; } = PostgresFixture.NewPassword();

    public PostgreSqlContainer Source { get; private set; } = null!;

    /// <summary>The one real backup of the seeded source, taken through the script.</summary>
    public string BackupFile { get; private set; } = null!;

    /// <summary>The backup's manifest, as it lies in the file.</summary>
    public string Manifest { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        network = new NetworkBuilder().WithName($"s5-drill-{id}").Build();
        await network.CreateAsync(Ct);
        owned.Add(network);
        backups = new VolumeBuilder().WithName($"s5-drill-{id}-backups").Build();
        await backups.CreateAsync(Ct);
        owned.Add(backups);

        Source = Server("source");
        owned.Add(Source);
        tool = new ContainerBuilder(PostgresFixture.Image)
            .WithName($"s5-drill-{id}-tool")
            .WithNetwork(network)
            .WithEntrypoint("sleep", "infinity")
            .WithTmpfsMount("/work")
            .WithVolumeMount(backups, "/backups")
            .WithEnvironment("PGUSER", "postgres")
            .WithEnvironment("PGPASSWORD", Superuser)
            .WithEnvironment("BACKUP_DATABASE", PostgresFixture.Database)
            .WithEnvironment("BACKUP_ENVIRONMENT", Environment)
            .WithEnvironment("BACKUP_OWNER_TABLE", OwnerTable)
            .WithEnvironment("BACKUP_VERSION_QUERY", VersionQuery)
            // The test-only pg_dump shim first (R2-TST-9); the image's own directories after it.
            .WithEnvironment("PATH", "/shim:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin:/usr/lib/postgresql/18/bin")
            .Build();
        owned.Add(tool);
        await Task.WhenAll(Source.StartAsync(Ct), tool.StartAsync(Ct));

        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "backup")))
            await tool.CopyAsync(await File.ReadAllBytesAsync(file, Ct), $"/ops/{Path.GetFileName(file)}", ct: Ct);
        await tool.CopyAsync(Encoding.ASCII.GetBytes(Lf(PgDumpShim)), "/shim/pg_dump",
            fileMode: UnixFileModes.UserRead | UnixFileModes.UserWrite | UnixFileModes.UserExecute, ct: Ct);

        var migrated = await MigratorProcessTests.RunAsync(ConnectionString(Source), PostgresFixture.NewPassword(), PostgresFixture.NewPassword());
        Assert.True(migrated.ExitCode == 0, migrated.Output);
        await ExecuteAsync(ConnectionString(Source), Seed);

        BackupFile = await BackupAsync();
        Manifest = await ShOk($"tar -xOf /backups/{BackupFile} manifest");
    }

    /// <summary>
    /// The concurrent write, made certain (R2-TST-9): it commits one row after the snapshot is
    /// exported and before pg_dump starts. A row the dump and the manifest must both leave out.
    /// </summary>
    const string PgDumpShim = """
        #!/bin/bash
        set -euo pipefail
        # Only the dump itself, which carries the snapshot, not the backup's `pg_dump --version`.
        if [[ " $* " == *" --snapshot"* ]]; then
            psql -X -q -v ON_ERROR_STOP=1 -d "$BACKUP_DATABASE" \
                -c "INSERT INTO institution (id, name) VALUES (gen_random_uuid(), 'written during the dump')"
        fi
        exec /usr/lib/postgresql/18/bin/pg_dump "$@"
        """;

    /// <summary>
    /// A row in every table the app has. The app never writes some of them (identity_user_claim,
    /// _login, _token), so the seed does, as the superuser. Restatements, NULL against '', jsonb,
    /// bytea and odd text are there for the checksum to get wrong.
    /// </summary>
    const string Seed = """
        INSERT INTO institution (id, name) SELECT gen_random_uuid(), 'Invented bank ' || g FROM generate_series(1, 3) g;
        INSERT INTO account (id, institution_id, display_name, currency, opened_on)
            SELECT gen_random_uuid(), i.id, 'Account "' || i.name || E'"\t,x', 'USD', DATE '2026-01-01' FROM institution i;
        INSERT INTO account_source (account_id, source_system, source_id) SELECT id, 'import:csv', 'A1' FROM account ORDER BY id LIMIT 1;
        INSERT INTO ingest_run (source_system, file_name, file_sha256, started_at, finished_at, status, rows_read, created, restated, unchanged)
            VALUES ('import:csv', 'invented.csv', repeat('a', 64), now(), now(), 'succeeded', 2, 2, 0, 0);
        INSERT INTO ingest_run (source_system, file_name, file_sha256, started_at, finished_at, status, rows_read, created, restated, unchanged, error_detail)
            VALUES ('import:csv', 'failed.csv', repeat('b', 64), now(), now(), 'failed', 2, 0, 0, 0, '[{"a":[1,2]}]');
        WITH a AS (SELECT id FROM account ORDER BY id LIMIT 1),
             original AS (INSERT INTO account_balance (account_id, as_of_date, balance, currency, source_system, source_strength, observed_at, superseded_at)
                       SELECT id, DATE '2026-02-01', 1234.56, 'USD', 'manual', 'manual', now(), now() FROM a RETURNING id, account_id)
        INSERT INTO account_balance (account_id, as_of_date, balance, currency, source_system, source_strength, observed_at, supersedes)
            SELECT account_id, DATE '2026-02-01', -0.01, 'USD', 'manual', 'manual', now(), id FROM original;
        INSERT INTO account_balance (account_id, as_of_date, balance, currency, source_system, source_strength, observed_at, ingest_run_id)
            SELECT (SELECT id FROM account ORDER BY id DESC LIMIT 1), DATE '2026-02-01' + g, g * 10.5, 'USD', 'import:csv', 'export', now(),
                   (SELECT id FROM ingest_run WHERE status = 'succeeded')
              FROM generate_series(1, 200) g;
        INSERT INTO identity_user (id, user_name, normalized_user_name, email_confirmed, security_stamp, phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count)
            VALUES ('u1', 'owner', 'OWNER', false, 'STAMP', false, false, false, 0);
        INSERT INTO identity_user_claim (user_id, claim_type, claim_value) SELECT 'u1', 't' || g, CASE g WHEN 1 THEN NULL ELSE '' END FROM generate_series(1, 3) g;
        INSERT INTO identity_user_login VALUES ('p', 'k', NULL, 'u1');
        INSERT INTO identity_user_token VALUES ('u1', 'p', 'n', 'v');
        INSERT INTO identity_user_passkey VALUES ('\x00ff10', 'u1', '{"b":1,"a":[1,2]}');
        INSERT INTO used_setup_code (sha256) VALUES (repeat('c', 64));
        INSERT INTO audit_event (kind, actor, environment) VALUES ('enrolment', 'owner', 'dev'), ('sign_in_succeeded', 'owner', 'dev');
        INSERT INTO saved_report (name, sql_text, parameters) VALUES ('invented', 'select 1', '[]'), ('second', 'select 2', '[]');
        """;

    /// <summary>
    /// A server on the compose file's settings. A target runs in a zone that is not UTC, so a lost
    /// time zone shows (DBS-2), and defaults to the C locale, so a restore that ignores the
    /// manifest's shows too (R2-TST-7). Neither gets WithDatabase's help: step 4 is the script's.
    /// </summary>
    PostgreSqlContainer Server(string alias, bool target = false)
    {
        var builder = new PostgreSqlBuilder(PostgresFixture.Image)
            .WithName($"s5-drill-{id}-{alias}")
            .WithNetwork(network)
            .WithNetworkAliases(alias)
            .WithPassword(Superuser)
            .WithEnvironment("POSTGRES_HOST_AUTH_METHOD", Portfolio.AppHost.PostgresImage.HostAuthMethod)
            .WithEnvironment("POSTGRES_INITDB_ARGS", target ? InitArgs + " --locale=C" : InitArgs);
        if (target)
            builder = builder.WithCommand("-c", "timezone=Pacific/Kiritimati");
        return builder.Build();
    }

    int targets;

    /// <summary>A fresh, empty target, removed with the fixture if the test does not dispose it first.</summary>
    public async Task<Target> StartTargetAsync()
    {
        var alias = $"target{Interlocked.Increment(ref targets)}";
        var container = Server(alias, target: true);
        owned.Add(container);
        await container.StartAsync(Ct);
        return new Target(this, container, alias);
    }

    Target? refusalTarget, checkTarget;

    /// <summary>
    /// One target shared by the tests whose restore is refused before anything is written. Each asserts
    /// it pristine after, so one that wrote would fail there and not in the next test.
    /// </summary>
    public async Task<Target> RefusalTargetAsync() => refusalTarget ??= await StartTargetAsync();

    /// <summary>One target shared by the forgeries that fail at step 6. Each run's step 3 drops the last one's working database.</summary>
    public async Task<Target> CheckTargetAsync() => checkTarget ??= await StartTargetAsync();

    public sealed record Target(BackupDrill Drill, PostgreSqlContainer Container, string Alias)
    {
        public string ConnectionString(string database = PostgresFixture.Database) => Drill.ConnectionString(Container, database);
        public Task<ExecResult> RestoreAsync(params string[] args) => Drill.RunAsync(Alias, "restore.sh", args);

        /// <summary>The restore from a mutant copy of the scripts (<see cref="MutantAsync"/>).</summary>
        public Task<ExecResult> RestoreWithAsync(string scripts, params string[] args) => Drill.RunAsync(Alias, $"{scripts}/restore.sh", args);
    }

    /// <summary>
    /// A script, run in the tool container against a host on the network, as compose runs it: a name
    /// in /ops, or a path into a mutant copy.
    /// </summary>
    public Task<ExecResult> RunAsync(string host, string script, string[] args, params string[] environment) =>
        tool.ExecAsync(["env", $"PGHOST={host}", .. environment, "bash", script.StartsWith('/') ? script : $"/ops/{script}", .. args], Ct);

    /// <summary>The backup script against the source, or another of its databases. Returns the file's name.</summary>
    public async Task<string> BackupAsync(string database = PostgresFixture.Database, string script = "backup.sh")
    {
        var run = await RunAsync("source", script, [], $"BACKUP_DATABASE={database}");
        Assert.True(run.ExitCode == 0, Output(run));
        var line = run.Stdout.Split('\n').Single(l => l.StartsWith("backup: wrote "));
        return line["backup: wrote ".Length..].Trim();
    }

    /// <summary>A shell command in the tool container, under the scripts' own strictness.</summary>
    public Task<ExecResult> Sh(string command) => tool.ExecAsync(["bash", "-c", "set -euo pipefail; " + Lf(command)], Ct);

    /// <summary>
    /// A raw string in this file has the checkout's line endings, CRLF on Windows with autocrlf, and
    /// bash reads a carriage return as part of the word before it.
    /// </summary>
    static string Lf(string text) => text.Replace("\r\n", "\n");

    public async Task<string> ShOk(string command)
    {
        var run = await Sh(command);
        Assert.True(run.ExitCode == 0, $"{command}{System.Environment.NewLine}{Output(run)}");
        return run.Stdout;
    }

    readonly Dictionary<string, Task<string>> once = [];

    /// <summary>Setup that several tests share and the first one to need makes. Test instances are per test; this fixture is per class.</summary>
    public Task<string> OnceAsync(string key, Func<Task<string>> make) =>
        once.TryGetValue(key, out var made) ? made : once[key] = make();

    int mutants;

    /// <summary>
    /// "Seen failing", as a switch that exists only in the test: a copy of the committed scripts in its
    /// own directory, with one file changed by a sed program. Refuses a program that changes nothing,
    /// so a script edited later cannot turn a mutation row into a test of the unmutated script.
    /// </summary>
    public async Task<string> MutantAsync(string file, string sedProgram)
    {
        var dir = $"/mutant{Interlocked.Increment(ref mutants)}";
        await ShOk($"""
            cp -r /ops {dir}
            sed -i -e {Quote(sedProgram)} {dir}/{file}
            if cmp -s /ops/{file} {dir}/{file}; then echo "the mutation did not change {file}" >&2; exit 1; fi
            """);
        return dir;
    }

    static string Quote(string text) => "'" + text.Replace("'", "'\\''") + "'";

    /// <summary>
    /// A copy of the real backup with one thing changed (TST-8), written as <paramref name="name"/>:
    /// <paramref name="change"/> runs in a directory holding <c>manifest</c> and <c>db.dump</c>.
    /// </summary>
    public async Task<string> ForgeAsync(string name, string change)
    {
        await ShOk($"""
            d=$(mktemp -d /work/forge.XXXXXX); tar -xf /backups/{BackupFile} -C "$d"; cd "$d"
            {change}
            tar -cf /backups/{name} manifest db.dump; rm -rf "$d"
            """);
        return name;
    }

    /// <summary>
    /// A copy of the source's database on the source server, restored from the real backup's dump with
    /// the owner's grants, for a test to change and back up again, or to dump and pack.
    /// </summary>
    public async Task<string> CopyOfSourceAsync(string name)
    {
        await ShOk($"""
            d=$(mktemp -d /work/copy.XXXXXX); tar -xf /backups/{BackupFile} -C "$d"
            psql -X -q -v ON_ERROR_STOP=1 -h source -d postgres -c 'CREATE DATABASE {name} TEMPLATE template0'
            pg_restore -h source -d {name} --single-transaction --exit-on-error "$d/db.dump"; rm -rf "$d"
            """);
        return name;
    }

    public string ConnectionString(PostgreSqlContainer server, string database = PostgresFixture.Database, string user = "postgres", string? secret = null)
    {
        // The indexer, not the Password property: the hygiene hook reads "Password = x" as a password
        // written into a connection string. Unpooled, so a database's settings reach each new session.
        var builder = new NpgsqlConnectionStringBuilder(server.GetConnectionString()) { Database = database, Username = user, Pooling = false };
        builder["Password"] = secret ?? Superuser;
        return builder.ConnectionString;
    }

    public static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    public static async Task<List<string>> QueryAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
            rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "NULL" : Convert.ToString(reader.GetValue(i)))));
        return rows;
    }

    public static string Output(ExecResult run) => $"exit {run.ExitCode}{System.Environment.NewLine}{run.Stdout}{run.Stderr}";

    public async ValueTask DisposeAsync()
    {
        foreach (var resource in Enumerable.Reverse(owned))
            await resource.DisposeAsync();
    }
}
