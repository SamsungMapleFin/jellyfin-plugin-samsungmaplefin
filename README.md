<p align="center">
  <img src="docs/logo.png" alt="SamsungMapleFin" width="128" height="128">
</p>

<h1 align="center">SamsungMapleFin Jellyfin plugin</h1>

<p align="center">
  Server-side helper that makes Jellyfin's HLS streams playable by the native player of 2010 Samsung Smart TVs.<br>
  Companion of the <a href="https://github.com/SamsungMapleFin/samsung-maplefin">SamsungMapleFin TV app</a>.
</p>

<p align="center">
  <a href="https://github.com/SamsungMapleFin/jellyfin-plugin-samsungmaplefin/actions/workflows/ci.yml"><img src="https://github.com/SamsungMapleFin/jellyfin-plugin-samsungmaplefin/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <img src="https://img.shields.io/badge/Jellyfin-13.x%20(targetAbi%2013.0.0.0)-00a4dc" alt="Jellyfin 13.x">
  <img src="https://img.shields.io/badge/license-GPL--2.0--or--later-aa5cc3" alt="GPL-2.0-or-later">
</p>

---

## Why

The 2010 Samsung "Maple" TVs (C-series, e.g. LE37C650) have a hardware HLS player (`<url>|COMPONENT=HLS`)
that plays smoothly and seeks natively, but it was built for the HLS of 2010. Stock Jellyfin's HLS
output trips it up in several ways. Without this plugin the SamsungMapleFin app still works: it falls back to
playing Jellyfin's transcoded segments one by one ("segments" mode), which leaves a short gap between segments.
With the plugin the TV plays one continuous stream.

