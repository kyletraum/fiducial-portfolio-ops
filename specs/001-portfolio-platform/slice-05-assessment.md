# Slice 05 — the assessment

**Status: DECIDED, 2026-12-21 (Kyle): STOP.** Written 2026-12-21 against `main` at `faf936d`
(PR #144 merged); Kyle's sections 5 and 6 recorded the same day. **All eight** candidate
techniques are ticked (§5), against a limb that needs three. The limb permits overriding the
default; it does not require it, and Kyle chose the default. The three overlaps were left
unannotated; with every box ticked, they are recorded as judged new. No technique of Kyle's own
was added. A sixth slice, or the first real balance, needs its own commission, written and dated
in this repository.

**Who wrote which part.** Sections 1–4 and 7 are facts, assembled by the agent session that
did the build. Each can be checked against a commit, a test run or `LOG.md`, and none carries
a recommendation. Sections 5 and 6 are **Kyle's**: the gate asks what this taught *Kyle*, which
no one else can answer. The agent laid out candidates and evidence there, with every
box unticked, and decided nothing.

**The commits** (`main`, squash-merged):

| Step | Commit | PR |
|---|---|---|
| Commissioned, reviewed twice, rulings `S5-1`..`S5-10` | `449356a` | #119 |
| 0 and 1, the plain round trip | `07045f8` | #140 |
| 2, the encryption | `6f3c5ce` | #141 |
| 3, the compose services, the key ring, the sessions | `c623ed9` | #143 |
| 4, the published stack, the runbook, a deploy fix | `faf936d` | #144 |

---

## 1. Definition of done

| # | Item | Status | Evidence |
|---|---|---|---|
| 1 | A backup is one command, one encrypted file, no secret in its manifest; it refuses an unmounted directory, or a repository's or deployment's | **Met** | `backup.sh`; `BackupDrillTests`, `BackupServicesTests` (`6f3c5ce`, `c623ed9`) |
| 2 | A restore is two commands, one runbook step, into an empty stack; its refusals; a failed one leaves nothing the application can serve | **Met, with one correction** | `restore.sh` (`07045f8`, `6f3c5ce`, `c623ed9`). **The correction:** on a new machine it is three commands, and the last is `aspire deploy`, not `up -d` (§3) |
| 3 | The drill passes in CI on the committed scripts and the AppHost's image, and is seen failing for each row; both services run under Compose in CI | **Met** | 73 tests, green in CI. Row by row in §4. `S5-10`'s fallback was not needed |
| 4 | No secret leaks, by the canary; the terminal path by hand | **Met, with one note** | `No_secret_leaks` (`6f3c5ce`). **The note:** at a real console, a program sent the keys. No person has typed a passphrase |
| 5 | Published: the round trip by hand, on a new `.env` | **Met, with one note** | 2026-12-21, two throwaway stacks (`faf936d`). **The note:** slice 04's check script was never committed; its report refusals were not repeated |
| 6 | The runbook is in the README, and every command in it was run as written | **Met, with one note** | `faf936d`. **The note:** the backup, restore, `down -v`, start and new-machine commands were run. Two remedies under "If a restore fails" were not: raising `WorkSize`, and checking out a matching commit |
| 7 | Nothing regressed; CI green | **Met, with one note** | CI green on `main` at `faf936d`: Unit 129 + 1 skipped, Architecture 65, Integration 407, app model and Compose 7. The full E2E, run for the first time in this slice at the assessment: 39 passed, 2 by-hand tests skipped. **The note:** a defect from step 3 was on `main` for under three hours (§3) |
| 8 | Each obligation done, or recorded as not done | **Met** | Below |

**DoD 8, obligation by obligation** (`slice-05.md`, "Obligations this slice carries"):

| Item | Outcome |
|---|---|
| The backup command (`D5`) | **Built.** The runbook says to back up before a deploy that applies a migration |
| The restore recreates the logins (`SCO-11`) | **Met another way** (`S5-1`): by the Migrator, after the data |
| Restore verified by a test (FR-9.2) | **Built**, in CI |
| The wider audit (`D17`) | **Carried, and widened** (`S5-6`): nothing records a backup or a restore |
| Slice 03's commission, dev page (`D9`) and `C-389`; the catalog's names (`S4-4`) | **Carried** |
| The deferrals of slices 02 and 03, and slice 04's §7 | **Carried**, unchanged. The full E2E it owed is now run |

---

## 2. What it cost

| | Hours | How it was measured |
|---|---|---|
| **Kyle** | **0** logged | `LOG.md`: every slice-05 row is `—`. Kyle made 4 commission choices, ruled `S5-1` to `S5-10`, and reviewed and merged 5 PRs. None of it was logged as hours |
| **Agent**, as logged | **7.1** | 9 rows: 2.1 for the commission, reviews and rulings; 4.5 for steps 0 to 4; 0.5 for this assessment |
| **Agent**, as measured | **about 3** for steps 0 to 4 | Wall clock. Steps 0 and 1: from #119's merge to #140's opening, 1.1 h. Step 2: from there to #141's opening, 0.8 h. Step 3: 0.7 h. Step 4: about 0.4 h |
| **The estimate** (`S5-8`) | **6.0** for the build and assessment; **8.5–9.5** for the slice | **5.0** and **7.1** logged. Both under, though the estimate predates round 2 and was called "likely low" |

**The tripwire held:** about **2.0 h** on `restore` over steps 1 to 3, against 3.5. That share is
an estimate; no timer separated it.

**The logged figure is overstated where it can be checked**, as in slices 01 to 04.

**Against the 200-hour threshold:** not tripped, and that tells us nothing. `slice-05.md` said so
in advance. **The gate rests on the techniques limb, §5, and on Kyle's judgement.**

---

## 3. The claims, and what the build found

### Gates

| Gate | Outcome |
|---|---|
| G5-2 | **Wrong as first written**: gpg does not refuse before writing plaintext. The review found it; the build confirmed every damaged file is written out whole before gpg exits 2 |
| G5-1, G5-3, G5-4, G5-5, G5-7, G5-8 | Raised by the review. **None was wrong once built** |
| G5-6 | Raised at step 0, and by a real `aspire deploy` at step 4 |
| G5-10 | Raised at step 2 |
| G5-9 | **Never raised**, left `INFERRED`. The drill's setting avoids the question, so nothing rests on it |

### What the commission said that did not hold

- **"`restore`, then the deploy's own `up -d`" fails on a new machine.** A full deploy makes the
  database, which the restore refuses. The step that writes the files without starting anything
  names an image tag only the deploy creates. So: `aspire do prepare-compose`, `restore`,
  `aspire deploy` (`faf936d`).
- **"What a restore needs: the repository's compose files."** The repository holds none; they are
  generated. It needs the repository, and the Aspire CLI to generate them.
- **`ContainerFile { SourcePath }`, "the one form that publishes them whole"** (`R2-TST-3`,
  `EXECUTED`): true once. It copies without overwriting, so it fails the second time.

### Defects the build found that no review did

- **Every `aspire deploy` but the first failed**, from step 3's merge until step 4's. CI always
  published into a new folder. Found only by deploying twice by hand (`faf936d`).
- **A script failure with no message of its own could exit 2**, `tar`'s code, which here means
  "refused, nothing written" (`c623ed9`).
- **Step 6 died instead of naming the tables that differ:** `diff` exits 1 by design, and
  `pipefail` stopped the script (`07045f8`).
- **A failure inside a function was not named**, without `errtrace` (`07045f8`).
- **Two backups in one second would have overwritten each other** (`07045f8`).
- **The canary test passed while the passphrase was on gpg's command line.** The recorder escaped
  its spaces, so the scan never matched. Found by making the leak on purpose (`6f3c5ce`).
- **Git Bash rewrites `/backups` into a Windows path.** The mount refusal caught it (`faf936d`).

### Documents corrected

- **`environments.md`**, "Backup and restore": an encrypted archive that also holds the key ring.
- **`security.md`**, "Database" and "Verification": the backup as a credential, and three tests.
- **`README.md`**: the runbook; the logins table; a restore runs the Migrator after the data, not
  first.

---

## 4. The drill, row by row

**How each was seen failing:**

- **M:** a committed test runs a mutant copy of the script on every run.
- **H:** by hand during the build, with the guard removed and the original then restored.
- **A:** by hand on 2026-12-21, for this assessment. For these rows the drill showed the refusal,
  but no one had recorded it going red. The guard was cut from the built copies and the test's own
  failure read.
- **T:** the test itself breaks the thing and asserts what catches it.

| Rows of the mutation table | How | Commit |
|---|---|---|
| One byte short; a byte changed in the first packet, mid-file, in the last 22 bytes; a wrong passphrase | A: every one reached `tar` | `6f3c5ce` |
| Packed by `gpg --store`; `gpg -d \| tar` without `pipefail` | M | `6f3c5ce` |
| Passphrase: five words | H | `6f3c5ce` |
| Passphrase: six lines; a BOM; empty; a directory. A CRLF ending passes | A | `6f3c5ce` |
| No `tmpfs`; a work directory too small | A | `6f3c5ce` |
| gpg's home and agent; no `umask`; `BACKUP_OWNER` ignored | M | `6f3c5ce` |
| `/backups` not mounted, holding a deployment or a repository, or not writable; an empty key ring | H | `c623ed9` |
| The read-back fails | A | `6f3c5ce` |
| No file named; a path; a file not there; the older of two | A | `07045f8` |
| A manifest from a newer version, from another environment, with no owner, with an empty checksum | A | `07045f8` |
| A target with a database, or already migrated | A | `07045f8` |
| A target with only a key file | H | `c623ed9` |
| A dump one byte short | M, without `--single-transaction` | `07045f8` |
| The locale and its provider lost | M, and A with step 6's comparison removed | `07045f8` |
| Rows left out; a count changed; a value's checksum changed; a table only in the target | A, with step 6's comparison removed | `07045f8` |
| The manifest read after the dump; the checksum without its settings or `coalesce` | M | `07045f8` |
| A key file missing; a failed step 7, run again | H | `c623ed9` |
| A failed restore, then the Migrator | M, restoring into the real name | `07045f8` |
| A failed restore, run again | A, without the drop of the working database | `07045f8` |
| Triggers left out; the Migrator not run | T | `07045f8` |
| The Migrator without its settings, without UTC, or meeting an unknown migration | H | `07045f8` |
| No key ring, or another stack's | T | `c623ed9` |
| The key ring written as root | M | `c623ed9` |
| The passphrase as an argument; `set -x` | H | `6f3c5ce` |

"One value changed" is shown by changing the checksum in the manifest, not a value in the dump.
"One migration back" is a row that must pass, and does.

**Argued, not shown:**

- **A backup taken during a deploy fails cleanly.** The review ran the three-way wait
  (`R2-DBS-2`), and both timeouts are in the script. **No test in the repository covers it.**
- **A backup restores into a newer PostgreSQL major version**, a reason for choosing `pg_dump`. The
  review compared checksums on 19rc1; no restore onto one has been run with these scripts.
- **Size.** The largest backup so far is about 72 KB. The 64 MB work directory's limits are tested
  only by shrinking it.
- **The passphrase's strength.** The script counts words and cannot tell whether they are random.

---

## 5. Techniques — **Kyle to complete**

The gate's words (`slice-05.md`): *"three techniques this slice taught that Kyle did not already
have. Each must come with the commit that demonstrates it, and must **not** be any of the thirty
techniques slices 01 to 04 already claimed."*

**The fact that frames this section:** Kyle logged no hours, and an agent session did the build.
What follows are techniques the build **demonstrates**. Whether any is now **Kyle's**, understood
well enough to use without the agent, only Kyle can answer. **A technique merely present in the
repository does not satisfy this limb.**

Tick the ones that are genuinely yours; strike the rest. **Fewer than three means STOP.**

**The three the commission named:**

- [X] **Authenticated encryption, checked before anything is used.** gpg writes the plaintext
      before it finds a file was altered, and exits 0 on a file never encrypted. So the output is
      held in memory until gpg has said, by name, that it decrypted and authenticated it.
      `6f3c5ce`.
- [X] **What a logical dump does not carry.** The cluster's roles, the database's own settings and
      privileges, and the key ring. Each needs a named owner, or a restore loses it silently.
      `07045f8`, `c623ed9`.
- [X] **One exported snapshot shared by the dump and its manifest.** A backup taken while the API
      writes can then be checked exactly when it is restored.
      `07045f8`.

**Others the build demonstrates:**

- [X] **Build under another name, and rename last.** The restore works in a second database and
      gives it the real name only when every check has passed, so no failure can be served.
      `07045f8`.
- [X] **A guard's test that carries its own broken copy.** The drill edits a copy of the script and
      asserts the failure, on every run, so the evidence cannot go stale.
      `07045f8`, `6f3c5ce`.
- [X] **One-shot operations as services of the deployed stack.** A profile keeps them from
      starting; they get a `tmpfs`, no declared host path, and scripts published whole.
      `c623ed9`.
- [X] **A restore turns security state back too.** It revives a revoked session and a removed
      passkey, and would reopen a spent setup code. Each is either refused or in the runbook.
      `07045f8`, `c623ed9`.
- [X] **Running a deploy twice.** A clean environment hides what the first run leaves behind.
      `faf936d`.

*Overlaps to judge:*

- **The broken-copy candidate sits close to slice 02's "proving a defence by breaking it".** The
  commission said it would not count the mutation table again.
- **The security-state candidate sits close to slice 03's "what revocation means for a stateless
  session".**
- **The deploy-twice candidate sits close to slice 03's "the published artifact is not the thing you
  ran", and to slice 04's "an upgrade in place".**

Kyle should decide whether each is new or the same.

Kyle's own, if different: ________________________________________________

---

## 6. The decision — **Kyle to complete**

`slice-05.md`: *"Explicitly NOT reasons to continue: that the slice works, and that the next
slice is obvious."*

- [X] **STOP.** The default.
- [ ] **A sixth slice**, which requires **its own commission, written and dated in this
      repository**. If chosen: which technique is it for?
      ________________________________________________
- [ ] **Admitting the first real balance**, which also requires its own commission. It is bound by:
      - slice 03's "Before the first real balance", now without the backup: `D17` (report runs,
        `saved_report` changes, backups and restores), the dev page (`D9`) and `C-389`;
      - the catalog's names (`S4-4`);
      - what this slice left until real data: a schedule, retention and a copy off the machine; a
        read-only login for the backup (`SCO-9`); encrypting to a public key (`SCO-17`).

**Kyle's hours stayed under 200** (0 logged), so the gate rests on §5 and on Kyle's own judgement
of what the slice taught.

---

## 7. Owed

**Nothing to the planning repository.**

**In this repository**, with nothing scheduled:

- **The Aspire AppHost SDK is on 13.6.4**, with one critical and one high advisory
  (`GHSA-4g86-54fm-h9h8`, `GHSA-f7vh-h5g3-7jrh`), both fixed in 13.6.5. Dependabot cannot bump it.
  Not caused by this slice; the build now warns of it.
- **The four gaps under "Argued, not shown"** (§4).
- **A pipeline step on an API Aspire marks experimental** removes the old script copies. If the
  publisher learns to overwrite, it can go; the test stays.
- **`ReportProducerTests`' deadline rows** go red on this machine beside the drill, and pass alone
  and in CI. They did so before this slice's code.
- **The browser suite needs `npm ci` in `web/` after a dependency bump.** Each class starts its own
  stack, and several `npm install`s at once broke `node_modules` on 2026-12-21.
- **`G4-1`**, a 10,000-row table in the browser, the host commands' login, and the rest of slice
  04's §7: unchanged.
