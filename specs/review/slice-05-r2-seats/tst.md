# Slice 05 review, round 2: test design seat (R2-TST)

**Seat:** test design. **Date:** 2026-12-20. **Under review:** the rewritten `specs/001-portfolio-platform/slice-05.md` at
`edb18ff` ("The drill", "Equal means", the mutation table, the canary, the build order, DoD 1–8, gates `G5-1`–`G5-9`),
against the rulings `S5-1`–`S5-8` and "Applied in the rewrite" in `slice-05-committee.md`.

**Read:** `slice-05.md`, `slice-05-committee.md` and `slice-05-seats/tst.md` (whole); the secrets and compose findings in
`slice-05-seats/src.md`; `process.md`; `AppHost.cs`; `AuthServices.cs`; `Migrator/Program.cs`; `DatabaseLogins.cs`;
`AppModelTests.cs`; the Integration harness named in the task; `ci.yml`; `.gitattributes`.

**Ran** (all `EXECUTED 2026-12-20`, throwaway objects named `s5r2-tst-*`, all removed). Scripts and output are in the
seat's scratch directory `r2-tst/`:
- **P1** `docker run … postgres:18.3 /s/g.sh`: gpg 2.4.7 with the document's parameters. Unencrypted, appended, altered
  and short files; passphrase files of several shapes.
- **P2** A throwaway AppHost (SDK 13.6.4, packages 13.6.5), published with `dotnet run -- --operation publish --step
  publish --output-path <scratch>`, then `docker compose run -T --rm restore` on its output.
- **P3** `dotnet run` of a console project that references this repository's AppHost: `DistributedApplicationTestingBuilder`
  in publish mode, and an in-process publish to a scratch folder, with `DOCKER_HOST` pointed at a dead port.
- **P4** `dotnet run` of an xUnit project that links this repository's Integration harness: two scram servers on one
  Testcontainers network, the built Migrator on both, a dump and restore in `S5-1`'s order, the key ring, the cookie, the
  passkey, and damaged dumps. One run took 35 s.
- **P5** `docker exec … bash`/`psql`: `pipefail`, `ON_ERROR_STOP`, a canary in a custom-format dump, `docker diff`.

**Not run:** the two scripts (not written yet); the concurrent writer; the one-migration-back row; `G5-9`; a passphrase
typed at a terminal; anything on CI's Linux runner. Every probe ran on Docker Desktop for Windows.

---

## Findings

**Count:** 0 BLOCKING, 7 MUST FIX, 5 SHOULD FIX, 1 NOTE.

### R2-TST-1: gpg exits 0 on a file that was never encrypted, so "exit 0" does not mean authenticated

**Severity:** MUST FIX (`restore` step 1; `backup` step 6; technique 1; `G5-2`; DoD 3).

**The defect.** `EXECUTED` (P1): `gpg --store` makes an OpenPGP file with no encryption. `gpg -d` of it, with any
passphrase on the descriptor, writes all the plaintext and **exits 0**. A compressed, unencrypted file does the same.
Anyone who can write to the backup directory can therefore supply a whole database and key ring of their own, and step 1
accepts it. No row in the table would notice. `--status-fd` tells the two apart: the real file gives `DECRYPTION_OKAY` and
`GOODMDC`, and the unencrypted one gives only `PLAINTEXT`.

**What to do.**
- Step 1, and the read-back in `backup` step 6, require gpg's exit 0 **and** both `DECRYPTION_OKAY` and `GOODMDC` on a
  status descriptor.
- Add the row "The same archive, packed with `gpg --store`": refused at step 1. Seen failing on a check of the exit code
  alone.
- Restate `G5-2`: exit 0 is needed, and is not enough.

### R2-TST-2: the passphrase floor can be met by a file that encrypts under one word

**Severity:** MUST FIX ("The passphrase"; build step 2; `S5-4`).

**The defect.** The script counts words, then hands the file to gpg, which reads only the **first line**. `EXECUTED` (P1):

