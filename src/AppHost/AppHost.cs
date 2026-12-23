// The app model. Postgres -> Migrator (one-shot) -> Api -> web.
// Spike C: the Migrator exits, and the Api waits for it to exit 0.
// Spike B: the browser calls a relative /api; Vite proxies it under `aspire run`,
// and at publish the built web app is served by the Api from wwwroot.
using Aspire.Hosting.Docker.Resources.ServiceNodes;
using Aspire.Hosting.Docker.Resources.ServiceNodes.Swarm;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.DependencyInjection;
using Portfolio.AppHost;

var builder = DistributedApplication.CreateBuilder(args);

// Step 7: publish target is Docker Compose. No dashboard in the published stack: it would be
// emitted with no host IP (every interface) and restart: always, listed in no document.
builder.AddDockerComposeEnvironment("compose")
    .WithDashboard(false);

// Slice 05 step 1 (SRC-10): pinned by digest, the same constant the tests' containers use.
var postgres = builder.AddPostgres("postgres")
    .WithImage(PostgresImage.Repository, PostgresImage.Tag)
    .WithImageSHA256(PostgresImage.Sha256);

// S-25b: the named volume is OPT-IN in run mode. DistributedApplicationTestingBuilder randomises
// ports and nothing else, so an unconditional WithDataVolume would mount the developer's real
// data into every test run. `aspire run` sets Postgres:DataVolume from the launch profile (which
// it always applies - Spike A); the test builder leaves it unset, and tests/E2E asserts that.
// PUBLISH always gets one: a deployed database must outlive its container.
// Named explicitly; `_dev`, not a bare `portfolio`: a PRD name must never be a substring of the
// DEV one (environments.md banner). Both instances are DEV (invented data); the second word says
// which: `run` (launchSettings.json, under `aspire run` and F5) or `deployed` (here). Named so
// on 2026-12-22, by Kyle; until then both were portfolio-dev-pgdata.
var volume = builder.Configuration["Postgres:DataVolume"] is { Length: > 0 } configured ? configured
    : builder.ExecutionContext.IsPublishMode ? "portfolio-dev-deployed-pgdata"
    : null;
if (volume is not null)
    postgres.WithDataVolume(volume);

postgres.PublishAsDockerComposeService((_, service) =>
{
    // The publisher writes no healthcheck, and degrades every WaitFor to service_started
    // (its service_healthy branch is commented out). Without this the Migrator can connect
    // before Postgres accepts connections.
    service.Healthcheck = new()
    {
        Test = ["CMD-SHELL", "pg_isready -U postgres"],
        Interval = "5s",
        Timeout = "3s",
        Retries = 10,
        StartPeriod = "10s",
    };
    service.Restart = "unless-stopped";
    service.Deploy = MemoryLimit("256M");
});

var db = postgres.AddDatabase("portfolio", databaseName: BackupSettings.Environment["BACKUP_DATABASE"]);

// Slice 04 step 1a: the passwords of the API's and the reporting login, which the Migrator sets on
// every run. persist: true, unlike the setup code: without it a fresh value is generated on every
// `aspire run` while the volume keeps the old one (SRC-7). `aspire deploy` keeps them in its
// deployment state, as it keeps postgres-password (G-26). No specials: DatabaseLogins refuses
// anything but ASCII letters and digits, for which SASLprep changes nothing.
var apiLogin = builder.AddParameter("api-db-password",
    new GenerateParameterDefault { MinLength = 22, Special = false }, secret: true, persist: true);
var reportingLogin = builder.AddParameter("reporting-db-password",
    new GenerateParameterDefault { MinLength = 22, Special = false }, secret: true, persist: true);

var migrator = builder.AddDotnetProject("migrator", "../Migrator/Migrator.csproj")
    .WithReference(db)
    .WithEnvironment("DatabaseLogins__ApiPassword", apiLogin)
    .WithEnvironment("DatabaseLogins__ReportingPassword", reportingLogin)
    .WaitFor(db)
    .PublishAsDockerComposeService((_, service) =>
        // Overwrite the service_started entry the publisher wrote. No restart policy: this is
        // a one-shot, and the Api waits for it to EXIT (service_completed_successfully).
        service.DependsOn["postgres"] = new() { Condition = "service_healthy" });

