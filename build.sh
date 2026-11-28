#!/usr/bin/env bash
# Build SamsungMapleFin.dll and package dist/: plugin folder, repository zip and manifest.json.
# Usage: ./build.sh [repo-base-url]   (repo-base-url = where samsungmaplefin_<ver>.zip will be hosted)
# Environment: VERSION=<a.b.c.d> overrides the version, CHANGELOG=<text> the changelog entry.
# Needs Jellyfin's assemblies in lib/: run tools/fetch-jellyfin-libs.sh once.
set -euo pipefail
cd "$(dirname "$0")"
VER=${VERSION:-0.2.1.0}
ABI=13.0.0.0
GUID=df779506-c262-464e-a239-e9a2d4624227
BASE_URL=${1:-https://REPLACE-WITH-HOST/jellyfin-plugins}
DESC="Legacy Samsung TV (2010) HLS compatibility for the SamsungMapleFin client"
CHANGELOG=${CHANGELOG:-"0.2.1: renamed to SamsungMapleFin (/SamsungMapleFin/*; /MapleFin/* and /JellyCast/* kept as aliases)."}

if ! command -v dotnet >/dev/null; then
  exec nix --extra-experimental-features 'nix-command flakes' shell nixpkgs#dotnet-sdk_10 -c "$0" "$@"
fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
[ -f lib/MediaBrowser.Controller.dll ] || { echo "lib/ is empty: run tools/fetch-jellyfin-libs.sh first" >&2; exit 1; }
dotnet build -c Release -p:Version="$VER" -p:AssemblyVersion="$VER" -p:FileVersion="$VER" src/SamsungMapleFin/SamsungMapleFin.csproj

TS=$(date -u +%Y-%m-%dT%H:%M:%S.0000000Z)
OUT=dist/SamsungMapleFin_$VER
rm -rf dist && mkdir -p "$OUT"
cp src/SamsungMapleFin/bin/Release/net10.0/SamsungMapleFin.dll "$OUT/"
python3 -I - "$OUT" "$VER" "$ABI" "$GUID" "$DESC" "$CHANGELOG" "$TS" "$BASE_URL" <<'EOF'
import hashlib, json, sys, zipfile, os
out, ver, abi, guid, desc, changelog, ts, base = sys.argv[1:]
meta = {"category": "General", "changelog": changelog, "description": desc, "guid": guid,
        "name": "SamsungMapleFin", "overview": "Legacy Samsung TV (2010) HLS compatibility", "owner": "SamsungMapleFin",
        "targetAbi": abi, "timestamp": ts, "version": ver, "status": "Active", "autoUpdate": False,
        "imagePath": "", "assemblies": ["SamsungMapleFin.dll"]}
json.dump(meta, open(os.path.join(out, "meta.json"), "w"), indent=2)
zpath = "dist/samsungmaplefin_%s.zip" % ver
with zipfile.ZipFile(zpath, "w", zipfile.ZIP_DEFLATED) as z:
    for f in ("SamsungMapleFin.dll", "meta.json"):
        z.write(os.path.join(out, f), f)
md5 = hashlib.md5(open(zpath, "rb").read()).hexdigest()
manifest = [{"guid": guid, "name": "SamsungMapleFin", "description": desc, "overview": meta["overview"],
             "owner": "SamsungMapleFin", "category": "General", "imageUrl": "",
             "versions": [{"version": ver, "changelog": changelog, "targetAbi": abi,
                           "sourceUrl": "%s/samsungmaplefin_%s.zip" % (base.rstrip("/"), ver),
                           "checksum": md5, "timestamp": ts}]}]
json.dump(manifest, open("dist/manifest.json", "w"), indent=2)
print("packaged", zpath, md5)
EOF
