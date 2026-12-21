# Sourced by backup.sh and restore.sh (slice-05.md, "Where the commands live").
# Nothing here is this application's: every name comes from the environment.
#
#   PGHOST, PGPORT, PGUSER, PGPASSWORD  libpq's own; the superuser, as the Migrator connects
#   BACKUP_DATABASE                     the database backed up, or restored into
#   BACKUP_ENVIRONMENT                  this stack's environment; a restore refuses another's
#   BACKUP_OWNER_TABLE                  schema.table that must hold a row (S5-5)
#   BACKUP_VERSION_QUERY                SQL returning the schema's latest version (a migration id)
#   BACKUP_FILES_ROOT                   the mounted volume holding the files kept beside the database
#   BACKUP_FILES_DIR                    the directory of them inside it
#   BACKUP_FILES_PATTERN                which of its files to take, one glob
#   BACKUP_FILES_OWNER                  uid:gid a restore gives them, the directory and the volume's root
#   BACKUP_FILES_ROOT_MODE, _DIR_MODE, _MODE   and the mode of each of the three
#   BACKUP_WAIT_SECONDS                 how long to wait for the server (default 60)
#
# The passphrase is read from /run/passphrase, mounted read-only, or from the terminal. Never from
# the environment or an argument (G5-4).

ops_dir=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
backups_dir=/backups
work_root=/work
current_step=start
passphrase_file=/run/passphrase

step() {
    current_step=$1
    echo "$script_name: step $1"
}

# A full work directory is its own error, never another step's: a dump that outgrew the tmpfs
# would otherwise be reported as whatever failed first, a wrong passphrase among them.
work_full() {
    local free
    free=$(df -Pk "$work_root" 2>/dev/null | awk 'NR == 2 {print $4}')
    [[ -n $free ]] && (( free < 16 ))
}

full_message() {
    echo "the work directory $work_root is full ($(df -Pk "$work_root" | awk 'NR == 2 {print $2}') KiB). Give the tmpfs more room"
}

refuse() {
    if work_full; then set -- "$(full_message)"; fi
    echo "$script_name: REFUSED at step $current_step: $*" >&2
    exit 2
}

fail() {
    if work_full; then set -- "$(full_message)"; fi
    echo "$script_name: FAILED at step $current_step: $*" >&2
    exit 1
}

# Anything set -e stops on is named by the step it stopped in, inside a function too (errtrace).
# Named once: the trap fires again in each caller the failure passes through. And it exits 1, not
# the command's own code: tar's is 2, which here means refused, with nothing written.
set -o errtrace
trap 'rc=$?; [[ -n ${failure_named:-} ]] || { failure_named=1; if work_full; then echo "$script_name: FAILED at step $current_step: $(full_message)" >&2; else echo "$script_name: FAILED at step $current_step: a command exited $rc" >&2; fi; }; (( BASH_SUBSHELL )) || exit 1' ERR

require_environment() {
    local name
    for name in PGHOST PGUSER BACKUP_DATABASE BACKUP_ENVIRONMENT BACKUP_OWNER_TABLE BACKUP_VERSION_QUERY \
        BACKUP_FILES_ROOT BACKUP_FILES_DIR BACKUP_FILES_PATTERN BACKUP_FILES_OWNER BACKUP_FILES_ROOT_MODE BACKUP_FILES_DIR_MODE BACKUP_FILES_MODE; do
        [[ -n ${!name:-} ]] || refuse "$name is not set"
    done
    files_dir=$BACKUP_FILES_ROOT/$BACKUP_FILES_DIR
}

