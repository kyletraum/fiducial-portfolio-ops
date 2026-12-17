# Slice 05, round 1 — scope realist (SCO)

**Seat:** scope realist. **Date:** 2026-11-16. **Under review:**
`specs/001-portfolio-platform/slice-05.md` on `slice-05-commission` at `da7ebf3` (first draft).

**Read:** `slice-05.md` (whole); `slice-04.md` (commission, step 0, the build's step 1a,
DoD, gates, obligations, the gate); `slice-04-assessment.md` §1, §2, §5, §6, §7;
`slice-03-assessment.md` §2, §5, §7; `slice-02-assessment.md` §2, §5;
`slice-01-assessment.md` §2, §5; `slice-03.md` `:1195-1264` (obligations, "Before the first
real balance", the gate); `LOG.md` (all four tables and the slice-05 row);
`specs/review/slice-04-seats/sco.md`; `specs/review/process.md` (the markers); `spec.md`
FR-9; `deployment.md` "Operations"; `environments.md` banner and "Backup and restore";
`testing.md` `:115-135`; `security.md` banner, "Credentials", "Database", "Repository
hygiene", "Audit", "Verification"; `.specify/memory/constitution.md` VII, IX, X, XII, XIII;
`README.md` "Status" and "Running it"; `.gitignore`. Code, for claims the draft rests on:
`src/Migrator/Program.cs`, `src/Infrastructure/DatabaseLogins.cs`, `src/AppHost/AppHost.cs`
`:15-60`, `:120-130`, the migration `20261024160637_AuthAndAudit.cs`. The package
`Aspire.Hosting.Docker` 13.6.5's XML documentation, for compose profiles.

Line numbers are `slice-05.md` at `da7ebf3` unless another file is named.

---

## Findings

### SCO-1 · MUST FIX (restore steps 4–6) · "create the logins before any data" cannot run as written, and hides a Migrator change

**Where:** restore steps 3–6 `:112-121`; the drill's first two mutations `:161-162`; the
build's step 3 `:221`.

**The defect.** Step 4 calls `DatabaseLogins.EnsureAsync` on a server that has no app
database and no `reporting` schema yet. The routine is not a "create roles" call. It
creates the roles, then revokes and grants on `ALL TABLES IN SCHEMA public`, on `SCHEMA
reporting` and on `DATABASE current_database()` [`SOURCE@da7ebf3`
`src/Infrastructure/DatabaseLogins.cs:53-60`, `:112-131`]. On an empty cluster, `REVOKE … ON
SCHEMA reporting` names a schema that does not exist, so the routine fails [`INFERRED`: the
error is not run]. Nothing in the draft creates `portfolio_dev` either. In compose, only
`MigrateAsync` creates it [`SOURCE@da7ebf3` `src/Migrator/Program.cs:68-73`], and running
the Migrator first would migrate an empty schema, which is the draft's own second mutation.
So step 4 needs work that no build step lists: a roles-only split of the routine, a new
Migrator mode or entry point to call it, and a database-creation step. Each is
app-specific, which also works against the template (SCO-12).

**What to do.** Kyle must choose.
- **A. Keep the order the draft states.** Split `EnsureAsync` into "roles and attributes" and
  "grants". Add a Migrator `logins-only` mode. Create the database in the restore container.
  Name all three in the build's restore step. Cost: about +0.75 logged over option S.
  It keeps the draft's second technique as stated.
- **S. Let the dump carry data, and the routine carry security.** Restore with
  `pg_restore --no-privileges` (or dump with `--no-privileges`), into a database the restore
  container creates. Then start the stack as a deploy does. The Migrator finds nothing
  pending. Its ordinary run creates both logins, converges every grant and revoke, sets the
  role defaults, and sets both passwords from `.env`. Nothing in the routine needs a
  pre-existing role, and slice 04's catalog snapshot proves the result equal. The "skip step
  4" and "step 6 before step 5" mutations disappear. A "Migrator not run" mutation replaces
  them (the API refused with `28P01`, or the snapshot unequal). `INFERRED`, to be raised by
  Spike O 1 as rewritten: the dump's ACL entries are only to the two logins and `PUBLIC`,
  and the routine re-asserts every one.

My preference is **S**. It is smaller, the restore becomes generic, and README's existing
line, "its restore runs the Migrator" (`README.md:202-204`), becomes true as written. Its
cost is that technique 2 is weaker as a claim (SCO-3).

### SCO-2 · MUST FIX (backup "Where it runs", restore, the drill) · the restore's "one command" has no home, and the drill cannot run it

**Where:** "Where it runs" `:79-92`; restore `:101-127`; the drill `:143-148`; DoD 2–3
`:234-236`.

**The defect.** Options a to c are about the **backup** only. The restore has to stop the
API, start PostgreSQL alone, run the restore, run the Migrator, write a second volume and
start the API. A container on the postgres image cannot do that: it has no Docker and no
.NET. So the restore is a host script, or a compose service plus the stack's normal
start. The draft names neither. FR-9.2 asks for "documented single commands" (`spec.md:215`).
Kyle works on Windows, so a host `sh` script is not one command for him. The drill then says
it runs "the real command" on Testcontainers (`:147-148`). It can run the container's script
and the Migrator as processes. It cannot run a host script that drives `docker compose`
[`INFERRED`]. The part the test cannot reach is the order, which is technique 2.

There is one more ungated claim under option a. A compose service declared in the AppHost
starts on `docker compose up` unless it carries a profile. `Aspire.Hosting.Docker` 13.6.5
has a `Service.Profiles` property [`SOURCE@Aspire.Hosting.Docker 13.6.5` the package's XML
documentation, `P:…ComposeNodes.Service.Profiles`]. Whether it survives `aspire publish`
into the generated file is not run. Without it, every deploy starts a backup.

**What to do.** Add to the commission:
1. **Both commands are compose services** on the postgres image, each `docker compose run
   --rm`, each behind a profile so `up` never starts them. Add a gate `G5-6`: the profile
   is in the published file. Spike O raises it.
2. **Under option S,** "restore" is `docker compose run --rm restore`, then the deploy's own
   `up -d`. Kyle rules whether that pair counts as FR-9.2's "single command", or whether the
   README wraps it as one line. Under option A it needs a host script, in a language Kyle's
   machine and CI both run.
3. **Say what the drill covers.** The container scripts and the Migrator run as processes in
   CI. The host-side sequence is shown by hand (DoD 5). Mark it **argued** in CI and
   **shown** by hand, as slice 04's DoD 10 did.

### SCO-3 · MUST FIX (the commission, the gate) · two of the three techniques are mostly claimed already

**Where:** `:28-44`; the gate `:281-284`.

**The defect.** The thirty already claimed are 6 + 7 + 8 + 9 [`EXECUTED`: counted from the
four §5 lists]. The draft's count is right. Its techniques overlap them:
- **"A restore proved by a restore."** Its parts are slice 02's "proving a defence by
  breaking it" (the mutation table; `slice-02-assessment.md` §5, seventh tick). Slice 04's
  "ownership against use … proved by a snapshot of effective privileges" (first tick). And
  above all slice 04's ninth: "an upgrade in place, verified by hashes and never values. A
  recreated old volume, two deploys, one check script… a planted grant that the next deploy
  removed unasked" (`slice-04-assessment.md` §5). A restore checked by per-table checksums
  and the same snapshot is the same shape. The canary passphrase (DoD 4) is slice 03's
  "leak-testing by canary". What is left that is new is narrow: **what "equal" means for a
  database** (every table by an ordered checksum, the sequences, the migration history),
  and **a manifest taken in the same snapshot as the dump** (SCO-6).
- **"Restoring a database whose security lives outside it."** Slice 04 already reasoned it
  (`slice-04-seats/sco.md` SCO-11), wrote it into its obligations (`slice-04.md:881`), and
  put it in the README (`README.md:202-204`, `4a00cb6`). The convergent routine is slice
  04's step 1a, ticked under "ownership against use", and the "planted grant removed by
  the next deploy" in its ninth tick. What is new is **which objects are cluster-wide and
  which a database dump carries** (roles, role settings, and database-level ACLs and
  settings outside `--create`) [`INFERRED`, recalled from the `pg_dump` documentation, not
  re-read]. Under SCO-1's option S it is weaker again: "re-run the code, do not restore the
  grants".
- **"Authenticated encryption of an artifact, refused when altered."** No claimed technique
  is about encryption. Slice 03's secrets work was claimed as the canary and as revocation,
  not as a cipher. **This is the most new of the three.** It has a trap worth the slice:
  gpg checks its integrity at the end of the stream, after plaintext has been written
  [`INFERRED`, gate `G5-2`]. So "refused before anything is written" needs a staged copy
  (SCO-8). Whether gpg 2.x's symmetric mode is AEAD or an MDC is for Spike O 2 to record,
  not assume.

**What to do.** Restate the commission's list at the altitude that is new, as slice 04 did
under its own `SCO-4`. Add one sentence naming the overlaps with slice 02's seventh, slice
03's fifth, and slice 04's first and ninth ticks, so the assessment does not count them
twice. "Candidate techniques" below gives a list in which three are plausible.

### SCO-4 · SHOULD FIX (the commission) · the estimate

**Where:** `:46-48`.

**The defect.** "About 8 logged agent hours" covers the build. It leaves out the review,
which cost 3.0 logged in slice 04 (`LOG.md:105-106`), and the hidden work in SCO-1 and SCO-2.

**What to do.** Replace it with this seat's figure (below): about **7.5–8.5 logged,
5.5–8 measured**, for the spikes, build and assessment after the review, as drafted. About
**11 logged** for the slice with the review and the commission. If the middle cut is taken,
about **6 logged, 4.5–5.7 measured**, for the build.

### SCO-5 · SHOULD FIX ("The audit") · the audit rows are beyond Kyle's rulings, cost a migration, and belong to `D17`

**Where:** "The audit" `:133-139`; build step 4 `:222`.

**The defect.** None of the four rulings asks for an audit row. `audit_event.kind` is a
PostgreSQL enum of six values [`SOURCE@da7ebf3` `20261024160637_AuthAndAudit.cs:23`, `:35`].
Two new kinds mean migration 8, the C# enum, `AuditShape`'s per-kind assertion (slice 03
§7), and a writer. The backup container is the postgres image with no .NET, so the row
would be a `psql INSERT` as `postgres`, outside the app's audit writer. It is also missing
fields: `security.md` "Audit" says every entry carries "actor, time, subject and
environment" (`security.md:348-349`), and the draft records "the kind, the time and the
backup's name". Migration 8 also changes "the latest migration" that the file's name and
the manifest record. `D17`'s list is "data mutation, reports, projections and exports"
(`slice-03.md:1225`). A backup is none of these, but a restore rewrites every row, so it
fits "data mutation".

