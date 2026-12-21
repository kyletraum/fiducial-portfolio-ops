using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Containers;

namespace Portfolio.Integration;

/// <summary>
/// slice-05.md, "The drill", build step 2: the encryption, the passphrase's form and floor, the work
/// directory, the read-back, the refusals at step 1, and the canary.
/// </summary>
public partial class BackupDrillTests
{
    static readonly string[] OtherSixWords = ["wrong", "golf", "hotel", "india", "juliet", "kilo"];

    // ---------------------------------------------------------------- restore step 1

    /// <summary>
    /// TST-5, R2-TST-6: each damaged file refused at step 1, with no plaintext kept. gpg writes the whole
    /// output before it finds the damage (G5-2, EXECUTED), so this is the restore's check, not gpg's.
    /// A changed byte in the first packet looks to gpg like a wrong passphrase, and shares its message.
    /// </summary>
    public static TheoryData<string, string, string> DamagedFiles => new()
    {
        { "one-byte-short", "truncate -s -1 \"$f\"", "the file is damaged or was altered" },
        { "first-packet", BackupDrill.Flip("5"), "the passphrase is wrong, or the file was altered at its start" },
        { "mid-file", BackupDrill.Flip("$(stat -c %s \"$f\") / 2"), "the file is damaged or was altered" },
        { "last-22-bytes", BackupDrill.Flip("$(stat -c %s \"$f\") - 22"), "the file is damaged or was altered" },
        { "last-byte", BackupDrill.Flip("$(stat -c %s \"$f\") - 1"), "the file is damaged or was altered" },
    };

    [Theory]
    [MemberData(nameof(DamagedFiles))]
    public async Task A_damaged_file_is_refused_at_step_1_and_no_plaintext_is_kept(string name, string damage, string message)
    {
        var target = await drill.RefusalTargetAsync();
        await AssertPristineAsync(target);
        var file = await drill.DamageAsync($"{name}.tar.gpg", damage);
        var before = await BackupDrill.DockerDiffAsync(drill.Tool);

        var run = await target.RestoreAsync(file);

        await AssertRefusedAsync(target, run, "1 decrypt", message, before);
    }

    [Fact]
    public async Task A_wrong_passphrase_is_refused_at_step_1_with_the_first_packets_message()
    {
        var target = await drill.RefusalTargetAsync();
        await AssertPristineAsync(target);
        await drill.SetPassphraseAsync(Encoding.ASCII.GetBytes(string.Join(' ', OtherSixWords)));
        try
        {
            var before = await BackupDrill.DockerDiffAsync(drill.Tool);

            var run = await target.RestoreAsync(drill.BackupFile);

            await AssertRefusedAsync(target, run, "1 decrypt", "the passphrase is wrong, or the file was altered at its start", before);
        }
        finally
        {
            await drill.ResetPassphraseAsync();
        }
    }

    /// <summary>R2-TST-1: gpg exits 0, under any passphrase, for a file packed by `gpg --store` and never encrypted.</summary>
    [Fact]
    public async Task A_file_never_encrypted_is_refused_at_step_1()
    {
        var target = await drill.RefusalTargetAsync();
        await AssertPristineAsync(target);
        var file = await StoredAsync();
        var before = await BackupDrill.DockerDiffAsync(drill.Tool);

        var run = await target.RestoreAsync(file);

        await AssertRefusedAsync(target, run, "1 decrypt", "the file is not encrypted", before);
    }

    Task<string> StoredAsync() => drill.OnceAsync("stored", async () =>
    {
        await drill.ShOk($"""
            d=$(mktemp -d /work/store.XXXXXX); {BackupDrill.Unpack(drill.BackupFile)}
            tar -C "$d" -cf "$d/archive.tar" manifest db.dump files
            /usr/bin/gpg --batch --quiet --yes --store --output /backups/stored.tar.gpg "$d/archive.tar"; rm -rf "$d"
            """);
        return "stored.tar.gpg";
    });