// Slice 03 step 1 (D2): the first-run setup code, a secret parameter the AppHost generates.
// 29 characters from Aspire's lower-case alphabet, which already leaves out i, l and o: about
// 131 bits, and nothing to misread (gate GT-W, from aspire@v13.6.1 src/Shared/PasswordGenerator.cs).
// Not persisted: under `aspire run` a fresh code is generated on every start, and `aspire deploy`
// writes the resolved value to .env.<environment>. The Api accepts it only while no user exists,
// and refuses any code already spent (used_setup_code), so a stale value cannot enrol anyone.
var setupCode = builder.AddParameter("setup-code",
    new GenerateParameterDefault { MinLength = 29, Lower = true, Upper = false, Numeric = false, Special = false },
    secret: true);

// Slice 04 step 1b (C4-5): the Api connects as its own login, which owns nothing. Not
// WithReference(db): that hands the Api the superuser's password, in the connection string and
// as separate variables (SRC-6). Built the way Aspire builds the server's own string
// (PostgresServerResource.ConnectionString, v13.6.4), over the same endpoint; it survives publish
// as the compose service's host and port, with the password as ${API_DB_PASSWORD}. The Migrator
// has made the login and set its password by the time the Api starts (WaitForCompletion below).
var apiConnection = ReferenceExpression.Create(
    $"Host={postgres.Resource.PrimaryEndpoint.Property(EndpointProperty.Host)};Port={postgres.Resource.PrimaryEndpoint.Property(EndpointProperty.Port)};Database={db.Resource.DatabaseName};Username=portfolio_api;Password={apiLogin}");

// Slice 04 step 3: the report runner's own login, on the same endpoint. The Api holds both strings;
// the reporting one reaches only the keyed data source the runner uses (SRC-8).
var reportingConnection = ReferenceExpression.Create(
    $"Host={postgres.Resource.PrimaryEndpoint.Property(EndpointProperty.Host)};Port={postgres.Resource.PrimaryEndpoint.Property(EndpointProperty.Port)};Database={db.Resource.DatabaseName};Username=portfolio_reporting;Password={reportingLogin}");

var api = builder.AddDotnetProject("api", "../Api/Api.csproj")
    .WithEnvironment("ConnectionStrings__portfolio", apiConnection)
    .WithEnvironment("ConnectionStrings__reporting", reportingConnection)
    .WithEnvironment("Enrolment__SetupCode", setupCode)
    // The sign-in page names the instance, so a passkey picker's `localhost` is never the only clue.
    .WithEnvironment("Portfolio__EnvironmentLabel", builder.ExecutionContext.IsPublishMode ? "DEV (deployed)" : "DEV (run)")
    // Slice 03 step 7 (C3-9): Aspire's publish default trusts X-Forwarded-For and -Proto from any
    // client, so every caller would choose its own address and scheme. There is no proxy to trust.
    .DisableForwardedHeaders()
    .WaitForCompletion(migrator)
    .WithHttpHealthCheck("/health")
    .WithExternalHttpEndpoints()
    .PublishAsDockerComposeService((_, service) =>
    {
        // DoD 3: the Api on LOOPBACK. The publisher writes a bare "${API_PORT}" (no host IP,
        // so Docker binds every interface), and a compose override cannot remove it - `ports`
        // appends. Kestrel still binds 0.0.0.0 inside the container (ASPNETCORE_HTTP_PORTS);
        // loopback is purely a property of this publish string.
        service.Ports = service.Ports.Select(p => $"127.0.0.1:{p}:{p}").ToList();
        service.Restart = "unless-stopped";
        service.Deploy = MemoryLimit("512M");
    });

var web = builder.AddViteApp("web", "../../web")
    .WithReference(api)
    .WaitFor(api);

api.PublishWithContainerFiles(web, "wwwroot");

// Slice 03 step 7 (D3, C3-11): the data-protection key ring, the root of trust for every cookie and
// token, outlives the container. Declared as a mount annotation, so the compose file declares the
// volume too (a volume added only in the compose callback is never declared: SRC-7). Mounted AT
// /home/app, which the image's `app` user (UID 1654) owns: Docker initialises an empty named
// volume from the mount point's own ownership, where a fresh path would be root's and unwritable.
// Under `aspire run` the Api is a process, and keeps its keys in the user profile.
if (builder.ExecutionContext.IsPublishMode)
{
    api.WithAnnotation(new ContainerMountAnnotation(BackupSettings.KeysVolume, "/home/app", ContainerMountType.Volume, isReadOnly: false));
    api.WithEnvironment("DataProtection__KeyPath", $"/home/app/{BackupSettings.KeysDirectory}");
}

// Slice 03 step 2: the origins the Api's passkey check accepts (C3-23). Under `aspire run` the page
// is the Vite dev server's, on a port Aspire allocates; published, the Api serves the page itself,
// on the port the compose file publishes on loopback (SRC-12).
if (builder.ExecutionContext.IsPublishMode)
    api.WithEnvironment("Auth__AllowedOrigins", ReferenceExpression.Create($"http://localhost:{api.GetEndpoint("http").Property(EndpointProperty.Port)}"));
