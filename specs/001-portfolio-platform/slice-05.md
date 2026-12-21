# Slice 05 — backup and restore, proved by a restore, over invented balances

## The commission

**Recorded here, in this repository, 2026-11-16.** Slices are commissioned and gated in
this repository (planning `D-043`, 2026-10-20), as slices 03 and 04 were.

**Commissioned by Kyle, 2026-11-16,** after slice 04's gate had decided STOP
([`slice-04-assessment.md`](slice-04-assessment.md) §6). Kyle reopened it for two reasons:
the backup is the largest item left before the first real balance (slice 03, "Before the
first real balance" 2, `D5`), and it is a piece any project started from this one would
need. Four rulings the same day, each chosen from options put to Kyle:

| Ruling | Kyle's choice | The options it was chosen from |
|---|---|---|
| How much | **On demand:** a backup command and a restore command, run by hand from the host, and the restore drill as a test. No schedule, no retention, no offsite copy | On demand; on demand and scheduled with retention; all of that and an offsite copy |
| What a backup holds | **The database and the key ring.** Sessions survive a restore. The file holds a signing key, so it is a credential | The database only; the database and the key ring; both and the deploy parameters |
| Encryption | **Encrypted with a passphrase Kyle holds.** A restore refuses a wrong one | Encrypted with a passphrase; plain for now, with encryption a gate before the first real balance; let the review decide |
| Format | **Logical, `pg_dump`**, restorable into a newer PostgreSQL major version | Logical; a physical copy of the stopped volume; both |

**Data, and who builds:** as slice 04. Invented data only; the agent builds, under the same
gate.

**Reviewed, 2026-11-16** ([`../review/slice-05-committee.md`](../review/slice-05-committee.md)).
Four seats (DBS, SRC, TST, SCO) read the first draft, with 57 findings in 12 themes (`C5-1` to
`C5-12`). Kyle ruled `S5-1` to `S5-8` on 2026-12-17 and 2026-12-20. **This document is the
rewrite to those rulings, 2026-12-20.** A sentence citing `C5-n`, `S5-n` or a seat finding
(`DBS-n`, `SRC-n`, `TST-n`, `SCO-n`) points there for its evidence. Where the rewrite departs
from a finding's wording, that file says so under "Applied in the rewrite".

**Reviewed again, 2026-12-20** (round 2, the same file, "Round 2"). Two seats read the rewrite
and ran it as prototypes: 19 findings, none blocking (`R2-DBS-1` to `R2-DBS-6`, `R2-TST-1` to
`R2-TST-13`). Kyle ruled `S5-9` and `S5-10`. Their fixes are applied below.

**Code review of PR 119, 2026-12-20:** six findings, all applied below as recommended: the
shared-snapshot mutation made able to go red, step 3's refusals given their own targets, gpg's
home kept in the work directory, the locale provider carried through, the work directory's size
stated and a full one named, and the backup file made `0600` with an owner the operator gives.

**Status: BUILT (2026-12-21), and assessed in [`slice-05-assessment.md`](slice-05-assessment.md). The gate is decided: STOP.** Claims about
PostgreSQL, Docker, gpg and Aspire carry `D-029` markers; an `INFERRED` claim the design
rests on is a gate (below).

**What this slice is for, by the gate's rule** (a slice is for a technique, not because the
next feature is obvious). Three techniques, stated narrowly (`S5-8`):

1. **Authenticated encryption, checked before anything is restored.** gpg releases plaintext
   before it finds a file was altered (`C5-5`, `EXECUTED`), and exits 0 on a file that was never
   encrypted (`R2-TST-1`, `EXECUTED`). So the restore holds the output in memory until gpg has
   said, by name, that it decrypted and authenticated it.
2. **What a logical dump does not carry:** the cluster's roles, the database's own settings and
   privileges, and the key ring. Each needs a named owner, or a restore loses it silently.
3. **One exported snapshot shared by the dump and its manifest,** so a backup taken while the
   API writes can be checked when it is restored.

**Not counted again.** The mutation table is slice 02's "proving a defence by breaking it".
The canary is slice 03's. The convergent login routine, and verifying by hashes, are slice
04's (`SCO-3`). This slice uses all four and claims none.

**Method:** `D-029`. **Built by:** the agent. **Estimate** (`S5-8`): about **6.0 logged agent
hours** for the build and the assessment, and **8.5–9.5** for the whole slice. **The
tripwire:** stop and re-cut if the work on `restore`, summed over steps 1 to 3, passes **3.5 h
logged**. `LOG.md` states that sum in each of those rows. The estimate was set before round 2,
whose fixes add work, so it is likely low; the tripwire is unchanged. **Ends in:** a written assessment
and a full stop.

**Built against:** `spec.md` FR-9.1, FR-9.2; `deployment.md` "Operations"; `environments.md`
"Backup and restore"; `testing.md` (the round trip); `security.md` "Credentials", "Database",
"Repository hygiene" and "Verification"; constitution VII, IX and X. This slice corrects
`environments.md` "Backup and restore" ("a compressed dump" is an encrypted archive that also
holds the key ring) and `security.md` "Database" and "Verification". It leaves the rest of the
frozen documents alone.

---

## What the slice is

**Two container scripts, one test class that is the drill, three additions to the Migrator, and
a runbook.**

