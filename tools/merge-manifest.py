#!/usr/bin/env python3
"""Merge the manifest.json written by build.sh into an existing plugin repository manifest.

usage: merge-manifest.py NEW_MANIFEST [EXISTING_MANIFEST] > merged.json

Keeps every older version of the plugin (Jellyfin offers the newest one compatible with the
server's targetAbi), newest first; a re-released version replaces its old entry."""
import json
import os
import sys

new = json.load(open(sys.argv[1]))
old = json.load(open(sys.argv[2])) if len(sys.argv) > 2 and os.path.exists(sys.argv[2]) else []


def vkey(v):
    return tuple(int(x) for x in v["version"].split("."))


by_guid = {p["guid"]: p for p in old}
for p in new:
    if p["guid"] in by_guid:
        merged = dict(p)
        versions = {v["version"]: v for v in by_guid[p["guid"]]["versions"]}
        for v in p["versions"]:
            versions[v["version"]] = v
        merged["versions"] = sorted(versions.values(), key=vkey, reverse=True)
        by_guid[p["guid"]] = merged
    else:
        by_guid[p["guid"]] = p
json.dump(list(by_guid.values()), sys.stdout, indent=2)
sys.stdout.write("\n")