**What to do.** Kyle must choose.
- **Defer (my preference).** Cut "The audit" and build step 4. Add "backup and restore" to
  `D17`'s row in the obligations, with real data as the trigger. Saves about 0.75 logged.
- **Keep.** Then the row carries all four of `security.md`'s fields. It is written by .NET
  code (the Migrator, under option S, on the run after a restore), not by `psql`. Say that
  migration 8 is part of the slice.

### SCO-6 · SHOULD FIX (backup 1, 4; restore 8) · the manifest is not taken in the dump's snapshot

**Where:** `:64-67`, `:75-77`, `:124-125`; build step 2's "consistent under concurrent
writes" `:220`.

**The defect.** `pg_dump` is consistent inside its own snapshot. The manifest's row counts
and checksums are read by another session, at another moment. While the API writes, they can
differ from the dump, and step 8 then fails a good restore [`INFERRED`]. The draft's test
for concurrent writes checks the dump, not the manifest.

**What to do.** One bullet. The backup opens a transaction, exports its snapshot
(`pg_export_snapshot()`), reads the counts and checksums in it, and passes it to
`pg_dump --snapshot` [`INFERRED`, recalled from the documentation; Spike O 1 can confirm it
in the same container]. The concurrent-writes test then asserts the manifest against the
restore. This is also a candidate technique.