### Where the commands live (`S5-2`)

**One committed shell script per command**, `backup.sh` and `restore.sh`, run on the postgres
image. It ships `pg_dump`, `pg_restore`, `gpg` 2.4.7, `tar` and `mountpoint` (`EXECUTED
2026-11-16: docker run --rm postgres:18.3 sh -c 'command -v …; gpg --version'`).

- **In the published stack** each is a one-shot compose service, run by `docker compose run
  --rm`. It is declared by the AppHost in publish mode only, with:
  - a **profile**, so `up` and `aspire deploy` never start it (`G5-6`);
  - an **explicit entrypoint**, `bash /ops/<script>`. The image's own starts a second server when
    the first argument begins with `-` (`SRC-4`), and Compose ignores a file mode, so the script
    is not run directly;
  - **the scripts and the checksum's SQL as `ContainerFile { SourcePath = … }`**, the one form
    that publishes them whole. A source path on `WithContainerFiles` publishes an empty bind
    mount, and inline contents have every `$VAR` replaced by Compose (`R2-TST-3`, `EXECUTED`);
  - `service_healthy` on `postgres`, no dependency on the Migrator, and no restart policy;
  - a **`tmpfs` work directory**, in which every plaintext is staged (`G5-8`). **Its size is one
    value in the AppHost: 64 MB while the data is invented.** A restore holds the decrypted
    archive and its unpacked parts at once, so the size must be at least **twice the backup
    file**, plus a margin; the runbook says how to raise it.
- **In CI** the drill runs **the same files** in a Testcontainers container of
  `PostgresFixture.Image`, kept alive and driven by `exec`, the only way to see into its
  `tmpfs` (`R2-TST-4`).
- **An app-model test publishes in process** to a temporary folder, with no Aspire CLI and no
  Docker (`R2-TST-4`, `EXECUTED`), and asserts **the published file**: the image, entrypoint,
  profile, `tmpfs`, `service_healthy`, no restart policy, mounts and environment names; the
  scripts as `configs` with `file:`; and no `BINDMOUNT` variable. The image is the postgres
  resource's and the fixture's, one constant in a file both test projects link.
