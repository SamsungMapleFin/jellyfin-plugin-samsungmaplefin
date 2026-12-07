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
///  "size":312345,"sha256":"…","minPlugin":"0.3.0",
///  "signatures":{"ecdsa-p384-sha384":"&lt;base64 DER&gt;","ml-dsa-65":"&lt;base64&gt;"}}</code>
/// Two signatures of the zip on different mathematics (elliptic curves, lattices), so a forger has to break
/// both: ECDSA P-384 is always required; ML-DSA-65 (FIPS 204, post-quantum) is required wherever the
/// server can check it (.NET 10 with OpenSSL 3.5+ / new Windows), and everywhere with
/// <see cref="PluginConfiguration.RequirePqSignature"/>. The private keys live in the app repository's CI.
/// The zip is used only when the signatures verify, its SHA-256 and version match app.json and it is newer
/// than what the TVs get now. It then becomes the served app exactly like an administrator upload.
/// </summary>
public static class AppUpdater
{
    /// <summary>Where the newest release's app.json is (GitHub redirects "latest" to the newest release; no API, no rate limit).</summary>
    public const string DefaultUrl = "https://github.com/SamsungMapleFin/samsung-maplefin/releases/latest/download/app.json";

    /// <summary>ECDSA P-384 public keys (SubjectPublicKeyInfo, base64) whose signatures are accepted. Add the new one before rotating.</summary>
    public static readonly string[] EcdsaKeys =
    {
        "MHYwEAYHKoZIzj0CAQYFK4EEACIDYgAESvbOEoH0pX7D5Wpq863aqkdGTrznyy0714rE+xsAOZu469bho/KRuGs4MMlqvhNrsHZTJDTGHOGT9l/1gSMR2vLmgpAEJqLf6kWFzNGb0Ipi4kLmF8shUJvN8y9TFixe",
    };

    /// <summary>ML-DSA-65 public keys (raw FIPS 204 encoding, 1952 bytes, base64: the SPKI without its 22-byte header).</summary>
    public static readonly string[] MlDsaKeys =
    {
        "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",
    };

    public const string EcdsaAlg = "ecdsa-p384-sha384";
    public const string MlDsaAlg = "ml-dsa-65";

    private const long MaxZip = 16L * 1024 * 1024;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string? _lastVerified;

    /// <summary>Last check (UTC), null = none since the server started.</summary>
    public static DateTime? LastCheck { get; private set; }

    /// <summary>What the last check did, for the dashboard ("up to date 0.5.40", "installed 0.5.41", "error: …").</summary>
    public static string LastResult { get; private set; } = string.Empty;

    /// <summary>The newest released app version seen by the last successful check.</summary>
    public static string? Latest { get; private set; }

    /// <summary>The signatures the served download was verified with ("ECDSA P-384 + ML-DSA-65", ...); kept across restarts.</summary>
    public static string? LastVerified
    {
        get
        {
            if (_lastVerified is null && AppBundle.OverrideDir is not null)
            {
                string f = Path.Combine(AppBundle.OverrideDir, "app-override.verified");
                try
                {
                    _lastVerified = File.Exists(f) ? File.ReadAllText(f).Trim() : null;
                }
                catch (IOException)
                {
                    _lastVerified = null;
                }
            }

            return _lastVerified;
        }

        private set
        {
            _lastVerified = value;
            if (AppBundle.OverrideDir is not null && value is not null)
            {
                File.WriteAllText(Path.Combine(AppBundle.OverrideDir, "app-override.verified"), value);
            }
        }
    }

    /// <summary>This server can check ML-DSA signatures (.NET 10 + OpenSSL 3.5+ or new Windows).</summary>
    public static bool PqSupported
    {
        get
        {
            try
            {
                return MLDsa.IsSupported;
            }
            catch (Exception e) when (e is PlatformNotSupportedException or CryptographicException or DllNotFoundException or TypeLoadException)
            {
                return false;
            }
        }
    }

    /// <summary>Trust anchors for <see cref="CheckAsync"/>; tests pass their own.</summary>
    public sealed record Keys(IReadOnlyList<string> Ecdsa, IReadOnlyList<string> MlDsa);

    public static Keys Trusted => new(EcdsaKeys, MlDsaKeys);