| Passphrase file | `wc -w` | Result |
|---|---|---|
| six words on six lines | 6 | encrypted; **the first word alone decrypts it** |
| one line, CRLF ending | 6 | encrypted under the phrase plus a carriage return; the typed phrase is refused |
| UTF-8 with a BOM | 6 | encrypted under BOM plus phrase; the typed phrase is refused |
| UTF-16 | 6 | passes the count; bash `read` drops the NULs and keeps the two BOM bytes |
| a blank line, then the phrase | 6 | gpg refuses: `Invalid passphrase` |
| empty | 0 | gpg refuses: `Invalid passphrase` |

The CRLF and BOM cases are what a Windows editor or PowerShell writes. The backup works until the day the phrase is typed.
Also, when the host file named by `-v` is missing, Docker makes a **directory** at `/run/passphrase` (`EXECUTED`, P2). A
script that falls back to the terminal when it finds no regular file would then hang or prompt in an unattended run.

**What to do.**
- One rule, in both scripts: strip one trailing LF or CRLF, then refuse anything that is not exactly one line of printable
  ASCII. Count the words of **that string**, and give gpg that same string.
- Refuse when `/run/passphrase` exists and is not a regular file, and when there is neither a file nor a terminal.
- Rows: five words; six lines; a CRLF file whose backup opens with the typed phrase; a BOM; an empty file; a directory.
- The scripts' own line endings are covered: `.gitattributes` has `*.sh text eol=lf` (`SOURCE@edb18ff`).

### R2-TST-3: two of the three ways to publish the scripts break them silently

**Severity:** MUST FIX ("Where the commands live"; build step 3). The document does not say how the scripts reach the service.

**The defect.** `EXECUTED` (P2), three forms of `WithContainerFiles`:

| Form | What is published |
|---|---|
| `("/ops", "ops")`, a source path | **A bind mount, `source: "${RESTORE_BINDMOUNT_0}"`, empty in `.env`**: `SRC-3`'s trap, now for the scripts |
| `ContainerFile { Contents = … }` | An inline `content:`. Compose **replaces every `$X` and `${X}` in the script**: the probe's variable came out blank, with only a warning |
| `ContainerFile { SourcePath = … }` | A copy under `<output>/restore/`, as a `config` with `file:`. The script runs unaltered |

For the working form Compose also printed `mode is not supported outside Swarm mode and will be ignored`. The executable
bit is then whatever the host file has, which Windows hides and Linux does not (`INFERRED` for Linux).

**What to do.** Name the third form, with the entrypoint `["bash", "/ops/restore.sh"]`, so no mode is needed. Assert on the
published file that the scripts and the checksum's SQL file are `configs` with `file:`, and that no `BINDMOUNT` variable
exists (R2-TST-4 says how).

### R2-TST-4: nothing notices a missing `tmpfs`, and the app-model test as described cannot see one

**Severity:** MUST FIX ("Where the commands live"; the "Refused means" list; build steps 2 and 3).

**The defect.**
- `S5-4` rests on the `tmpfs`. If it is dropped, the script stages the plaintext on the container's disk, and every row
  still passes. No mutation removes it.
