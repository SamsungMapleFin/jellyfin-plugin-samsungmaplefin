using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace SamsungMapleFin;

/// <summary>A command for a TV app (queued by an administrator, fetched by the TV on its next sync).</summary>
public sealed class RemoteCommand
{
    public long Id { get; init; }

    /// <summary>key, navigate, playitem, seek, pause, resume, stop, jump, flags, mode, osd, hb, state, restart, eval, ...</summary>
    public string Cmd { get; init; } = string.Empty;

    public string? Text { get; init; }

    public string? Code { get; init; }

    public string? Url { get; init; }

    public double? Sec { get; init; }

    public double? Start { get; init; }

    public string? By { get; init; }

    public DateTime Created { get; init; }

    /// <summary>When the TV fetched it (null = still queued).</summary>
    public DateTime? Sent { get; set; }

    /// <summary>When the TV reported the result (null = not yet).</summary>
    public DateTime? Done { get; set; }

    public string? Result { get; set; }
}

/// <summary>What the plugin knows about one TV app's remote session.</summary>
public sealed class RemoteDevice
{
    public string DeviceId { get; init; } = string.Empty;

    public string DeviceName { get; set; } = string.Empty;

    public string AppVersion { get; set; } = string.Empty;

    public string UserName { get; set; } = string.Empty;

    public string RemoteAddress { get; set; } = string.Empty;

    /// <summary>Last sync of the TV.</summary>
    public DateTime LastSync { get; set; }

    /// <summary>The TV's state of the last sync (JSON object, as sent by the app).</summary>
    public JsonObject? State { get; set; }

    /// <summary>Number of the newest DOM snapshot (0 = none).</summary>
    public long MirrorSeq { get; set; }

    public DateTime MirrorAt { get; set; }

    /// <summary>Until then an administrator watches: the TV syncs fast and sends DOM snapshots.</summary>
    public DateTime WatchedUntil { get; set; }

    public int Pending { get; set; }
}

/// <summary>
/// Remote control of the TV app, in memory: per TV a command queue, the recent commands with their
/// results, the last state the TV sent and the newest DOM snapshot (#app innerHTML). The TV syncs
/// (POST /SamsungMapleFin/Remote/Sync) every <see cref="IdleSyncMs"/>, or every <see cref="WatchedSyncMs"/>
/// while an administrator looks at it (any admin read / command marks the device watched for
/// <see cref="WatchSeconds"/>). Thread-safe (one lock).
/// </summary>
public sealed class RemoteStore
{
    public const int IdleSyncMs = 10000;
    public const int WatchedSyncMs = 1000;
    public const int WatchSeconds = 60;
    public const int MaxRecent = 100;
    public const int MaxQueue = 50;
    public const int MaxMirrorChars = 2 * 1024 * 1024;

    /// <summary>A command the TV did not fetch within this time is dropped.</summary>
    public static readonly TimeSpan MaxCommandAge = TimeSpan.FromSeconds(15);

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _devices = new(StringComparer.Ordinal);
    private long _nextId;

    /// <summary>Set by the plugin at startup (null in tests).</summary>
    public static RemoteStore? Current { get; set; }

    /// <summary>For tests: "now".</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    public IReadOnlyList<RemoteDevice> Devices()
    {
        lock (_lock)
        {
            return _devices.Values.Select(e => Copy(e)).OrderByDescending(d => d.LastSync).ToList();
        }
    }

    public RemoteDevice? Device(string deviceId, bool watch)
    {
        lock (_lock)
        {
            if (!_devices.TryGetValue(TvLogStore.SafeId(deviceId), out var e))
            {
                return null;
            }

            if (watch)
            {
                Watch(e);
            }

            return Copy(e);
        }
    }

    /// <summary>Queues a command; null when the device is unknown or its queue is full.</summary>
    public RemoteCommand? Enqueue(string deviceId, RemoteCommand c)
    {
        lock (_lock)
        {
            if (!_devices.TryGetValue(TvLogStore.SafeId(deviceId), out var e) || e.Queue.Count >= MaxQueue)
            {
                return null;
            }

            var cmd = new RemoteCommand
            {
                Id = ++_nextId,
                Cmd = c.Cmd,
                Text = c.Text,
                Code = c.Code,
                Url = c.Url,
                Sec = c.Sec,
                Start = c.Start,
                By = c.By,
                Created = Clock(),
            };
            e.Queue.Enqueue(cmd);
            Remember(e, cmd);
            Watch(e);
            e.Wake.TrySetResult(true);
            return cmd;
        }
    }

    public RemoteCommand? Command(string deviceId, long id)
    {
        lock (_lock)
        {
            return _devices.TryGetValue(TvLogStore.SafeId(deviceId), out var e) ? e.Recent.FirstOrDefault(c => c.Id == id) : null;
        }
    }

    /// <summary>Waits (up to <paramref name="timeout"/>) until the TV reported the command's result.</summary>
    public async Task<RemoteCommand?> WaitDone(string deviceId, long id, TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        while (true)
        {
            var c = Command(deviceId, id);
            if (c is null || c.Done is not null || DateTime.UtcNow >= until || ct.IsCancellationRequested)
            {
                return c;
            }

            try
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
            catch (TaskCanceledException)
            {
                return Command(deviceId, id);
            }
        }
    }

    public IReadOnlyList<RemoteCommand> Recent(string deviceId)
    {
        lock (_lock)
        {
            return _devices.TryGetValue(TvLogStore.SafeId(deviceId), out var e) ? e.Recent.ToList() : new List<RemoteCommand>();
        }
    }