# The host paths are mounted when the command runs, so a forgotten -v must be refused: a backup
# written into the container goes with it. A directory holding a deployment or a repository is
# refused too (SRC-3): the file is a credential, and one of those is served, synced or committed.
require_mounts() {
    local found
    mountpoint -q "$backups_dir" ||
        refuse "$backups_dir is not a mount. Name the host directory: -v \"<dir>:$backups_dir\""
    found=$(find "$backups_dir" -mindepth 1 -maxdepth 1 \( -name '.env*' -o -name .git -o -name '*.sln' -o -name '*.slnx' \
        -o -name 'compose*.y*ml' -o -name 'docker-compose*.y*ml' \) -printf '%f ')
    [[ -z $found ]] ||
        refuse "$backups_dir holds ${found% }, so it is a deployment's directory or a repository's. Keep backups in one of their own"
    mountpoint -q "$BACKUP_FILES_ROOT" ||
        refuse "$BACKUP_FILES_ROOT is not a mount, so the files kept beside the database are not there"
}

# A file's name as the manifest carries it, one to a line.
valid_file_name() {
    [[ $1 =~ ^[A-Za-z0-9][A-Za-z0-9._-]*$ ]]
}

# psql that stops on the first SQL error and prints bare values. psql otherwise exits 0
# after an error in a script it reads (R2-TST-7, EXECUTED).
q() {
    psql -X -At -q -v ON_ERROR_STOP=1 "$@"
}

# The healthcheck uses the local socket, which can answer before the server takes network
# connections on a new volume (R2-DBS-4, EXECUTED). So wait on the network, with a deadline.
wait_for_server() {
    local deadline=$((SECONDS + ${BACKUP_WAIT_SECONDS:-60}))
    until pg_isready -q -h "$PGHOST" ${PGPORT:+-p "$PGPORT"} -t 2; do
        ((SECONDS < deadline)) || fail "the server at $PGHOST did not take connections in ${BACKUP_WAIT_SECONDS:-60} s"
        sleep 1
    done
}

# The plaintext is staged in the work directory, so it must be memory: a lost mount would put it
# on a disk and nothing would notice (R2-TST-4).
require_tmpfs() {
    [[ $(stat -f -c %T "$work_root" 2>/dev/null) == tmpfs ]] ||
        refuse "the work directory $work_root is not a tmpfs, so the plaintext would reach a disk. The compose service mounts one; by hand, run with --tmpfs $work_root"
}

# A private directory inside the work directory, holding gpg's home too, removed on every path
# out, with gpg's agent stopped. gpg otherwise writes ~/.gnupg and leaves an agent running.
make_work_dir() {
    work=$(mktemp -d "$work_root/$script_name.XXXXXX")
    chmod 700 "$work"
    export GNUPGHOME=$work/gnupg
    mkdir -m 700 "$GNUPGHOME"
    trap cleanup EXIT
}

cleanup() {
    gpgconf --kill all >/dev/null 2>&1 || true
    [[ -z ${partial:-} ]] || rm -f "$partial"
    rm -rf "$work"
}

# The passphrase (S5-4): from the mounted file, or the terminal. One rule for its form in both
# scripts (R2-TST-2): strip one trailing LF or CRLF, then exactly one line of printable ASCII. That
# string is what is counted and what gpg is given: gpg reads only a file's first line, and a BOM or
# a carriage return would encrypt under a phrase nobody can type. $1 = "confirm" asks twice.
read_passphrase() {
    local raw again
    if [[ -e $passphrase_file || -L $passphrase_file ]]; then
        [[ -f $passphrase_file ]] ||
            refuse "$passphrase_file is not a file. Docker makes a directory there when the host's file is missing"
        [[ $(tr -d '\000' <"$passphrase_file" | wc -c) == $(wc -c <"$passphrase_file") ]] ||
            refuse "the passphrase in $passphrase_file holds a NUL byte"
        raw=$(cat "$passphrase_file"; echo x)
        raw=${raw%x}
    elif [[ -t 0 ]]; then
        read -r -s -p "Passphrase: " raw; echo >&2
        if [[ ${1:-} == confirm ]]; then
            read -r -s -p "Again: " again; echo >&2
            [[ $raw == "$again" ]] || refuse "the two passphrases differ"
        fi
    else
        refuse "no passphrase: mount it at $passphrase_file, or run with a terminal (-it)"
    fi
    if [[ $raw == *$'\r\n' ]]; then raw=${raw%$'\r\n'}; elif [[ $raw == *$'\n' ]]; then raw=${raw%$'\n'}; fi
    [[ -n $raw ]] || refuse "the passphrase is empty"
    [[ $raw != *$'\n'* ]] ||
        refuse "the passphrase has $(( $(grep -c '' <<<"$raw") )) lines; it must be one, as gpg reads only the first"
    [[ $raw != $'\xef\xbb\xbf'* ]] || refuse "the passphrase starts with a byte-order mark, which no one can type"
    local LC_ALL=C
    [[ $raw =~ ^[[:print:]]+$ ]] || refuse "the passphrase holds a character that is not printable ASCII"
    passphrase=$raw
}

