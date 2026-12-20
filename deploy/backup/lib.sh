# Sourced by backup.sh and restore.sh (slice-05.md, "Where the commands live").
# Nothing here is this application's: every name comes from the environment.
#
#   PGHOST, PGPORT, PGUSER, PGPASSWORD  libpq's own; the superuser, as the Migrator connects
#   BACKUP_DATABASE                     the database backed up, or restored into
#   BACKUP_ENVIRONMENT                  this stack's environment; a restore refuses another's
#   BACKUP_OWNER_TABLE                  schema.table that must hold a row (S5-5)
#   BACKUP_VERSION_QUERY                SQL returning the schema's latest version (a migration id)
#   BACKUP_WAIT_SECONDS                 how long to wait for the server (default 60)

ops_dir=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
backups_dir=/backups
work_root=/work
current_step=start

step() {
    current_step=$1
    echo "$script_name: step $1"
}

refuse() {
    echo "$script_name: REFUSED at step $current_step: $*" >&2
    exit 2
}

fail() {
    echo "$script_name: FAILED at step $current_step: $*" >&2
    exit 1
}

# Anything set -e stops on is named by the step it stopped in, inside a function too (errtrace).
# Named once: the trap fires again in each caller the failure passes through.
set -o errtrace
trap 'rc=$?; [[ -n ${failure_named:-} ]] || { failure_named=1; echo "$script_name: FAILED at step $current_step: a command exited $rc" >&2; }' ERR

require_environment() {
    local name
    for name in PGHOST PGUSER BACKUP_DATABASE BACKUP_ENVIRONMENT BACKUP_OWNER_TABLE BACKUP_VERSION_QUERY; do
        [[ -n ${!name:-} ]] || refuse "$name is not set"
    done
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

# A private directory inside the work directory, removed on every path out.
make_work_dir() {
    work=$(mktemp -d "$work_root/$script_name.XXXXXX")
    chmod 700 "$work"
    trap 'rm -rf "$work"' EXIT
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
