using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace SamsungMapleFin;

/// <summary>
/// Downloads new TV app releases, so a new app version needs no new plugin version (and no Jellyfin
/// restart). Each app release carries an <c>app.json</c> asset:
/// <code>{"name":"SamsungMapleFin","version":"0.5.40","zip":"SamsungMapleFin_0.5.40_Europe_20261207.zip",
///  "size":312345,"sha256":"…","sig":"&lt;base64 DER ECDSA P-256 / SHA-256 signature of the zip&gt;","minPlugin":"0.3.0"}</code>
/// The zip is used only when the signature verifies with one of <see cref="TrustedKeys"/> (the private
/// key lives in the app repository's CI), the version inside the zip matches and is newer than what the
/// TVs get now. It then becomes the served app exactly like an administrator upload.
/// </summary>
public static class AppUpdater
{
    /// <summary>Where the newest release's app.json is (GitHub redirects "latest" to the newest release; no API, no rate limit).</summary>
    public const string DefaultUrl = "https://github.com/SamsungMapleFin/samsung-maplefin/releases/latest/download/app.json";

    /// <summary>Public keys (SubjectPublicKeyInfo, base64) whose signatures are accepted. Add the new one before rotating.</summary>
    public static readonly string[] TrustedKeys =
    {
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEPCec1zbt7r4KAHMSuJvNAHIcX/lY67H3iJqafqDV35BvmWKqbYiwHhsRk1sXj6ZNSZnZEnRqD0+u5VHoTh7Dgw==",
    };

    private const long MaxZip = 16L * 1024 * 1024;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>Last check (UTC), null = none since the server started.</summary>
    public static DateTime? LastCheck { get; private set; }

    /// <summary>What the last check did, for the dashboard ("up to date 0.5.40", "installed 0.5.41", "error: …").</summary>
    public static string LastResult { get; private set; } = string.Empty;

    /// <summary>The newest released app version seen by the last successful check.</summary>
    public static string? Latest { get; private set; }