- The profile, the `tmpfs` and `service_healthy` are set in the `PublishAsDockerComposeService` callback
  (`SOURCE@edb18ff AppHost.cs`, the existing services' pattern). Reading the model in publish mode shows image, mounts and
  environment, and not those three.
- "Nothing left in the work directory" cannot be read after a one-shot container ends, because the `tmpfs` goes with it.
  It cannot be read with Testcontainers' `ReadFileAsync` either: `EXECUTED` (P4), a file in the `tmpfs` gave
  `FileNotFoundException`, and `CopyAsync` into it left nothing there. Only `ExecAsync` sees inside.

**What works.** `EXECUTED` (P3): `CreateAsync<Projects.AppHost>(["--operation", "publish"])` is in publish mode, and shows
both volumes. With `--step publish --output-path <temp>` added, the same builder, built and run, **wrote this repository's
whole `docker-compose.yaml`, with no Aspire CLI and no Docker**. So a CI test can read the real published file.

**What to do.**
- Each script refuses unless its work directory is a `tmpfs` (`stat -f -c %T` prints `tmpfs`; `EXECUTED`, P2). Add the row
  "The work directory is not a `tmpfs`": refused before step 1.
- The app-model test publishes in process to a temporary folder, never the repository's, and asserts the file: image,
  entrypoint, profile, `tmpfs`, `service_healthy`, no restart policy, mounts and environment names.
- The drill keeps the container alive (`WithEntrypoint("sleep", "infinity")`) and runs the script by `ExecAsync`. It lists
  the work directory by `ExecAsync`, and asserts that `docker diff` shows no plaintext file elsewhere.

**Option for Kyle.** `S5-2` turned down Compose in CI because it needed the CLI and the built images. These two services
need neither: they depend on `postgres` alone.
- **(a)** CI reads the published file only. The services as Compose runs them stay a hand check, as now written.
- **(b)** CI also runs `docker compose run --rm backup` and `restore` once on that file, under a test project name, with
  placeholder values for the other services' variables. `EXECUTED`: `docker compose config -q` accepts this repository's
  file with placeholders and rejects it without (`no port specified`). The `run` was shown on the throwaway AppHost only.

This seat recommends (b), if it stays inside the tripwire. Otherwise (a).

### R2-TST-5: the schema comparison is red on every run, because `pg_dump` writes a random token

**Severity:** MUST FIX ("Equal means", second item; `G5-7`).

**The defect.** `EXECUTED` (P4): `pg_dump --schema-only` run twice on the **same** server differs, at `\restrict <token>`
near the top and `\unrestrict <token>` at the end. The by-hand comparison in DoD 5 meets the same thing.

**What to do.** Pass a fixed `--restrict-key=<letters>` in the drill and in the by-hand command. `EXECUTED`: the two dumps
are then identical, and so are the source's and the restored database's (`G5-7`, below). Do not filter lines by pattern.

### R2-TST-6: four rows cannot fail as written, or pass for another reason

**Severity:** MUST FIX (the mutation table).

| Row | What happens | Change it to |
|---|---|---|
| **A damaged dump; "also pins `--single-transaction`"** | Depends on where the damage is. `EXECUTED` (P4): a byte flipped at 2% or at 70% of the dump **restored with exit 0**. Cut in half, or flipped at 10, 30, 50, 85 or 95%, `pg_restore` failed before making any object, with or without `--single-transaction`. Only damage in the last data block (one byte short, or flipped at 99%) left 22 objects without the flag and 0 with it | The dump one byte short. State the 22-against-0 result as how it was seen failing |
| **The Migrator not run; "the snapshot differs"** | The login gets `28P01`, as stated. The snapshot does not differ, it **throws** `42704 role "portfolio_api" does not exist` (`EXECUTED`, P4) | Expect `28P01`, and `42704` from the snapshot |
| **The key ring left out; "the log saying it could not be unprotected"** | `401`, but the app logs **no such line**: `appsettings.json` holds `Microsoft.AspNetCore` at `Warning`, and the message is `Information`. The only refusal line is `Refused by no-session … session-cookie=arrived`, which a lost user would also give (`INFERRED`) | Have the test set `Logging:LogLevel:Microsoft.AspNetCore.Authentication` to `Information`. The log then says `Unprotect ticket failed` (`EXECUTED`, P4) |
| **One byte changed in the first packet; a wrong passphrase; "the cause named"** | gpg says `Bad session key` for both (`EXECUTED`, P1), so the script cannot tell them apart | One message for both: "wrong passphrase, or the file was altered". The row asserts that text |

The other rows can be produced and fail where stated, by reading them against the restore's steps (`INFERRED` where not
listed under Confirmed). "The Migrator without its database settings" needs a changed Migrator build, so it is recorded by
commit, or by `ALTER DATABASE … RESET timezone` after the Migrator.

### R2-TST-7: ways a backup or restore goes wrong that no row or check notices

**Severity:** MUST FIX (the mutation table; "Equal means"; DoD 1 and 3).

1. **`pipefail` alone does not stop a script, and `psql` hides SQL errors.** The document's "so a failure anywhere in a
   pipeline fails the step" is not true by itself. `EXECUTED` (P5): under `set -o pipefail`, `false | cat` was followed by
   the next command and exit 0; under `set -eo pipefail` it stopped. `psql` reading `select 1/0` from stdin exited **0**,
   and 3 with `ON_ERROR_STOP=1`. If a checksum query fails on both sides, the manifest holds an empty value, step 6
   computes an empty value, and they are equal (`INFERRED`). **Do:** `set -euo pipefail` and `-v ON_ERROR_STOP=1`
   everywhere. Both scripts refuse a manifest line that is not a count and 32 hex digits. Add a row for an empty checksum.
