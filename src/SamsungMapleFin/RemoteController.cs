using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Mime;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace SamsungMapleFin;

/// <summary>
/// Remote control + state of the TV app (feature 'tv-remote'). The TV syncs (long poll) with
/// POST /SamsungMapleFin/Remote/Sync; administrators (dashboard page "SamsungMapleFin TV remote",
/// curl, agents) use:
/// <code>
///   GET  /SamsungMapleFin/Remote                          TVs with their last state (JSON)
///   GET  /SamsungMapleFin/Remote/{deviceId}               state + recent commands; marks the TV watched (fast sync, DOM snapshots)
///   GET  /SamsungMapleFin/Remote/{deviceId}/Mirror?after= newest DOM snapshot (#app innerHTML) with Seq &gt; after, else 204
///   POST /SamsungMapleFin/Remote/{deviceId}/Commands?wait=10   {"cmd":"key","text":"enter"} -> the command (with result when done in time)
///   GET  /SamsungMapleFin/Remote/{deviceId}/Commands/{id}?wait=10
///   POST /SamsungMapleFin/Remote/App   (body: widget zip)   serve this app build to the TVs instead of the embedded one
///   GET / DELETE /SamsungMapleFin/Remote/App                status / back to the embedded app
///   POST /SamsungMapleFin/Remote/App/Check                  look for a new app release now (AppUpdater)
/// </code>
/// </summary>
[ApiController]
[Route("SamsungMapleFin/Remote")]
[Route("MapleFin/Remote")]
public partial class RemoteController : ControllerBase
{
    private const int MaxBody = 3 * 1024 * 1024;
    private const int MaxZip = 20 * 1024 * 1024;

    private static bool Enabled => Plugin.Instance?.Configuration.EnableRemote ?? false;

    private static bool EvalEnabled => Plugin.Instance?.Configuration.EnableRemoteEval ?? false;

    // ---------------------------------------------------------------- TV side

