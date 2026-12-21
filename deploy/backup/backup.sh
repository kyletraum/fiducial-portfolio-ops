#!/usr/bin/env bash
# slice-05.md, "backup". Run by `docker compose run --rm backup`, on the postgres image.
#
# The database and the files kept beside it (here the key ring), encrypted, into one file in
# /backups. Each step is logged by name.
#
#   BACKUP_OWNER   uid:gid to give the file; the runbook passes the operator's own. Otherwise root's.
set -euo pipefail
# The .partial and the file are the operator's and no one else's: on a Linux host a bind-mounted
# file is otherwise readable by every local account.
umask 077
script_name=backup
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"

require_environment
[[ -z ${BACKUP_OWNER:-} || $BACKUP_OWNER =~ ^[0-9]+:[0-9]+$ ]] || refuse "BACKUP_OWNER must be uid:gid, as \$(id -u):\$(id -g) prints"
require_mounts
# Tried, not read from the mode: root passes a mode check that a read-only or squashed mount refuses.
probe=$(mktemp "$backups_dir/.backup-probe.XXXXXX" 2>/dev/null) || refuse "$backups_dir cannot be written to"
rm -f "$probe"
require_tmpfs
read_passphrase confirm
# gpg 2.4 has no memory-hard derivation, so the passphrase carries the protection (SRC-7).
words=$(wc -w <<<"$passphrase")
(( words >= 6 )) || refuse "the passphrase has $words word(s); a backup needs at least six, chosen by diceware"
make_work_dir
wait_for_server

# 1. One session opens the snapshot that the manifest and the dump share (DBS-3, EXECUTED). It
#    stays open until pg_dump exits. lock_timeout: a deploy at the wrong moment otherwise makes a
#    wait PostgreSQL cannot see, since one side of it is this script (R2-DBS-2, EXECUTED).
step "1 snapshot"
coproc SESSION { q -d "$BACKUP_DATABASE" 2>"$work/session.err"; }
session_pid=$SESSION_PID
to_session=${SESSION[1]}
from_session=${SESSION[0]}
echo "SET lock_timeout = '${BACKUP_LOCK_TIMEOUT:-30s}';" >&"$to_session"
echo "BEGIN ISOLATION LEVEL REPEATABLE READ, READ ONLY;" >&"$to_session"
echo "SELECT pg_export_snapshot();" >&"$to_session"
read -r -t 30 -u "$from_session" snapshot || fail "no snapshot: $(cat "$work/session.err")"
[[ $snapshot =~ ^[0-9A-F-]+$ ]] || fail "not a snapshot id: $snapshot"

# 2. The manifest, computed in that session.
step "2 manifest"
{
    echo "\\o $work/manifest.db"
    echo "SELECT 'database ' || current_database();"
    echo "SELECT 'server_version_num ' || current_setting('server_version_num');"
    echo "SELECT 'latest_migration ' || coalesce(($BACKUP_VERSION_QUERY), '');"
    echo "\\i $ops_dir/checksum.sql"
    echo "\\o"
    echo "\\echo manifest-done"
} >&"$to_session"
read -r -t 600 -u "$from_session" done || fail "the manifest was not computed: $(cat "$work/session.err")"
[[ $done == manifest-done ]] || fail "unexpected output from the session: $done"

# 3. The database, in the same snapshot.
step "3 dump"
pg_dump --format=custom --snapshot="$snapshot" --lock-wait-timeout="${BACKUP_LOCK_TIMEOUT:-30s}" \
    -d "$BACKUP_DATABASE" -f "$work/db.dump"
echo "COMMIT;" >&"$to_session"
exec {to_session}>&-
wait "$session_pid" || fail "the snapshot's session ended badly: $(cat "$work/session.err")"

{
    echo "format 1"
    echo "environment $BACKUP_ENVIRONMENT"
    echo "time $(date -u +%Y-%m-%dT%H:%M:%SZ)"
    echo "pg_dump_version $(pg_dump --version | awk '{print $NF}')"
    database_lines "$BACKUP_DATABASE"
    cat "$work/manifest.db"
} >"$work/manifest"

while read -r line; do
    [[ $line == table\ * ]] || continue
    valid_table_line "$line" || fail "the manifest has a malformed line: $line"
done <"$work/manifest"
owner=$(grep "^table $BACKUP_OWNER_TABLE " "$work/manifest" || true)
[[ -n $owner ]] || fail "the owner table $BACKUP_OWNER_TABLE is not in the database"
if [[ $(awk '{print $3}' <<<"$owner") == 0 ]]; then
    echo "$script_name: WARNING: $BACKUP_OWNER_TABLE is empty. This backup was taken before enrolment, and a restore will refuse it." >&2
fi

# 4. The files kept beside the database, only those of the pattern: an API writing one goes through
#    a temporary name. Taken a moment apart from the dump, which is safe for a key ring: a key is
#    made days before it is used (SRC-8).
step "4 files"
mkdir -m 700 "$work/files"
shopt -s nullglob
for path in "$files_dir"/$BACKUP_FILES_PATTERN; do
    kept=${path##*/}
    [[ -f $path && ! -L $path ]] || fail "$path is not a regular file"
    valid_file_name "$kept" || fail "$files_dir holds a file whose name the manifest cannot carry"
    cp -- "$path" "$work/files/$kept"
    echo "file $kept" >>"$work/manifest"
done
shopt -u nullglob
grep -q '^file ' "$work/manifest" || refuse "$files_dir has no $BACKUP_FILES_PATTERN. A backup without them would end every session"

# 5. One archive, encrypted, under a temporary name. The plaintext stays in the tmpfs.
step "5 encrypt"
latest=$(awk '$1 == "latest_migration" {print $2}' "$work/manifest")
name="$BACKUP_DATABASE-$(date -u +%Y%m%dT%H%M%SZ)-${latest:-none}.tar.gpg"
[[ ! -e $backups_dir/$name ]] || fail "$name exists: two backups in one second. Run the backup again"
tar -C "$work" -cf "$work/archive.tar" manifest db.dump files
partial="$backups_dir/.$name.partial"
encrypt "$work/archive.tar" "$partial"

# 6. Read it back by the restore's own test, and only then give it its name. A failure leaves
#    nothing under it, and the cleanup removes the .partial.
step "6 read back"
decrypt_verified "$partial" /dev/null || fail "the file does not read back: $gpg_failure"
if [[ -n ${BACKUP_OWNER:-} ]]; then
    chown "$BACKUP_OWNER" "$partial"
else
    echo "$script_name: the file is root's, mode 0600. Pass -e BACKUP_OWNER=\$(id -u):\$(id -g) to make it yours." >&2
fi
mv "$partial" "$backups_dir/$name"
partial=
echo "$script_name: wrote $name"
