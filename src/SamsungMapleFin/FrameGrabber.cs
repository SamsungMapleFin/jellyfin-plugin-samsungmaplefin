using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SamsungMapleFin;

/// <summary>
/// One video frame as a JPEG at the exact size the TV shows it (e.g. 960x408 for a 2.35:1 film), cut
/// with Jellyfin's own ffmpeg. The TV's seek transition shows it full screen: a 320 px trickplay
/// thumbnail scaled up by the TV is blurry and costs the TV more to draw than a native-size image.
/// At most two ffmpeg at a time; the last frames are kept in memory.
/// </summary>
public static class FrameGrabber
{
    private const int MaxFrames = 40;
    private static readonly SemaphoreSlim Slots = new(2, 2);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, byte[]> Frames = new();
    private static readonly Queue<string> Order = new();

    public static byte[]? Cached(string key)
    {
        lock (Gate)
        {
            return Frames.TryGetValue(key, out var b) ? b : null;
        }
    }

    private static void Add(string key, byte[] jpeg)
    {
        lock (Gate)
        {
            if (Frames.ContainsKey(key))
            {
                return;
            }

            Frames[key] = jpeg;
            Order.Enqueue(key);
            while (Order.Count > MaxFrames)
            {
                Frames.Remove(Order.Dequeue());
            }
        }
    }

    /// <summary>The frame at <paramref name="sec"/> of the file, scaled to w x h; null on failure / timeout.</summary>
    public static async Task<byte[]?> Grab(string ffmpeg, string path, double sec, int w, int h, string key, CancellationToken ct)
    {
        if (!await Slots.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            var hit = Cached(key);
            if (hit is not null)
            {
                return hit;
            }

            var psi = new ProcessStartInfo(ffmpeg)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in new[]
            {
                "-hide_banner", "-loglevel", "error", "-nostdin",
                // input seek: jumps to the keyframe before, then decodes up to the exact time
                "-ss", sec.ToString("0.###", CultureInfo.InvariantCulture), "-i", path,
                "-map", "0:v:0", "-frames:v", "1", "-an", "-sn", "-dn",
                "-vf", "scale=" + w.ToString(CultureInfo.InvariantCulture) + ":" + h.ToString(CultureInfo.InvariantCulture) + ":flags=bicubic,format=yuvj420p",
                "-q:v", "3", "-f", "image2pipe", "-c:v", "mjpeg", "pipe:1",
            })
            {
                psi.ArgumentList.Add(a);
            }

            using var p = Process.Start(psi);
            if (p is null)
            {
                return null;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var ms = new MemoryStream();
            var err = p.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await p.StandardOutput.BaseStream.CopyToAsync(ms, timeout.Token).ConfigureAwait(false);
                await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                await err.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    p.Kill(true);
                }
                catch (InvalidOperationException)
                {
                    // already gone
                }

                return null;
            }

            if (p.ExitCode != 0 || ms.Length < 100)
            {
                return null;
            }

            var jpeg = ms.ToArray();
            Add(key, jpeg);
            return jpeg;
        }
        finally
        {
            Slots.Release();
        }
    }
}
