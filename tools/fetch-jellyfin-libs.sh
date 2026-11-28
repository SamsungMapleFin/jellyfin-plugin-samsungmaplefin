#!/usr/bin/env bash
# Copy the Jellyfin server assemblies for the `docker` targets of jellyfin-targets.txt into
# lib/<target>/ (stable targets use NuGet packages and need nothing here).
#
# Unstable Jellyfin builds (e.g. 13.x nightlies) are not on NuGet, so their DLLs are taken from the
# official jellyfin/jellyfin Docker image. They are referenced with Private=false and never shipped;
# lib/ is git-ignored.
#
# Usage: tools/fetch-jellyfin-libs.sh [target] [image]
#   no arguments: every docker target with its pinned image
#   target [image]: one target, optionally from another image (e.g. to match your server)
set -euo pipefail
cd "$(dirname "$0")/.."
LIBS="MediaBrowser.Common MediaBrowser.Controller MediaBrowser.Model Jellyfin.Data
      Jellyfin.Database.Implementations Jellyfin.Extensions SkiaSharp"
DOCKER=${DOCKER:-docker}

fetch() { # <target> <image>
  command -v "$DOCKER" >/dev/null || { echo "docker (or \$DOCKER, e.g. podman) is required" >&2; exit 1; }
  "$DOCKER" pull -q "$2" >/dev/null
  local cid
  cid=$("$DOCKER" create "$2")
  mkdir -p "lib/$1"
  for n in $LIBS; do "$DOCKER" cp "$cid:/jellyfin/$n.dll" "lib/$1/$n.dll"; done
  "$DOCKER" rm "$cid" >/dev/null
  echo "lib/$1/: Jellyfin assemblies from $2"
}

found=0
while read -r name source jf abi rev image; do
  case "$name" in ''|'#'*) continue ;; esac
  [ "$source" = docker ] || continue
  if [ -n "${1:-}" ] && [ "$1" != "$name" ]; then continue; fi
  fetch "$name" "${2:-$image}"
  found=1
done < jellyfin-targets.txt
[ "$found" = 1 ] || [ -z "${1:-}" ] || { echo "no docker target '$1' in jellyfin-targets.txt" >&2; exit 1; }
