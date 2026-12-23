#!/bin/sh
# Fails when the places that name a Commonage version disagree with <Version> in Directory.Build.props, or when the
# upgrade tests in .github/workflows/ci.yml miss an earlier minor. CI runs it on every pull request; run it yourself
# after changing the version.
#
#   scripts/check-versions.sh
set -eu
cd "$(dirname "$0")/.."

version=$(sed -n 's|.*<Version>\([0-9]*\.[0-9]*\)\.[0-9]*</Version>.*|\1|p' Directory.Build.props | head -n 1)
[ -n "$version" ] || { echo "No <Version> in Directory.Build.props." >&2; exit 1; }
minor=${version#*.}
failed=0

problem() {
    echo "$1" >&2
    failed=1
}

# Every mention of a version in a place that tells people which one to use has to be the current minor.
check_all() {
    file=$1 pattern=$2 label=$3
    found=$(grep -oE "$pattern" "$file" || true)
    [ -n "$found" ] || { problem "$file: nothing found for $label (the check needs updating)."; return; }
    echo "$found" | while IFS= read -r line; do
        [ "$(echo "$line" | sed -E 's/.*[^0-9.]([0-9]+\.[0-9]+)$/\1/')" = "$version" ] ||
            { echo "$file: \"$line\" is not $version ($label)." >&2; exit 1; }
    done || failed=1
}

check_all docs/deployment.md 'git checkout v[0-9]+\.[0-9]+' "the version to check out"
check_all docs/deployment.md 'COMMONAGE_VERSION=[0-9]+\.[0-9]+' "COMMONAGE_VERSION"
check_all docs/deployment.md 'update\.sh [0-9]+\.[0-9]+' "the update examples"
check_all compose.production.yaml 'COMMONAGE_VERSION:-[0-9]+\.[0-9]+' "the default image"
check_all SUPPORT.md 'today [0-9]+\.[0-9]+' "the supported minor"

# Each earlier 0.x minor has a line in the upgrade matrix of ci.yml (0.1 .. the one before this).
matrix=$(grep -E '^[[:space:]]*minor: \[' .github/workflows/ci.yml || true)
i=1
while [ "$i" -lt "$minor" ]; do
    case "$matrix" in
        *"\"0.$i\""*) ;;
        *) problem ".github/workflows/ci.yml: the upgrade matrix has no \"0.$i\"." ;;
    esac
    i=$((i + 1))
done

[ "$failed" = 0 ] || exit 1
echo "Versions agree on $version."
