#!/bin/sh
# Tests backup and restore end to end: fills a new archive through the web interface, backs it up, deletes
# everything (containers and volumes), restores the backup and checks that the archive is back as it was.
#
#   scripts/test-backup-restore.sh
#
# Runs as its own Compose project on ports 18080 and 15432, so it never touches your own archive. CI runs it on
# every pull request.
set -eu

export MSYS_NO_PATHCONV=1
cd "$(dirname "$0")/.."

export COMPOSE_PROJECT_NAME=commonage-backup-test
# The development setup only, even on a server whose .env switches on compose.production.yaml.
export COMPOSE_FILE=compose.yaml
export COMMONAGE_PORT=18080
export COMMONAGE_DB_PORT=15432
export POSTGRES_PASSWORD="backup-test-$(date +%s)"
export COMMONAGE_ADMIN_EMAIL=admin@example.org
export COMMONAGE_ADMIN_PASSWORD=Backup-test-password-1
# The login keys in the database are encrypted with this. The restore uses the same .env, and so the same key.
export COMMONAGE_LOGIN_KEY="$(head -c 32 /dev/urandom | base64 | tr -d '\n')"

base="http://127.0.0.1:$COMMONAGE_PORT"
work=$(mktemp -d)
# On Windows (Git Bash), native programs such as curl need C:/... rather than /tmp/... paths.
if command -v cygpath >/dev/null 2>&1; then work=$(cygpath -m "$work"); fi
jar="$work/cookies.txt"
photo=tests/Commonage.Tests/Fixtures/photo-with-gps.jpg

cleanup() {
    docker compose down --volumes --remove-orphans >/dev/null 2>&1 || true
    rm -rf "$work"
}
trap cleanup EXIT

fail() {
    echo "FAILED: $*" >&2
    docker compose logs web >&2 || true
    exit 1
}

sha256() {
    if command -v sha256sum >/dev/null 2>&1; then sha256sum "$1"; else shasum -a 256 "$1"; fi | cut -d ' ' -f 1
}

wait_for_app() {
    tries=0
    until curl -fsS "$base/health" >/dev/null 2>&1; do
        tries=$((tries + 1))
        [ "$tries" -lt 90 ] || fail "the app did not start"
        sleep 2
    done
}

# The antiforgery token of the first form on a page.
token() {
    curl -fsS -b "$jar" -c "$jar" "$base$1" |
        sed -n 's/.*name="__RequestVerificationToken" type="hidden" value="\([^"]*\)".*/\1/p' | head -n 1
}

# Sends a form like a browser and prints where the app redirected to.
post() {
    page=$1
    url=$2
    shift 2
    curl -fsS -b "$jar" -c "$jar" -o "$work/response.html" -w '%{redirect_url}' \
        --data-urlencode "__RequestVerificationToken=$(token "$page")" "$@" "$base$url"
}

log_in() {
    post /Account/Login /Account/Login \
        --data-urlencode "Input.Email=$COMMONAGE_ADMIN_EMAIL" --data-urlencode "Input.Password=$COMMONAGE_ADMIN_PASSWORD"
}

echo "Starting a new archive..."
docker compose up -d --build >/dev/null
wait_for_app

echo "Adding a collection, a published item and a photo..."
case "$(log_in)" in */Admin) ;; *) fail "could not log in" ;; esac
post /Admin/Collections/Edit /Admin/Collections/Edit --data-urlencode "Input.Title=Backup test collection" >/dev/null
collection=$(curl -fsS -b "$jar" "$base/Admin/Items/Edit" | sed -n 's/.*<option value="\([0-9]*\)">Backup test collection<.*/\1/p')
[ -n "$collection" ] || fail "the collection was not created"
item_url=$(post /Admin/Items/Edit /Admin/Items/Edit \
    --data-urlencode "Input.Title=The mill in the flood" --data-urlencode "Input.CollectionId=$collection" \
    --data-urlencode "command=publish")
