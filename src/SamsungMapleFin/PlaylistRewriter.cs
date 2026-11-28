using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SamsungMapleFin;

/// <summary>Rewrites Jellyfin HLS playlists to protocol v1/v2 as accepted by 2010 Samsung TVs.</summary>
public static partial class PlaylistRewriter
{
    /// <summary>Per-playlist store so segment URIs stay short (900 KB playlists froze the TV for ~10 s).</summary>
    private sealed class Stored
    {
        public string Common = string.Empty;
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> PerSegment = new();
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Stored> Store = new();
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> StoreOrder = new();

    /// <summary>Upstream query for a short segment URI (?ApiKey=..&amp;q=KEY), null when unknown.</summary>
    public static string? UpstreamQuery(string key, string segmentId)
    {
        if (!Store.TryGetValue(key, out var st))
        {
            return null;
        }

        return st.PerSegment.TryGetValue(segmentId, out var per) ? "?" + st.Common + (per.Length > 0 ? "&" + per : string.Empty) : "?" + st.Common;
    }

    private static string NewKey(string common)
    {
        string key = Guid.NewGuid().ToString("N")[..12];
        Store[key] = new Stored { Common = common };
        StoreOrder.Enqueue(key);
        while (StoreOrder.Count > 64 && StoreOrder.TryDequeue(out var old))
        {
            Store.TryRemove(old, out _);
        }

        return key;
    }

    [GeneratedRegex(@"/Videos/(?<item>[^/]+)/hls1/(?<pl>[^/]+)/(?<seg>[^/?]+)\.ts$", RegexOptions.IgnoreCase)]
    private static partial Regex SegmentPath();

    [GeneratedRegex(@"BANDWIDTH=(\d+)")]
    private static partial Regex Bandwidth();

    /// <summary>
    /// Media playlist: drops VERSION/PLAYLIST-TYPE, integer EXTINF (cumulative rounding so the total
    /// stays exact, each >= 1), TARGETDURATION >= every EXTINF, segment URIs -> SamsungMapleFin segment endpoint.
    /// </summary>
    /// <param name="text">Jellyfin's main.m3u8.</param>
    /// <param name="upstream">Absolute URL the playlist was fetched from (to resolve relative URIs).</param>
    /// <param name="upstreamBase">Loopback base URL incl. base path, no trailing slash.</param>
    /// <param name="publicBase">Public base URL of this server incl. base path, no trailing slash.</param>
    /// <param name="startSec">When &gt; 0: drop the segments that end before this media time and set
    /// EXT-X-MEDIA-SEQUENCE accordingly, so the TV can Play() from the resume point (its ResumePlay on HLS
    /// walks every earlier segment synchronously and freezes the UI for tens of seconds).</param>
    public static string RewriteMedia(string text, Uri upstream, string upstreamBase, string publicBase, double startSec = 0, bool startTag = false)
    {
        var lines = text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n');
        var outp = new List<string>(lines.Length);
        int targetIndex = -1;
        int target = 1;
        int maxDur = 1;
        double cum = 0;
        long emitted = 0;
        int seqIndex = -1;
        int segNo = 0;
        bool skipNextUri = false;
        double skippedSec = 0;
        string? storeKey = null;
        string? firstUri = null;

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("#EXT-X-VERSION", StringComparison.Ordinal)
                || line.StartsWith("#EXT-X-PLAYLIST-TYPE", StringComparison.Ordinal)
                || line.StartsWith("#EXT-X-INDEPENDENT-SEGMENTS", StringComparison.Ordinal))
            {
                continue;
            }

            if (line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.Ordinal))
            {
                if (double.TryParse(line.AsSpan(22), NumberStyles.Float, CultureInfo.InvariantCulture, out var t))
                {
                    target = Math.Max(1, (int)Math.Ceiling(t));
                }

                targetIndex = outp.Count;
                outp.Add(string.Empty); // filled in at the end
                continue;
            }

            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
            {
                seqIndex = outp.Count;
                outp.Add(line);
                continue;
            }

            if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var num = line.AsSpan(8);
                int comma = num.IndexOf(',');
                if (comma >= 0)
                {
                    num = num[..comma];
                }

