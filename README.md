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
| Resuming with `StartTimeTicks` makes the TV wait for (and mis-time) a shifted transcode | — | `SmfStartSec=<s>`: the playlist starts at the segment containing the resume point (`MEDIA-SEQUENCE` = dropped segments), so the TV starts there at once |
| Cannot decode Jellyfin's large trickplay tile sheets (e.g. 3200x1460 JPEG) | only whole sheets | single thumbnails cut out of the sheet on the server (small LRU cache) |
| Very long playlist URLs and large playlists are slow to parse in the 2010 JS engine | full query string per segment | short segment URIs (`?q=<key>`, resolved on the server) and `SmfInfo=1`, a ~200-byte answer with just the start point and the first segment |

## How updates work

```
 GitHub releases ──► plugin repository ──────► Jellyfin server ──────────► TV
 (plugin)            samsungmaplefin.github.io  Dashboard → Plugins        SamsungMapleFin app
                     /manifest.json             (update / auto-update)     loads the newest app
                                                                           from the plugin on start
 GitHub releases ──────────────────────────────► plugin downloads it  ───► (bundled copy = fallback)
 (TV app, signed app.json)                      (start + every 6 h)
```

- **TV app on the server (plugin 0.3.0+).** A new app version needs **no new plugin version and no Jellyfin
  restart**: the scheduled task *Update the SamsungMapleFin TV app* (Dashboard → Scheduled Tasks, category
  SamsungMapleFin; at server start and every 6 hours) reads `app.json` of the newest
  [app release](https://github.com/SamsungMapleFin/samsung-maplefin/releases/latest) and downloads its widget zip.
  The zip carries **two signatures on different mathematics**, so a forger has to break both: **ECDSA P-384**
  (always required) and the post-quantum **ML-DSA-65** (FIPS 204; required wherever the server can check it:
  .NET 10 with OpenSSL 3.5+, e.g. the official Docker image on Debian 13; servers with older OpenSSL rely
  on ECDSA P-384, or get no automatic updates with *Require the post-quantum signature*). The public keys
  are built into the plugin (`AppUpdater.EcdsaKeys` / `MlDsaKeys`; the private keys are secrets of the app
  repository's CI). The zip is used only when the signatures verify, its SHA-256 and version
  match `app.json` and it is newer than what the TVs get now (never a downgrade; an app may require a minimum
  plugin version with `minPlugin`). It is then served exactly like an administrator upload, until a newer
  one arrives. On the plugin page: *Download new TV app versions automatically* (on by default), *Require the
  post-quantum signature* (off), *Check now*, *Use the plugin's own app*; the status shows which signatures
  were checked. Without internet access the server keeps serving the app built into the plugin.
  The translations (weekly sync from jellyfin-web in the app repository) arrive the same way, as app releases.
- **Server plugin.** Install it once from the repository URL. New versions appear in Jellyfin under
  Dashboard → Plugins (installed automatically if *auto-update* is enabled for the plugin). New plugin
  versions are released when the plugin itself changes, and automatically when a new **stable Jellyfin** is
  published (daily check, `jellyfin-update.yml`): a build with the new `targetAbi` is added; Jellyfin picks
  the build that matches the server, older builds stay available. Every plugin build embeds the newest app
  release of its build day as the fallback copy.
- **TV app.** Installed once on the TV with the developer sync. From then on the TV app checks
  `/SamsungMapleFin/App/manifest.json` on start and loads the newer app from the plugin, falling back to the
  copy built into the widget if that fails (since app 0.5.25 / plugin 0.2.4; details in the app's
  [`docs/self-update.md`](https://github.com/SamsungMapleFin/samsung-maplefin/blob/main/docs/self-update.md)). Without the plugin, updating
  the TV app means syncing the widget again.
- **Versions.** The plugin version is shown in Dashboard → Plugins; the TV app version under Settings on
  the TV; `GET /SamsungMapleFin/Info` returns both (`Version`, `AppVersion`).

## Safety

The plugin only **adds routes** under `/SamsungMapleFin/*` (plus the aliases below) and one scheduled task
(the TV app download above). There is no middleware, no request filter and no change to Jellyfin's
configuration, so the web client and every other Jellyfin client behave exactly as before. Its settings (on
the plugin's dashboard page) only concern its own routes and the TV app it serves.

The only outgoing connections are the app download: HTTPS to `github.com` (and GitHub's download host),
only for `app.json` and the zip of the newest app release, and only zips with valid signatures are used. Turn off
*Download new TV app versions automatically* to stop them.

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

All routes answer `GET` and `HEAD` (Trickplay: `GET`). The `App/*` routes are public static files of
the TV app (no user data), so they need no authentication. They are also available under the alias
**`/MapleFin/*`**.

| Route | What it does |
|---|---|
| `/SamsungMapleFin/Info` | Anonymous. `{"Name":"SamsungMapleFin","Version":"…","Features":["hls-v2-playlist","hls-master-v2","segment-head","sps-constraint-fix","start-sec","trickplay-thumb","frame-jpg","app","tv-logs","tv-remote"]}`, used by clients to detect the plugin |
| `/SamsungMapleFin/Hls/{itemId}/main.m3u8?<query>` | `/Videos/{itemId}/main.m3u8?<query>` rewritten to HLS v2; segment URIs point to the plugin's `seg/` route. Extra parameters: `SmfStartSec=<seconds>` starts the playlist at the segment that contains this position; `SmfInfo=1` returns only `#EXT-X-SMF-START:<s>` plus the first segment URI (for the client's own warm-up, never for the TV player) |
| `/SamsungMapleFin/Hls/{itemId}/master.m3u8?<query>` | `/Videos/{itemId}/master.m3u8` reduced to `PROGRAM-ID` / `BANDWIDTH` variants that point to the plugin's `main.m3u8`; trickplay / `IMAGE` entries dropped |
| `/SamsungMapleFin/Hls/{itemId}/seg/{playlistId}/{segmentId}.ts?<query>` | `/Videos/{itemId}/hls1/{playlistId}/{segmentId}.ts`, streamed with `Content-Length` and the SPS fix; `HEAD` is answered without starting a transcode |
| `/SamsungMapleFin/Trickplay/{itemId}/{width}/{index}.jpg?MediaSourceId=&w=&h=&tx=&ty=` | One trickplay thumbnail: `index` = media time / interval, `w`×`h` = thumbnail size, `tx`×`ty` = tiles per sheet (from the item's `Trickplay` info) |
| `/SamsungMapleFin/Frame/{itemId}.jpg?t=&w=&h=&MediaSourceId=` | One video frame at `t` seconds as a `w`×`h` JPEG (max 1280×720), cut with Jellyfin's ffmpeg (at most 2 at a time, the last 40 kept in memory). Access: the caller's own credentials must see the item. The TV shows it full size while a seek loads |
| `/SamsungMapleFin/App/manifest.json` | Anonymous. The TV app shipped with this plugin build: `{"name","version","minShell","files":{path:{size,sha1}},"base","zip"}` (format: the app's [`docs/self-update.md`](https://github.com/SamsungMapleFin/samsung-maplefin/blob/main/docs/self-update.md)); `Cache-Control: no-cache` |
| `/SamsungMapleFin/App/{path}` | Anonymous. Every file of the app (`app.js`, `app.css`, `img/…`, `i18n/…`) with its content type, `ETag` (SHA-1, `If-None-Match` → 304) and `Cache-Control: public, max-age=86400`; query strings are ignored |
| `/SamsungMapleFin/App/widget.zip`, `/SamsungMapleFin/App/widgetlist.xml` | Anonymous. The release widget zip and a `widgetlist.xml` pointing at it on this server (the TV's developer sync itself needs port 80, see the app's `tools/serve-widget.py --from-jellyfin`) |

Authentication is Jellyfin's own. The TV player cannot send headers, so pass the token as `ApiKey=<token>`
in the query (`api_key` is rejected by Jellyfin's HLS endpoints).

### TV logs (`tv-logs`)

The SamsungMapleFin app sends its log lines to the server (app 0.5.37+), so a problem on the TV can be
followed without any developer setup. Administrators open **Dashboard → Plugins → SamsungMapleFin** (the plugin settings; no main-menu entry since 0.3.0)
(also under the plugin's settings): pick the TV, watch the lines live, filter (text or `/regex/`), limit
to the last app start, download or clear. The newest 5000 lines per TV are kept in memory; all lines are
appended to `tvlogs/<deviceId>.log` in the plugin's data folder (rotated at 4 MB), so they survive a
restart. Turning off "Accept logs from TVs" removes `tv-logs` from `Info` and the app stops sending.

| Route | What it does |
|---|---|
| `POST /SamsungMapleFin/Logs?deviceId=&device=&appVersion=&boot=` | Any signed-in user (the TV). Body `text/plain`, one log line per line (max 256 KB / 2000 lines). Device fields default to the `Authorization` header's |
| `GET /SamsungMapleFin/Logs` | Admin. `{"Enabled":true,"Devices":[{"DeviceId","DeviceName","AppVersion","UserName","RemoteAddress","LastSeen","Boot","LastSeq","Lines"}]}` |
| `GET /SamsungMapleFin/Logs/{deviceId}?after=<seq>&limit=` | Admin. `{"Device":{…},"Entries":[{"Seq","Received","Boot","Line"}]}`, lines with `Seq > after` (follow a TV by polling with the last `Seq`) |
| `GET /SamsungMapleFin/Logs/{deviceId}/text?after=&limit=&boot=` | Admin. The same as plain text, one `<received> #<seq> [<boot>] <line>` per line; `boot=last` = only the newest app start |
| `DELETE /SamsungMapleFin/Logs/{deviceId}` | Admin. Forget the TV's logs (memory and files) |

```sh
KEY=<admin API key>   # Dashboard -> API Keys
curl -s "http://<jellyfin>:8096/SamsungMapleFin/Logs?ApiKey=$KEY"                          # which TVs
curl -s "http://<jellyfin>:8096/SamsungMapleFin/Logs/<deviceId>/text?boot=last&ApiKey=$KEY"  # last app start
```

### TV view and remote control (`tv-remote`)

Administrators open **Dashboard → Plugins → SamsungMapleFin → TV view and remote control**: the app as the TV shows it right now (its own
page rebuilt from the TV's DOM with the app's `app.css` and pictures; the video plane is a server frame at
the playback position), keyboard and on-screen remote keys, the seek-method switch, the TV + server log,
commands (also JavaScript), the TV's state as JSON, and uploading an app build. The app (0.5.38+) keeps one
long-poll sync open (`POST /SamsungMapleFin/Remote/Sync`, ~1 request per 25 s idle, ~1 per s while an
admin watches); commands arrive at once. A command the TV does not fetch within 15 s expires.

| Route | What it does |
|---|---|
| `POST /SamsungMapleFin/Remote/Sync?deviceId=&device=&appVersion=` | The TV: `{"state":{…},"results":[{"id","result"}],"mirror":"<html>"}`; answers `{"Commands":[…],"SyncMs","Mirror","Eval"}` |
| `GET /SamsungMapleFin/Remote` | Admin. TVs with their last state, the settings and the app build served |
| `GET /SamsungMapleFin/Remote/{deviceId}` | Admin. State + recent commands; marks the TV watched for 60 s (fast sync + page snapshots) |
| `GET /SamsungMapleFin/Remote/{deviceId}/Mirror?after=<seq>` | Admin. The newest page snapshot (`#app` HTML) newer than `seq`, else 204 |
| `POST /SamsungMapleFin/Remote/{deviceId}/Commands?wait=<s>` | Admin. `{"cmd":"key","text":"enter"}`; with `wait` the answer carries the TV's result |
| `GET /SamsungMapleFin/Remote/{deviceId}/Commands/{id}?wait=<s>` | Admin. One command and its result |
| `POST` / `GET` / `DELETE /SamsungMapleFin/Remote/App` | Admin. Serve an uploaded release widget zip instead of the embedded app (as `<version>.<n>`, a new number per upload), status, back to the embedded one |

Commands: `key` (`up down left right enter back play pause stop ff rw info tools red green yellow blue 0-9`),
`navigate` (`home`, `details:<itemId>`, `library:<viewId>`, `search`, `back`), `playitem` (`text`=item id,
`start`=s), `seek` (`sec`), `pause` `resume` `stop`, `flags` (`seekMode=jump|trim|resume`, other app
flags; persisted), `state`, `osd` (toast), `eval` (`code`, JavaScript in the app; setting "Allow running
JavaScript on the TVs"), `restart` (reload the app: the TV loads the newest build offered).
Server lines `srv: …` (every playlist and segment the TV fetches, with timings) go into the TV's log.

```sh
curl -s -X POST -H 'Content-Type: application/json' -d '{"cmd":"seek","sec":600}' \
  "http://<jellyfin>:8096/SamsungMapleFin/Remote/<deviceId>/Commands?wait=10&ApiKey=$KEY"
curl -s -X POST --data-binary @SamsungMapleFin_0.5.38_Europe.zip "http://<jellyfin>:8096/SamsungMapleFin/Remote/App?ApiKey=$KEY"
```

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

`build.sh` also embeds the TV app: `tools/fetch-app.sh` downloads the release pinned in
[`app-version.txt`](app-version.txt) (or takes a local zip: `APP=path/to/widget.zip ./build.sh`; `APP=none` builds without it).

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
| `ci.yml` | push / pull request | builds and self-checks every target, uploads `dist/` as an artifact. On a push to `main` with a bumped `<Version>` in the csproj (no tag `v<major>.<minor>.<patch>` yet) it tags that version and runs the release: releasing by hand = bump the version + push |
| `release.yml` | tag `v<major>.<minor>.<patch>` | builds every target with that version, creates a GitHub release (one zip per target + `manifest.json`, changelog from the commits since the previous tag) and adds the new versions to `manifest.json` on the `manifest` branch and on the website (secret `PAGES_DEPLOY_KEY`: the private half of a read-write deploy key of `SamsungMapleFin/samsungmaplefin.github.io`) |
| `app-update.yml` | manual only (since 0.3.0 servers download new app releases themselves) | releases a plugin that embeds the newest TV app release: pins it in `app-version.txt`, bumps the plugin patch version, builds and checks all targets, commits `app: SamsungMapleFin <ver>`, tags and runs the release. Only needed for servers without internet access. On failure one issue "Plugin build fails with app &lt;ver&gt;" |
| `jellyfin-update.yml` | **daily** (05:23 UTC), manual | checks NuGet for a new stable Jellyfin and Docker Hub for a newer unstable version. If one appeared, updates `jellyfin-targets.txt` (`targetAbi` = `<major>.<minor>.0.0`), builds and self-checks all targets, bumps the plugin version (minor for a new Jellyfin major/minor, patch otherwise), commits `build: Jellyfin <ver>`, tags and runs the release, so the new build is in the repository the same day. Older versions stay in the manifest. On failure it opens (or comments on) one issue "Build fails against Jellyfin &lt;ver&gt;" instead |

## Limitations

- Only TS segments (`SegmentContainer=ts`) get the full treatment.
- `HEAD` on a segment has no `Content-Length` (avoids running the transcode twice); the TV accepts this.
- The audio codec is the client's choice; the TV's HLS player needs AAC or MP3.

## License

[GPL-2.0-or-later](LICENSE). The plugin links against Jellyfin's assemblies, which are GPL-2.0 licensed.

SamsungMapleFin is an independent project, not affiliated with Samsung or the Jellyfin project.
