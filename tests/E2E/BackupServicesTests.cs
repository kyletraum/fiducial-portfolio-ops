using System.Diagnostics;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.Hosting;
using Portfolio.AppHost;
using YamlDotNet.RepresentationModel;

namespace Portfolio.E2E;

/// <summary>
/// The compose file this repository's AppHost publishes, written in process to a temporary folder: no
/// Aspire CLI, no Docker, and never the developer's aspire-output/ (R2-TST-4, EXECUTED).
/// </summary>
public sealed class PublishedComposeFile : IAsyncLifetime
{
    public string Directory { get; } = System.IO.Directory.CreateTempSubdirectory("s5-compose-").FullName;
    public string ComposePath => Path.Combine(Directory, "docker-compose.yaml");
    public string Text { get; private set; } = null!;
    public YamlMappingNode Root { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await PublishAsync(Directory);
        Text = await File.ReadAllTextAsync(ComposePath);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(Text));
        Root = (YamlMappingNode)yaml.Documents[0].RootNode;
    }

    public static async Task PublishAsync(string directory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.AppHost>(
            ["--operation", "publish", "--step", "publish", "--output-path", directory], timeout.Token);
        // Set, so nothing generated here can be written to the developer's user secrets (AppFixture).
        foreach (var parameter in new[] { "postgres-password", "api-db-password", "reporting-db-password", "setup-code" })
            builder.Configuration[$"Parameters:{parameter}"] = Guid.NewGuid().ToString("N");
        await using var app = await builder.BuildAsync(timeout.Token);
        await app.RunAsync(timeout.Token);
    }

    public ValueTask DisposeAsync()
    {
        System.IO.Directory.Delete(Directory, recursive: true);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// slice-05.md, "Where the commands live": the two services as published (first test), and as Compose
/// runs them, once (second; S5-10). Both run in CI. The second starts postgres and the two commands
/// alone, so it needs neither the Migrator's image nor the Api's.
/// </summary>
public class BackupServicesTests(PublishedComposeFile published) : IClassFixture<PublishedComposeFile>
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static readonly string[] Commands = ["backup", "restore"];

    static YamlMappingNode Map(YamlNode node, string key) => (YamlMappingNode)node[key];
    static List<string> Items(YamlNode node, string key) => [.. ((YamlSequenceNode)node[key]).Select(n => n.ToString())];
    static List<string> Keys(YamlMappingNode node) => [.. node.Children.Keys.Select(k => k.ToString())];

    [Fact]
    public void The_two_commands_are_published_as_the_scripts_need_them()
    {
        var services = Map(published.Root, "services");
        var configs = Map(published.Root, "configs");
        var postgresImage = services["postgres"]["image"].ToString();
        Assert.EndsWith($"@sha256:{PostgresImage.Sha256}", postgresImage);

        foreach (var name in Commands)
        {
            var service = Map(services, name);
            Assert.EndsWith($"{PostgresImage.Repository}@sha256:{PostgresImage.Sha256}", service["image"].ToString());
            Assert.Equal(["bash", $"/ops/{name}.sh"], Items(service, "entrypoint"));
            Assert.Equal(["ops"], Items(service, "profiles"));
            Assert.Equal(["/work:size=64m,mode=0700"], Items(service, "tmpfs"));
            Assert.Equal(["postgres"], Keys(Map(service, "depends_on")));
            Assert.Equal("service_healthy", service["depends_on"]["postgres"]["condition"].ToString());
            foreach (var absent in new[] { "restart", "command", "ports" })
                Assert.DoesNotContain(absent, Keys(service));

            // The key ring and nothing else: no host path is declared (SRC-3).
            var mount = Assert.Single((YamlSequenceNode)service["volumes"]);
            Assert.Equal("volume", mount["type"].ToString());
            Assert.Equal(BackupSettings.KeysVolume, mount["source"].ToString());
            Assert.Equal(BackupSettings.FilesRoot, mount["target"].ToString());
            Assert.Equal(name == "backup" ? "true" : "false", mount["read_only"].ToString());

            var environment = Map(service, "environment").Children.ToDictionary(e => e.Key.ToString(), e => e.Value.ToString());
            var expected = new Dictionary<string, string>(BackupSettings.Environment)
            {
                ["PGHOST"] = "postgres", ["PGPORT"] = "5432", ["PGUSER"] = "postgres", ["PGPASSWORD"] = "${POSTGRES_PASSWORD}",
            };
            Assert.Equal(expected.OrderBy(e => e.Key, StringComparer.Ordinal), environment.OrderBy(e => e.Key, StringComparer.Ordinal));

            // The scripts, whole: configs from a file beside the compose file, the committed bytes.
            var files = ((YamlSequenceNode)service["configs"]).ToDictionary(c => c["target"].ToString(), c => c["source"].ToString());
            Assert.Equal(BackupSettings.Scripts.Select(s => $"/ops/{s}").Order(), files.Keys.Order());
            foreach (var (target, source) in files)
            {
                var config = Map(configs, source);
                Assert.Equal(["file"], Keys(config));
                Assert.Equal(
                    File.ReadAllText(Path.Combine(RepositoryRoot(), "deploy", "backup", Path.GetFileName(target))),
                    File.ReadAllText(Path.Combine(published.Directory, config["file"].ToString())));
            }
        }
        Assert.DoesNotContain("BINDMOUNT", published.Text);
    }

    /// <summary>
    /// Every deploy but the first publishes over the last one's files, and the publisher copies the
    /// scripts without overwriting (EXECUTED 2026-12-21, by hand on a throwaway stack: the second
    /// `aspire deploy` failed). The scripts must also be the new ones, and a neighbour's file kept.
    /// </summary>
    [Fact]
    public async Task A_second_publish_into_the_same_folder_replaces_the_scripts()
    {
        var folder = Directory.CreateTempSubdirectory("s5-republish-");
        try
        {
            foreach (var name in Commands)
            {
                Directory.CreateDirectory(Path.Combine(folder.FullName, name));
                foreach (var script in BackupSettings.Scripts)
                    await File.WriteAllTextAsync(Path.Combine(folder.FullName, name, script), "an earlier deploy's", Ct);
                await File.WriteAllTextAsync(Path.Combine(folder.FullName, name, "not-ours.txt"), "kept", Ct);
            }

            await PublishedComposeFile.PublishAsync(folder.FullName);

            foreach (var name in Commands)
            {
                foreach (var script in BackupSettings.Scripts)
                    Assert.Equal(
                        await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "deploy", "backup", script), Ct),
                        await File.ReadAllTextAsync(Path.Combine(folder.FullName, name, script), Ct));
                Assert.Equal("kept", await File.ReadAllTextAsync(Path.Combine(folder.FullName, name, "not-ours.txt"), Ct));
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "Portfolio.slnx")))
            directory = directory.Parent;
        return directory.FullName;
    }

    /// <summary>
    /// S5-10: one backup and one restore under Compose, on the published file, over a small seed the
    /// scripts can read. Then a second backup of what was restored, whose manifest must be the first's.
    /// The restored stack has a new superuser password, as a new machine's .env would.
    /// </summary>
    [Fact]
    public async Task Compose_runs_a_backup_and_a_restore_of_it()
    {
        // S-25b: a fixed name would escape the project's scope, and mount the developer's own volume.
        Assert.DoesNotContain("name", Keys(published.Root));
        foreach (var (name, volume) in Map(published.Root, "volumes").Children)
            Assert.DoesNotContain("name", Keys((YamlMappingNode)volume));

        var stack = new Stack(published.ComposePath);
        try
        {
            // `up` with no service named would start these; neither command is among them (G5-6).
            Assert.Equal(["api", "migrator", "postgres"], Lines(await stack.OkAsync("config", "--services")).Order());

            await stack.OkAsync("up", "-d", "--wait", "postgres");
            await stack.OkAsync("exec", "-T", "-e", $"PGPASSWORD={stack.Superuser}", "postgres", "psql", "-U", "postgres", "-qc", "CREATE DATABASE portfolio_dev");
            await stack.OkAsync("exec", "-T", "-e", $"PGPASSWORD={stack.Superuser}", "postgres", "psql", "-U", "postgres", "-d", "portfolio_dev", "-qc", """
                CREATE TABLE "__EFMigrationsHistory" (migration_id text PRIMARY KEY);
                INSERT INTO "__EFMigrationsHistory" VALUES ('20260101000000_Seed');
                CREATE TABLE identity_user (id text PRIMARY KEY);
                INSERT INTO identity_user VALUES ('u1');
                """);
            await stack.OkAsync("run", "--rm", "-T", "--entrypoint", "bash", "restore", "-c",
                "mkdir /files/keys && echo '<key/>' > /files/keys/key-1.xml && echo half > /files/keys/key-2.xml.tmp");

            var file = await BackupAsync(stack);
            var manifest = await ManifestAsync(stack, file);
            Assert.Contains("table public.identity_user 1 ", manifest);
            Assert.Contains("file key-1.xml", Lines(manifest));
            Assert.DoesNotContain("key-2", manifest);

            await stack.OkAsync("down", "-v");
            stack.NewSuperuser();
            var restored = await stack.OkAsync(["run", "--rm", "-T", .. stack.HostPaths, "restore", file]);
            Assert.Contains("restore: step 8 rename", restored);

            // What the first command started, with no Migrator among it (S5-2).
            Assert.Equal(["postgres"], Lines(await stack.OkAsync("ps", "-a", "--services")));
            Assert.Equal(["750 1654:1654 /files", "755 1654:1654 /files/keys", "600 1654:1654 /files/keys/key-1.xml"],
                Lines(await stack.OkAsync("run", "--rm", "-T", "--entrypoint", "bash", "backup", "-c", "stat -c '%a %u:%g %n' /files /files/keys /files/keys/*")));
            Assert.Equal(WithoutTime(manifest), WithoutTime(await ManifestAsync(stack, await BackupAsync(stack))));
        }
        finally
        {
            await stack.DisposeAsync();
        }
    }

    static async Task<string> BackupAsync(Stack stack)
    {
        var output = await stack.OkAsync(["run", "--rm", "-T", .. stack.Owner, .. stack.HostPaths, "backup"]);
        var file = Lines(output).Single(l => l.StartsWith("backup: wrote ", StringComparison.Ordinal))["backup: wrote ".Length..];
        // From the host, as the operator: on Linux this opens only if BACKUP_OWNER was honoured.
        await using var opened = File.OpenRead(Path.Combine(stack.Backups, file));
        return file;
    }

    static Task<string> ManifestAsync(Stack stack, string file) => stack.OkAsync(["run", "--rm", "-T", .. stack.HostPaths, "--entrypoint", "bash", "backup", "-c",
        $"set -euo pipefail; export GNUPGHOME=/work; gpg --batch --quiet --pinentry-mode loopback --passphrase-file /run/passphrase --decrypt /backups/{file} | tar -xO manifest"]);

    static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    static List<string> WithoutTime(string manifest) => [.. Lines(manifest).Where(l => !l.StartsWith("time ", StringComparison.Ordinal))];

    /// <summary>The published stack under this test's own project name, which scopes its volumes, removed with them.</summary>
    sealed class Stack : IAsyncDisposable
    {
        readonly string project = $"s5-compose-{Guid.NewGuid().ToString("N")[..8]}";
        readonly string compose;
        readonly DirectoryInfo host = Directory.CreateTempSubdirectory("s5-compose-host-");

        public string Superuser { get; private set; } = Guid.NewGuid().ToString("N");
        public string Backups => Path.Combine(host.FullName, "backups");
        public string[] HostPaths => ["-v", $"{Backups}:/backups", "-v", $"{Path.Combine(host.FullName, "passphrase")}:/run/passphrase:ro"];
        public string[] Owner { get; }

        public Stack(string compose)
        {
            this.compose = compose;
            Directory.CreateDirectory(Backups);
            File.WriteAllText(Path.Combine(host.FullName, "passphrase"), "six invented words for this test\n");
            Owner = OperatingSystem.IsWindows() ? [] : ["-e", $"BACKUP_OWNER={Id("-u")}:{Id("-g")}"];
        }

        public void NewSuperuser() => Superuser = Guid.NewGuid().ToString("N");

        static string Id(string which)
        {
            using var process = Process.Start(new ProcessStartInfo("id", [which]) { RedirectStandardOutput = true })!;
            return process.StandardOutput.ReadToEnd().Trim();
        }

        /// <summary>A compose command that must succeed. Returns its standard output.</summary>
        public async Task<string> OkAsync(params string[] args)
        {
            var (exit, stdout, stderr) = await RunAsync(args, Ct);
            Assert.True(exit == 0, $"docker compose {string.Join(' ', args)}: exit {exit}{Environment.NewLine}{stdout}{stderr}");
            return stdout;
        }

        async Task<(int, string, string)> RunAsync(string[] args, CancellationToken ct)
        {
            var start = new ProcessStartInfo("docker", ["compose", "-p", project, "-f", compose, .. args])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
            };
            // The file's variables. The images and ports of services this never starts are placeholders.
            foreach (var (key, value) in new Dictionary<string, string>
            {
                ["POSTGRES_PASSWORD"] = Superuser, ["API_DB_PASSWORD"] = "unused", ["REPORTING_DB_PASSWORD"] = "unused",
                ["SETUP_CODE"] = "unused", ["API_IMAGE"] = "unused", ["MIGRATOR_IMAGE"] = "unused", ["API_PORT"] = "8080",
            })
                start.Environment[key] = value;
            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            var (stdout, stderr) = (process.StandardOutput.ReadToEndAsync(ct), process.StandardError.ReadToEndAsync(ct));
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, await stdout, await stderr);
        }

        /// <summary>On failure too, and when the test is cancelled.</summary>
        public async ValueTask DisposeAsync()
        {
            await RunAsync(["--profile", "ops", "down", "-v", "--remove-orphans"], CancellationToken.None);
            host.Delete(recursive: true);
        }
    }

    /// <summary>
    /// 2026-12-22 (Kyle): the deployed instance is named so, in its volumes and on its sign-in page,
    /// apart from the run instance's portfolio-dev-run-pgdata.
    /// </summary>
    [Fact]
    public void The_published_stack_is_named_the_deployed_instance()
    {
        var services = Map(published.Root, "services");
        Assert.Equal("DEV (deployed)", services["api"]["environment"]["Portfolio__EnvironmentLabel"].ToString());
        var volumes = Keys(Map(published.Root, "volumes"));
        Assert.Contains("portfolio-dev-deployed-pgdata", volumes);
        Assert.Contains("portfolio-dev-deployed-keys", volumes);
        Assert.DoesNotContain(volumes, v => v.Contains("run", StringComparison.Ordinal));
    }
}
