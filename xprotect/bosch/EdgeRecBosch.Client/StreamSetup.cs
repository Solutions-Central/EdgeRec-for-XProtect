using System;
using System.Collections.Generic;
using System.Linq;

namespace EdgeRecBosch.Client
{
    /// <summary>What is wanted for one stream; null keeps the camera's value.</summary>
    public sealed class StreamChoice
    {
        /// <summary>"best", "h265" or "h264".</summary>
        public string? Codec { get; set; }

        public Resolution? Resolution { get; set; }

        public double? FrameRate { get; set; }

        /// <summary>Frames between keyframes; when null and FrameRate is set, 2 seconds' worth.</summary>
        public int? GovLength { get; set; }

        public int? BitrateKbps { get; set; }

        public double? Quality { get; set; }

        /// <summary>Bosch bitrate optimization: 0 off, 1 best quality ... 5 lowest bitrate.</summary>
        public int? Optimization { get; set; }

        /// <summary>Main stream: average bitrate in kbit/s over an hour; 0 = variable bitrate (only the limit applies).</summary>
        public int? AverageKbps { get; set; }
    }

    /// <summary>
    /// The camera's encoder streams as EdgeRec uses them (ONVIF Media2 video encoder configurations): the main stream,
    /// which the SD card records and full-size live views show, and the small live stream for small views. A stream
    /// EdgeRec has set up carries EdgeRec's name; one that does not is set to EdgeRec's defaults once (the same as
    /// EdgeRec Axis: best codec, 15 fps and 2 s keyframe spacing to record; H.264 below 1 MP at 10 fps for small views).
    /// After that, XProtect's stream settings decide.
    /// </summary>
    public sealed partial class BoschCamera
    {
        public const string RecordingStreamName = "EdgeRec Recording";
        public const string LiveStreamName = "EdgeRec Live";

        /// <summary>Codecs EdgeRec plays, best first (ONVIF encoding names).</summary>
        private static readonly string[] Playable = { "H265", "H264" };

        private const int CoderMode = 0x0a9c;           // CONF_CODER_VIDEO_OPERATION_MODE (num = coder)
        private const int CoderModeOptions = 0x0ca3;    // CONF_CODER_VIDEO_OPERATION_MODE_OPTIONS (num 0 = global)
        private const int CoderModeH265NoB = 0x103;     // "h_265 without B-Frames"
        private const int CurrentH264Presets = 0x0ad4;  // CONF_VIDEO_H264_ENC_CURRENT_PROFILE: preset per stream
        private const int AvcGopStructure = 0x0a94;     // CONF_MPEG4_AVC_GOP_STRUCTURE (num = preset): 0 = IP
        private const int GopStructureIp = 0;
        private bool? _h265WithoutBFrames;

        public EncoderConfig? MainEncoder { get; private set; }

        public EncoderConfig? SubEncoder { get; private set; }

        public IReadOnlyList<EncoderOption> MainOptions { get; private set; } = Array.Empty<EncoderOption>();

        public IReadOnlyList<EncoderOption> SubOptions { get; private set; } = Array.Empty<EncoderOption>();

        /// <summary>The small live stream is a stream of its own (cameras with one profile have none).</summary>
        public bool HasSubStream => Main != null && Sub != null && Sub.EncoderToken != Main.EncoderToken;

        public void ReadEncoders()
        {
            IReadOnlyList<EncoderConfig> all = Onvif.GetVideoEncoderConfigurations();
            MainEncoder = all.FirstOrDefault(c => c.Token == Main?.EncoderToken);
            SubEncoder = HasSubStream ? all.FirstOrDefault(c => c.Token == Sub?.EncoderToken) : null;
            MainOptions = MainEncoder == null ? Array.Empty<EncoderOption>() : Onvif.GetVideoEncoderConfigurationOptions(MainEncoder.Token);
            SubOptions = SubEncoder == null ? Array.Empty<EncoderOption>() : Onvif.GetVideoEncoderConfigurationOptions(SubEncoder.Token);
        }

