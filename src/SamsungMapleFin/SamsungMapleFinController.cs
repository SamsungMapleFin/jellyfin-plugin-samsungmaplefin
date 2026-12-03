using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Mime;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace SamsungMapleFin;

/// <summary>
/// HLS facade for 2010 Samsung TVs. Every request is forwarded over loopback to Jellyfin's own
/// /Videos/{id}/... HLS endpoints with the same query (incl. ApiKey) and auth headers; the answer is
/// rewritten for the TV. Nothing outside /SamsungMapleFin/* is affected.
/// </summary>
[ApiController]
[Route("SamsungMapleFin")]
[Route("MapleFin")] // alias
public partial class SamsungMapleFinController : ControllerBase
{
    private const string M3u8Type = "application/vnd.apple.mpegurl";
    private const string TsType = "video/mp2t";
    private static readonly string[] ForwardHeaders =
    {
        "Authorization", "X-Emby-Authorization", "X-Emby-Token", "X-MediaBrowser-Token", "User-Agent"
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IServerApplicationHost _appHost;
    private readonly ILogger<SamsungMapleFinController> _logger;
    private readonly ILibraryManager _library;
    private readonly IMediaEncoder _encoder;

    public SamsungMapleFinController(IHttpClientFactory httpClientFactory, IServerApplicationHost appHost, ILogger<SamsungMapleFinController> logger,
        ILibraryManager library, IMediaEncoder encoder)
    {
        _httpClientFactory = httpClientFactory;
        _appHost = appHost;
        _logger = logger;
        _library = library;
        _encoder = encoder;
    }

    /// <summary>Plugin detection for clients.</summary>
    [HttpGet("Info")]
    [HttpHead("Info")]
    [AllowAnonymous]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<object> Info()
    {
        var app = AppBundle.Current;
        var features = new List<string> { "hls-v2-playlist", "hls-master-v2", "segment-head", "sps-constraint-fix", "start-sec", "trickplay-thumb", "frame-jpg", "slim-api" };
        if (app is not null)
        {
            features.Add("app");
        }

        if (Plugin.Instance?.Configuration.EnableTvLogs ?? false)
        {
            features.Add("tv-logs");
        }

        if (Plugin.Instance?.Configuration.EnableRemote ?? false)
        {
            features.Add("tv-remote");
        }

        return new
        {
            Name = "SamsungMapleFin",
            Version = typeof(Plugin).Assembly.GetName().Version?.ToString(),
            AppVersion = app?.ServedVersion,
            Features = features
        };
    }

    /// <summary>
    /// The TV app shipped with this plugin build (public static files, no user data, so no auth):
    /// App/manifest.json (version + files with size/SHA-1), App/widget.zip, App/widgetlist.xml and every
    /// file of the widget (App/app.js, App/img/..., App/i18n/...). ETag = SHA-1; manifest.json no-cache.
    /// </summary>
    [HttpGet("App/{**path}")]
    [HttpHead("App/{**path}")]
    [AllowAnonymous]
    public IActionResult App([FromRoute] string? path)
    {
        var app = AppBundle.Current;
        if (app is null)
        {
            return NotFound();
        }

        string appBase = PublicBase() + "/SamsungMapleFin/App/";
        byte[] data;
        string type;
        string etag;
        switch (path ?? string.Empty)
        {
            case "manifest.json":
                data = Encoding.UTF8.GetBytes(app.ManifestJson(appBase));
                type = "application/json; charset=utf-8";
                etag = app.ZipSha1 + "-m";
                break;
            case "widget.zip":
                data = app.Zip;
                type = "application/zip";
                etag = app.ZipSha1;
                break;
            case "widgetlist.xml":
                data = Encoding.UTF8.GetBytes(app.WidgetList(appBase + "widget.zip"));
                type = "application/xml; charset=utf-8";
                etag = app.ZipSha1 + "-w";
                break;
            default:
                var f = app.Get(path ?? string.Empty);
                if (f is null)
                {
                    return NotFound();
                }

                data = f.Data;
                type = f.ContentType;
                etag = f.Sha1;
                break;
        }

        string quoted = "\"" + etag + "\"";
        Response.Headers.ETag = quoted;
        // the manifest is revalidated every time (it announces new versions); the shell adds ?v=<version>
        // to the other files, so they may be cached
        Response.Headers.CacheControl = path == "manifest.json" ? "no-cache" : "public, max-age=86400";
        Response.Headers["Access-Control-Allow-Origin"] = "*";
        if (Request.Headers.IfNoneMatch.ToString() == quoted)
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        if (HttpMethods.IsHead(Request.Method))
        {
            Response.ContentType = type;
            Response.ContentLength = data.Length;
            return new EmptyResult();
        }

        return File(data, type);
    }

    /// <summary>
    /// A Jellyfin API GET for the TV app, answered smaller (<see cref="JsonSlimmer"/>): /SamsungMapleFin/Api/Items/{id}?...
    /// = /Items/{id}?... with the caller's own credentials (forwarded), so it can do nothing the caller
    /// could not do directly. Non-JSON answers pass through unchanged.
    /// </summary>
    [HttpGet("Api/{**path}")]
    [Authorize]
    public async Task<IActionResult> Api([FromRoute] string path, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(path) || path.Contains("..", StringComparison.Ordinal) || path.StartsWith("SamsungMapleFin", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("MapleFin", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest();
        }

        using var client = CreateClient();
        using var req = BuildRequest("/" + path);
        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        byte[] body = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        string type = resp.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
        Response.Headers.CacheControl = "no-cache";
        if (resp.IsSuccessStatusCode && type.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            string? slim = JsonSlimmer.Slim(Encoding.UTF8.GetString(body));
            if (slim is not null)
            {
                return Content(slim, "application/json; charset=utf-8");
            }
        }

        return new FileContentResult(body, type) { }.WithStatus((int)resp.StatusCode);
    }

    /// <summary>Jellyfin main.m3u8 rewritten to HLS protocol v2.</summary>
    [HttpGet("Hls/{itemId}/main.m3u8")]
    [HttpHead("Hls/{itemId}/main.m3u8")]
    [Authorize]
    public Task<IActionResult> MainPlaylist([FromRoute] string itemId, CancellationToken ct)
        => Playlist(itemId, "main.m3u8", master: false, ct);

    /// <summary>Jellyfin master.m3u8 reduced to PROGRAM-ID/BANDWIDTH variants pointing at SamsungMapleFin main.m3u8.</summary>
    [HttpGet("Hls/{itemId}/master.m3u8")]
    [HttpHead("Hls/{itemId}/master.m3u8")]
    [Authorize]
    public Task<IActionResult> MasterPlaylist([FromRoute] string itemId, CancellationToken ct)
        => Playlist(itemId, "master.m3u8", master: true, ct);

    /// <summary>Jellyfin hls1 segment, HEAD-capable, SPS constraint flags patched.</summary>
    [HttpGet("Hls/{itemId}/seg/{playlistId}/{segmentId}.ts")]
    [HttpHead("Hls/{itemId}/seg/{playlistId}/{segmentId}.ts")]
    [Authorize]
    public async Task Segment([FromRoute] string itemId, [FromRoute] string playlistId, [FromRoute] string segmentId, CancellationToken ct)
    {
        string? q = Request.Query["q"];
        string? upstreamQuery = string.IsNullOrEmpty(q) ? null : PlaylistRewriter.UpstreamQuery(q, segmentId);
        string tvId = QueryField(upstreamQuery ?? Request.QueryString.Value, "DeviceId");
        if (HttpMethods.IsHead(Request.Method))
        {
            // Answer without asking Jellyfin: a GET always follows, and touching the segment here would
            // make the TV wait for the transcode twice.
            Response.StatusCode = StatusCodes.Status200OK;
            Response.ContentType = TsType;
            ServerLog(tvId, "HEAD seg " + segmentId + SegTime(upstreamQuery));
            return;
        }

        var t0 = System.Diagnostics.Stopwatch.StartNew();
        string path = "/Videos/" + Uri.EscapeDataString(itemId) + "/hls1/" + Uri.EscapeDataString(playlistId)
            + "/" + Uri.EscapeDataString(segmentId) + ".ts";
        if (!string.IsNullOrEmpty(q) && upstreamQuery is null)
        {
            _logger.LogInformation("SamsungMapleFin: unknown segment key {Key} (server restarted?)", q);
            ServerLog(tvId, "GET seg " + segmentId + " -> 410 (unknown key, server restarted?)");
            Response.StatusCode = StatusCodes.Status410Gone;
            return;
        }

        using var client = CreateClient();
        using var req = BuildRequest(path, upstreamQuery);
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        long firstMs = t0.ElapsedMilliseconds;

        Response.StatusCode = (int)resp.StatusCode;
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogInformation("SamsungMapleFin: upstream segment {Item}/{Pl}/{Seg} -> {Status}", itemId, playlistId, segmentId, (int)resp.StatusCode);
            ServerLog(tvId, "GET seg " + segmentId + SegTime(upstreamQuery) + " -> " + (int)resp.StatusCode + " after " + firstMs + " ms");
            return;
        }

        Response.ContentType = TsType;
        if (resp.Content.Headers.ContentLength is long len)
        {
            Response.ContentLength = len;
        }

        var patcher = new SpsPatcher();
        var body = Response.Body;
        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buf = new byte[64 * 1024];
        int n;
        long bytes = 0;
        try
        {
            while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                bytes += n;
                await WritePatched(patcher, buf, n, body, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            ServerLog(tvId, "GET seg " + segmentId + SegTime(upstreamQuery) + " aborted by the TV after " + Kb(bytes) + ", " + t0.ElapsedMilliseconds + " ms");
            throw;
        }

        ServerLog(tvId, "GET seg " + segmentId + SegTime(upstreamQuery) + " 200 " + Kb(bytes) + ", headers " + firstMs + " ms, done " + t0.ElapsedMilliseconds + " ms");

        byte[]? tail = null;
        patcher.Flush((b, o, c) => tail = b.AsSpan(o, c).ToArray());
        if (tail is not null)
        {
            await body.WriteAsync(tail, ct).ConfigureAwait(false);
        }

        if (patcher.Patched > 0)
        {
            _logger.LogDebug("SamsungMapleFin: patched {Count} SPS in {Item}/{Seg}", patcher.Patched, itemId, segmentId);
        }
    }

    private static async Task WritePatched(SpsPatcher patcher, byte[] buf, int n, System.IO.Stream body, CancellationToken ct)
    {
        // Process() emits at most two pieces (completed carry packet + run of whole packets); collect then write.
        byte[]? carry = null;
        int runOff = 0, runLen = 0;
        patcher.Process(buf, n, (b, o, c) =>
        {
            if (!ReferenceEquals(b, buf))
            {
                carry = b.AsSpan(o, c).ToArray();
            }
            else
            {
                runOff = o;
                runLen = c;
            }
        });
        if (carry is not null)
        {
            await body.WriteAsync(carry, ct).ConfigureAwait(false);
        }

        if (runLen > 0)
        {
            await body.WriteAsync(buf.AsMemory(runOff, runLen), ct).ConfigureAwait(false);
        }
    }

    /// <summary>"srv: ..." line in the TV's log (Dashboard -> SamsungMapleFin TV logs), in the TV's local time when known.</summary>
    private static void ServerLog(string? deviceId, string msg)
    {
        var store = TvLogStore.Current;
        if (store is null || string.IsNullOrEmpty(deviceId) || !(Plugin.Instance?.Configuration.EnableTvLogs ?? false))
        {
            return;
        }

        var now = DateTime.Now;
        var tz = RemoteStore.Current?.Device(deviceId, false)?.State?["tz"];
        if (tz is JsonValue v && v.TryGetValue<double>(out double offMin))
        {
            now = DateTime.UtcNow.AddMinutes(-offMin); // JS getTimezoneOffset(): UTC - local in minutes
        }

        store.AddServerLine(deviceId, now.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture) + " srv: " + msg);
    }

    private static string Kb(long bytes) => bytes >= 1024 * 1024 ? (bytes / 1048576.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " MB" : (bytes / 1024) + " KB";

    /// <summary>" @474.0s (6.0 s)" from Jellyfin's runtimeTicks / actualSegmentLengthTicks segment parameters.</summary>
    private static string SegTime(string? query)
    {
        string rt = QueryField(query, "runtimeTicks");
        string len = QueryField(query, "actualSegmentLengthTicks");
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        if (!long.TryParse(rt, System.Globalization.NumberStyles.Integer, ci, out long r))
        {
            return string.Empty;
        }

        return " @" + (r / 1e7).ToString("0.0", ci) + "s" + (long.TryParse(len, System.Globalization.NumberStyles.Integer, ci, out long l) ? " (" + (l / 1e7).ToString("0.0", ci) + " s)" : string.Empty);
    }

    /// <summary>Value of a query parameter (case-insensitive name) in "?a=1&amp;b=2", "" when absent.</summary>
    public static string QueryField(string? query, string name)
    {
        if (string.IsNullOrEmpty(query))
        {
            return string.Empty;
        }

        foreach (var part in query.TrimStart('?').Split('&'))
        {
            int eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0 && string.Equals(part[..eq], name, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(part[(eq + 1)..]);
            }
        }

        return string.Empty;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"#EXT-X-MEDIA-SEQUENCE:(\d+)")]
    private static partial System.Text.RegularExpressions.Regex MediaSeqRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"#EXT-X-SMF-START:([0-9.]+)")]
    private static partial System.Text.RegularExpressions.Regex SmfStartRegex();

    /// <summary>SmfStartSec query (resume point for main.m3u8), 0 when absent.</summary>
    private double StartSec()
    {
        string? v = Request.Query["SmfStartSec"];
        return double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) && d > 0 ? d : 0;
    }

    private async Task<IActionResult> Playlist(string itemId, string name, bool master, CancellationToken ct)
    {
        string path = "/Videos/" + Uri.EscapeDataString(itemId) + "/" + name;
        string tvId = Request.Query["DeviceId"].ToString();
        string what = Request.Method + " " + name + (StartSec() > 0 ? " SmfStartSec=" + Request.Query["SmfStartSec"] : string.Empty)
            + (Request.Query["SmfInfo"].ToString() == "1" ? " SmfInfo" : string.Empty);
        var t0 = System.Diagnostics.Stopwatch.StartNew();
        using var client = CreateClient();
        using var req = BuildRequest(path);
        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogInformation("SamsungMapleFin: upstream {Name} for {Item} -> {Status}", name, itemId, (int)resp.StatusCode);
            ServerLog(tvId, what + " -> " + (int)resp.StatusCode + " after " + t0.ElapsedMilliseconds + " ms");
            return StatusCode((int)resp.StatusCode);
        }

        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        long upstreamMs = t0.ElapsedMilliseconds;
        string publicBase = PublicBase();
        string rewritten = master
            ? PlaylistRewriter.RewriteMaster(text, itemId, publicBase)
            : PlaylistRewriter.RewriteMedia(text, req.RequestUri!, UpstreamBase(), publicBase, StartSec(), Request.Query["SmfInfo"].ToString() == "1");
        byte[] bytes = Encoding.UTF8.GetBytes(rewritten);
        if (!master)
        {
            int segs = 0;
            foreach (var l in rewritten.Split('\n'))
            {
                if (l.Length > 0 && l[0] != '#')
                {
                    segs++;
                }
            }

            var seq = MediaSeqRegex().Match(rewritten);
            var st = SmfStartRegex().Match(rewritten);
            ServerLog(tvId, what + " -> " + segs + " segments" + (seq.Success ? ", first #" + seq.Groups[1].Value : string.Empty)
                + (st.Success ? ", starts at " + st.Groups[1].Value + " s" : string.Empty) + ", upstream " + upstreamMs + " ms");
        }

        Response.Headers.CacheControl = "no-cache";
        if (HttpMethods.IsHead(Request.Method))
        {
            Response.ContentType = M3u8Type;
            Response.ContentLength = bytes.Length;
            return new EmptyResult();
        }

        return File(bytes, M3u8Type);
    }

    /// <summary>
    /// One trickplay thumbnail (index = media time / Interval) cut out of Jellyfin's tile sheet.
    /// Query: MediaSourceId, ApiKey (forwarded), w/h = thumb size, tx/ty = tiles per sheet row/column.
    /// </summary>
    [HttpGet("Trickplay/{itemId}/{width}/{index}.jpg")]
    public async Task<IActionResult> TrickplayThumb([FromRoute] string itemId, [FromRoute] int width, [FromRoute] int index,
        [FromQuery] int w, [FromQuery] int h, [FromQuery] int tx, [FromQuery] int ty, CancellationToken ct)
    {
        if (index < 0 || w <= 0 || h <= 0 || tx <= 0 || ty <= 0 || w > 1000 || h > 1000 || tx > 50 || ty > 50)
        {
            return BadRequest();
        }

        string ms = Request.Query["MediaSourceId"].ToString();
        int per = tx * ty;
        int sheetNo = index / per;
        int inSheet = index % per;
        string sheetKey = itemId + "/" + ms + "/" + width + "/" + sheetNo;
        string thumbKey = sheetKey + "/" + inSheet + "/" + w + "x" + h + "/" + tx + "x" + ty;
        Response.Headers.CacheControl = "public, max-age=86400";
        var cached = TrickplayCropper.CachedThumb(thumbKey);
        if (cached is not null)
        {
            return File(cached, "image/jpeg");
        }

        var sheet = TrickplayCropper.CachedSheet(sheetKey);
        if (sheet is null)
        {
            string path = "/Videos/" + Uri.EscapeDataString(itemId) + "/Trickplay/" + width + "/" + sheetNo + ".jpg";
            using var client = CreateClient();
            using var req = BuildRequest(path);
            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return StatusCode((int)resp.StatusCode);
            }

            byte[] jpeg = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            sheet = TrickplayCropper.AddSheet(sheetKey, jpeg);
            if (sheet is null)
            {
                return StatusCode(StatusCodes.Status502BadGateway);
            }
        }

        var bytes = TrickplayCropper.Crop(sheet, inSheet % tx, inSheet / tx, w, h, thumbKey);
        return bytes is null ? NotFound() : File(bytes, "image/jpeg");
    }

    /// <summary>
    /// The video frame at <paramref name="t"/> seconds as a w x h JPEG (the TV's seek transition: the
    /// target picture at the size it is shown, no scaling on the TV). Access is checked by asking
    /// Jellyfin for the item with the caller's own credentials (ApiKey / headers, forwarded).
    /// Query: t (s), w, h (pixels, max 1280x720), MediaSourceId (optional), ApiKey.
    /// </summary>
    [HttpGet("Frame/{itemId}.jpg")]
    public async Task<IActionResult> Frame([FromRoute] string itemId, [FromQuery] double t, [FromQuery] int w, [FromQuery] int h, CancellationToken ct)
    {
        if (t < 0 || w < 16 || h < 16 || w > 1280 || h > 720 || !Guid.TryParse(itemId, out var id))
        {
            return BadRequest();
        }

        string ms = Request.Query["MediaSourceId"].ToString();
        var sourceId = Guid.TryParse(ms, out var msId) ? msId : id;
        string key = sourceId.ToString("N") + "/" + Math.Round(t, 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + w + "x" + h;
        Response.Headers.CacheControl = "public, max-age=86400";
        var cached = FrameGrabber.Cached(key);
        if (cached is not null && await CanSee(id, ct).ConfigureAwait(false))
        {
            return File(cached, "image/jpeg");
        }

        if (!await CanSee(id, ct).ConfigureAwait(false))
        {
            return Unauthorized();
        }

        var item = _library.GetItemById(sourceId) ?? _library.GetItemById(id);
        string? path = item?.Path;
        string ffmpeg = _encoder.EncoderPath;
        if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path) || string.IsNullOrEmpty(ffmpeg))
        {
            return NotFound();
        }

        var jpeg = await FrameGrabber.Grab(ffmpeg, path, t, w, h, key, ct).ConfigureAwait(false);
        if (jpeg is null)
        {
            _logger.LogInformation("SamsungMapleFin: no frame at {T} s of {Item}", t, itemId);
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        return File(jpeg, "image/jpeg");
    }

    /// <summary>Does the caller (its forwarded credentials) see this item? Jellyfin answers /Items?ids=.</summary>
    private async Task<bool> CanSee(Guid id, CancellationToken ct)
    {
        using var client = CreateClient();
        string q = "?ids=" + id.ToString("N") + "&Limit=1&Fields=Id";
        string apiKey = Request.Query["ApiKey"].ToString();
        if (!string.IsNullOrEmpty(apiKey))
        {
            q += "&ApiKey=" + Uri.EscapeDataString(apiKey);
        }

        using var req = BuildRequest("/Items", q);
        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return false;
        }

        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return body.Contains(id.ToString("N"), StringComparison.OrdinalIgnoreCase) || body.Contains(id.ToString("D"), StringComparison.OrdinalIgnoreCase);
    }

    private HttpClient CreateClient()
    {
        var client = _httpClientFactory.CreateClient("SamsungMapleFin");
        client.Timeout = TimeSpan.FromMinutes(5); // segment generation can take a while
        return client;
    }

    private HttpRequestMessage BuildRequest(string path, string? query = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, UpstreamBase() + path + (query ?? Request.QueryString.Value));
        foreach (var h in ForwardHeaders)
        {
            if (Request.Headers.TryGetValue(h, out var v))
            {
                req.Headers.TryAddWithoutValidation(h, (string?)v);
            }
        }

        return req;
    }

    /// <summary>Loopback URL of this Jellyfin's HTTP listener incl. base path.</summary>
    private string UpstreamBase()
    {
        int port = Request.IsHttps ? _appHost.HttpPort : HttpContext.Connection.LocalPort;
        return "http://127.0.0.1:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture) + Request.PathBase.Value;
    }

    /// <summary>Base URL as the client sees this server (scheme://host[:port]/basepath).</summary>
    private string PublicBase() => Request.Scheme + "://" + Request.Host.Value + Request.PathBase.Value;
}

internal static class ResultExtensions
{
    /// <summary>A file result that keeps the upstream status code.</summary>
    public static IActionResult WithStatus(this FileContentResult r, int status) => status == StatusCodes.Status200OK ? r : new StatusCodeResultWithBody(r, status);

    private sealed class StatusCodeResultWithBody : IActionResult
    {
        private readonly FileContentResult _inner;
        private readonly int _status;

        public StatusCodeResultWithBody(FileContentResult inner, int status)
        {
            _inner = inner;
            _status = status;
        }

        public async Task ExecuteResultAsync(ActionContext context)
        {
            context.HttpContext.Response.StatusCode = _status;
            context.HttpContext.Response.ContentType = _inner.ContentType;
            await context.HttpContext.Response.Body.WriteAsync(_inner.FileContents).ConfigureAwait(false);
        }
    }
}
