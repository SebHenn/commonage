#!/bin/sh
# Restores a backup made with scripts/backup.sh. Everything currently in the archive is replaced.
#
#   scripts/restore.sh [--yes] [--database-only] <backup-folder>
#
# --database-only leaves the uploaded files as they are. scripts/update.sh uses it when it moves the archive to a new
# PostgreSQL version, which changes nothing in the files.
#
# Restore into the same or a newer version of Commonage; the app upgrades the database when it starts.
# See docs/operations.md.
set -eu

export MSYS_NO_PATHCONV=1

confirmed=no
database_only=no
while [ $# -gt 0 ]; do
    case "$1" in
        --yes) confirmed=yes ;;
        --database-only) database_only=yes ;;
        -*) echo "Usage: scripts/restore.sh [--yes] [--database-only] <backup-folder>" >&2; exit 2 ;;
        *) break ;;
    esac
    shift
done
if [ $# -ne 1 ]; then
    echo "Usage: scripts/restore.sh [--yes] [--database-only] <backup-folder>" >&2
    exit 2
fi

folder=$(cd "$1" && pwd)
cd "$(dirname "$0")/.."

for file in database.dump media.tar SHA256SUMS; do
    [ -f "$folder/$file" ] || { echo "$folder/$file is missing. Is this a Commonage backup folder?" >&2; exit 1; }
done

echo "Checking the backup..."
if command -v sha256sum >/dev/null 2>&1; then
    (cd "$folder" && sha256sum -c --quiet SHA256SUMS)
else
    (cd "$folder" && shasum -a 256 -c --quiet SHA256SUMS)
fi

if [ "$confirmed" != yes ]; then
    scope="database and files"
    [ "$database_only" != yes ] || scope="database"
    printf 'This replaces the whole archive (%s) with the backup in %s.\nType "restore" to continue: ' "$scope" "$folder"
    read -r answer
    [ "$answer" = restore ] || { echo "Nothing was changed."; exit 1; }
fi

echo "Stopping the app..."
docker compose stop web >/dev/null 2>&1 || true
docker compose up -d --wait db >/dev/null

# Nothing that is there now is touched until the backup has been read in full: the files are unpacked next to the
# current ones and the database is restored under another name. Only then are they swapped, and both swaps can be undone
# until the last step. A dump from a newer PostgreSQL, a damaged file or a full disk leaves the archive as it was.
phase=preparing
reason="the restore stopped unexpectedly."
undo_database_swap=no
undo_file_swap=no
warn() { echo "Warning: $1" >&2; }
db() { docker compose exec -T db "$@"; }
psql_postgres() { db psql --username=commonage --dbname=postgres -Atc "$1"; }
app_files() { docker compose run --rm --no-deps -T --entrypoint sh web -c "$1"; }

back_to_how_it_was() {
    code=$?
    trap - EXIT
    if [ "$phase" = preparing ] && [ "$code" -ne 0 ]; then
        # Whatever was switched is switched back, then what was made for the restore is removed.
        if [ "$undo_file_swap" = yes ]; then
            app_files 'rm -rf /app/App_Data/media && mv /app/App_Data/media.before /app/App_Data/media' >/dev/null 2>&1 \
                || warn "the old files could not be put back: they are in the folder media.before of the files volume."
        fi
        if [ "$undo_database_swap" = yes ]; then
            { db dropdb --username=commonage --if-exists --force commonage >/dev/null 2>&1 &&
                psql_postgres 'ALTER DATABASE commonage_old RENAME TO commonage' >/dev/null 2>&1; } \
                || warn "the old database could not be put back: it is the database commonage_old."
        fi
        db dropdb --username=commonage --if-exists --force commonage_restore >/dev/null 2>&1 \
            || warn "the database commonage_restore (a copy of the backup, with personal data) could not be removed."
        app_files 'rm -rf /app/App_Data/restoring' >/dev/null 2>&1 \
            || warn "the folder restoring (a copy of the backup's files, with personal data) in the files volume could not be removed."
        docker compose up -d web >/dev/null 2>&1 || true
        echo "The backup could not be restored: $reason The archive was left as it was." >&2
    fi
    exit "$code"
}
trap back_to_how_it_was EXIT

if [ "$(psql_postgres "select count(*) from pg_database where datname = 'commonage_old'" | tr -d '\r')" != 0 ]; then
    reason="the database commonage_old is left from an interrupted restore and may be the only copy of an archive. Look at it, then remove it with: docker compose exec db dropdb --username=commonage commonage_old"
    exit 1
fi

if [ "$database_only" != yes ]; then
    echo "Unpacking the uploaded files..."
    reason="the files could not be unpacked (is the disk full?)."
    app_files 'rm -rf /app/App_Data/restoring && mkdir /app/App_Data/restoring && tar -C /app/App_Data/restoring -xf - && [ -d /app/App_Data/restoring/media ]' \
        < "$folder/media.tar"
fi

echo "Restoring the database..."
reason="the database could not be prepared."
db dropdb --username=commonage --if-exists --force commonage_restore
db createdb --username=commonage commonage_restore
reason="the database dump could not be read (made by a newer PostgreSQL?)."
db pg_restore --username=commonage --dbname=commonage_restore --no-owner --exit-on-error < "$folder/database.dump"

echo "Switching to the restored archive..."
if [ "$database_only" != yes ]; then
    reason="the files could not be switched."
    app_files '{ [ ! -e /app/App_Data/media ] || mv /app/App_Data/media /app/App_Data/media.before; } && mv /app/App_Data/restoring/media /app/App_Data/media'
    undo_file_swap=yes
fi
reason="the database could not be switched."
psql_postgres 'ALTER DATABASE commonage RENAME TO commonage_old' >/dev/null
undo_database_swap=yes
psql_postgres 'ALTER DATABASE commonage_restore RENAME TO commonage' >/dev/null
# Done: nothing is switched back from here on. Clearing up what is left over is only tidiness.
phase=done
db dropdb --username=commonage --if-exists --force commonage_old >/dev/null 2>&1 \
    || warn "the old database (commonage_old) could not be removed; remove it with: docker compose exec db dropdb --username=commonage commonage_old"
if [ "$database_only" != yes ] && [ -f "$folder/erasures.jsonl" ]; then
    # What the archive has had removed (items deleted for good, binned or withdrawn) lives outside the database and the files, so it
    # is still the newer list. The backup's lines are added to it, and when the app starts it removes again whatever the older
    # database brought back. A backup from before the list existed has no such file.
    # A line is always ended first, so that a torn last line of one file is not glued to the first line of the other.
    if ! app_files 'umask 077; mkdir -p /app/App_Data/ledger && { cat; echo; cat /app/App_Data/ledger/erasures.jsonl 2>/dev/null || true; echo; } | grep -v "^$" | sort -u > /app/App_Data/ledger/erasures.new; mv /app/App_Data/ledger/erasures.new /app/App_Data/ledger/erasures.jsonl' \
        < "$folder/erasures.jsonl"; then
        # Starting the app now would show whatever was removed after this backup. The app stays stopped.
        echo "The archive was restored, but the list of removals could not be updated, so the app was NOT started: items removed after this backup was made would be public again. Fix the files volume, then run: docker compose up -d web (docs/operations.md)." >&2
        exit 1
    fi
fi
if [ "$database_only" = yes ]; then
    echo "Leaving the uploaded files as they are."
else
    app_files 'rm -rf /app/App_Data/media.before /app/App_Data/restoring' >/dev/null 2>&1 \
        || warn "the old files (folder media.before in the files volume) could not be removed."
fi

echo "Starting the app..."
docker compose up -d web >/dev/null
echo "Restored from $folder"
