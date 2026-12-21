using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Portfolio.Api;

namespace Portfolio.Integration;

/// <summary>
/// slice-05.md, "The drill", build step 3: what the two commands refuse about their mounts, the key
/// ring, and the sessions it carries.
/// </summary>
public partial class BackupDrillTests
{
    // ---------------------------------------------------------------- the mounts

    static void AssertRefusedAtStart(DotNet.Testcontainers.Containers.ExecResult run, string message)
    {
        Assert.True(run.ExitCode == 2, BackupDrill.Output(run));
        Assert.Contains($"REFUSED at step start: {message}", run.Stderr);
        Assert.DoesNotContain(": step 1", run.Stdout);
    }

    /// <summary>SRC-3: with no -v, a backup would be written into a container that is then removed.</summary>
    [Fact]
    public async Task Both_scripts_refuse_a_backups_directory_that_is_not_mounted()
    {
        var unmounted = await drill.ToolAsync("unmounted", tmpfs: "", mount: "none");
        await drill.ShOk(unmounted, "mkdir -p /backups");

        AssertRefusedAtStart(await drill.RunOnAsync(unmounted, "source", "backup.sh", []), "/backups is not a mount");
        AssertRefusedAtStart(await drill.RunOnAsync(unmounted, "source", "restore.sh", [drill.BackupFile]), "/backups is not a mount");
        Assert.Equal("", (await drill.ShOk(unmounted, "ls -A /backups")).Trim());
    }

    /// <summary>The file is a credential, so not beside a deployment's .env, and not in a repository.</summary>
    [Theory]
    [InlineData(".env")]
    [InlineData(".env.Production")]
    [InlineData("docker-compose.yaml")]
    [InlineData("compose.yml")]
    [InlineData(".git")]
    [InlineData("Portfolio.slnx")]
    public async Task Both_scripts_refuse_a_backups_directory_that_holds_a_deployment_or_a_repository(string stray)
    {
        await drill.ShOk($"touch /backups/{stray}");
        try
        {
            var files = await drill.ShOk("ls -A /backups");

            AssertRefusedAtStart(await drill.RunAsync("source", "backup.sh", []), $"/backups holds {stray}, so it is a deployment's directory or a repository's");
            AssertRefusedAtStart(await drill.RunAsync("source", "restore.sh", [drill.BackupFile]), $"/backups holds {stray}, so it is a deployment's directory or a repository's");

            Assert.Equal(files, await drill.ShOk("ls -A /backups"));
        }
        finally
        {
            await drill.ShOk($"rm /backups/{stray}");
        }
    }

    [Fact]
    public async Task Backup_refuses_a_backups_directory_it_cannot_write_to()
    {
        var readOnly = await drill.ToolAsync("read-only", tmpfs: "", mount: "ro");

        AssertRefusedAtStart(await drill.RunOnAsync(readOnly, "source", "backup.sh", []), "/backups cannot be written to");
    }

    /// <summary>Without its volume a restore would write the key ring into the container, and report success.</summary>
    [Fact]
    public async Task Both_scripts_refuse_a_key_volume_that_is_not_mounted()
    {
        AssertRefusedAtStart(await drill.RunAsync("source", "backup.sh", [], "BACKUP_FILES_ROOT=/var/tmp"), "/var/tmp is not a mount");
        AssertRefusedAtStart(await drill.RunAsync("source", "restore.sh", [drill.BackupFile], "BACKUP_FILES_ROOT=/var/tmp"), "/var/tmp is not a mount");
    }

    // ---------------------------------------------------------------- the key ring

    /// <summary>Only the pattern's files are taken. A ring with none, here only a key half written, is refused.</summary>
    [Fact]
    public async Task Backup_refuses_an_empty_key_ring_and_takes_only_its_files()
    {
        await drill.ShOk($"mkdir -p {BackupDrill.SourceFiles}/empty; echo half > {BackupDrill.SourceFiles}/empty/key-half.xml.tmp");
        var files = await drill.ShOk("ls -A /backups");

        var run = await drill.RunAsync("source", "backup.sh", [], "BACKUP_FILES_DIR=empty");

        Assert.True(run.ExitCode == 2, BackupDrill.Output(run));
        Assert.Contains($"REFUSED at step 4 files: {BackupDrill.SourceFiles}/empty has no *.xml", run.Stderr);
        Assert.Equal(files, await drill.ShOk("ls -A /backups"));
        Assert.DoesNotContain("half", drill.Manifest);
    }