else
    api.WithEnvironment("Auth__AllowedOrigins", web.GetEndpoint("http"));

// Slice 05 step 3 (S5-2): the backup and the restore, one-shot services of the published stack, run
// by `docker compose run --rm`. A backup reads the key ring; a restore writes it.
if (builder.ExecutionContext.IsPublishMode)
{
    AddBackupCommand("backup", keysReadOnly: true);
    AddBackupCommand("restore", keysReadOnly: false);

    // The publisher copies a SourcePath file without overwriting, so the second `aspire deploy` into
    // aspire-output/ failed on the first one's copies (EXECUTED 2026-12-21, slice 05 step 4). Remove
    // those, by name, just before it writes them again.
#pragma warning disable ASPIREPIPELINES001, ASPIREPIPELINES004 // the pipeline's API is marked experimental
    builder.Pipeline.AddStep("remove-published-backup-scripts", context =>
    {
        var output = context.Services.GetRequiredService<IPipelineOutputService>().GetOutputDirectory();
        foreach (var command in new[] { "backup", "restore" })
            foreach (var script in BackupSettings.Scripts)
                if (Path.Combine(output, command, script) is var copy && File.Exists(copy))
                    File.Delete(copy);
        return Task.CompletedTask;
    }, requiredBy: "publish-compose");
#pragma warning restore ASPIREPIPELINES001, ASPIREPIPELINES004
}

builder.Build().Run();

// The two host paths, /backups and /run/passphrase, are NOT declared here: a declared bind mount
// publishes as an empty variable, and Compose then mounts aspire-output/, beside .env (SRC-3). They
// are given with -v when the command runs, and the scripts refuse without them.
void AddBackupCommand(string name, bool keysReadOnly)
{
    var command = builder.AddContainer(name, PostgresImage.Repository, PostgresImage.Tag)
        .WithImageSHA256(PostgresImage.Sha256)
        .WithEnvironment("PGHOST", postgres.Resource.PrimaryEndpoint.Property(EndpointProperty.Host))
        .WithEnvironment("PGPORT", postgres.Resource.PrimaryEndpoint.Property(EndpointProperty.Port))
        .WithEnvironment("PGUSER", "postgres")
        // The superuser's, as the Migrator holds it: a restore creates a database.
        .WithEnvironment("PGPASSWORD", postgres.Resource.PasswordParameter)
        .WithVolume(BackupSettings.KeysVolume, BackupSettings.FilesRoot, keysReadOnly)
        // SourcePath is the one form that publishes the scripts whole: a source directory publishes an
        // empty bind mount, and inline Contents have every $VAR replaced by Compose (R2-TST-3, EXECUTED).
        .WithContainerFiles(BackupSettings.ScriptsDirectory, BackupSettings.Scripts.Select(file => new ContainerFile
        {
            Name = file,
            SourcePath = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "../../deploy/backup", file)),
        }))
        .WaitFor(postgres)
        .PublishAsDockerComposeService((_, service) =>
        {
            // A profile, so neither `up` nor `aspire deploy` ever starts it (G5-6).
            service.Profiles = ["ops"];
            // The script is in the entrypoint, so `run --rm restore <file>` appends its argument. bash
            // by name: Compose ignores a config's mode, and the image's own entrypoint starts a second
            // server when its first argument begins with "-" (SRC-4).
            service.Entrypoint = ["bash", $"{BackupSettings.ScriptsDirectory}/{name}.sh"];
            service.Tmpfs = [$"{BackupSettings.WorkDirectory}:size={BackupSettings.WorkSize},mode=0700"];
            service.DependsOn["postgres"] = new() { Condition = "service_healthy" };
        });
    foreach (var (key, value) in BackupSettings.Environment)
        command.WithEnvironment(key, value);
}

// S-34, deferred by slice 01 to "the first slice that runs an ingest batch" - without limits a
// mis-sized ingest batch takes the host down. Measured 2026-10-18 on the published stack with no
// limit, a 10,000-row import, the same file again, every row restated and the widest net-worth
// query: peaks (cgroup memory.peak) api 234.5 MiB, postgres 126.3 MiB. The limits are about twice
// that. The api's unconstrained peak overstates its need - .NET grows its heap into whatever is
// free, and under a limit caps it at 75% - and the same load was re-run under these limits and
// passed (slice-02.md step 7). Revisit when the import limit or the row limit changes.
static Deploy MemoryLimit(string memory) => new() { Resources = new() { Limits = new() { Memory = memory } } };