### SCO-7 · SHOULD FIX (restore) · `--replace` should be ruled out now, by the constitution

**Where:** `:103-104`; "is not" `:195`.

**The defect.** A restore over existing data is destructive. Constitution X says destructive
operations "assert they are running against DEV and refuse otherwise", and FR-13.4 wants a
test that the refusal fires in PRD (`environments.md:92-93`). `deployment.md` says `down -v`
"is the one routine command" that destroys data (`deployment.md:168-169`); a `--replace`
would be a second. None of the rulings asks for it. The operator can already run `down -v`
and then restore.

**What to do.** Rule it out in the commission, not in the review. "No restore over existing
data. The operator removes the volumes with `down -v`, which the runbook names as
destructive." Delete "unless the review rules a `--replace` in" (`:195`).

### SCO-8 · SHOULD FIX (restore 1) · "verify before anything is written" needs a plaintext copy, and Constitution VII has a view on where it rests

**Where:** restore step 1 `:108-109`; Spike O 2 `:206`.

**The defect.** gpg reports a bad integrity check at the end of the stream (SCO-3). One
archive holds the dump, the key ring and the manifest, so it must be unpacked before
`pg_restore` reads it. Both mean the plaintext is staged somewhere first. The key ring is a
secret, and "secrets never rest in plaintext" (constitution VII). The draft does not say
where the staged copy lives.