2. **A checksum that is never compared.** "Rows left out" and "a row count changed" are both caught by the count alone.
   **Do:** add "one value changed, the count the same": step 6 names the table.
3. **The encoding and locale.** Both servers start from the image's defaults, so a restore that ignores the manifest's
   locale passes. `EXECUTED` (P4): a target started with `--locale=C` added to its init arguments defaults to `C`, and the
   restored database had `en_US.utf8` only because the create statement said so. **Do:** start the target that way, and add
   the row "created without the manifest's locale": step 6 names it.
4. **Step 4 skipped by the harness.** `PostgreSqlBuilder.WithDatabase(...)`, which every fixture here uses, creates the
   database first. The drill's target must not use it. The row "a failed step 5, then the same restore again" must
   **pass**, since step 3 allows it and nothing shows it.
5. **An empty or partial key ring.** `backup` with nothing under `keys/` and `restore` with files missing from the archive
   both succeed, as no step compares the files with the manifest. Sessions are then lost quietly. **Do:** `backup` refuses
   an empty ring, and step 7 compares the names written with the manifest's. One row for each.
6. **`backup`'s own refusals have no rows**, though DoD 1 claims them: `/backups` not a mount; holding `.env`, a compose
   file, `.git` or `Portfolio.slnx`; not writable; a read-back that fails, leaving nothing under the final name; the warning
   with no owner. All can run in Testcontainers.

### R2-TST-8: the canary cannot be found in the archive, and no row shows the canary test failing

**Severity:** SHOULD FIX ("No secret leaks"; DoD 4).

**The defect.** `EXECUTED` (P5): a canary in 50 rows was found **0** times in the custom-format dump, whose data is
compressed, and 50 times in `pg_restore -f -` of it. Scanning "the decrypted archive" as bytes passes whatever it holds.
DoD's opening line wants each test seen failing, and the canary has no such row.

**What to do.** Scan the manifest, the key files, and `pg_restore -f -` of the dump. Add two rows: the passphrase given to
gpg as an argument, found by the shim; and `set -x` in a script, found in the container's output. The shim itself works:
first on `PATH`, it recorded the call's arguments (`EXECUTED`, P4).

### R2-TST-9: the concurrent-writes test can pass without an overlap that matters

**Severity:** SHOULD FIX ("Under concurrent writes"; the row "computed outside the snapshot").

**The defect.** "At least one commit fell inside the backup" is met by a commit during the key ring, the encryption or the
read-back, when the dump is already done. Only a commit between the snapshot and `pg_dump`'s own start tests it. The
mutation row has a race too: with no commit in its short window it passes (`INFERRED`).

**What to do.** Put a test-only `pg_dump` shim first on `PATH`, as for gpg. It commits one row, then runs the real
`pg_dump`. Both the test and the mutation are then deterministic. Keep the looping writer as an extra, not as the proof.

### R2-TST-10: signing out is also a revocation, and the runbook's line misses it

**Severity:** SHOULD FIX (runbook; `S5-5`; "Sessions survive").