    /// <summary>"Seen failing on a check of the exit code alone": with only gpg's exit code checked, the never-encrypted file restores.</summary>
    [Fact]
    public async Task Seen_failing_with_the_exit_code_alone_a_file_never_encrypted_restores()
    {
        var scripts = await drill.MutantAsync("lib.sh", @"s/^    if (( rc == 0 )) && .* # verified$/    if (( rc == 0 )); then return 0; fi/");
        var file = await StoredAsync();
        var target = await drill.StartTargetAsync();
        await using var _ = target.Container;

        var run = await target.RestoreWithAsync(scripts, file);

        Assert.True(run.ExitCode == 0, BackupDrill.Output(run));
    }

    /// <summary>
    /// "The script with `gpg -d | tar -x` and no pipefail, one byte short": the file's end is gpg's
    /// integrity packet, so every byte of the archive is written, tar succeeds, and without pipefail
    /// gpg's failure is lost. The one-byte-short row exists for this.
    /// </summary>
    [Fact]
    public async Task Seen_failing_a_piped_decrypt_without_pipefail_restores_a_file_one_byte_short()
    {
        var scripts = await drill.MutantAsync("restore.sh",
            """/# step 1 begins/,/# step 1 ends/c\set +o pipefail; gpg "${gpg_common[@]}" --decrypt "$backups_dir/$file" 3< <(printf '%s' "$passphrase") | tar -x -C "$work" manifest db.dump files""");
        var file = await drill.DamageAsync("short-piped.tar.gpg", "truncate -s -1 \"$f\"");
        var target = await drill.StartTargetAsync();
        await using var _ = target.Container;

        var run = await target.RestoreWithAsync(scripts, file);

        Assert.True(run.ExitCode == 0, BackupDrill.Output(run));
    }

    // ---------------------------------------------------------------- the passphrase

    public static TheoryData<string, byte[]?, string> BadPassphrases => new()
    {
        { "five words", Encoding.ASCII.GetBytes("alpha bravo charlie delta echo"), "the passphrase has 5 word(s); a backup needs at least six" },
        { "six words on six lines", Encoding.ASCII.GetBytes("alpha\nbravo\ncharlie\ndelta\necho\nfoxtrot\n"), "the passphrase has 6 lines; it must be one" },
        { "a BOM", [0xEF, 0xBB, 0xBF, .. Encoding.ASCII.GetBytes("alpha bravo charlie delta echo foxtrot")], "the passphrase starts with a byte-order mark" },
        { "a tab", Encoding.ASCII.GetBytes("alpha bravo charlie delta echo\tfoxtrot"), "the passphrase holds a character that is not printable ASCII" },
        { "empty", [], "the passphrase is empty" },
        { "missing, and no terminal", null, "no passphrase: mount it at /run/passphrase, or run with a terminal" },
    };

    /// <summary>R2-TST-2: one rule for the form, and the six-word floor, refused by name, with no file written.</summary>
    [Theory]
    [MemberData(nameof(BadPassphrases))]
    public async Task Backup_refuses_a_passphrase_outside_the_rule(string name, byte[]? content, string message)
    {
        var files = await drill.ShOk("ls -A /backups");
        await drill.SetPassphraseAsync(content);
        try
        {
            var run = await drill.RunAsync("source", "backup.sh", []);

            Assert.True(run.ExitCode == 2, $"{name}: {BackupDrill.Output(run)}");
            Assert.Contains($"REFUSED at step start: {message}", run.Stderr);
            Assert.Equal(files, await drill.ShOk("ls -A /backups"));
        }
        finally
        {
            await drill.ResetPassphraseAsync();
        }
    }

    /// <summary>Docker makes a directory where the host's file is missing.</summary>
    [Fact]
    public async Task Backup_refuses_a_passphrase_path_that_is_a_directory()
    {
        await drill.SetPassphraseAsync(null);
        try
        {
            await drill.ShOk("mkdir /run/passphrase");

            var run = await drill.RunAsync("source", "backup.sh", []);

            Assert.True(run.ExitCode == 2, BackupDrill.Output(run));
            Assert.Contains("REFUSED at step start: /run/passphrase is not a file", run.Stderr);
        }
        finally
        {
            await drill.ResetPassphraseAsync();
        }
    }