item=${item_url##*/}
case "$item" in '' | *[!0-9]*) fail "the item was not created ($item_url)" ;; esac
curl -fsS -b "$jar" -c "$jar" -o "$work/response.html" -F "__RequestVerificationToken=$(token "/Admin/Items/Edit/$item")" \
    -F "files=@$photo;type=image/jpeg" "$base/Admin/Items/Edit/$item?handler=Upload"
file=$(curl -fsS -b "$jar" "$base/Admin/Items/Edit/$item" | sed -n 's|.*href="/admin/media/\([0-9]*\)/original".*|\1|p' | head -n 1)
[ -n "$file" ] || fail "the photo was not uploaded"

tries=0
until curl -fsS -o "$work/preview-before.jpg" "$base/media/$file/preview" 2>/dev/null; do
    tries=$((tries + 1))
    [ "$tries" -lt 30 ] || fail "no preview was created"
    sleep 1
done
cp "$jar" "$work/cookies-before.txt"

# Nothing in the database can be used to log in without the key from outside it.
keys=$(docker compose exec -T db psql --username=commonage --dbname=commonage -Atc \
    "select count(*) filter (where \"Xml\" like '%encryptedKey%'), count(*) filter (where \"Xml\" like '%requiresEncryption=\"true\"%') from \"DataProtectionKeys\"" | tr -d '\r')
[ "${keys#*|}" = 0 ] && [ "${keys%|*}" -gt 0 ] || fail "the login keys in the database are not encrypted ($keys: encrypted|readable)"

# Zoom pictures are made again from the previews, so the backup leaves them out. A stand-in file proves it.
docker compose run --rm --no-deps -T --entrypoint sh web -c 'mkdir -p /app/App_Data/media/tiles/0123456789abcdef0123456789abcdef/1 && echo tile > /app/App_Data/media/tiles/0123456789abcdef0123456789abcdef/1/1-0-0.jpg'     || fail "could not place a stand-in zoom picture"

# The staging folder of imports (another archive's export, with personal data) and a half-sent upload stay out of backups.
docker compose run --rm --no-deps -T --entrypoint sh web -c 'mkdir -p /app/App_Data/media/import-staging && echo secret > /app/App_Data/media/import-staging/other-archive.zip && echo half > /app/App_Data/media/originals-test.uploading' \
    || fail "could not place the stand-in import and upload files"

echo "A backup that fails leaves nothing behind..."
# A path in the form of PATH (on Windows, $work is C:/...).
shim=$(mktemp -d)
trap 'rm -rf "$shim"; cleanup' EXIT
real_docker=$(command -v docker)
printf '#!/bin/sh\ncase "$*" in *pg_dump*) echo "simulated pg_dump failure" >&2; exit 1 ;; esac\nexec "%s" "$@"\n' "$real_docker" > "$shim/docker"
chmod +x "$shim/docker"
if PATH="$shim:$PATH" sh scripts/backup.sh "$work/failing" >/dev/null 2>&1; then fail "a backup with a failing pg_dump was reported as made"; fi
[ -z "$(ls -A "$work/failing" 2>/dev/null)" ] || fail "a failed backup left something behind: $(ls -A "$work/failing")"

echo "Backing up, while the running app keeps writing into the media folder..."
docker compose run --rm --no-deps -T --entrypoint sh web -c \
    'i=0; while [ $i -lt 300 ]; do touch /app/App_Data/media/probe-$i; rm -f /app/App_Data/media/probe-$i; i=$((i+1)); sleep 0.05; done' >/dev/null 2>&1 &