    /// <summary>
    /// The TV's sync: body {"state":{...}, "results":[{"id":1,"result":"..."}], "mirror":"&lt;html&gt;"} (all optional).
    /// Answers the queued commands at once, else waits for one (1 s while an admin watches, 25 s otherwise).
    /// </summary>
    [HttpPost("Sync")]
    [Authorize]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<IActionResult> Sync([FromQuery] string? deviceId, [FromQuery] string? device, [FromQuery] string? appVersion, CancellationToken ct)
    {
        var store = RemoteStore.Current;
        if (store is null || !Enabled)
        {
            return NotFound();
        }

        string auth = AuthHeader();
        string id = TvLogStore.SafeId(string.IsNullOrEmpty(deviceId) ? TvLogsController.AuthField(auth, "DeviceId") : deviceId);
        if (id.Length == 0)
        {
            return BadRequest("DeviceId missing");
        }

        string? body = await ReadBody(MaxBody).ConfigureAwait(false);
        if (body is null)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        JsonObject? state = null;
        var results = new List<(long, string)>();
        string? mirror = null;
        if (body.Length > 0)
        {
            try
            {
                if (JsonNode.Parse(body) is JsonObject o)
                {
                    state = o["state"] as JsonObject;
                    if (o["results"] is JsonArray arr)
                    {
                        foreach (var r in arr.OfType<JsonObject>())
                        {
                            if (r["id"] is JsonValue v && v.TryGetValue<long>(out long cid))
                            {
                                results.Add((cid, r["result"]?.ToString() ?? string.Empty));
                            }
                        }
                    }

                    mirror = o["mirror"]?.GetValue<string>();
                    state?.Remove("mirror");
                }
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
            {
                return BadRequest("bad JSON: " + e.Message);
            }
        }

        store.Sync(new RemoteDevice
        {
            DeviceId = id,
            DeviceName = device ?? TvLogsController.AuthField(auth, "Device"),
            AppVersion = appVersion ?? TvLogsController.AuthField(auth, "Version"),
            UserName = User.Identity?.Name ?? string.Empty,
            RemoteAddress = HttpContext.Connection.RemoteIpAddress?.ToString() ?? string.Empty,
        }, state, results, mirror);

        var answer = store.Take(id);
        if (answer.Commands.Count == 0)
        {
            await store.WaitForCommand(id, TimeSpan.FromMilliseconds(answer.Mirror ? RemoteStore.WatchedSyncMs : 25000), ct).ConfigureAwait(false);
            answer = store.Take(id);
        }

        return Ok(new
        {
            Commands = answer.Commands.Select(c => new { c.Id, c.Cmd, c.Text, c.Code, c.Url, c.Sec, c.Start }),
            SyncMs = answer.Commands.Count > 0 || answer.Mirror ? 0 : 500,
            answer.Mirror,
            Eval = EvalEnabled,
        });
    }

    // ---------------------------------------------------------------- admin side

    /// <summary>The TVs that synced since the server started, newest first.</summary>
    [HttpGet]
    [Authorize(Policy = "RequiresElevation")]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<object> Devices()
    {
        var store = RemoteStore.Current;
        return new
        {
            Enabled,
            EvalEnabled,
            App = AppStatus(),
            Devices = store is null ? Array.Empty<RemoteDevice>() : store.Devices().ToArray(),
        };
    }

    /// <summary>One TV: its last state and the recent commands. Marks it watched (fast sync + snapshots).</summary>
    [HttpGet("{deviceId}")]
    [Authorize(Policy = "RequiresElevation")]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<object> Device([FromRoute] string deviceId, [FromQuery] bool watch = true)
    {
        var store = RemoteStore.Current;
        var d = store?.Device(deviceId, watch);
        if (store is null || d is null)
        {
            return NotFound();
        }

        return new { Device = d, Commands = store.Recent(deviceId).Reverse().Take(30) };
    }

    /// <summary>The newest DOM snapshot of the TV (#app innerHTML), 204 when none newer than <paramref name="after"/>.</summary>
    [HttpGet("{deviceId}/Mirror")]
    [Authorize(Policy = "RequiresElevation")]
    [Produces(MediaTypeNames.Application.Json)]
    public IActionResult Mirror([FromRoute] string deviceId, [FromQuery] long after = 0)
    {
        var store = RemoteStore.Current;
        if (store?.Device(deviceId, false) is null)
        {
            return NotFound();
        }

        var m = store.Mirror(deviceId, after);
        return m is null ? NoContent() : Ok(new { m.Value.Seq, m.Value.At, m.Value.Html });
    }

    /// <summary>
    /// Queues a command: {"cmd":"key","text":"enter"} (see the plugin README for the list). With wait=N
    /// (seconds, at most 60) the answer comes when the TV reported the result, or after N s.
    /// </summary>
    [HttpPost("{deviceId}/Commands")]
    [Authorize(Policy = "RequiresElevation")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<IActionResult> Command([FromRoute] string deviceId, [FromQuery] double wait = 0, CancellationToken ct = default)
    {
        var store = RemoteStore.Current;
        if (store is null || !Enabled)
        {
            return NotFound();
        }

        string? body = await ReadBody(MaxBody).ConfigureAwait(false);
        RemoteCommand? c;
        try
        {
            c = body is null ? null : JsonSerializer.Deserialize<RemoteCommand>(body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException e)
        {
            return BadRequest("bad JSON: " + e.Message);
        }

        if (c is null || !CmdRegex().IsMatch(c.Cmd ?? string.Empty))
        {
            return BadRequest("cmd missing (letters only)");
        }

        if (c.Cmd == "eval" && !EvalEnabled)
        {
            return StatusCode(StatusCodes.Status403Forbidden, "eval is turned off (plugin setting EnableRemoteEval)");
        }

        var queued = store.Enqueue(deviceId, new RemoteCommand
        {
            Cmd = c.Cmd!,
            Text = c.Text,
            Code = c.Code,
            Url = c.Url,
            Sec = c.Sec,
            Start = c.Start,
            By = User.Identity?.Name,
        });
        if (queued is null)
        {
            return NotFound("unknown TV (it has not synced since the server started) or its queue is full");
        }

        if (wait > 0)
        {
            queued = await store.WaitDone(deviceId, queued.Id, TimeSpan.FromSeconds(Math.Min(wait, 60)), ct).ConfigureAwait(false) ?? queued;
        }

        return Ok(queued);
    }

    /// <summary>One command (with its result once the TV reported it); wait=N waits up to N s for the result.</summary>
    [HttpGet("{deviceId}/Commands/{id:long}")]
    [Authorize(Policy = "RequiresElevation")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<IActionResult> CommandState([FromRoute] string deviceId, [FromRoute] long id, [FromQuery] double wait = 0, CancellationToken ct = default)
    {
        var store = RemoteStore.Current;
        var c = store?.Command(deviceId, id);
        if (store is null || c is null)
        {
            return NotFound();
        }

        if (wait > 0 && c.Done is null)
        {
            c = await store.WaitDone(deviceId, id, TimeSpan.FromSeconds(Math.Min(wait, 60)), ct).ConfigureAwait(false) ?? c;
        }

        return Ok(c);
    }

    // ---------------------------------------------------------------- app build override

    /// <summary>Which app build the TVs get: the plugin's embedded one or an uploaded one.</summary>
    [HttpGet("App")]
    [Authorize(Policy = "RequiresElevation")]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<object> AppGet() => AppStatus();

    /// <summary>
    /// Upload a release widget zip (app/release/*.zip of `npm run package`): the TVs load it at their next
    /// app start (command "restart"). Served as version &lt;zip version&gt;.&lt;upload number&gt;, so every upload is
    /// new to the TV's shell (and its cache). Kept across server restarts until DELETE or until the
    /// plugin's own app is at least as new.
    /// </summary>
    [HttpPost("App")]
    [Authorize(Policy = "RequiresElevation")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<IActionResult> AppPost()
    {
        using var ms = new MemoryStream();
        var buf = new byte[81920];
        int n;
        while ((n = await Request.Body.ReadAsync(buf).ConfigureAwait(false)) > 0)
        {
            ms.Write(buf, 0, n);
            if (ms.Length > MaxZip)
            {
                return StatusCode(StatusCodes.Status413PayloadTooLarge);
            }
        }

        try
        {
            AppBundle.SetOverride(ms.ToArray());
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or IOException)
        {
            return BadRequest("not a usable widget zip: " + e.Message);
        }

        return Ok(AppStatus());
    }

    [HttpDelete("App")]
    [Authorize(Policy = "RequiresElevation")]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<object> AppDelete()
    {
        AppBundle.ClearOverride();
        return AppStatus();
    }

    /// <summary>Look for a new app release now (as the scheduled task does, also when automatic updates are off).</summary>
    [HttpPost("App/Check")]
    [Authorize(Policy = "RequiresElevation")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult<object>> AppCheck([FromServices] IHttpClientFactory httpClientFactory, CancellationToken ct)
    {
        using var http = httpClientFactory.CreateClient();
        http.Timeout = TimeSpan.FromMinutes(2);
        var cfg = Plugin.Instance?.Configuration;
        await AppUpdater.CheckAsync(http, cfg?.AppUpdateUrl, null, ct, requirePq: cfg?.RequirePqSignature ?? false).ConfigureAwait(false);
        return AppStatus();
    }

    private static object AppStatus() => new
    {
        Embedded = AppBundle.Embedded?.Version,
        Override = AppBundle.Override?.Version,
        OverrideSource = AppBundle.Override is null ? null : AppBundle.OverrideSource,
        Served = AppBundle.Current?.ServedVersion,
        UploadedAt = AppBundle.OverrideAt,
        AutoUpdate = Plugin.Instance?.Configuration.AutoUpdateApp ?? false,
        Latest = AppUpdater.Latest,
        LastCheck = AppUpdater.LastCheck,
        LastResult = AppUpdater.LastResult,
        Verified = AppBundle.OverrideSource == "download" ? AppUpdater.LastVerified : null,
        PqSupported = AppUpdater.PqSupported,
        RequirePq = Plugin.Instance?.Configuration.RequirePqSignature ?? false,
    };

    private string AuthHeader()
    {
        string auth = Request.Headers["Authorization"].ToString();
        return auth.Length > 0 ? auth : Request.Headers["X-Emby-Authorization"].ToString();
    }

    /// <summary>The request body as text, null when larger than <paramref name="max"/> chars.</summary>
    private async Task<string?> ReadBody(int max)
    {
        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        var sb = new StringBuilder();
        var buf = new char[16384];
        int n;
        while ((n = await reader.ReadAsync(buf).ConfigureAwait(false)) > 0)
        {
            sb.Append(buf, 0, n);
            if (sb.Length > max)
            {
                return null;
            }
        }

        return sb.ToString();
    }

    [GeneratedRegex("^[a-z]{1,24}$")]
    private static partial Regex CmdRegex();
}