**What to do.** One sentence. The restore container decrypts into a `tmpfs` mount, in memory,
which ends with the container. Then it checks, then it restores. Spike O 2 also shows that
nothing is left in the container's writable layer.

### SCO-9 · SHOULD FIX (the commission; the README; `security.md`) · a new holder of the superuser password, and two documents say "the Migrator only"

**Where:** backup 1 `:64`; restore 5 `:116`; "Built against" `:50-52`.

**The defect.** Slice 04 took the `postgres` password away from the API, and the README's
logins table now says `postgres` is used by "the Migrator only" (`README.md:184`).
`security.md` "Database" describes the same three logins. Both commands run as `postgres`, so
both services hold `POSTGRES_PASSWORD`. That is defensible: a restore creates a database and
needs the owner. But the draft does not say so. A backup only reads. A non-superuser login
with `pg_read_all_data` could take it [`INFERRED`]. That is a fourth login, and it is beyond
the rulings.

**What to do.** State in the commission that both commands run as `postgres`, and why. Then
correct the README table and `security.md` "Database" in the runbook step. Record the
read-only backup login as a deferral, triggered by a scheduled backup (the first real
balance).

### SCO-10 · SHOULD FIX (Built against) · a section that does not exist, and the frozen documents' corrections are not named

**Where:** `:50-52`.

**The defect.**
- **`security.md` has no "Secrets" section.** Its headings are "Credentials" (with
  "Envelope encryption" and "Rules"), "Database", "Repository hygiene", "Audit" and
  "Verification" [`EXECUTED`: `grep '^## \|^### '`].
- `deployment.md`, `environments.md`, `testing.md` and `security.md` are frozen and
  "corrected only when a slice is commissioned against" them (each banner, `:3-8`). Slice 04
  named the corrections it would make (`slice-04.md:52-55`). The draft names none. Known
  ones: `environments.md:131` says "a compressed dump", but the artifact is an encrypted
  archive holding the key ring too. `security.md` "Database" (SCO-9). `security.md`
  "Verification" has no row for the round trip. `deployment.md:166-167`'s upgrade path,
  "pull, back up, run migrations, start", is now real, and the runbook should say it.
- The constitution is not cited, though VII (SCO-8) and X (SCO-7) bind the design.

**What to do.** Build against `spec.md` FR-9.1, FR-9.2; `deployment.md` "Operations";
`environments.md` "Backup and restore"; `testing.md`'s round trip; `security.md`
"Credentials → Rules", "Database", "Repository hygiene" and "Verification"; constitution VII,
IX and X. Add slice 04's sentence: this slice corrects `environments.md:131`, `security.md`
"Database" and "Verification", and leaves the rest.

### SCO-11 · SHOULD FIX (obligations) · three rows are missing, and one is carried without what slice 04 added

**Where:** obligations `:263-270`.

**The defect.**
- **Slice 03's review deferrals** (seven items with triggers, `slice-03.md:1206-1214`) and
  the slice-02 assessment's carries (`slice-03.md:1199-1201`) are gone. Slice 04 carried them
  in one row (`slice-04.md:886`). Slice 04's round 2 showed that a missing row loses them.
