#!/usr/bin/env bash
# slice-05.md, "restore". Run by `docker compose run --rm restore <file>`, on the postgres image,
# and followed by the deploy's own `up -d`, whose Migrator puts back the logins, their grants and
# the database's settings (S5-1, S5-3).
#
# Each step is logged by name.
set -euo pipefail
umask 077
script_name=restore
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"

require_environment
require_mounts
[[ $# -eq 1 ]] || refuse "name the backup file to restore, one of: $(ls -1 "$backups_dir" 2>/dev/null | grep -v '^\.' | tr '\n' ' ')"
file=$1
[[ $file != */* && $file != .* ]] || refuse "give the file's name in $backups_dir, not a path"
[[ -f $backups_dir/$file ]] || refuse "$file is not in $backups_dir"

working="${BACKUP_DATABASE}_restoring"
require_tmpfs
# gpg writes about the file's size, as nothing is compressed, and the archive is then unpacked
# beside it: twice the file, or the tmpfs fills and the error looks like a bad file.
size=$(stat -c %s "$backups_dir/$file")
free=$(( $(df -Pk "$work_root" | awk 'NR == 2 {print $4}') * 1024 ))
(( free >= 2 * size )) ||
    refuse "the work directory $work_root has $free bytes free, and this backup needs twice its $size bytes"
read_passphrase
make_work_dir
wait_for_server

# 1. Decrypt and verify. Nothing reads the output until gpg has exited 0 and said both
#    DECRYPTION_OKAY and GOODMDC (G5-2).
step "1 decrypt"
# step 1 begins
decrypt_verified "$backups_dir/$file" "$work/archive.tar" || refuse "$gpg_failure"
tar -xf "$work/archive.tar" -C "$work" manifest db.dump files 2>/dev/null || refuse "$file decrypts, but is not a backup archive"
# step 1 ends
rm -f "$work/archive.tar"

# 2. Read the manifest.
step "2 manifest"
manifest=$work/manifest
value() { awk -v k="$1" '$1 == k {sub(/^[^ ]+ ?/, ""); print; exit}' "$manifest"; }
[[ $(value format) == 1 ]] || refuse "not a manifest this script reads (format '$(value format)')"
while read -r line; do
    [[ $line == table\ * ]] || continue
    valid_table_line "$line" || refuse "the manifest has a malformed line: $line"
done <"$manifest"
named=$(awk '$1 == "file" {print $2}' "$manifest" | sort)
[[ -n $named ]] || refuse "the manifest names no file kept beside the database"
[[ $(value environment) == "$BACKUP_ENVIRONMENT" ]] ||
    refuse "this backup is from the '$(value environment)' environment, and this is '$BACKUP_ENVIRONMENT'"
server=$(q -d postgres -c "SHOW server_version_num")
(( $(value server_version_num) / 10000 <= server / 10000 )) ||
    refuse "this backup is from PostgreSQL $(( $(value server_version_num) / 10000 )), newer than this server's $(( server / 10000 ))"
owner=$(grep "^table $BACKUP_OWNER_TABLE " "$manifest" || true)
[[ -n $owner ]] || refuse "the manifest has no line for the owner table $BACKUP_OWNER_TABLE"
[[ $(awk '{print $3}' <<<"$owner") != 0 ]] ||
    refuse "this backup has no owner: it was taken before enrolment, and would reopen a spent setup code"

# 3. The target must be empty: no database under the real name, and no file where the files go,
#    both looked at before anything is dropped. A working database left by an
#    earlier failed restore is dropped (S5-9). There is no --replace (S5-7).
step "3 target"
exists() { [[ -n $(q -d postgres -v name="$1" <<<"SELECT 1 FROM pg_database WHERE datname = :'name'") ]]; }
! exists "$BACKUP_DATABASE" ||
    refuse "the database $BACKUP_DATABASE exists. A restore needs an empty stack: remove the volumes with 'down -v' first"
present=$(find "$files_dir" -mindepth 1 -printf '%f ' 2>/dev/null || true)
[[ -z $present ]] ||
    refuse "$files_dir holds ${present% }. A restore needs an empty stack: remove the volumes with 'down -v' first"
if exists "$working"; then q -d postgres -v name="$working" <<<'DROP DATABASE :"name"'; fi

# 4. The working database, with the manifest's encoding and locale.
step "4 create"
provider=$(value locale_provider)
case $provider in
    c) locale_clause="LOCALE_PROVIDER libc" ;;
    b) locale_clause="LOCALE_PROVIDER builtin BUILTIN_LOCALE :'locale'" ;;
    i) locale_clause="LOCALE_PROVIDER icu ICU_LOCALE :'locale'" ;;
    *) refuse "the manifest's locale provider '$provider' is not one this script knows" ;;
esac
q -d postgres -v name="$working" -v encoding="$(value encoding)" -v collate="$(value collate)" \
    -v ctype="$(value ctype)" -v locale="$(value locale)" <<SQL
CREATE DATABASE :"name" TEMPLATE template0 ENCODING :'encoding' $locale_clause LC_COLLATE :'collate' LC_CTYPE :'ctype';
SQL

# 5. The data, with no privileges: the Migrator grants everything after (S5-1, G5-7). One
#    transaction, so a failure leaves no object behind (DBS-9, EXECUTED).
step "5 pg_restore"
pg_restore --no-privileges --single-transaction --exit-on-error -d "$working" "$work/db.dump" ||
    fail "pg_restore refused the dump. Nothing was restored; run the restore again with a good file"

# 6. Check against the manifest. Rows, not schema: that the schema is the one backed up rests on
#    the file being authentic, and the drill compares it.
step "6 check"
{
    database_lines "$working"
    echo "latest_migration $(q -d "$working" -c "SELECT coalesce(($BACKUP_VERSION_QUERY), '')")"
    q -d "$working" -f "$ops_dir/checksum.sql"
} >"$work/restored"
grep -E '^(encoding|locale_provider|collate|ctype|locale|latest_migration|table) ' "$manifest" | sort >"$work/expected"
sort "$work/restored" >"$work/actual"
if ! diff -q "$work/expected" "$work/actual" >/dev/null; then
    # Name each table or setting that differs, from either side.
    # diff exits 1 here by definition, so pipefail must not stop the script before it names them.
    differs=$({ diff "$work/expected" "$work/actual" || true; } | awk '/^[<>]/ {print ($2 == "table" ? $3 : $2)}' | sort -u | tr '\n' ' ')
    fail "the restored database differs from the manifest in: ${differs% }. It stays under $working, where nothing serves it; run the restore again with a good file"
fi

# 7. The files, with the owner and modes the application's image leaves: a volume first written by
#    this container is otherwise root's (SRC-5, EXECUTED). Then what is on the volume, not what
#    was meant to be, is held against the manifest.
step "7 files"
mkdir -p "$files_dir"
find "$work/files" -mindepth 1 -maxdepth 1 -type f -exec cp -t "$files_dir" -- {} +
chown -R "$BACKUP_FILES_OWNER" "$BACKUP_FILES_ROOT"
find "$files_dir" -type f -exec chmod "$BACKUP_FILES_MODE" {} +
chmod "$BACKUP_FILES_DIR_MODE" "$files_dir"
chmod "$BACKUP_FILES_ROOT_MODE" "$BACKUP_FILES_ROOT"
written=$(find "$files_dir" -mindepth 1 -printf '%f\n' | sort)
if [[ $written != "$named" ]]; then
    differs=$(comm -3 <(echo "$named") <(echo "$written") | tr -d '\t' | tr '\n' ' ')
    fail "the files written differ from the manifest in: ${differs% }. Remove the volumes with 'down -v' before running the restore again"
fi

# 8. The real name, last. Until now nothing existed under the name the application uses, so no
#    failure above can be served by the next `up -d` (S5-9, R2-DBS-1).
step "8 rename"
q -d postgres -v from="$working" -v to="$BACKUP_DATABASE" <<<'ALTER DATABASE :"from" RENAME TO :"to"'
echo "$script_name: restored $file into $BACKUP_DATABASE. Now start the stack: 'up -d', or the deploy itself on a new machine. Its Migrator puts back the logins and their grants."
