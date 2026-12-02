#!/usr/bin/env bash
# Build SamsungMapleFin for every Jellyfin target in jellyfin-targets.txt and package dist/:
#   dist/SamsungMapleFin_<ver>/          drop-in plugin folder per target (DLL + meta.json)
#   dist/samsungmaplefin_<ver>.zip       one zip per target
#   dist/manifest.json                   plugin repository manifest with one version per target
#
# Usage: ./build.sh [repo-base-url]     (where the zips will be hosted; manifest sourceUrl = <url>/<zip>)
# Environment:
#   VERSION=<a.b.c>       plugin version (default: <Version> in the csproj); the 4th part is the
#                         target's revision from jellyfin-targets.txt
#   TARGETS="stable dev"  build only these targets (default: all)
#   CHANGELOG=<text>      changelog entry in the manifest
#   SKIP_CHECK=1          skip the self-check (tests/SamsungMapleFin.Check on tests/fixtures)
#   APP=<tag|zip>         TV app to embed (default: app-version.txt; APP=none builds without it)
# Docker targets need tools/fetch-jellyfin-libs.sh first; NuGet targets need nothing.
set -euo pipefail
cd "$(dirname "$0")"
GUID=df779506-c262-464e-a239-e9a2d4624227
BASE_URL=${1:-https://REPLACE-WITH-HOST/jellyfin-plugins}
DESC="Legacy Samsung TV (2010) HLS compatibility for the SamsungMapleFin client"
CSPROJ=src/SamsungMapleFin/SamsungMapleFin.csproj
BASE=${VERSION:-$(sed -n 's/.*<Version>\([0-9.]*\)<\/Version>.*/\1/p' "$CSPROJ")}
BASE=$(echo "$BASE" | cut -d. -f1-3)
CHANGELOG=${CHANGELOG:-"$BASE: see https://github.com/SamsungMapleFin/jellyfin-plugin-samsungmaplefin/releases"}

if ! command -v dotnet >/dev/null; then
  exec nix --extra-experimental-features 'nix-command flakes' shell nixpkgs#dotnet-sdk_10 -c "$0" "$@"
fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

if [ "${APP:-}" = none ]; then
  rm -f src/SamsungMapleFin/App/widget.zip
else
  tools/fetch-app.sh ${APP:-}
fi

TS=$(date -u +%Y-%m-%dT%H:%M:%S.0000000Z)
rm -rf dist && mkdir -p dist/parts
built=0
while read -r name source jf abi rev image; do
  case "$name" in ''|'#'*) continue ;; esac
  if [ -n "${TARGETS:-}" ] && ! printf ' %s ' $TARGETS | grep -q " $name "; then continue; fi
  VER=$BASE.$rev
  echo "== target $name: Jellyfin $jf ($source), targetAbi $abi, plugin $VER"
  if [ "$source" = docker ] && [ ! -f "lib/$name/MediaBrowser.Controller.dll" ]; then
    echo "lib/$name/ is empty: run tools/fetch-jellyfin-libs.sh $name" >&2; exit 1
  fi
  # the same properties for build and self-check (dotnet run rebuilds the plugin project)
  props=(-p:JellyfinTarget="$name" -p:JellyfinSource="$source" -p:JellyfinVersion="$jf"
         -p:Version="$VER" -p:AssemblyVersion="$VER" -p:FileVersion="$VER")
  dotnet build -c Release -v quiet -nologo "${props[@]}" "$CSPROJ"
  if [ -z "${SKIP_CHECK:-}" ]; then
    fx=$(mktemp -d)
    cp tests/fixtures/seg.ts tests/fixtures/main.m3u8 tests/fixtures/master.m3u8 "$fx/"
    dotnet run -c Release -v quiet "${props[@]}" --project tests/SamsungMapleFin.Check -- \
      "$fx/seg.ts" "$fx/main.m3u8" "$fx/master.m3u8" > "$fx/check.log" ||
      { cat "$fx/check.log"; echo "self-check FAILED for $name" >&2; exit 1; }
    echo "self-check ok ($(grep -c '^ok' "$fx/check.log") checks)"
    rm -rf "$fx"
  fi
  OUT=dist/SamsungMapleFin_$VER
  mkdir -p "$OUT"
  cp "src/SamsungMapleFin/bin/$name/Release/net10.0/SamsungMapleFin.dll" "$OUT/"
  cp images/thumb.png "$OUT/"   # the plugin's picture in Jellyfin (meta.json imagePath)
  python3 -I - "$OUT" "$VER" "$abi" "$GUID" "$DESC" "$CHANGELOG" "$TS" "$BASE_URL" "$jf" <<'PY'
import hashlib, json, sys, zipfile, os
out, ver, abi, guid, desc, changelog, ts, base, jf = sys.argv[1:]
meta = {"category": "General", "changelog": changelog, "description": desc, "guid": guid,
        "name": "SamsungMapleFin", "overview": "Legacy Samsung TV (2010) HLS compatibility", "owner": "SamsungMapleFin",
        "targetAbi": abi, "timestamp": ts, "version": ver, "status": "Active", "autoUpdate": False,
        "imagePath": "thumb.png", "assemblies": ["SamsungMapleFin.dll"]}
json.dump(meta, open(os.path.join(out, "meta.json"), "w"), indent=2)
zpath = "dist/samsungmaplefin_%s.zip" % ver
with zipfile.ZipFile(zpath, "w", zipfile.ZIP_DEFLATED) as z:
    for f in ("SamsungMapleFin.dll", "meta.json", "thumb.png"):
        z.write(os.path.join(out, f), f)
md5 = hashlib.md5(open(zpath, "rb").read()).hexdigest()
manifest = [{"guid": guid, "name": "SamsungMapleFin", "description": desc, "overview": meta["overview"],
             "owner": "SamsungMapleFin", "category": "General",
             "imageUrl": "https://raw.githubusercontent.com/SamsungMapleFin/jellyfin-plugin-samsungmaplefin/main/images/thumb.png",
             "versions": [{"version": ver, "changelog": changelog + " (Jellyfin %s)" % jf, "targetAbi": abi,
                           "sourceUrl": "%s/samsungmaplefin_%s.zip" % (base.rstrip("/"), ver),
                           "checksum": md5, "timestamp": ts}]}]
json.dump(manifest, open("dist/parts/%s.json" % ver, "w"), indent=2)
print("packaged", zpath, "targetAbi", abi, "md5", md5)
PY
  built=$((built + 1))
done < jellyfin-targets.txt
[ "$built" -gt 0 ] || { echo "no target built" >&2; exit 1; }

# all targets in one manifest (newest version first)
m=dist/none.json
for p in dist/parts/*.json; do
  python3 -I tools/merge-manifest.py "$p" "$m" > dist/manifest.tmp && mv dist/manifest.tmp dist/manifest.json
  m=dist/manifest.json
done
rm -rf dist/parts
echo "dist/manifest.json: $built version(s)"
