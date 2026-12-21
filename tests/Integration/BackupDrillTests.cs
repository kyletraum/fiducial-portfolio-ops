using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Portfolio.Infrastructure;

namespace Portfolio.Integration;

/// <summary>
/// slice-05.md, "The drill": the round trip, the refusals, and the failures at steps 5 and 6. Each test
/// names the row of the mutation table it shows. The encryption's rows are in the .Encryption file; the
/// mounts', the key ring's and the sessions' in .KeyRing. The commands under Compose are the E2E
/// project's BackupServicesTests.
/// </summary>
public partial class BackupDrillTests(BackupDrill drill) : IClassFixture<BackupDrill>
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    string[] ManifestTables => Lines(drill.Manifest).Where(l => l.StartsWith("table ")).ToArray();

    /// <summary>The database's own state, which a dump does not carry (TST-3, S5-3).</summary>
    const string DatabaseState = """
        SELECT 'database ' || coalesce(datacl::text, '') || ' ' || pg_encoding_to_char(encoding) || ' ' || datlocprovider::text
               || ' ' || datcollate || ' ' || datctype || ' ' || coalesce(shobj_description(oid, 'pg_database'), '')
          FROM pg_database WHERE datname = current_database()
        UNION ALL
        SELECT 'setting ' || coalesce(r.rolname, '*') || ' ' || array_to_string(s.setconfig, ',')
          FROM pg_db_role_setting s LEFT JOIN pg_roles r ON r.oid = s.setrole
         WHERE s.setdatabase IN (0, (SELECT oid FROM pg_database WHERE datname = current_database()))
         ORDER BY 1
        """;

    /// <summary>Every sequence owned by a column, with its last value and the column's highest.</summary>
    const string Sequences = """
        SELECT format('SELECT %L, (SELECT last_value FROM %s), (SELECT coalesce(max(%I), 0) FROM %s)',
                      s.seqrelid::regclass, s.seqrelid::regclass, a.attname, a.attrelid::regclass)
          FROM pg_sequence s
          JOIN pg_depend d ON d.objid = s.seqrelid AND d.classid = 'pg_class'::regclass AND d.refclassid = 'pg_class'::regclass
          JOIN pg_attribute a ON a.attrelid = d.refobjid AND a.attnum = d.refobjsubid
        """;

    // ---------------------------------------------------------------- the setting

    /// <summary>SCO-12: a table added later and left unseeded would pass the drill empty.</summary>
    [Fact]
    public void The_seed_leaves_no_table_empty()
    {
        Assert.True(ManifestTables.Length >= 15, drill.Manifest);
        var empty = ManifestTables.Where(l => l.Split(' ')[2] == "0").ToList();
        Assert.True(empty.Count == 0, $"Seed these tables: {string.Join(", ", empty)}");
    }

    /// <summary>SRC-10: the image carries gpg only by accident of its build. A rebuild that drops it fails here.</summary>
    [Fact]
    public async Task The_image_carries_gpg_2_4()
    {
        var version = await drill.ShOk("gpg --version | head -n 1");
        Assert.StartsWith("gpg (GnuPG) 2.4.", version.Trim());
    }

    /// <summary>
    /// DBS-4, R2-DBS-6: the checksum does not move with the session's settings, an empty table's is
    /// md5(''), never NULL, and a column named x does not stand in for the row.
    /// </summary>
    [Fact]
    public async Task The_checksum_does_not_move_with_the_session_and_counts_an_empty_table()
    {
        await ChecksumProbeAsync();
        const string Run = "psql -X -At -q -v ON_ERROR_STOP=1 -h source -d checksum_probe -f /ops/checksum.sql";

        var utc = await drill.ShOk($"PGTZ=UTC {Run}");
        var elsewhere = await drill.ShOk($"PGTZ=Pacific/Kiritimati PGDATESTYLE='SQL, DMY' {Run}");

        Assert.Equal(utc, elsewhere);
        Assert.Contains($"table public.e 0 {Md5("")}", Lines(utc));
        Assert.Contains($"table public.t 1 {Md5("(1,a)")}", Lines(utc));
    }

    Task ChecksumProbeAsync() => drill.OnceAsync("checksum probe", () => drill.ShOk("""
            psql -X -q -v ON_ERROR_STOP=1 -h source -d postgres -c 'CREATE DATABASE checksum_probe'
            psql -X -q -v ON_ERROR_STOP=1 -h source -d checksum_probe <<'SQL'
            CREATE TABLE t (x int, y text);
            INSERT INTO t VALUES (1, 'a');
            CREATE TABLE e ();
            CREATE TABLE z (at timestamptz, d date, b bytea, f float8, i interval);
            INSERT INTO z VALUES ('2026-01-01 00:30+00', '2026-01-01', '\x00ff', 0.1, '1 day 2 hours');
            SQL
            """));

    static string Md5(string text) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text)));

    // ---------------------------------------------------------------- the round trip

    [Fact]
    public async Task The_round_trip_is_equal()
    {
        var target = await drill.StartTargetAsync();
        await using var _ = target.Container;
        var targetServer = target.ConnectionString("postgres");
        Assert.Equal(["Pacific/Kiritimati"], await BackupDrill.QueryAsync(targetServer, "SHOW timezone"));
        Assert.Equal(["C"], await BackupDrill.QueryAsync(targetServer, "SELECT datcollate FROM pg_database WHERE datname = 'template1'"));

        var restore = await target.RestoreAsync(drill.BackupFile);

        Assert.True(restore.ExitCode == 0, BackupDrill.Output(restore));
        Assert.Equal(["1 decrypt", "2 manifest", "3 target", "4 create", "5 pg_restore", "6 check", "7 files", "8 rename"],
            Lines(restore.Stdout).Where(l => l.StartsWith("restore: step ")).Select(l => l["restore: step ".Length..]));

        // The key ring: the manifest's names, the source's bytes, and the owner and modes the Api's
        // image leaves, on a volume that was root's.
        var names = Lines(drill.Manifest).Where(l => l.StartsWith("file ")).Select(l => l["file ".Length..]).ToList();
        Assert.NotEmpty(names);
        Assert.Equal((string[])[$"750 1654:1654 {BackupDrill.TargetFiles}", $"755 1654:1654 {BackupDrill.TargetFiles}/keys", .. names.Select(n => $"600 1654:1654 {BackupDrill.TargetFiles}/keys/{n}")],
            await TargetFilesAsync());
        await drill.ShOk($"for f in {BackupDrill.TargetFiles}/keys/*; do cmp \"$f\" \"{BackupDrill.SourceFiles}/keys/${{f##*/}}\"; done");

        // The concurrent write (R2-TST-9): committed after the snapshot, so in neither the dump nor
        // the manifest, and the check above passed.
        // Other tests back up the source too, and each backup's shim writes its own row.
        var manifestInstitutions = int.Parse(ManifestTables.Single(l => l.StartsWith("table public.institution ")).Split(' ')[2]);
        var source = (await BackupDrill.QueryAsync(drill.ConnectionString(drill.Source),
            "SELECT count(*) FILTER (WHERE name <> 'written during the dump') || '|' || count(*) FILTER (WHERE name = 'written during the dump') FROM institution")).Single().Split('|');
        Assert.Equal(manifestInstitutions, int.Parse(source[0]));
        Assert.True(int.Parse(source[1]) >= 1, "the shim wrote no row");
        Assert.Equal(["0"], await BackupDrill.QueryAsync(target.ConnectionString(), "SELECT count(*) FROM institution WHERE name = 'written during the dump'"));

        // Before the Migrator: no logins (the row "The Migrator not run").
        var (api, reporting) = (PostgresFixture.NewPassword(), PostgresFixture.NewPassword());
        var refused = await Assert.ThrowsAsync<PostgresException>(() =>
            BackupDrill.QueryAsync(drill.ConnectionString(target.Container, user: DatabaseLogins.Api, secret: api), "SELECT 1"));
        Assert.Equal(PostgresErrorCodes.InvalidPassword, refused.SqlState);
        await using (var connection = new NpgsqlConnection(target.ConnectionString()))
        {
            await connection.OpenAsync(Ct);
            var missing = await Assert.ThrowsAsync<PostgresException>(() => CatalogSnapshot.TakeAsync(connection, DatabaseLogins.Api));
            Assert.Equal(PostgresErrorCodes.UndefinedObject, missing.SqlState);
        }

        var migrator = await MigratorProcessTests.RunAsync(target.ConnectionString(), api, reporting);

        Assert.True(migrator.ExitCode == 0, migrator.Output);
        Assert.Contains("Applying 0 migration(s)", migrator.Output);
        Assert.Contains("Session time zone: UTC.", migrator.Output);

        // Every table's rows, against the manifest, not the live source.
        var restoredTables = Lines(await drill.ShOk($"psql -X -At -q -v ON_ERROR_STOP=1 -h {target.Alias} -d portfolio_dev -f /ops/checksum.sql"));
        Assert.Equal(ManifestTables, restoredTables);

        // The schema, grants included, as text (G5-7). A fixed key, or the \restrict token differs (R2-TST-5).
        var schema = await drill.Sh($"""
            pg_dump -h source -d portfolio_dev --schema-only --restrict-key={BackupDrill.RestrictKey} -f /work/schema.source
            pg_dump -h {target.Alias} -d portfolio_dev --schema-only --restrict-key={BackupDrill.RestrictKey} -f /work/schema.target
            trap 'rm -f /work/schema.*' EXIT
            diff /work/schema.source /work/schema.target
            """);
        Assert.True(schema.ExitCode == 0, BackupDrill.Output(schema));

        // The database's own state: settings, privileges, encoding, locale, comment (S5-3).
        Assert.Equal(
            await BackupDrill.QueryAsync(drill.ConnectionString(drill.Source), DatabaseState),
            await BackupDrill.QueryAsync(target.ConnectionString(), DatabaseState));

        await using (var connection = new NpgsqlConnection(target.ConnectionString()))
        {
            await connection.OpenAsync(Ct);
            foreach (var login in new[] { DatabaseLogins.Api, DatabaseLogins.Reporting })
            {
                var actual = await CatalogSnapshot.TakeAsync(connection, login);
                var expected = CatalogSnapshot.Expected(login);
                Assert.True(expected.SequenceEqual(actual), $"{login}:{Environment.NewLine}{CatalogSnapshot.Diff(expected, actual)}");
            }
        }

        // Each sequence ahead of its column, so the next insert does not collide (DBS-8).
        var sequences = await BackupDrill.QueryAsync(target.ConnectionString(), Sequences);
        Assert.NotEmpty(sequences);
        foreach (var query in sequences)
        {
            var row = (await BackupDrill.QueryAsync(target.ConnectionString(), query)).Single().Split('|');
            Assert.True(long.Parse(row[1]) >= long.Parse(row[2]), $"{row[0]}: last value {row[1]}, highest in use {row[2]}");
        }

        // And the API's login now signs in, with the new password.
        Assert.Equal(["1"], await BackupDrill.QueryAsync(drill.ConnectionString(target.Container, user: DatabaseLogins.Api, secret: api), "SELECT 1"));
    }

    // ---------------------------------------------------------------- refusals before anything is written

    public static TheoryData<string[], string> BadArguments => new()
    {
        { [], "name the backup file to restore" },
        { ["../etc/passwd"], "give the file's name in /backups, not a path" },
        { ["no-such-backup.tar"], "no-such-backup.tar is not in /backups" },
    };

    [Theory]
    [MemberData(nameof(BadArguments))]
    public async Task A_restore_must_name_a_file_in_the_backups_directory(string[] args, string message)
    {
        var target = await drill.RefusalTargetAsync();
        await AssertPristineAsync(target);
        var before = await BackupDrill.DockerDiffAsync(drill.Tool);

        var run = await target.RestoreAsync(args);

        await AssertRefusedAsync(target, run, "start", message, before);
    }

    [Fact]
    public async Task A_file_that_is_not_a_backup_is_refused_at_step_1()
    {
        var target = await drill.RefusalTargetAsync();
        await AssertPristineAsync(target);
        await drill.ShOk("echo 'not a backup' > /backups/not-a-backup.tar.gpg");
        var before = await BackupDrill.DockerDiffAsync(drill.Tool);

        var run = await target.RestoreAsync("not-a-backup.tar.gpg");

        await AssertRefusedAsync(target, run, "1 decrypt", "the file is not encrypted", before);
    }

    public static TheoryData<string, string, string> ManifestForgeries => new()
    {
        { "newer-major", "sed -E -i 's/^server_version_num .*/server_version_num 990000/' manifest", "from PostgreSQL 99, newer than this server's 18" },
        { "other-environment", "sed -E -i 's/^environment .*/environment prd/' manifest", "from the 'prd' environment, and this is 'dev'" },
        { "no-owner", @"sed -E -i 's/^(table public\.identity_user) [0-9]+ /\1 0 /' manifest", "this backup has no owner" },
        { "no-owner-line", @"sed -E -i '/^table public\.identity_user /d' manifest", "no line for the owner table public.identity_user" },
        { "no-files", "sed -E -i '/^file /d' manifest", "the manifest names no file kept beside the database" },
        { "empty-checksum", @"sed -E -i 's/^(table public\.account [0-9]+) [0-9a-f]+$/\1 /' manifest", "the manifest has a malformed line: table public.account" },
    };

    [Theory]
    [MemberData(nameof(ManifestForgeries))]
    public async Task A_manifest_the_restore_cannot_trust_is_refused_at_step_2(string name, string change, string message)
    {
        var target = await drill.RefusalTargetAsync();
        await AssertPristineAsync(target);
        var file = await drill.ForgeAsync($"{name}.tar.gpg", change);
        var before = await BackupDrill.DockerDiffAsync(drill.Tool);

        var run = await target.RestoreAsync(file);

        await AssertRefusedAsync(target, run, "2 manifest", message, before);
    }

    /// <summary>
    /// TST-5's oracle: refused at the named step, for the named reason, with no later step begun, the
    /// target unchanged, nothing left in the work directory, and nothing elsewhere in the container:
    /// its `docker diff` as it was before the run (gpg's home and agent among what that would show).
    /// </summary>
    async Task AssertRefusedAsync(BackupDrill.Target target, DotNet.Testcontainers.Containers.ExecResult run, string step, string message, List<string> before)
    {
        Assert.True(run.ExitCode == 2, BackupDrill.Output(run));
        Assert.Contains($"REFUSED at step {step}: ", run.Stderr);
        Assert.Contains(message, run.Stderr);
        var later = Lines(run.Stdout).Where(l => l.StartsWith("restore: step ")).Select(l => l["restore: step ".Length..]).ToList();
        Assert.True(later.Count == 0 || later[^1] == step, $"steps begun: {string.Join(", ", later)}");
        await AssertPristineAsync(target);
        Assert.Equal(before, await BackupDrill.DockerDiffAsync(drill.Tool));
    }

    async Task AssertPristineAsync(BackupDrill.Target target)
    {
        Assert.Equal(["postgres,template0,template1"],
            await BackupDrill.QueryAsync(target.ConnectionString("postgres"), "SELECT string_agg(datname, ',' ORDER BY datname) FROM pg_database"));
        Assert.Equal(["0"],
            await BackupDrill.QueryAsync(target.ConnectionString("postgres"), "SELECT count(*) FROM pg_roles WHERE rolname LIKE 'portfolio%'"));
        Assert.Equal("", (await drill.ShOk($"find /work {BackupDrill.TargetFiles} -mindepth 1")).Trim());
    }

    /// <summary>Everything on the target's key volume, its root first: mode, owner and path.</summary>
    async Task<string[]> TargetFilesAsync() => Lines(await drill.ShOk($"find {BackupDrill.TargetFiles} -printf '%m %U:%G %p\\n' | sort -k3"));

    // ---------------------------------------------------------------- step 3: an empty target

    [Fact]
    public async Task A_database_under_the_real_name_is_refused_even_when_empty()
    {
        var target = await drill.StartTargetAsync();
        await using var _ = target.Container;
        await BackupDrill.ExecuteAsync(target.ConnectionString("postgres"), "CREATE DATABASE portfolio_dev");

        var run = await target.RestoreAsync(drill.BackupFile);

        Assert.True(run.ExitCode == 2, BackupDrill.Output(run));
        Assert.Contains("REFUSED at step 3 target: the database portfolio_dev exists", run.Stderr);
        Assert.DoesNotContain("step 4", run.Stdout);
        Assert.Equal(["0"], await BackupDrill.QueryAsync(target.ConnectionString(), "SELECT count(*) FROM pg_class WHERE relnamespace = 'public'::regnamespace"));
    }

    /// <summary>TST-6: the Migrator run first leaves a migrated, empty database. The restore refuses it, and merges nothing in.</summary>
    [Fact]
    public async Task A_restore_after_the_Migrator_is_refused_and_merges_nothing()
    {
        var target = await drill.StartTargetAsync();
        await using var _ = target.Container;
        var migrator = await MigratorProcessTests.RunAsync(target.ConnectionString(), PostgresFixture.NewPassword(), PostgresFixture.NewPassword());
        Assert.True(migrator.ExitCode == 0, migrator.Output);

        var run = await target.RestoreAsync(drill.BackupFile);

        Assert.True(run.ExitCode == 2, BackupDrill.Output(run));
        Assert.Contains("REFUSED at step 3 target", run.Stderr);
        Assert.Equal(["0"], await BackupDrill.QueryAsync(target.ConnectionString(), "SELECT count(*) FROM institution"));
    }

    // ---------------------------------------------------------------- steps 5 and 6: failures, and running again

    /// <summary>
    /// R2-TST-6: the dump one byte short. A flipped byte can restore with exit 0, so it is not this row.
    /// One transaction leaves nothing; the real name is never made; the next restore needs nothing removed.
    /// </summary>
    [Fact]
    public async Task A_dump_cut_short_fails_at_step_5_leaves_nothing_and_the_next_restore_passes()
    {
        var target = await drill.StartTargetAsync();
        await using var _ = target.Container;
        var file = await drill.ForgeAsync("short-dump.tar.gpg", "truncate -s -1 db.dump");

        var failed = await target.RestoreAsync(file);

        Assert.True(failed.ExitCode == 1, BackupDrill.Output(failed));
        Assert.Contains("FAILED at step 5 pg_restore", failed.Stderr);
        Assert.Equal(["portfolio_dev_restoring,postgres,template0,template1"],
            await BackupDrill.QueryAsync(target.ConnectionString("postgres"), "SELECT string_agg(datname, ',' ORDER BY datname) FROM pg_database"));
        Assert.Equal(["0"], await BackupDrill.QueryAsync(target.ConnectionString("portfolio_dev_restoring"),
            "SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname NOT IN ('pg_catalog', 'information_schema', 'pg_toast')"));

        var again = await target.RestoreAsync(drill.BackupFile);

        Assert.True(again.ExitCode == 0, BackupDrill.Output(again));
    }

    /// <summary>
    /// Forgeries that pass steps 1 to 5 and must be named at step 6 (TST-8). The rows' dump is made with
    /// the real pg_dump by path, so the test's shim does not write to the source.
    /// </summary>
    public static TheoryData<string, string, string> CheckForgeries => new()
    {
        { "count-changed", @"sed -E -i 's/^(table public\.account) [0-9]+ /\1 999 /' manifest", "public.account" },
        { "value-changed", $@"sed -E -i 's/^(table public\.institution [0-9]+) [0-9a-f]+$/\1 {new string('f', 32)}/' manifest", "public.institution" },
        { "table-only-in-target", @"sed -E -i '/^table public\.saved_report /d' manifest", "public.saved_report" },
        { "rows-left-out", """
            psql -X -q -v ON_ERROR_STOP=1 -h source -d postgres -c 'CREATE DATABASE forge_rows TEMPLATE template0'
            pg_restore -h source -d forge_rows --single-transaction --exit-on-error db.dump
            psql -X -q -v ON_ERROR_STOP=1 -h source -d forge_rows -c "DELETE FROM saved_report WHERE name = 'second'"
            /usr/lib/postgresql/18/bin/pg_dump -h source --format=custom -d forge_rows -f db.dump
            psql -X -q -v ON_ERROR_STOP=1 -h source -d postgres -c 'DROP DATABASE forge_rows'
            """, "public.saved_report" },
    };

    [Theory]
    [MemberData(nameof(CheckForgeries))]
    public async Task A_restore_that_differs_from_its_manifest_is_named_at_step_6_and_not_served(string name, string change, string table)
    {
        var target = await drill.CheckTargetAsync();
        var file = await drill.ForgeAsync($"{name}.tar.gpg", change);

        var run = await target.RestoreAsync(file);

        Assert.True(run.ExitCode == 1, BackupDrill.Output(run));
        Assert.Contains("FAILED at step 6 check: the restored database differs from the manifest in: ", run.Stderr);
        Assert.Contains(table, run.Stderr);
        Assert.DoesNotContain("step 8", run.Stdout);
        Assert.Equal(["0"], await BackupDrill.QueryAsync(target.ConnectionString("postgres"), "SELECT count(*) FROM pg_database WHERE datname = 'portfolio_dev'"));
    }

    /// <summary>
    /// S5-9 (R2-DBS-1): after a failed check, the next `up -d` must not serve the rejected rows. Its
    /// Migrator makes a new, empty application; the rows stay in the working database.
    /// </summary>
    [Fact]
    public async Task After_a_failed_check_the_Migrator_serves_none_of_the_rejected_rows()
    {
        var target = await drill.StartTargetAsync();
        await using var _ = target.Container;
        var file = await drill.ForgeAsync("rejected.tar.gpg", @"sed -E -i 's/^(table public\.account) [0-9]+ /\1 999 /' manifest");
        var failed = await target.RestoreAsync(file);
        Assert.True(failed.ExitCode == 1, BackupDrill.Output(failed));

        var migrator = await MigratorProcessTests.RunAsync(target.ConnectionString(), PostgresFixture.NewPassword(), PostgresFixture.NewPassword());

        Assert.True(migrator.ExitCode == 0, migrator.Output);
        Assert.Equal(["0"], await BackupDrill.QueryAsync(target.ConnectionString(), "SELECT count(*) FROM institution"));
        Assert.NotEqual(["0"], await BackupDrill.QueryAsync(target.ConnectionString("portfolio_dev_restoring"), "SELECT count(*) FROM institution"));
    }

    // ---------------------------------------------------------------- what only the comparisons and the Migrator see

    /// <summary>
    /// TST-3: rows are equal, so step 6 passes, but the restored database is less safe. The schema
    /// comparison names what is missing.
    /// </summary>
    [Fact]
    public async Task A_restore_missing_a_trigger_is_seen_by_the_schema_comparison()
    {
        var copy = await drill.CopyOfSourceAsync("no_trigger");
        await BackupDrill.ExecuteAsync(drill.ConnectionString(drill.Source, copy), "DROP TRIGGER audit_event_append_only ON audit_event");
        var file = await drill.BackupAsync(copy);
        var target = await drill.StartTargetAsync();
        await using var _ = target.Container;

        var restore = await target.RestoreAsync(file);
        Assert.True(restore.ExitCode == 0, BackupDrill.Output(restore));
        var migrator = await MigratorProcessTests.RunAsync(target.ConnectionString(), PostgresFixture.NewPassword(), PostgresFixture.NewPassword());
        Assert.True(migrator.ExitCode == 0, migrator.Output);

        var schema = await drill.Sh($"""
            trap 'rm -f /work/schema.*' EXIT
            pg_dump -h source -d portfolio_dev --schema-only --restrict-key={BackupDrill.RestrictKey} -f /work/schema.source
            pg_dump -h {target.Alias} -d portfolio_dev --schema-only --restrict-key={BackupDrill.RestrictKey} -f /work/schema.target
            diff /work/schema.source /work/schema.target
            """);

        Assert.True(schema.ExitCode == 1, BackupDrill.Output(schema));
        Assert.Contains("audit_event_append_only", schema.Stdout);
    }

    /// <summary>A database from newer code restores whole, and then the Migrator refuses it, by name.</summary>
    [Fact]
    public async Task A_backup_from_newer_code_is_refused_by_the_Migrator()
    {
        var copy = await drill.CopyOfSourceAsync("newer_code");
        var future = $"{DateTime.UtcNow.Year + 100}{new string('0', 10)}_FromNewerCode";
        await BackupDrill.ExecuteAsync(drill.ConnectionString(drill.Source, copy),
            $"INSERT INTO \"__EFMigrationsHistory\" (migration_id, product_version) VALUES ('{future}', '10.0.0')");
        var file = await drill.BackupAsync(copy);
        var target = await drill.StartTargetAsync();
        await using var _ = target.Container;

        var restore = await target.RestoreAsync(file);
        Assert.True(restore.ExitCode == 0, BackupDrill.Output(restore));
        var migrator = await MigratorProcessTests.RunAsync(target.ConnectionString(), PostgresFixture.NewPassword(), PostgresFixture.NewPassword());

        Assert.NotEqual(0, migrator.ExitCode);
        Assert.Contains($"this build does not know: {future}", migrator.Output);
    }

    /// <summary>DBS-5: a backup one migration back is checked as it was taken, then migrated forward.</summary>
    [Fact]
    public async Task A_backup_one_migration_back_restores_and_is_migrated_forward()
    {
        const string Older = "older_schema";
        await BackupDrill.ExecuteAsync(drill.ConnectionString(drill.Source, "postgres"), $"CREATE DATABASE {Older}");
        string previous;
        await using (var context = Context(drill.ConnectionString(drill.Source, Older)))
        {
            previous = context.Database.GetMigrations().SkipLast(1).Last();
            await context.GetService<IMigrator>().MigrateAsync(previous, Ct);
        }
        await BackupDrill.ExecuteAsync(drill.ConnectionString(drill.Source, Older), """
            INSERT INTO identity_user (id, user_name, normalized_user_name, email_confirmed, security_stamp, phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count)
                VALUES ('u1', 'owner', 'OWNER', false, 'STAMP', false, false, false, 0);
            """);
        var file = await drill.BackupAsync(Older);
        var target = await drill.StartTargetAsync();
        await using var _ = target.Container;

        var restore = await target.RestoreAsync(file);
        Assert.True(restore.ExitCode == 0, BackupDrill.Output(restore));
        var migrator = await MigratorProcessTests.RunAsync(target.ConnectionString(), PostgresFixture.NewPassword(), PostgresFixture.NewPassword());

        Assert.True(migrator.ExitCode == 0, migrator.Output);
        Assert.Contains("Applying 1 migration(s)", migrator.Output);
        Assert.Contains("Session time zone: UTC.", migrator.Output);
        Assert.Contains($"latest_migration {previous}", Lines(await drill.ManifestOfAsync(file)));
    }

    /// <summary>"Two backups there, the older one named": the named one is restored, not the newest.</summary>
    [Fact]
    public async Task The_named_backup_is_restored_when_a_newer_one_is_there()
    {
        var newer = await drill.BackupAsync();
        Assert.NotEqual(drill.BackupFile, newer);
        var target = await drill.StartTargetAsync();
        await using var _ = target.Container;

        var run = await target.RestoreAsync(drill.BackupFile);

        Assert.True(run.ExitCode == 0, BackupDrill.Output(run));
        // The newer backup's dump holds the older backup's shim row; the older one's does not.
        Assert.Contains("written during the dump", await drill.ShOk($"""
            d=$(mktemp -d /work/newer.XXXXXX); {BackupDrill.Unpack(newer)}
            pg_restore -f - --data-only --table=institution "$d/db.dump"; rm -rf "$d"
            """));
        Assert.Equal(["0"], await BackupDrill.QueryAsync(target.ConnectionString(), "SELECT count(*) FROM institution WHERE name = 'written during the dump'"));
    }

    /// <summary>
    /// The icu row's other half: a source on the icu provider restores with its provider and locale,
    /// on a target whose default is libc and C. The main round trip stays on the image's libc default.
    /// </summary>
    [Fact]
    public async Task A_source_on_the_icu_provider_restores_with_its_provider()
    {
        var file = await IcuBackupAsync();
        var target = await drill.StartTargetAsync();
        await using var _ = target.Container;

        var run = await target.RestoreAsync(file);

        Assert.True(run.ExitCode == 0, BackupDrill.Output(run));
        Assert.Equal(["i|en-US"], await BackupDrill.QueryAsync(target.ConnectionString("postgres"),
            "SELECT datlocprovider::text || '|' || datlocale FROM pg_database WHERE datname = 'portfolio_dev'"));
    }

    Task<string> IcuBackupAsync() => drill.OnceAsync("icu backup", async () =>
    {
        await drill.ShOk($"""
            psql -X -q -v ON_ERROR_STOP=1 -h source -d postgres -c "CREATE DATABASE icu_source TEMPLATE template0 LOCALE_PROVIDER icu ICU_LOCALE 'en-US' LOCALE 'en_US.utf8'"
            d=$(mktemp -d /work/icu.XXXXXX); {BackupDrill.Unpack(drill.BackupFile)}
            pg_restore -h source -d icu_source --single-transaction --exit-on-error "$d/db.dump"; rm -rf "$d"
            """);
        return await drill.BackupAsync("icu_source");
    });

    // ---------------------------------------------------------------- seen failing: mutant scripts

    /// <summary>
    /// Mutation rows, each run against a mutant copy of the scripts so the row's guard is seen red on
    /// every run, not once by hand: "working database created without the manifest's locale", from the
    /// main (libc, en_US.utf8) source onto the C target, and "without its locale provider", from icu.
    /// </summary>
    public static TheoryData<string, string, bool, string> LocaleMutants => new()
    {
        { "without the manifest's locale", @"s/ \$locale_clause LC_COLLATE :'collate' LC_CTYPE :'ctype'//", false, "collate ctype" },
        { "without its locale provider", @"s/ \$locale_clause//", true, "locale locale_provider" },
    };

    [Theory]
    [MemberData(nameof(LocaleMutants))]
    public async Task Seen_failing_a_working_database_on_the_wrong_locale_is_named_at_step_6(string mutation, string sed, bool icu, string named)
    {
        var scripts = await drill.MutantAsync("restore.sh", sed);
        var file = icu ? await IcuBackupAsync() : drill.BackupFile;
        var target = await drill.CheckTargetAsync();

        var run = await target.RestoreWithAsync(scripts, file);

        Assert.True(run.ExitCode == 1, $"{mutation}: {BackupDrill.Output(run)}");
        Assert.Contains($"FAILED at step 6 check: the restored database differs from the manifest in: {named}.", run.Stderr);
    }

    /// <summary>The short-dump row pins --single-transaction: without it, objects are left (R2-TST-6).</summary>
    [Fact]
    public async Task Seen_failing_without_one_transaction_a_short_dump_leaves_objects()
    {
        var scripts = await drill.MutantAsync("restore.sh", "s/ --single-transaction//");
        var file = await drill.ForgeAsync("short-dump-mutant.tar.gpg", "truncate -s -1 db.dump");
        var target = await drill.CheckTargetAsync();

        var run = await target.RestoreWithAsync(scripts, file);

        Assert.True(run.ExitCode == 1, BackupDrill.Output(run));
        Assert.Contains("FAILED at step 5 pg_restore", run.Stderr);
        var left = int.Parse((await BackupDrill.QueryAsync(target.ConnectionString("portfolio_dev_restoring"),
            "SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname NOT IN ('pg_catalog', 'information_schema', 'pg_toast')")).Single());
        Assert.True(left > 0, "without --single-transaction the short dump left nothing, so the real row pins nothing");
    }

    /// <summary>
    /// "The manifest computed in a fresh session after the dump": step 6 fails a good backup, because
    /// the manifest holds the shim's row and the dump does not. The row that shows the manifest reads
    /// the snapshot.
    /// </summary>
    [Fact]
    public async Task Seen_failing_a_manifest_read_after_the_dump_fails_a_good_backup()
    {
        var scripts = await drill.MutantAsync("backup.sh",
            """/checksum\.sql"$/d; /^wait "\$session_pid"/a q -d "$BACKUP_DATABASE" -f "$ops_dir/checksum.sql" >>"$work/manifest.db" """);
        var file = await drill.BackupAsync(script: $"{scripts}/backup.sh");
        var target = await drill.CheckTargetAsync();

        var run = await target.RestoreAsync(file);

        Assert.True(run.ExitCode == 1, BackupDrill.Output(run));
        Assert.Contains("FAILED at step 6 check: the restored database differs from the manifest in: public.institution.", run.Stderr);
    }

    /// <summary>S5-9's row: restored straight into the real name, a failed check's rows are served by the next Migrator.</summary>
    [Fact]
    public async Task Seen_failing_a_restore_into_the_real_name_serves_rejected_rows()
    {
        var scripts = await drill.MutantAsync("restore.sh", """s/^working="\${BACKUP_DATABASE}_restoring"$/working="$BACKUP_DATABASE"/""");
        var file = await drill.ForgeAsync("rejected-mutant.tar.gpg", @"sed -E -i 's/^(table public\.account) [0-9]+ /\1 999 /' manifest");
        var target = await drill.StartTargetAsync();
        await using var _ = target.Container;
        var failed = await target.RestoreWithAsync(scripts, file);
        Assert.True(failed.ExitCode == 1, BackupDrill.Output(failed));

        var migrator = await MigratorProcessTests.RunAsync(target.ConnectionString(), PostgresFixture.NewPassword(), PostgresFixture.NewPassword());

        Assert.True(migrator.ExitCode == 0, migrator.Output);
        Assert.NotEqual(["0"], await BackupDrill.QueryAsync(target.ConnectionString(), "SELECT count(*) FROM institution"));
    }

    /// <summary>"The checksum without its SETs, or without coalesce": its own test, under a non-UTC zone and over an empty table.</summary>
    [Fact]
    public async Task Seen_failing_the_checksum_without_its_settings_or_coalesce()
    {
        await ChecksumProbeAsync();
        var noSets = await drill.MutantAsync("checksum.sql", "/^SET /d");
        var noCoalesce = await drill.MutantAsync("checksum.sql", "s/md5(coalesce(/md5((/; s/, '')) FROM %I/)) FROM %I/");
        string Run(string dir) => $"psql -X -At -q -v ON_ERROR_STOP=1 -h source -d checksum_probe -f {dir}/checksum.sql";

        Assert.NotEqual(await drill.ShOk($"PGTZ=UTC {Run(noSets)}"), await drill.ShOk($"PGTZ=Pacific/Kiritimati PGDATESTYLE='SQL, DMY' {Run(noSets)}"));
        Assert.DoesNotContain($"table public.e 0 {Md5("")}", Lines(await drill.ShOk(Run(noCoalesce))));
    }

    static PortfolioDbContext Context(string connectionString)
    {
        var options = new DbContextOptionsBuilder<PortfolioDbContext>();
        PortfolioDbContext.Configure(options, connectionString);
        return new PortfolioDbContext(options.Options);
    }
}
