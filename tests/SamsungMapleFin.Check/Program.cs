using System;
using System.IO;
using System.Linq;
using SamsungMapleFin;

int fail = 0;
void Check(bool ok, string what) { Console.WriteLine((ok ? "ok   " : "FAIL ") + what); if (!ok) fail++; }

// Reference: SPS patch by brute force over whole buffer, TS-aware via the patcher fed in one go.
byte[] Patch(byte[] src, int chunk)
{
    var data = (byte[])src.Clone();
    var outMs = new MemoryStream();
    var p = new SpsPatcher();
    for (int off = 0; off < data.Length; off += chunk)
    {
        int n = Math.Min(chunk, data.Length - off);
        var buf = data.AsSpan(off, n).ToArray();
        p.Process(buf, n, (b, o, c) => outMs.Write(b, o, c));
    }
    p.Flush((b, o, c) => outMs.Write(b, o, c));
    return outMs.ToArray();
}

if (args.Length > 0)
{
    var seg = File.ReadAllBytes(args[0]);
    var whole = Patch(seg, seg.Length);
    Check(whole.Length == seg.Length, "length preserved");
    int diffs = Enumerable.Range(0, seg.Length).Count(i => seg[i] != whole[i]);
    Console.WriteLine($"     bytes changed: {diffs}");
    Check(diffs > 0, "something patched (expects constraint_set4=1 input)");
    Check(Enumerable.Range(0, seg.Length).Where(i => seg[i] != whole[i]).All(i => (seg[i] ^ whole[i]) == (seg[i] & 0x0C)), "only bits 0x0C cleared");
    foreach (var c in new[] { 1, 3, 5, 187, 188, 189, 4096, 65536 })
    {
        Check(Patch(seg, c).SequenceEqual(whole), $"chunk size {c} gives identical output");
    }
    File.WriteAllBytes(args[0] + ".patched.ts", whole);
}

if (args.Length > 1)
{
    var text = File.ReadAllText(args[1]);
    var up = new Uri("http://127.0.0.1:8096/Videos/abc/main.m3u8?x=1");
    var r = PlaylistRewriter.RewriteMedia(text, up, "http://127.0.0.1:8096", "http://tv.example:8096");
    var lines = r.Split('\n');
    Check(!r.Contains("#EXT-X-VERSION") && !r.Contains("PLAYLIST-TYPE"), "no VERSION / PLAYLIST-TYPE");
    Check(lines.Where(l => l.StartsWith("#EXTINF:")).All(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^#EXTINF:[1-9]\d*,$")), "integer EXTINF >= 1");
    int td = int.Parse(lines.First(l => l.StartsWith("#EXT-X-TARGETDURATION:")).Split(':')[1]);
    Check(lines.Where(l => l.StartsWith("#EXTINF:")).All(l => int.Parse(l[8..^1]) <= td), "TARGETDURATION >= every EXTINF");
    double orig = text.Split('\n').Where(l => l.StartsWith("#EXTINF:")).Sum(l => double.Parse(l[8..].Split(',')[0], System.Globalization.CultureInfo.InvariantCulture));
    int sum = lines.Where(l => l.StartsWith("#EXTINF:")).Sum(l => int.Parse(l[8..^1]));
    Check(Math.Abs(sum - orig) <= 1, $"total duration kept ({orig:F1} -> {sum})");
    Check(lines.Where(l => l.Length > 0 && !l.StartsWith("#")).All(l => l.StartsWith("http://tv.example:8096/SamsungMapleFin/Hls/") && l.Contains("/seg/main/")), "segment URIs -> plugin");
    var rs = PlaylistRewriter.RewriteMedia(text.Replace("&x=1", "&StartTimeTicks=99"), new Uri("http://127.0.0.1:8096/Videos/abc/main.m3u8?x=1&StartTimeTicks=99&JcStartSec=100"), "http://127.0.0.1:8096", "http://tv.example:8096", 100, false);
    var info = PlaylistRewriter.RewriteMedia(text, new Uri("http://127.0.0.1:8096/Videos/abc/main.m3u8?x=1&JcStartSec=100"), "http://127.0.0.1:8096", "http://tv.example:8096", 100, true);
    Console.WriteLine("     JcInfo answer: " + info.Length + " B");
    Check(info.Length < 600 && info.Contains("#EXT-X-JELLYCAST-START:") && info.Split('\n').Count(l => l.StartsWith("http")) == 1, "JcInfo=1: tiny answer (start tag + first segment)");
    Check(!rs.Contains("JELLYCAST"), "TV playlist has no custom tag");
    Console.WriteLine($"     TV playlist {r.Length} B for {lines.Count(l => l.StartsWith("#EXTINF"))} segments ({text.Length} B upstream)");
    Check(r.Length < text.Length, "TV playlist shorter than upstream");
    var firstSeg = lines.First(l => l.StartsWith("http"));
    var qk = System.Text.RegularExpressions.Regex.Match(firstSeg, @"[?&]q=([0-9a-f]+)").Groups[1].Value;
    var uq = PlaylistRewriter.UpstreamQuery(qk, "0");
    Console.WriteLine("     store query for seg 0: " + (uq ?? "null").Substring(0, Math.Min(120, (uq ?? "null").Length)));
    Check(uq is not null && uq.Contains("runtimeTicks=") && uq.Contains("MediaSourceId="), "short URI resolves to the full upstream query");
    var ls = rs.Split('\n');
    int seq = int.Parse(ls.First(l => l.StartsWith("#EXT-X-MEDIA-SEQUENCE:")).Split(':')[1]);
    int nAll = lines.Count(l => l.StartsWith("#EXTINF:")), nCut = ls.Count(l => l.StartsWith("#EXTINF:"));
    Console.WriteLine($"     startSec=100: MEDIA-SEQUENCE {seq}, segments {nAll} -> {nCut}, first {ls.First(l => l.Length > 0 && !l.StartsWith("#")).Split('?')[0]}");
    Check(seq > 0 && nCut == nAll - seq && ls.Count(l => l.StartsWith("#EXT-X-MEDIA-SEQUENCE")) == 1, "startSec: leading segments dropped, MEDIA-SEQUENCE = dropped count");
    Check(ls.First(l => l.Length > 0 && !l.StartsWith("#")).Contains("/seg/main/" + seq + ".ts"), "startSec: first URI is segment #seq");
    double st = double.Parse(info.Split('\n').First(l => l.StartsWith("#EXT-X-JELLYCAST-START:")).Split(':')[1], System.Globalization.CultureInfo.InvariantCulture);
    Console.WriteLine($"     JELLYCAST-START {st}");
    Check(st > 90 && st <= 100, "startSec: JELLYCAST-START = exact start of first kept segment (<= requested)");
    Check(!rs.Contains("StartTimeTicks") && !rs.Contains("JcStartSec"), "segment URIs carry no StartTimeTicks / JcStartSec");
    Console.WriteLine(string.Join('\n', lines.Take(8)).Substring(0, Math.Min(600, string.Join('\n', lines.Take(8)).Length)));
}

if (args.Length > 2)
{
    var m = PlaylistRewriter.RewriteMaster(File.ReadAllText(args[2]), "abc", "http://tv.example:8096");
    Console.WriteLine(m);
    Check(m.Contains("#EXT-X-STREAM-INF:PROGRAM-ID=1,BANDWIDTH=") && !m.Contains("IMAGE") && m.Contains("/SamsungMapleFin/Hls/abc/main.m3u8?"), "master rewritten");
}

return fail;
