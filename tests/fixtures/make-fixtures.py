#!/usr/bin/env python3
"""Generate the synthetic test inputs for tests/SamsungMapleFin.Check (no real media):
  seg.ts       MPEG-TS with a video PID (PES stream_id 0xE0) whose H.264 SPS NALs have
               constraint_set4/5 set (0x0C), an audio PID that contains SPS-like bytes that must NOT
               be touched, and start codes split across TS packets
  main.m3u8    Jellyfin-style HLS v3 VOD media playlist (fractional EXTINF, relative hls1/ URIs)
  master.m3u8  Jellyfin-style master playlist with a trickplay IMAGE-STREAM-INF entry
usage: make-fixtures.py [outdir]   (default: the directory of this script)"""
import os
import sys

OUT = sys.argv[1] if len(sys.argv) > 1 else os.path.dirname(os.path.abspath(__file__))


def ts_packets(pid, payload, stream_id):
    """Split one PES into 188-byte TS packets (stuffing via adaptation field on the last one)."""
    pes = b"\x00\x00\x01" + bytes([stream_id]) + b"\x00\x00" + b"\x80\x00\x00" + payload
    out, first, cc = [], True, 0
    while pes:
        hdr = bytes([0x47, (0x40 if first else 0) | (pid >> 8), pid & 0xFF])
        room = 184
        chunk = pes[:room]
        pes = pes[room:]
        if len(chunk) < room:
            pad = room - len(chunk)  # adaptation field: length byte + flags + 0xFF stuffing
            af = bytes([pad - 1]) + (b"\x00" + b"\xff" * (pad - 2) if pad > 1 else b"")
            out.append(hdr + bytes([0x30 | cc]) + af + chunk)
        else:
            out.append(hdr + bytes([0x10 | cc]) + chunk)
        cc = (cc + 1) & 0x0F
        first = False
    return out


def nal(t, body):
    return b"\x00\x00\x00\x01" + bytes([t]) + body


def video_au(i):
    sps = nal(0x67, bytes([0x64, 0x0C | (i & 0x30), 0x28]) + b"\xac\xd9\x40\x50\x05\xbb\x01" * 3)
    pps = nal(0x68, b"\xeb\xe3\xcb\x22\xc0")
    idr = nal(0x65, bytes((j * 7 + i) & 0xFF or 1 for j in range(150 + i * 37)))
    return sps + pps + idr


packets = []
for i in range(12):
    packets += ts_packets(0x100, video_au(i), 0xE0)
    # audio payload with SPS-looking bytes (must stay untouched)
    packets += ts_packets(0x101, b"\xff\xf1" + b"\x00\x00\x01\x67\x64\x0c" * 20, 0xC0)
seg = b"".join(packets)
assert all(len(p) == 188 for p in packets)
open(os.path.join(OUT, "seg.ts"), "wb").write(seg)

q = ("MediaSourceId=abc&VideoCodec=h264&AudioCodec=aac&AudioStreamIndex=1&VideoBitrate=5000000"
     "&AudioBitrate=192000&PlaySessionId=ps1&ApiKey=TOKEN&SegmentContainer=ts&SegmentLength=6")
lines = ["#EXTM3U", "#EXT-X-PLAYLIST-TYPE:VOD", "#EXT-X-VERSION:3", "#EXT-X-TARGETDURATION:7",
         "#EXT-X-MEDIA-SEQUENCE:0"]
durs = [6.006] * 30 + [2.5]
t = 0.0
for n, d in enumerate(durs):
    lines.append("#EXTINF:%.6f, nodesc" % d)
    lines.append("hls1/main/%d.ts?%s&runtimeTicks=%d&actualSegmentLengthTicks=%d" % (n, q, int(t * 1e7), int(d * 1e7)))
    t += d
lines.append("#EXT-X-ENDLIST")
open(os.path.join(OUT, "main.m3u8"), "w").write("\n".join(lines) + "\n")

master = "\n".join([
    "#EXTM3U",
    '#EXT-X-STREAM-INF:BANDWIDTH=5192000,AVERAGE-BANDWIDTH=5192000,VIDEO-RANGE=SDR,'
    'CODECS="avc1.640028,mp4a.40.2",RESOLUTION=1280x720,FRAME-RATE=23.976',
    "main.m3u8?" + q,
    '#EXT-X-IMAGE-STREAM-INF:BANDWIDTH=12000,RESOLUTION=320x180,CODECS="jpeg",'
    'URI="Trickplay/320/tiles.m3u8?MediaSourceId=abc&ApiKey=TOKEN"',
]) + "\n"
open(os.path.join(OUT, "master.m3u8"), "w").write(master)
print("wrote seg.ts (%d bytes), main.m3u8, master.m3u8 to %s" % (len(seg), OUT))