    /// <summary>"The passphrase file ends in CRLF: passes, the typed phrase opens the backup."</summary>
    [Fact]
    public async Task A_passphrase_file_ending_in_CRLF_makes_a_backup_the_typed_phrase_opens()
    {
        await drill.SetPassphraseAsync(Encoding.ASCII.GetBytes(drill.Passphrase + "\r\n"));
        string file;
        try
        {
            file = await drill.BackupAsync();
        }
        finally
        {
            await drill.ResetPassphraseAsync();
        }

        // The test's own gpg reads /drill/passphrase: the phrase alone, as typed.
        Assert.Contains("format 1", await drill.ManifestOfAsync(file));
    }

    // ---------------------------------------------------------------- the work directory

    /// <summary>R2-TST-4: a lost tmpfs would stage the plaintext on disk. Both scripts refuse before step 1.</summary>
    [Fact]
    public async Task Both_scripts_refuse_a_work_directory_that_is_not_a_tmpfs()
    {
        var disk = await drill.ToolAsync("disk", tmpfs: null);

        var backup = await drill.RunOnAsync(disk, "source", "backup.sh", []);
        var restore = await drill.RunOnAsync(disk, "source", "restore.sh", [drill.BackupFile]);

        foreach (var run in new[] { backup, restore })
        {
            Assert.True(run.ExitCode == 2, BackupDrill.Output(run));
            Assert.Contains("REFUSED at step start: the work directory /work is not a tmpfs", run.Stderr);
            Assert.DoesNotContain(": step 1", run.Stdout);
        }
    }

    /// <summary>
    /// "A work directory smaller than twice the file; a tmpfs that fills during backup": the restore
    /// is refused before step 1, naming the space; the backup names the full work directory. Neither
    /// says "wrong passphrase". The tmpfs is the size of the backup file, so the dump fits and its
    /// archive does not.
    /// </summary>
    [Fact]
    public async Task A_small_work_directory_is_named_and_never_reported_as_a_bad_file()
    {
        var size = long.Parse((await drill.ShOk($"stat -c %s /backups/{drill.BackupFile}")).Trim());
        var small = await drill.ToolAsync("small", tmpfs: $"size={(size + 4095) / 4096 * 4}k");
        var files = await drill.ShOk("ls -A /backups");

        var restore = await drill.RunOnAsync(small, "source", "restore.sh", [drill.BackupFile]);
        var backup = await drill.RunOnAsync(small, "source", "backup.sh", []);

        Assert.True(restore.ExitCode == 2, BackupDrill.Output(restore));
        Assert.Contains("REFUSED at step start: the work directory /work has ", restore.Stderr);
        Assert.Contains($"needs twice its {size} bytes", restore.Stderr);
        Assert.True(backup.ExitCode == 1, BackupDrill.Output(backup));
        Assert.Contains("the work directory /work is full", backup.Stderr);
        foreach (var run in new[] { restore, backup })
            Assert.DoesNotContain("passphrase", run.Stderr);
        Assert.Equal(files, await drill.ShOk("ls -A /backups"));
        Assert.Equal("", (await drill.ShOk(small, "find /work -mindepth 1")).Trim());
    }

    // ---------------------------------------------------------------- gpg's home and agent

    /// <summary>
    /// G5-10: with GNUPGHOME in the work directory and the agent killed on exit, a backup and a refused
    /// restore leave nothing in the container. Seen failing with both taken out: ~/.gnupg appears.
    /// </summary>
    [Fact]
    public async Task Gpg_leaves_no_home_and_no_agent_and_without_its_settings_it_does()
    {
        var clean = await drill.ToolAsync("gnupg-clean", tmpfs: "");
        var mutant = await drill.ToolAsync("gnupg-mutant", tmpfs: "");
        var scripts = await drill.MutantAsync(mutant, "lib.sh", """/export GNUPGHOME=/d; /mkdir -m 700 "\$GNUPGHOME"/d; /gpgconf --kill/d""");
        var before = (Clean: await BackupDrill.DockerDiffAsync(clean), Mutant: await BackupDrill.DockerDiffAsync(mutant));

        await drill.SetPassphraseAsync(clean, Encoding.ASCII.GetBytes(string.Join(' ', OtherSixWords)));
        await drill.SetPassphraseAsync(mutant, Encoding.ASCII.GetBytes(string.Join(' ', OtherSixWords)));
        var cleanRun = await drill.RunOnAsync(clean, "source", "restore.sh", [drill.BackupFile]);
        var mutantRun = await drill.RunOnAsync(mutant, "source", $"{scripts}/restore.sh", [drill.BackupFile]);

        Assert.Contains("REFUSED at step 1 decrypt", cleanRun.Stderr);
        Assert.Contains("REFUSED at step 1 decrypt", mutantRun.Stderr);
        Assert.Equal(before.Clean.Where(l => !l.Contains("/run")), (await BackupDrill.DockerDiffAsync(clean)).Where(l => !l.Contains("/run")));
        Assert.Equal("", await AgentsAsync(clean));
        Assert.Contains("A /root/.gnupg", (await BackupDrill.DockerDiffAsync(mutant)).Except(before.Mutant));
    }