# gpg's parameters, written out so the file does not depend on the host (SRC-7). The passphrase
# goes on a descriptor, from a builtin: never an argument, the environment or a file.
gpg_common=(--batch --quiet --no-tty --yes --pinentry-mode loopback --passphrase-fd 3 --no-symkey-cache)

encrypt() {
    gpg "${gpg_common[@]}" --symmetric --s2k-mode 3 --s2k-digest-algo SHA512 --s2k-count 65011712 \
        --s2k-cipher-algo AES256 --cipher-algo AES256 --compress-algo none \
        --output "$2" "$1" 3< <(printf '%s' "$passphrase")
}

# Decrypt $1 to $2, and succeed only when gpg exited 0 AND said DECRYPTION_OKAY and GOODMDC (G5-2).
# gpg writes the plaintext before it finds a file altered, and exits 0 for a file never encrypted
# (R2-TST-1, EXECUTED). On failure the output is deleted and gpg_failure says why: a wrong
# passphrase and a change in the first packet look the same to gpg, so they share one message.
decrypt_verified() {
    local status=$work/gpg.status rc=0
    gpg "${gpg_common[@]}" --status-fd 4 --decrypt --output "$2" "$1" \
        3< <(printf '%s' "$passphrase") 4>"$status" 2>"$work/gpg.err" || rc=$?
    if (( rc == 0 )) && grep -q '^\[GNUPG:\] DECRYPTION_OKAY' "$status" && grep -q '^\[GNUPG:\] GOODMDC' "$status"; then return 0; fi # verified
    [[ $2 == /dev/null ]] || rm -f "$2"
    if ! grep -q '^\[GNUPG:\] BEGIN_DECRYPTION' "$status"; then
        gpg_failure="the file is not encrypted"
    elif ! grep -q '^\[GNUPG:\] PLAINTEXT' "$status"; then
        gpg_failure="the passphrase is wrong, or the file was altered at its start"
    else
        gpg_failure="the file is damaged or was altered: it fails its integrity check"
    fi
    return 1
}

# The manifest's header lines that describe a database, as the restore compares them. One
# definition, so the backup's and the restore's agree by construction.
database_lines() {
    q -d "$1" <<'SQL'
SELECT 'encoding ' || pg_encoding_to_char(encoding) FROM pg_database WHERE datname = current_database();
SELECT 'locale_provider ' || datlocprovider::text FROM pg_database WHERE datname = current_database();
SELECT 'collate ' || datcollate FROM pg_database WHERE datname = current_database();
SELECT 'ctype ' || datctype FROM pg_database WHERE datname = current_database();
SELECT 'locale ' || coalesce(datlocale, '') FROM pg_database WHERE datname = current_database();
SQL
}

# A table line is "table <schema.name> <count> <32 hex>". Anything else is refused, so that a
# checksum that failed on both sides cannot compare equal (R2-TST-7).
valid_table_line() {
    [[ $1 =~ ^table\ [^\ ]+\ [0-9]+\ [0-9a-f]{32}$ ]]
}
