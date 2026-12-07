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
    var rs = PlaylistRewriter.RewriteMedia(text.Replace("&x=1", "&StartTimeTicks=99"), new Uri("http://127.0.0.1:8096/Videos/abc/main.m3u8?x=1&StartTimeTicks=99&SmfStartSec=100"), "http://127.0.0.1:8096", "http://tv.example:8096", 100, false);
    var info = PlaylistRewriter.RewriteMedia(text, new Uri("http://127.0.0.1:8096/Videos/abc/main.m3u8?x=1&SmfStartSec=100"), "http://127.0.0.1:8096", "http://tv.example:8096", 100, true);
    Console.WriteLine("     SmfInfo answer: " + info.Length + " B");
    Check(info.Length < 600 && info.Contains("#EXT-X-SMF-START:") && info.Split('\n').Count(l => l.StartsWith("http")) == 1, "SmfInfo=1: tiny answer (start tag + first segment)");
    Check(!rs.Contains("SMF-START"), "TV playlist has no custom tag");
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
    double st = double.Parse(info.Split('\n').First(l => l.StartsWith("#EXT-X-SMF-START:")).Split(':')[1], System.Globalization.CultureInfo.InvariantCulture);
    Console.WriteLine($"     SMF-START {st}");
    Check(st > 90 && st <= 100, "startSec: SMF-START = exact start of first kept segment (<= requested)");
    Check(!rs.Contains("StartTimeTicks") && !rs.Contains("SmfStartSec"), "segment URIs carry no StartTimeTicks / SmfStartSec");
    Console.WriteLine(string.Join('\n', lines.Take(8)).Substring(0, Math.Min(600, string.Join('\n', lines.Take(8)).Length)));
}

if (args.Length > 2)
{
    var m = PlaylistRewriter.RewriteMaster(File.ReadAllText(args[2]), "abc", "http://tv.example:8096");
    Console.WriteLine(m);
    Check(m.Contains("#EXT-X-STREAM-INF:PROGRAM-ID=1,BANDWIDTH=") && !m.Contains("IMAGE") && m.Contains("/SamsungMapleFin/Hls/abc/main.m3u8?"), "master rewritten");
}