| TV limitation | Stock Jellyfin | With SamsungMapleFin |
|---|---|---|
| Only understands HLS protocol v1/v2 playlists | `#EXT-X-VERSION:3`, `#EXT-X-PLAYLIST-TYPE`, `#EXTINF:6.000000, nodesc` | those lines dropped, `#EXTINF:<int>,` (cumulative rounding keeps the total duration, each >= 1), `TARGETDURATION` >= every EXTINF |
| Master playlists with modern attributes are rejected | `CODECS`, `RESOLUTION`, `#EXT-X-IMAGE-STREAM-INF`, ... | reduced to `#EXT-X-STREAM-INF:PROGRAM-ID=1,BANDWIDTH=n` variants |
| Sends `HEAD` before every segment `GET` | `HEAD` on segments returns 405 | `HEAD` answered (200, `video/mp2t`) without touching the transcoder |
| Decoder rejects H.264 SPS with `constraint_set4_flag=1` (set by e.g. Jellyfin's VAAPI encoder) | passed through, the TV shows a render error | constraint bits 0x0C cleared in every SPS of the video PES payload (TS-aware, length preserving, start codes split across packets handled) |
| Resuming with `StartTimeTicks` makes the TV wait for (and mis-time) a shifted transcode | — | `JcStartSec=<s>`: the playlist starts at the segment containing the resume point (`MEDIA-SEQUENCE` = dropped segments), so the TV starts there at once |
| Cannot decode Jellyfin's large trickplay tile sheets (e.g. 3200x1460 JPEG) | only whole sheets | single thumbnails cut out of the sheet on the server (small LRU cache) |
| Very long playlist URLs and large playlists are slow to parse in the 2010 JS engine | full query string per segment | short segment URIs (`?q=<key>`, resolved on the server) and `JcInfo=1`, a ~200-byte answer with just the start point and the first segment |

## Safety

The plugin only **adds routes** under `/SamsungMapleFin/*` (plus the aliases below). There is no middleware,
no request filter, no scheduled task and no configuration change, so the web client and every other Jellyfin
client behave exactly as before.

Every request is forwarded over loopback (`http://127.0.0.1:<port><base path>`) to Jellyfin's own
`/Videos/{id}/...` endpoints with the same query string and authentication headers. Jellyfin's normal
permissions, sessions, transcoding settings and hardware acceleration apply unchanged. Uninstalling the
plugin removes everything it does.

## Compatibility

| | |
|---|---|
| Jellyfin server | **13.x** (`targetAbi` 13.0.0.0, .NET 10), as set in `build.sh` |
| Clients | [SamsungMapleFin](https://github.com/SamsungMapleFin/samsung-maplefin) on 2010 Samsung C-series TVs; any client may use the endpoints |
| Segments | MPEG-TS (`SegmentContainer=ts`); fMP4 playlists only get the v2 playlist rules |

When a new Jellyfin release changes the ABI, the plugin has to be rebuilt against the new server
assemblies; the `jellyfin-update.yml` workflow does this automatically (see below). The repository manifest
keeps one entry per plugin version with its `targetAbi`, and Jellyfin installs the newest one compatible
with your server.

## Installation

### From the plugin repository (recommended)

1. Jellyfin Dashboard → **Plugins** → **Repositories** (or *Catalog* → gear icon) → **+**, name it
   `SamsungMapleFin` and enter the repository URL:

   ```
   https://samsungmaplefin.github.io/manifest.json
   ```

2. Open the **Catalog**, find **SamsungMapleFin** (category *General*) and install it.
3. Restart Jellyfin.

The same manifest is also kept on the `manifest` branch of this repository
(`https://raw.githubusercontent.com/SamsungMapleFin/jellyfin-plugin-samsungmaplefin/manifest/manifest.json`).
Both are updated by the release workflow; until the first release is published they list no versions, so
use the manual installation below.

### Manual

1. Download `samsungmaplefin_<version>.zip` from the [releases](https://github.com/SamsungMapleFin/jellyfin-plugin-samsungmaplefin/releases)
   (or build it, see below).
2. Unzip it into a new folder `SamsungMapleFin_<version>` inside Jellyfin's plugin directory:

   | Installation | Plugin directory |
   |---|---|
   | Docker (official `jellyfin/jellyfin` image) | `/config/plugins/` inside the container, i.e. `<your config volume>/plugins/` on the host |
   | Debian / Ubuntu packages | `/var/lib/jellyfin/plugins/` |
   | Generic Linux (`--datadir`) | `<data dir>/plugins/` |
   | Windows | `%ProgramData%\Jellyfin\Server\plugins\` |

   The folder must contain `SamsungMapleFin.dll` and `meta.json`. Give it the same owner as the other plugin
   folders (e.g. `chown -R jellyfin:jellyfin` for the Debian package).
3. Restart Jellyfin and check Dashboard → **Plugins** (or `GET /Plugins`).

Example for Docker:

```sh
unzip samsungmaplefin_0.2.1.0.zip -d /path/to/jellyfin/config/plugins/SamsungMapleFin_0.2.1.0
docker restart jellyfin
curl http://<jellyfin-host>:8096/SamsungMapleFin/Info
```

### Uninstall

Uninstall it in the Dashboard, or delete the `SamsungMapleFin_*` folder, and restart Jellyfin.

## Endpoints

All routes answer `GET` and `HEAD` (Trickplay: `GET`). They are also available under the aliases
**`/MapleFin/*`** and **`/JellyCast/*`** (the latter for app versions up to 0.5.19).

| Route | What it does |
|---|---|
| `/SamsungMapleFin/Info` | Anonymous. `{"Name":"SamsungMapleFin","Version":"…","Features":["hls-v2-playlist","hls-master-v2","segment-head","sps-constraint-fix","start-sec","trickplay-thumb"]}`, used by clients to detect the plugin |
| `/SamsungMapleFin/Hls/{itemId}/main.m3u8?<query>` | `/Videos/{itemId}/main.m3u8?<query>` rewritten to HLS v2; segment URIs point to the plugin's `seg/` route. Extra parameters: `JcStartSec=<seconds>` starts the playlist at the segment that contains this position; `JcInfo=1` returns only `#EXT-X-JELLYCAST-START:<s>` plus the first segment URI (for the client's own warm-up, never for the TV player) |
| `/SamsungMapleFin/Hls/{itemId}/master.m3u8?<query>` | `/Videos/{itemId}/master.m3u8` reduced to `PROGRAM-ID` / `BANDWIDTH` variants that point to the plugin's `main.m3u8`; trickplay / `IMAGE` entries dropped |
| `/SamsungMapleFin/Hls/{itemId}/seg/{playlistId}/{segmentId}.ts?<query>` | `/Videos/{itemId}/hls1/{playlistId}/{segmentId}.ts`, streamed with `Content-Length` and the SPS fix; `HEAD` is answered without starting a transcode |
| `/SamsungMapleFin/Trickplay/{itemId}/{width}/{index}.jpg?MediaSourceId=&w=&h=&tx=&ty=` | One trickplay thumbnail: `index` = media time / interval, `w`×`h` = thumbnail size, `tx`×`ty` = tiles per sheet (from the item's `Trickplay` info) |

Authentication is Jellyfin's own. The TV player cannot send headers, so pass the token as `ApiKey=<token>`
in the query (`api_key` is rejected by Jellyfin's HLS endpoints).

### Client usage

1. `GET /SamsungMapleFin/Info`: 200 means the plugin is installed.
2. Build the query you would send to `/Videos/{id}/main.m3u8` (`MediaSourceId`, `PlaySessionId`, `DeviceId`,
   `SegmentContainer=ts`, `AudioCodec=aac` or `mp3`, `ApiKey`, ...) and play
   `http://<jellyfin-host>:8096/SamsungMapleFin/Hls/{id}/main.m3u8?<query>|COMPONENT=HLS`.
3. Stop the transcode as usual: `DELETE /Videos/ActiveEncodings?DeviceId=…&PlaySessionId=…`.

Segment URIs are built from the request's scheme and `Host`, so the TV must reach the server under the
address it used for the playlist. Plain `http://<jellyfin-host>:8096` on the LAN is what has been tested; the
TV's 2010 TLS stack cannot talk to modern HTTPS servers.

## Building

Requirements: .NET 10 SDK (or Nix: `build.sh` falls back to `nix shell nixpkgs#dotnet-sdk_10`), Docker (or
Podman with `DOCKER=podman`) to fetch Jellyfin's assemblies, Python 3.

Jellyfin 13.x is not published on NuGet, so the project compiles against the server's own assemblies
(`MediaBrowser.*`, `Jellyfin.*`, `SkiaSharp`). They are referenced with `Private=false`, never shipped
with the plugin and not part of this repository. Fetch them once from the official Docker image (the tag is
pinned in the script; pass another tag to match your server):

```sh
tools/fetch-jellyfin-libs.sh                      # -> lib/*.dll
# or: tools/fetch-jellyfin-libs.sh jellyfin/jellyfin:<tag>
./build.sh [https://host/path]
```

`build.sh` writes to `dist/`:

| Output | |
|---|---|
| `dist/SamsungMapleFin_<ver>/` | drop-in plugin folder (`SamsungMapleFin.dll` + `meta.json`) |
| `dist/samsungmaplefin_<ver>.zip` | the same as a zip, as used by plugin repositories |
| `dist/manifest.json` | a one-version plugin repository manifest whose `sourceUrl` is `<https://host/path>/samsungmaplefin_<ver>.zip` and whose `checksum` is the zip's MD5 |

To host your own repository, upload the zip and `manifest.json` to any static web server and add the
manifest URL in Jellyfin (`tools/merge-manifest.py` merges a new build into an existing manifest).
`VERSION=<a.b.c.d>` and `CHANGELOG=<text>` override the version and changelog.

### Self-check

An offline check of the SPS patcher (many buffer sizes, only bits 0x0C touched) and the playlist rules, run on
synthetic fixtures (`tests/fixtures/make-fixtures.py` regenerates them):

```sh
dotnet run --project tests/SamsungMapleFin.Check -- tests/fixtures/seg.ts tests/fixtures/main.m3u8 tests/fixtures/master.m3u8
```

### Continuous integration and releases

| Workflow | Trigger | What it does |
|---|---|---|
| `ci.yml` | push / pull request | fetches the Jellyfin assemblies (pinned image), builds, runs the self-check, uploads `dist/` as an artifact |
| `release.yml` | tag `v<major>.<minor>.<patch>` | builds with the tag's version, creates a GitHub release (zip + `manifest.json`, changelog from the commits since the previous tag) and adds the version to `manifest.json` on the `manifest` branch and on the website (secret `PAGES_DEPLOY_KEY`: a fine-grained token with *Contents: read and write* on `SamsungMapleFin/samsungmaplefin.github.io`) |
| `jellyfin-update.yml` | weekly, manual | compares the latest stable Jellyfin release with the pinned one (`JELLYFIN_VERSION` in `tools/fetch-jellyfin-libs.sh`). If Jellyfin is newer, builds and self-checks against its assemblies; on success pins the new image, sets `targetAbi` to `<major>.<minor>.0.0`, bumps the plugin version (minor for a new Jellyfin major/minor, patch otherwise), commits `build: Jellyfin <ver>`, tags and runs the release. Older versions stay in the manifest, so servers on older Jellyfin keep getting a compatible build. On failure it opens (or comments on) one issue "Build fails against Jellyfin &lt;ver&gt;" instead |

## Limitations

- Only TS segments (`SegmentContainer=ts`) get the full treatment.
- `HEAD` on a segment has no `Content-Length` (avoids running the transcode twice); the TV accepts this.
- The audio codec is the client's choice; the TV's HLS player needs AAC or MP3.

## License

[GPL-2.0-or-later](LICENSE). The plugin links against Jellyfin's assemblies, which are GPL-2.0 licensed.

SamsungMapleFin is an independent project, not affiliated with Samsung or the Jellyfin project.
