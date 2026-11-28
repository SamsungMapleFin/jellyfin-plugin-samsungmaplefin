#!/usr/bin/env bash
# Copy the Jellyfin server assemblies the plugin compiles against into lib/.
#
# Jellyfin 13.x (targetAbi 13.0.0.0, net10.0) is not published on NuGet yet, so the DLLs are taken
# from the official jellyfin/jellyfin Docker image. They are referenced with Private=false and are
# never shipped with the plugin; lib/ is git-ignored.
#
# Usage: tools/fetch-jellyfin-libs.sh [image]
#   image defaults to $JELLYFIN_IMAGE or the pinned tag below. Use the same Jellyfin build
#   (or at least the same ABI) as the server the plugin will run on.
set -euo pipefail
cd "$(dirname "$0")/.."

# Pinned Jellyfin build (updated by .github/workflows/jellyfin-update.yml): server version + image.
JELLYFIN_VERSION=13.0.0
JELLYFIN_PINNED_IMAGE=jellyfin/jellyfin:2026112315
IMAGE=${1:-${JELLYFIN_IMAGE:-$JELLYFIN_PINNED_IMAGE}}
LIBS="MediaBrowser.Common MediaBrowser.Controller MediaBrowser.Model Jellyfin.Data
      Jellyfin.Database.Implementations Jellyfin.Extensions SkiaSharp"

DOCKER=${DOCKER:-docker}
command -v "$DOCKER" >/dev/null || { echo "docker (or \$DOCKER, e.g. podman) is required" >&2; exit 1; }

"$DOCKER" pull "$IMAGE"
cid=$("$DOCKER" create "$IMAGE")
trap '"$DOCKER" rm "$cid" >/dev/null' EXIT

mkdir -p lib
for n in $LIBS; do
  "$DOCKER" cp "$cid:/jellyfin/$n.dll" "lib/$n.dll"
  echo "lib/$n.dll"
done
echo "done: Jellyfin assemblies from $IMAGE (pinned: Jellyfin $JELLYFIN_VERSION)"