// Embedded TV app: zip parsing, version, manifest, widgetlist, content types, path safety
{
    var ms = new MemoryStream();
    using (var z = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
    {
        void Add(string n, string t) { using var w = new StreamWriter(z.CreateEntry(n).Open()); w.Write(t); }
        Add("config.xml", "<widget><ver itemtype=\"string\">9.8.7</ver></widget>");
        Add("index.html", "<html></html>");
        Add("app.js", "var a=1;");
        Add("img/x.png", "png");
    }
    var app = AppBundle.FromZip(ms.ToArray());
    Check(app.Version == "9.8.7", "app: version from config.xml");
    Check(app.Get("app.js")?.ContentType.StartsWith("application/javascript") == true && app.Get("img/x.png")?.ContentType == "image/png", "app: content types");
    Check(app.Get("") ?.Path == "index.html" && app.Get("../config.xml") is null && app.Get("nope.js") is null, "app: index, no path traversal, 404");
    var man = System.Text.Json.JsonDocument.Parse(app.ManifestJson("http://tv.example:8096/SamsungMapleFin/App/")).RootElement;
    Check(man.GetProperty("version").GetString() == "9.8.7" && man.GetProperty("files").GetProperty("app.js").GetProperty("size").GetInt32() == 8
          && man.GetProperty("minShell").GetInt32() == 1 && man.GetProperty("zip").GetProperty("size").GetInt32() == app.Zip.Length, "app: generated manifest.json");
    var ms2 = new MemoryStream();
    using (var z = new System.IO.Compression.ZipArchive(ms2, System.IO.Compression.ZipArchiveMode.Create, true))
    {
        using var w = new StreamWriter(z.CreateEntry("manifest.json").Open());
        w.Write("{\"name\":\"SamsungMapleFin\",\"version\":\"1.2.3\",\"minShell\":2,\"files\":{\"app.js\":{\"size\":1,\"sha1\":\"x\"}}}");
    }
    var app2 = AppBundle.FromZip(ms2.ToArray());
    var man2 = System.Text.Json.JsonDocument.Parse(app2.ManifestJson("http://b/")).RootElement;
    Check(app2.Version == "1.2.3" && man2.GetProperty("minShell").GetInt32() == 2 && man2.GetProperty("base").GetString() == "http://b/", "app: the build's own manifest.json is served (+ base)");
    var wl = app.WidgetList("http://tv.example:8096/SamsungMapleFin/App/widget.zip");
    Check(wl.Contains("size=\"" + app.Zip.Length + "\"") && wl.Contains("<download>http://tv.example:8096/SamsungMapleFin/App/widget.zip</download>"), "app: widgetlist.xml");
}

// TV logs: store, ring limit, persistence across a restart, device id safety, auth header fields
{
    var dir = Path.Combine(Path.GetTempPath(), "smf-tvlogs-" + Guid.NewGuid().ToString("N"));
    var st = new TvLogStore(dir);
    var dev = new TvLogDevice { DeviceId = "tv/../1", DeviceName = "Samsung LE37C650", AppVersion = "0.5.37", UserName = "u" };
    Check(TvLogStore.SafeId("tv/../1") == "tv____1" && TvLogStore.SafeId("") == "", "logs: file-safe device id");
    int k = st.Add(dev, "b1", new[] { "12:00:00 play: one", "", "12:00:01 seek: two\r" });
    Check(k == 2 && st.Devices().Count == 1 && st.Devices()[0].DeviceId == "tv____1", "logs: batch stored, empty lines skipped");
    var r1 = st.Read("tv____1", 0, 100);
    Check(r1.Count == 2 && r1[0].Seq == 1 && r1[1].Line == "12:00:01 seek: two" && st.Read("tv____1", 1, 100).Count == 1, "logs: read after seq");
    st.Add(dev, "b2", Enumerable.Range(0, TvLogStore.MaxLines + 10).Select(i => "l" + i));
    Check(st.Read("tv____1", 0, 0).Count == TvLogStore.MaxLines && st.Read("tv____1", 0, 5).Last().Line == "l" + (TvLogStore.MaxLines + 9), "logs: ring keeps the newest MaxLines");
    var st2 = new TvLogStore(dir);
    var d2 = st2.Device("tv____1");
    Check(d2 is not null && d2.AppVersion == "0.5.37" && d2.Boot == "b2" && d2.LastSeq == TvLogStore.MaxLines + 12, "logs: device restored after restart");
    var back = st2.Read("tv____1", 0, 0);
    Check(back.Count == TvLogStore.MaxLines && back.Last().Line == "l" + (TvLogStore.MaxLines + 9) && back.Last().Boot == "b2", "logs: lines restored after restart");
    st2.Add(dev, "b3", new[] { "after restart" });
    Check(st2.Read("tv____1", 0, 1)[0].Seq == TvLogStore.MaxLines + 13, "logs: seq continues after restart");
    Check(st2.Clear("tv____1") && st2.Devices().Count == 0 && !Directory.GetFiles(dir).Any(), "logs: clear removes memory + files");
    Directory.Delete(dir, true);
    var h = "MediaBrowser Client=\"SamsungMapleFin\", Device=\"Samsung%20TV\", DeviceId=\"abc\", Version=\"0.5.37\", Token=\"x\"";
    Check(TvLogsController.AuthField(h, "DeviceId") == "abc" && TvLogsController.AuthField(h, "Device") == "Samsung TV" && TvLogsController.AuthField(h, "Nope") == "", "logs: authorization header fields");
}

// server lines in a TV's log, no BOM in the files
{
    var dir = Path.Combine(Path.GetTempPath(), "smf-tvlogs-" + Guid.NewGuid().ToString("N"));
    var st = new TvLogStore(dir);
    Check(!st.AddServerLine("tv1", "12:00:00.000 srv: GET seg 1"), "logs: server line ignored for an unknown TV");
    st.Add(new TvLogDevice { DeviceId = "tv1", AppVersion = "0.5.38" }, "b1", new[] { "12:00:00 play: x" });
    Check(st.AddServerLine("tv1", "12:00:01.000 srv: GET seg 1") && st.Read("tv1", 0, 0).Last().Line.Contains("srv: GET seg 1") && st.Device("tv1")!.AppVersion == "0.5.38",
        "logs: server line appended, device info kept");
    var raw = File.ReadAllBytes(Path.Combine(dir, "tv1.log"));
    Check(raw.Length > 3 && raw[0] == (byte)'2', "logs: file without BOM");
    Directory.Delete(dir, true);
    Check(SamsungMapleFinController.QueryField("?a=1&DeviceId=EX%20C&runtimeTicks=5", "deviceid") == "EX C" && SamsungMapleFinController.QueryField(null, "x") == "", "srv: query field");
}

// remote: sync, command queue, results, watched -> fast sync + snapshots
{
    var now = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
    var rs = new RemoteStore { Clock = () => now };
    var info = new RemoteDevice { DeviceId = "tv1", DeviceName = "Samsung", AppVersion = "0.5.38" };
    Check(rs.Enqueue("tv1", new RemoteCommand { Cmd = "key" }) is null, "remote: no queue before the first sync");
    rs.Sync(info, System.Text.Json.Nodes.JsonNode.Parse("{\"screen\":\"home\"}") as System.Text.Json.Nodes.JsonObject, Array.Empty<(long, string)>(), null);
    var a0 = rs.Take("tv1");
    Check(a0.Commands.Count == 0 && !a0.Mirror && a0.SyncMs == RemoteStore.IdleSyncMs, "remote: idle sync, nothing queued");
    var d = rs.Device("tv1", true);
    Check(d is not null && d.State!["screen"]!.ToString() == "home" && rs.Watched("tv1"), "remote: state stored, admin read marks watched");
    var c1 = rs.Enqueue("tv1", new RemoteCommand { Cmd = "key", Text = "enter" })!;
    var c2 = rs.Enqueue("tv1", new RemoteCommand { Cmd = "eval", Code = "1+1" })!;
    var a1 = rs.Take("tv1");
    Check(a1.Commands.Count == 2 && a1.Commands[0].Id == c1.Id && a1.Mirror && a1.SyncMs == RemoteStore.WatchedSyncMs && rs.Take("tv1").Commands.Count == 0, "remote: commands delivered once, in order");
    rs.Sync(info, null, new[] { (c1.Id, "true"), (c2.Id, "2") }, "<div>x</div>");
    Check(rs.Command("tv1", c2.Id)!.Result == "2" && rs.Command("tv1", c1.Id)!.Done is not null, "remote: results stored");
    var m = rs.Mirror("tv1", 0);
    Check(m is not null && m.Value.Html == "<div>x</div>" && rs.Mirror("tv1", m.Value.Seq) is null, "remote: snapshot, nothing newer after its seq");
    Check(rs.Device("tv1", false)!.State!["screen"]!.ToString() == "home", "remote: sync without state keeps the last one");
    now = now.AddSeconds(RemoteStore.WatchSeconds + 1);
    Check(!rs.Watched("tv1") && !rs.Take("tv1").Mirror, "remote: watch expires");
    var w = rs.WaitForCommand("tv1", TimeSpan.FromSeconds(5), default);
    rs.Enqueue("tv1", new RemoteCommand { Cmd = "hb" });
    Check(w.Wait(2000), "remote: a waiting sync wakes on a command");
    rs.Take("tv1");
    var old = rs.Enqueue("tv1", new RemoteCommand { Cmd = "key", Text = "up" })!;
    now = now.AddSeconds(20);
    Check(rs.Take("tv1").Commands.Count == 0 && rs.Command("tv1", old.Id)!.Result!.StartsWith("expired"), "remote: a command the TV did not fetch in time expires");
    for (int i = 0; i < RemoteStore.MaxQueue + 5; i++) rs.Enqueue("tv1", new RemoteCommand { Cmd = "hb" });
    Check(rs.Take("tv1").Commands.Count == RemoteStore.MaxQueue, "remote: queue bounded");
}

// uploaded app build: served as <version>.<n>, persisted, dropped when the plugin's own app caught up
{
    var dir = Path.Combine(Path.GetTempPath(), "smf-app-" + Guid.NewGuid().ToString("N"));
    AppBundle.OverrideDir = dir;
    byte[] Zip(string ver)
    {
        var ms = new MemoryStream();
        using (var z = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            using (var w = new StreamWriter(z.CreateEntry("app.js").Open())) w.Write("var SamsungMapleFin={};");
            using (var w = new StreamWriter(z.CreateEntry("manifest.json").Open())) w.Write("{\"name\":\"SamsungMapleFin\",\"version\":\"" + ver + "\",\"minShell\":1,\"files\":{}}");
        }

        return ms.ToArray();
    }

    var b1 = AppBundle.SetOverride(Zip("99.0.1"));
    var b2 = AppBundle.SetOverride(Zip("99.0.1"));
    Check(AppBundle.Newer(b2.ServedVersion, b1.ServedVersion) && b1.ServedVersion.StartsWith("99.0.1.") && AppBundle.Current == b2, "app override: every upload a new, higher served version: " + b1.ServedVersion + " " + b2.ServedVersion);
    Check(b2.ManifestJson("http://x/").Contains("\"version\": \"" + b2.ServedVersion + "\""), "app override: manifest announces the served version");
    Check(AppBundle.Newer("0.5.38.2", "0.5.38") && !AppBundle.Newer("0.5.38", "0.5.38.0") && AppBundle.Newer("0.5.10", "0.5.9"), "app override: version compare like the shell");
    bool threw = false;
    try { AppBundle.SetOverride(new byte[] { 1, 2, 3 }); } catch (Exception) { threw = true; }
    Check(threw && AppBundle.Current == b2, "app override: a broken zip is refused");
    AppBundle.ClearOverride();
    Check(AppBundle.Override is null && !File.Exists(Path.Combine(dir, "app-override.zip")), "app override: cleared");

    // ---- automatic app download (AppUpdater): app.json + zip from a fake release, ECDSA P-384 + ML-DSA-65
    using var ec = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP384);
    using var ec256 = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
    bool pq = AppUpdater.PqSupported;
    Console.WriteLine("     ML-DSA on this machine: " + pq + (pq ? string.Empty : " (ML-DSA checks skipped: needs OpenSSL 3.5+)"));
    using var ml = pq ? System.Security.Cryptography.MLDsa.GenerateKey(System.Security.Cryptography.MLDsaAlgorithm.MLDsa65) : null;
    using var ml2 = pq ? System.Security.Cryptography.MLDsa.GenerateKey(System.Security.Cryptography.MLDsaAlgorithm.MLDsa65) : null;
    var keys = new AppUpdater.Keys(new[] { Convert.ToBase64String(ec.ExportSubjectPublicKeyInfo()), Convert.ToBase64String(ec256.ExportSubjectPublicKeyInfo()) },
        ml is null ? Array.Empty<string>() : new[] { Convert.ToBase64String(ml.ExportMLDsaPublicKey()) });
    string Ec(byte[] d) => Convert.ToBase64String(ec.SignData(d, System.Security.Cryptography.HashAlgorithmName.SHA384, System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence));
    string Ec256(byte[] d) => Convert.ToBase64String(ec256.SignData(d, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence));
    string Ml(byte[] d) => ml is null ? string.Empty : Convert.ToBase64String(ml.SignData(d));
    string Ml2(byte[] d) => ml2 is null ? string.Empty : Convert.ToBase64String(ml2.SignData(d));
    string Sha(byte[] d) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(d)).ToLowerInvariant();
    string Run(string ver, byte[] zip, string ecSig, string mlSig, string minPlugin = "", string url = "https://example.test/releases/latest/download/app.json", bool requirePq = false, bool? pqAvail = null)
    {
        var sigs = new System.Text.Json.Nodes.JsonObject();
        if (ecSig.Length > 0) sigs["ecdsa-p384-sha384"] = ecSig;
        if (mlSig.Length > 0) sigs["ml-dsa-65"] = mlSig;
        var meta = new System.Text.Json.Nodes.JsonObject { ["name"] = "SamsungMapleFin", ["version"] = ver, ["zip"] = "App_" + ver + ".zip", ["size"] = zip.Length, ["sha256"] = Sha(zip), ["signatures"] = sigs };
        if (minPlugin.Length > 0) meta["minPlugin"] = minPlugin;
        var files = new System.Collections.Generic.Dictionary<string, byte[]>
        {
            ["/releases/download/v" + ver + "/app.json"] = System.Text.Encoding.UTF8.GetBytes(meta.ToJsonString()),
            ["/releases/download/v" + ver + "/App_" + ver + ".zip"] = zip,
        };
        using var http = new System.Net.Http.HttpClient(new FakeRelease(files, "/releases/download/v" + ver + "/app.json"));
        return AppUpdater.CheckAsync(http, url, null, System.Threading.CancellationToken.None, keys, "1.0.0", requirePq, pqAvail).GetAwaiter().GetResult();
    }

    string Ver() => AppBundle.Override?.Version ?? "none";
    var z3 = Zip("99.0.3");
    string r1 = Run("99.0.3", z3, Ec(z3), Ml(z3));
    Check(r1.StartsWith("installed 99.0.3") && Ver() == "99.0.3" && AppBundle.OverrideSource == "download"
        && r1.Contains(pq ? "ECDSA P-384 + ML-DSA-65" : "ECDSA P-384 only"), "app download: a signed newer release is installed: " + r1);
    string r2 = Run("99.0.3", z3, Ec(z3), Ml(z3));
    Check(r2.StartsWith("up to date"), "app download: the same release again is up to date: " + r2);
    var z4 = Zip("99.0.4");
    string r3 = Run("99.0.4", z4, Ec(z3), Ml(z4));
    Check(r3.StartsWith("error:") && r3.Contains("ECDSA") && Ver() == "99.0.3", "app download: a wrong ECDSA signature is refused: " + r3);
    string r4 = Run("99.0.4", z4, string.Empty, Ml(z4));
    Check(r4.StartsWith("error:") && Ver() == "99.0.3", "app download: without the ECDSA signature refused: " + r4);
    string r4b = Run("99.0.4", z4, Ec256(z4), Ml(z4));
    Check(r4b.StartsWith("error:") && Ver() == "99.0.3", "app download: a P-256 signature does not count (P-384 only): " + r4b);
    string r4c = Run("99.0.4", z4, Ec(z4), string.Empty, requirePq: true, pqAvail: false);
    Check(r4c.StartsWith("error:") && r4c.Contains("post-quantum") && Ver() == "99.0.3", "app download: required ML-DSA on a server without it refuses: " + r4c);
    if (pq)
    {
        string r5a = Run("99.0.4", z4, Ec(z4), Ml(z3));
        Check(r5a.StartsWith("error:") && r5a.Contains("ML-DSA") && Ver() == "99.0.3", "app download: a wrong ML-DSA signature is refused: " + r5a);
        string r5b = Run("99.0.4", z4, Ec(z4), string.Empty);
        Check(r5b.StartsWith("error:") && r5b.Contains("ML-DSA") && Ver() == "99.0.3", "app download: without the ML-DSA signature refused where ML-DSA works: " + r5b);
        string r5c = Run("99.0.4", z4, Ec(z4), Ml2(z4));
        Check(r5c.StartsWith("error:") && Ver() == "99.0.3", "app download: ML-DSA by an untrusted key is refused: " + r5c);
    }

    string r5 = Run("99.0.4", z4, Ec(z4), Ml(z4), "2.0.0");
    Check(r5.Contains("needs plugin 2.0.0") && Ver() == "99.0.3", "app download: minPlugin above this plugin skips the release: " + r5);
    var z5 = Zip("99.0.6");
    string r6 = Run("99.0.5", z5, Ec(z5), Ml(z5));
    Check(r6.StartsWith("error:") && Ver() == "99.0.3", "app download: zip version must match app.json: " + r6);
    string r7 = Run("99.0.4", z4, Ec(z4), Ml(z4), "", "http://example.test/releases/latest/download/app.json");
    Check(r7.StartsWith("error:"), "app download: plain http is refused: " + r7);
    string r7b = Run("99.0.4", z4, Ec(z4), string.Empty, pqAvail: false);
    Check(r7b.StartsWith("installed 99.0.4") && r7b.Contains("ECDSA P-384 only") && Ver() == "99.0.4", "app download: a server without ML-DSA relies on ECDSA P-384: " + r7b);
    var z8 = Zip("99.0.8");
    string r8 = Run("99.0.8", z8, Ec(z8), Ml(z8), "1.0.0");
    Check(r8.StartsWith("installed 99.0.8") && AppBundle.Current?.Version == "99.0.8", "app download: next release installed: " + r8);
    var z2 = Zip("99.0.2");
    string r9 = Run("99.0.2", z2, Ec(z2), Ml(z2));
    Check(r9.StartsWith("up to date") && AppBundle.Current?.Version == "99.0.8", "app download: never a downgrade: " + r9);
    AppBundle.ClearOverride();
    AppBundle.OverrideDir = null;
    Directory.Delete(dir, true);
}

return fail;

/// <summary>A GitHub-like release host: ".../latest/download/x" redirects to the release's ".../download/v&lt;ver&gt;/x".</summary>
sealed class FakeRelease : System.Net.Http.HttpMessageHandler
{
    private readonly System.Collections.Generic.Dictionary<string, byte[]> _files;
    private readonly string _latest;

    public FakeRelease(System.Collections.Generic.Dictionary<string, byte[]> files, string latest) { _files = files; _latest = latest; }

    protected override System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken ct)
    {
        string path = request.RequestUri!.AbsolutePath;
        if (path == "/releases/latest/download/app.json")
        {
            // what HttpClient sees after following GitHub's redirect
            request.RequestUri = new Uri(request.RequestUri, _latest);
            path = _latest;
        }

        var r = _files.TryGetValue(path, out var d)
            ? new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.ByteArrayContent(d) }
            : new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        r.RequestMessage = request;
        return System.Threading.Tasks.Task.FromResult(r);
    }
}