    /// <summary>gpg-agent processes, read from /proc: the image has no ps.</summary>
    Task<string> AgentsAsync(IContainer on) => drill.ShOk(on, """
        for c in /proc/[0-9]*/cmdline; do tr '\0' ' ' <"$c" 2>/dev/null | grep -a '^gpg-agent' || true; done
        """);

    // ---------------------------------------------------------------- the file: its mode, owner and read-back

    [Fact]
    public async Task The_file_is_0600_and_the_operators_or_roots_with_a_note()
    {
        var owned = await drill.BackupAsync(environment: "BACKUP_OWNER=1234:5678");
        var run = await drill.RunAsync("source", "backup.sh", []);
        Assert.True(run.ExitCode == 0, BackupDrill.Output(run));
        var roots = BackupDrill.WrittenFile(run);

        Assert.Equal("600 1234:5678", (await drill.ShOk($"stat -c '%a %u:%g' /backups/{owned}")).Trim());
        Assert.Equal("600 0:0", (await drill.ShOk($"stat -c '%a %u:%g' /backups/{roots}")).Trim());
        Assert.Contains("the file is root's, mode 0600. Pass -e BACKUP_OWNER=", run.Stderr);
    }

    /// <summary>"`backup` without its umask; BACKUP_OWNER given and ignored": the mode is not 0600; the owner is root.</summary>
    public static TheoryData<string, string, string> FileMutants => new()
    {
        { "without its umask", "/^umask 077$/d", "644 1234:5678" },
        { "BACKUP_OWNER ignored", """s/^    chown "\$BACKUP_OWNER" "\$partial"$/    :/""", "600 0:0" },
    };

    [Theory]
    [MemberData(nameof(FileMutants))]
    public async Task Seen_failing_a_backup_file_with_the_wrong_mode_or_owner(string mutation, string sed, string expected)
    {
        var scripts = await drill.MutantAsync("backup.sh", sed);

        var file = await drill.BackupAsync(script: $"{scripts}/backup.sh", environment: "BACKUP_OWNER=1234:5678");

        Assert.True(expected == (await drill.ShOk($"stat -c '%a %u:%g' /backups/{file}")).Trim(), mutation);
    }

    /// <summary>"`backup`'s read-back fails": no file under the final name, and no .partial left.</summary>
    [Fact]
    public async Task A_backup_whose_read_back_fails_leaves_no_file()
    {
        var scripts = await drill.MutantAsync("backup.sh", """/^decrypt_verified "\$partial"/i truncate -s -1 "$partial" """);
        var files = await drill.ShOk("ls -A /backups");

        var run = await drill.RunAsync("source", $"{scripts}/backup.sh", []);

        Assert.True(run.ExitCode == 1, BackupDrill.Output(run));
        Assert.Contains("FAILED at step 6 read back: the file does not read back: the file is damaged or was altered", run.Stderr);
        Assert.Equal(files, await drill.ShOk("ls -A /backups"));
    }

    // ---------------------------------------------------------------- the canary

