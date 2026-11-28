using System;
using System.Net;
using System.Net.Http;
using System.Net.Mime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller;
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
[Route("JellyCast")] // alias for clients <= 0.5.19
public class SamsungMapleFinController : ControllerBase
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

    public SamsungMapleFinController(IHttpClientFactory httpClientFactory, IServerApplicationHost appHost, ILogger<SamsungMapleFinController> logger)
    {
        _httpClientFactory = httpClientFactory;
        _appHost = appHost;
        _logger = logger;
    }

    /// <summary>Plugin detection for clients.</summary>
    [HttpGet("Info")]
    [HttpHead("Info")]
    [AllowAnonymous]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<object> Info()
    {
        return new
        {
            Name = "SamsungMapleFin",
            Version = typeof(Plugin).Assembly.GetName().Version?.ToString(),
            Features = new[] { "hls-v2-playlist", "hls-master-v2", "segment-head", "sps-constraint-fix", "start-sec", "trickplay-thumb" }
        };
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
        if (HttpMethods.IsHead(Request.Method))
        {
            // Answer without asking Jellyfin: a GET always follows, and touching the segment here would
            // make the TV wait for the transcode twice.
            Response.StatusCode = StatusCodes.Status200OK;
            Response.ContentType = TsType;
            return;
        }

        string path = "/Videos/" + Uri.EscapeDataString(itemId) + "/hls1/" + Uri.EscapeDataString(playlistId)
            + "/" + Uri.EscapeDataString(segmentId) + ".ts";
        string? q = Request.Query["q"];
        string? upstreamQuery = string.IsNullOrEmpty(q) ? null : PlaylistRewriter.UpstreamQuery(q, segmentId);
        if (!string.IsNullOrEmpty(q) && upstreamQuery is null)
        {
            _logger.LogInformation("SamsungMapleFin: unknown segment key {Key} (server restarted?)", q);
            Response.StatusCode = StatusCodes.Status410Gone;
            return;
        }

        using var client = CreateClient();
        using var req = BuildRequest(path, upstreamQuery);
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        Response.StatusCode = (int)resp.StatusCode;
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogInformation("SamsungMapleFin: upstream segment {Item}/{Pl}/{Seg} -> {Status}", itemId, playlistId, segmentId, (int)resp.StatusCode);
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
        while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            await WritePatched(patcher, buf, n, body, ct).ConfigureAwait(false);
        }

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

    /// <summary>JcStartSec query (resume point for main.m3u8), 0 when absent.</summary>
    private double StartSec()
    {
        string? v = Request.Query["JcStartSec"];
        return double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) && d > 0 ? d : 0;
    }

    private async Task<IActionResult> Playlist(string itemId, string name, bool master, CancellationToken ct)
    {
        string path = "/Videos/" + Uri.EscapeDataString(itemId) + "/" + name;
        using var client = CreateClient();
        using var req = BuildRequest(path);
        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogInformation("SamsungMapleFin: upstream {Name} for {Item} -> {Status}", name, itemId, (int)resp.StatusCode);
            return StatusCode((int)resp.StatusCode);
        }

        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        string publicBase = PublicBase();
        string rewritten = master
            ? PlaylistRewriter.RewriteMaster(text, itemId, publicBase)
            : PlaylistRewriter.RewriteMedia(text, req.RequestUri!, UpstreamBase(), publicBase, StartSec(), Request.Query["JcInfo"].ToString() == "1");
        byte[] bytes = Encoding.UTF8.GetBytes(rewritten);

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
