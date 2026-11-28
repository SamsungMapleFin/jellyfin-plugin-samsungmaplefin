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
  <img src="https://img.shields.io/badge/Jellyfin-12.4%2B-00a4dc" alt="Jellyfin 12.4+">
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

Every release is built once per supported Jellyfin version, from the same source. The plugin repository
lists all builds, each with its own `targetAbi`, and Jellyfin automatically installs the newest build your
server supports. Older builds stay in the repository, so a server that is not updated keeps a working version.

| Jellyfin server | Plugin build | How it is built |
|---|---|---|
| **12.4 and newer stable releases** | `x.y.z.0` (`targetAbi` 12.4.0.0) | against the official `Jellyfin.Controller` / `Jellyfin.Model` NuGet packages, like Jellyfin's own plugins |
| **13.0 unstable (nightly)** | `x.y.z.1` (`targetAbi` 13.0.0.0) | against the assemblies of the pinned `jellyfin/jellyfin` unstable image (not on NuGet) |

The list lives in [`jellyfin-targets.txt`](jellyfin-targets.txt) and is kept current by a daily workflow:
when a new stable Jellyfin is published on NuGet (or a newer unstable version appears), the plugin is
rebuilt, checked and released automatically (see [Continuous integration](#continuous-integration-and-releases)).

| | |
|---|---|
| Clients | [SamsungMapleFin](https://github.com/SamsungMapleFin/samsung-maplefin) on 2010 Samsung C-series TVs; any client may use the endpoints |
| Segments | MPEG-TS (`SegmentContainer=ts`); fMP4 playlists only get the v2 playlist rules |

## Installation

### From the plugin repository (recommended)

1. In Jellyfin open **Dashboard → Plugins → Repositories** (in some versions: *Catalog* → gear icon) and click **+**.
2. Enter the name `SamsungMapleFin` and the repository URL, then save:

   ```
   https://samsungmaplefin.github.io/manifest.json
   ```

3. Open the **Catalog**, find **SamsungMapleFin** (category *General*) and click **Install**.
   Jellyfin picks the build that matches your server version.
4. Restart Jellyfin (Dashboard → **Restart**, or restart the service / container).

Updates appear in the Catalog like for any other plugin. The same manifest is also kept on the `manifest`
branch of this repository
(`https://raw.githubusercontent.com/SamsungMapleFin/jellyfin-plugin-samsungmaplefin/manifest/manifest.json`).

### Manual

1. Download the zip for your server from the [latest release](https://github.com/SamsungMapleFin/jellyfin-plugin-samsungmaplefin/releases/latest)
   (the release notes list which `samsungmaplefin_<version>.zip` belongs to which Jellyfin version), or build it.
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
unzip samsungmaplefin_0.2.2.0.zip -d /path/to/jellyfin/config/plugins/SamsungMapleFin_0.2.2.0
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

Requirements: .NET 10 SDK (or Nix: `build.sh` falls back to `nix shell nixpkgs#dotnet-sdk_10`), Python 3,
and Docker (or Podman with `DOCKER=podman`) for the unstable target only.

```sh
tools/fetch-jellyfin-libs.sh        # only for "docker" targets: Jellyfin DLLs -> lib/<target>/
./build.sh [https://host/path]      # every target: build + self-check + package
TARGETS=stable ./build.sh           # just the stable (NuGet) build, no Docker needed
```

Stable targets reference the `Jellyfin.Controller` and `Jellyfin.Model` NuGet packages (compile time only,
`ExcludeAssets=runtime`). Unstable Jellyfin is not on NuGet, so that target compiles against the
server's own assemblies from the pinned Docker image; they are referenced with `Private=false`, never
shipped and not part of this repository. Each target builds into its own `bin/<target>/` and `obj/<target>/`.

`build.sh` writes to `dist/`:

| Output | |
|---|---|
| `dist/SamsungMapleFin_<ver>/` | drop-in plugin folder per target (`SamsungMapleFin.dll` + `meta.json`) |
| `dist/samsungmaplefin_<ver>.zip` | one zip per target, as used by plugin repositories |
| `dist/manifest.json` | plugin repository manifest with one version per target (`sourceUrl` = `<https://host/path>/samsungmaplefin_<ver>.zip`, `checksum` = MD5 of the zip) |

The plugin version is `<Version from the csproj, 3 parts>.<target revision>`; `VERSION=<a.b.c>` and
`CHANGELOG=<text>` override them. To host your own repository, upload the zips and `manifest.json` to any
static web server (`tools/merge-manifest.py` merges a new build into an existing manifest).

### Self-check

`build.sh` runs it for every target. An offline check of the SPS patcher (many buffer sizes, only bits 0x0C touched) and the playlist rules, run on
synthetic fixtures (`tests/fixtures/make-fixtures.py` regenerates them):

```sh
dotnet run --project tests/SamsungMapleFin.Check -- tests/fixtures/seg.ts tests/fixtures/main.m3u8 tests/fixtures/master.m3u8
```

### Continuous integration and releases

| Workflow | Trigger | What it does |
|---|---|---|
| `ci.yml` | push / pull request | builds and self-checks every target, uploads `dist/` as an artifact |
| `release.yml` | tag `v<major>.<minor>.<patch>` | builds every target with that version, creates a GitHub release (one zip per target + `manifest.json`, changelog from the commits since the previous tag) and adds the new versions to `manifest.json` on the `manifest` branch and on the website (secret `PAGES_DEPLOY_KEY`: the private half of a read-write deploy key of `SamsungMapleFin/samsungmaplefin.github.io`) |
| `jellyfin-update.yml` | **daily** (05:23 UTC), manual | checks NuGet for a new stable Jellyfin and Docker Hub for a newer unstable version. If one appeared, updates `jellyfin-targets.txt` (`targetAbi` = `<major>.<minor>.0.0`), builds and self-checks all targets, bumps the plugin version (minor for a new Jellyfin major/minor, patch otherwise), commits `build: Jellyfin <ver>`, tags and runs the release, so the new build is in the repository the same day. Older versions stay in the manifest. On failure it opens (or comments on) one issue "Build fails against Jellyfin &lt;ver&gt;" instead |

## Limitations

- Only TS segments (`SegmentContainer=ts`) get the full treatment.
- `HEAD` on a segment has no `Content-Length` (avoids running the transcode twice); the TV accepts this.
- The audio codec is the client's choice; the TV's HLS player needs AAC or MP3.

## License

[GPL-2.0-or-later](LICENSE). The plugin links against Jellyfin's assemblies, which are GPL-2.0 licensed.

SamsungMapleFin is an independent project, not affiliated with Samsung or the Jellyfin project.