writer=$!
COMMONAGE_BACKUP_PATH_FILE="$work/backup-path" sh scripts/backup.sh "$work/backups" || fail "the backup failed while the app was writing"
wait "$writer" || true
backup=$(cat "$work/backup-path")
[ "$backup" = "$(ls -d "$work"/backups/commonage-*)" ] || fail "the backup did not name its own folder ($backup)"
[ -z "$(ls -A "$work/backups" | grep -v '^commonage-')" ] || fail "the backup left a partial folder: $(ls -A "$work/backups")"
tar -tf - < "$backup/media.tar" | grep -q 'media/tiles' && fail "the backup holds zoom pictures"
tar -tf - < "$backup/media.tar" | grep -q 'import-staging' && fail "the backup holds the import staging folder"
tar -tf - < "$backup/media.tar" | grep -q '\.uploading' && fail "the backup holds an upload that was not finished"
tar -tf - < "$backup/media.tar" | grep -q 'media/' || fail "the backup holds no media at all"
MSYS_NO_PATHCONV=1 docker compose run --rm --no-deps -T --entrypoint cat web /app/App_Data/last-backup | grep -Eq '^[0-9]{4}-[0-9]{2}-[0-9]{2}T' \
    || fail "the backup did not record its date for the app"

echo "Restoring a damaged backup leaves the archive as it is..."
damaged="$work/damaged"
mkdir -p "$damaged"
cp "$backup/media.tar" "$damaged/media.tar"
head -c 2000 "$backup/database.dump" > "$damaged/database.dump"
(cd "$damaged" && if command -v sha256sum >/dev/null 2>&1; then sha256sum database.dump media.tar; else shasum -a 256 database.dump media.tar; fi > SHA256SUMS)
if sh scripts/restore.sh --yes "$damaged" >/dev/null 2>&1; then fail "a damaged backup was reported as restored"; fi
wait_for_app
curl -fsS "$base/items/$item" | grep -q "The mill in the flood" || fail "the archive changed although the backup could not be restored"
curl -fsS -o "$work/preview-check.jpg" "$base/media/$file/preview" || fail "the files changed although the backup could not be restored"
docker compose exec -T db psql --username=commonage --dbname=postgres -Atc "select count(*) from pg_database where datname = 'commonage_restore'" | tr -d '\r' | grep -qx 0 \
    || fail "the half-restored database was left behind"

echo "Deleting the archive completely..."
docker compose down --volumes >/dev/null 2>&1
if docker volume ls --format '{{.Name}}' | grep -q "^${COMPOSE_PROJECT_NAME}_"; then
    fail "the volumes were not deleted"
fi

echo "Restoring..."
sh scripts/restore.sh --yes "$backup"
wait_for_app

echo "Checking the restored archive..."
curl -fsS "$base/items/$item" | grep -q "The mill in the flood" || fail "the item page is missing"
curl -fsS -o "$work/preview-after.jpg" "$base/media/$file/preview" || fail "the preview is missing"
[ "$(sha256 "$work/preview-after.jpg")" = "$(sha256 "$work/preview-before.jpg")" ] || fail "the preview changed"
# A login from before the backup still works: the keys that sign login cookies are in the database too.
status=$(curl -sS -b "$work/cookies-before.txt" -o "$work/original.jpg" -w '%{http_code}' "$base/admin/media/$file/original")
[ "$status" = 200 ] || fail "the login from before the backup no longer works ($status)"
[ "$(sha256 "$work/original.jpg")" = "$(sha256 "$photo")" ] || fail "the original file changed"
rm -f "$jar"
case "$(log_in)" in */Admin) ;; *) fail "the admin account was not restored" ;; esac

echo "Restoring the older backup does not bring back an item deleted after it..."
post "/Admin/Items/Edit/$item" "/Admin/Items/Edit/$item?handler=Delete" --data-urlencode "confirmed=true" >/dev/null
post /Admin/Bin "/Admin/Bin?handler=DeleteItem&id=$item" --data-urlencode "confirmed=true" >/dev/null
[ "$(curl -sS -o /dev/null -w '%{http_code}' "$base/items/$item")" = 404 ] || fail "the item was not deleted"
# The volumes stay, as on a server that restores an old backup: the list of removals is still there and the backup's lines are added.
sh scripts/restore.sh --yes "$backup"
wait_for_app
[ "$(curl -sS -o /dev/null -w '%{http_code}' "$base/items/$item")" = 404 ] || fail "an item deleted after the backup was back after restoring it"
docker compose logs web | grep -q "removed again" || fail "the app did not say it removed anything again"

echo "Backup and restore work."
