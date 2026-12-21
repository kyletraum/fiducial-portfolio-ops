# Slice 05 review: test design seat (TST)

**Seat:** test design. **Date:** 2026-11-16. **Under review:** `specs/001-portfolio-platform/slice-05.md` at `da7ebf3`
(first draft: "What the slice is", "The drill" and its mutation table, Spikes O 1–O 5, "The build" 1–6, "Definition of
done" 1–8, gates `G5-1`–`G5-5`).

**Read:** `slice-05.md` (whole); `slice-04.md` lines 615–630 (the crash test's `CHECKPOINT`); `slice-04-assessment.md`
line 119; `slice-01.md` lines 506–509 (`S-25b`); `testing.md` "What is tested"; `environments.md` "Backup and restore";
`review/process.md` (markers); `review/slice-04-seats/tst.md` (seat shape);
`tests/Integration/{PostgresFixture,CatalogSnapshot,MigratorProcessTests,OwnerCommandsTests,AuthFixture,SecretCapture,SecretsStayOutTests,ReportApiTests}.cs`,
`catalog-snapshot.sql`, `ExpectedPrivileges/`, `Integration.csproj`; `tests/E2E/AppModelTests.cs`;
`src/Migrator/Program.cs`; `src/Infrastructure/DatabaseLogins.cs`; `src/Api/AuthServices.cs`; `src/AppHost/AppHost.cs`
lines 100–160; migration `20261018162121_IngestRun.cs` lines 104–112; `PortfolioDbContextModelSnapshot.cs` (table list);
`.github/workflows/ci.yml`; `.gitignore`; the published compose file `aspire-output/docker-compose.yaml` (untracked,
read 2026-11-16; no `.env*` file was opened).

**Ran** (all `EXECUTED 2026-11-16`, in my own throwaway containers `s5-tst-a`, `s5-tst-b`, `s5-tst-gpg`, `s5-tst-v1`,
`s5-tst-v2` and volume `s5-tst-keys`, all on `postgres:18.3`, all removed afterwards; scripts `seed.sql` and `gpg.sh` in
`C:\Users\kylet\AppData\Local\Temp\claude\e3b0c8f696429150\0925e4d8-490b-487e-be20-f740a942e8bb\scratchpad\s5-tst\`):
- `psql -f seed.sql`, then `pg_dump --format=custom -d portfolio_dev` and `pg_restore -f -` of it: a model database with
  a database-level `timezone` setting, a database comment, a database `CONNECT` grant and `TEMPORARY` revoke, a role
  default, a `pg_catalog` function revoke, a table grant and an identity column. What the dump carries.
- `pg_restore --single-transaction --exit-on-error` of that dump into a second server: with the role missing; over a
  database where the schema and tables already exist; and the same without `--exit-on-error`.
- `psql`: `REVOKE ALL ON ALL TABLES IN SCHEMA reporting …` and `GRANT … ON t` on an empty database (step 4's routine,
  before any data).
- `gpg.sh` (GnuPG 2.4.7, the postgres image's own): symmetric encryption with `--passphrase-file`, then decryption of the
  good file, a file one byte short, a file with one byte changed, and a wrong passphrase, to stdout and with `-o`.
- A fresh named volume first mounted by a postgres-image container (as a restore would), then mounted at `/home/app` by
  UID 1654 (as the API is).
- the CI run of 2026-11-16 (main, 2026-11-15): the step timings of CI's Integration jobs.
- No repository test was run: the drill has no code yet, and the existing suites are unchanged by the draft.

---

## Findings

**Count:** 2 BLOCKING, 7 MUST FIX, 4 SHOULD FIX, 3 NOTE.

### TST-1: BLOCKING (lines 147–148; DoD 2, 3). "Through the real command, on the image the compose file names" cannot run in CI, and a copy would test itself

**Markers:**
- `SOURCE@da7ebf3` `.gitignore`: `aspire-output/` is ignored, so CI has no compose file. `ci.yml:37-38`: "no Aspire CLI is
  installed here", so CI cannot publish one. CI builds no API image either (`ci.yml`, whole).
- `SOURCE@da7ebf3` `Integration.csproj`: the only container package is `Testcontainers.PostgreSql` 4.16.0. There is no
  compose module in the restore (`EXECUTED 2026-11-16`: `ls ~/.nuget/packages | grep testcontainers` lists
  `testcontainers`, `testcontainers.mssql`, `testcontainers.postgresql`).
- `SOURCE@da7ebf3` `MigratorProcessTests.cs:117-140`: the Migrator in tests is `dotnet Migrator.dll` from the build
  output, not the Migrator image. `AuthFixture.cs:28-41`: the API in tests is in-process (`WebApplicationFactory`).
- `SOURCE@da7ebf3` `AppModelTests.cs:13-27`: the test builder must mount no named volume (`S-25b`).

**The defect.** The restore is an orchestration: start PostgreSQL (step 3), run the Migrator (step 6), start the API
(step 9). In compose those are `docker compose` calls. In CI none of them can run as compose runs them. The drill will
therefore start its own containers, run its own Migrator process and its own in-process API, and call the pieces in the
order the test author writes. That is the slice 04 TST-1 defect again: the order and the wiring under test are the
test's copy. The drill can stay green while the real `restore` runs step 6 before step 5, mounts the wrong volume, or
names the wrong database. The by-hand publish (lines 170–172) is then the only check of the real command.

**What to do.** Decide where the procedure lives, so one copy is both what runs and what is tested. Kyle's choice:
- **(a) A committed in-container script** (for example `deploy/backup/restore.sh`) holds every step that touches data:
  decrypt, verify, read the manifest, create the logins, `pg_restore`, write the key ring, check. The host command is a
  thin `docker compose run` around it. The drill runs the same script in `PostgresFixture.Image` through Testcontainers,
  with the same environment names and mount targets. Steps 3, 6 and 9 stay the harness's; only the by-hand run tests them.
- **(b) The procedure in .NET** (a mode of the Migrator, as `OwnerCommands` is a mode of the Api). The drill calls the
  built program as `MigratorProcessTests` does, and the order is the program's. The client tools then have to be in the
  Migrator's image (option c of line 88).
- **(c) Compose in CI.** Publish in CI and run `docker compose` on the runner. This needs the Aspire CLI and an API image
  build in CI. It is the only option that tests the real command end to end, and the slowest.

Whichever is chosen:
- **Link the image.** An `AppModelTests` case reads the backup resource and asserts its image equals the postgres
  resource's image, and equals `PostgresFixture.Image`. Today the drill's "the image the compose file names" is a
  constant two files apart.
- **Link the wiring.** The same test asserts the backup service's environment names and mount targets. It must read the
  model in publish mode, because the api's mounts are added only `IsPublishMode` (`AppHost.cs:126-130`) and the run-mode
  builder never sees them (TST-14).
- **Name what CI does not test.** DoD 3 says which steps the drill runs for real and which by harness. DoD 5's by-hand
  run gets an exact oracle (TST-15) for the rest.

### TST-2: MUST FIX (lines 135–137, 149–151, 124–125; build step 2). "Equal" must compare with the snapshot, not the live source, and the manifest must share the dump's snapshot

**Markers:** `INFERRED`, from the draft's own text. Line 135: the backup writes its audit row "after the dump's
snapshot is taken (so it is not in its own dump)". Line 136: the restore writes one after step 8. Line 220: the backup
must be "consistent under concurrent writes". `DOCS`, not fetched this session: `pg_dump --snapshot` takes an exported
snapshot; the draft cites `SOURCE` for "one snapshot" (line 66) but names no mechanism that puts the manifest in it.

**The defect.**
- A drill that compares the restored database with the source database is red by design. The source holds the
  backup's own `audit_event` row; the restored one does not. The restored one holds the restore's row; the source does
  not. The obvious fix, leaving `audit_event` out of the comparison, removes the one table the security story rests on.
- The manifest's counts and checksums (line 76) are a second query. Unless it runs in the snapshot `pg_dump` exports,
  any write between the two makes step 8 fail a good backup. The concurrency test of build step 2 would catch that only
  if writes really overlap (TST-12).

**What to do.**
- **The oracle is the manifest.** The drill asserts: restored per-table checksums equal the manifest's, for every table;
  the manifest's equal the source's computed **in the same exported snapshot** (the test opens a `REPEATABLE READ`
  transaction, `pg_export_snapshot()`, and hands it to the backup, or reads the source before any later write); and
  `audit_event` after the restore is the manifest's rows plus exactly one `restore` row, checked by shape (`AuditShape`).
- **Write the snapshot rule into backup step 4.** The manifest is computed in the transaction whose snapshot `pg_dump`
  uses (`--snapshot=`).
- **Seen failing:** the manifest taken in its own transaction, with a writer running. Step 8 goes red on a good backup.

### TST-3: BLOCKING (lines 149–155). "Equal" as defined passes a restore that has lost a migration's effect, and every trigger

**Markers:**
- `EXECUTED 2026-11-16` (`pg_dump --format=custom`, then `pg_restore -f -`, `postgres:18.3`): the dump holds `setval`,
  table grants, and the `pg_catalog.lo_create` revoke. It holds **no** `ALTER DATABASE … SET timezone`, no
  `COMMENT ON DATABASE`, no database `CONNECT` grant or `TEMPORARY` revoke, and no `ALTER ROLE … SET`.
- `SOURCE@da7ebf3` `20261018162121_IngestRun.cs:104-112`: a migration sets `ALTER DATABASE … SET timezone TO 'UTC'`,
  because "current_date (the spine's 'today') reads the session time zone". After a restore, `__EFMigrationsHistory`
  says that migration ran, so step 6 does not run it again.
- `SOURCE@da7ebf3` `catalog-snapshot.sql:30-31`: the snapshot reads `pg_db_role_setting` only where `setrole` is the
  login. A database-wide setting has `setrole = 0`, so the snapshot does not see it. The snapshot has no line for
  triggers, constraints, indexes or comments.

**The defect.** The draft's "equal" is: table rows, migration history, the logins' privilege snapshot, sequences, an old
cookie. All of these are equal after a restore that:
- dropped the database's `timezone = UTC` (it does today, by the probe). The app then runs on the server's default zone,
  which is UTC in the image by accident. The migration's comment says it must not rely on that.
- left out the post-data section (a `pg_restore -L` list without it, or a `--section` slip): no primary keys, no unique
  indexes, and none of the append-only triggers on `audit_event`, `used_setup_code` and `ingest_run`.
- lost the `COMMENT`s on `reporting`, which the schema endpoint serves.

So the drill can be green while the restored database is less safe than the one backed up.

**What to do.**
- **Add schema equality.** Compare `pg_dump --schema-only` of the source (in the snapshot) with the same of the restored
  database, as text, after removing the header lines. This covers tables, views, functions, triggers, constraints,
  indexes, comments and object grants in one oracle.
- **Add database-level state, both sides:** every `pg_db_role_setting` row for the app's database (`setrole = 0` and
  per-role), `datacl`, `datcollate`/`datctype`/`datlocprovider`, `shobj_description` of the database. Assert the restored
  values equal the source's. Today the `timezone` row will be missing: the design must restore it (a `pg_restore --create`
  path, or the restore re-running the setting by name) and the drill must show it.
- **Seen failing:** (1) the restore as drafted; the database setting line is red. (2) `pg_restore -L` with the
  `TRIGGER` entries removed; the schema diff names `audit_event_append_only`.
- **Record it in the gates.** "A dump holds the migration history, so a restored database needs no migration" (line 67)
  is false for database-level state. That is a gate the spikes should have.

### TST-4: MUST FIX (lines 114–115, 118–121; mutation table). Step 4's routine fails on an empty database; and "skip step 6" is missing

**Markers:**
- `SOURCE@da7ebf3` `DatabaseLogins.cs:55-71, 112-157`: `EnsureAsync` runs `REVOKE … IN SCHEMA reporting`,
  `REVOKE ALL ON SCHEMA reporting` and `GRANT … ON institution, account, …` in one transaction, then sets passwords.
- `EXECUTED 2026-11-16` on an empty `portfolio_dev`: `REVOKE ALL ON ALL TABLES IN SCHEMA reporting FROM portfolio_api`
  gives `ERROR: schema "reporting" does not exist`; `GRANT SELECT, INSERT ON t …` gives `relation "t" does not exist`.

**The defect.** Step 4 says "Create the logins by the Migrator's routine (`DatabaseLogins.EnsureAsync`), before any
data". On an empty database that routine throws at its first `REVOKE`. The drill would be red on its first run, for a
reason the draft does not foresee. A builder who "fixes" it by running the Migrator first has written the mutation in
row 2.

Separately, step 6 is the only step that restores the database `CONNECT` grant and the `TEMPORARY` revoke (TST-3), and
the logins' role defaults (`ApplyRoleDefaultsAsync`). No mutation skips it, so nothing shows it is needed.

**What to do.**
- **Split the routine.** Step 4 calls a new `DatabaseLogins.CreateAsync`: `CreateIfMissingAsync` and
  `RefuseWhatALoginMustNotBeAsync` only, no grants, no passwords. Step 6 runs the whole `EnsureAsync`, through the
  Migrator. A unit-sized Integration test runs `CreateAsync` on an empty database and expects success.
- **Add the row "Skip step 6".** Must fail with: the catalog snapshot differs on `database app CONNECT` and on the
  reporting login's `setting` lines, and the API login answers `28P01` with the new `.env` password.
- **Assert step 6 did no migrating.** The Migrator's output contains `Applying 0 migration(s)`, as
  `MigratorProcessTests.cs:34` already asserts.

### TST-5: MUST FIX (lines 108–109, 164–166; gate G5-2). gpg writes the plaintext before it refuses; the oracle must be "refused at step 1", not "nothing restored"

**Markers:** `EXECUTED 2026-11-16` (`gpg.sh`, GnuPG 2.4.7 in `postgres:18.3`, `--symmetric --passphrase-file`, the
default packet is AES256, `aead 0`, `mdc_method 2`), decrypting a 300,000-byte plaintext:

| File | Bytes to stdout | Exit | Message |
|---|---|---|---|
| good | 300,000 | 0 | — |
| one byte short | **299,832** | 2 | `WARNING: encrypted message has been manipulated!` |
| one byte changed (offset 150,000) | **300,000** | 2 | same |
| wrong passphrase | 0 | 2 | `decryption failed: Bad session key` |
| one byte changed, with `-o file` | the file is left on disk, 300,000 bytes | 2 | — |

**The defect.**
- "Refused before anything is written" (line 108) is false of gpg. It streams plaintext and fails at the end. A
  `gpg -d | tar -x` without `pipefail` extracts nearly all of a one-byte-short file. Tar's last blocks are padding, so
  the dump, the key ring and the manifest are likely whole. The restore then succeeds and step 8 passes, because the
  data is intact. The drill's oracle "nothing written" is then checked too late: it is the restore that must refuse.
- "Nothing written" has more places than the database. Step 4 creates roles cluster-wide; step 7 writes the keys
  volume; gpg `-o` and tar leave plaintext in a temporary directory. A refusal at step 5 for a wrong reason
  (`pg_restore` choking on a damaged dump) also leaves "no tables", so it looks like the right refusal.
- A changed byte in the first packet gives "Bad session key", the wrong-passphrase message. A changed byte in the data
  gives "manipulated". One row in the table cannot say which was tested.

**What to do.**
- **The command:** decrypt to a file in a private temporary directory, check gpg's exit status, and only then read it.
  Delete the directory on every path.
- **Each refusal row asserts all of:** a non-zero exit; the log names step 1 and the cause (wrong passphrase, or
  altered); no later step's name in the log; on the target, no `portfolio_%` role, no table in any non-system schema, no
  file in the keys mount; no file left in the temporary directory.
- **Byte positions as separate rows:** inside the first packet; in the middle; in the last 22 bytes (the MDC packet);
  one byte short. Each is refused at step 1.
- **Seen failing:** the script with `gpg -d | tar -x` and no `pipefail`. The one-byte-short row turns into a successful
  restore. Record that in the assessment; it is the reason the row exists.

### TST-6: MUST FIX (line 162). "Run step 6 before step 5" fails only because of `--exit-on-error`, and the dangerous outcome is the opposite of the one named

**Markers:** `EXECUTED 2026-11-16`, restoring the model dump over a database where the schema and tables already
existed (what the Migrator leaves):
- With `--single-transaction --exit-on-error`: `ERROR: schema "reporting" already exists`, exit 1.
- **Without `--exit-on-error`:** six `already exists` / `multiple primary keys` errors, `errors ignored on restore: 6`,
  exit 1. **Every row was copied in** (`count(*)` 2 and 1, as the source), and the sequence was set (`2|t`).

**The defect.** The row says the failure must not be "a database the Migrator re-created empty". The empty outcome
cannot happen. With `--exit-on-error` the mutation fails at `pg_restore`, which is fine but tests only that flag. Without
it, the result is a **full** database whose rows, sequences and history equal the manifest. Step 8 passes. The only
thing between that and a green restore is the script checking `pg_restore`'s exit status.

**What to do.**
- **Restate the row:** must fail at step 5, with `pg_restore`'s `already exists` message named, and the target left as
  the Migrator made it (step 8 not reached, the API not started).
- **Add the row "pg_restore's exit status ignored, without `--exit-on-error`"**, with step 6 run first. Must fail with:
  the restore refuses at step 5 on exit 1. If the procedure keeps the check, this is the row that shows it.
- **Better, make step 5's precondition its own check:** before `pg_restore`, the target has no object in any
  non-system schema (TST-13). Then row 2 is refused before step 5, by name, whatever `pg_restore`'s flags are.

### TST-7: MUST FIX (lines 122–123, 126–127, 155, 163). The old-cookie check can pass without the key ring or the user, and cannot see the UID

**Markers:**
- `SOURCE@da7ebf3` `AuthServices.cs:103-105`: keys go to `DataProtection:KeyPath` only if it is set. `AuthFixture.cs:31-37`
  does not set it. `INFERRED`: without it, every in-process factory on one machine uses the same default directory
  under the user's home, so a cookie from one factory is accepted by any other.
- `SOURCE@da7ebf3` `AuthServices.cs:96-98`: the security stamp is checked every **1 minute** by default. `INFERRED`: a
  cookie younger than that is accepted without reading `identity_user`.
- `SOURCE@da7ebf3` `AppHost.cs:120-130`: the keys volume is mounted at `/home/app`, not `/home/app/keys`. Docker
  initialises an empty volume from the first mount point's ownership.
- `EXECUTED 2026-11-16`: a fresh volume first mounted by a postgres-image container at `/restore` has its root owned
  `0:0`, mode `755`. Mounted at `/home/app` as UID 1654, `keys/` (chowned to 1654) is writable, and **`/home/app` itself
  is not** (`touch /home/app/x: Permission denied`).

**The defect.**
- If the restored API has no `KeyPath`, or shares one with the source API, the cookie is accepted whether or not step 7
  ran. Row 3 ("Skip step 7") then never goes red.
- Within a minute of sign-in, the cookie is accepted even if `identity_user` was not restored.
- A 401 for "skip step 7" looks the same as a 401 for a lost user or a wrong stamp. The row's "fails for the named
  reason" is not shown.
- In CI the API runs in-process as the runner's user. "Owned by the API image's `app` user (UID 1654)" cannot be tested
  that way. The probe shows the real failure mode: a restore that creates the volume leaves its root to `root`, which
  the in-process drill cannot see.

**What to do.**
- **Two key directories.** The source API's `KeyPath` is a fresh directory A; the restored API's is a fresh, empty
  directory B, filled only by the restore. The drill asserts B was empty before the restore and that its file names
  equal the manifest's.
- **The restored API** gets `Auth:StampValidationInterval = 00:00:00`, as `OwnerCommandsTests.cs:27-28` does, so the
  cookie check reads the restored user. Add a passkey sign-in with the same `SoftAuthenticator` after the restore. It
  shows the passkey rows came back whole.
- **Name the reason.** For row 3, the captured log (`LogCapture`) shows the ticket could not be unprotected, and
  `identity_user` holds the owner. For a separate row, "user rows removed from the dump", the log shows the stamp check
  failing instead.
- **Owner and mode from a container.** After step 7, a container on the image's UID lists the keys mount: the volume root
  and every file owned by 1654, modes as an API-written ring has them (`INFERRED` until a spike reads one). Add the row
  "key ring written as root": must fail on that listing.
- **`S-25b` meets the keys volume.** The real backup reads a named volume. The drill can use a bind mount, which
  differs in ownership and on Docker Desktop for Windows, or a named volume with a unique test name, removed in
  `DisposeAsync`. Kyle's choice: (a) bind mounts, and the UID row checked only by hand; (b) an `S-25b` exception for a
  test-named volume, asserted by name prefix.

### TST-8: MUST FIX (lines 159–168). The mutation table misses the ways a backup goes wrong silently, and one row has no way to be produced

**Markers:** `INFERRED`, except where a row cites a probe above.

**The defect.**
- **"A table left out of the dump" (line 168).** The real command never leaves one out. To produce it, the test must
  change the command (a hook in production code) or forge a backup. If the manifest is computed from the dump, or step 8
  loops over the manifest's tables only, the row passes either way.
- **Rows that are missing.** Each is a way a backup is useless that the table does not name.

**What to do.**
- **A forged-backup helper, in the test project only.** It decrypts a real backup with the test passphrase, changes
  one thing, and re-encrypts. Crypto is then valid, so the change reaches the step that must catch it. Produce "a table
  left out" by restoring the real dump into a scratch database, dropping one table's rows, dumping again, and packing it
  with the original manifest.
- **Step 8 iterates the union** of the manifest's tables and the target catalog's tables. A table in one and not the
  other is named. Add the row "a table only in the target" (a table created between steps 6 and 8).
- **Add these rows:**

| Mutation | Must fail with |
|---|---|
| Skip step 6 (TST-4) | Snapshot differs on `database app CONNECT` and role settings; the API login `28P01` |
| `pg_restore`'s exit ignored, step 6 first (TST-6) | Refused at step 5 |
| `gpg … \| tar` without `pipefail`, one byte short (TST-5) | Refused at step 1 |
| Database setting dropped (TST-3) | The database-state check names `timezone` |
| Manifest row count changed, valid crypto | Step 8 names the table |
| Manifest says a newer major version | Refused at step 2, before step 3 |
| A backup taken one migration back (the `MigrationOnRowsTests` pattern) | The design must say: refuse, or migrate forward. Today step 8 compares the latest migration with the manifest's, after step 6 has moved it on, so it would fail. Pick one and test it |
| A backup from a migration this build does not know | Refused, by name, before step 5 |
| A key ring from another stack | The old cookie refused, the log naming the key |
| Key ring files written as root (TST-7) | The owner listing |
| A restore that fails at step 8, then run again | Refused as non-empty; the runbook's recovery (`down -v`) then works |
| Login pre-existing as a member of a role | `RefuseWhatALoginMustNotBeAsync`'s message, at step 4 |

- **Each row records how it was seen failing**, as slice 04's assessment did, by commit or by a mutation switch that
  exists only in the test.

### TST-9: MUST FIX (lines 94–97; DoD 4; gate G5-4). The canary needs every sink named, and `ps` needs a deterministic probe

**Markers:**
- `SOURCE@da7ebf3` `SecretCapture.cs`: `LogCapture` and `SecretScan` (the secret as itself, URL-encoded, and base64 at
  each alignment). These cover the API's logs, not a container's.
- `SOURCE`, the published compose file: the postgres server uses `--auth-local=scram-sha-256`. `INFERRED`: so the backup
  service needs the superuser password in its environment, and `docker inspect` shows it.
- `EXECUTED 2026-11-16` (`gpg.sh`): `GNUPGHOME` after a symmetric run holds `pubring.kbx`, `random_seed`,
  `private-keys-v1.d` and agent sockets. `INFERRED`: gpg-agent caches a symmetric passphrase in memory unless
  `--no-symkey-cache` is given.

**The defect.** "No log, argument, environment, manifest or file" (DoD 4) is five sinks; the draft names no test for four.
Polling `ps` during a run is a race: a `--passphrase` argument that lives 50 ms passes a poll every second. The terminal
path (line 95) cannot run in CI, which has no TTY.

**What to do.** One test, a canary passphrase `canary<hex>`, and canary login passwords and `POSTGRES_PASSWORD`. After a
backup and a restore, `SecretScan.Hits` finds none of them in:
- every container's stdout and stderr, from `GetLogsAsync` (and a `set -x` in a script would put it there);
- `docker inspect` of every container the commands start: `Config.Env`, `Config.Cmd`, `Config.Entrypoint`, `Args`;
- **argv and environment of every gpg call**, from a test-only `gpg` shim first on `PATH` that writes its own
  `/proc/self/cmdline` and environment to a file, then `exec`s the real gpg. That replaces the `ps` race;
- the manifest, the backup's file name, the output directory's listing (no temporary plaintext left);
- the decrypted archive: no login password, and no `POSTGRES_PASSWORD`. The drill seeds the logins with canary
  passwords so a dump of `pg_authid` would show;
- the `audit_event` rows the commands wrote;
- the PostgreSQL server log of both servers (R2-DBS-2's lesson, `MigratorProcessTests.cs:62-76`).

The terminal path is tested by hand, and DoD 5 says so. Whether the superuser password in the backup service's
environment is accepted goes to the security seat; the test pins whichever answer.

### TST-10: SHOULD FIX (whole drill). The Testcontainers server is not the compose server; build the drill's two on compose's settings

**Markers:**
- `EXECUTED 2026-11-16`: `postgres:18.3` started with only `POSTGRES_PASSWORD` has `local all all trust` and
  `host … 127.0.0.1/32 trust` in `pg_hba.conf`. The published compose file sets `POSTGRES_HOST_AUTH_METHOD=scram-sha-256`
  and `POSTGRES_INITDB_ARGS=--auth-host=scram-sha-256 --auth-local=scram-sha-256`.
- `SOURCE@da7ebf3` `slice-04.md:622-627`: Testcontainers runs PostgreSQL with `fsync=off`, `full_page_writes=off`,
  `synchronous_commit=off`; a test that crashes the server takes a `CHECKPOINT` first.

**The defect.** A script that runs `pg_dump -U postgres` over the socket, or with no password, passes on a Testcontainers
server and fails on the published one. The durability settings do not change what a logical dump sees, but a mutation
that kills a server mid-restore (an interrupted restore, TST-8) would lose committed rows and fail for that reason.

**What to do.**
- Build the drill's source and target with the compose file's `POSTGRES_HOST_AUTH_METHOD` and `POSTGRES_INITDB_ARGS`.
  Put both values in one constant that an `AppModelTests` case compares with the AppHost's postgres resource.
- Put the backup/restore container and both servers on one Testcontainers network, with the alias `postgres`, so the
  script's default host is the one compose uses.
- Any row that kills a container takes a `CHECKPOINT` first, as the crash test does.

### TST-11: SHOULD FIX (DoD 3). Run time and flakiness: share the backup, not the target

**Markers:** `EXECUTED 2026-11-16` the CI run of 2026-11-16: Integration took 86 s on main, 74 s and 81 s in the two
time-zone jobs; each job's limit is 20 min (`ci.yml:28`). `INFERRED`: one round trip is two server starts, one or two
script containers, one Migrator process and two in-process APIs, about 30–60 s; xUnit runs a class's tests one after
another.

**The defect.** Twenty rows (TST-8), each with its own round trip, add 10–20 minutes per job, three times. Sharing one
target across rows makes them order-dependent: a row that wrongly writes breaks the next row, which then fails for the
wrong reason.

**What to do.**
- **One real backup per class fixture.** Forged variants are made from it in memory.
- **Refused-at-step-1/2 rows** share one empty target, and each asserts the target pristine before and after (no
  `portfolio_%` role, no object, no key file). A row that writes then fails itself, not its neighbour.
- **Rows that reach step 4 or later** get their own target container, in a separate class so xUnit runs them in parallel
  with the rest.
- **Clean-up:** every container, network and volume is named `s5-drill-<guid>` and removed in `DisposeAsync`, also on
  failure.
- **Generous deadlines only** (minutes), and durations recorded in the assessment, not asserted.

### TST-12: SHOULD FIX (build step 2). "Consistent under concurrent writes" is vacuous unless the writes are shown to overlap

**Markers:** `INFERRED`. The seeded database is small, so `pg_dump` finishes in well under a second.

**The defect.** A writer started "during" the backup may commit nothing inside the dump's window. The test passes for
any design, including a manifest outside the snapshot (TST-2).

**What to do.** A writer inserts balances in a tight loop, each in its own transaction, from before the backup until
after. Assert that at least one insert committed after the backup started and before it ended (by the writer's own
timestamps against the container log's step times), and that the restored per-table checksums equal the manifest's.
Seen failing: the manifest taken in its own transaction (TST-2).

### TST-13: SHOULD FIX (lines 101–104, 167; DoD 2). "Non-empty" is checked before the server it asks is running, and too narrowly

**Markers:** `INFERRED`, from the draft's order. Line 102 refuses "a database that has any table in `public`"; line 167
says "refused before step 3"; step 3 starts PostgreSQL.

**The defect.** A table cannot be found before the server is up, so the row's "before step 3" cannot be shown as written.
"Any table in `public`" passes a target holding only the `reporting` schema, or roles from an earlier attempt, and
`pg_restore` then fails on `CREATE SCHEMA reporting`, a wrong-reason refusal (TST-6).

**What to do.** Define non-empty as any of: a file in the keys mount; any object in a non-system schema; any
`portfolio_%` role. Move the check to after step 3 and before step 4. Rows: a table in `public`; only the `reporting`
schema; only a role; only a key file. Each asserts the target unchanged by comparing a snapshot of all four before and
after.

### TST-14: NOTE (lines 82–85). The backup service and the existing app-model tests

`INFERRED`. A compose service without a profile starts on `docker compose up`. The by-hand run should show that `up -d`
starts no backup container, and the app-model test should pin whatever keeps it out. If the backup service's mounts are
not publish-only, `AppModelTests.The_test_builder_mounts_no_volume` goes red; if they are, a run-mode builder cannot see
them (TST-1).

### TST-15: NOTE (lines 170–172; DoD 1, 5). Give the by-hand round trip and "outside the repository" an oracle

`INFERRED`. DoD 5 is the only test of steps 3, 6 and 9 as compose runs them (TST-1). Record, after each by-hand restore:
the catalog-snapshot file's output against `ExpectedPrivileges`, the schema diff and database-state lines of TST-3, the
per-table checksums against the manifest, and the cookie and passkey results. DoD 1's "outside the repository" is
testable cheaply: the command refuses an output directory inside a git working tree, by `git rev-parse` or by walking up
for `Portfolio.slnx`.

### TST-16: NOTE (lines 68–70, 77; gate G5-3). Small things the drill cannot reach

`INFERRED`.
- A key added between the dump and the tar does not break an old cookie: the old key is still in the ring. A key
  removed in that gap would, but Data Protection does not delete keys by default. G5-3 can be raised by the drill
  itself: a ring with two keys, the cookie under the older one.
- "The commit the API image was built from" (line 77) has no value in CI, where no image is built. The drill should
  assert the field is present, and the by-hand run that it matches the deployed image's label.
- The ordered checksum needs a fixed definition, written once and used by both the manifest and the drill: tables from
  the catalog, ordered by the row's text `COLLATE "C"`, with `TimeZone`, `DateStyle`, `IntervalStyle`,
  `extra_float_digits` and `bytea_output` set in the session. Otherwise a restore into a newer major version or another
  locale fails for the wrong reason. The seed must leave every table non-empty and every sequence used; the app never
  writes `identity_user_claim`, `identity_user_login` or `identity_user_token`, and `identity_user_claim`'s identity
  sequence, so the seed writes them as the superuser. An empty table's checksum equals an empty table's.

---

## Proposed rewrite of DoD 3 and 4

3. **The drill passes in CI.** It runs the committed procedure (TST-1's choice), on `PostgresFixture.Image`, whose
   equality with the AppHost's backup and postgres images is asserted by an app-model test. Equal means, against the
   manifest taken in the dump's snapshot: every catalog table's checksum (one definition, TST-16), the schema dump, the
   database-level settings and ACL, every sequence, the logins' catalog snapshot equal to `ExpectedPrivileges`, the
   Migrator applying 0 migrations, `audit_event` plus exactly one restore row, and an old cookie and a passkey sign-in
   accepted by an API whose key directory held only the restored ring, with the stamp check at zero. **Seen failing**
   for every row of the extended mutation table (TST-8), each asserting the step that refused by name and the target's
   roles, objects and key files unchanged. The steps the drill runs by harness are named.
4. **No secret leaks.** A canary passphrase and canary passwords are absent, in every encoding `SecretScan` knows, from
   every container log, every `docker inspect` of the commands' containers, every gpg argv and environment, the manifest,
   the file name, the output directory, the decrypted archive, the audit rows and both servers' logs. The terminal path
   is shown by hand.

## Gates (INFERRED claims this seat rests on)

| Id | Claim | Finding | Raised by |
|---|---|---|---|
| GT5-A | Without `DataProtection:KeyPath`, in-process factories on one machine share one key directory | TST-7 | Two factories, no `KeyPath`, one cookie |
| GT5-B | A cookie younger than `ValidationInterval` is accepted without reading `identity_user` | TST-7 | Restore without the user rows, interval 1 min, then 0 |
| GT5-C | `pg_dump --snapshot` with a snapshot exported by the manifest's transaction gives a manifest equal to the dump under writes | TST-2, TST-12 | TST-12's test |
| GT5-D | `pg_restore --create` (or a named re-set) restores the database's `timezone` setting | TST-3 | One probe |
| GT5-E | An API-written key file's owner and mode, in the image | TST-7 | One listing of a published stack's keys volume |

## Confirmed (do not re-check)

- **What a custom-format dump of one database carries** (`EXECUTED 2026-11-16`, `postgres:18.3`): table grants, a revoke on
  a `pg_catalog` function, and `setval` for an identity sequence. It does **not** carry `ALTER DATABASE … SET`, the
  database comment, the database `CONNECT`/`TEMPORARY` privileges, or `ALTER ROLE … SET`.
- **`pg_restore --single-transaction --exit-on-error`** (`EXECUTED`):
  - with the role missing, fails at `GRANT … TO portfolio_api` (`role "portfolio_api" does not exist`), exit 1, and leaves
    no table and no schema. So `G5-1`'s two halves hold for this case;
  - over an existing schema, fails at `CREATE SCHEMA reporting` (`already exists`), exit 1;
  - without `--exit-on-error` over existing tables: six errors, `errors ignored on restore: 6`, exit 1, **and every row
    copied in and the sequence set**.
- **`DatabaseLogins.EnsureAsync`'s grant statements** fail on an empty database: `schema "reporting" does not exist`,
  `relation … does not exist` (`EXECUTED`, by the statements it runs).
- **gpg 2.4.7 in `postgres:18.3`, symmetric, `--passphrase-file`, loopback pinentry** (`EXECUTED`): a wrong passphrase
  writes nothing and exits 2; a truncated or altered file writes (nearly) all its plaintext, to stdout or to the `-o`
  file, and then exits 2 with "encrypted message has been manipulated". Default packets: AES256, `aead 0`, MDC 2.
- **Docker volume ownership** (`EXECUTED`): a fresh volume first mounted by a postgres-image container at a path the
  image lacks is root-owned, `755`; UID 1654 then cannot write its root.
- **The default image's `pg_hba.conf`** trusts local and loopback connections; the published compose file does not
  (`EXECUTED`; `SOURCE` of the untracked compose file).
- **CI's Integration step** takes 74–86 s per job, under a 20-minute limit (`EXECUTED`, the CI run of 2026-11-16).
- **The harness carries over** (`SOURCE@da7ebf3`): `MigratorProcessTests` runs the built Migrator and reads
  `Applying 0 migration(s)`; `OwnerCommandsTests` copies a session cookie and sets the stamp interval to zero;
  `CatalogSnapshot` and `ExpectedPrivileges` compare a login's privileges by file; `SecretScan` scans encodings;
  `MigrationOnRowsTests` migrates to a chosen point.
