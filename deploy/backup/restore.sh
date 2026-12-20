#!/usr/bin/env bash
# slice-05.md, "restore". Run by `docker compose run --rm restore <file>`, on the postgres image,
# and followed by the deploy's own `up -d`, whose Migrator puts back the logins, their grants and
# the database's settings (S5-1, S5-3).
#
# Build step 1 (this version): an unencrypted archive, and no key ring. Step 2 makes step 1 a
# decryption, and step 3 adds step 7. Each step is logged by name.
set -euo pipefail
script_name=restore
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"

require_environment
[[ $# -eq 1 ]] || refuse "name the backup file to restore, one of: $(ls -1 "$backups_dir" 2>/dev/null | grep -v '^\.' | tr '\n' ' ')"
file=$1
[[ $file != */* && $file != .* ]] || refuse "give the file's name in $backups_dir, not a path"
[[ -f $backups_dir/$file ]] || refuse "$file is not in $backups_dir"

working="${BACKUP_DATABASE}_restoring"
make_work_dir
wait_for_server

# 1. Unpack. (Step 2 of the build replaces this with decrypting and verifying.)
step "1 unpack"
tar -xf "$backups_dir/$file" -C "$work" manifest db.dump 2>/dev/null || refuse "$file is not a backup archive"

# 2. Read the manifest.
step "2 manifest"
manifest=$work/manifest
value() { awk -v k="$1" '$1 == k {sub(/^[^ ]+ ?/, ""); print; exit}' "$manifest"; }
[[ $(value format) == 1 ]] || refuse "not a manifest this script reads (format '$(value format)')"
while read -r line; do
    [[ $line == table\ * ]] || continue
    valid_table_line "$line" || refuse "the manifest has a malformed line: $line"
done <"$manifest"
[[ $(value environment) == "$BACKUP_ENVIRONMENT" ]] ||
    refuse "this backup is from the '$(value environment)' environment, and this is '$BACKUP_ENVIRONMENT'"
server=$(q -d postgres -c "SHOW server_version_num")
(( $(value server_version_num) / 10000 <= server / 10000 )) ||
    refuse "this backup is from PostgreSQL $(( $(value server_version_num) / 10000 )), newer than this server's $(( server / 10000 ))"
owner=$(grep "^table $BACKUP_OWNER_TABLE " "$manifest" || true)
[[ -n $owner ]] || refuse "the manifest has no line for the owner table $BACKUP_OWNER_TABLE"
[[ $(awk '{print $3}' <<<"$owner") != 0 ]] ||
    refuse "this backup has no owner: it was taken before enrolment, and would reopen a spent setup code"

# 3. The target must be empty: no database under the real name. A working database left by an
#    earlier failed restore is dropped (S5-9). There is no --replace (S5-7).
step "3 target"
exists() { [[ -n $(q -d postgres -v name="$1" <<<"SELECT 1 FROM pg_database WHERE datname = :'name'") ]]; }
! exists "$BACKUP_DATABASE" ||
    refuse "the database $BACKUP_DATABASE exists. A restore needs an empty stack: remove the volumes with 'down -v' first"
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

# 8. The real name, last. Until now nothing existed under the name the application uses, so no
#    failure above can be served by the next `up -d` (S5-9, R2-DBS-1).
step "8 rename"
q -d postgres -v from="$working" -v to="$BACKUP_DATABASE" <<<'ALTER DATABASE :"from" RENAME TO :"to"'
echo "$script_name: restored $file into $BACKUP_DATABASE. Now run the deploy's 'up -d': its Migrator puts back the logins and their grants."