- **CI also runs both services under Compose, once** (`S5-10`), on that same published file, with
  placeholder values for the other services' variables: a small seed, `docker compose run --rm
  backup`, the test project's volumes removed, `run --rm restore`, and the two manifests equal.
  The project name is the test's own, which scopes its volumes. The test first asserts that the
  file gives no volume a fixed `name:`, so the developer's can never be mounted (`S-25b`). If the
  tripwire nears, this is the first thing to cut, back to a hand check.
- **The image** is pinned by digest, in one place, because the tag is mutable and gpg is in it
  by accident of its build (`SRC-10`). A test asserts gpg 2.4.x is there.
- **The scripts hold nothing of this application's.** The database name, the directory of extra
  files, its pattern, owner and modes, the environment's name and the table that must not be
  empty all come from the service's environment.

**The two host paths are mounted when the command runs**, `-v "<dir>:/backups"` and `-v
"<file>:/run/passphrase:ro"`, and never declared in the AppHost. A declared bind mount
publishes as an empty variable, and Compose then mounts `aspire-output/`, beside `.env`
(`SRC-3`, `EXECUTED`). Each script **refuses**, saying why, when `/backups` is not a mount
point, or holds `.env*`, a compose file, `.git` or a solution file. `backup.sh` also refuses
a directory it cannot write to. Both refuse a key volume that is not mounted: a restore would
otherwise write the key ring into its own container and report success (added in build step 3).

**Each script also refuses a work directory that is not a `tmpfs`.** Otherwise a lost mount would
stage the plaintext on disk and nothing would notice (`R2-TST-4`). It works in a private
directory inside it.

**A full work directory is its own error, never another step's.** Before step 1, `restore.sh`
refuses when the work directory's free space is under twice the file's size, naming both. gpg
writes about the file's size, as nothing is compressed. If any step then fails while the work
directory is full, either script says so, by name, in place of that step's message. Otherwise a
dump that outgrew the `tmpfs` would be reported as a wrong passphrase or an altered file.

**The backup file is the operator's, and no one else's.** `backup.sh` runs under `umask 077`, so
the `.partial` and the final file are mode `0600`. It then gives both to `BACKUP_OWNER`, a
`uid:gid` passed with `-e` when the command runs; the runbook passes the operator's own. Without
it, the file stays root's, still `0600`, and the script says so. On a Linux host a bind-mounted
file is otherwise root's and readable by every local account.

**Both commands run as `postgres`** in the database, and as root in their container, which the
key files' ownership needs. They hold `POSTGRES_PASSWORD` in their environment, as the
Migrator does. A restore creates a database, so it needs the superuser. The backup only reads;
a read-only login for it is deferred (below).

**Every script runs `bash` with `set -euo pipefail`, and every `psql` has `ON_ERROR_STOP=1`.**
`pipefail` alone does not stop a script, and `psql` exits 0 after an SQL error (`R2-TST-7`,
`EXECUTED`). `bash` is named because the image's `sh` is `dash`.

**Each script waits for the server** with `pg_isready -h <host>` and a deadline. On a new volume
the healthcheck, which uses the local socket, can pass just before the server takes network
connections (`R2-DBS-4`, `EXECUTED`).

### The passphrase (`S5-4`)

- It is read by the script, from the mounted file or the terminal, and handed to gpg on a file
  descriptor. It is **never** in `.env`, the deploy state, the compose file, a log, the manifest,
  the environment or a process's arguments (`G5-4`). The mounted file is the path that can be
  automated; at the terminal, `backup.sh` asks twice.
- **One rule for its form, in both scripts** (`R2-TST-2`): strip one trailing LF or CRLF, then
  refuse anything but **exactly one line of printable ASCII**. That same string is what is
  counted and what gpg is given. gpg itself reads only a file's first line, so six words on six
  lines would encrypt under one; and a BOM or a carriage return would encrypt under a phrase
  nobody can type (`EXECUTED`).
- A `/run/passphrase` that is not a regular file is refused: Docker makes a directory there when
  the host's file is missing. So is having neither a file nor a terminal.
- **`backup.sh` refuses fewer than six words.** gpg 2.4 has no memory-hard derivation, so the
  passphrase carries the protection (`SRC-7`). The script counts words. It cannot tell whether
  they were chosen at random, so the runbook says to use diceware. `restore.sh` has no floor.
- **gpg's parameters are written out**, so the file does not depend on the host: `--s2k-mode 3
  --s2k-digest-algo SHA512 --s2k-count 65011712 --s2k-cipher-algo AES256 --cipher-algo AES256
  --compress-algo none --no-symkey-cache`, with `--pinentry-mode loopback`.
- **gpg's home is in the private work directory** (`GNUPGHOME`), and each script runs `gpgconf
  --kill gpg-agent` on exit, success or failure. gpg 2.4 otherwise writes `~/.gnupg` and leaves
  an agent running, which a kept container carries from one run to the next, and which the
  drill's `docker diff` would see (`INFERRED`, step 2 shows it).

### `backup`

One command, against the published stack while it runs. Each step is logged by name:

1. **Open the snapshot.** One session begins `REPEATABLE READ, READ ONLY` and calls
   `pg_export_snapshot()`. It stays open until `pg_dump` exits, and sets a `lock_timeout`.
2. **The manifest**, computed in that session:
   - the server's and `pg_dump`'s versions, the time, the environment's name and the database's;
   - the latest migration;
   - the database's encoding, locale provider and locale, with the ICU locale when the provider
     is `icu`;
   - each table's row count and checksum, over every table in every non-system schema, the list
     read from the catalog;
   - the key ring's file names, added after step 4.

   It holds **no** password, key or row. It is line-based, as the image has no `jq`, and both
   scripts refuse a table's line that is not a count and 32 hex digits. Otherwise a checksum
   that failed on both sides would compare equal (`R2-TST-7`).
3. **The database**, by `pg_dump --format=custom --snapshot=<id>`. The dump and the manifest
   then agree under writes (`DBS-3`, `EXECUTED`). With `--lock-wait-timeout`: a deploy at the
   wrong moment, even with no migration pending, makes a three-way wait that PostgreSQL cannot
   see, because one side of it is the script (`R2-DBS-2`, `EXECUTED`). The backup then fails
   cleanly and the deploy goes on.
4. **The key ring**, only `keys/*.xml`, from `portfolio-dev-keys` mounted read-only. The ring
   gains a key about every 87 days, three days before that key is used, so taking it a moment
   apart from the dump is safe (`SRC-8`, `SOURCE@dotnet/aspnetcore@547fc16`). **An empty ring is
   refused.**
5. **Encrypt** the three parts as one archive, to a `.partial` name in `/backups`.
6. **Read it back:** decrypt to `/dev/null`, by `restore` step 1's test, and then rename it. The name carries the UTC
   time and the latest migration. A failure leaves no file under the final name.

A backup whose owner table is empty is written **with a warning** that it cannot be restored
(`S5-5`).

**The checksum has one definition**, in one SQL file that both scripts and the drill use
(`DBS-4`, `EXECUTED`: equal on 18.3 and 19rc1 for all 15 tables):

```sql
SET TimeZone='UTC'; SET DateStyle='ISO, YMD'; SET IntervalStyle='postgres';
SET bytea_output='hex'; SET extra_float_digits=1;
SELECT count(*), md5(coalesce(string_agg(x.*::text, E'\n' ORDER BY x.*::text COLLATE "C"), '')) FROM <table> x;
```

`x.*`, not `x`: in a table with a column named `x`, `x::text` is that column (`R2-DBS-6`).

### `restore`

**Two commands, documented as one runbook step**, which meets FR-9.2 (`S5-2`): `docker compose
run --rm restore <file>`, then the deploy's own `up -d`. The file's name is **required**, and
must be in `/backups`; the script never picks one (`R2-TST-11`). The first starts `postgres` and nothing else.
On a new volume the server takes the `.env` file's `POSTGRES_PASSWORD`, which need not be the
one the backup was taken under.

**The script**, each step logged by name:

1. **Decrypt and verify.** Decrypt into the `tmpfs`. **Nothing reads the output until gpg has
   exited 0 and its `--status-fd` has said both `DECRYPTION_OKAY` and `GOODMDC`.** Exit 0 alone
   is not enough: gpg gives it, under any passphrase, for a file that was never encrypted
   (`R2-TST-1`, `EXECUTED`). Otherwise delete the output and refuse. A wrong passphrase and a
   file altered in its first packet look the same to gpg, so they share one message.
2. **Read the manifest.** Refuse:
   - a backup from a newer PostgreSQL major version than the server's. `pg_restore` itself does
     not refuse one (`DBS-7`, `EXECUTED`);
   - a backup from another environment (constitution X);
   - a manifest that names no key file, as `backup` never writes one (added in build step 3);
   - **a backup with no owner** (`S5-5`): the manifest's row count for the owner table is 0. It
     would reopen a spent setup code. A manifest with no line for that table is refused too.
3. **Check the target is empty.** The database does not exist under its real name, and the keys
   volume has no file under `keys/`. Otherwise refuse, and say which. **There is no `--replace`**
   (`S5-7`). Then drop a **working database** left by an earlier failed restore, if there is one.
4. **Create the working database** (`S5-9`), `<database>_restoring`: `TEMPLATE template0`, with
   the encoding, locale provider and locale from the manifest, and the ICU locale when there is
   one. The checksum orders by `COLLATE "C"`, so it cannot see a provider lost here.
5. **`pg_restore --no-privileges --single-transaction --exit-on-error`** into it (`S5-1`). A
   failure leaves no object behind (`DBS-9`, `EXECUTED`).
6. **Check** it against the manifest: the encoding, locale provider and locale, the latest migration, and the row
   count and checksum of every table in **either** the manifest or the catalog. Any difference is
   a failed restore, named. This compares rows, not the schema: that a file's schema is the one
   backed up rests on step 1, and the drill compares it.
7. **Write the key ring**, and refuse if the names written are not the manifest's. The volume's
   root and `keys/` are set to `1654:1654`, the root to mode `0750` and each key file to `0600`,
   as the API's image leaves them. A volume first written by this container is otherwise root's
   (`SRC-5`, `EXECUTED`).
8. **Rename the working database to its real name, last.** Until then nothing exists under the
   name the application uses, so no failure above can be served by the next `up -d` (`R2-DBS-1`,
   `EXECUTED`).

**After a failure at steps 1 to 6, run it again:** nothing needs removing. After one at step 7 or
8, key files are there, which step 3 refuses: `down -v`, then again. In either case **not `up
-d`**, which would start a new, empty application.

**Then `up -d`**, or `aspire deploy` on a new machine (build step 4). The Migrator:

- **runs on its own connection in UTC** (`R2-DBS-3`), because an older backup is migrated before
  the database's setting is back, and a pooled session keeps the server's zone (`EXECUTED`);
- **refuses a database holding a migration it does not know**, before anything else. This is
  new here: the script has no .NET and cannot know the list. The API does not start, because it
  waits for the Migrator to succeed. An **older** backup is migrated forward, which is why step
  6 comes before the Migrator (`DBS-5`);
- creates both logins, re-asserts every grant, revoke and role default, and sets both passwords
  from `.env`. **So a backup restores onto a new machine with new generated passwords**
  (`G5-5`);
- **re-asserts the database's own settings** (`S5-3`): `ALTER DATABASE … SET timezone TO
  'UTC'`, new here, beside the grants. The `IngestRun` migration that first set it stays.

Until the Migrator has run, some revokes from `PUBLIC` are missing. The API is not running
then, and only `postgres` can sign in.

**Sessions survive** (`S5-5`): a session from before the backup is still signed in, within its
seven days. So is one **revoked after** the backup, because the restore brings back the old
security stamp. **Signing out is a revocation too** (`R2-TST-10`, `SOURCE`). The runbook says what
to do.

**What a restore needs:** the backup file, its passphrase, and the repository's compose files.
**What it does not need:** the old passwords or a setup code.

### The drill: one test class, red for each way a backup is useless

In Integration, on Testcontainers, so it runs in CI (FR-9.2: "verified by a test").

**The setting:**
- **Both servers run on the compose file's settings**: `scram-sha-256` for host and local, where
  the image's default is trust (`TST-10`). An app-model test ties the values to the AppHost's.
- **The target server runs on `timezone=Pacific/Kiritimati`.** On the image's UTC default, a
  lost `timezone` setting shows nowhere (`DBS-2`, `EXECUTED`). **Its default locale is `C`**, so a
  restore that ignores the manifest's locale shows too (`R2-TST-7`, `EXECUTED`). It is started
  **without** the fixtures' `WithDatabase`, which would do step 4's work for it.
- **The seed** leaves every table non-empty and every sequence used, and a catalog check fails
  when a table added later has no seeded row (`SCO-12`). It writes the tables the app never
  does as `postgres`.
- **Each API has its own key directory.** The restored API's is empty until it is filled with
  the files the restore wrote, and its stamp check runs on every request, so the cookie check
  reads the restored user (`TST-7`).
- **Volumes and containers carry the test's own names**, and are removed on failure too. The
  developer's volumes are never mounted (`S-25b`).
- **`/backups` is a volume under a test name**, not a bind mount, whose files would be root's.
  The drill passes `BACKUP_OWNER` and asserts the file's owner and mode `0600`, listed from a
  container.
- **One real backup is shared** by the class. Rows refused at steps 1 and 2 share one target and
  each asserts it pristine before and after. **Each step 3 row sets up its own non-empty target**
  (the database, a key file, the Migrator's run) and asserts it unchanged after. Later rows get
  their own (`TST-11`).
- **One small source database uses the `icu` provider**, for the provider row alone. The main
  round trip stays on the image's libc default, as the published stack is.

**The round trip:** back up and restore through the real scripts, run the built Migrator, start
the API. **Equal means:**
- every table's count and checksum, against the **manifest**, not the live source;
- `pg_dump --schema-only` of both sides, as text: tables, views, functions, triggers,
  constraints, indexes, comments and grants (`G5-7`). With a fixed `--restrict-key`, since
  `pg_dump` otherwise writes a random token and no two dumps are equal (`R2-TST-5`,
  `EXECUTED`). No line is filtered;
- the database's own state on both sides: every `pg_db_role_setting` row, its ACL, encoding,
  locale provider, locale and comment;
- each login's catalog snapshot, equal to `ExpectedPrivileges`;
- each sequence's next value above the highest in use;
- the Migrator's output says `Applying 0 migration(s)`;
- the key ring's file names equal the manifest's, with the owner and modes of step 7, listed
  from a container;
- a cookie from before the backup, revoked after it: the source refuses it (`401`), then the
  restored API accepts it (`S5-5`). One owner has one stamp, so this is one cookie at two times;
- a passkey sign-in.

**Under concurrent writes:** a test-only `pg_dump` shim, first on `PATH`, commits one row and then
runs the real `pg_dump`. The write is then certain to fall between the snapshot and the dump, and
the restore's step 6 must pass (`R2-TST-9`). This shows the **dump** reads the snapshot. The
manifest is computed at step 2, before the shim writes, so that it reads the snapshot too is shown
by its mutation row, not here.

**Seen failing.** A forged-backup helper, in the test project only, decrypts a real backup,
changes one thing and re-encrypts it, so the change reaches the step that must catch it
(`TST-8`). "Refused" in the rows for steps 1 to 3 means **all** of: a non-zero exit; the step
and the cause named; no later step logged; the target's roles, databases, objects and key files
unchanged; and nothing left in the work directory, listed by `exec`, or elsewhere in the
container, by `docker diff`. Never the exit code alone.

| Mutation | Must fail with |
|---|---|
| One byte short | Refused at step 1 |
| One byte changed: in the first packet; mid-file; in the last 22 bytes (three rows) | Refused at step 1 |
| A wrong passphrase | Refused at step 1, with the same message as a changed first packet |
| The same archive packed by `gpg --store`, never encrypted | Refused at step 1. Seen failing on a check of the exit code alone |
| The script with `gpg -d \| tar -x` and no `pipefail`, one byte short | The "refused at step 1" row goes red. This is the reason that row exists |
| The passphrase file: five words; six words on six lines; a BOM; empty; a directory (five rows) | `backup` refuses it, by name |
| The passphrase file ends in CRLF | **Passes**: the typed phrase opens the backup |
| The work directory is not a `tmpfs` | Refused before step 1, by both scripts |
| A work directory smaller than twice the file; a `tmpfs` that fills during `backup` | `restore` refused before step 1, naming the space; `backup` names the full work directory, not step 3's error alone. Neither says "wrong passphrase" |
| gpg's home left at its default, or the agent left running | A refused row's `docker diff` shows `/root/.gnupg` |
| `backup` without its `umask`; `BACKUP_OWNER` given and ignored | The file's mode is not `0600`; its owner is root |
| `backup` into `/backups` not mounted; holding `.env`, a compose file, `.git` or `Portfolio.slnx`; not writable | Refused, by name, with no file written |
| `backup`'s read-back fails | No file under the final name |
| `backup` with an empty key ring | Refused |
| No file named; a file not in `/backups`; two backups there, the older one named | Refused; refused; the **named** one is restored |
| A manifest from a newer major version; from another environment | Refused at step 2 |
| A backup taken before enrolment | `backup` warns; refused at step 2, naming the missing owner |
| A manifest with an empty checksum | Refused at step 2 |
| A non-empty target: the database exists, even with nothing in it; only a key file | Refused at step 3 |
| The Migrator run before the restore | Refused at step 3, not merged into the Migrator's tables (`TST-6`) |
| The dump inside a valid archive, one byte short | Step 5 fails, with no object left. Pins `--single-transaction`: without it, 22 objects are left (`R2-TST-6`, `EXECUTED`). Not a flipped byte, which can restore with exit 0 |
| The working database created without the manifest's locale; without its locale provider, from the `icu` source | Step 6 names it (two rows) |
| A table's rows left out; a row count changed in the manifest; **one value changed, the count the same** | Step 6 names the table |
| A table only in the target | Step 6 names the table |
| The manifest computed in a fresh session **after the dump**, with the `pg_dump` shim | Step 6 fails a good backup: the manifest holds the shim's row and the dump does not. A fresh session at step 2 would miss the row as the dump does, and the row could not go red |
| The checksum without its `SET`s, or without `coalesce` | Its own test, under a non-UTC zone and over an empty table |
| A key file missing from the archive | Step 7 names it |
| **A restore that failed at step 6, then the Migrator** | The rejected rows are not under the real name (`S5-9`). Seen failing on a restore straight into the real name |
| A restore that failed at step 5 or 6, run again with a good file | **Passes**, with nothing removed first |
| A restore that failed at step 7, run again | Refused at step 3; after the volumes are removed, it passes |
| The triggers left out of the restore | The schema comparison names `audit_event_append_only` |
| The Migrator not run | The API login refused with `28P01`, and the catalog snapshot fails with `42704`, no such role |
| The Migrator without its database settings | The database-state comparison names `timezone` |
| The Migrator without UTC on its own connection | Its session's zone, on the target server with the setting absent |
| A backup from a migration this build does not know | The Migrator refuses, by name |
| A backup from one migration back | **Passes**: checked at step 6, then migrated forward |
| The API given no key ring, or another stack's | The old cookie refused, the log saying `Unprotect ticket failed`. The test sets `Microsoft.AspNetCore.Authentication` to `Information`; the app's own levels hide that line |
| The key ring written as root | The owner listing |
| The passphrase given to gpg as an argument; `set -x` in a script | The canary test finds it: in the shim's record; in the container's output |

Each row records how it was seen failing, by commit or by a switch that exists only in the test.

**No secret leaks** (`TST-9`). A canary passphrase, and canary passwords for all three logins,
are looked for in every encoding `SecretScan` knows, in:
- every container's output and `docker inspect`. `POSTGRES_PASSWORD` in the environment of the
  two commands and the server is accepted, and the test pins that;
- the arguments and environment of every gpg call, recorded by a test-only `gpg` shim first on
  `PATH`. Polling `ps` would be a race. The same one exception holds;
- the manifest, the file's name, the output directory, the key files, and the dump **as
  `pg_restore -f -` prints it**. Its data is compressed, so a scan of the bytes finds nothing
  whatever it holds (`R2-TST-8`, `EXECUTED`);
- both servers' logs.

**What CI does not show**, and the hand run below does: the hand-off from `restore` to the
deploy, and the passphrase typed at a terminal.

**Published, by hand:** a backup of the running stack, `down -v`, and a restore **with a new
`.env`**, so new passwords. Recorded after it: the catalog snapshots, the schema and
database-state comparisons, step 6's output, the saved session still signed in, a passkey
sign-in, and slice 04's check script. Also that `up -d` starts neither command's service.

### The runbook

README "Backup and restore":

- the commands, as run, and where the file goes: **outside the repository**;
- **the file is a credential.** Once decrypted it holds the key ring in plaintext, and those
  keys, with the security stamp beside them, can mint the owner's session (`SRC-8`). A stolen
  file can be attacked offline for ever;
- six diceware words, where they are kept, and that losing them loses the backup;
- **back up before a deploy that applies a migration** (`D5`, and `deployment.md`'s upgrade
  path), and **never during any deploy**: the two can block each other, and the backup then fails;
- **before `down -v`, take a fresh backup** and keep it outside the stack (`S5-7`). `down -v` is
  the one routine command that destroys data;
- after a restore, run `revoke-sessions` **if you signed out, or revoked sessions, since the
  backup** (`S5-5`), and `reset-owner` if a passkey was lost since, because it comes back too;
- after a failed restore: **do not run `up -d`**. Run the restore again, after `down -v` if it
  says key files are there. A newer backup than the code: restore with the matching commit;
- the passphrase file is one line of plain text. Windows line endings are accepted;
- the commands pass `-e BACKUP_OWNER="$(id -u):$(id -g)"`, so the file is the operator's, mode
  `0600`. On Docker Desktop the host's own permissions on the folder are what protect it;
- the work directory's size, 64 MB, and the memory it takes: it must be at least twice the
  backup file. When the data is real, raise it in the AppHost before the backup outgrows it.
  A restore says so when it is too small;
- the corrections: the logins table's "the Migrator only", and the line that says a restore
  runs the Migrator **first**. It runs it after the data.

---

## What the slice is not

- **No real data** (Kyle, 2026-11-16). Invented balances only. Admitting the first real
  balance stays its own commission.
- **No schedule, no retention, no offsite copy** (Kyle, 2026-11-16). Trigger: the first real
  balance. Two things wait with it: a **read-only login** for the backup (`SCO-9`), and
  **encrypting to a public key**, so that a host with a schedule holds nothing that decrypts
  (`SCO-17`).
- **No deploy parameters in the backup** (Kyle, 2026-11-16). The Migrator makes them unneeded.
- **No physical backup and no point-in-time recovery** (Kyle, 2026-11-16).
- **No restore over existing data, and no `--replace`** (`S5-7`). The operator removes the
  volumes first.
- **No audit rows** (`S5-6`), so no new migration. Until `D17` is built, **the app keeps no
  record that a restore happened**.
- **No PostgreSQL major upgrade.** A logical dump makes one possible; doing it is its own
  slice.
- **No export** (FR-9.4, FR-6.5). A backup is for this application to read back, not a format
  for the user to take elsewhere.
- **No template is extracted here.** The pieces are written so that one can be: the two scripts,
  the manifest, the checksum, the passphrase handling and the drill's shape.

---

## The build

Each step merges green, as slices 01–04 did. The plain round trip is green before anything is
encrypted (`SCO-14`), and **no plaintext backup command reaches the compose file**.

0. **What is still to be shown:** `G5-6`, in this repository's AppHost, before step 3. The two
   reviews' probes answered the rest.
1. **The round trip, unencrypted, in tests only.** The shared snapshot, the manifest and the
   checksum; every step of the restore but 1 and 7; the Migrator's three additions; the seed check;
   "equal", but for the key ring and the sessions; the concurrent write. The image's digest pin,
   its shared constant, and the gpg version test.
2. **The encryption.** gpg, the passphrase's form and floor, the `tmpfs` and its refusal, the
   read-back, the refusals at step 1, the canary. `.gitignore` gains `backups/` and the file's extension.
3. **The compose services and the key ring.** The AppHost's two services, the test on the
   published file and the run under Compose (`S5-10`); the mount refusals; the file argument; the key ring, its owner and modes; the cookies and the passkey;
   the rest of the table.
4. **The published stack and the runbook**, by hand, as above, with the corrections to the
   README, `environments.md` and `security.md`.

   > **BUILT 2026-12-21** [`EXECUTED`, Windows 11 (10.0.26300), Docker Desktop, Aspire CLI 17.0.2
   > over the 13.6.5 packages]. On two throwaway stacks, each a clone at its own path, so with its
   > own project, volumes and deploy state. The developer's stack was not touched.
   > - **The source:** `aspire deploy`, then `PublishedStackTests` enrolled an owner and added an
   >   account and a balance. The deploy started neither command's service.
   > - **The passphrase at a terminal:** a real console (ConPTY), its keys sent by a program, in
   >   PowerShell and in Git Bash. Two entries that differ were refused; the words never showed.
   > - **The same machine:** a restore over the running stack refused at step 3; `down -v`; a wrong
   >   passphrase refused at step 1; the restore; `up -d`.
   > - **A new `.env`:** the second clone, with four newly generated secrets.
   > - **After each:** every table's count and checksum, the schema dump, the database's own state
   >   and settings, the key ring's names, owner and modes, and both catalog snapshots (50 and 26
   >   lines, equal to `ExpectedPrivileges`) equal the source's. The Migrator applied 0 migrations.
   > - **On the new `.env`, in a browser** (`The_restored_stack_keeps_the_session_the_balance_and_the_passkey`):
   >   the session revoked at the source after the backup is signed in, the balance is shown, and the
   >   passkey signs in. Both logins connect on their new passwords. No password, setup code or
   >   passphrase in any log.
   > - **Slice 04's check script** was never committed. Its snapshot, login and log checks are the
   >   ones above; its report refusals were not repeated.
   > - **Found, a defect merged in step 3:** every deploy but the first failed. The publisher copies
   >   the scripts into `aspire-output/` without overwriting. A pipeline step now removes the old
   >   copies first, and a test publishes over an earlier deploy's files, seen failing without it.
   > - **Found, for the runbook:** a new machine cannot use "`restore`, then `up -d`". A full deploy
   >   makes the database, which the restore refuses, so the files come from
   >   `aspire do prepare-compose`. That step names an image tag only the deploy creates, so the
   >   second command is `aspire deploy`. The order was then run again from nothing, clean.
   > - **Found, for the runbook:** Git Bash rewrites `/backups`, and the script refuses the lost mount.
5. **The assessment.**

---

## Definition of done

Each item names the test that shows it and how that test was seen failing.

1. **A backup is one command** and writes one encrypted file, holding the database, the key
   ring and a manifest with no secret in it. It refuses a directory that is not mounted, or that
   it can see is the repository's or the deployment's.
2. **A restore is two commands, one runbook step**, into an empty stack, in the order above. It
   refuses a non-empty target, a backup with no owner and a file gpg did not authenticate.
   **A restore that fails leaves nothing the application can serve.**
3. **The drill passes in CI**, running the committed scripts on the image the AppHost names, and
   is seen failing for each row of its table, by the step or check the row names. Both services
   run once under Compose in CI, or `S5-10`'s fallback is recorded. What CI does not show is
   named above.
4. **No secret leaks**, by the canary, in every place listed. The terminal path is shown by
   hand.
5. **Published:** the round trip by hand, on a new `.env`, with the results listed above
   recorded.
6. **The runbook** is in the README, and every command in it was run as written.
7. **Nothing regressed.** Slices 01–04's DoD items hold. CI is green.
8. **Each obligation below is done, or recorded as not done with a reason.**

---

## Gates

| Id | Claim | Status |
|---|---|---|
| G5-1 | A dump's grants fail to restore without their roles, and `--single-transaction` leaves nothing behind | **Raised** (DBS, SRC, `EXECUTED`). Only its second half is still used (`S5-1`) |
| G5-2 | ~~gpg refuses before writing plaintext~~ gpg exits non-zero for a truncated file, an altered byte and a wrong passphrase, **after** emitting plaintext in the first two. **Exit 0 is needed and is not enough**: an unencrypted file gives it too, and only `DECRYPTION_OKAY` with `GOODMDC` tells them apart | **First wording false; this one raised** (SRC-1, TST-5, R2-TST-1, `EXECUTED`) |
| G5-3 | The key ring can be taken apart from the dump, and a restored ring accepts an old cookie | **Raised**: the first half (SRC-8, `SOURCE`), the second (R2-TST, `EXECUTED`) |
| G5-4 | The passphrase can reach gpg with nothing in an argument, the environment or a file | **Raised** (SRC-7, `EXECUTED`): file, descriptor and terminal |
| G5-5 | The Migrator after `pg_restore` makes a backup restorable under new passwords | **Raised**, in `S5-1`'s order (R2-DBS, R2-TST, `EXECUTED`) |
| G5-6 | A profiled service survives `aspire publish`, and `aspire deploy` does not start it | **Raised** on a throwaway AppHost (SRC-4, `EXECUTED`), and **again in this repository's** (build step 0, 2026-12-20, `EXECUTED`): a profiled probe service, published in-process to a scratch directory, carried `profiles: [ops]`, its `tmpfs` and `service_healthy`; `config --services` without the profile listed postgres, migrator and api only; `up --dry-run -d` never named it; `run --dry-run --rm` started postgres and waited for it healthy. `aspire deploy` itself was not run, to leave the developer's stack alone: it runs `up` on the same file. **It was in build step 4**, on a throwaway stack, and started neither |
| G5-7 | After `pg_restore --no-privileges` and the Migrator's run, the schema dump, grants included, equals the source's | **Raised** (R2-DBS, R2-TST, `EXECUTED`), with the real Migrator and a fixed `--restrict-key` |
| G5-8 | The Compose publisher writes a `tmpfs` for a service, and it holds under `docker compose run`, which has no `--tmpfs` flag | **Raised** on a throwaway AppHost (R2-TST, `EXECUTED`): `/work`, 64 MB, mode `700` |
| G5-9 | A session cookie younger than the stamp interval is accepted without reading the user, and APIs with no `KeyPath` share one key directory | `INFERRED` (TST-7), and **left so**: the drill's setting avoids both (build step 3), with a key directory for each API and a stamp check on every request, so nothing rests on it |
| G5-10 | gpg 2.4 on the image writes its home directory and starts an agent even for symmetric work with `--no-symkey-cache`, and a `GNUPGHOME` in the work directory with `gpgconf --kill gpg-agent` leaves nothing in `docker diff` | **Raised** (build step 2, 2026-12-20, `EXECUTED`): with both, a refused restore leaves `docker diff` as it was and no `gpg-agent` in `/proc`; with both taken out, `/root/.gnupg` appears. Every refusal at steps 1 to 3 now asserts `docker diff` unchanged |

**If a later change makes `G5-7` false**, the Migrator's routine is missing a grant the source has.
The fix is to the routine, not a return to restoring grants.

---

## Obligations this slice carries

| From | Item | Here |
|---|---|---|
| slice 03, "Before the first real balance" 2 (`D5`) | The backup command, before a migration runs on a volume that matters | **Built here** (Kyle, 2026-11-16). The runbook carries the "before a migration" |
| slice 04, "Obligations" (`SCO-11`) | The restore recreates the logins before the data | **Met another way** (`S5-1`): by the Migrator's routine after the data, not by an order |
| slice 04 README, "A backup must bring the logins back before the data" | The runbook line | **Replaced** by the new runbook |
| `spec.md` FR-9.2 | Restore verified by a test | **Built here** |
| slice 03, "Before the first real balance" 4 (`D17`) | The wider audit, as slice 04 widened it: report runs and `saved_report` changes, never the SQL text | **Carried, and widened** (`S5-6`): now including backup and restore. Trigger: real data. Until then nothing records a restore |
| slice 03, "Before the first real balance" 1, 5, 6 | Commission, the dev page (`D9`), `C-389` | **Carried** |
| slice 04, `S4-4`, and its assessment §6 and §7 | The catalog's names, revisited before the first real balance | **Carried** |
| slice 03's review deferrals | Seven items, each with its trigger (`slice-03.md`, "Obligations") | **Carried**, unchanged |
| slice 02 assessment, by way of slice 03 | Finer error boundaries and a web unit-test runner; the import's plan-to-write race; the bundle and the network split (`S-25a`) | **Carried**, unchanged |
| slice 04 assessment §7 | `G4-1`; the full E2E; a 10,000-row table in the browser; the host commands' login; a declared parameter the statement never uses; the Dependabot rule for major versions | **Carried**, unchanged |

---

## The gate — slice 01's rule, unchanged

`LOG.md` carries on with both columns, one line per session, written as it goes.

> **The default at the end of slice 05 is STOP.** A sixth slice, or the first real balance,
> requires its own commission, **written and dated in this repository**, as this one is.
>
> The default is overridden only if the slice-05 assessment names **three techniques this
> slice taught that Kyle did not already have**. Each must come with the commit that
> demonstrates it, and must **not** be any of the thirty techniques slices 01 to 04 already
> claimed.
> **And** Kyle's hours must have stayed under **200** (`LOG.md`, `Kyle h`).
>
> **Explicitly NOT reasons to continue:** that the slice works, and that the next slice is
> obvious.

**Stated, not smoothed:** the agent builds, so the hours limb cannot trip. The gate rests
on the techniques limb and on Kyle's own judgement of what the slice taught.

Write `slice-05-assessment.md`. It answers:

- What did it cost, in both columns, against the estimate above, and did the tripwire hold?
- Which of the gates were wrong once built?
- For each mutation in the drill, was it seen failing, and how?
- Which techniques did this slice teach that Kyle did not already have, each with its
  commit?
- Is a sixth slice wanted, or the first real balance?

## Then stop
