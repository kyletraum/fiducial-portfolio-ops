# Slice 05: database seat (DBS)

**Seat:** Database. **Date:** 2026-11-16. **Under review:** `specs/001-portfolio-platform/slice-05.md` on `slice-05-commission` at `da7ebf3` (first draft).

**Read:**
- `specs/001-portfolio-platform/slice-05.md` (all of it); `specs/review/process.md`; `specs/review/slice-04-seats/dbs.md` (format).
- `src/Infrastructure/DatabaseLogins.cs`; `src/Migrator/Program.cs`; `src/AppHost/AppHost.cs`; `aspire-output/docker-compose.yaml` (the compose file only, not `.env`).
- `src/Infrastructure/Migrations/` as SQL: `dotnet ef migrations script -p src/Infrastructure -s src/Infrastructure` (the seven migrations, written to the scratchpad).
- `tests/Integration/catalog-snapshot.sql`; `tests/Integration/ExpectedPrivileges/*.txt`.

**Ran** (scratch `…\scratchpad\s5-dbs\`; nothing in the repo but this file; invented passwords only):
- Containers `s5-dbs-src` and `s5-dbs-dst` on `postgres:18.3`; `s5-dbs-pg19` on `postgres:19rc1` (`PostgreSQL 19rc1`; there is no `postgres:19` tag today); `s5-dbs-pg17` on `postgres:17` (17.12). All removed now, and the two extra images.
- The source: `CREATE DATABASE portfolio_dev`, then the EF migration script (`schema.sql`), `roles.sql` (`CREATE ROLE … LOGIN`, as `CreateIfMissingAsync`), `grants.sql` (`EnsureAsync`'s statements one for one, minus passwords) and `seed.sql` (every table but `account_source`, `identity_user_login` and `identity_user_token`, a restatement, a soft delete, NULL and `''` values). `snapcmp.sh` ran `catalog-snapshot.sql` with `SET snapshot.login` for both logins: **equal to `ExpectedPrivileges` for both**. So the schema is representative.
- `o1.sh` (Spike O 1), `o5.sh` (Spike O 5), `t-step4.sh`, `t-dbsettings.sh`, `t-checksum.sql`, `t-tablesum.sql`, `t-concurrent.sh` (a writer committing paired rows during `pg_dump`), and one-off `pg_restore` runs with `log_statement = all`, `-j 2`, `--create`, `--clean`, and on 17 and 19rc1. Logins were tested over the container's own address, where `pg_hba` asks for SCRAM; the image trusts `127.0.0.1`.

---

## Findings

### DBS-1: step 4 cannot run as written, and nothing in the procedure creates the database
**BLOCKING (restore steps 3–5, `:112-117`; Spike O 5 `:209`; gate `G5-5` `:257`).**
**Where:** step 4, "Create the logins by the Migrator's routine (`DatabaseLogins.EnsureAsync`), before any data" (`:114-115`); step 5, "into the database the stack's environment names" (`:116`).

**The defect:**
- **Nothing creates `portfolio_dev` in the compose stack except the Migrator.**
  - `SOURCE@da7ebf3 aspire-output/docker-compose.yaml:3-8`: the postgres service sets no `POSTGRES_DB`.
  - `SOURCE@da7ebf3 src/Migrator/Program.cs` (the comment on `WaitForDatabaseAsync`): "in compose NOTHING creates the database … MigrateAsync then creates the database".
  - `pg_restore -d portfolio_dev` needs the database to exist. Without `--create` it does not make one (`EXECUTED`, `o1.sh`: each run first did `CREATE DATABASE`).
- **`EnsureAsync` needs the app's database and its schema.**
  - `EXECUTED` (`t-step4.sh` a): with no database, the connection fails: `FATAL: database "portfolio_dev" does not exist`. `EnsureAsync` reads `current_database()` for its `GRANT CONNECT` (`SOURCE@da7ebf3 DatabaseLogins.cs:125-129`).
  - `EXECUTED` (`t-step4.sh` b): on an empty `portfolio_dev`, `EnsureAsync`'s grant script stops at `REVOKE ALL ON SCHEMA reporting`: `ERROR: schema "reporting" does not exist`. Its later grants name tables that are not there yet.
- **The one production caller migrates first.** `SOURCE@da7ebf3 src/Migrator/Program.cs`: `MigrateAsync()` runs before `EnsureAsync`. Run as step 4, it creates and migrates an empty database. Then step 5 fails: `EXECUTED` (`pg_restore` over a migrated database): `ERROR: schema "reporting" already exists`.
- So step 4 as drafted is either a connection error, a grant error, or the mutation "Run step 6 before step 5".
- What step 4 really needs is small. `EXECUTED` (`o5.sh`): `CREATE ROLE portfolio_api LOGIN` and `CREATE ROLE portfolio_reporting LOGIN`, nothing else, are enough for `pg_restore --single-transaction --exit-on-error` to exit 0.

**What to do:**
- Split `DatabaseLogins` into two entry points:
  - `EnsureRolesAsync`: create if missing, and the attribute and membership check. No database-specific statement, no grant, no password. Connects to the `postgres` maintenance database.
  - `EnsureAsync`: as today, and it calls `EnsureRolesAsync` first.
- Give the restore a way to call the first one alone. Options for Kyle:
  - **a.** A Migrator switch (`--roles-only`), run by the restore. One code path, as slice 04 wanted (TST-1).
  - **b.** Two `CREATE ROLE` statements in the restore script. Simple, but a second copy of the role's definition; `EnsureAsync` at step 6 re-asserts the attributes anyway.
- Make the restore create the database itself, as a named step between 3 and 4. See DBS-2 for how.
- Rewrite step 4 in the draft: "Create the two roles, with no password and no grant". The grants come from the dump (step 5) and from step 6.

### DBS-2: the restore loses the database's own settings, and the drill would not see it
**MUST FIX (restore steps 3–6 `:112-121`; "Assert equal" `:149-155`; the Format ruling `:19`).**
**Where:** step 6, "It finds no migration pending, re-asserts every grant and sets both passwords" (`:118-120`). Nothing in the draft names database-level state.

**The defect:**
- A migration sets a database-level setting. `SOURCE@da7ebf3 src/Infrastructure/Migrations/20261018162121_IngestRun.cs` (in the generated script): `ALTER DATABASE %I SET timezone TO 'UTC'`.
- **A restore without `--create` does not carry it.** `EXECUTED` (`t-dbsettings.sh`): the source has `TimeZone=UTC` in `pg_db_role_setting`; the restored database has none. The `ALTER DATABASE … SET`, the database's owner, encoding, locale and ACL are emitted only by `pg_restore --create` (`EXECUTED`: `pg_restore --create -f -` prints `CREATE DATABASE portfolio_dev WITH TEMPLATE = template0 ENCODING = 'UTF8' LOCALE_PROVIDER = libc LOCALE = 'en_US.utf8'`, `ALTER DATABASE … SET "TimeZone" TO 'UTC'`, and the `REVOKE`/`GRANT … ON DATABASE`. Without `--create`, none of them).
- **Step 6 does not put it back.** The migration is already in `__EFMigrationsHistory`, so it does not run again. `EnsureAsync` does not touch database settings (`SOURCE@da7ebf3 DatabaseLogins.cs`).
- **The effect is real but hidden on this image.** `EXECUTED` (`t-dbsettings.sh`), with the server's `timezone` set to `Pacific/Kiritimati` in both containers:
  - source: `TimeZone` UTC, an audit time `2026-11-16 12:43:25.806937+00`, the date spine ending `2026-11-16`;
  - restored: `TimeZone` Pacific/Kiritimati, the same row `2026-11-17 02:43:25.806937+14`, the spine ending `2026-11-17` (`v_date_spine` runs to `current_date`).
  - On `postgres:18.3` as shipped the server default is `Etc/UTC` (`EXECUTED`: `show timezone`), so the loss changes nothing visible today. Testcontainers uses the same image, so the drill passes with the setting gone.
- **The catalog snapshot cannot catch it.** `catalog-snapshot.sql` reads role settings (`setrole = login`), not the database's (`setrole = 0`).
- `EXECUTED`: `--create` and `--single-transaction` cannot be combined: `pg_restore: error: options -C/--create and -1/--single-transaction cannot be used together`.
- `INFERRED`: the database EF creates in compose is `CREATE DATABASE "portfolio_dev"` from `template1`, so its encoding and locale are the image's (`UTF8`, `en_US.utf8`, shown by `t-dbsettings.sh` on my own `CREATE DATABASE`). I did not run the Migrator against a fresh server.

**What to do (a choice for Kyle):**
- **a. Recommended.** Keep `--single-transaction`. The restore creates the database itself: `CREATE DATABASE portfolio_dev OWNER postgres TEMPLATE template0 ENCODING 'UTF8' LOCALE '<from the manifest>'`. Move every database-level setting into the Migrator's every-run routine, beside the grants, so step 6 re-asserts it: `ALTER DATABASE … SET timezone TO 'UTC'`. The migration can stay; the routine makes it convergent.
- **b.** Use `pg_restore --create --exit-on-error` from the `postgres` database. It carries the settings, owner, encoding, locale and ACL. It cannot be one transaction, so a failure leaves a partial database; the restore must then `DROP DATABASE` it. It also needs the archive's locale to exist on the new image.
- Either way:
  - the manifest records the database's encoding, locale, provider and `pg_db_role_setting` row for `setrole = 0`;
  - step 8 compares them, and fails on a difference;
  - a drill assertion: the restored database's `TimeZone` setting is `UTC`. Seen failing first by a restore that skips it. It fails only if the test sets the server's timezone to something else, so set one (`-c timezone=Pacific/Kiritimati` on the restore container).

### DBS-3: the manifest's counts and checksums are not taken in the dump's snapshot, so step 8 fails a good restore
**MUST FIX (`backup` 1 and 4 `:64-77`; restore step 8 `:124-125`; "The audit" `:135-136`; step 2's test "consistent under concurrent writes" `:218-220`).**
**Where:** the manifest "records … each table's row count and checksum" (`:75-76`); the backup's audit row "after the dump's snapshot is taken (so it is not in its own dump)" (`:135-136`).

**The defect:**
- `pg_dump`'s own output is consistent. `EXECUTED` (`t-concurrent.sh`): a writer committing one `audit_event` and one `saved_report` per transaction during the dump; the dump held 64 of each, never a half pair.
- **But the manifest is a separate query.** `EXECUTED` (`t-concurrent.sh` A): a count taken just before `pg_dump` said 63 `audit_event` rows; the dump held 64. Step 8 would call that restore failed. A count taken after the dump fails the other way.
- **"After the snapshot is taken" has no hook.** `pg_dump` takes its snapshot inside its own process. The command cannot know when.
- **An exported snapshot fixes both.** `EXECUTED` (`t-concurrent.sh` B):
  - one session: `BEGIN ISOLATION LEVEL REPEATABLE READ, READ ONLY; SELECT pg_export_snapshot();`, then the manifest's count in it: 81;
  - another session commits the backup's audit row;
  - `pg_dump --snapshot=<id>` exits 0;
  - the dump holds 81 pairs, and **not** the audit row, which is live.
  - The exporting transaction must stay open until `pg_dump` has started (`DOCS@2026-11-16 https://www.postgresql.org/docs/18/app-pgdump.html`, `--snapshot`). My script held it 10 s.
- `INFERRED`: an audit row written before the file is safely written records a backup that may not exist.

**What to do:**
- Specify the backup's database part as one sequence:
  1. open `REPEATABLE READ, READ ONLY` and `pg_export_snapshot()`;
  2. compute the manifest (counts, checksums, latest migration, database settings) in that transaction;
  3. `pg_dump --snapshot=<id>`;
  4. close the transaction after `pg_dump` exits.
- Write the backup's audit row after the file is complete and verified, outside the snapshot. It is then not in the dump either way.
- The restore's audit row comes after step 8's check, as drafted, so the check does not count it.
- Step 2's "consistent under concurrent writes" test: a writer runs during the backup; the restore's step 8 passes. Seen failing first by computing the manifest outside the snapshot.
- `audit_event_kind` has no backup or restore value today (`SOURCE@da7ebf3 20261024160637_AuthAndAudit.cs`). Adding one is a migration (`ALTER TYPE … ADD VALUE`). Say so in step 4 of the build.

### DBS-4: "md5 of the rows' text form" moves with session settings and collation, and is NULL for an empty table
**MUST FIX (the drill `:150`; restore step 8 `:124-125`; the manifest `:75-76`).**
**Where:** "every table's rows, by an ordered checksum per table (`md5` of the rows' text form)" (`:150`). The order, the settings and the empty case are not stated.

**The defect** (`EXECUTED`, `t-checksum.sql`, same rows each time):
- `TimeZone` UTC vs `America/New_York` on `audit_event`: `58ffc63c…` vs `900b342e…`.
- `DateStyle` `ISO, MDY` vs `SQL, DMY` on `ingest_run`: `0e2b4a82…` vs `1176e9c3…`.
- `bytea_output` `hex` vs `escape` on `identity_user_passkey`: `568797ad…` vs `4375433f…`.
- Ordering by a text key depends on collation: `a,b,B,_c` in `en_US.utf8`, `B,_c,a,b` in `C`. `identity_user.id` and two other keys are text.
- An empty table gives `md5(NULL)` = NULL, and `NULL = NULL` is not true. A comparison written with `=` or `<>` passes or skips it silently. Three tables are empty in a typical seed (`account_source`, `identity_user_login`, `identity_user_token`).
- Row text keeps NULL apart from `''`: `(2,u1,t2,)` vs `(3,u1,t3,"")`. Numeric keeps its scale (`1234.5600`, `-0.0100`). `jsonb` is normalised (`{"a": [1, 2], "b": 1}`). These are fine.
- DBS-2 makes this live: the restore's session `TimeZone` is the server's, not the database's `UTC`.

**What to do:**
- Fix the checksum's exact form in the draft. `EXECUTED` (`t-tablesum.sql`):
  ```sql
  SET TimeZone='UTC'; SET DateStyle='ISO, YMD'; SET IntervalStyle='postgres';
  SET bytea_output='hex'; SET extra_float_digits=1;
  SELECT count(*), md5(coalesce(string_agg(x::text, E'\n' ORDER BY x::text COLLATE "C"), '')) FROM <table> x;
  ```
  Over every table in every non-system schema, found from `pg_class`, not from a list.
  - On the restore of one dump, 18.3 and 19rc1 gave **equal** results for all 15 tables (`EXECUTED`, `sum-18.txt` vs `sum-19.txt`).
  - `INFERRED`: PostgreSQL does not promise text output stays the same across major versions. If it changes, step 8 fails on a major-version restore. Option for Kyle: on a different major, step 8 compares counts only and names the checksum difference as a warning.
- Compare with `IS NOT DISTINCT FROM`, or the `coalesce` above.
- Tests: the checksum run under a non-UTC `TimeZone` equals the one under UTC. A table seeded empty is compared. Each seen failing first without the `SET` and without the `coalesce`.

### DBS-5: the check runs after the Migrator, and the draft assumes the backup's migration matches the code's
**SHOULD FIX (restore steps 6 and 8 `:118-125`).**
**Where:** step 6, "It finds no migration pending" (`:119`); step 8 runs after it.

**The defect:**
- `EXECUTED` (`o5.sh`): with the same migration on both sides, the routine changes grants, role settings and passwords, not rows. So the order does no harm today.
- `INFERRED` (EF behaviour, not run): restoring an older backup with newer code, `MigrateAsync` applies the missing migrations at step 6. Those change tables (columns, defaults, rows), so step 8's checksums then differ from the manifest. The check reports a failed restore that is only a migrated one.
- `INFERRED`: restoring a newer backup with older code, the database holds migrations the code does not know. `MigrateAsync` finds nothing pending and the API starts against a schema it was not built for.

**What to do:**
- Move the check to just after `pg_restore` (between 5 and 6). It then compares the dump with the manifest, which is what it is for.
- Step 2 of the restore also refuses a manifest whose latest migration is not in the code's migration list (a newer backup).
- For an older backup, a choice for Kyle: refuse (restore with the matching commit, then deploy), or allow and let step 6 migrate, after the check. The draft's non-goal "No PostgreSQL major upgrade" does not cover this; it is a schema upgrade.

### DBS-6: "empty" is defined as "no table in `public`"; define it by the database instead
**SHOULD FIX (`restore`, `:101-104`; the mutation "A non-empty target" `:167`).**
**Where:** "It refuses a database that has any table in `public`" (`:102-103`); step 3, "Start PostgreSQL" (`:112`).

**The defect:**
- On a fresh volume the normal case is **no database at all** (DBS-1). "Any table in `public`" has to be read through a connection that fails. The draft does not say that this counts as empty.
- The test misses objects that are not tables in `public`. `EXECUTED`: a database holding only `CREATE TYPE source_strength` has 0 tables in `public`, and `pg_restore` then fails with `type "source_strength" already exists`. The `reporting` schema is not in `public` either. Under `--single-transaction` that fails safely, but named by `pg_restore`, not by the refusal.
- Step 3 starts "PostgreSQL". `docker compose up` starts the Migrator too, which creates and migrates the database (`SOURCE@da7ebf3 aspire-output/docker-compose.yaml`, migrator `depends_on` postgres). Then the restore's own target check refuses, correctly, but the operator followed the runbook.

**What to do:**
- Define empty as: **the database `portfolio_dev` does not exist.** The restore creates it (DBS-1, DBS-2). If it exists, refuse, and say so. A restore that failed in one transaction leaves an empty database; for that case, allow one that has no objects outside `pg_catalog`, `information_schema` and an empty `public` (no rows in `pg_class`, `pg_type` beyond the defaults, `pg_namespace` beyond `public`).
- Keep the key ring check as drafted.
- Step 3 names the command: `docker compose up -d postgres`, only that service. The runbook says why.
- Test: the refusal names the database. Seen failing first by a target where only a type exists.

### DBS-7: restoring into another major version: the tools do not refuse it, so the draft's check is the only one
**NOTE (restore step 2 `:110-111`; the Format ruling `:19`).**

- `EXECUTED`: `pg_restore` 17.12 read an 18.3 custom archive (`Dump Version: 1.16-0`) and restored it into a 17 server, exit 0. Nothing refused the older target. The draft's own check in step 2 is the only guard. Keep it, and make it compare the archive header's "Dumped from database version" major with the server's `server_version_num`.
- `EXECUTED` on `postgres:19rc1`: `CREATE ROLE` ×2, `pg_restore --single-transaction --exit-on-error` of the 18.3 dump (exit 0), the grant script (exit 0), then the catalog snapshot: **equal to `ExpectedPrivileges` for both logins**. The checksums were equal to 18.3's (DBS-4). A release candidate, not a release.
- The restore must run the target image's `pg_restore`, which option a does. `DOCS@2026-11-16 https://www.postgresql.org/docs/18/app-pgdump.html`: dumps load into newer servers, not promised into older ones.

### DBS-8: what the restore runs into, and what `--single-transaction` excludes
**NOTE (Spike O 1 `:205`; restore step 5 `:116-117`; the `--replace` question `:103-104`).**

- **Triggers are not hit during the data load.** `EXECUTED` (`log_statement = all`): every `COPY` runs before any `CREATE TRIGGER`; triggers are post-data. `COPY` is an insert, and `append_only` fires on `UPDATE`, `DELETE` and `TRUNCATE` only.
- **`TRUNCATE` appears only with `-j`.** `EXECUTED`: `pg_restore -j 2` issues `TRUNCATE TABLE ONLY public.audit_event` before its `COPY`, and `CREATE TRIGGER audit_event_no_truncate` comes later (log lines 757, 764, 801). It succeeds. Under one transaction there is no `TRUNCATE`.
- **`--single-transaction` excludes `-j` and `--create`.** `EXECUTED`: "cannot specify both --single-transaction and multiple jobs"; the `--create` error is in DBS-2. At this size neither matters.
- **On `--replace`:** `EXECUTED`: `TRUNCATE audit_event` as `postgres` fails with `audit_event is append-only: TRUNCATE refused`. `pg_restore --clean --if-exists --single-transaction` over a live copy succeeds and removes a row added since (it drops the tables). So a `--replace` built on `TRUNCATE` will not work; one built on drop-and-restore, or on `DROP DATABASE` and the normal path, will. I'd keep it out (the draft's default).
- **Sequences.** `EXECUTED`: the dump holds `setval('public.identity_user_claim_id_seq', 3, true)`; after restore the next insert got id 4. It is the only sequence (`id integer GENERATED BY DEFAULT AS IDENTITY`). `INFERRED`: `pg_dump` reads a sequence outside the snapshot, so under writes the dumped value can be ahead of the rows (a gap, never a collision). The drill should assert `nextval > max(id)`, not equality with the source.
- `pg_dump` holds `ACCESS SHARE` on every table while it runs (`INFERRED`, `DOCS@2026-11-16` same page). A deploy's Migrator `ALTER TABLE` during a backup waits for it. Worth a runbook line.

