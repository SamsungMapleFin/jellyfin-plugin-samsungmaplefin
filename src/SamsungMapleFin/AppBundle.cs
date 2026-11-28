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

    private static readonly Lazy<AppBundle?> Embedded = new(LoadEmbedded);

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
    }

    /// <summary>App version from the widget's config.xml (&lt;ver&gt;), empty if missing.</summary>
    public string Version { get; }

    /// <summary>The release widget zip as published by the app repository.</summary>
    public byte[] Zip { get; }

    public string ZipSha1 { get; }

    public IReadOnlyCollection<AppFile> Files => _files.Values;

    /// <summary>The app embedded in this plugin build, or null when the build has none.</summary>
    public static AppBundle? Current => Embedded.Value;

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