    /// <summary>
    /// Verify the signatures of <paramref name="data"/>. ECDSA P-384 must verify; ML-DSA-65 must verify when
    /// <paramref name="pqAvailable"/>, and without it the result is refused when <paramref name="requirePq"/>.
    /// Returns null when accepted (<paramref name="how"/> = what was checked), else the reason.
    /// </summary>
    public static string? Verify(byte[] data, JsonObject? signatures, Keys keys, bool pqAvailable, bool requirePq, out string how)
    {
        how = string.Empty;
        if (!VerifyEcdsa(data, Sig(signatures, EcdsaAlg), keys.Ecdsa))
        {
            return "the ECDSA P-384 signature is missing or not valid";
        }

        if (!pqAvailable)
        {
            if (requirePq)
            {
                return "a post-quantum (ML-DSA) signature is required, but this server cannot check ML-DSA (needs OpenSSL 3.5+)";
            }

            how = "ECDSA P-384 only (this server cannot check ML-DSA)";
            return null;
        }

        if (!VerifyMlDsa(data, Sig(signatures, MlDsaAlg), keys.MlDsa))
        {
            return "the ML-DSA-65 signature is missing or not valid";
        }

        how = "ECDSA P-384 + ML-DSA-65";
        return null;
    }

    private static byte[]? Sig(JsonObject? sigs, string alg)
    {
        try
        {
            return sigs?[alg] is JsonValue v && v.TryGetValue<string>(out var b64) && b64.Length > 0 ? Convert.FromBase64String(b64) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool VerifyEcdsa(byte[] data, byte[]? sig, IEnumerable<string> keys)
    {
        if (sig is null)
        {
            return false;
        }

        foreach (var k in keys)
        {
            try
            {
                using var ec = ECDsa.Create();
                ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(k), out _);
                if (ec.KeySize == 384 && ec.VerifyData(data, sig, HashAlgorithmName.SHA384, DSASignatureFormat.Rfc3279DerSequence))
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

    private static bool VerifyMlDsa(byte[] data, byte[]? sig, IEnumerable<string> keys)
    {
        if (sig is null)
        {
            return false;
        }

        foreach (var k in keys)
        {
            try
            {
                using var key = MLDsa.ImportMLDsaPublicKey(MLDsaAlgorithm.MLDsa65, Convert.FromBase64String(k));
                if (key.VerifyData(data, sig))
                {
                    return true;
                }
            }
            catch (Exception e) when (e is CryptographicException or PlatformNotSupportedException)
            {
                // a malformed key or signature: try the next key
            }
        }

        return false;
    }

    /// <summary>
    /// Check <paramref name="url"/> and install a newer app. Returns the result line (also in <see cref="LastResult"/>).
    /// <paramref name="keys"/> defaults to <see cref="Trusted"/>; <paramref name="pluginVersion"/> to this assembly's.
    /// </summary>
    public static async Task<string> CheckAsync(HttpClient http, string? url, ILogger? logger, CancellationToken ct, Keys? keys = null, string? pluginVersion = null,
        bool requirePq = false, bool? pqAvailable = null)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string r = await CheckCore(http, string.IsNullOrWhiteSpace(url) ? DefaultUrl : url!.Trim(), ct, keys ?? Trusted,
                pluginVersion ?? typeof(AppUpdater).Assembly.GetName().Version?.ToString() ?? "0", requirePq, pqAvailable ?? PqSupported).ConfigureAwait(false);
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

    private static async Task<string> CheckCore(HttpClient http, string url, CancellationToken ct, Keys keys, string pluginVersion, bool requirePq, bool pqAvailable)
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

        string? bad = Verify(zip, meta["signatures"] as JsonObject, keys, pqAvailable, requirePq, out string how);
        if (bad is not null)
        {
            throw new InvalidDataException(zipName + " not installed: " + bad);
        }

        var b = AppBundle.FromZip(zip);
        if (b.Version != version)
        {
            throw new InvalidDataException("the zip is version " + b.Version + ", app.json says " + version);
        }

        AppBundle.SetOverride(zip, "download");
        LastVerified = how;
        return "installed " + version + " (was " + (have.Length > 0 ? have : "none") + "; signatures: " + how + ")";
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

    public string Description => "Downloads new SamsungMapleFin TV app releases from GitHub (signed with ECDSA P-384 + ML-DSA-65); the TVs load them at their next app start.";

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
        await AppUpdater.CheckAsync(http, cfg?.AppUpdateUrl, _logger, cancellationToken, requirePq: cfg?.RequirePqSignature ?? false).ConfigureAwait(false);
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
