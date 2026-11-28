#!/usr/bin/env bash
# Put the SamsungMapleFin TV app (release widget zip of SamsungMapleFin/samsung-maplefin) into
# src/SamsungMapleFin/App/widget.zip, where the build embeds it (served at /SamsungMapleFin/App/*).
#
# Usage: tools/fetch-app.sh [tag | path/to/widget.zip]
#   default: the tag pinned in app-version.txt (updated by .github/workflows/app-update.yml)
#   a local zip (e.g. ../app/release/SamsungMapleFin_<ver>_Europe_<date>.zip) is copied as is
# Skips the download when the pinned version is already there. Needs curl (and nothing else).
set -euo pipefail
cd "$(dirname "$0")/.."
REPO=SamsungMapleFin/samsung-maplefin
DEST=src/SamsungMapleFin/App
ARG=${1:-$(tr -d ' \n' < app-version.txt)}
mkdir -p "$DEST"
if [ -f "$ARG" ]; then
  cp "$ARG" "$DEST/widget.zip"
  echo "local" > "$DEST/.version"
  echo "app: $ARG -> $DEST/widget.zip"
  exit 0
fi
if [ -f "$DEST/widget.zip" ] && [ "$(cat "$DEST/.version" 2>/dev/null)" = "$ARG" ]; then
  echo "app $ARG already in $DEST/widget.zip"
  exit 0
fi
# the release asset name contains the build date: look it up
api=https://api.github.com/repos/$REPO/releases/tags/$ARG
url=$(curl -sSfL ${GITHUB_TOKEN:+-H "Authorization: Bearer $GITHUB_TOKEN"} "$api" |
  python3 -I -c 'import json,sys; print([a["browser_download_url"] for a in json.load(sys.stdin)["assets"] if a["name"].endswith(".zip")][0])')
curl -sSfL -o "$DEST/widget.zip.tmp" "$url"
mv "$DEST/widget.zip.tmp" "$DEST/widget.zip"
echo "$ARG" > "$DEST/.version"
echo "app $ARG: $url -> $DEST/widget.zip"