- **`D17`** is carried as slice 03 wrote it. Slice 04 widened it to report runs and
  `saved_report` changes, never the SQL text (`slice-04.md:882`). The draft's row drops that.
- **Slice 04 §6** names one more item before the first real balance: "the catalog's names,
  which `S4-4` says to revisit" (`slice-04-assessment.md` §6). It is not carried.
- **Slice 04 §7** has seven items. The draft carries three "unchanged" (`:270`). The 10,000-row
  table, the declared but unused parameter, catalog narrowing and the Dependabot rule are
  missing.
- **`D5`'s own words** are "before a migration runs on a volume that matters"
  (`slice-03.md:1222-1223`). "Built here" is true only if the runbook says to back up before
  a deploy that migrates. The draft's runbook (`:176-179`) does not.

**What to do.** Add the rows. List slice 04 §7 by name, or cite it explicitly. Add to the
runbook: "back up before a deploy that applies a migration", which also delivers
`deployment.md`'s upgrade path.

### SCO-12 · SHOULD FIX (the commission) · the template is a reason for the slice, but nothing says what is meant to lift out

**Where:** `:10-12`; "What the slice is not" `:183-195`.

**The defect.** Kyle reopened the gate partly for the template. The draft says what a backup
holds for this app. It does not say which pieces are meant to work in another project, so
the build will hard-code them. Examples: `portfolio_dev` (`:64`), `/home/app/keys` and
`portfolio-dev-keys` (`:68`), UID 1654 (`:123`), and `DatabaseLogins.EnsureAsync` as a
restore step (`:114`, SCO-1).

**What to do.** One paragraph, and one "is not" line. No new work.
- **Meant to generalise:** the two container scripts, with the database name, the volumes
  to carry and their owners read from the service's environment, not written in; the
  manifest's format; the per-table checksum SQL, generated from the catalog rather than from
  a list of tables; the refusal of a non-empty target; the passphrase handling; and the
  drill's shape. A catalog check that **every table in the seed has at least one row**
  stops a table added later from passing the drill empty. It costs about 0.1 h, and it is
  the part another project needs most.
- **App-specific, and kept out of the scripts:** the key ring's path and UID, the cookie
  check, and the login routine. Under option S the last needs no restore code at all.
- **Is not:** "No template is extracted here. The pieces are written so that one can be."

### SCO-13 · SHOULD FIX (`.gitignore`; backup 3) · the backup directory is not git-ignored, and the hygiene scan cannot read an encrypted file

**Where:** backup 3 `:71-74`; `.gitignore:41-44`.

**The defect.** `environments.md` says "the backup directory is git-ignored from the first
commit" (`environments.md:139-141`), and `security.md` "Repository hygiene" repeats it
(`security.md:336`). The `.gitignore` ignores `*.dump`, `*.sql.gz` and `*.bak`, and no
directory [`EXECUTED`: read at `da7ebf3`]. The new artifact's extension (`.gpg`, or whatever
the build picks) is not ignored. The output path is an argument, so it can point inside the
clone. The `.gitignore`'s own reasoning for `*.zip` applies: the hygiene job is a text scan
and cannot see inside an archive (`.gitignore:31-34`).

**What to do.** In the backup step, ignore the artifact's extension and a `backups/`
directory. The command refuses an output path inside the repository. Test both.

### SCO-14 · SHOULD FIX (the build) · reorder so the round trip is green before the encryption, and split the largest step

**Where:** the build `:215-224`; Step 0 `:199-209`.

**The defect.** The restore step (`:221`) holds the procedure, its refusals, the drill and
eight mutations. It is about 2.75 logged, larger than any step in slice 04 (2.0, step 3,
`LOG.md:110`). Slice 04 split its largest risk at the review (its `SCO-6`). The spikes have
no step map: which step waits on which gate is left to inference, as in slice 04's `SCO-9`.
"1. The spikes (step 0)" also makes every later number one off from its name.

**What to do.** A suggested order:
1. **Step 0, the spikes**, with a map: O 1 and O 5 gate step 1; O 2 and O 4 gate step 2;
   O 3 gates step 3; `G5-6` gates step 3.
