using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace EdgeRecBosch.Client
{
    /// <summary>
    /// Live video and metadata, or SD card playback, from a Bosch camera through its HTTPS port. Frames come out in the
    /// order the camera sends them; Next blocks until one is complete.
    /// </summary>
    public sealed class MediaReader : IDisposable
    {
        private const int VideoChannel = 0;
        private const int MetadataChannel = 2;
        private static readonly TimeSpan KeepAliveEvery = TimeSpan.FromSeconds(20);

        private readonly RtspTunnel _tunnel;
        private readonly Dictionary<int, VideoDepacketizer> _video = new Dictionary<int, VideoDepacketizer>();
        private readonly Queue<MediaFrame> _ready = new Queue<MediaFrame>();
        private readonly Dictionary<int, bool> _staleByPayload = new Dictionary<int, bool>();
        private readonly Timer _keepAlive;
        private MetadataDepacketizer _metadata = new MetadataDepacketizer();
        private string? _sessionControl;
        private byte? _playCSeq;
        private int _traceBudget = 20;

        /// <summary>Diagnostics: called with a line per video packet (the first ones of a session and after each seek).</summary>
        public static Action<string>? PacketTrace { get; set; }
        private SdpMedia? _videoMedia;
        private RtpClock? _videoClock;
        private RtpClock _metadataClock = new RtpClock(90000);

        private MediaReader(RtspTunnel tunnel)
        {
            _tunnel = tunnel;
            _keepAlive = new Timer(_ => KeepAlive(), null, KeepAliveEvery, KeepAliveEvery);
        }

        /// <summary>The codec the camera said it would send (the first video encoding in its session description).</summary>
        public VideoCodec Codec { get; private set; }

        /// <summary>
        /// Added to the playback start time asked for (diagnostics; normally zero). Bosch firmware 9.80 reads the ONVIF
        /// replay Range as true UTC for recordings made under its current time zone setting, but recordings made under an
        /// earlier setting come out shifted by the difference (old clips needed +1 h after the zone was set to UTC+1).
        /// </summary>
        public TimeSpan ReplayShift { get; set; }

        public static MediaReader OpenLive(BoschLogin login, string streamPath, bool video, bool metadata, TimeSpan timeout) =>
            Open(login, streamPath, video, metadata, timeout, replayFromUtc: null, reverse: false, replayShift: TimeSpan.Zero);

        /// <summary>SD card playback from fromUtc on (backwards when reverse), as fast as the reader takes the frames.</summary>
        public static MediaReader OpenReplay(BoschLogin login, string replayPath, DateTime fromUtc, bool video, bool metadata, TimeSpan timeout,
            TimeSpan replayShift, bool reverse = false) =>
            Open(login, replayPath, video, metadata, timeout, fromUtc, reverse, replayShift);

        /// <summary>
        /// SD card playback: moves the open session to a new time (a new PLAY on the same session), which is much
        /// quicker than opening another session (the camera takes seconds to set up a recording session). Frames the
        /// camera had already sent from the old position are dropped.
        /// </summary>
        public void Seek(DateTime fromUtc, bool reverse = false)
        {
            if (_sessionControl == null) throw new InvalidOperationException("not an SD card playback session");
            var play = new Dictionary<string, string>
            {
                ["Range"] = "clock=" + (fromUtc + ReplayShift).ToString("yyyyMMdd'T'HHmmss.fff'Z'", CultureInfo.InvariantCulture) + "-",
                ["Require"] = "onvif-replay",
                ["Rate-Control"] = "no",
            };
            if (reverse) play["Scale"] = "-1.0";
            RtspResponse p = _tunnel.Request("PLAY", _sessionControl, play);
            if (p.Status != 200) throw new RtspException("PLAY: " + p.StatusLine);

            // The camera answers at once but first sends what it had queued from the old position; every playback
            // packet names the PLAY it answers (ONVIF replay header), so older ones are dropped as they arrive.
            _playCSeq = (byte)p.CSeq;
            _ready.Clear();
            _traceBudget = 40;
            foreach (int pt in _video.Keys.ToList())
            {
                VideoDepacketizer old = _video[pt];
                _videoMedia!.Formats.TryGetValue(pt, out Dictionary<string, string>? fmtp);
                _video[pt] = new VideoDepacketizer(old.Codec, fmtp);
            }

            _metadata = new MetadataDepacketizer();
        }

        /// <summary>The next complete frame or metadata document; null when the camera ends the stream.</summary>
        public MediaFrame? Next()
        {
            while (_ready.Count == 0)
            {
                InterleavedPacket? packet = _tunnel.ReadPacket();
                if (packet == null) return null;
                Handle(packet);
            }

            return _ready.Dequeue();
        }

        public void Dispose()
        {
            _keepAlive.Dispose();
            _tunnel.Dispose();
        }

        private static MediaReader Open(BoschLogin login, string path, bool video, bool metadata, TimeSpan timeout, DateTime? replayFromUtc, bool reverse, TimeSpan replayShift)
        {
            RtspTunnel tunnel = RtspTunnel.Open(login, path, timeout);
            var reader = new MediaReader(tunnel) { ReplayShift = replayShift };
            try
            {
                bool replay = replayFromUtc.HasValue;
                var describe = new Dictionary<string, string> { ["Accept"] = "application/sdp" };
                if (replay) describe["Require"] = "onvif-replay";
                RtspResponse d = tunnel.Request("DESCRIBE", null, describe);
                if (d.Status != 200) throw new RtspException("DESCRIBE: " + d.StatusLine);
                string baseUrl = d.Header("Content-Base") ?? tunnel.Url;
                List<SdpMedia> media = SdpMedia.Parse(d.Body, baseUrl, out string sessionControl);

                if (video)
                {
                    SdpMedia? v = media.FirstOrDefault(m => m.Kind == "video") ?? throw new RtspException("the camera offers no video on " + path);
                    reader._videoMedia = v;
                    reader._videoClock = new RtpClock(v.ClockRate);
                    reader.Codec = v.Encodings.Count > 0 ? ToCodec(v.Encodings.First().Value) : VideoCodec.Unknown;
                    Setup(tunnel, v, VideoChannel, replay);
                }

                if (metadata)
                {
                    SdpMedia? m = media.FirstOrDefault(x => x.Kind == "application" && x.Encodings.Values.Any(e => e.IndexOf("metadata", StringComparison.OrdinalIgnoreCase) >= 0));
                    if (m != null)
                    {
                        reader._metadataClock = new RtpClock(m.ClockRate);
                        Setup(tunnel, m, MetadataChannel, replay);
                    }
                    else if (!video)
                    {
                        throw new RtspException("the camera offers no metadata on " + path);
                    }
                }

                var play = new Dictionary<string, string>();
                if (replay)
                {
                    DateTime at = replayFromUtc!.Value + replayShift;
                    play["Range"] = "clock=" + at.ToString("yyyyMMdd'T'HHmmss.fff'Z'", CultureInfo.InvariantCulture) + "-";
                    play["Require"] = "onvif-replay";
                    play["Rate-Control"] = "no";
                    if (reverse) play["Scale"] = "-1.0";
                }
                else
                {
                    play["Range"] = "npt=0.000-";
                }

                RtspResponse p = tunnel.Request("PLAY", sessionControl, play);
                if (p.Status != 200) throw new RtspException("PLAY: " + p.StatusLine);
                if (replay)
                {
                    reader._sessionControl = sessionControl;
                    reader._playCSeq = (byte)p.CSeq;
                }

                return reader;
            }
            catch
            {
                reader.Dispose();
                throw;
            }
        }

        private static void Setup(RtspTunnel tunnel, SdpMedia media, int channel, bool replay)
        {
            var h = new Dictionary<string, string>
            {
                ["Transport"] = "RTP/AVP/TCP;unicast;interleaved=" + channel + "-" + (channel + 1),
            };
            if (replay) h["Require"] = "onvif-replay";
            RtspResponse r = tunnel.Request("SETUP", media.Control, h);
            if (r.Status != 200) throw new RtspException("SETUP " + media.Kind + ": " + r.StatusLine);
        }

        private static VideoCodec ToCodec(string encoding)
        {
            switch (encoding.ToUpperInvariant())
            {
                case "H264":
                    return VideoCodec.H264;
                case "H265":
                case "HEVC":
                    return VideoCodec.H265;
                default:
                    return VideoCodec.Unknown;
            }
        }

        private void Handle(InterleavedPacket packet)
        {
            switch (packet.Channel)
            {
                case VideoChannel:
                    HandleVideo(packet.Data);
                    break;
                case VideoChannel + 1:
                    _videoClock?.OnRtcp(packet.Data);
                    break;
                case MetadataChannel:
                    RtpPacket? m = RtpPacket.Parse(packet.Data);
                    if (m == null || Stale(m)) return;
                    MediaFrame? doc = _metadata.Add(m, _metadataClock.ToUtc);
                    if (doc != null) _ready.Enqueue(WholeMs(doc));
                    break;
                case MetadataChannel + 1:
                    _metadataClock.OnRtcp(packet.Data);
                    break;
            }
        }

        private void HandleVideo(byte[] data)
        {
            RtpPacket? p = RtpPacket.Parse(data);
            if (p == null || _videoMedia == null || _videoClock == null) return;
            bool stale = Stale(p);
            if (PacketTrace != null && _traceBudget > 0 && p.ReplayUtc.HasValue)
            {
                _traceBudget--;
                PacketTrace($"v seq {p.Sequence} frame {p.ReplayUtc.Value:HH:mm:ss.fff} cseq {p.ReplayCSeq} C{(p.CleanPoint ? 1 : 0)} D{(p.Discontinuity ? 1 : 0)} play {_playCSeq}{(stale ? " STALE" : string.Empty)}");
            }

            if (stale) return;
            if (!_video.TryGetValue(p.PayloadType, out VideoDepacketizer? dp))
            {
                VideoCodec codec = _videoMedia.Encodings.TryGetValue(p.PayloadType, out string? enc) ? ToCodec(enc) : VideoCodec.Unknown;
                if (codec == VideoCodec.Unknown) return;
                _videoMedia.Formats.TryGetValue(p.PayloadType, out Dictionary<string, string>? fmtp);
                dp = new VideoDepacketizer(codec, fmtp);
                _video[p.PayloadType] = dp;
                Codec = codec;
            }

            MediaFrame? frame = dp.Add(p, _videoClock.ToUtc);
            if (frame != null) _ready.Enqueue(WholeMs(frame));
        }

        /// <summary>
        /// Frame times in whole milliseconds, as XProtect keeps them. Otherwise XProtect's "the group after the one that
        /// starts at T" (T cut to the millisecond) would find the same group again.
        /// </summary>
        private static MediaFrame WholeMs(MediaFrame f)
        {
            f.Utc = new DateTime(f.Utc.Ticks - (f.Utc.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
            return f;
        }

        /// <summary>
        /// A playback packet sent for an earlier PLAY (before the last seek). The camera puts the replay header (with the
        /// PLAY's CSeq) only on the first packet of each frame, so the rest of the frame follows that packet's verdict.
        /// Video and metadata are told apart by payload type.
        /// </summary>
        private bool Stale(RtpPacket p)
        {
            if (!_playCSeq.HasValue) return false;
            if (p.ReplayCSeq.HasValue) _staleByPayload[p.PayloadType] = p.ReplayCSeq.Value != _playCSeq.Value;
            return _staleByPayload.TryGetValue(p.PayloadType, out bool stale) && stale;
        }

        private void KeepAlive()
        {
            try
            {
                _tunnel.Send("GET_PARAMETER");
            }
            catch (Exception)
            {
                // the reader sees the closed stream
            }
        }
    }
}