    /// <summary>The newest DOM snapshot after <paramref name="after"/> (null when none newer).</summary>
    public (long Seq, DateTime At, string Html)? Mirror(string deviceId, long after)
    {
        lock (_lock)
        {
            if (!_devices.TryGetValue(TvLogStore.SafeId(deviceId), out var e))
            {
                return null;
            }

            Watch(e);
            return e.MirrorSeq > after && e.MirrorHtml is not null ? (e.MirrorSeq, e.MirrorAt, e.MirrorHtml) : null;
        }
    }

    /// <summary>A TV sync: stores its state, the results of earlier commands and (optional) DOM snapshot.</summary>
    public void Sync(RemoteDevice info, JsonObject? state, IEnumerable<(long Id, string Result)> results, string? mirror)
    {
        string id = TvLogStore.SafeId(info.DeviceId);
        lock (_lock)
        {
            if (!_devices.TryGetValue(id, out var e))
            {
                e = new Entry(id);
                _devices[id] = e;
            }

            var now = Clock();
            e.DeviceName = info.DeviceName;
            e.AppVersion = info.AppVersion;
            e.UserName = info.UserName;
            e.RemoteAddress = info.RemoteAddress;
            e.LastSync = now;
            if (state is not null)
            {
                e.State = state;
            }

            foreach (var (cid, result) in results)
            {
                var c = e.Recent.FirstOrDefault(x => x.Id == cid);
                if (c is not null && c.Done is null)
                {
                    c.Done = now;
                    c.Result = result.Length > 20000 ? result[..20000] + "…" : result;
                }
            }

            if (mirror is not null && mirror.Length <= MaxMirrorChars)
            {
                e.MirrorHtml = mirror;
                e.MirrorSeq++;
                e.MirrorAt = now;
            }
        }
    }

    /// <summary>The queued commands (now marked sent), the next sync delay and whether a snapshot is wanted.</summary>
    public SyncAnswer Take(string deviceId)
    {
        lock (_lock)
        {
            if (!_devices.TryGetValue(TvLogStore.SafeId(deviceId), out var e))
            {
                return new SyncAnswer(Array.Empty<RemoteCommand>(), IdleSyncMs, false);
            }

            var now = Clock();
            var cmds = new List<RemoteCommand>();
            while (e.Queue.Count > 0)
            {
                var c = e.Queue.Dequeue();
                if (now - c.Created > MaxCommandAge)
                {
                    // the TV was gone (app closed / restarting): keys pressed then must not all run later
                    c.Done = now;
                    c.Result = "expired: the TV did not fetch it within " + (int)MaxCommandAge.TotalSeconds + " s";
                    continue;
                }

                c.Sent = now;
                cmds.Add(c);
            }

            bool watched = e.WatchedUntil > now;
            return new SyncAnswer(cmds, watched ? WatchedSyncMs : IdleSyncMs, watched);
        }
    }

    /// <summary>True while an administrator watches the device.</summary>
    public bool Watched(string deviceId)
    {
        lock (_lock)
        {
            return _devices.TryGetValue(TvLogStore.SafeId(deviceId), out var e) && e.WatchedUntil > Clock();
        }
    }

    /// <summary>A TV's sync waits here (at most <paramref name="max"/>) for a command when there is none queued.</summary>
    public async Task WaitForCommand(string deviceId, TimeSpan max, CancellationToken ct)
    {
        Task wake;
        lock (_lock)
        {
            if (!_devices.TryGetValue(TvLogStore.SafeId(deviceId), out var e) || e.Queue.Count > 0)
            {
                return;
            }

            if (e.Wake.Task.IsCompleted)
            {
                e.Wake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            wake = e.Wake.Task;
        }

        try
        {
            await Task.WhenAny(wake, Task.Delay(max, ct)).ConfigureAwait(false);
        }
        catch (TaskCanceledException)
        {
            // client gone
        }
    }

    private void Watch(Entry e)
    {
        var until = Clock().AddSeconds(WatchSeconds);
        if (until > e.WatchedUntil)
        {
            bool wasIdle = e.WatchedUntil <= Clock();
            e.WatchedUntil = until;
            if (wasIdle)
            {
                e.Wake.TrySetResult(true);
            }
        }
    }

    private static void Remember(Entry e, RemoteCommand c)
    {
        e.Recent.Add(c);
        if (e.Recent.Count > MaxRecent)
        {
            e.Recent.RemoveAt(0);
        }
    }

    private static RemoteDevice Copy(Entry e) => new()
    {
        DeviceId = e.DeviceId,
        DeviceName = e.DeviceName,
        AppVersion = e.AppVersion,
        UserName = e.UserName,
        RemoteAddress = e.RemoteAddress,
        LastSync = e.LastSync,
        State = e.State?.DeepClone() as JsonObject,
        MirrorSeq = e.MirrorSeq,
        MirrorAt = e.MirrorAt,
        WatchedUntil = e.WatchedUntil,
        Pending = e.Queue.Count,
    };

    public sealed record SyncAnswer(IReadOnlyList<RemoteCommand> Commands, int SyncMs, bool Mirror);

    private sealed class Entry
    {
        public Entry(string id)
        {
            DeviceId = id;
        }

        public string DeviceId { get; }

        public string DeviceName { get; set; } = string.Empty;

        public string AppVersion { get; set; } = string.Empty;

        public string UserName { get; set; } = string.Empty;

        public string RemoteAddress { get; set; } = string.Empty;

        public DateTime LastSync { get; set; }

        public JsonObject? State { get; set; }

        public long MirrorSeq { get; set; }

        public DateTime MirrorAt { get; set; }

        public string? MirrorHtml { get; set; }

        public DateTime WatchedUntil { get; set; }

        public Queue<RemoteCommand> Queue { get; } = new();

        public List<RemoteCommand> Recent { get; } = new();

        public TaskCompletionSource<bool> Wake { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