### DBS-9: "nothing restored" holds only under `--single-transaction`; the drill must assert it, not the exit code
**NOTE (the mutation "Skip step 4" `:161`; gate `G5-1` `:253`).**

- `EXECUTED` (`o1.sh`), no roles in the target, all four ways exit 1:
  - no flag: 21 errors, all `role … does not exist`; **every table, all rows, 8 triggers and 7 migrations restored**, no grants;
  - `--exit-on-error`: stops at the first error, `role "portfolio_reporting" does not exist` (`GRANT USAGE ON SCHEMA reporting`). **The same complete database is left**, without grants, because ACLs are the last entries in the archive;
  - `--single-transaction`, with or without `--exit-on-error`: one error, **0 tables left**. `--single-transaction` stops at the first error by itself.
- So without `--single-transaction`, a skipped step 4 leaves a database that looks restored, and step 6 would grant it into working order. The mutation's assertion should be "no relation in the database", not "`pg_restore` failed". A test also pins the flag.
- The first failure comes after all data has loaded (the ACLs are last). Fine at this size.

### DBS-10: what the dump carries of slice 04's security, and the window between steps 5 and 6
**NOTE (step 6 `:118-121`; technique 2 `:37-41`).** Mostly confirms the draft.

- **In the dump** (`EXECUTED`, `pg_restore -l` and `-f -`): every table and column grant, the `reporting` schema's `USAGE`, `REVOKE ALL ON LANGUAGE plpgsql FROM PUBLIC`, and the `REVOKE … FROM PUBLIC` on `lo_create`, `lo_creat`, `lo_from_bytea` and both `pg_logical_emit_message` overloads.
- **Not in the dump:** the roles and their attributes; the reporting login's role defaults (`statement_timeout`, `transaction_timeout`, `idle_in_transaction_session_timeout`, `temp_file_limit`); database ACLs (`REVOKE TEMPORARY … FROM PUBLIC`, `GRANT CONNECT … TO` both logins); the `REVOKE`s on the `postgres` and `template1` databases. `EXECUTED` (`o5.sh`): after `pg_restore` alone, the snapshot differs from `ExpectedPrivileges` by `database app TEMPORARY`, `database postgres CONNECT/TEMPORARY`, `database template1 CONNECT`, and the missing reporting `setting` line. After step 6's script: **equal for both**.
- **The window is closed.** `EXECUTED`: roles made by `CREATE ROLE … LOGIN` have `rolpassword` NULL, so between steps 4 and 6 only `postgres` can sign in over SCRAM. If step 6 fails, the logins cannot connect. Safe.
- `pg_dumpall --globals-only --no-role-passwords` would carry the roles and their defaults (`EXECUTED`), but also `CREATE ROLE postgres`, which a new cluster already has. The draft's way (create, then re-assert) is better here.

