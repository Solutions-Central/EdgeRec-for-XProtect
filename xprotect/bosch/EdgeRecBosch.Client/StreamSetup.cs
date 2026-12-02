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

        /// <summary>The playable codecs a stream offers, best first ("H265", "H264").</summary>
        public IReadOnlyList<string> Codecs(bool main) =>
            Playable.Where(c => (main ? MainOptions : SubOptions).Any(o => Same(o.Encoding, c))).ToList();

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

        /// <summary>Sets every stream EdgeRec has not set up yet to EdgeRec's defaults. Returns what changed.</summary>
        public List<string> ApplyEdgeRecDefaults()
        {
            ReadEncoders();
            var changes = new List<string>();
            if (MainEncoder != null && MainEncoder.Name != RecordingStreamName)
                changes.AddRange(ApplyStream(true, new StreamChoice { Codec = "best", FrameRate = 15 }));
            if (SubEncoder != null && SubEncoder.Name != LiveStreamName)
                changes.AddRange(ApplyStream(false, new StreamChoice { Codec = "h264", Resolution = AutoSubResolution(), FrameRate = 10 }));
            return changes;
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

            if (want.SameAs(current)) return new List<string>();

            bool pause = !Same(want.Encoding, current.Encoding) && RecordingOn() == true;
            if (pause) SetRecordingOn(false);
            try
            {
                Onvif.SetVideoEncoderConfiguration(want);
            }
            finally
            {
                if (pause) SetRecordingOn(true);
            }

            ReadEncoders();
            RefreshProfiles();
            EncoderConfig now = (main ? MainEncoder : SubEncoder) ?? want;
            return new List<string> { (main ? "recording stream " : "small live stream ") + now + (pause ? " (recording paused for the codec change)" : string.Empty) };
        }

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
