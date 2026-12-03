using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace SamsungMapleFin;

/// <summary>One stored log line of a TV.</summary>
public sealed record TvLogEntry(long Seq, DateTime Received, string Boot, string Line);

/// <summary>A TV that sent logs.</summary>
public sealed class TvLogDevice
{
    public string DeviceId { get; init; } = string.Empty;

    public string DeviceName { get; set; } = string.Empty;

    public string AppVersion { get; set; } = string.Empty;

    public string UserName { get; set; } = string.Empty;

    public string RemoteAddress { get; set; } = string.Empty;

    public DateTime LastSeen { get; set; }

    /// <summary>The app start (random id per start) of the newest batch.</summary>
    public string Boot { get; set; } = string.Empty;

    /// <summary>Sequence number of the newest line (0 = none).</summary>
    public long LastSeq { get; set; }

    public int Lines { get; set; }
}

/// <summary>
/// Log lines sent by the TV app (POST /SamsungMapleFin/Logs), per device: the newest
/// <see cref="MaxLines"/> lines in memory, all of them appended to
/// &lt;plugin data&gt;/tvlogs/&lt;device&gt;.log (rotated to .log.1 at <see cref="MaxFileBytes"/>), so they
/// survive a server restart. Thread-safe (one lock; batches are small).
/// </summary>
public sealed partial class TvLogStore
{
    public const int MaxLines = 5000;
    public const long MaxFileBytes = 4 * 1024 * 1024;
    public const int MaxLineLength = 2000;

    private static readonly UTF8Encoding NoBom = new(false);

    private readonly object _lock = new();
    private readonly string _dir;
    private readonly Dictionary<string, Ring> _rings = new(StringComparer.Ordinal);
    private bool _loaded;

    public TvLogStore(string dir)
    {
        _dir = dir;
    }

    /// <summary>Set by the plugin at startup (null in tests).</summary>
    public static TvLogStore? Current { get; set; }

    /// <summary>File-safe form of a device id ([A-Za-z0-9_-], at most 64 chars; empty when nothing is left).</summary>
    public static string SafeId(string? id)
    {
        var s = SafeIdRegex().Replace(id ?? string.Empty, "_");
        return s.Length > 64 ? s[..64] : s;
    }

    /// <summary>Stores a batch; returns the number of lines kept.</summary>
    public int Add(TvLogDevice info, string boot, IEnumerable<string> lines)
    {
        string id = SafeId(info.DeviceId);
        if (id.Length == 0)
        {
            return 0;
        }

        lock (_lock)
        {
            EnsureLoaded();
            if (!_rings.TryGetValue(id, out var ring))
            {
                ring = new Ring(new TvLogDevice { DeviceId = id });
                _rings[id] = ring;
            }

            var d = ring.Device;
            d.DeviceName = Clip(info.DeviceName, 100);
            d.AppVersion = Clip(info.AppVersion, 40);
            d.UserName = Clip(info.UserName, 100);
            d.RemoteAddress = Clip(info.RemoteAddress, 64);
            d.LastSeen = DateTime.UtcNow;
            d.Boot = Clip(boot, 40);

            var sb = new StringBuilder();
            int n = 0;
            foreach (var raw in lines)
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0)
                {
                    continue;
                }

                if (line.Length > MaxLineLength)
                {
                    line = line[..MaxLineLength] + "…";
                }

                var e = new TvLogEntry(++d.LastSeq, d.LastSeen, d.Boot, line);
                ring.Push(e);
                sb.Append(Format(e)).Append('\n');
                n++;
            }

            d.Lines = ring.Count;
            if (n > 0)
            {
                Append(id, sb.ToString(), d);
            }