    /// <summary>
    /// "Only a key file": no database, and a file under keys/. Refused before the working database an
    /// earlier failure left is dropped, and the file is as it was.
    /// </summary>
    [Fact]
    public async Task A_target_with_only_a_key_file_is_refused_at_step_3()
    {
        var target = await drill.StartTargetAsync();
        await using var _ = target.Container;
        await BackupDrill.ExecuteAsync(target.ConnectionString("postgres"), "CREATE DATABASE portfolio_dev_restoring");
        await drill.ShOk($"mkdir {BackupDrill.TargetFiles}/keys; echo '<key/>' > {BackupDrill.TargetFiles}/keys/key-other.xml");
        var before = await TargetFilesAsync();

        var run = await target.RestoreAsync(drill.BackupFile);

        Assert.True(run.ExitCode == 2, BackupDrill.Output(run));
        Assert.Contains($"REFUSED at step 3 target: {BackupDrill.TargetFiles}/keys holds key-other.xml", run.Stderr);
        Assert.DoesNotContain("step 4", run.Stdout);
        Assert.Equal(before, await TargetFilesAsync());
        Assert.Equal("<key/>", (await drill.ShOk($"cat {BackupDrill.TargetFiles}/keys/key-other.xml")).Trim());
        Assert.Equal(["portfolio_dev_restoring,postgres,template0,template1"],
            await BackupDrill.QueryAsync(target.ConnectionString("postgres"), "SELECT string_agg(datname, ',' ORDER BY datname) FROM pg_database"));
    }

    /// <summary>
    /// "A key file missing from the archive" and "a restore that failed at step 7, run again": named at
    /// step 7, with nothing under the real name; then refused at step 3, for the files the failure left;
    /// and it passes once the volumes are removed. The manifest is given a name the archive lacks, not the
    /// archive a file fewer: a ring of one key would then leave nothing for step 3 to refuse.
    /// </summary>
    [Fact]
    public async Task A_missing_key_file_is_named_at_step_7_and_the_next_restore_needs_empty_volumes()
    {
        var target = await drill.StartTargetAsync();
        await using var _ = target.Container;
        var file = await drill.ForgeAsync("missing-key.tar.gpg", "echo 'file key-missing.xml' >> manifest");

        var failed = await target.RestoreAsync(file);

        Assert.True(failed.ExitCode == 1, BackupDrill.Output(failed));
        Assert.Contains("FAILED at step 7 files: the files written differ from the manifest in: key-missing.xml.", failed.Stderr);
        Assert.DoesNotContain("step 8", failed.Stdout);
        Assert.Equal(["0"], await BackupDrill.QueryAsync(target.ConnectionString("postgres"), "SELECT count(*) FROM pg_database WHERE datname = 'portfolio_dev'"));

        var again = await target.RestoreAsync(drill.BackupFile);

        Assert.True(again.ExitCode == 2, BackupDrill.Output(again));
        Assert.Contains($"REFUSED at step 3 target: {BackupDrill.TargetFiles}/keys holds ", again.Stderr);

        var emptied = await drill.StartTargetAsync();
        await using var __ = emptied.Container;
        var passed = await emptied.RestoreAsync(drill.BackupFile);
        Assert.True(passed.ExitCode == 0, BackupDrill.Output(passed));
    }

    /// <summary>"The key ring written as root": the Api, which is not root, could not read it. The round trip's owner listing sees it.</summary>
    [Fact]
    public async Task Seen_failing_a_key_ring_written_as_root_is_seen_by_the_owner_listing()
    {
        var scripts = await drill.MutantAsync("restore.sh", """/^chown -R "\$BACKUP_FILES_OWNER"/d""");
        var target = await drill.StartTargetAsync();
        await using var _ = target.Container;

        var run = await target.RestoreWithAsync(scripts, drill.BackupFile);

        Assert.True(run.ExitCode == 0, BackupDrill.Output(run));
        Assert.All(await TargetFilesAsync(), line => Assert.Contains(" 0:0 ", line));
    }