    /// <summary>True when <paramref name="sig"/> (base64 DER) is a valid signature of <paramref name="data"/> by one of <paramref name="keys"/>.</summary>
    public static bool Verify(byte[] data, string? sig, IEnumerable<string> keys)
    {
        if (string.IsNullOrEmpty(sig))
        {
            return false;
        }

        byte[] s;
        try
        {
            s = Convert.FromBase64String(sig);
        }
        catch (FormatException)
        {
            return false;
        }

        foreach (var k in keys)
        {
            try
            {
                using var ec = ECDsa.Create();
                ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(k), out _);
                if (ec.VerifyData(data, s, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                {
                    return true;
                }
            }
            catch (CryptographicException)
            {
                // a malformed key or signature: try the next key
            }
        }

        return false;
    }

    /// <summary>
    /// Check <paramref name="url"/> and install a newer app. Returns the result line (also in <see cref="LastResult"/>).
    /// <paramref name="keys"/> defaults to <see cref="TrustedKeys"/>; <paramref name="pluginVersion"/> to this assembly's.
    /// </summary>
    public static async Task<string> CheckAsync(HttpClient http, string? url, ILogger? logger, CancellationToken ct, IEnumerable<string>? keys = null, string? pluginVersion = null)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string r = await CheckCore(http, string.IsNullOrWhiteSpace(url) ? DefaultUrl : url!.Trim(), ct, keys ?? TrustedKeys,
                pluginVersion ?? typeof(AppUpdater).Assembly.GetName().Version?.ToString() ?? "0").ConfigureAwait(false);
            LastResult = r;
            logger?.LogInformation("SamsungMapleFin app update: {Result}", r);
            return r;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or System.Text.Json.JsonException or TaskCanceledException or FormatException or InvalidOperationException)
        {
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            LastResult = "error: " + e.Message;
            logger?.LogWarning("SamsungMapleFin app update failed: {Error}", e.Message);
            return LastResult;
        }
        finally
        {
            LastCheck = DateTime.UtcNow;
            Gate.Release();
        }
    }

    private static async Task<string> CheckCore(HttpClient http, string url, CancellationToken ct, IEnumerable<string> keys, string pluginVersion)
    {
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("the update URL must be https");
        }

        using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // releases from before app.json existed
            return "no app.json in the latest release";
        }

        resp.EnsureSuccessStatusCode();
        var meta = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonObject
            ?? throw new InvalidDataException("app.json is not an object");
        string version = Str(meta, "version");
        string zipName = Str(meta, "zip");
        if (version.Length == 0 || zipName.Length == 0 || zipName.Contains('/', StringComparison.Ordinal) || zipName.Contains('\\', StringComparison.Ordinal))
        {
            throw new InvalidDataException("app.json without a usable version / zip");
        }

        Latest = version;
        var current = AppBundle.Current;
        string have = current?.Version ?? string.Empty;
        if (!AppBundle.Newer(version, have))
        {
            return "up to date (" + (have.Length > 0 ? have : "none") + ", latest " + version + ")";
        }

        string minPlugin = Str(meta, "minPlugin");
        if (minPlugin.Length > 0 && AppBundle.Newer(minPlugin, pluginVersion))
        {
            return "app " + version + " needs plugin " + minPlugin + " or newer (this is " + pluginVersion + ")";
        }

        // the zip sits next to app.json in the same release
        string zipUrl = url.Substring(0, url.LastIndexOf('/') + 1) + Uri.EscapeDataString(zipName);
        if (resp.RequestMessage?.RequestUri is Uri final && final.AbsolutePath.EndsWith("/app.json", StringComparison.Ordinal))
        {
            // ".../releases/latest/download/app.json" redirected to ".../releases/download/<tag>/app.json":
            // fetch the zip of exactly that release
            zipUrl = new Uri(final, Uri.EscapeDataString(zipName)).ToString();
        }

        using var zresp = await http.GetAsync(zipUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        zresp.EnsureSuccessStatusCode();
        if (zresp.Content.Headers.ContentLength > MaxZip)
        {
            throw new InvalidDataException("zip too large");
        }

        using var ms = new MemoryStream();
        await using (var s = await zresp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        {
            var buf = new byte[81920];
            int n;
            while ((n = await s.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                ms.Write(buf, 0, n);
                if (ms.Length > MaxZip)
                {
                    throw new InvalidDataException("zip too large");
                }
            }
        }

        byte[] zip = ms.ToArray();
        string sha = Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant();
        if (!string.Equals(sha, Str(meta, "sha256"), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("SHA-256 of " + zipName + " does not match app.json");
        }

        if (!Verify(zip, Str(meta, "sig"), keys))
        {
            throw new InvalidDataException("signature of " + zipName + " is not valid: not installed");
        }

        var b = AppBundle.FromZip(zip);
        if (b.Version != version)
        {
            throw new InvalidDataException("the zip is version " + b.Version + ", app.json says " + version);
        }

        AppBundle.SetOverride(zip, "download");
        return "installed " + version + " (was " + (have.Length > 0 ? have : "none") + ")";
    }

    private static string Str(JsonObject o, string key)
    {
        var v = o[key];
        return v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : string.Empty;
    }
}

/// <summary>Dashboard → Scheduled tasks → "SamsungMapleFin: update the TV app" (at startup and every 6 hours).</summary>
public class AppUpdateTask : IScheduledTask
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<AppUpdateTask> _logger;

    public AppUpdateTask(IHttpClientFactory httpClientFactory, ILogger<AppUpdateTask> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public string Name => "Update the SamsungMapleFin TV app";

    public string Key => "SamsungMapleFinAppUpdate";

    public string Description => "Downloads new SamsungMapleFin TV app releases (signed) from GitHub; the TVs load them at their next app start.";

    public string Category => "SamsungMapleFin";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is not null && !cfg.AutoUpdateApp)
        {
            _logger.LogDebug("SamsungMapleFin app update is turned off");
            return;
        }

        using var http = _httpClientFactory.CreateClient();
        http.Timeout = TimeSpan.FromMinutes(2);
        await AppUpdater.CheckAsync(http, cfg?.AppUpdateUrl, _logger, cancellationToken).ConfigureAwait(false);
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return new[]
        {
            new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger },
            new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(6).Ticks },
        };
    }
}
