using System;
using System.IO;
using System.Linq;
using System.Net.Mime;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace SamsungMapleFin;

/// <summary>
/// TV logs: the SamsungMapleFin app POSTs its log lines here (any signed-in user, feature 'tv-logs');
/// administrators read them (dashboard page "SamsungMapleFin TV logs", or curl / agents):
/// <code>
///   GET    /SamsungMapleFin/Logs                         devices (JSON)
///   GET    /SamsungMapleFin/Logs/{deviceId}?after=&amp;limit=  lines with Seq &gt; after (JSON; poll with the last Seq)
///   GET    /SamsungMapleFin/Logs/{deviceId}/text?after=&amp;limit=&amp;boot=  the same as plain text
///   DELETE /SamsungMapleFin/Logs/{deviceId}               forget a device's logs
/// </code>
/// </summary>
[ApiController]
[Route("SamsungMapleFin/Logs")]
[Route("MapleFin/Logs")]
public partial class TvLogsController : ControllerBase
{
    private const int MaxBody = 256 * 1024;
    private const int MaxBatchLines = 2000;

    /// <summary>A batch of log lines from the TV (text/plain, one line per line).</summary>
    [HttpPost]
    [Authorize]
    public async Task<IActionResult> Post([FromQuery] string? deviceId, [FromQuery] string? device, [FromQuery] string? appVersion, [FromQuery] string? boot)
    {
        var store = TvLogStore.Current;
        if (store is null || !(Plugin.Instance?.Configuration.EnableTvLogs ?? false))
        {
            return NotFound();
        }

        string auth = Request.Headers["Authorization"].ToString();
        if (auth.Length == 0)
        {
            auth = Request.Headers["X-Emby-Authorization"].ToString();
        }

        string id = deviceId ?? AuthField(auth, "DeviceId");
        if (TvLogStore.SafeId(id).Length == 0)
        {
            return BadRequest("DeviceId missing");
        }

        string text;
        using (var reader = new StreamReader(Request.Body, Encoding.UTF8))
        {
            var buf = new char[MaxBody + 1];
            int total = 0;
            int n;
            while (total <= MaxBody && (n = await reader.ReadAsync(buf.AsMemory(total, buf.Length - total)).ConfigureAwait(false)) > 0)
            {
                total += n;
            }

            if (total > MaxBody)
            {
                return StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            text = new string(buf, 0, total);
        }

        var info = new TvLogDevice
        {
            DeviceId = id,
            DeviceName = device ?? AuthField(auth, "Device"),
            AppVersion = appVersion ?? AuthField(auth, "Version"),
            UserName = User.Identity?.Name ?? string.Empty,
            RemoteAddress = HttpContext.Connection.RemoteIpAddress?.ToString() ?? string.Empty,
        };
        var lines = text.Split('\n').Take(MaxBatchLines);
        int kept = store.Add(info, boot ?? string.Empty, lines);
        return Ok(new { Stored = kept });
    }

    /// <summary>The TVs that sent logs, newest first.</summary>
    [HttpGet]
    [Authorize(Policy = "RequiresElevation")]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<object> Devices()
    {
        var store = TvLogStore.Current;
        return new
        {
            Enabled = Plugin.Instance?.Configuration.EnableTvLogs ?? false,
            Devices = store is null ? Array.Empty<TvLogDevice>() : store.Devices().ToArray(),
        };
    }

    /// <summary>Lines of one TV after a sequence number (JSON).</summary>
    [HttpGet("{deviceId}")]
    [Authorize(Policy = "RequiresElevation")]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<object> Lines([FromRoute] string deviceId, [FromQuery] long after = 0, [FromQuery] int limit = 1000)
    {
        var store = TvLogStore.Current;
        var d = store?.Device(deviceId);
        if (store is null || d is null)
        {
            return NotFound();
        }

        var entries = store.Read(deviceId, after, Math.Clamp(limit, 1, TvLogStore.MaxLines));
        return new { Device = d, Entries = entries };
    }

    /// <summary>Lines of one TV as plain text (download, agents). boot = only that app start ("last" = the newest).</summary>
    [HttpGet("{deviceId}/text")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult Text([FromRoute] string deviceId, [FromQuery] long after = 0, [FromQuery] int limit = TvLogStore.MaxLines, [FromQuery] string? boot = null)
    {
        var store = TvLogStore.Current;
        var d = store?.Device(deviceId);
        if (store is null || d is null)
        {
            return NotFound();
        }

        var entries = store.Read(deviceId, after, Math.Clamp(limit, 1, TvLogStore.MaxLines)).AsEnumerable();
        if (!string.IsNullOrEmpty(boot))
        {
            string b = boot == "last" ? d.Boot : boot;
            entries = entries.Where(e => e.Boot == b);
        }

        var sb = new StringBuilder();
        foreach (var e in entries)
        {
            sb.Append(TvLogStore.Format(e)).Append('\n');
        }

        return Content(sb.ToString(), "text/plain; charset=utf-8");
    }

    /// <summary>Forget one TV's logs.</summary>
    [HttpDelete("{deviceId}")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult Clear([FromRoute] string deviceId)
    {
        var store = TvLogStore.Current;
        return store is not null && store.Clear(deviceId) ? NoContent() : NotFound();
    }

    /// <summary>Field of a 'MediaBrowser Client="..", DeviceId=".."' authorization header ("" when absent).</summary>
    public static string AuthField(string header, string name)
    {
        foreach (Match m in AuthFieldRegex().Matches(header ?? string.Empty))
        {
            if (string.Equals(m.Groups[1].Value, name, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(m.Groups[2].Value);
            }
        }

        return string.Empty;
    }

    [GeneratedRegex("([A-Za-z]+)=\"([^\"]*)\"")]
    private static partial Regex AuthFieldRegex();
}
