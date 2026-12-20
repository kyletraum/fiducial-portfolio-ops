# Slice 05: framework and tool source reader seat (SRC)

**Seat:** framework and tool source reader. **Date:** 2026-11-16. **Under review:** `specs/001-portfolio-platform/slice-05.md` at `slice-05-commission` da7ebf3 (first draft).

**Pins:**
- Aspire: every `Aspire.Hosting.*` package is **13.6.5** (`src/AppHost/AppHost.csproj:32-34`). The SDK attribute is still `Aspire.AppHost.Sdk/13.6.4` (`:11`), and the local CLI is 13.6.4. The probe AppHost used the same mix.
- ASP.NET Core **10.0.15**: `api:latest` sets `ASPNET_VERSION=10.0.15` (`docker image inspect`), and the Api references `Microsoft.AspNetCore.OpenApi` 10.0.15.
- `postgres:18.3` (local image 7e32e9833a6f, built 2026-05-08): Debian 13.4, `gpg (GnuPG) 2.4.7` (Debian `2.4.7-21+deb13u1+b2`), libgcrypt 1.11.0, `pinentry-curses` 1.3.1, `pg_dump` 18.3, GNU tar 1.35.

**Read:**
- `microsoft/aspire@v13.6.5` (b33d222):
  - `src/Aspire.Hosting.Docker/Resources/ComposeNodes/Service.cs`, `DockerComposeEnvironmentContext.cs`, `DockerComposeEnvironmentResource.cs`, `DockerComposeServiceResource.cs`, `DockerComposePublishingContext.cs`;
  - `src/Aspire.Hosting/Publishing/ContainerRuntimeBase.cs`, `ContainerResourceBuilderExtensions.cs`, `ResourceBuilderExtensions.cs`;
  - `src/Aspire.Hosting.PostgreSQL/PostgresServerResource.cs`.
- `dotnet/aspnetcore@v10.0.15` (547fc16):
  - `src/DataProtection/DataProtection/src/KeyManagement/{KeyManagementOptions,KeyRingProvider,DefaultKeyResolver,XmlKeyManager,KeyRing}.cs`, `Repositories/FileSystemXmlRepository.cs`, `LoggingExtensions.cs`;
  - `src/Identity/Core/src/{SignInManager,SecurityStampValidator}.cs`.
- `docker-library/postgres@667894e`: `18/trixie/Dockerfile`, `18/trixie/docker-entrypoint.sh`.
- Repo:
  - `src/AppHost/AppHost.cs`, `src/Api/{AuthServices,OwnerCommands,Program}.cs`, `src/Migrator/Program.cs`, `src/Infrastructure/DatabaseLogins.cs`;
  - README "Running it" and "Recovering";
  - `aspire-output/docker-compose.yaml` (gitignored, keys only, no `.env*` read).