---

## Confirmed (do not re-check)

All `EXECUTED` on `postgres:18.3` unless said, against a schema whose catalog snapshot equals `ExpectedPrivileges` for both logins:
- **`G5-1`, with one qualification (DBS-9):** a dump's grants fail without their roles. `--single-transaction` leaves nothing behind. Without it, everything but the grants is left.
- **`G5-5`:** roles first (`CREATE ROLE … LOGIN`, no membership), `pg_restore --single-transaction --exit-on-error` (exit 0), the grant script again, new passwords: both logins sign in over SCRAM with the **new** passwords; the old one is refused (`password authentication failed`); both snapshots equal `ExpectedPrivileges`. `RefuseWhatALoginMustNotBe`'s query returns 0 memberships and 0 owned objects for both.
- The superuser's password need not match the backup's: the dump has no `postgres` role (`:112-113`).
- The dump holds the migration history (7 rows) (`:67`).
- `pg_dump`'s output is consistent while another session writes (DBS-3).
- Triggers do not fire during the load; the identity sequence is restored (DBS-8).
- A restore into a newer major (19rc1) works and gives an equal snapshot (DBS-7).

**Overlaps:** TST (the drill's assertions in DBS-2, -4, -6, -9, and the server timezone on the restore container); SRC (EF's `MigrateAsync` with unknown or pending migrations, DBS-5; how EF creates the database, DBS-2); SCO (the Migrator switch in DBS-1 option a).
