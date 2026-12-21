# Slice 05 review — the commission draft (`slice-05.md` at `da7ebf3`)

**Date:** 2026-11-16. **Under review:** `specs/001-portfolio-platform/slice-05.md` on the
branch `slice-05-commission` at `da7ebf3` (PR #119), a first draft.

**Seats (4)**, run in parallel. Each seat file under `slice-05-seats/` is the evidence:

| Seat | Ground | File |
|---|---|---|
| DBS | Database: the real migrations' schema and `DatabaseLogins`' grants, dumped and restored in `postgres:18.3` containers, and into 17 and 19rc1 | `dbs.md` |
| SRC | Source: Aspire 13.6.5 (SDK and CLI 13.6.4), ASP.NET Core 10.0.15 Data Protection, gpg 2.4.7 in `postgres:18.3`, read at those versions and probed | `src.md` |
| TST | Test design: can each check and mutation fail, and for the right reason | `tst.md` |
| SCO | Scope and cost, against slices 01–04, the specs and the template | `sco.md` |

**Raw findings:** 57 (BLOCKING 3, MUST FIX 16, SHOULD FIX 21, NOTE 17).
**Consolidated:** 12 themes below, `C5-1` to `C5-12`. Kyle's rulings will be `S5-n`.

---

## The headline

**The restore, as drafted, cannot run, and the drill cannot test it.** Three seats showed
each half independently:

- **Step 4 fails on an empty cluster.** `DatabaseLogins.EnsureAsync` grants on the
  `reporting` schema and on tables, which do not exist yet. Nothing in the procedure creates
  `portfolio_dev` either; today only the Migrator's `MigrateAsync` does, and a migrated
  database makes `pg_restore` fail on "schema reporting already exists" (DBS-1, SRC-2, TST-4,
  SCO-1, `EXECUTED`).
- **"The real command" has no home CI can reach.** CI has no compose file, no Aspire CLI and
  no API image. A drill that re-implements the procedure tests its own copy (TST-1, SCO-2),
  which is slice 04's TST-1 again.

**And "equal" is too weak to notice real loss.** The dump does not carry the database's own
settings. The `IngestRun` migration's `ALTER DATABASE … SET timezone 'UTC'` is lost, and the
image's own default (`Etc/UTC`) hides it everywhere it would be tested (DBS-2, TST-3,
`EXECUTED`).