                double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out var d);
                if (startSec > 0 && cum + d <= startSec)
                {
                    // segment ends before the resume point: drop it (and its URI)
                    cum += d;
                    skippedSec = cum;
                    emitted = (long)Math.Round(cum, MidpointRounding.AwayFromZero);
                    segNo++;
                    skipNextUri = true;
                    continue;
                }

                cum += d;
                long total = (long)Math.Round(cum, MidpointRounding.AwayFromZero);
                int dur = (int)Math.Max(1, total - emitted);
                emitted += dur;
                maxDur = Math.Max(maxDur, dur);
                outp.Add("#EXTINF:" + dur.ToString(CultureInfo.InvariantCulture) + ",");
                continue;
            }

            if (!line.StartsWith('#'))
            {
                if (skipNextUri)
                {
                    skipNextUri = false;
                    continue;
                }

                string u = RewriteSegmentUri(line, upstream, upstreamBase, publicBase, ref storeKey);
                firstUri ??= u;
                outp.Add(u);
                continue;
            }

            outp.Add(line);
        }

        if (segNo > 0)
        {
            string seq = "#EXT-X-MEDIA-SEQUENCE:" + segNo.ToString(CultureInfo.InvariantCulture);
            // exact media time of the first kept segment (players ignore unknown tags; the client reads it)
            // only for the client's own fetch (JcInfo=1): the TV's strict HLS parser rejects unknown tags
            if (startTag)
            {
                seq += "\n#EXT-X-JELLYCAST-START:" + skippedSec.ToString("F3", CultureInfo.InvariantCulture);
            }
            if (seqIndex >= 0)
            {
                outp[seqIndex] = seq;
            }
            else
            {
                outp.Insert(Math.Min(1, outp.Count), seq);
            }
        }

        int finalTarget = Math.Max(target, maxDur);
        if (targetIndex >= 0)
        {
            outp[targetIndex] = "#EXT-X-TARGETDURATION:" + finalTarget.ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            outp.Insert(Math.Min(1, outp.Count), "#EXT-X-TARGETDURATION:" + finalTarget.ToString(CultureInfo.InvariantCulture));
        }

        if (!startTag)
        {
            return string.Join('\n', outp) + "\n";
        }

        // client info fetch (JcInfo=1): only the start + first segment, not the whole (large) list
        var sb = new StringBuilder("#EXTM3U\n");
        sb.Append("#EXT-X-JELLYCAST-START:").Append(skippedSec.ToString("F3", CultureInfo.InvariantCulture)).Append('\n');
        if (firstUri is not null)
        {
            sb.Append(firstUri).Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>
    /// Master playlist: keeps only video variants with "PROGRAM-ID=1,BANDWIDTH=n" and points them to the
    /// SamsungMapleFin main.m3u8 endpoint; drops VERSION, EXT-X-MEDIA, I-FRAME and IMAGE (trickplay) entries.
    /// </summary>
    public static string RewriteMaster(string text, string itemId, string publicBase)
    {
        var sb = new StringBuilder("#EXTM3U\n");
        string? pendingInf = null;
        foreach (var raw in text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                var m = Bandwidth().Match(line);
                pendingInf = "#EXT-X-STREAM-INF:PROGRAM-ID=1,BANDWIDTH=" + (m.Success ? m.Groups[1].Value : "2000000");
            }
            else if (pendingInf is not null && line.Length > 0 && !line.StartsWith('#'))
            {
                int q = line.IndexOf('?', StringComparison.Ordinal);
                string query = q >= 0 ? line[q..] : string.Empty;
                sb.Append(pendingInf).Append('\n')
                  .Append(publicBase).Append("/SamsungMapleFin/Hls/").Append(itemId).Append("/main.m3u8").Append(query).Append('\n');
                pendingInf = null;
            }
        }

        return sb.ToString();
    }

    [GeneratedRegex(@"(?<=[?&])(StartTimeTicks|JcStartSec|JcInfo)=[^&]*&?", RegexOptions.IgnoreCase)]
    private static partial Regex StartParam();

    /// <summary>Jellyfin answers 400 to hls1 segments that carry StartTimeTicks.</summary>
    private static string StripStart(string query)
    {
        string q = StartParam().Replace(query, string.Empty);
        return q.EndsWith('&') || q == "?" ? q[..^1] : q;
    }

    [GeneratedRegex(@"^(runtimeTicks|actualSegmentLengthTicks)=", RegexOptions.IgnoreCase)]
    private static partial Regex PerSegmentParam();

    private static string RewriteSegmentUri(string uri, Uri upstream, string upstreamBase, string publicBase, ref string? storeKey)
    {
        if (!Uri.TryCreate(upstream, uri, out var abs))
        {
            return uri;
        }

        var m = SegmentPath().Match(abs.AbsolutePath);
        if (!m.Success)
        {
            // unknown shape: point straight at Jellyfin, but via the public host instead of loopback
            string full = abs.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped);
            return full.StartsWith(upstreamBase, StringComparison.OrdinalIgnoreCase)
                ? publicBase + full[upstreamBase.Length..]
                : full;
        }

        // short URI: ApiKey (Jellyfin auth) + store key; the long common query lives in the store
        string q = StripStart(abs.Query).TrimStart('?');
        var common = new List<string>();
        var per = new List<string>();
        string apiKey = string.Empty;
        foreach (var part in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (PerSegmentParam().IsMatch(part))
            {
                per.Add(part);
            }
            else
            {
                common.Add(part);
                if (part.StartsWith("ApiKey=", StringComparison.OrdinalIgnoreCase) || part.StartsWith("api_key=", StringComparison.OrdinalIgnoreCase))
                {
                    apiKey = part;
                }
            }
        }

        storeKey ??= NewKey(string.Join('&', common));
        string segId = m.Groups["seg"].Value;
        Store[storeKey].PerSegment[segId] = string.Join('&', per);
        return publicBase + "/SamsungMapleFin/Hls/" + m.Groups["item"].Value + "/seg/" + m.Groups["pl"].Value + "/"
            + segId + ".ts?" + (apiKey.Length > 0 ? apiKey + "&" : string.Empty) + "q=" + storeKey;
    }
}