2. **Step 1, the round trip, unencrypted and in tests only.** Snapshot-consistent dump and
   manifest (SCO-6); restore into a second container; the equality checks; the
   every-table-seeded check (SCO-12). FR-9.2's test is green here.
3. **Step 2, the encryption.** gpg, the passphrase, the `tmpfs` staging (SCO-8), the three
   tamper refusals, the canary.
4. **Step 3, the compose services and the key ring.** The profiles, the key ring and its
   owner, the cookie surviving, the non-empty refusal, the remaining mutations.
5. **Step 4, the published stack and the runbook.**
6. **The assessment.**

No plaintext backup command reaches the compose file before step 2 has merged.

### SCO-15 · NOTE (`:65-67`, `:117`) · `SOURCE` is used for the PostgreSQL documentation

`SOURCE` means read from the implementation at a pinned reference. Read from the vendor's
documentation is `DOCS@<date>` (`process.md:37-39`). "`SOURCE`, the PostgreSQL 18
documentation" should be `DOCS@2026-11-16`, or `INFERRED` if it was recalled.

### SCO-16 · NOTE (restore 2; the manifest) · record the environment, and refuse a mismatch

Constitution X keeps PRD data out of DEV. Today there is one environment, so nothing trips.
But a manifest that records the database name and environment, and a restore that refuses
another one, costs one line now. The template will need it.

### SCO-17 · NOTE (`environments.md:131-132`) · "must be automatable" and a passphrase on the same host

The draft makes the backup automatable only by a passphrase file (`:94-97`). A scheduled
backup would then keep that file beside the data, which weakens the draft's own sentence, "a
backup sitting beside `.env` must not be decryptable with what is in `.env`". This is fine on
demand, by the ruling. For the scheduled commission and the template: encrypting to a public
key means the host holds nothing that decrypts. Record it as a note under "is not", with the
first real balance as its trigger.

### SCO-18 · NOTE (restore "refuses … a key ring volume that has any file", `:102-103`) · the keys volume is all of `/home/app`

The keys volume is mounted at `/home/app`, not at `/home/app/keys` [`SOURCE@da7ebf3`
`src/AppHost/AppHost.cs:128-129`]. Docker fills an empty named volume from the mount point's
contents (the same file, `:121-124`). If the API image's home directory holds any file, a
volume the API has ever mounted is "non-empty" by that rule, even with no key [`INFERRED`].
Test "has a file under `keys/`", not "has any file".

### SCO-19 · NOTE (`LOG.md:117-119`) · the slice-05 row is outside a table

The row follows slice 04's closing comment, with no `### Slice 05` heading or table header.
It renders as loose text, and the slice-05 total will have nowhere to sit. Add the heading and
header, as slices 03 and 04 have.

---

## Cost estimate

**Basis.** Logged agent hours are the agent's own estimates. Measured, from merge timestamps:
- slice 01: ≈ 5.1 measured against 8.8 logged, about 0.58 (`slice-01-assessment.md` §2);
- slice 02: ≈ 5.2 against 9.4, about 0.55 (`slice-02-assessment.md` §2);
- slice 03: ≈ 10 against 12.6 inside the same span, about 0.79 (`slice-03-assessment.md` §2);
- slice 04: ≈ 8.9 against 9.5 inside the span, about 0.94 (`slice-04-assessment.md` §2).

The ratio has risen each slice. The logged figure is now close to wall-clock. I use
**0.75–0.95**. Slice 04's SCO estimated about 12 logged for the build and assessment, and
the build logged 10.0 with its assessment [`EXECUTED`: `LOG.md:107-114` summed]. That
estimate was about 20% high, and this one is tightened to match.

**As drafted, with option A (SCO-1), the audit kept and the order as drafted:**

