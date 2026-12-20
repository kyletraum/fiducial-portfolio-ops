# Slice 05, round 2: database seat (R2-DBS)

**Seat:** Database, round 2. **Date:** 2026-12-20. **Under review:** `specs/001-portfolio-platform/slice-05.md` on `slice-05-commission` at `edb18ff` (the rewrite), against rulings `S5-1` to `S5-8` and round 1 (`../slice-05-seats/dbs.md`).

**Ran** (scratch `…\scratchpad\r2-dbs\`; invented data and passwords only):
- Two `postgres:18.3` servers on compose's settings (`scram-sha-256` for host and local), each on a new volume: `s5r2-dbs-src` on `Etc/UTC`, `s5r2-dbs-dst` on `timezone=Pacific/Kiritimati`.
- The **real Migrator** (`src/Migrator`, Release, built at `edb18ff`), run as a process from the host. It created and migrated the source, as in compose. `seed.sql` then put a row in all 15 tables.
- `backup.sh`: a prototype of `backup` steps 1 to 3 (a `psql` coprocess holds the snapshot). `restore.sh`: restore steps 4 to 6. Both ran in a separate `postgres:18.3` container over the network, as `docker compose run` would. `checksum.sql` is the document's SQL, run over the catalog's table list with `\gexec`.
- `probe`: a console program on the Migrator's own DLLs, for EF and Npgsql behaviour.

**Not run:** gpg, the `tmpfs`, the key ring, Compose itself, the API, a passkey, another major version.

---

## Findings

**In short:** `G5-7` holds, and the restore works in the order written. Four defects are worth fixing before the build. Only R2-DBS-1 needs a ruling.

### R2-DBS-1: a restore that failed its check leaves a database the next `up -d` accepts
**MUST FIX (restore steps 4 to 7, `:175-187`; the last mutation row `:278`).**

**The defect:**
- Step 6 runs after `pg_restore` has committed under the real name. "A failure at step 6 or 7 leaves a database that step 3 refuses next time" covers a second *restore*. Nothing stops the other documented command, `up -d`.
- `EXECUTED` (`restore.sh` with a manifest whose `account_balance` count was altered, then the Migrator): the restore exited 1 and named the table. The Migrator then said `Applying 0 migration(s)`, provisioned both logins and exited 0, and `portfolio_api` signed in. In compose the API starts on that exit 0, over data the check had just rejected. No record of the failure remains.
- The backup already avoids this, with its `.partial` name. The restore has no equivalent.

**What to do. For Kyle:**
- **a. Recommended.** Restore into a working name (`<database>_restoring`), and `ALTER DATABASE … RENAME` as the **last** step, after the check and the key ring. The script drops a leftover working database when it starts. "Empty" then becomes "the database does not exist" (see the note below on existing empty ones).
  - `EXECUTED` (`restore-rename.sh`): a failed check left only `portfolio_dev_restoring`; the next run succeeded with no `down -v`; a third run was refused; after the Migrator, the schema text equalled the source's.
  - A failure while writing the key ring still leaves key files, so that one still needs `down -v`.
- **b.** Keep the real name, and drop the database when step 6 or 7 fails. Smaller, but a killed script leaves it.
- **c.** Runbook only: never `up -d` after a failed restore.

With (a) or (b), the row at `:278` changes: the re-run passes without removing the volumes. With (a), also add: a failed check, then the Migrator, must not serve the rejected data. In every option, `up -d` after a failure can still create a new, empty application, so the runbook line is wanted anyway.

An existing empty database keeps its own encoding and locale, because step 4 skips it. Step 6 would name the difference only after the load. `INFERRED`. Under (a), dropping and re-creating an empty one removes the case.

### R2-DBS-2: a backup and a deploy can block each other, with no migration pending, and PostgreSQL cannot see the deadlock
**SHOULD FIX (`backup` steps 1 to 3, `:123-135`; the runbook line `:308-309`).**

**The defect:**
- The manifest session reads every table, so it holds `ACCESS SHARE` on all of them until `pg_dump` exits. EF takes `LOCK TABLE "__EFMigrationsHistory" IN ACCESS EXCLUSIVE MODE` on **every** `MigrateAsync`, pending or not. If the Migrator asks between the manifest and `pg_dump`'s own lock:
  - the Migrator waits for the manifest session;
  - `pg_dump` queues behind the Migrator;
  - the manifest session waits, in the script, for `pg_dump` to exit.
- `EXECUTED` (the Migrator started while `backup.sh` paused 8 s between the two; `pg_stat_activity` with `pg_blocking_pids`): exactly that chain, unchanged for 25 s. It ended only because EF's 30 s command timeout cancelled the lock and retried. Both then exited 0. The pause widened the window; without it the window is the gap between two commands.
- The runbook says "not during one" of a deploy that **applies a migration**. It is any deploy.

**What to do:**
- `pg_dump --lock-wait-timeout`, and `SET lock_timeout` in the manifest session. `EXECUTED` with `5s` on `pg_dump`: the backup exited 1, the Migrator finished in 9.5 s with no failed command.
- The runbook: "not during a deploy".
- Do not avoid it by computing the manifest after the dump: the tables would then be unlocked in between, and an `ALTER TABLE` that rewrites one is not safe for an older snapshot (`INFERRED`).

### R2-DBS-3: an older backup is migrated forward under the server's time zone, not UTC
**SHOULD FIX ("re-asserts the database's own settings", `:198-199`; the row at `:275`).**

**The defect:**
- The setting is re-asserted "beside the grants". `DatabaseLogins.EnsureAsync` runs **after** `MigrateAsync` (`SOURCE@edb18ff src/Migrator/Program.cs:39,50`). So on a restored older backup the pending migrations run before the setting is back.
- `EXECUTED` on such a database (`psql`): the session is `Pacific/Kiritimati`, and `'2026-01-01'::date::timestamptz` is `2025-12-31 10:00` UTC. On the source it is `2026-01-01 00:00`.
- Moving the `ALTER DATABASE` earlier is not enough by itself. `EXECUTED` (`probe`): after it, the context's next command is on the same pooled connection and still reads `Pacific/Kiritimati`.
- **No harm today:** the image's default is `Etc/UTC`, and the one migration I ran forward, `SavedReports`, converts no date. A later migration that does would write wrong instants, with nothing to show it.

**What to do:**
- Give the Migrator's own connection `Timezone=UTC`. `EXECUTED` (`probe`): the session then reads `UTC` on the same database. Keep the `ALTER DATABASE` beside the grants, for everyone else.
- Test: the Migrator's session zone is UTC on a server that is not, with the database setting absent.

### R2-DBS-4: on a new volume, `service_healthy` can pass before the server takes network connections
**SHOULD FIX (`:81`, `:157-158`).**

**The defect:**
- The healthcheck is `pg_isready -U postgres`, over the local socket (`SOURCE@edb18ff src/AppHost/AppHost.cs:37`). While the image initialises a new volume, it runs a temporary server on that socket only, then restarts it.
- `EXECUTED` (both forms polled every 20 ms on a new volume): the socket form said ready while TCP refused, for about 70 ms, then both were down, then TCP was up. With a 5 s interval a hit is unlikely, and more likely on a slow disk.
- The Migrator has its own wait for this reason (`Program.cs:68-70`). The restore script has none, and a new volume is its normal case.

**What to do:** the scripts wait on `pg_isready -h <host>` with a deadline before their first connection. A one-line change, and no change to the healthcheck.

### R2-DBS-5: "a damaged dump" must be a truncated one
**SHOULD FIX (the mutation at `:266`).**

- `EXECUTED` (one bit flipped at 25, 50, 75 and 95 % of a 67 kB dump, then `restore.sh`): the first three restored with exit 0 **and passed step 6**. They had changed a constraint's name, a column comment and a TOC entry's name. Only the fourth, in compressed data, failed (`incorrect data check`). `pg_dump`'s custom format has no checksum over its table of contents.
- Cut in half, or one byte short: exit 1 and no relation left, both times.
- **This is no hole in the design:** gpg's integrity check refuses such a file at step 1. But it is the only thing that does, and step 6 compares rows, not schema.

**What to do:** the row says "a dump cut short". State under step 6 that it does not check the schema; step 1 and the drill do.

### R2-DBS-6: how to write the two comparisons
**NOTE (`:232-239`; the checksum `:149-153`).**

- **Schema text:** `pg_dump` 18.3 writes a random token on its `\restrict` and `\unrestrict` lines, so two dumps of one database differ. `--restrict-key=<fixed>` removes that (`EXECUTED`). No other normalising was needed: order, ACL form and headers were equal.
- **`--create` adds most of the database state** to the same text: encoding, locale, `ALTER DATABASE … SET` and the database's ACL (`EXECUTED`). The ACLs of `postgres` and `template1` stay with the catalog snapshot.
- **The checksum's alias:** in a table that has a column `x`, `x::text` is that column, not the row (`EXECUTED`: a row `(1,a)` gave `1`). No table has one today. `x.*::text` gives the row.
- **The manifest's format:** the image has no `jq` (`EXECUTED`, `command -v jq`), so make it line-based. A missing owner-table line must refuse, as a count of 0 does.
- **The shell:** `/bin/sh` there is `dash`. It accepts `set -o pipefail` but has no coprocess; `bash` 5.2 is present (`EXECUTED`). Name `bash` in the entrypoint if the script holds the session that way.

---

## Confirmed

All `EXECUTED`, in `S5-1`'s order:
- **`pg_restore --no-privileges --single-transaction --exit-on-error`** into a `template0` database, on a server with no app roles: exit 0.
- **After the Migrator, source against target:**
  - `pg_dump --schema-only`: the `\restrict` token is the only difference. Equal with a fixed key, also after the source's Migrator had run three more times;
  - both catalog snapshots equal `ExpectedPrivileges` (50 and 26 lines), on both servers;
  - `datacl` and every `relacl` in `public` and `reporting`: equal as stored, order included;
  - encoding, locale, provider, collation version, owner and comment of every database; the language, schema and revoked-function ACLs; the extension: equal;
  - `pg_db_role_setting`: the reporting login's defaults equal. **One row missing: `portfolio_dev`, `TimeZone=UTC`.** It is the loss `S5-3` expects, and the Migrator's new statement is what closes it.
- `Applying 0 migration(s)`. The API login signs in with the new password, and the old one is refused.
- **Step 6 can run before the Migrator** on a non-UTC server with no database setting: all 15 tables equal, because the checksum sets its own zone.
- **The shared snapshot from a script:** the session stays open through `pg_dump`. With a writer committing throughout, the restore's check passed (1,461 claims in the manifest, 2,309 live after). The sequence's next value was above the highest id (1,887 against 1,461).
- **A failed step 5** (truncated dump) leaves the database with no relation, which step 3's definition accepts. A client killed mid-transaction left nothing visible either.
- **An unknown migration:** today's Migrator accepts it and exits 0 (it logged the invented `…_FromTheFuture` as the latest, `8 applied`), so the refusal is needed. `GetAppliedMigrationsAsync` less `GetMigrations` names it. On a missing and on an empty database it returns none, does not throw and does not create the database, so it can run first.
- **One migration back** (`Reporting`): checked, then migrated forward, with a schema text equal to the source's. I ignored line endings there: function bodies from a Windows build hold CRLF, and my script-built old database held LF.

**The departures in "Applied in the rewrite":** the two on `DBS-5` are sound, with R2-DBS-3 for the second. Not comparing counts only across major versions is sound for this slice.

## Gates

| Id | Status |
|---|---|
| G5-1 | The half still used holds, again (`EXECUTED`) |
| G5-5 | **Raised in `S5-1`'s order** (`EXECUTED`) |
| G5-7 | **Raised: true** (`EXECUTED`), once the comparison fixes `--restrict-key` |
| G5-2, G5-3, G5-4, G5-6, G5-8, G5-9 | Not tested by this seat |