    /// <summary>
    /// TST-9: the canary passphrase and all three logins' passwords, in every encoding SecretScan knows,
    /// in: every script's output, the Migrator's, every container's `docker inspect` and log, every gpg
    /// call's arguments and environment, the manifest, the file names, the key files, and the dump as
    /// `pg_restore -f -` prints it. The key ring's own secrets are looked for in all but the key files. One exception, pinned: the superuser's password as PGPASSWORD or POSTGRES_PASSWORD in
    /// an environment, where the commands need it, as the Migrator does.
    /// </summary>
    [Fact]
    public async Task No_secret_leaks()
    {
        var (api, reporting) = (PostgresFixture.NewPassword(), PostgresFixture.NewPassword());
        var target = await drill.StartTargetAsync();
        await using var _ = target.Container;
        var restore = await target.RestoreAsync(drill.BackupFile);
        Assert.True(restore.ExitCode == 0, BackupDrill.Output(restore));
        var migrator = await MigratorProcessTests.RunAsync(target.ConnectionString(), api, reporting);
        Assert.True(migrator.ExitCode == 0, migrator.Output);

        var haystack = new List<string>(drill.Outputs) { migrator.Output };
        var pinned = new List<string>();
        foreach (var container in new IContainer[] { drill.Tool, drill.Source, target.Container })
        {
            var (stdout, stderr) = await container.GetLogsAsync(ct: Ct);
            haystack.Add(stdout + stderr);
            haystack.Add(WithoutPinned(await InspectAsync(container), pinned));
        }
        var gpgCalls = await drill.ShOk("cat /gpglog/calls");
        Assert.Contains("  arg --passphrase-fd\n  arg 3\n", gpgCalls.ReplaceLineEndings("\n"));
        haystack.Add(WithoutPinned(gpgCalls, pinned));
        haystack.Add(await drill.ShOk("ls -la /backups"));
        haystack.Add(drill.Manifest);
        haystack.Add(await drill.ShOk($"""
            d=$(mktemp -d /work/canary.XXXXXX); {BackupDrill.Unpack(drill.BackupFile)}; pg_restore -f - "$d/db.dump"; rm -rf "$d"
            """));

        (string, string)[] secrets =
        [
            ("passphrase", drill.Passphrase), ("superuser", drill.Superuser),
            ("source api", drill.ApiPassword), ("source reporting", drill.ReportingPassword),
            ("target api", api), ("target reporting", reporting),
        ];
        // The key files hold none of those, and what they do hold is nowhere else.
        var keyFiles = await drill.ShOk($"cat {BackupDrill.SourceFiles}/keys/*.xml");
        var masterKeys = MasterKey().Matches(keyFiles).Select(m => ("key ring", m.Groups[1].Value)).ToList();
        Assert.NotEmpty(masterKeys);
        var hits = SecretScan.Hits(secrets, [.. haystack, keyFiles]).Concat(SecretScan.Hits(masterKeys, haystack)).ToList();
        Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
        Assert.Contains($"PGPASSWORD={drill.Superuser}", pinned);
        Assert.Contains($"POSTGRES_PASSWORD={drill.Superuser}", pinned);
        Assert.All(pinned, p => Assert.Matches("^(PGPASSWORD|POSTGRES_PASSWORD)=", p));
    }

    [System.Text.RegularExpressions.GeneratedRegex("<value>([^<]+)</value>")]
    private static partial System.Text.RegularExpressions.Regex MasterKey();

    static async Task<string> InspectAsync(IContainer container)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("docker", ["inspect", container.Id]) { RedirectStandardOutput = true })!;
        var output = await process.StandardOutput.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        // Unescaped, so a value JSON would escape is searched as itself.
        return JsonSerializer.Serialize(JsonDocument.Parse(output).RootElement, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>Takes out the one pinned exception, the variable PGPASSWORD or POSTGRES_PASSWORD holding the superuser's, recording each.</summary>
    string WithoutPinned(string text, List<string> pinned)
    {
        foreach (var key in new[] { "PGPASSWORD", "POSTGRES_PASSWORD" })
        {
            var entry = $"{key}={drill.Superuser}";
            if (text.Contains(entry, StringComparison.Ordinal))
            {
                pinned.Add(entry);
                text = text.Replace(entry, $"{key}=<pinned>", StringComparison.Ordinal);
            }
        }
        return text;
    }
}
