using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SamsungMapleFin;

/// <summary>
/// The SamsungMapleFin TV app (release widget zip) embedded in the plugin at build time, so the TV can
/// update itself from the Jellyfin server. Files are read once from the zip into memory (~300 KB).
/// </summary>
public sealed class AppBundle
{
    /// <summary>Logical name of the embedded resource (see SamsungMapleFin.csproj).</summary>
    public const string ResourceName = "SamsungMapleFin.App.widget.zip";

    private static readonly Lazy<AppBundle?> EmbeddedApp = new(LoadEmbedded);
    private static readonly object OverrideLock = new();
    private static AppBundle? _override;
    private static bool _overrideLoaded;

    private readonly Dictionary<string, AppFile> _files = new(StringComparer.Ordinal);

    private AppBundle(byte[] zip)
    {
        Zip = zip;
        ZipSha1 = Hex(SHA1.HashData(zip));
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.Length == 0 && entry.Name.Length == 0)
            {
                continue;
            }

            using var s = entry.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            var data = ms.ToArray();
            string path = entry.FullName.Replace('\\', '/').TrimStart('/');
            _files[path] = new AppFile(path, data, Hex(SHA1.HashData(data)), ContentType(path));
        }

        Version = ManifestVersion() ?? ReadVersion(_files.TryGetValue("config.xml", out var cfg) ? Encoding.UTF8.GetString(cfg.Data) : string.Empty);
        ServedVersion = Version;
    }

    /// <summary>App version from the widget's config.xml (&lt;ver&gt;), empty if missing.</summary>
    public string Version { get; }

    /// <summary>The release widget zip as published by the app repository.</summary>
    public byte[] Zip { get; }

    public string ZipSha1 { get; }

    public IReadOnlyCollection<AppFile> Files => _files.Values;

    /// <summary>The version announced to the TVs (manifest.json): <see cref="Version"/>, plus ".&lt;upload number&gt;" for an uploaded build.</summary>
    public string ServedVersion { get; private set; } = string.Empty;

    /// <summary>The app embedded in this plugin build, or null when the build has none.</summary>
    public static AppBundle? Embedded => EmbeddedApp.Value;

    /// <summary>Folder for an uploaded app build (set by the plugin; null = no uploads, e.g. in tests).</summary>
    public static string? OverrideDir { get; set; }

    /// <summary>An app build an administrator uploaded (POST /SamsungMapleFin/Remote/App), or null.</summary>
    public static AppBundle? Override
    {
        get
        {
            lock (OverrideLock)
            {
                if (!_overrideLoaded)
                {
                    _overrideLoaded = true;
                    _override = LoadOverride();
                }

                return _override;
            }
        }
    }

    public static DateTime? OverrideAt { get; private set; }

    /// <summary>Where the served override came from: "upload" (an administrator) or "download" (<see cref="AppUpdater"/>).</summary>
    public static string? OverrideSource { get; private set; }

    /// <summary>What the TVs get: the uploaded build, else the embedded one.</summary>
    public static AppBundle? Current => Override ?? Embedded;

    /// <summary>Serve <paramref name="zip"/> (a release widget zip) instead of the embedded app; persisted in <see cref="OverrideDir"/>.</summary>
    public static AppBundle SetOverride(byte[] zip, string source = "upload")
    {
        var b = new AppBundle(zip);
        if (b.Get("app.js") is null || string.IsNullOrEmpty(b.Version))
        {
            throw new InvalidDataException("no app.js or no version (manifest.json / config.xml) in the zip");
        }

        lock (OverrideLock)
        {
            // never a number a TV saw before (it caches app.js?v=<version>): seconds since 2026-01-01, and
            // above the last one in case the clock went back
            long n = (long)(DateTime.UtcNow - new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            if (OverrideDir is not null)
            {
                Directory.CreateDirectory(OverrideDir);
                string counter = Path.Combine(OverrideDir, "app-override.n");
                if (File.Exists(counter) && long.TryParse(File.ReadAllText(counter).Trim(), out long last) && last >= n)
                {
                    n = last + 1;
                }

                File.WriteAllBytes(Path.Combine(OverrideDir, "app-override.zip"), zip);
                File.WriteAllText(counter, n.ToString(System.Globalization.CultureInfo.InvariantCulture));
                File.WriteAllText(Path.Combine(OverrideDir, "app-override.src"), source);
            }

            b.ServedVersion = b.Version + "." + n;
            _override = b;
            _overrideLoaded = true;
            OverrideAt = DateTime.UtcNow;
            OverrideSource = source;
            return b;
        }
    }

    /// <summary>Back to the embedded app.</summary>
    public static void ClearOverride()
    {
        lock (OverrideLock)
        {
            _override = null;
            _overrideLoaded = true;
            OverrideAt = null;
            OverrideSource = null;
            if (OverrideDir is not null)
            {
                try
                {
                    File.Delete(Path.Combine(OverrideDir, "app-override.zip"));
                }
                catch (IOException)
                {
                    // gone already
                }
            }
        }
    }

    /// <summary>"0.5.24" &gt; "0.5.9" (the shell's comparison).</summary>
    public static bool Newer(string a, string b)
    {
        var x = (a ?? string.Empty).Split('.');
        var y = (b ?? string.Empty).Split('.');
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            int p = i < x.Length && int.TryParse(x[i], out var pv) ? pv : 0;
            int q = i < y.Length && int.TryParse(y[i], out var qv) ? qv : 0;
            if (p != q)
            {
                return p > q;
            }
        }

        return false;
    }

    private static AppBundle? LoadOverride()
    {
        if (OverrideDir is null)
        {
            return null;
        }

        string zip = Path.Combine(OverrideDir, "app-override.zip");
        try
        {
            if (!File.Exists(zip))
            {
                return null;
            }

            var b = new AppBundle(File.ReadAllBytes(zip));
            var emb = Embedded;
            if (emb is not null && !Newer(b.Version, emb.Version))
            {
                // the plugin's own app caught up: the upload is obsolete
                File.Delete(zip);
                return null;
            }

            string counter = Path.Combine(OverrideDir, "app-override.n");
            string n = File.Exists(counter) ? File.ReadAllText(counter).Trim() : "1";
            b.ServedVersion = b.Version + "." + n;
            OverrideAt = File.GetLastWriteTimeUtc(zip);
            string src = Path.Combine(OverrideDir, "app-override.src");
            OverrideSource = File.Exists(src) ? File.ReadAllText(src).Trim() : "upload";
            return b;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static AppBundle FromZip(byte[] zip) => new(zip);

    public AppFile? Get(string path)
    {
        path = (path ?? string.Empty).Replace('\\', '/').TrimStart('/');
        if (path.Length == 0)
        {
            path = "index.html";
        }

        return path.Split('/').Any(p => p == "..") ? null : _files.GetValueOrDefault(path);
    }

    /// <summary>
    /// manifest.json for the TV's shell (app docs/self-update.md): the manifest.json of the app build when
    /// the zip has one ({name, version, minShell, files: {path: {size, sha1}}}), otherwise the same format
    /// generated from the zip. Adds "base" (absolute URL of the files) and "zip" (widget.zip size/SHA-1).
    /// </summary>
    public string ManifestJson(string baseUrl)
    {
        JsonObject doc;
        if (_files.TryGetValue("manifest.json", out var m) && JsonNode.Parse(m.Data) is JsonObject parsed)
        {
            doc = parsed;
        }
        else
        {
            var files = new JsonObject();
            foreach (var f in _files.Values.OrderBy(f => f.Path, StringComparer.Ordinal))
            {
                files[f.Path] = new JsonObject { ["size"] = f.Data.Length, ["sha1"] = f.Sha1 };
            }

            doc = new JsonObject { ["name"] = "SamsungMapleFin", ["version"] = Version, ["minShell"] = 1, ["files"] = files };
        }

        doc["version"] = ServedVersion;
        doc["base"] = baseUrl;
        doc["zip"] = new JsonObject { ["path"] = "widget.zip", ["size"] = Zip.Length, ["sha1"] = ZipSha1 };
        return doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>widgetlist.xml for the TV's "User Application Synchronization", pointing at <paramref name="zipUrl"/>.</summary>
    public string WidgetList(string zipUrl)
    {
        return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<rsp stat=\"ok\">\n<list>\n<widget id=\"SamsungMapleFin\">\n"
            + "<title>SamsungMapleFin</title>\n<compression type=\"zip\" size=\"" + Zip.Length + "\"/>\n<description/>\n"
            + "<download>" + System.Security.SecurityElement.Escape(zipUrl) + "</download>\n</widget>\n</list>\n</rsp>\n";
    }

    public static string ContentType(string path)
    {
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".js": return "application/javascript; charset=utf-8";
            case ".css": return "text/css; charset=utf-8";
            case ".html": case ".htm": return "text/html; charset=utf-8";
            case ".json": return "application/json; charset=utf-8";
            case ".xml": return "application/xml; charset=utf-8";
            case ".txt": case "": return "text/plain; charset=utf-8";
            case ".png": return "image/png";
            case ".jpg": case ".jpeg": return "image/jpeg";
            case ".gif": return "image/gif";
            case ".svg": return "image/svg+xml";
            case ".zip": return "application/zip";
            default: return "application/octet-stream";
        }
    }

    private string? ManifestVersion()
    {
        try
        {
            return _files.TryGetValue("manifest.json", out var m) ? JsonNode.Parse(m.Data)?["version"]?.GetValue<string>() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ReadVersion(string configXml)
    {
        var m = Regex.Match(configXml, "<ver[^>]*>([^<]*)</ver>");
        return m.Success ? m.Groups[1].Value.Trim() : string.Empty;
    }

    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    private static AppBundle? LoadEmbedded()
    {
        using var s = typeof(AppBundle).Assembly.GetManifestResourceStream(ResourceName);
        if (s is null)
        {
            return null;
        }

        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return new AppBundle(ms.ToArray());
    }
}

/// <summary>One file of the app.</summary>
public sealed record AppFile(string Path, byte[] Data, string Sha1, string ContentType);