| Step | Logged-style | Measured-style | What drives it |
|---|---|---|---|
| 0 · Spike O 1–5, and `G5-6` | 1.5 | 1.1–1.4 | O 2 and O 4 (gpg in a container, `ps`, the tail-of-stream check) ~0.6; O 3 (the key ring and an old cookie) ~0.3; O 1, O 5 ~0.4; the compose profile through publish ~0.2 |
| backup | 1.6 | 1.2–1.5 | The run-only service in the AppHost, two mounts, the script, the shared snapshot (SCO-6), the manifest, gpg, the ignore rule and the path refusal (SCO-13) |
| restore and the drill | 2.75 | 2.1–2.6 | The roles-only routine and Migrator mode, database creation (SCO-1, about 0.75 of this); the orchestration (SCO-2); the key ring and its owner; the drill over every table with a second container; the cookie through the API host; eight mutations. **Can double** if the orchestration has to be a host script |
| audit rows | 0.75 | 0.55–0.7 | Migration 8, two enum kinds, a writer, `AuditShape` |
| published stack and runbook | 1.25 | 0.95–1.2 | Two restores by hand, one on a new `.env`; the README table and `security.md` (SCO-9, SCO-10) |
| assessment | 0.5 | 0.4–0.5 | |
| **Spikes, build and assessment** | **≈ 8.4** | **≈ 6.3–8.0** | Without the audit, ≈ 7.6 logged |
| Review and dispositions | 2.0–3.0 | inside the measured span | Slice 04's two rounds logged 3.0 (`LOG.md:105-106`) |
| **Slice total, with the 0.5 commission already logged** | **≈ 11–12** | **≈ 8.5–10.5** | |

**Against slices 01 to 04.** The slice is smaller than slices 03 (13.9 logged) and 04 (13.6),
and about slice 02's size (9.4) once its review is added. It has no web page, no new route and
no contract change. What it has is a new kind of code for this repository: shell scripts in a
container, driven through compose. That is where the hours can go.

**The step to watch: restore.** **The trigger to stop and re-cut** is the restore step passing
3.5 h logged. If that happens, the cause will be the orchestration (SCO-2), not `pg_restore`.

---

## Candidate techniques

None below is one of the thirty already ticked. Each overlap is flagged for Kyle, not counted
for him.

1. **Authenticated encryption of an artifact, verified before use.** A passphrase that never
   reaches an argument, the environment, a log or the deploy state. A tampered or truncated
   file refused before a byte is restored, which needs a staged copy, because the check comes
   at the end of the stream. **New.** *Overlap:* the canary proof of "nowhere else" is slice
   03's fifth tick. Count only the encryption and the verify-before-use.
2. **What a logical dump does not carry.** Roles and their settings are cluster-wide. Database
   ACLs and settings travel only with `--create`. Grants name roles that must exist first, or
   the grants come back from code (SCO-1, A or S). The Data Protection key ring is state
   outside the database, without which every session dies. **Moderate.** *Overlap:* slice
   04's first and ninth ticks cover the routine that puts the security back. The new part is
   the line between the cluster and the database, and the key ring as part of a backup.
3. **One snapshot for the dump and its manifest.** An exported snapshot, read by the manifest
   and the dump alike, so a backup taken while the API writes can check itself on restore
   (SCO-6). **New**, if it is built. *Overlap:* none claimed. The idea of MVCC sits under
   slice 01's second tick, but that tick is about write order.
4. **"Equal" defined for a database.** Ordered per-table checksums from the catalog, the
   sequences, the migration history, the effective-privilege snapshot, and a seed check that
   every table holds a row. **Weak to moderate.** *Overlap:* slice 04's ninth, "verified by
   hashes and never values", is the same idea over an upgrade.
5. **The restore drill as a mutation table.** **Weak.** It is slice 02's seventh tick ("proving
   a defence by breaking it") applied once more.

**Verdict.** Three are plausible (1, 2 and 3), but only if stated as above. As the draft
states them, its first technique is mostly slice 04's ninth and slice 02's seventh, and its
second is mostly slice 04's first. Its "plausible third" is the strongest of the three.
Under option S, candidate 2 weakens, and the limb then rests on 1 and 3, with 2 or 4 judged
by Kyle.

---

## A middle cut, if one is wanted

**KEEP, because it is the technique or the ruling:** the snapshot-consistent dump and its
manifest; the encrypted archive with the key ring; the three tamper refusals and the staged
plaintext in memory; the refusal of a non-empty target; the drill in CI with its equality
checks; the cookie surviving; one published round trip; the runbook.