    /// <summary>S5-5: a backup taken before enrolment warns, and its restore would reopen a spent setup code.</summary>
    [Fact]
    public async Task A_backup_taken_before_enrolment_warns_and_is_refused_at_step_2()
    {
        var copy = await drill.CopyOfSourceAsync("no_owner_yet");
        await BackupDrill.ExecuteAsync(drill.ConnectionString(drill.Source, copy), "DELETE FROM identity_user");
        var backup = await drill.RunAsync("source", "backup.sh", [], $"BACKUP_DATABASE={copy}");
        Assert.True(backup.ExitCode == 0, BackupDrill.Output(backup));
        Assert.Contains("WARNING: public.identity_user is empty", backup.Stderr);
        var target = await drill.RefusalTargetAsync();
        var before = await BackupDrill.DockerDiffAsync(drill.Tool);

        var run = await target.RestoreAsync(BackupDrill.WrittenFile(backup));

        await AssertRefusedAsync(target, run, "2 manifest", "this backup has no owner", before);
    }

    // ---------------------------------------------------------------- the sessions

    static async Task<HttpStatusCode> SessionAsync(WebApplicationFactory<Program> api, string cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/session");
        request.Headers.Add("Cookie", cookie);
        using var response = await AuthFixture.Client(api, cookies: false).SendAsync(request, Ct);
        return response.StatusCode;
    }

    /// <summary>
    /// S5-5: one cookie at two times. Issued before the backup and revoked after it, the source refuses
    /// it and the restored stack accepts it: the restore brought back both the key that opens it and the
    /// stamp it carries. The passkey signs in there too. Then the row "the API given no key ring, or
    /// another stack's": the same cookie, over the same restored database, refused for that reason.
    /// </summary>
    [Fact]
    public async Task A_session_from_before_the_backup_and_the_passkey_survive_the_restore()
    {
        var target = await drill.StartTargetAsync();
        await using var _ = target.Container;
        var restore = await target.RestoreAsync(drill.BackupFile);
        Assert.True(restore.ExitCode == 0, BackupDrill.Output(restore));
        var (apiPassword, reportingPassword) = (PostgresFixture.NewPassword(), PostgresFixture.NewPassword());
        var migrator = await MigratorProcessTests.RunAsync(target.ConnectionString(), apiPassword, reportingPassword);
        Assert.True(migrator.ExitCode == 0, migrator.Output);

        Assert.Equal(HttpStatusCode.OK, await SessionAsync(drill.SourceApi, drill.SessionCookie));
        await using (var scope = drill.SourceApi.Services.CreateAsyncScope())
            Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<OwnerCommands>().RunAsync(OwnerCommands.RevokeSessions, TextWriter.Null, Ct));
        Assert.Equal(HttpStatusCode.Unauthorized, await SessionAsync(drill.SourceApi, drill.SessionCookie));

        await using (var restored = drill.Api(target.Container, apiPassword, reportingPassword, await drill.RestoredKeysAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, await SessionAsync(restored, drill.SessionCookie));
            Assert.Equal(HttpStatusCode.OK, (await Ceremony.SignInAsync(AuthFixture.Client(restored), drill.Passkey)).StatusCode);
        }

        // An empty directory first; the key this Api then makes for itself is another stack's ring.
        var others = drill.NewDirectory();
        foreach (var ring in new[] { "none", "another stack's" })
        {
            Assert.Equal(ring == "none", Directory.GetFiles(others).Length == 0);
            var logs = new LogCapture();
            await using var api = drill.Api(target.Container, apiPassword, reportingPassword, others, logs: logs);
            Assert.Equal(HttpStatusCode.Unauthorized, await SessionAsync(api, drill.SessionCookie));
            Assert.Contains(logs.Entries, e => e.Text.Contains("Unprotect ticket failed", StringComparison.Ordinal));
            await Ceremony.SignInOptionsAsync(AuthFixture.Client(api)); // protects a cookie, so a key is written
        }
    }
}
