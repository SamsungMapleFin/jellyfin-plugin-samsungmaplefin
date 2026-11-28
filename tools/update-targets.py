#!/usr/bin/env python3
"""Update jellyfin-targets.txt for new Jellyfin releases (used by .github/workflows/jellyfin-update.yml).

usage: update-targets.py [--stable VERSION] [--dev IMAGE VERSION]
  --stable VERSION      latest stable Jellyfin on NuGet (e.g. 12.5.0)
  --dev IMAGE VERSION   latest unstable image and the server version inside it (e.g. 13.1.0)

Rules: a target changes only when its Jellyfin version is newer. targetAbi = <major>.<minor>.0.0.
The dev target is dropped while it is not newer than stable (the stable NuGet build covers it) and
comes back when a newer unstable version appears. Revisions are reassigned in targetAbi order so a
higher ABI always gets a higher plugin version. Prints "bump=minor|patch|" and "summary=..." lines."""
import sys

PATH = "jellyfin-targets.txt"


def vt(v):
    return tuple(int(x) for x in v.split("."))


def abi(v):
    p = v.split(".")
    return "%s.%s.0.0" % (p[0], p[1])


args = sys.argv[1:]
stable = dev = None
while args:
    a = args.pop(0)
    if a == "--stable":
        stable = args.pop(0)
    elif a == "--dev":
        dev = (args.pop(0), args.pop(0))
    else:
        sys.exit(__doc__)

head, targets = [], {}
for line in open(PATH):
    f = line.split()
    if not f or f[0].startswith("#"):
        if not targets:
            head.append(line)
        continue
    targets[f[0]] = {"source": f[1], "jf": f[2], "abi": f[3], "rev": f[4], "image": f[5] if len(f) > 5 else ""}

old = {k: dict(v) for k, v in targets.items()}
changes = []
st = targets.get("stable")
if stable and st and vt(stable) > vt(st["jf"]):
    st.update(jf=stable, abi=abi(stable))
    changes.append("stable %s -> %s" % (old["stable"]["jf"], stable))
if dev:
    image, ver = dev
    cur = targets.get("dev")
    if cur is None or vt(ver) > vt(cur["jf"]):
        if vt(ver) > vt(targets["stable"]["jf"]):
            targets["dev"] = {"source": "docker", "jf": ver, "abi": abi(ver), "rev": "0", "image": image}
            changes.append("dev %s -> %s (%s)" % (cur["jf"] if cur else "none", ver, image))
dv = targets.get("dev")
if dv and vt(dv["jf"]) <= vt(targets["stable"]["jf"]):
    del targets["dev"]
    changes.append("dev dropped (stable %s covers %s)" % (targets["stable"]["jf"], dv["jf"]))

order = sorted(targets, key=lambda k: vt(targets[k]["abi"]))
for i, k in enumerate(order):
    targets[k]["rev"] = str(i)

bump = ""
if changes:
    minor = any(k not in old or abi(targets[k]["jf"]) != old[k]["abi"] for k in targets)
    bump = "minor" if minor else "patch"
    with open(PATH, "w") as fh:
        fh.writelines(head)
        for k in order:
            t = targets[k]
            fh.write("%-9s %-7s %-9s %-10s %-9s %s\n" % (k, t["source"], t["jf"], t["abi"], t["rev"], t["image"]))
            # keep the format readable, no trailing spaces
    lines = open(PATH).read().splitlines()
    open(PATH, "w").write("\n".join(l.rstrip() for l in lines) + "\n")
print("bump=" + bump)
print("summary=" + "; ".join(changes))