**What holds:** a dump's grants fail without their roles, and `--single-transaction`
leaves nothing behind (`G5-1`, with DBS-9's qualification). After the restore, the Migrator's
ordinary run leaves both logins working under **new** passwords, with snapshots equal to
`ExpectedPrivileges` (`G5-5`, DBS, `EXECUTED`). The key ring is stable enough to take apart
from the dump (`G5-3`, SRC-8, `SOURCE`). The passphrase can reach gpg with nothing in an
argument, the environment or a file (`G5-4`, SRC, `EXECUTED`). The compose service is
feasible (SRC-4).

---

## Themes

### C5-1 · BLOCKING · the restore's login step cannot run, and nothing creates the database
DBS-1, SRC-2, TST-4, SCO-1. Options, **for Kyle (`S5-1`)**:
- **a.** The restore creates the database and the two roles itself, with bare
  `CREATE ROLE … LOGIN`, then `pg_restore`, then the Migrator's ordinary run. Keeps the draft's
  order.
- **b.** `pg_restore --no-privileges`, no login step at all, and the Migrator's ordinary run
  creates the logins and every grant afterwards. Smallest, and generic (SCO's preference).
  The Migrator already re-asserts everything on every run (slice 04), and the snapshot test
  proves the result.
- **c.** A new logins-only Migrator mode. Largest.

### C5-2 · BLOCKING · where the commands live, so CI runs the real one
TST-1, SCO-2, SRC-3, SRC-4, TST-14. Options, **for Kyle (`S5-2`)**:
- **a.** **One committed shell script** for each command, run on the postgres image. Compose
  runs it as a profiled one-shot service (profiles survive publish and `up` does not start
  them, SRC-4, `EXECUTED`). The drill runs **the same file** in a Testcontainers
  `postgres:18.3` container, and an app-model test ties the service's image to
  `PostgresFixture.Image`. The Migrator and API steps of a restore stay compose's: shown by
  hand, not in CI.
- **b.** A .NET mode of the Migrator, with the PostgreSQL client tools added to its image.
  Runs whole in CI; a new image to maintain.
- **c.** Compose itself in CI. Needs the images built and the CLI installed in CI.

Whichever: the output directory is mounted at run time (`-v "<dir>:/backups"`), never an
AppHost bind mount, which publishes empty and then mounts `aspire-output/`, beside `.env`
(SRC-3, `EXECUTED`). The script refuses a directory that is not a mount or that holds
`.env*`. The service needs an explicit entrypoint, `service_healthy`, publish mode only, and
flat `WithContainerFiles` (SRC-4).

### C5-3 · BLOCKING · "equal" must see the database, not only its rows
TST-3, DBS-2, SRC-9, DBS-10. The dump carries no `ALTER DATABASE` settings, no database ACL
and no role defaults. Options for the settings, **for Kyle (`S5-3`)**:
- **a.** The Migrator re-applies the database's settings on every run, as it re-applies
  grants (DBS's recommendation). One transaction kept.
- **b.** `pg_restore --create`, which carries them, but cannot run in one transaction; the
  restore drops the database if it fails.

Either way the drill adds: a schema-only dump of both sides compared, `pg_db_role_setting`
and the database ACL compared, and a "skip the Migrator" mutation.

### C5-4 · MUST FIX · the manifest, its snapshot and its checksum
DBS-3, DBS-4, TST-2, SCO-6, DBS-5, SCO-16. Fixes, no ruling needed:
- one exported snapshot: `pg_export_snapshot()`, the manifest computed in it, then
  `pg_dump --snapshot=` (DBS-3, `EXECUTED`: counts matched under writes, and the backup's
  audit row stayed out);
- the checksum with fixed `TimeZone`, `DateStyle`, `bytea_output`, `ORDER BY row::text
  COLLATE "C"` and `coalesce` (DBS-4, `EXECUTED`: equal on 18.3 and 19rc1 for all 15
  tables);
- the drill compares the restore with the **manifest**, not the live source (TST-2);
- the table list read from the catalog on both sides, and the check run just after
  `pg_restore`, before the Migrator; a backup whose latest migration the code does not know is
  refused (DBS-5); the manifest records the environment (SCO-16).

### C5-5 · MUST FIX · gpg writes plaintext before it refuses
SRC-1, TST-5, SCO-8. **`G5-2` is false as worded** (`EXECUTED`): a truncated or altered file
exits 2, but only after writing up to all of its plaintext, and `-o` leaves the file. A wrong
passphrase is refused before any output. Options, **for Kyle (`S5-4`)**:
- **a.** Decrypt to a `tmpfs` (memory only, Constitution VII), and use it only on exit 0.
- **b.** A verify pass to `/dev/null`, then a second, streaming pass.

Also: `pipefail` everywhere, and the oracle is "refused at step 1, by name, with no role,
object, key file or plaintext left" (TST-5). Pin gpg's cipher, S2K and compression flags,
and set a passphrase floor (SRC-7).

### C5-6 · MUST FIX · the key ring: ownership, what the cookie check proves, what it holds
TST-7, SRC-5, SRC-8, SCO-18. A volume a restore creates is root-owned at its root and not
initialised from the image (`EXECUTED`): the restore sets 1654, mode 0750, and backs up only
`keys/*.xml`. The old-cookie check passes falsely if both APIs share a key path, and without
the user rows (the stamp check runs once a minute): the drill gives each API its own path and
asserts the user is read. The keys are plaintext master keys that can mint cookies (SRC-8):
the runbook says so. The drill's volumes are named by the test, never the dev volume
(`S-25b` holds).

### C5-7 · MUST FIX · the mutation table
TST-6, TST-8, DBS-9, SRC-9. "Step 6 before step 5" fails only through `--exit-on-error`;
without it, `pg_restore` fills the Migrator's tables and the result looks equal (TST-6,
`EXECUTED`). The drill asserts "no tables", never only an exit code (DBS-9). Add a
forged-backup helper, and rows for: skipping the Migrator, an unknown or older migration, a
newer major version, a tampered manifest, a foreign or root-owned key ring, a dropped
database setting, a re-run after a failed restore, and a missing `pipefail`.

### C5-8 · MUST FIX · secrets: the canary, the superuser, the directory
TST-9, SCO-9, SCO-13, SCO-17, TST-15. The canary passphrase is looked for in container logs,
`docker inspect`, gpg's argv and environment (through a gpg shim, not by polling `ps`), the
manifest, the file name, the directory, the archive, audit rows and both servers' logs.
Both commands hold `POSTGRES_PASSWORD`: the README and `security.md` ("the Migrator only")
are corrected. `.gitignore` gains `backups/` and the file's extension, and the command
refuses a path inside the repository. "Must be automatable" (`environments.md`) and a
passphrase typed at a terminal: the passphrase file is the automatable path.

### C5-9 · SHOULD FIX · sessions and the setup code after a restore
SRC-6, SRC-11. A restore brings back the old security stamp, so a session revoked after the
backup works again; a backup from before enrolment reopens a spent setup code. Options,
**for Kyle (`S5-5`)**:
- **a.** Keep sessions (the commission's ruling), and the runbook says to run
  `revoke-sessions` after a restore if any session was revoked since the backup.
- **b.** Always rotate the stamp on restore: every session ends, against the ruling.
- **c.** Ask at restore.

The setup code: refuse a backup with no owner, or say so in the runbook.

### C5-10 · SHOULD FIX · scope: the audit rows and `--replace`
SCO-5, SCO-7, DBS-8. The audit rows are beyond the rulings and need migration 8
(`audit_event_kind` is an enum). **For Kyle (`S5-6`):** here, or deferred to `D17`.
`--replace`: a `TRUNCATE`-based one is refused by `append_only`; `--clean` works (DBS-8).
Constitution X and `deployment.md` ("the one routine command") argue against it. **For Kyle
(`S5-7`):** ruled out, or in.

### C5-11 · MUST FIX · the techniques and the estimate
SCO-3, SCO-4. "A restore proved by a restore" sits close to slice 04's upgrade verified by
hashes and slice 02's "proving a defence by breaking it". "Security outside the database"
sits close to slice 04's ownership against use. SCO's narrower three:
1. **authenticated encryption, checked before anything is restored**, the most new;
2. **what a logical dump does not carry**: the cluster's roles, the database's settings and
   ACL, and the key ring;
3. **one exported snapshot shared by the dump and its manifest.**

**For Kyle (`S5-8`):** accept the restatement, or keep the draft's.

**The estimate** (SCO-4): measured has run at 0.55–0.94 of logged. As drafted, about 8.4
logged for the build; with the middle cut (C5-1 b, audit deferred, no `--replace`), about
6.0 logged (4.5–5.7 measured), and 8.5–9.5 logged for the whole slice. Re-cut if the
restore step passes 3.5 h logged.

### C5-12 · SHOULD FIX · the document
SCO-10, SCO-11, SCO-12, SCO-14, SCO-15, SCO-19, SRC-10, SRC-12, TST-10 to TST-13, TST-16,
DBS-6, DBS-7, DBS-8.
- **Built against:** `security.md` has no "Secrets"; it is "Credentials". Name the frozen
  documents' corrections (`environments.md:131`, "compressed dump").
- **Obligations:** add slice 03's review deferrals, `D17` as slice 04 widened it, `S4-4`,
  the rest of slice 04's §7, and `D5`'s "back up before a migration" in the runbook.
- **Template:** say which pieces lift out; don't hard-code `portfolio_dev`, `/home/app/keys`
  or UID 1654 where a parameter would do; a catalog check that every table holds a seeded row.
- **Order:** the plain round trip green first, then encryption, then the compose services and
  the key ring. Map each spike to the step it gates.
- **Markers:** the PostgreSQL documentation is `DOCS@`, not `SOURCE`; every `EXECUTED` names
  its command. The image tag is mutable and gpg is in it by accident of its build: pin by
  digest (SRC-10).
- **The drill's servers** on compose's settings (scram, not trust); share the backup, not
  the target, for run time; show the concurrent writes overlap; define "empty" as "the
  database does not exist", checked once postgres is up (TST-10 to TST-13, DBS-6).
- **Versions:** keep the major-version check; `pg_restore` 17 restored an 18 dump into 17 and
  exited 0 (DBS-7).
- **The LOG row** sits outside a table (SCO-19).

---

## Gates after the review

| Id | Status |
|---|---|
| G5-1 | **Raised** (DBS, SRC, `EXECUTED`), with DBS-9's qualification |
| G5-2 | **False as worded** (SRC-1, TST-5, `EXECUTED`). Replaced by C5-5's fix |
| G5-3 | **Answered from source** (SRC-8). The cookie check stays in the drill |
| G5-4 | **Raised** (SRC, `EXECUTED`): file, fd and terminal |
| G5-5 | **Raised** (DBS, `EXECUTED`) |
| G5-6 (new) | A profiled service survives `aspire publish` and is not started by `aspire deploy` (SRC-4, `EXECUTED` on a throwaway AppHost). To raise again in the repo's AppHost |

## Rulings

Recorded as Kyle gives them. 2026-12-17:

| # | Ruling |
|---|---|
| S5-1 | **(b): restore the data without privileges, and let the Migrator carry the security.** The restore creates the database, then runs `pg_restore --no-privileges` with no login step. The Migrator's ordinary run creates both logins and re-asserts every grant, revoke and role default, under the passwords in `.env`. Slice 04's catalog snapshot proves the result. The "skip step 4" and "step 6 before step 5" mutations give way to "Migrator not run". The slice 04 obligation (`SCO-11`) is met by the routine, not by an order, and technique 2 is restated with S5-8 |
| S5-2 | **(a): one committed shell script per command, on the postgres image.** Compose runs each as a profiled one-shot service (`docker compose run --rm`), publish mode only, with an explicit entrypoint and `service_healthy`. The drill runs the same file in a Testcontainers `PostgresFixture.Image` container, and an app-model test ties the service's image to it. The output directory and passphrase file are mounted at run time, never declared in the AppHost, and the script refuses a directory that is not a mount or holds `.env*`. The hand-off from the restore script to the deploy is shown by hand, not in CI. **FR-9.2:** a restore is two commands, `docker compose run --rm restore` then the deploy's `up -d`, documented as one runbook step; that meets "single commands" |
| S5-3 | **(a): the Migrator re-asserts the database's own settings on every run**, beside the grants (`ALTER DATABASE … SET timezone TO 'UTC'`); the `IngestRun` migration stays. The restore creates the database itself (`TEMPLATE template0`, encoding and locale from the manifest) and keeps `--single-transaction`. The drill adds a schema-only dump of both sides compared as text, every `pg_db_role_setting` row, the ACL, encoding, locale and comment of the database compared, the restore container on a non-UTC server timezone, and the "Migrator not run" mutation |
| S5-4 | **(a): decrypt into a `tmpfs` in the restore container, and use the output only on gpg's exit 0**; on any other exit, delete it and refuse at step 1. `pipefail` in every script. Each refusal row asserts TST-5's full oracle, with separate rows for a byte in the first packet, mid-file, in the MDC and one byte short; seen failing on `gpg -d \| tar -x` without `pipefail`. `G5-2` restated as "exits non-zero after emitting plaintext; the restore holds the output until exit 0". gpg's parameters pinned (SRC-7). **Passphrase floor: six diceware words** (about 77 bits); the command refuses fewer than six words |
| S5-5 | (2026-12-20) **Sessions, (a): they survive a restore, as commissioned.** The runbook says to run `revoke-sessions` after a restore if any session was revoked since the backup. The drill gains a cookie revoked after the backup, accepted after the restore. **The setup code: refuse.** The restore stops, by name, on a backup with no owner, before anything is written; the manifest records whether there is one, and the drill gains the case |
| S5-6 | (2026-12-20) **(a): no audit rows here.** "The audit" and build step 4 are cut, and there is no migration 8. Backup and restore join `D17`'s list in the obligations, trigger real data, which says that until then the app keeps no record that a restore happened |
| S5-7 | (2026-12-20) **(a): no `--replace`.** A restore always refuses a stack that holds data; the operator runs `down -v` first, which the runbook names as destructive. The runbook says to take a fresh backup, kept outside the stack, before `down -v` |
| S5-8 | (2026-12-20) **Accepted: SCO's three techniques** (authenticated encryption checked before anything is restored; what a logical dump does not carry; one exported snapshot shared by the dump and its manifest), **the estimate** (about 6.0 logged for the build, 8.5–9.5 for the slice) **and the tripwire** (re-cut if the restore step passes 3.5 h logged) |

## Applied in the rewrite, 2026-12-20

`slice-05.md` is rewritten to the rulings and the themes. Where it departs from a finding's
wording, or settles something no ruling covered:

| Finding | What the rewrite does, and why |
|---|---|
| C5-8, SCO-13: the command refuses a path inside the repository | **It refuses what it can see**: `.env*`, a compose file, `.git` or `Portfolio.slnx` in the mounted directory. The script runs in a container and sees only the mount, so it cannot tell that some other directory is inside the clone. `.gitignore` covers that case |
| DBS-5: the restore refuses a backup with a migration the code does not know | **The Migrator refuses it**, on the `up -d`. The script has no .NET and cannot know the list (`S5-2`). The API does not start |
| DBS-5: an older backup, refuse or migrate forward | **Migrated forward**, after the check. The seat left this to Kyle, and it was not among `S5-1` to `S5-8` |
| S5-5: the manifest records whether there is an owner | By the owner table's row count, which it already holds. `backup` also warns, so it is known before the restore is needed |
| TST-13: a `portfolio_%` role makes a target non-empty | **Not checked.** The script is generic and creates no role (`S5-1`), and the Migrator repairs or refuses one it finds |
| The draft's manifest: the commit the API image was built from | **Dropped.** Nothing in the build records a commit today. The latest migration is what a restore needs |
| The draft's DoD 5: two published restores, on the same `.env` and a new one | **One, on a new `.env`**, which covers the other. It is part of the middle cut behind the 6.0 h (SCO) |
| SCO-4: the tripwire on "the restore step" | Restore is now spread over steps 1 to 3 (SCO-14), so the 3.5 h is the sum over them |
| DBS-4: compare counts only across major versions | **Not taken.** 18.3 and 19rc1 gave equal checksums, and a major upgrade is its own slice |

**New gates from the rulings:** `G5-7` (`--no-privileges` and the Migrator give back every
grant) and `G5-8` (a `tmpfs` through publish). `G5-5` was raised with the roles made first, so
step 1 raises it again in `S5-1`'s order.

## Round 2 — the rewrite, 2026-12-20

**Seats (2):** database (`slice-05-r2-seats/dbs.md`) and test design
(`slice-05-r2-seats/tst.md`), on `slice-05.md` at `edb18ff`. **Findings:** 19 (MUST FIX 8,
SHOULD FIX 9, NOTE 2; none blocking). **Verdict:** the restore works in the order written, and
`S5-1` holds: after `--no-privileges` and the real Migrator, grants and schema are identical,
and the one thing missing is the `timezone` setting that `S5-3` adds. The defects are in what
happens after a failed check, in what "gpg exited 0" proves, and in rows of the drill that
could not fail as written.

**Status: ruled, and applied to `slice-05.md`, 2026-12-20.** The table gives each finding's
disposition.

| Finding | Severity | What changed in `slice-05.md` |
|---|---|---|
| R2-DBS-1 | MUST FIX | A restore that failed its check leaves a database that `up -d` then serves (`EXECUTED`). **Ruled `S5-9`** |
| R2-TST-1 | MUST FIX | gpg exits 0 on a file that was never encrypted (`EXECUTED`), so a forged backup passes step 1. Step 1 and the read-back require exit 0 **and** `DECRYPTION_OKAY` and `GOODMDC` from `--status-fd`. Strengthens `S5-4`. A row for it; `G5-2` restated |
| R2-TST-2 | MUST FIX | Six words on six lines pass the floor, and the first word alone then decrypts; a CRLF or BOM file encrypts under a phrase nobody can type (`EXECUTED`). One rule in both scripts: strip one line ending, require one line of printable ASCII, count that string's words, give gpg that same string. Refuse a directory at the passphrase's path. Six rows |
| R2-TST-3 | MUST FIX | The scripts reach the service by `ContainerFile { SourcePath }` only; the other two forms publish an empty mount or let Compose rewrite the script's variables (`EXECUTED`). Entrypoint `bash /ops/<script>` |
| R2-TST-4 | MUST FIX | Nothing notices a missing `tmpfs`. Each script refuses a work directory that is not one, with a row. The app-model test publishes in process to a temporary folder, with no CLI (`EXECUTED`), and asserts the file. The drill runs the scripts by `exec` in a live container. **Ruled `S5-10`** |
| R2-TST-5, R2-DBS-6 | MUST FIX | `pg_dump` writes a random `\restrict` token, so the schema comparison is always red. A fixed `--restrict-key`, in the drill and by hand (`EXECUTED`: equal) |
| R2-TST-6, R2-DBS-5 | MUST FIX | Four rows corrected: the damaged dump is **one byte short** (a flipped byte can restore with exit 0); "the Migrator not run" expects `42704` from the snapshot; the key-ring row raises one log level to see its reason; a wrong passphrase and a changed first packet share one message. Step 6 says it does not check the schema |
| R2-TST-7 | MUST FIX | `set -euo pipefail` and `ON_ERROR_STOP`, not `pipefail` alone (`EXECUTED`). Malformed manifest lines refused. The target server defaults to another locale. `backup` refuses an empty key ring, and step 7 compares names with the manifest. Rows for: a value changed with the count unchanged, an empty checksum, the locale ignored, a re-run after a failed step 5, the key ring's two cases, and `backup`'s own refusals |
| R2-DBS-2 | SHOULD FIX | A deploy during a backup can stall both, with no migration pending (`EXECUTED`). `--lock-wait-timeout` on `pg_dump`, `lock_timeout` in the manifest's session; the runbook says "not during a deploy" |
| R2-DBS-3 | SHOULD FIX | An older backup is migrated forward in the server's zone. The Migrator's own connection sets `Timezone=UTC` (`EXECUTED`); the database setting stays beside the grants |
| R2-DBS-4 | SHOULD FIX | On a new volume the healthcheck can pass before TCP is up (`EXECUTED`). The scripts wait on `pg_isready -h` with a deadline |
| R2-TST-8 | SHOULD FIX | The canary is invisible in a compressed dump (`EXECUTED`): scan `pg_restore -f -` of it. Two rows that show the canary test failing |
| R2-TST-9 | SHOULD FIX | A `pg_dump` shim commits one row first, so the concurrent-writes test and its mutation are deterministic |
| R2-TST-10 | SHOULD FIX | Signing out rotates the stamp too (`SOURCE`), so the runbook line covers sign-out as well as revocation, and `reset-owner` for a lost passkey. Within `S5-5` |
| R2-TST-11 | SHOULD FIX | `restore` takes the file's name as a required argument. A row with two backups present |
| R2-TST-12 | SHOULD FIX | The digest pin and gpg test go in step 1; the image constant in a file both test projects link |
| R2-DBS-6 (rest), R2-TST-13 | NOTE | `x.*::text` in the checksum; a line-based manifest, as the image has no `jq`; `bash`, not `sh`; a private directory inside the `tmpfs`; the container's user is root |

**Gates.** Raised by execution: `G5-5` in `S5-1`'s order, `G5-7`, `G5-8`, and the second half of
`G5-3`. `G5-2` holds but is not enough (R2-TST-1). Still to show: `G5-6` in this repository's
AppHost, and `G5-9`, which the drill's settings avoid.

**The departures above** were judged sound by both seats, on the condition R2-TST-7 states.

### For Kyle (round 2)

| # | Question | Options | Proposed |
|---|---|---|---|
| S5-9 | What a failed restore leaves behind (R2-DBS-1) | (a) Restore into a working database name, renamed as the last step, so nothing exists under the real name until every check has passed; the script drops a leftover working database when it starts. (b) Keep the real name, and drop the database when step 6 or 7 fails; a killed script still leaves it. (c) A runbook line only | **(a)**, shown by `EXECUTED`: a failed check left nothing under the real name, and the re-run passed without `down -v`. A failure while writing the key ring still needs `down -v` |
| S5-10 | Whether CI runs the two services under Compose (R2-TST-4) | (a) CI asserts on the published file only; running them under Compose stays a hand check. (b) CI also runs one backup and one restore by `docker compose run` on that file. `S5-2` turned down Compose in CI because it needed the CLI and the built images; these two services need neither | **(b)**, dropped to (a) if the tripwire nears |

### Ruled, 2026-12-20 (round 2)

Kyle took both proposals:

| # | Ruling |
|---|---|
| S5-9 | **(a): restore into `<database>_restoring`, renamed as the last step.** A target is empty when the database does not exist under its real name and there is no key file, so an existing empty database is now refused. A leftover working database is dropped when the script starts |
| S5-10 | **(b): CI also runs one backup and one restore under Compose**, on the file published in process, under the test's own project name. Dropped to (a) if the tripwire nears. The published file gives its volumes no fixed `name:`, so the project name scopes them (`EXECUTED 2026-12-20`, by reading `aspire-output/docker-compose.yaml`); the test asserts it |
