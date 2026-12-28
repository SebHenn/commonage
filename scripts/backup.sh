#!/bin/sh
# Backs up a Commonage archive that runs with Docker Compose: the database and all uploaded files.
#
#   scripts/backup.sh [target-directory]      (default: ./backups)
#
# Writes a new folder commonage-<date>-<time> with database.dump, media.tar and SHA256SUMS, and only once the dump and
# the archive have been read back: a backup that failed leaves nothing behind. Copy it to another disk or place; a backup
# on the same server is lost with the server. The app can keep running meanwhile.
# Backups contain everything in the archive, including contributors' personal data: keep them safe, and delete
# old ones you no longer need. See docs/operations.md.
set -eu
# A backup holds everything, so only the person who makes it can read it.
umask 077

# Git Bash on Windows would otherwise turn paths such as /app/App_Data into Windows paths.
export MSYS_NO_PATHCONV=1
cd "$(dirname "$0")/.."

target=${1:-backups}
stamp=$(date -u +%Y%m%d-%H%M%S)
folder="$target/commonage-$stamp"
# Written here first and renamed at the end. The name does not start with "commonage-", so what was left by a backup that
# failed is never taken for a backup: not by the rotation in docs/deployment.md, not by scripts/update.sh.
partial="$target/.partial-commonage-$stamp"
mkdir -p "$target"
# What a killed backup left behind (a trap cannot run then) holds a full copy of the archive; nobody would look for it.
find "$target" -maxdepth 1 -name '.partial-commonage-*' -mmin +1440 -exec rm -rf {} + 2>/dev/null || true
mkdir -p "$partial"
finished=no
cleanup() {
    [ "$finished" = yes ] || rm -rf "$partial"
}
trap cleanup EXIT
trap 'exit 1' HUP INT TERM

sha256() {
    if command -v sha256sum >/dev/null 2>&1; then sha256sum "$@"; else shasum -a 256 "$@"; fi
}

# Never recreates the database container: during an update that moves to a new PostgreSQL major, the new compose files
# would start an empty database instead of the one that has to be backed up.
docker compose up -d --wait --no-recreate db >/dev/null

# The database first, then the files: an upload in between leaves an extra file, which does no harm.
echo "Backing up the database..."
docker compose exec -T db pg_dump --username=commonage --dbname=commonage --format=custom > "$partial/database.dump"

# Left out: zoom pictures (made again from the previews), temporary files of uploads that are still arriving, and the
# staging folder of imports, which can hold another archive's export with personal data and is deleted within a day.
# tar exits with 1 when something changed while it read, which happens whenever the running app writes into the folder (an
# upload, the health check). Everything it could read is in the archive, and originals are renamed into place only
# when they are whole, so only 2 and higher count as a failure.
echo "Backing up the uploaded files..."
status=0
docker compose run --rm --no-deps -T --entrypoint tar web -C /app/App_Data \
    --exclude=media/tiles --exclude=media/import-staging --exclude='*.uploading' -cf - media > "$partial/media.tar" || status=$?
if [ "$status" -gt 1 ]; then
    echo "Backing up the uploaded files failed (tar exited with $status). No backup was made." >&2
    exit 1
fi

# The list of what the archive has had removed (items deleted for good, in the bin or withdrawn, as hashes without names). It lives
# in App_Data/ledger, beside the media folder, so that restoring an older backup does not take it back in time; this copy lets a
# new server that restores the backup start with it too. An archive without one gets an empty file.
echo "Backing up the list of removals..."
docker compose run --rm --no-deps -T --entrypoint sh web -c 'cat /app/App_Data/ledger/erasures.jsonl 2>/dev/null || true' > "$partial/erasures.jsonl" \
    || { echo "The list of removals could not be read. No backup was made." >&2; exit 1; }

# The backup is only kept once it can be read back.
echo "Checking the backup..."
(cd "$partial" && sha256 database.dump media.tar erasures.jsonl > SHA256SUMS)
docker compose exec -T db pg_restore --list < "$partial/database.dump" > /dev/null \
    || { echo "The database dump cannot be read. No backup was made." >&2; exit 1; }
# tar also exits with 1 when the container did not start at all, which leaves an empty file that reads as an empty archive.
listing=$(tar -tf - < "$partial/media.tar") \
    && printf '%s\n' "$listing" | grep -q '^media/' \
    || { echo "The file archive cannot be read or holds no files. No backup was made." >&2; exit 1; }
(cd "$partial" && sha256 -c --quiet SHA256SUMS) \
    || { echo "The checksums do not match. No backup was made." >&2; exit 1; }

# For a script that has to find this backup again (scripts/update.sh): the newest folder may be someone else's.
if [ -n "${COMMONAGE_BACKUP_PATH_FILE:-}" ]; then
    printf '%s\n' "$folder" > "$COMMONAGE_BACKUP_PATH_FILE"
fi
mv "$partial" "$folder"
finished=yes
echo "Backup written to $folder"

# Admins see this date in the app. It sits next to the media folder, so restoring an old backup does not bring back an
# old date. Failing to write it leaves the backup as good as it is, so it only gets a warning.
if ! date -u +%Y-%m-%dT%H:%M:%SZ | docker compose run --rm --no-deps -T --entrypoint sh web -c 'cat > /app/App_Data/last-backup'; then
    echo "Warning: could not tell the app about this backup, so it may show the last backup as overdue." >&2
fi
