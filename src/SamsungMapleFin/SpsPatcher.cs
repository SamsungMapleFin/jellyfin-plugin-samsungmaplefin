using System;
using System.Collections.Generic;

namespace SamsungMapleFin;

/// <summary>
/// Streaming H.264 SPS fixer for MPEG-TS: clears constraint_set4/5 flags (bits 0x0C of the byte after
/// profile_idc) in every SPS NAL. The 2010 Samsung decoder rejects SPS with constraint_set4_flag=1
/// (set by Jellyfin's VAAPI encoder). Length-preserving, so Content-Length stays valid.
/// The input is parsed as 188-byte TS packets and only the payload of video PES PIDs (stream_id 0xE0-0xEF)
/// is scanned, so TS headers and audio data are never touched. Start codes split across packets or
/// read buffers are handled by a per-PID byte state machine. Non-TS input falls back to a raw byte scan.
/// </summary>
public sealed class SpsPatcher
{
    private const int TsPacket = 188;

    private readonly Dictionary<int, Scanner> _video = new();
    private readonly HashSet<int> _nonVideo = new();
    private readonly byte[] _carry = new byte[TsPacket];
    private int _carryLen;
    private bool? _isTs;
    private Scanner? _raw;

    public int Patched { get; private set; }

    /// <summary>
    /// Patches data in place. Bytes that are ready to send are returned as (offset,count) pieces via
    /// <paramref name="emit"/>; an incomplete trailing TS packet is held back until the next call/Flush.
    /// </summary>
    public void Process(byte[] buf, int len, Action<byte[], int, int> emit)
    {
        if (len <= 0)
        {
            return;
        }

        _isTs ??= buf[0] == 0x47;
        if (_isTs == false)
        {
            _raw ??= new Scanner();
            Patched += _raw.Scan(buf, 0, len);
            emit(buf, 0, len);
            return;
        }

        int pos = 0;
        if (_carryLen > 0)
        {
            int need = Math.Min(TsPacket - _carryLen, len);
            Buffer.BlockCopy(buf, 0, _carry, _carryLen, need);
            _carryLen += need;
            pos = need;
            if (_carryLen < TsPacket)
            {
                return;
            }

            Packet(_carry, 0);
            emit(_carry, 0, TsPacket);
            _carryLen = 0;
        }

        int start = pos;
        while (len - pos >= TsPacket)
        {
            Packet(buf, pos);
            pos += TsPacket;
        }

        if (pos > start)
        {
            emit(buf, start, pos - start);
        }

        if (pos < len)
        {
            Buffer.BlockCopy(buf, pos, _carry, 0, len - pos);
            _carryLen = len - pos;
        }
    }

    /// <summary>Emits any held-back partial packet (unmodified).</summary>
    public void Flush(Action<byte[], int, int> emit)
    {
        if (_carryLen > 0)
        {
            emit(_carry, 0, _carryLen);
            _carryLen = 0;
        }
    }

    private void Packet(byte[] p, int o)
    {
        if (p[o] != 0x47)
        {
            return; // lost sync: leave untouched
        }

        bool pusi = (p[o + 1] & 0x40) != 0;
        int pid = ((p[o + 1] & 0x1F) << 8) | p[o + 2];
        int afc = (p[o + 3] >> 4) & 3;
        if ((afc & 1) == 0 || pid == 0x1FFF)
        {
            return; // no payload / null packet
        }

        int off = o + 4;
        if ((afc & 2) != 0)
        {
            off += 1 + p[o + 4];
        }

        int end = o + TsPacket;
        if (off >= end)
        {
            return;
        }

        if (pusi && end - off >= 4 && p[off] == 0 && p[off + 1] == 0 && p[off + 2] == 1)
        {
            if ((p[off + 3] & 0xF0) == 0xE0)
            {
                _nonVideo.Remove(pid);
                if (!_video.TryGetValue(pid, out var s))
                {
                    _video[pid] = s = new Scanner();
                }

                s.Reset();
            }
            else
            {
                _video.Remove(pid);
                _nonVideo.Add(pid);
            }
        }

        if (_video.TryGetValue(pid, out var scanner))
        {
            Patched += scanner.Scan(p, off, end - off);
        }
    }

    /// <summary>Byte-wise Annex-B scanner; state survives across calls.</summary>
    private sealed class Scanner
    {
        private int _zeros;
        private int _phase; // 0 scan, 1 nal header, 2 profile_idc, 3 constraint byte

        public void Reset()
        {
            _zeros = 0;
            _phase = 0;
        }

        public int Scan(byte[] b, int off, int count)
        {
            int n = 0;
            int end = off + count;
            for (int i = off; i < end; i++)
            {
                byte v = b[i];
                switch (_phase)
                {
                    case 1:
                        // SPS: forbidden_zero_bit 0, nal_ref_idc != 0, nal_unit_type 7 (0x27/0x47/0x67)
                        if ((v & 0x9F) == 0x07 && (v & 0x60) != 0)
                        {
                            _phase = 2;
                            continue;
                        }

                        _phase = 0;
                        break; // re-examine v as a normal byte
                    case 2:
                        _phase = 3;
                        continue;
                    case 3:
                        if ((v & 0x0C) != 0)
                        {
                            b[i] = (byte)(v & ~0x0C);
                            n++;
                        }

                        _phase = 0;
                        _zeros = 0;
                        continue;
                }

                if (v == 0)
                {
                    _zeros++;
                }
                else
                {
                    if (v == 1 && _zeros >= 2)
                    {
                        _phase = 1;
                    }

                    _zeros = 0;
                }
            }

            return n;
        }
    }
}