**CUT or simplify:**
- **The audit rows** (SCO-5): to `D17` (−0.75).
- **Option S over option A** (SCO-1): no roles-only routine, no Migrator mode, two mutations
  fewer and one more (−0.75).
- **`--replace`**: out, by constitution X (SCO-7) (no cost now; it avoids about −1.0 later).
- **The published round trip on the same `.env`**: the new-`.env` run covers it (−0.25).
- **"Refuse a dump from a newer major version"** (`:110-111`): `pg_restore` refuses an archive
  it cannot read [`INFERRED`]. Keep the manifest's version fields and drop the check (−0.1).

**DEFER, each with its trigger:**
- the audit of backup and restore: `D17`'s trigger, real data;
- a read-only backup login (SCO-9): a scheduled backup;
- encrypting to a public key (SCO-17): a scheduled backup, or the template;
- schedule, retention and an offsite copy: Kyle's ruling, the first real balance.

**Middle cut total:** ≈ 6.0 logged, ≈ 4.5–5.7 measured, for spikes, build and assessment
(against ≈ 8.4 and 6.3–8.0). With the review and the commission, ≈ 8.5–9.5 logged.

**Is this the smallest slice that proves the techniques?** Yes. Below this, either the
encryption goes, which is candidate 1 and a ruling, or the drill goes, which is FR-9.2.

---

## Positions on the draft's open questions

- **Where it runs (`:79-92`).** Option a, for both commands, behind a compose profile (SCO-2).
  Option c means adding PostgreSQL's client tools to an image that Aspire builds from a
  project file, and it couples the template to .NET. Option b needs gpg on Kyle's Windows host.
- **The key ring taken apart from the dump (`:69-70`).** Accept. A key added in the gap is at
  worst a key the restored database never used. The draft's gate `G5-3` is enough. The
  restore's rule must look at `keys/`, not the volume (SCO-18).
- **`--replace` (`:103-104`).** No (SCO-7).
- **The audit (`:138-139`).** `D17` (SCO-5).

---

## Confirmed

- **The four rulings are carried faithfully.** On demand, with no schedule, retention or
  offsite copy (`:16`, `:187-188`). The database and the key ring, with no deploy parameters
  (`:17`, `:189`). A passphrase, with a wrong one refused (`:18`, `:166`). Logical `pg_dump`,
  with no physical backup and no point-in-time recovery (`:19`, `:190`).
- **The gate block is slice 04's, correctly carried.** STOP by default, the techniques limb,
  the hours limb, "Explicitly NOT reasons", and "Stated, not smoothed" are all present
  (`:278-291`). "Thirty" is right: 6 + 7 + 8 + 9.
- **FR-9.4 is rightly out** (`:193-194`). A backup is not an export, and FR-6.5 stays deferred.
- **FR-9.2's "verified by a test, not only described"** is met by a drill in CI
  (`:143`), as `environments.md:134-137` and `testing.md:129-130` ask. Subject to SCO-2 on what
  the test can reach.
- **"Written to a directory outside the repository"** (`:73-74`) matches `environments.md:139-140`.
  Subject to SCO-13 on enforcing it.
- **A custom-format dump is compressed**, which meets `environments.md:131`'s "compressed dump"
  [`INFERRED` here; the draft's citation needs its marker fixed, SCO-15].
- **"Restorable into a newer PostgreSQL major version"** is the right reason for a logical
  dump, and the upgrade is rightly its own slice (`:191-192`).
- **The house style holds where it matters:** the commission table of rulings and options,
  "Data, and who builds", the method, "Ends in", `INFERRED` claims as gates with a spike
  each, DoD items that name the test and how it was seen failing, and the assessment's
  questions. What is missing is in SCO-4, SCO-10, SCO-11 and SCO-14.
- **The postgres image's tools** (`:79-80`) are marked `EXECUTED` with the image, as
  `process.md` asks.
- **`G5-5`, "a backup restores onto a new machine with new generated passwords"**, follows
  from the routine as built. It sets both passwords from configuration on every run
  [`SOURCE@da7ebf3` `src/Migrator/Program.cs:44-55`; `DatabaseLogins.cs:185-186`]. The spike
  is still owed, because the claim is about the restored database.