**Ran** (scratch `…\scratchpad\s5-src\`, nothing in the repo). Every container and volume is named `s5-src-*` and was removed afterwards. Nothing touched `aspire-compose-075c33a6-*`.
- `gpg/g1.sh` to `g4.sh` on `postgres:18.3`, in a tmpfs:
  - G1: the symmetric defaults (`--list-packets`).
  - G2: truncation, altered bytes and a wrong passphrase, in three modes (default, `-z0`, `--force-ocb`), on a 20 MB file. Each case logs gpg's exit code and the bytes gpg wrote to stdout.
  - G3: the passphrase cache, `--passphrase-file` with and without loopback, `-o` on a manipulated file, `--passphrase-fd`, and a `ps`/`/proc`/`GNUPGHOME` scan for a canary passphrase.
  - G4: a loopback prompt on a pty (`script`).
- `pg/p1.sh`, `p2.sh` on a throwaway `postgres:18.3` (`s5-src-pg`, `s5-src-pg2`):
  - `pg_dump -Fc`, then the TOC's ACL entries;
  - the statements `EnsureAsync` runs, against an empty database;
  - `pg_restore` with the role missing, with and without `--single-transaction`, with `--no-privileges`, with `-C`, and from stdin.
- `apphost/`: a throwaway AppHost (Aspire SDK 13.6.4, packages 13.6.5). It declares a `backup` container on `postgres:18.3` with:
  - a read-only `ContainerMountAnnotation` of `portfolio-dev-keys`;
  - `WithBindMount("./backups", "/backups")`;
  - `PGPASSWORD` from `postgres.Resource.PasswordParameter`;
  - `WaitFor(postgres)` and `WithExplicitStart()`;
  - `Profiles = ["ops"]`.

  I ran `aspire publish -o out` and read the compose file it wrote. Then I ran the file by hand as project `s5-src-probe`: `up -d --remove-orphans`, and `run --rm backup` with an empty bind variable, with the variable set from the shell, and with `-v`. Afterwards `down -v`.
- Volume ownership: a fresh volume populated by a `postgres:18.3` container, then mounted at `/home/app` by `api:latest`, compared with a fresh volume first mounted by `api:latest`.

---

## Findings

### SRC-1: gpg writes plaintext before it finds a truncation or an altered byte, and `-o` leaves the bad file behind. G5-2 is false as worded
**MUST FIX (restore step 1, Spike O 2, G5-2, the mutation table).** `EXECUTED 2026-11-16: sh g2.sh "" | "-z0" | "--force-ocb"` and `sh g3.sh` (case E), on `postgres:18.3`.
**Where:** restore step 1 (lines 108-109, "each refuse before anything is written"); G5-2 (line 254); the mutation rows "Truncate", "Flip" (lines 164-165).

**The defect:**
- The default symmetric mode is AES256-CFB with an MDC: `symkey enc packet: version 4, cipher 9, aead 0, s2k 3, hash 10` and `encrypted data packet … mdc_method: 2` (G1). The MDC is checked only **after** the last byte. gpg streams the plaintext out first.
- On a 20,000,000-byte file, gpg's exit code and the bytes it wrote to stdout were:

| Case | Default (CFB + MDC, zlib) | `-z0` | `--force-ocb` (AEAD) |
|---|---|---|---|
| Truncated by 1 byte | exit 2, **19,999,742** | exit 2, **19,999,999** | exit 2, **19,999,780** |
| Truncated at half | exit 2, 9,999,779 | exit 2, 9,999,959 | exit 2, 9,999,846 |
| One byte flipped mid-file | exit 2, **20,000,000** ("message has been manipulated") | exit 2, **20,000,000** | exit 2, 12,555,386 |
| One byte flipped 5 from the end | exit 2, 20,000,000 | exit 2, 20,000,000 | exit 2, 20,000,000 |
| Wrong passphrase | exit 2, **0** ("Bad session key") | exit 2, 0 | exit 2, 0 |

- The exit code is right in every case. The ordering is not: by the time gpg fails, the downstream `tar`, `pg_restore` or file has the data. Under CFB, an altered byte comes out as altered plaintext, all of it. OCB stops at the bad 4 MiB-ish chunk, but it still releases every chunk before it, and every byte before a truncation.
- `gpg -d -o out.bin` on a manipulated file exited 2 **and left `out.bin` in place, all 5,000,000 bytes** (G3 case E).
- "A wrong passphrase refuses before anything is written" holds only through the 2-byte quick check in the v4 session-key prefix. About 1 wrong passphrase in 65,536 passes that check. It then decrypts garbage and fails at the MDC, after the output has been written (`INFERRED`, RFC 4880 §5.7 and §5.13. Not run).

**What to do:** restore step 1 must never pipe gpg into anything that writes. Options, Kyle's choice:
- **a. Decrypt to a file, check, then use.** Decrypt into a `tmpfs` inside the restore container (`--tmpfs /work`), into a temporary name. On a non-zero exit, delete it and refuse. Only on exit 0 rename it, untar it and go on to step 2. The plaintext touches no disk, but the tmpfs counts against the container's memory. Size it, or drop the API's 512M-style limit for this service.
- **b. Two passes.** `gpg -d -o /dev/null` checks the file and must exit 0. Then a second, streaming pass. The input is a read-only mount, so it cannot change between the passes.

Either way, add a test that a file flipped near its **end** (the case that emits everything) is refused with the target untouched. Restate G5-2 as: "gpg exits non-zero for each, **after** emitting plaintext; the restore holds the output until gpg exits 0". It is then raised by this probe.

### SRC-2: restore step 4 cannot run as written. `EnsureAsync` fails on a database with no tables, only the Migrator runs it, and the Migrator migrates first. Nothing creates the target database
**MUST FIX (restore steps 3-5, Spike O 1, SCO-11).** `EXECUTED 2026-11-16: sh p1.sh, sh p2.sh` on `postgres:18.3`. Repo `SOURCE`: `src/Infrastructure/DatabaseLogins.cs:53-69,112-160`, `src/Migrator/Program.cs:37-56,66-72`.
**Where:** restore step 4 (lines 114-115, "Create the logins by the Migrator's routine (`DatabaseLogins.EnsureAsync`), before any data"); step 3; step 5 (line 116, "into the database the stack's environment names").

**The defect:**
- `EnsureAsync` does more than create logins:
  - It creates both roles, outside a transaction (`:55-56`).
  - Then, in one transaction, it re-asserts every grant (`:58-65`). `ApplyGrantsAsync` begins `REVOKE ALL ON ALL TABLES IN SCHEMA reporting` and grants on named tables (`:115-121`, `:148-149`).
- Against a database with no schema, both fail:
  - `ERROR: schema "reporting" does not exist`;
  - `ERROR: relation "institution" does not exist` (p1).
  - So step 4 would leave the two roles created and then throw.
- The only caller in a deployed stack is the Migrator process. It calls `MigrateAsync` before `EnsureAsync` (`Program.cs:39`, `:50`). On an empty server it creates the database and the whole schema (`:66-72`). `pg_restore --single-transaction` into that schema then fails on the first `CREATE TABLE`.
- The restore container is the postgres image (option a). It cannot run .NET code at all.
- Nothing creates `portfolio_dev`:
  - The image creates only `POSTGRES_DB`, which defaults to `postgres`. Today the Migrator creates the app's database (`Program.cs:66-72`, repo comment).
  - `pg_restore -d nope` fails `FATAL: database "nope" does not exist` (p1).
  - `pg_restore -C` cannot help: `options -C/--create and -1/--single-transaction cannot be used together` (p2).
- G5-1 itself is true (see Confirmed).

**What to do:** say who creates the database (`createdb -O postgres portfolio_dev`, as `postgres`, before step 5), and pick one of these for step 4. Kyle's choice:
- **a. Bare roles, from the restore script.** `CREATE ROLE portfolio_api LOGIN; CREATE ROLE portfolio_reporting LOGIN` in `psql`, which is exactly what `CreateIfMissingAsync` does (`:75-85`). Then `pg_restore`. Step 6, the Migrator, converges attributes, grants, role settings and passwords. Keeps SCO-11's order. The role names are then written in two places. Add a test that the script's list equals `DatabaseLogins.Api`/`.Reporting`.
- **b. `pg_restore --no-privileges`, with no step 4.** The dump's grants are skipped. With `-x` the restore succeeded with the role missing (p1, `r3`: exit 0, 2 rows). Step 6 then grants everything: `ApplyGrantsAsync` revokes and re-grants all of it anyway. The order problem disappears, and the "skip step 4" mutation goes with it. SCO-11 is then met by step 6, not by an order. The cost: between steps 5 and 6 the `pg_catalog` revokes and the plpgsql revoke are missing. The API is not running then.
- **c. A Migrator mode** (`migrator create-logins`) that runs only `CreateIfMissingAsync`. That means a new entry point in .NET for two `CREATE ROLE` statements.

The mutation "Run step 6 before step 5" (line 162) then needs the emptiness check before step 5 to name it. `pg_restore` fails on its own, but only after the Migrator has created an empty schema.

### SRC-3: the backup directory cannot be "an argument" to `docker compose run`, and an AppHost bind mount writes the backup beside `.env` when its variable is empty
**MUST FIX (backup item 3, option a, the runbook).** `EXECUTED 2026-11-16: aspire publish -o out` (CLI 13.6.4, packages 13.6.5), then `docker compose -p s5-src-probe … run --rm backup …`. `SOURCE@microsoft/aspire@b33d222`:
- `src/Aspire.Hosting/ContainerResourceBuilderExtensions.cs#L319-329`: a relative bind source is made absolute against the **AppHost directory**.
- `src/Aspire.Hosting.Docker/DockerComposeEnvironmentContext.cs#L87-119`: every bind mount becomes a `${<SERVICE>_BINDMOUNT_<n>}` placeholder.
- `src/Aspire.Hosting.Docker/DockerComposeEnvironmentResource.cs#L546-578`: `aspire deploy` writes that variable's default into `.env.<Environment>`, `onlyIfMissing: false`, on every deploy.

**Where:** lines 72-74 ("written to a directory outside the repository, which the command takes as an argument"); line 82 (`docker compose run --rm backup`); line 97 ("A backup sitting beside `.env` must not be decryptable").

**The defect:**
- Words after the service name reach the container's entrypoint as arguments (`run --rm --entrypoint echo backup /some/dir` printed `/some/dir`). But a host path means nothing inside the container. The directory has to be mounted.
- If the AppHost declares the mount, the publisher emits `source: "${BACKUP_BINDMOUNT_0}"`. `aspire publish` wrote it to `.env` **empty**.
- With the variable empty, `docker compose run --rm backup` **ran, and `/backups` was the compose file's own directory**. The file the probe wrote landed beside `.env` and `probe.env`, and the container could list both. In the real stack that directory is `aspire-output/`, inside the repository, next to every generated password. `INFERRED`: Compose resolves an empty bind source relative to the project directory.
- Under `aspire deploy` the default would be `<repo>/src/AppHost/backups`, also inside the repository (`INFERRED` from the source above; not deployed). Every redeploy rewrites it, so a hand edit to `.env` does not last.
- Setting the variable from the shell does override it (`BACKUP_BINDMOUNT_0=<dir> docker compose … run`: the file landed in `<dir>`).
- The passphrase file of G5-4 has the same problem. It must be mounted to be read "inside the container".

**What to do:**
- Do not declare the bind mount in the AppHost. The runbook command mounts both at run time:

  ```sh
  docker compose -p <project> -f aspire-output/docker-compose.yaml --env-file aspire-output/.env.<Environment> \
    run --rm -v "<dir>:/backups" -v "<passphrase file>:/run/passphrase:ro" backup
  ```

  `-v` on `run` works without any declaration (probe: `/out` mounted). The compose file is then complete for everything but the two paths only the operator knows.
- The script refuses:
  - when `/backups` is not a mount point (`mountpoint -q`, present in the image);
  - when it holds `docker-compose.yaml` or any `.env*`;
  - when it is not writable.
  Each refusal says why.
- A test runs the service with no `-v` and expects the refusal.

### SRC-4: the one-shot compose service is possible, with five details the draft does not state
**SHOULD FIX (option a, build step 2).** `EXECUTED 2026-11-16`, the probe publish and `s5-src-probe`. `SOURCE@microsoft/aspire@b33d222`:
- `Resources/ComposeNodes/Service.cs#L369-376`: `Profiles`, emitted as `profiles:`.
- `src/Aspire.Hosting/Publishing/ContainerRuntimeBase.cs#L644-649,883-893`: deploy runs `compose -f … --project-name … --env-file … up -d --remove-orphans`, with no `--profile`.
- `DockerComposeServiceResource.cs#L180-200`: `WaitFor` is emitted as `service_started`.
- `DockerComposePublishingContext.cs#L172-225`: container files become compose `configs`.

`SOURCE@docker-library/postgres@667894e 18/trixie/docker-entrypoint.sh#L331-335`.
**Where:** lines 82-85.

**What holds** (see Confirmed): a `profiles: [ops]` service is not started by the deploy's `up -d --remove-orphans`. `docker compose run backup` starts it without `--profile`, and starts `postgres` first.

**What the draft must add:**
1. **Healthy, not started.** `WaitFor(postgres)` published as `condition: "service_started"`. Override it to `service_healthy` in the callback, as the Migrator already does (`AppHost.cs:64-67`).
2. **Publish mode only.** Under `aspire run` a container resource is started by DCP. `WithExplicitStart()` stops that in run mode and has no effect on publish (no reference in `Aspire.Hosting.Docker`). Simpler: declare the service inside `if (IsPublishMode)`, as the key-ring mount is (`AppHost.cs:126-130`).
3. **Set the entrypoint.** The image's entrypoint starts the **server** whenever the first argument begins with `-` (`docker-entrypoint.sh#L333-335`). So `run --rm backup --out x`, on the default entrypoint, would start a second postgres on the restored volume. `WithEntrypoint("/ops/backup.sh")` published as `entrypoint:` (probe).
4. **Where the script lives.** The postgres image has none.
   - `WithContainerFiles("/ops", …)` with a source path copies the file into `aspire-output/<service>/` and references it as a compose `config` (`DockerComposePublishingContext.cs#L186-217`). That keeps "the compose file complete on its own". Not run.
   - Use a flat list of files. The recursion appends each sibling directory's name to the same `path` variable (`#L178`, `path += …`), so a second subdirectory would land under the first.
   - The alternative is a bind mount of the repo's script, with the same placeholder problem as SRC-3.
5. **`restart: "no"`, and no memory limit copied blindly.** SRC-1a's tmpfs needs room for the decrypted file.

**The superuser's password** reaches the service as `PGPASSWORD: "${POSTGRES_PASSWORD}"` (`WithEnvironment("PGPASSWORD", postgres.Resource.PasswordParameter)`). It is in the environment, not the arguments. `psql` authenticated with it: the probe's `database "portfolio_dev" does not exist` is a post-authentication error. That is the same exposure the Migrator already has (`aspire-output/docker-compose.yaml`, migrator `environment`). The draft's "never in … a process's arguments" (line 95) is about the passphrase, and holds for it (SRC-7).

### SRC-5: a key-ring volume created by the restore is root-owned at its root, and is never initialised from the API image
**SHOULD FIX (restore step 7).** `EXECUTED 2026-11-16`: `s5-src-v1`/`v2`/`v3` (above). Repo `AppHost.cs:120-130`. `SOURCE@dotnet/aspnetcore@547fc16 src/DataProtection/DataProtection/src/Repositories/FileSystemXmlRepository.cs#L132-150`.
**Where:** line 122 ("Write the key ring into the empty keys volume, owned by the API image's `app` user").

**The defect:**
- The volume is mounted at `/home/app`, not at `/home/app/keys`. The key ring is its `keys/` subdirectory.
- A volume first mounted by `api:latest` is copied up from the image: root `drwxr-x--- 1654:1654`, plus `.bashrc`, `.profile` and `.bash_logout`.
- A volume first written by a `postgres:18.3` container (the restore) has root `drwxr-xr-x 0:0`. When `api:latest` mounts it later there is **no** copy-up, because the volume is not empty. The API user then could not create `/home/app/x` (`Permission denied`). It could still write `keys/` once that was chowned to 1654.
- The keys themselves are fine either way. Data Protection writes a temp file and renames it within the keys directory (`#L132-150`). But the API's home directory is not what a deploy gives it.
- The keys directory can also hold a `*.tmp` mid-write (same lines).

**What to do:**
- The restore creates `keys/` and also sets the volume root to `1654:1654`, mode `0750`, as the image has it.
- Key files are `0600 1654:1654`. Extract as root with `--same-owner`, or `chown -R` after.
- `tar` only `keys/*.xml` on backup, never the dotfiles or a `.tmp`.
- The drill's "key ring" assertion also checks the volume root's owner and mode against a volume the API image initialised.

### SRC-6: a restore brings back sessions revoked after the backup was taken
**SHOULD FIX (the ruling "Sessions survive a restore", the runbook).** `SOURCE@dotnet/aspnetcore@547fc16 src/Identity/Core/src/SignInManager.cs#L380-383` (a cookie is valid while its stamp claim equals the user's stored stamp), `SecurityStampValidator.cs#L146,158`. Repo `OwnerCommands.cs:49-60` (`revoke-sessions` rotates the stamp), `AuthServices.cs:31,82-83` (a 7-day sliding cookie).
**Where:** line 17 (ruling 2); restore step 9 (lines 126-127).

**The defect:**
- The security stamp lives in `identity_user`, so a restore puts back the stamp as it was at the backup.
- Suppose a cookie was issued before the backup, and then `revoke-sessions` or a sign-out rotated the stamp. That cookie is accepted again after the restore. The key ring that decrypts it is restored too.
- That is the point of ruling 2. But it also undoes a revocation made for a **stolen** cookie (the README's own reason for `revoke-sessions`).
- `INFERRED` from source; not run.
- Separately, a session survives only if the restore comes within 7 days of the cookie's last use. The ticket's own expiry is unaffected by the key ring.

**What to do:** Kyle's choice:
- **a.** Keep it. The runbook says "if you revoked sessions since this backup, run `revoke-sessions` after the restore".
- **b.** The restore asks whether to keep sessions, defaulting to keep.
- **c.** The restore always rotates the stamp. Sessions then never survive, which reverses ruling 2.

The drill gains a case either way: a cookie revoked after the backup, accepted (a) or refused (c).

### SRC-7: pin gpg's parameters, and set a passphrase strength. The S2K is iterated SHA-512, not memory-hard
**SHOULD FIX (backup item 3, G5-4, the runbook).** `EXECUTED 2026-11-16: sh g1.sh, sh g3.sh, sh g4.sh`.
**Where:** line 71 ("encrypted with gpg's symmetric mode and a passphrase"); lines 94-97.

**The facts** (`postgres:18.3`, gpg 2.4.7):
- **Cipher:** `-c` gives AES256-CFB with an MDC, as a v4 SKESK. It is not AEAD (G1). `--force-ocb` gives a v5 SKESK and an OCB packet, LibrePGP's format (G2). gpg reads both. Keep the default: SRC-1 is needed either way, and v5 is not RFC 9580's v6 (`INFERRED`).
- **S2K:** mode 3 (iterated and salted), SHA-512, `count 65011712 (255)`, the largest count the format can encode. gpg-agent picks the count by calibration (`INFERRED` from gpg's documentation, not read at the pinned version). A slower host could write a weaker file. There is no Argon2 in 2.4.
- **Compression:** zlib (`compressed packet: algo=1`) on top of `pg_dump -Fc`'s gzip (`Compression: gzip` in the archive header, p2). The second pass compresses nothing.
- **Passphrase delivery:**
  - `--batch --passphrase-file` worked with and without `--pinentry-mode loopback` (G3 D).
  - `--passphrase-fd 3` worked, and `ps` showed only `gpg-agent --homedir /root/.gnupg --use-standard-socket --daemon` (G3 F).
  - On a pty, `--pinentry-mode loopback` prompted `Enter passphrase:` and encrypted (G4). Typed-ahead input was echoed before the prompt turned echo off.
  - The agent's curses pinentry with no `GPG_TTY` failed: `Operation cancelled` (G4).
  - A wrong `--passphrase-file` straight after a right one was refused. The agent did not serve a cached passphrase (G3 A).
  - The canary passphrase was in no `/proc/*/cmdline`, no `/proc/*/environ` and no file under `GNUPGHOME` (G3 G).
  - gpg-agent is started per container and dies with the `--rm` container.

**What to do:**
- Write the parameters out, so the file does not depend on the host: `--s2k-mode 3 --s2k-digest-algo SHA512 --s2k-count 65011712 --s2k-cipher-algo AES256 --cipher-algo AES256 --compress-algo none --no-symkey-cache`. Run gpg with `--pinentry-mode loopback` always: from a file in batch, or from the terminal (`docker compose run` allocates a tty by default).
- With a fast hash and no memory hardness, the passphrase carries the protection. The runbook sets a floor (for example, six diceware words, or 20 random characters) and the command refuses a shorter one. That is Kyle's number to choose.
- A stolen backup is offline-attackable forever, and it holds the key ring (SRC-8).

### SRC-8: G5-3, answered from source. The ring is stable enough to take a moment apart from the dump. Its keys are plaintext XML, and they are encryption keys, not only signing keys
**NOTE (G5-3, Spike O 3, ruling 2's wording).** `SOURCE@dotnet/aspnetcore@547fc16 src/DataProtection/DataProtection/src/`:
- `KeyManagement/KeyManagementOptions.cs#L18-21`: a new key lives 90 days. The propagation window is 2 days and the ring refreshes every 24 hours.
- `KeyManagement/KeyRingProvider.cs#L103-165`:
  - With no default key, a key is created and activated now.
  - Otherwise, when the default key expires within refresh + propagation (3 days), its successor is created, active from the old key's expiry.
- `KeyManagement/KeyRing.cs#L57-62` and `DefaultKeyResolver.cs#L160-173`: an expired key stays in the ring and still unprotects. Only a revoked one does not.
- `KeyManagement/XmlKeyManager.cs#L545-553` and `LoggingExtensions.cs#L142`: with no `ProtectKeysWith*`, which is the case here (`AuthServices.cs:103-105`), the key is written unencrypted. Warning event 35 is logged: "No XML encryptor configured. Key {KeyId} may be persisted to storage in unencrypted form". The file is `key-<guid>.xml`.

**Answers:**
- The ring gains a file at first start, then about every 87 days. Each new key exists 3 days before it is used. So any snapshot of `keys/` after first start holds the key that encrypts current cookies. A ring taken a moment after the dump is safe. G5-3's first half is raised by source.
- A ring restored after its newest key has expired is not a failure. On first use the API creates a new key, active now, and the old keys still decrypt old cookies (`KeyRingProvider.cs#L150-156`). The cookie's own 7-day expiry (SRC-6) is the binding limit, not the key's.
- Ruling 2 says "the file holds a signing key". A Data Protection key is a master key for authenticated encryption (encrypt and MAC). Holding it lets someone read and **mint** a session cookie, given the security stamp, which the same backup holds. Say "a key that signs in as the owner".
- G5-3's second half (an old cookie accepted) still needs the drill. It is `INFERRED` until then.

### SRC-9: a database-only dump carries no database-level ACL and no role settings, so the snapshot is equal only after step 6
**NOTE (restore steps 5-6, the drill's catalog assertion).** `EXECUTED 2026-11-16: sh p1.sh, sh p2.sh`.
**Where:** lines 116-121, 152-153.

**The facts:**
- The custom dump's TOC carried:
  - ACLs on `SCHEMA reporting`, `LANGUAGE plpgsql`, `pg_catalog FUNCTION lo_create(oid)` and the tables;
  - **no** `DATABASE` entry.
- After a restore into a database made by `CREATE DATABASE`, `datacl` was empty: PUBLIC's default `CONNECT, TEMPORARY`, and no `GRANT CONNECT … TO portfolio_api`.
- Role settings (`ALTER ROLE … SET statement_timeout`) are cluster-wide. They were not in the dump.
- The privileges of the `postgres` and `template1` databases are not in a dump of `portfolio_dev`.
- `-C` would bring the database ACL back (p2: `{postgres=CTc/postgres,=c/postgres,portfolio_api=c/postgres}`), but it cannot be combined with `-1` (SRC-2).

**So:** step 6 is what restores them. `EnsureAsync` sets every one (`DatabaseLogins.cs:126-133,167-178`). The drill asserts the snapshot after step 6. A mutation "skip step 6" fails on `CONNECT` and on the reporting login's `statement_timeout`. Add it to the table.

The manifest's PostgreSQL and `pg_dump` versions (line 75) duplicate the archive header, which `pg_restore -l` prints without decrypting anything more: `Dumped from database version: 18.3`, `Dumped by pg_dump version: 18.3`, `Dump Version: 1.16-0`. Keep the manifest copy for the check in step 2, or read the header instead.

### SRC-10: gpg is in the postgres image by accident of its build, and the tag is mutable
**NOTE (line 79-80, "Where it runs").** `SOURCE@docker-library/postgres@667894e 18/trixie/Dockerfile#L19-27,92`.
- The image installs `gnupg` to verify its own downloads, and keeps it. Nothing promises it. `openssl`, `zstd` and `mountpoint` are also present, and `age` and `lz4` are absent (`EXECUTED 2026-11-16: command -v …` on `postgres:18.3`).
- Upstream's `18/trixie` now builds `PG_VERSION 18.7-1.pgdg13+2`. The local `postgres:18.3` was built 2026-05-08.
- The drill runs "on the image the compose file names" (line 147). Add a test that `gpg --version` in that image reports 2.4.x and the expected defaults, so a rebuild that drops or changes gpg fails in CI, not at a restore.

### SRC-11: a restore of a backup taken before enrolment reopens the spent setup code
**NOTE (line 129, "the owner is restored, so enrolment stays closed").** Repo `OwnerCommands.cs:63-65` comment, README "After `reset-owner`" (a deploy writes the same `SETUP_CODE` every time).
- The claim holds when the backup has an owner.
- A backup taken before enrolment restores an empty `used_setup_code`. The deploy state still writes the code spent since then, so that code enrols again. `INFERRED`; not run.
- Either the restore refuses a backup with no owner, or the runbook says to set a fresh `SETUP_CODE` first. That is Kyle's choice.

### SRC-12: marker form
**NOTE (lines 64-67, 80, 117).** "`SOURCE`, the PostgreSQL 18 documentation" is a `DOCS@<date> <url>` claim under `process.md`'s table. "`EXECUTED 2026-11-16`, `postgres:18.3`" names no command. Name them, for example `DOCS@2026-11-16 https://www.postgresql.org/docs/18/app-pgdump.html` and `EXECUTED 2026-11-16: docker run --rm postgres:18.3 sh -c 'command -v …'`.

---

## Confirmed (do not re-check)

- `postgres:18.3` ships `pg_dump`, `pg_restore`, `gpg` 2.4.7, `openssl` and `tar`, and not `age`. `EXECUTED 2026-11-16: docker run --rm postgres:18.3 sh -c 'command -v …; gpg --version'`.
- **G5-1 is true.** A dump whose grants name a missing role fails at the first grant: `ERROR: role "portfolio_api" does not exist / Command was: GRANT USAGE ON SCHEMA reporting TO portfolio_api`. With `--single-transaction` it exits 1 and leaves **0** tables. Without it, `pg_restore` carries on, restores the rows and exits 1 with "errors ignored on restore: 2". `EXECUTED 2026-11-16: sh p1.sh`. The mutation "Skip step 4" (line 161) fails as the table says. `--single-transaction` implies stopping on the first error. Keep `--exit-on-error` anyway, for clarity.
- `pg_restore` reads a custom archive from stdin into a single transaction. `EXECUTED` p1 (`r4`).
- A wrong passphrase is refused before gpg writes a byte (`Bad session key`, 0 bytes, exit 2), in all three modes (`EXECUTED` G2), with the quick-check caveat of SRC-1.
- **G5-4 is true** for a mounted file, an fd and the terminal (loopback): nothing in `ps`, `/proc/*/environ` or `GNUPGHOME` (`EXECUTED` G3, G4). The terminal path needs `--pinentry-mode loopback`. The curses pinentry fails without `GPG_TTY` (`EXECUTED` G4).
- The Docker Compose publisher supports `profiles`. A profiled service is not started by `aspire deploy`'s `up -d --remove-orphans`, and `docker compose run <service>` runs it without `--profile`, after starting its `depends_on`. `EXECUTED 2026-11-16`, `s5-src-probe`. `SOURCE@microsoft/aspire@b33d222 Service.cs#L369-376, ContainerRuntimeBase.cs#L644-649`.
- A second `ContainerMountAnnotation` of `portfolio-dev-keys` with `isReadOnly: true` publishes as `read_only: true`, and the top-level volume is declared once. Inside, `touch /keys/x` gave `Read-only file system`. `EXECUTED`, the probe publish and `s5-src-probe`. `SOURCE DockerComposePublishingContext.cs#L230-246`.
- `PGPASSWORD` from `postgres.Resource.PasswordParameter` publishes as `${POSTGRES_PASSWORD}`, an environment variable and not an argument. `EXECUTED`, the probe publish.
- Data Protection: 90-day keys, successor created 3 days ahead, expired keys still decrypt, keys unencrypted at rest here with warning 35. `SOURCE@dotnet/aspnetcore@547fc16` (SRC-8).
- A restored database needs no migration: the dump holds `__EFMigrationsHistory` like any table in `public`. `MigrateAsync` applies only what that table lacks, and the Migrator then runs `EnsureAsync` on every run (`src/Migrator/Program.cs:37-56`). That is step 6 as written. Restoring under new passwords (G5-5) follows from `SetPasswordAsync` running unconditionally (`DatabaseLogins.cs:67-68`). `SOURCE` repo; the round trip itself is the drill's to execute.
- The custom format records its own versions and compression (`Dumped from database version: 18.3`, `Compression: gzip`). `EXECUTED` p2.