        /// <summary>
        /// The codecs a stream offers that EdgeRec plays, best first ("H265", "H264"). Either is kept free of B-frames
        /// (XProtect shows only the I- and P-frames of a stream with B-frames: a third of them with Bosch's IBBP).
        /// </summary>
        public IReadOnlyList<string> Codecs(bool main) =>
            Playable.Where(c => (main ? MainOptions : SubOptions).Any(o => Same(o.Encoding, c))).ToList();

        /// <summary>The camera offers H.265 without B-frames (CONF_CODER_VIDEO_OPERATION_MODE_OPTIONS lists 0x103).</summary>
        public bool H265WithoutBFrames
        {
            get
            {
                if (_h265WithoutBFrames == null)
                {
                    byte[]? options = RcpReadBytes(CoderModeOptions, 0);
                    _h265WithoutBFrames = options != null && Dwords(options).Contains(CoderModeH265NoB);
                }

                return _h265WithoutBFrames.Value;
            }
        }

        /// <summary>The small stream's automatic size: the largest in the main stream's shape below 1 MP (as EdgeRec Axis picks).</summary>
        public Resolution? AutoSubResolution()
        {
            EncoderOption? opt = SubOptions.FirstOrDefault(o => Same(o.Encoding, "H264")) ?? SubOptions.FirstOrDefault();
            if (opt == null || opt.Resolutions.Count == 0) return null;
            Resolution main = MainEncoder?.Resolution ?? default;
            double aspect = main.Height > 0 ? (double)main.Width / main.Height : 0;
            IEnumerable<Resolution> small = opt.Resolutions.Where(r => r.Pixels < 1_000_000);
            Resolution? same = small.Where(r => aspect > 0 && Math.Abs((double)r.Width / r.Height - aspect) < 0.02).OrderByDescending(r => r.Pixels).Cast<Resolution?>().FirstOrDefault();
            return same ?? small.OrderByDescending(r => r.Pixels).Cast<Resolution?>().FirstOrDefault();
        }

        /// <summary>
        /// Sets every stream EdgeRec has not set up yet to EdgeRec's defaults, and keeps B-frames off every stream
        /// EdgeRec uses (also ones set up before, or changed on the camera since). Returns what changed.
        /// </summary>
        public List<string> ApplyEdgeRecDefaults()
        {
            ReadEncoders();
            var changes = new List<string>();
            if (MainEncoder != null && MainEncoder.Name != RecordingStreamName)
                changes.AddRange(ApplyStream(true, new StreamChoice { Codec = "best", FrameRate = 15 }));
            if (SubEncoder != null && SubEncoder.Name != LiveStreamName)
                changes.AddRange(ApplyStream(false, new StreamChoice { Codec = "h264", Resolution = AutoSubResolution(), FrameRate = 10 }));
            foreach (bool main in new[] { true, false })
            {
                EncoderConfig? e = main ? MainEncoder : SubEncoder;
                if (e == null || !NoBFrames(e.Token)) continue;

                // The GOP structure takes effect when the encoder starts: restart it with a codec change and back.
                RestartEncoder(main);
                changes.Add((main ? "recording" : "small live") + " stream without B-frames (encoder restarted)");
            }

            return changes;
        }

        /// <summary>
        /// Restarts a stream's encoder (a codec change and back, with recording paused: Bosch changes codecs only with
        /// recording off) so that a new GOP structure takes effect. Live viewers of the stream reconnect.
        /// </summary>
        private void RestartEncoder(bool main)
        {
            EncoderConfig current = (main ? MainEncoder : SubEncoder) ?? throw new InvalidOperationException("no such stream");
            string? other = Codecs(main).FirstOrDefault(c => !Same(c, current.Encoding));
            if (other == null) return; // one codec only: the setting waits for the next codec change or camera restart
            EncoderOption? opt = (main ? MainOptions : SubOptions).FirstOrDefault(o => Same(o.Encoding, other));
            EncoderConfig away = current.Clone();
            away.Encoding = other;
            if (opt != null && opt.Profiles.Count > 0 && !opt.Profiles.Contains(away.Profile)) away.Profile = opt.Profiles[0];
            bool pause = RecordingOn() == true;
            if (pause) SetRecordingOn(false);
            try
            {
                Onvif.SetVideoEncoderConfiguration(away);
                Onvif.SetVideoEncoderConfiguration(current);
            }
            finally
            {
                if (pause) SetRecordingOn(true);
            }
        }