            return n;
        }
    }

    /// <summary>
    /// A line written by the server about a TV (e.g. "srv: GET seg 79 ..."), added to that TV's log under
    /// its current app start. Only for TVs that already sent logs; returns false otherwise.
    /// </summary>
    public bool AddServerLine(string deviceId, string line)
    {
        string id = SafeId(deviceId);
        lock (_lock)
        {
            EnsureLoaded();
            if (id.Length == 0 || !_rings.TryGetValue(id, out var ring))
            {
                return false;
            }

            var d = ring.Device;
            if (line.Length > MaxLineLength)
            {
                line = line[..MaxLineLength] + "…";
            }

            var e = new TvLogEntry(++d.LastSeq, DateTime.UtcNow, d.Boot, line);
            ring.Push(e);
            d.Lines = ring.Count;
            Append(id, Format(e) + "\n", d);
            return true;
        }
    }

    public IReadOnlyList<TvLogDevice> Devices()
    {
        lock (_lock)
        {
            EnsureLoaded();
            return _rings.Values.Select(r => Copy(r.Device)).OrderByDescending(d => d.LastSeen).ToList();
        }
    }

    public TvLogDevice? Device(string deviceId)
    {
        lock (_lock)
        {
            EnsureLoaded();
            return _rings.TryGetValue(SafeId(deviceId), out var r) ? Copy(r.Device) : null;
        }
    }

    /// <summary>Lines with Seq &gt; after, oldest first; at most limit (the newest ones when more).</summary>
    public IReadOnlyList<TvLogEntry> Read(string deviceId, long after, int limit)
    {
        lock (_lock)
        {
            EnsureLoaded();
            if (!_rings.TryGetValue(SafeId(deviceId), out var r))
            {
                return Array.Empty<TvLogEntry>();
            }

            var all = r.Entries.Where(e => e.Seq > after).ToList();
            return limit > 0 && all.Count > limit ? all.GetRange(all.Count - limit, limit) : all;
        }
    }

    /// <summary>Forgets a device (memory and files). Returns false when unknown.</summary>
    public bool Clear(string deviceId)
    {
        string id = SafeId(deviceId);
        lock (_lock)
        {
            EnsureLoaded();
            bool known = _rings.Remove(id);
            foreach (var f in new[] { FilePath(id), FilePath(id) + ".1", MetaPath(id) })
            {
                try
                {
                    File.Delete(f);
                }
                catch (IOException)
                {
                    // ignore
                }
                catch (UnauthorizedAccessException)
                {
                    // ignore
                }
            }

            return known;
        }
    }

    /// <summary>"2026-12-02T20:36:39.123Z #12 [boot] line" (the file format, also the text download).</summary>
    public static string Format(TvLogEntry e)
        => e.Received.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) + " #" + e.Seq.ToString(CultureInfo.InvariantCulture)
           + " [" + e.Boot + "] " + e.Line;

    private static string Clip(string? s, int max)
    {
        s = (s ?? string.Empty).Replace('\n', ' ').Replace('\r', ' ');
        return s.Length > max ? s[..max] : s;
    }

    private static TvLogDevice Copy(TvLogDevice d) => new()
    {
        DeviceId = d.DeviceId,
        DeviceName = d.DeviceName,
        AppVersion = d.AppVersion,
        UserName = d.UserName,
        RemoteAddress = d.RemoteAddress,
        LastSeen = d.LastSeen,
        Boot = d.Boot,
        LastSeq = d.LastSeq,
        Lines = d.Lines,
    };

    private string FilePath(string id) => Path.Combine(_dir, id + ".log");

    private string MetaPath(string id) => Path.Combine(_dir, id + ".meta");

    private void Append(string id, string text, TvLogDevice d)
    {
        try
        {
            Directory.CreateDirectory(_dir);
            string path = FilePath(id);
            var fi = new FileInfo(path);
            if (fi.Exists && fi.Length > MaxFileBytes)
            {
                File.Move(path, path + ".1", overwrite: true);
            }

            File.AppendAllText(path, text, NoBom);
            File.WriteAllText(MetaPath(id), string.Join('\n', d.DeviceName, d.AppVersion, d.UserName, d.RemoteAddress,
                d.LastSeen.ToString("o", CultureInfo.InvariantCulture), d.Boot, d.LastSeq.ToString(CultureInfo.InvariantCulture)), NoBom);
        }
        catch (IOException)
        {
            // memory still has the lines
        }
        catch (UnauthorizedAccessException)
        {
            // memory still has the lines
        }
    }

    /// <summary>After a restart: the devices and their newest lines from the files.</summary>
    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        if (!Directory.Exists(_dir))
        {
            return;
        }

        foreach (var meta in Directory.GetFiles(_dir, "*.meta"))
        {
            string id = Path.GetFileNameWithoutExtension(meta);
            if (SafeId(id) != id || id.Length == 0)
            {
                continue;
            }

            try
            {
                var m = File.ReadAllText(meta).Split('\n');
                var d = new TvLogDevice
                {
                    DeviceId = id,
                    DeviceName = m.ElementAtOrDefault(0) ?? string.Empty,
                    AppVersion = m.ElementAtOrDefault(1) ?? string.Empty,
                    UserName = m.ElementAtOrDefault(2) ?? string.Empty,
                    RemoteAddress = m.ElementAtOrDefault(3) ?? string.Empty,
                    LastSeen = DateTime.TryParse(m.ElementAtOrDefault(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var ls) ? ls : DateTime.MinValue,
                    Boot = m.ElementAtOrDefault(5) ?? string.Empty,
                    LastSeq = long.TryParse(m.ElementAtOrDefault(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out var q) ? q : 0,
                };
                var ring = new Ring(d);
                foreach (var e in ParseTail(FilePath(id)))
                {
                    ring.Push(e);
                }

                d.Lines = ring.Count;
                if (ring.Count > 0)
                {
                    d.LastSeq = Math.Max(d.LastSeq, ring.Entries.Last().Seq);
                }

                _rings[id] = ring;
            }
            catch (IOException)
            {
                // skip this device
            }
        }
    }

    private static IEnumerable<TvLogEntry> ParseTail(string path)
    {
        if (!File.Exists(path))
        {
            return Array.Empty<TvLogEntry>();
        }

        var lines = File.ReadAllLines(path);
        var list = new List<TvLogEntry>(Math.Min(lines.Length, MaxLines));
        for (int i = Math.Max(0, lines.Length - MaxLines); i < lines.Length; i++)
        {
            var m = FileLineRegex().Match(lines[i]);
            if (!m.Success)
            {
                continue;
            }

            list.Add(new TvLogEntry(
                long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                DateTime.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
                m.Groups[3].Value,
                m.Groups[4].Value));
        }

        return list;
    }

    [GeneratedRegex("[^A-Za-z0-9_-]")]
    private static partial Regex SafeIdRegex();

    [GeneratedRegex(@"^(\S+) #(\d+) \[([^\]]*)\] (.*)$")]
    private static partial Regex FileLineRegex();

    private sealed class Ring
    {
        private readonly Queue<TvLogEntry> _q = new();

        public Ring(TvLogDevice device)
        {
            Device = device;
        }

        public TvLogDevice Device { get; }

        public int Count => _q.Count;

        public IEnumerable<TvLogEntry> Entries => _q;

        public void Push(TvLogEntry e)
        {
            _q.Enqueue(e);
            while (_q.Count > MaxLines)
            {
                _q.Dequeue();
            }
        }
    }
}
