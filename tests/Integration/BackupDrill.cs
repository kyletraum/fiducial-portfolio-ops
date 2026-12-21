using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using DotNet.Testcontainers.Volumes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portfolio.AppHost;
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
    public const string RestrictKey = "drill";

    // The published compose file's settings: no trust, on host or socket (TST-10).
    const string InitArgs = Portfolio.AppHost.PostgresImage.InitDbArgs;

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    readonly string id = Guid.NewGuid().ToString("N")[..8];
    readonly List<IAsyncDisposable> owned = [];
    INetwork network = null!;
    IVolume backups = null!, sourceFiles = null!, targetFiles = null!;
    IContainer tool = null!;

    /// <summary>The superuser's password, on every server here. Fresh per fixture, and a canary (TST-9).</summary>
    public string Superuser { get; } = PostgresFixture.NewPassword();

    /// <summary>The source's two logins' passwords, given to its Migrator. Canaries too.</summary>
    public string ApiPassword { get; } = PostgresFixture.NewPassword();
    public string ReportingPassword { get; } = PostgresFixture.NewPassword();

    /// <summary>
    /// The canary passphrase: six words, the floor, and one of them unique to this fixture so a hit
    /// anywhere is this run's. Mounted at /run/passphrase as compose mounts it, and kept at
    /// /drill/passphrase for the test's own helpers, which a test that changes the first must not break.
    /// </summary>
    public string Passphrase { get; }

    public BackupDrill() => Passphrase = $"canary{id} alpha bravo charlie delta echo";

    /// <summary>Everything every script run printed, for the canary to search.</summary>
    public ConcurrentQueue<string> Outputs { get; } = new();

    public IContainer Tool => tool;

    public PostgreSqlContainer Source { get; private set; } = null!;

    /// <summary>
    /// The source's Api, on its own key directory, whose files are on the source's volume too. Its owner
    /// enrolled before the backup, by the real ceremony, with this passkey and this session.
    /// </summary>
    public WebApplicationFactory<Program> SourceApi { get; private set; } = null!;
    public SoftAuthenticator Passkey { get; } = new(AuthFixture.Origin);
    public string SessionCookie { get; private set; } = null!;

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
        sourceFiles = new VolumeBuilder().WithName($"s5-drill-{id}-source-files").Build();
        await sourceFiles.CreateAsync(Ct);
        owned.Add(sourceFiles);
        targetFiles = new VolumeBuilder().WithName($"s5-drill-{id}-target-files").Build();
        await targetFiles.CreateAsync(Ct);
        owned.Add(targetFiles);

        Source = Server("source");
        owned.Add(Source);
        var started = Source.StartAsync(Ct);
        tool = await ToolAsync("tool", tmpfs: "");
        await started;

        var migrated = await MigratorProcessTests.RunAsync(ConnectionString(Source), ApiPassword, ReportingPassword);
        Outputs.Enqueue(migrated.Output);
        Assert.True(migrated.ExitCode == 0, migrated.Output);
        await EnrolAsync();
        await ExecuteAsync(ConnectionString(Source), Seed);

        BackupFile = await BackupAsync();
        Manifest = await ManifestOfAsync(BackupFile);
    }

    /// <summary>The owner, by the real ceremony, and then the key ring that signed the session, onto the source's volume.</summary>
    async Task EnrolAsync()
    {
        var keys = NewDirectory();
        var code = AuthFixture.NewSetupCode();
        SourceApi = Api(Source, ApiPassword, ReportingPassword, keys, code);
        owned.Add(SourceApi);
        var enrolled = await Ceremony.EnrolAsync(AuthFixture.Client(SourceApi), Passkey, code);
        Assert.True(enrolled.IsSuccessStatusCode, await enrolled.Content.ReadAsStringAsync(Ct));
        SessionCookie = enrolled.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("__Host-portfolio=", StringComparison.Ordinal)).Split(';')[0];

        var files = Directory.GetFiles(keys, "*.xml");
        Assert.NotEmpty(files);
        foreach (var file in files)
            await tool.CopyAsync(await File.ReadAllBytesAsync(file, Ct), $"{SourceFiles}/keys/{Path.GetFileName(file)}", ct: Ct);
        // As the Api leaves the volume: its image's dotfiles beside the ring, and a key half written.
        await ShOk($"echo half > {SourceFiles}/keys/key-half.xml.tmp; echo home > {SourceFiles}/.bashrc; chown -R {BackupSettings.KeysOwner} {SourceFiles}");
    }

    /// <summary>
    /// The real Api over one of these servers, with its own key directory (TST-7) and its stamp check on
    /// every request, so an accepted cookie means that this ring and this user were read (G5-9).
    /// </summary>
    public WebApplicationFactory<Program> Api(PostgreSqlContainer server, string api, string reporting, string keyPath, string? setupCode = null, LogCapture? logs = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production")
             .UseSetting("ConnectionStrings:portfolio", ConnectionString(server, user: DatabaseLogins.Api, secret: api))
             .UseSetting("ConnectionStrings:reporting", ConnectionString(server, user: DatabaseLogins.Reporting, secret: reporting))
             .UseSetting("Enrolment:SetupCode", setupCode ?? AuthFixture.NewSetupCode())
             .UseSetting("Auth:AllowedOrigins", AuthFixture.Origin)
             .UseSetting("Auth:StampValidationInterval", "00:00:00")
             .UseSetting("DataProtection:KeyPath", keyPath)
             .UseSetting("RateLimits:SignIn:PermitLimit", "100000");
            b.ConfigureTestServices(s => s.AddSingleton<IStartupFilter, LoopbackConnection>());
            // The app's own levels hide the line that says why a cookie was refused.
            if (logs is not null)
                b.ConfigureLogging(l => l.AddProvider(logs).AddFilter<LogCapture>("Microsoft.AspNetCore.Authentication", LogLevel.Information));
        });

    readonly List<string> directories = [];

    /// <summary>An empty directory on this machine, removed with the fixture.</summary>
    public string NewDirectory()
    {
        directories.Add(Directory.CreateTempSubdirectory("s5-drill-").FullName);
        return directories[^1];
    }

    /// <summary>The key ring the restore wrote, copied out of its volume for an in-process Api to read.</summary>
    public async Task<string> RestoredKeysAsync()
    {
        var directory = NewDirectory();
        foreach (var name in (await ShOk($"ls {TargetFiles}/keys")).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            await File.WriteAllBytesAsync(Path.Combine(directory, name), Convert.FromBase64String((await ShOk($"base64 -w0 {TargetFiles}/keys/{name}")).Trim()), Ct);
        return directory;
    }

    /// <summary>Where the two stacks' key ring volumes are mounted in the tool container. The compose services each mount their own at the second.</summary>
    public const string SourceFiles = "/source-files";
    public const string TargetFiles = BackupSettings.FilesRoot;

    /// <summary>
    /// The target's key volume as Docker first makes it, empty and root's. One volume serves every
    /// target, since a container's mounts are fixed when it starts: a new target is a new stack.
    /// </summary>
    public Task EmptyTargetFilesAsync() => ShOk($"find {TargetFiles} -mindepth 1 -delete; chown 0:0 {TargetFiles}; chmod 755 {TargetFiles}");

    /// <summary>
    /// A container to run the scripts in, on the app's image, with the backups volume, the scripts at
    /// /ops, the shims first on PATH and the passphrase mounted. <paramref name="tmpfs"/>: null for none
    /// at /work, "" for the default size, or tmpfs options such as "size=64k". <paramref name="mount"/>:
    /// how /backups is mounted: "rw", "ro" or "none".
    /// </summary>
    public async Task<IContainer> ToolAsync(string name, string? tmpfs, string mount = "rw")
    {
        var builder = new ContainerBuilder(PostgresFixture.Image)
            .WithName($"s5-drill-{id}-{name}")
            .WithNetwork(network)
            .WithEntrypoint("sleep", "infinity")
            .WithVolumeMount(sourceFiles, SourceFiles)
            .WithVolumeMount(targetFiles, TargetFiles)
            .WithEnvironment(BackupSettings.Environment)
            .WithEnvironment("PGUSER", "postgres")
            .WithEnvironment("PGPASSWORD", Superuser)
            // The test-only shims first (R2-TST-9, TST-9); the image's own directories after them.
            .WithEnvironment("PATH", "/shim:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin:/usr/lib/postgresql/18/bin");
        if (mount != "none")
            builder = builder.WithVolumeMount(backups, "/backups", mount == "ro" ? AccessMode.ReadOnly : AccessMode.ReadWrite);
        if (tmpfs is not null)
            builder = builder.WithCreateParameterModifier(p => p.HostConfig.Tmpfs = new Dictionary<string, string> { ["/work"] = tmpfs });
        var container = builder.Build();
        owned.Add(container);
        await container.StartAsync(Ct);

        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "backup")))
            await container.CopyAsync(await File.ReadAllBytesAsync(file, Ct), $"/ops/{Path.GetFileName(file)}", ct: Ct);
        const UnixFileModes Executable = UnixFileModes.UserRead | UnixFileModes.UserWrite | UnixFileModes.UserExecute;
        await container.CopyAsync(Encoding.ASCII.GetBytes(Lf(PgDumpShim)), "/shim/pg_dump", fileMode: Executable, ct: Ct);
        await container.CopyAsync(Encoding.ASCII.GetBytes(Lf(GpgShim)), "/shim/gpg", fileMode: Executable, ct: Ct);
        var phrase = Encoding.ASCII.GetBytes(Passphrase);
        await container.CopyAsync(phrase, "/run/passphrase", ct: Ct);
        await container.CopyAsync(phrase, "/drill/passphrase", ct: Ct);
        await ShOk(container, "mkdir -p /work /gpglog; touch /gpglog/calls");
        return container;
    }

    /// <summary>
    /// TST-9: every gpg call's arguments and environment, recorded as it is made. Polling ps would be a
    /// race. Kept outside /work, which the scripts empty.
    /// </summary>
    const string GpgShim = """
        #!/bin/bash
        # Each argument as itself, one to a line: %q would escape a phrase's spaces and hide it.
        { echo gpg; printf '  arg %s\n' "$@"; env | sort | sed 's/^/  env /'; } >>/gpglog/calls
        exec /usr/bin/gpg "$@"
        """;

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
    /// A row in every table the app has; the owner and the passkey are the enrolment's. The app never writes some of them (identity_user_claim,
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
        INSERT INTO identity_user_claim (user_id, claim_type, claim_value) SELECT u.id, 't' || g, '' FROM identity_user u, generate_series(1, 3) g;
        INSERT INTO identity_user_login SELECT 'p', 'k' || g, CASE g WHEN 1 THEN NULL ELSE '' END, id FROM identity_user, generate_series(1, 2) g;
        INSERT INTO identity_user_token SELECT id, 'p', 'n', 'v' FROM identity_user;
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

    /// <summary>A fresh, empty target with an empty key volume, removed with the fixture if the test does not dispose it first.</summary>
    public async Task<Target> StartTargetAsync()
    {
        var alias = $"target{Interlocked.Increment(ref targets)}";
        var container = Server(alias, target: true);
        owned.Add(container);
        await container.StartAsync(Ct);
        await EmptyTargetFilesAsync();
        return new Target(this, container, alias);
    }

    Target? refusalTarget, checkTarget;

    /// <summary>
    /// One target shared by the tests whose restore is refused before anything is written. Each asserts
    /// it pristine after, so one that wrote would fail there and not in the next test.
    /// </summary>
    public async Task<Target> RefusalTargetAsync()
    {
        await EmptyTargetFilesAsync();
        return refusalTarget ??= await StartTargetAsync();
    }

    /// <summary>One target shared by the forgeries that fail at step 6. Each run's step 3 drops the last one's working database.</summary>
    public async Task<Target> CheckTargetAsync()
    {
        await EmptyTargetFilesAsync();
        return checkTarget ??= await StartTargetAsync();
    }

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
        RunOnAsync(tool, host, script, args, environment);

    public async Task<ExecResult> RunOnAsync(IContainer on, string host, string script, string[] args, params string[] environment)
    {
        var backup = script.EndsWith("backup.sh");
        if (backup)
            await PaceAsync();
        var run = await on.ExecAsync(["env", $"PGHOST={host}", $"BACKUP_FILES_ROOT={(backup ? SourceFiles : TargetFiles)}", .. environment, "bash", script.StartsWith('/') ? script : $"/ops/{script}", .. args], Ct);
        if (backup)
            lastBackup = DateTime.UtcNow;
        Outputs.Enqueue(Output(run));
        return run;
    }

    DateTime lastBackup;

    /// <summary>
    /// A backup's name is stamped to the second, and the script refuses a name that exists. Starting
    /// each a second after the last one ended gives it a later stamp (EXECUTED: CI's runner made two
    /// in one second, 2026-12-20).
    /// </summary>
    async Task PaceAsync()
    {
        var wait = lastBackup.AddSeconds(1.05) - DateTime.UtcNow;
        if (wait > TimeSpan.Zero)
            await Task.Delay(wait, Ct);
    }

    /// <summary>The backup script against the source, or another of its databases. Returns the file's name.</summary>
    public async Task<string> BackupAsync(string database = PostgresFixture.Database, string script = "backup.sh", params string[] environment)
    {
        var run = await RunAsync("source", script, [], [$"BACKUP_DATABASE={database}", .. environment]);
        Assert.True(run.ExitCode == 0, Output(run));
        return WrittenFile(run);
    }

    public static string WrittenFile(ExecResult run) =>
        run.Stdout.Split('\n').Single(l => l.StartsWith("backup: wrote "))["backup: wrote ".Length..].Trim();

    /// <summary>A shell command in the tool container, under the scripts' own strictness.</summary>
    public Task<ExecResult> Sh(string command) => Sh(tool, command);

    public Task<ExecResult> Sh(IContainer on, string command) => on.ExecAsync(["bash", "-c", "set -euo pipefail; " + Lf(command)], Ct);

    /// <summary>
    /// A raw string in this file has the checkout's line endings, CRLF on Windows with autocrlf, and
    /// bash reads a carriage return as part of the word before it.
    /// </summary>
    static string Lf(string text) => text.Replace("\r\n", "\n");

    public Task<string> ShOk(string command) => ShOk(tool, command);

    public async Task<string> ShOk(IContainer on, string command)
    {
        var run = await Sh(on, command);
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
    public Task<string> MutantAsync(string file, string sedProgram) => MutantAsync(tool, file, sedProgram);

    public async Task<string> MutantAsync(IContainer on, string file, string sedProgram)
    {
        var dir = $"/mutant{Interlocked.Increment(ref mutants)}";
        await ShOk(on, $"""
            cp -r /ops {dir}
            sed -i -e {Quote(sedProgram)} {dir}/{file}
            if cmp -s /ops/{file} {dir}/{file}; then echo "the mutation did not change {file}" >&2; exit 1; fi
            """);
        return dir;
    }

    static string Quote(string text) => "'" + text.Replace("'", "'\\''") + "'";

    /// <summary>The test's own gpg, on the test's own copy of the passphrase, with the scripts' parameters.</summary>
    const string Gpg = "/usr/bin/gpg --batch --quiet --yes --pinentry-mode loopback --passphrase-file /drill/passphrase --no-symkey-cache";

    const string Encrypt = Gpg + " --symmetric --s2k-mode 3 --s2k-digest-algo SHA512 --s2k-count 65011712 --s2k-cipher-algo AES256 --cipher-algo AES256 --compress-algo none";

    /// <summary>Shell that unpacks a backup's archive into the directory in $d.</summary>
    public static string Unpack(string file) => $"""{Gpg} --decrypt /backups/{file} | tar -x -C "$d" """;

    public Task<string> ManifestOfAsync(string file) => ShOk($"""
        d=$(mktemp -d /work/manifest.XXXXXX); {Unpack(file)}; cat "$d/manifest"; rm -rf "$d"
        """);

    /// <summary>
    /// A copy of the real backup with one thing changed (TST-8), written as <paramref name="name"/>:
    /// decrypted, <paramref name="change"/> run in a directory holding <c>manifest</c>,
    /// <c>db.dump</c> and <c>files/</c>, and encrypted again, so the change reaches the step that must catch it.
    /// </summary>
    public async Task<string> ForgeAsync(string name, string change)
    {
        await ShOk($"""
            d=$(mktemp -d /work/forge.XXXXXX); {Unpack(BackupFile)}; cd "$d"
            {change}
            tar -cf archive.tar manifest db.dump files
            {Encrypt} --output /backups/{name} archive.tar; cd /; rm -rf "$d"
            """);
        return name;
    }

    /// <summary>A copy of the real backup's encrypted file, with <paramref name="change"/> run on it as $f.</summary>
    public async Task<string> DamageAsync(string name, string change)
    {
        await ShOk($"""
            cp /backups/{BackupFile} /backups/{name}; f=/backups/{name}
            {change}
            """);
        return name;
    }

    /// <summary>Shell that flips the low bit of the byte at an offset of $f.</summary>
    public static string Flip(string offset) => $$"""
        o=$(( {{offset}} )); b=$(od -An -tu1 -j"$o" -N1 "$f" | tr -d ' ')
        printf "\x$(printf %02x $(( b ^ 1 )))" | dd of="$f" bs=1 seek="$o" conv=notrunc status=none
        """;

    /// <summary>Sets what /run/passphrase holds, or removes it (null). <see cref="ResetPassphraseAsync"/> puts the canary back.</summary>
    public Task SetPassphraseAsync(byte[]? content) => SetPassphraseAsync(tool, content);

    public async Task SetPassphraseAsync(IContainer on, byte[]? content)
    {
        await ShOk(on, "rm -rf /run/passphrase");
        if (content is not null)
            await on.CopyAsync(content, "/run/passphrase", ct: Ct);
    }

    public Task ResetPassphraseAsync() => SetPassphraseAsync(Encoding.ASCII.GetBytes(Passphrase));

    /// <summary>`docker diff` of a container: what its writable layer holds, sorted. A tmpfs and a volume are not in it.</summary>
    public static async Task<List<string>> DockerDiffAsync(IContainer container)
    {
        using var process = Process.Start(new ProcessStartInfo("docker", ["diff", container.Id]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var output = await process.StandardOutput.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        Assert.True(process.ExitCode == 0, await process.StandardError.ReadToEndAsync(Ct));
        return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// A copy of the source's database on the source server, restored from the real backup's dump with
    /// the owner's grants, for a test to change and back up again, or to dump and pack.
    /// </summary>
    public async Task<string> CopyOfSourceAsync(string name)
    {
        await ShOk($"""
            d=$(mktemp -d /work/copy.XXXXXX); {Unpack(BackupFile)}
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
        foreach (var directory in directories)
            Directory.Delete(directory, recursive: true);
    }
}
