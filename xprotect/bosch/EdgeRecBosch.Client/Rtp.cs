using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace EdgeRecBosch.Client
{
    /// <summary>An RTP packet's fields; the payload stays in the packet's buffer.</summary>
    internal sealed class RtpPacket
    {
        private RtpPacket(byte[] data)
        {
            Data = data;
        }

        public byte[] Data { get; }

        public bool Marker { get; private set; }

        public int PayloadType { get; private set; }

        public ushort Sequence { get; private set; }

        public uint Timestamp { get; private set; }

        public int PayloadOffset { get; private set; }

        public int PayloadLength { get; private set; }

        /// <summary>ONVIF replay header extension (0xABAC): the frame's wall-clock time, from SD card playback.</summary>
        public DateTime? ReplayUtc { get; private set; }

        /// <summary>ONVIF replay: C bit, the access unit is a clean point (keyframe).</summary>
        public bool CleanPoint { get; private set; }

        /// <summary>ONVIF replay: D bit, a gap in the recording before this packet.</summary>
        public bool Discontinuity { get; private set; }

        /// <summary>ONVIF replay: the low byte of the CSeq of the PLAY request this packet answers (tells a seek's data from
        /// data the camera had already queued).</summary>
        public byte? ReplayCSeq { get; private set; }

        public static RtpPacket? Parse(byte[] d)
        {
            if (d.Length < 12 || (d[0] >> 6) != 2) return null;
            var p = new RtpPacket(d)
            {
                Marker = (d[1] & 0x80) != 0,
                PayloadType = d[1] & 0x7f,
                Sequence = (ushort)((d[2] << 8) | d[3]),
                Timestamp = (uint)((d[4] << 24) | (d[5] << 16) | (d[6] << 8) | d[7]),
            };
            int offset = 12 + 4 * (d[0] & 0x0f);
            if ((d[0] & 0x10) != 0)
            {
                if (offset + 4 > d.Length) return null;
                int profile = (d[offset] << 8) | d[offset + 1];
                int words = (d[offset + 2] << 8) | d[offset + 3];
                if (profile == 0xABAC && words >= 3 && offset + 16 <= d.Length)
                {
                    uint seconds = ReadUInt32(d, offset + 4);
                    uint fraction = ReadUInt32(d, offset + 8);
                    p.ReplayUtc = Ntp.ToUtc(seconds, fraction);
                    byte flags = d[offset + 12];
                    p.CleanPoint = (flags & 0x80) != 0;
                    p.Discontinuity = (flags & 0x20) != 0;
                    p.ReplayCSeq = d[offset + 13];
                }

                offset += 4 + 4 * words;
            }

            int end = d.Length;
            if ((d[0] & 0x20) != 0 && end > offset) end -= d[end - 1];
            if (offset > end) return null;
            p.PayloadOffset = offset;
            p.PayloadLength = end - offset;
            return p;
        }

        internal static uint ReadUInt32(byte[] d, int i) => (uint)((d[i] << 24) | (d[i + 1] << 16) | (d[i + 2] << 8) | d[i + 3]);
    }

    internal static class Ntp
    {
        private static readonly DateTime Epoch = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public static DateTime ToUtc(uint seconds, uint fraction) =>
            Epoch.AddTicks((long)seconds * TimeSpan.TicksPerSecond + (long)(fraction * (double)TimeSpan.TicksPerSecond / 4294967296.0));
    }

    /// <summary>
    /// Maps an RTP clock to wall-clock time for live streams: from RTCP sender reports once one arrives, until then
    /// from the arrival time of the first packet.
    /// </summary>
    internal sealed class RtpClock
    {
        private readonly int _rate;
        private bool _haveReport;
        private DateTime _baseUtc;
        private uint _lastRtp;

        /// <summary>Where _lastRtp is, in RTP ticks after the time base (unwrapped, so streams can run for days).</summary>
        private long _position;
        private bool _started;

        public RtpClock(int rate)
        {
            _rate = rate;
        }

        public bool FromSenderReport => _haveReport;

        /// <summary>An RTCP compound packet from the stream's RTCP channel.</summary>
        public void OnRtcp(byte[] d)
        {
            int i = 0;
            while (i + 8 <= d.Length)
            {
                int pt = d[i + 1];
                int len = ((d[i + 2] << 8) | d[i + 3]) * 4 + 4;
                if (pt == 200 && i + 20 <= d.Length)
                {
                    _baseUtc = Ntp.ToUtc(RtpPacket.ReadUInt32(d, i + 8), RtpPacket.ReadUInt32(d, i + 12));
                    uint reportRtp = RtpPacket.ReadUInt32(d, i + 16);
                    if (!_started) _lastRtp = reportRtp;
                    _position = unchecked((int)(_lastRtp - reportRtp));
                    _haveReport = true;
                    _started = true;
                }

                i += len;
            }
        }

        public DateTime ToUtc(uint rtp)
        {
            if (!_started)
            {
                _started = true;
                _baseUtc = DateTime.UtcNow;
                _lastRtp = rtp;
                _position = 0;
            }

            _position += unchecked((int)(rtp - _lastRtp));
            _lastRtp = rtp;
            return _baseUtc.AddTicks(_position * TimeSpan.TicksPerSecond / _rate);
        }
    }

    /// <summary>What a session description says about one media stream.</summary>
    internal sealed class SdpMedia
    {
        public string Kind { get; set; } = string.Empty;

        public string Control { get; set; } = string.Empty;

        public Dictionary<int, string> Encodings { get; } = new Dictionary<int, string>();

        public Dictionary<int, Dictionary<string, string>> Formats { get; } = new Dictionary<int, Dictionary<string, string>>();

        public int ClockRate { get; set; } = 90000;

        /// <summary>The media streams of a session description; sessionControl is the URL for aggregate requests (PLAY).</summary>
        public static List<SdpMedia> Parse(string sdp, string baseUrl, out string sessionControl)
        {
            var list = new List<SdpMedia>();
            SdpMedia? m = null;
            sessionControl = baseUrl;
            foreach (string raw in sdp.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.StartsWith("m=", StringComparison.Ordinal))
                {
                    m = new SdpMedia { Kind = line.Substring(2).Split(' ')[0] };
                    list.Add(m);
                }
                else if (line.StartsWith("a=control:", StringComparison.Ordinal))
                {
                    string c = line.Substring(10).Trim();
                    if (m == null)
                    {
                        if (c != "*") sessionControl = Absolute(c, baseUrl);
                    }
                    else
                    {
                        m.Control = Absolute(c, sessionControl);
                    }
                }
                else if (m != null && line.StartsWith("a=rtpmap:", StringComparison.Ordinal))
                {
                    string[] parts = line.Substring(9).Split(new[] { ' ' }, 2);
                    if (parts.Length == 2 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pt))
                    {
                        string[] enc = parts[1].Split('/');
                        m.Encodings[pt] = enc[0];
                        if (enc.Length > 1 && int.TryParse(enc[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int rate) && rate > 0) m.ClockRate = rate;
                    }
                }
                else if (m != null && line.StartsWith("a=fmtp:", StringComparison.Ordinal))
                {
                    string[] parts = line.Substring(7).Split(new[] { ' ' }, 2);
                    if (parts.Length == 2 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pt))
                    {
                        var f = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (string kv in parts[1].Split(';'))
                        {
                            int eq = kv.IndexOf('=');
                            if (eq > 0) f[kv.Substring(0, eq).Trim()] = kv.Substring(eq + 1).Trim();
                        }

                        m.Formats[pt] = f;
                    }
                }
            }

            foreach (SdpMedia media in list)
            {
                if (media.Control.Length == 0) media.Control = sessionControl;
            }

            return list;
        }

        private static string Absolute(string control, string baseUrl)
        {
            if (control.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase)) return control;
            return baseUrl.TrimEnd('/') + "/" + control;
        }
    }

    public enum VideoCodec
    {
        Unknown = 0,
        H264 = 1,
        H265 = 2,
    }

    public enum MediaKind
    {
        Video,
        Metadata,
    }

    /// <summary>One video access unit (Annex B, start codes) or one metadata document.</summary>
    public sealed class MediaFrame
    {
        public MediaKind Kind { get; set; }

        public VideoCodec Codec { get; set; }

        public bool IsKey { get; set; }

        /// <summary>Capture time, UTC.</summary>
        public DateTime Utc { get; set; }

        /// <summary>SD card playback: the camera marked a gap in the recording before this frame.</summary>
        public bool AfterGap { get; set; }

        public byte[] Data { get; set; } = Array.Empty<byte>();

        public string Text => Encoding.UTF8.GetString(Data);
    }

    /// <summary>Builds H.264 / H.265 access units in Annex B form from RTP (RFC 6184, RFC 7798).</summary>
    internal sealed class VideoDepacketizer
    {
        private static readonly byte[] StartCode = { 0, 0, 0, 1 };
        private readonly VideoCodec _codec;
        private readonly List<byte[]> _sdpParameterSets = new List<byte[]>();
        private readonly MemoryStream _au = new MemoryStream();
        private readonly MemoryStream _fu = new MemoryStream();
        private readonly Dictionary<int, byte[]> _parameterSets = new Dictionary<int, byte[]>();
        private bool _hasData;
        private bool _key;
        private bool _hasParameterSets;
        private uint _timestamp;
        private DateTime? _replayUtc;
        private bool _gap;
        private bool _fuBroken;
        private ushort? _lastSequence;

        public VideoDepacketizer(VideoCodec codec, IDictionary<string, string>? fmtp)
        {
            _codec = codec;
            if (fmtp == null) return;
            if (codec == VideoCodec.H264 && fmtp.TryGetValue("sprop-parameter-sets", out string? sets))
            {
                foreach (string s in sets.Split(',')) AddSdpSet(s);
            }
            else if (codec == VideoCodec.H265)
            {
                foreach (string key in new[] { "sprop-vps", "sprop-sps", "sprop-pps" })
                {
                    if (fmtp.TryGetValue(key, out string? v)) foreach (string s in v.Split(',')) AddSdpSet(s);
                }
            }
        }

        public VideoCodec Codec => _codec;

        /// <summary>Adds a packet; returns the previous access unit when this packet starts a new one (or ends its own).</summary>
        public MediaFrame? Add(RtpPacket p, Func<uint, DateTime> clock)
        {
            MediaFrame? done = null;
            if (_hasData && p.Timestamp != _timestamp) done = Finish(clock);
            if (_lastSequence.HasValue && (ushort)(_lastSequence.Value + 1) != p.Sequence) _fuBroken = true; // lost packet
            _lastSequence = p.Sequence;
            if (!_hasData)
            {
                _timestamp = p.Timestamp;
                _replayUtc = p.ReplayUtc;
                _gap = p.Discontinuity;
            }

            if (_codec == VideoCodec.H264) AddH264(p.Data, p.PayloadOffset, p.PayloadLength);
            else AddH265(p.Data, p.PayloadOffset, p.PayloadLength);
            if (p.Marker && _hasData) done = done ?? Finish(clock);
            return done;
        }

        private MediaFrame? Finish(Func<uint, DateTime> clock)
        {
            byte[] body = _au.ToArray();
            bool key = _key;
            bool hadParams = _hasParameterSets;
            _au.SetLength(0);
            _hasData = false;
            _key = false;
            _hasParameterSets = false;
            if (body.Length == 0) return null;
            byte[] data = body;
            if (key && !hadParams)
            {
                // Decoders need the parameter sets in front of a keyframe; take the latest in-band ones, else the SDP's.
                var ms = new MemoryStream();
                IEnumerable<byte[]> sets = _parameterSets.Count > 0 ? (IEnumerable<byte[]>)SortedSets() : _sdpParameterSets;
                foreach (byte[] nal in sets)
                {
                    ms.Write(StartCode, 0, 4);
                    ms.Write(nal, 0, nal.Length);
                }

                ms.Write(body, 0, body.Length);
                data = ms.ToArray();
            }

            return new MediaFrame
            {
                Kind = MediaKind.Video,
                Codec = _codec,
                IsKey = key,
                Utc = _replayUtc ?? clock(_timestamp),
                AfterGap = _gap,
                Data = data,
            };
        }

        private IEnumerable<byte[]> SortedSets()
        {
            var keys = new List<int>(_parameterSets.Keys);
            keys.Sort();
            foreach (int k in keys) yield return _parameterSets[k];
        }

        private void AddH264(byte[] d, int o, int n)
        {
            if (n < 1) return;
            int type = d[o] & 0x1f;
            if (type >= 1 && type <= 23)
            {
                Nal(d, o, n, type);
            }
            else if (type == 24)
            {
                // STAP-A: 16-bit size + NAL, repeated
                int i = o + 1, end = o + n;
                while (i + 2 <= end)
                {
                    int size = (d[i] << 8) | d[i + 1];
                    i += 2;
                    if (size == 0 || i + size > end) break;
                    Nal(d, i, size, d[i] & 0x1f);
                    i += size;
                }
            }
            else if (type == 28 && n >= 2)
            {
                // FU-A: indicator, header (S E R type), fragment
                byte fuHeader = d[o + 1];
                bool start = (fuHeader & 0x80) != 0, end = (fuHeader & 0x40) != 0;
                int nalType = fuHeader & 0x1f;
                if (start)
                {
                    _fu.SetLength(0);
                    _fu.WriteByte((byte)((d[o] & 0xe0) | nalType));
                    _fuBroken = false;
                }
                else if (_fu.Length == 0)
                {
                    return;
                }

                _fu.Write(d, o + 2, n - 2);
                if (end)
                {
                    if (!_fuBroken)
                    {
                        byte[] nal = _fu.ToArray();
                        Nal(nal, 0, nal.Length, nalType);
                    }

                    _fu.SetLength(0);
                }
            }
        }

        private void AddH265(byte[] d, int o, int n)
        {
            if (n < 2) return;
            int type = (d[o] >> 1) & 0x3f;
            if (type < 48)
            {
                Nal(d, o, n, type);
            }
            else if (type == 48)
            {
                // Aggregation packet: 2-byte payload header, then 16-bit size + NAL units
                int i = o + 2, end = o + n;
                while (i + 2 <= end)
                {
                    int size = (d[i] << 8) | d[i + 1];
                    i += 2;
                    if (size < 2 || i + size > end) break;
                    Nal(d, i, size, (d[i] >> 1) & 0x3f);
                    i += size;
                }
            }
            else if (type == 49 && n >= 3)
            {
                // Fragmentation unit: 2-byte payload header, FU header (S E type), fragment
                byte fuHeader = d[o + 2];
                bool start = (fuHeader & 0x80) != 0, end = (fuHeader & 0x40) != 0;
                int nalType = fuHeader & 0x3f;
                if (start)
                {
                    _fu.SetLength(0);
                    _fu.WriteByte((byte)((d[o] & 0x81) | (nalType << 1)));
                    _fu.WriteByte(d[o + 1]);
                    _fuBroken = false;
                }
                else if (_fu.Length == 0)
                {
                    return;
                }

                _fu.Write(d, o + 3, n - 3);
                if (end)
                {
                    if (!_fuBroken)
                    {
                        byte[] nal = _fu.ToArray();
                        Nal(nal, 0, nal.Length, nalType);
                    }

                    _fu.SetLength(0);
                }
            }
        }

        private void Nal(byte[] d, int o, int n, int type)
        {
            if (n <= 0) return;
            bool parameterSet, key;
            if (_codec == VideoCodec.H264)
            {
                parameterSet = type == 7 || type == 8;
                key = type == 5;
            }
            else
            {
                parameterSet = type >= 32 && type <= 34;
                key = type >= 16 && type <= 21;
            }

            if (parameterSet)
            {
                byte[] copy = new byte[n];
                Buffer.BlockCopy(d, o, copy, 0, n);
                _parameterSets[type] = copy;
                _hasParameterSets = true;
            }

            if (key) _key = true;
            _au.Write(StartCode, 0, 4);
            _au.Write(d, o, n);
            _hasData = true;
        }

        private void AddSdpSet(string base64)
        {
            try
            {
                byte[] nal = Convert.FromBase64String(base64.Trim());
                if (nal.Length > 0) _sdpParameterSets.Add(nal);
            }
            catch (FormatException)
            {
                // ignore a malformed parameter set
            }
        }
    }

    /// <summary>ONVIF metadata over RTP: one XML document per marker bit.</summary>
    internal sealed class MetadataDepacketizer
    {
        private readonly MemoryStream _doc = new MemoryStream();
        private uint _timestamp;
        private DateTime? _replayUtc;

        public MediaFrame? Add(RtpPacket p, Func<uint, DateTime> clock)
        {
            if (_doc.Length == 0)
            {
                _timestamp = p.Timestamp;
                _replayUtc = p.ReplayUtc;
            }

            _doc.Write(p.Data, p.PayloadOffset, p.PayloadLength);
            if (!p.Marker) return null;
            byte[] data = _doc.ToArray();
            _doc.SetLength(0);
            return data.Length == 0 ? null : new MediaFrame { Kind = MediaKind.Metadata, Utc = _replayUtc ?? clock(_timestamp), Data = data };
        }
    }
}