**The defect.** `SOURCE@edb18ff AuthEndpoints.cs:170`: sign-out rotates the security stamp, as `revoke-sessions` does. A
restore brings the old stamp back, so a **signed-out** session works again. The runbook says only "if any session was
revoked". A passkey removed by `reset-owner` after the backup also comes back, and `revoke-sessions` does not remove it
(`SOURCE@edb18ff`, the README's description of the two commands; `INFERRED` for the restore).

**What to do.** Keep the ruling and widen the line: run `revoke-sessions` after a restore if you **signed out** or revoked
since the backup. Run `reset-owner` if a passkey was lost since. In the drill, "a cookie from before" and "a cookie revoked
after" are one cookie at two times, since one owner has one stamp. Assert that the source refuses it (`401`) before the
target accepts it. `EXECUTED` (P4): `401`, then `200`, with the stamp interval at zero.

### R2-TST-11: `restore` does not say which file it restores

**Severity:** SHOULD FIX (`restore`; the runbook).

**The defect.** The command is given as `docker compose run --rm restore`. `/backups` can hold many files, and the document
names no argument. A script that takes the newest would pass a drill with one file and restore the wrong one in use.

**What to do.** Take the file's name as a required argument, and refuse none, or one not in `/backups`. Add a row with two
backups present.

### R2-TST-12: the build order leaves three things without a step, and one gate late

**Severity:** SHOULD FIX ("The build").

- The `tmpfs` is built in step 2, and `G5-8` is due "before step 3". It should be before step 2. It is raised below.
- The image's digest pin and the gpg 2.4.x test are in no step. Both belong in step 1, which first uses the image.
- "That constant", `PostgresFixture.Image`, is in the Integration project, which `E2E.csproj` does not reference
  (`SOURCE@edb18ff`), so `AppModelTests` cannot read it. Put the constant in a small file that both projects link.
- The Testcontainers half of the pin holds: `PostgreSqlBuilder` started both `postgres@sha256:…` and
  `postgres:18.3@sha256:…` (`EXECUTED`, P4). The Aspire half was not run.

Otherwise each step can merge green with what it holds.

### R2-TST-13: harness details that cost time if met late

**Severity:** NOTE.

- Testcontainers' `WithTmpfsMount` takes no size or mode. Its `/work` was mode `1777`, where the published one is `0700`
  (`EXECUTED`, P2 and P4). The script should make a private directory inside it.
- `/backups` as a bind mount in CI leaves root-owned files that the runner's user cannot delete (`INFERRED`). Use a
  test-named volume, which is also a mount point.
- "Both commands run as `postgres`" means the database login. The container's user is root (`EXECUTED`, P2), and it must
  be: the key files are `0600`, owned by 1654. Say so.

---

## Departures from round 1

All sound, with one condition. The Migrator, not the script, refusing an unknown migration is the only place that list
exists. The directory check, the owner count, the dropped commit field, the single published restore and migrating an older
backup forward are all testable as written. The condition is on "`pipefail` in every script": R2-TST-7, item 1.

## Gates tested

| Id | Status from this seat |
|---|---|
| G5-2 | **Holds, and is not enough** (`EXECUTED`, P1): 21 altered positions and one byte short all exit 2, but an unencrypted file exits 0. R2-TST-1 |
| G5-3 | **Second half raised** (`EXECUTED`, P4): the files copied out of the restored volume made an in-process API accept the old cookie; an empty key directory gave `401` |
| G5-5 | **Raised in `S5-1`'s order** (`EXECUTED`, P4): new passwords, `Applying 0 migration(s)`, both snapshots equal to `ExpectedPrivileges` |
| G5-6 | `up -d` started only `postgres` on a throwaway AppHost (`EXECUTED`, P2). `aspire deploy`, and this repository's AppHost, not run |
| G5-7 | **Raised** (`EXECUTED`, P4): the schema dumps, grants included, are identical with `--restrict-key`. The database's ACL is equal too |
| G5-8 | **Raised** (`EXECUTED`, P2): `Service.Tmpfs.Add("/work:size=64m,mode=0700")` published as `tmpfs:`. Under `docker compose run`, `/work` was a 64 MB `tmpfs`, mode `700`, owned by root |
| G5-9 | **Not tested.** The drill's settings avoid both halves |

## Confirmed (do not re-check)

- **The harness can be built** (`EXECUTED`, P4): two scram servers and a tool container on one network; the gpg shim first
  on `PATH`; a named key volume filled with owner 1654 and mode `0600`; files read back out of it by `ReadFileAsync`; the
  passkey sign-in on the restored API.
- **The lost `timezone`** (`EXECUTED`, P4): before and after today's Migrator, the source has `TimeZone=UTC` for the
  database and the target has no such row. On a `Pacific/Kiritimati` server it shows. The row can fail as stated.
- **The database's comment** is empty on both sides (`EXECUTED`, P4). The comparison is harmless, and tests nothing today.
- **Appended bytes**, or a second OpenPGP message before or after the real one, exit 2 (`EXECUTED`, P1).
- **`docker compose run`** starts `postgres`, waits for healthy, and leaves `/backups` not a mount point when `-v` is left
  out, so the mount refusal works (`EXECUTED`, P2).