        /// <summary>
        /// Sets the GOP structure of the encoder preset a stream runs to IP (no B-frames), as Bosch keeps it per preset
        /// (CONF_MPEG4_AVC_GOP_STRUCTURE; the stream's preset from CONF_VIDEO_H264_ENC_CURRENT_PROFILE). It applies to
        /// H.265 as well (FLEXIDOME 5100i, firmware 9.80), but only from the next encoder start. True if it changed.
        /// Bosch's encoder configuration tokens end in the stream number (EncCfg_L1S4 = stream 4).
        /// </summary>
        private bool NoBFrames(string encoderToken)
        {
            if (!(PresetNumFor(encoderToken) is int preset)) return false;
            if (RcpReadInt(AvcGopStructure, "T_OCTET", preset) is int gop && gop != GopStructureIp)
            {
                RcpWrite(AvcGopStructure, "T_OCTET", GopStructureIp.ToString(System.Globalization.CultureInfo.InvariantCulture), preset);
                return true;
            }

            return false;
        }

        /// <summary>
        /// The encoder preset a stream runs, as per-coder presets are addressed (coder &lt;&lt; 8 | preset; the camera
        /// reports per-coder presets in CONF_CODER_SPECIFIC_ENC_PROFILES), from CONF_VIDEO_H264_ENC_CURRENT_PROFILE.
        /// </summary>
        private int? PresetNumFor(string encoderToken)
        {
            if (!(StreamNumber(encoderToken) is int stream)) return null;
            byte[]? presets = RcpReadBytes(CurrentH264Presets, 1);
            List<int> list = presets == null ? new List<int>() : Dwords(presets).ToList();
            if (stream > list.Count || list[stream - 1] < 1) return null;
            return (stream << 8) | list[stream - 1];
        }

        /// <summary>The camera's stream (and coder) number from its encoder configuration token (EncCfg_L1S4 = 4).</summary>
        private static int? StreamNumber(string encoderToken)
        {
            int s = encoderToken.LastIndexOf('S');
            return s >= 0 && int.TryParse(encoderToken.Substring(s + 1), out int n) && n >= 1 ? n : (int?)null;
        }

        private static IEnumerable<int> Dwords(byte[] b)
        {
            for (int i = 0; i + 4 <= b.Length; i += 4) yield return (b[i] << 24) | (b[i + 1] << 16) | (b[i + 2] << 8) | b[i + 3];
        }

        /// <summary>
        /// Applies a choice to the main (recording) or small live stream, within what the camera offers. A codec change
        /// needs the camera's recording off (Bosch), so recording pauses for it. Returns what changed.
        /// </summary>
        public List<string> ApplyStream(bool main, StreamChoice choice)
        {
            if ((main ? MainEncoder : SubEncoder) == null) ReadEncoders();
            EncoderConfig current = (main ? MainEncoder : SubEncoder) ?? throw new InvalidOperationException("the camera has no " + (main ? "main" : "small live") + " stream");
            IReadOnlyList<EncoderOption> options = main ? MainOptions : SubOptions;
            EncoderConfig want = current.Clone();
            want.Name = main ? RecordingStreamName : LiveStreamName;

            string? codec = choice.Codec == null ? null
                : string.Equals(choice.Codec, "best", StringComparison.OrdinalIgnoreCase) ? Codecs(main).FirstOrDefault()
                : Codecs(main).FirstOrDefault(c => Same(c, choice.Codec));
            if (codec != null) want.Encoding = codec;

            EncoderOption? opt = options.FirstOrDefault(o => Same(o.Encoding, want.Encoding));
            if (opt != null)
            {
                if (opt.Profiles.Count > 0 && !opt.Profiles.Contains(want.Profile)) want.Profile = opt.Profiles[0];
                Resolution res = choice.Resolution ?? want.Resolution;
                if (opt.Resolutions.Count > 0 && !opt.Resolutions.Contains(res)) res = opt.Resolutions.Contains(current.Resolution) ? current.Resolution : opt.Resolutions[0];
                want.Resolution = res;
                if (choice.FrameRate.HasValue) want.FrameRate = Nearest(opt.FrameRates, choice.FrameRate.Value);
                if (choice.GovLength.HasValue) want.GovLength = Clamp(choice.GovLength.Value, opt.GovMin, opt.GovMax);
                else if (choice.FrameRate.HasValue) want.GovLength = Clamp((int)Math.Round(want.FrameRate * 2), opt.GovMin, opt.GovMax);
                if (choice.BitrateKbps.HasValue) want.BitrateKbps = Clamp(choice.BitrateKbps.Value, opt.BitrateMin, opt.BitrateMax);
                if (choice.Quality.HasValue) want.Quality = Math.Max(opt.QualityMin, Math.Min(opt.QualityMax, choice.Quality.Value));
            }

            // No B-frames (XProtect would show a third of the frames): IP on the stream's preset BEFORE the encoder
            // (re)starts, which a codec change does; without a codec change the encoder is restarted for it.
            bool gopChanged = NoBFrames(want.Token);
            bool codecChange = !Same(want.Encoding, current.Encoding);
            if (want.SameAs(current) && !gopChanged) return Extras(main, choice);

            bool pause = codecChange && RecordingOn() == true;
            if (pause) SetRecordingOn(false);
            try
            {
                Onvif.SetVideoEncoderConfiguration(want);

                // Where the camera has an H.265 mode without B-frames, use it (untried: FLEXIDOME 5100i 9.80 has none).
                if (Same(want.Encoding, "H265") && H265WithoutBFrames && StreamNumber(want.Token) is int coder)
                    RcpWrite(CoderMode, "T_DWORD", "0x103", coder);
            }
            finally
            {
                if (pause) SetRecordingOn(true);
            }

            ReadEncoders();
            if (gopChanged && !codecChange) RestartEncoder(main);
            RefreshProfiles();
            EncoderConfig now = (main ? MainEncoder : SubEncoder) ?? want;
            var changes = new List<string>
            {
                (main ? "recording stream " : "small live stream ") + now +
                (pause ? " (recording paused for the codec change)" : gopChanged && !codecChange ? " (encoder restarted to turn B-frames off)" : string.Empty),
            };
            changes.AddRange(Extras(main, choice));
            return changes;
        }

        /// <summary>The choices kept in the stream's Bosch preset rather than its ONVIF encoder configuration.</summary>
        private List<string> Extras(bool main, StreamChoice choice)
        {
            var changes = new List<string>();
            if (choice.Optimization.HasValue) changes.AddRange(ApplyOptimization(main, choice.Optimization.Value));
            if (main && choice.AverageKbps.HasValue)
                changes.AddRange(ApplyBitrateControl(choice.AverageKbps.Value > 0 ? AveragingPeriodSeconds : 0, choice.AverageKbps.Value));
            return changes;
        }

        /// <summary>Average bitrate is held over this period (Bosch's averaging period).</summary>
        private const int AveragingPeriodSeconds = 3600;

        /// <summary>Re-reads the profiles (sizes and codecs change with the encoder settings; the stream paths do not).</summary>
        public void RefreshProfiles()
        {
            IReadOnlyList<StreamProfile> profiles = Onvif.GetProfiles();
            Profiles = profiles;
            string? main = Main?.Token, sub = Sub?.Token;
            Main = profiles.FirstOrDefault(p => p.Token == main) ?? Main;
            Sub = profiles.FirstOrDefault(p => p.Token == sub) ?? Sub;
        }

        private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static int Clamp(int v, int min, int max) => Math.Max(min, Math.Min(max, v));

        /// <summary>The highest supported rate not above the wish, else the lowest supported.</summary>
        private static double Nearest(IReadOnlyList<double> rates, double wish) =>
            rates.Count == 0 ? wish : rates.Where(r => r <= wish + 0.01).DefaultIfEmpty(rates.Min()).Max();
    }
}
