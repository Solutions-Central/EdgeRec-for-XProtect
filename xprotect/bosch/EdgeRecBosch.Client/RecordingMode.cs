using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace EdgeRecBosch.Client
{
    /// <summary>What the camera runs, read on connect: what XProtect's settings start from.</summary>
    public sealed class CameraSnapshot
    {
        /// <summary>"continuous", "people_vehicles", "people" or "vehicles".</summary>
        public string RecordingMode { get; set; } = "continuous";

        public int PreSeconds { get; set; } = 3;

        public int PostSeconds { get; set; } = 5;

        /// <summary>Bosch bitrate optimization per stream (0 off, 1-5), null when unknown.</summary>
        public int? MainOptimization { get; set; }

        public int? SubOptimization { get; set; }

        /// <summary>Main stream target bitrate and averaging period (0 = variable bitrate).</summary>
        public int? TargetKbps { get; set; }

        public int? AveragingSeconds { get; set; }

        /// <summary>Brightness, ColorSaturation, Contrast on the camera's scale (0-255 on Bosch).</summary>
        public Dictionary<string, double> Imaging { get; set; } = new Dictionary<string, double>();
    }

    /// <summary>
    /// What the SD card records (continuously, or only while people and/or vehicles are in view, with seconds kept
    /// before and after), and the encoder and image settings ONVIF's encoder configuration does not carry.
    /// <para>
    /// Objects: EdgeRec's rule "EdgeRec Objects" (ONVIF Analytics: an IVA "object in field" task over the whole picture
    /// with a class filter), the camera's analytics in a profile mode (Bosch "Silent VCA" raises no alarms), other rules
    /// disarmed so that only EdgeRec's triggers recording, and the recording profiles in alarm mode on the camera's
    /// analytics alarm with pre- and post-alarm times (documented RCP+). The analytics alarm's bit in the recording
    /// profile (the top bit, "Alarm Nbr. 0") is inferred from Bosch's numbering, which the virtual alarms confirmed.
    /// </para>
    /// </summary>
    public sealed partial class BoschCamera
    {
        public const string ObjectRuleName = "EdgeRec Objects";
        private const string ObjectRuleType = "tt:ObjectInField";
        private const string Iva = "Intelligent Video Analytics";
        private const int RecordProfiles = 0x0ad0;      // CONF_HD_RECORD_PROFILES_V2 (num = line): 10 x 56 bytes
        private const int BitrateOptimization = 0x0c37; // CONF_MPEG4_AVC_BITRATE_OPTIMIZATION (num = coder<<8 | preset)
        private const int EncoderPresetParams = 0x0cb9; // CONF_ENC_PROFILE_PARAMS (num = coder<<8 | preset): tagged
        private const int TagTargetBitrate = 0x0607;
        private const int TagAveragingPeriod = 0x0622;
        private const uint AnalyticsAlarm = 0x80000000;  // recording profile motion mask: line 1's analytics alarm
        private const byte PreAlarmAuto = 0x11;         // ALARM_RECORDING_PRE_ALARM_AUTO

        private static readonly string[] PeopleClasses = { "Person" };
        private static readonly string[] VehicleClasses = { "Vehicle", "Car", "Truck", "Bus", "Bike", "Bicycle", "Motorcycle", "Trailer" };

        /// <summary>What the camera runs now (on connect); null until read.</summary>
        public CameraSnapshot? Snapshot { get; private set; }

        /// <summary>Reads the recording mode, the bitrate settings and the image settings. Parts the camera does not answer keep defaults.</summary>
        public CameraSnapshot ReadSnapshot()
        {
            var s = new CameraSnapshot();
            byte[]? profiles = RcpReadBytes(RecordProfiles, 1);
            if (profiles != null && profiles.Length >= 56)
            {
                uint motion = U32(profiles, 44), inputs = U32(profiles, 48);
                s.PreSeconds = (profiles[40] << 8) | profiles[41];
                s.PostSeconds = (profiles[42] << 8) | profiles[43];
                if (motion == 0 && inputs == 0)
                {
                    s.RecordingMode = "continuous";
                }
                else
                {
                    AnalyticsRule? rule = TryRules()?.FirstOrDefault(r => r.Name == ObjectRuleName);
                    bool people = rule == null || rule.Classes.Any(c => PeopleClasses.Contains(c));
                    bool vehicles = rule == null || rule.Classes.Any(c => VehicleClasses.Contains(c));
                    s.RecordingMode = people && vehicles ? "people_vehicles" : people ? "people" : "vehicles";
                }
            }

            s.MainOptimization = Optimization(true);
            s.SubOptimization = HasSubStream ? Optimization(false) : null;
            if (PresetNum(true) is int main && RcpReadBytes(EncoderPresetParams, main) is byte[] tags)
            {
                foreach (KeyValuePair<int, byte[]> t in Tags(tags))
                {
                    if (t.Key == TagTargetBitrate && t.Value.Length == 4) s.TargetKbps = (int)U32(t.Value, 0);
                    if (t.Key == TagAveragingPeriod && t.Value.Length == 4) s.AveragingSeconds = (int)U32(t.Value, 0);
                }
            }

            try
            {
                string? source = Onvif.FirstVideoSource();
                if (source != null) s.Imaging = Onvif.GetImaging(source);
            }
            catch (Exception)
            {
                // no imaging service: no image settings
            }

            Snapshot = s;
            return s;
        }

        /// <summary>Records continuously, or only while the chosen objects are in view (with seconds before and after). Returns what changed.</summary>
        public List<string> ApplyRecordingMode(string mode, int preSeconds, int postSeconds)
        {
            var changes = new List<string>();
            bool continuous = mode == "continuous";
            string config = Onvif.FirstAnalyticsConfiguration() ?? "1";
            AnalyticsRule? ours = Onvif.GetRules(config).FirstOrDefault(r => r.Name == ObjectRuleName);
            if (continuous)
            {
                if (ours != null)
                {
                    Onvif.DeleteRule(config, ObjectRuleName);
                    changes.Add("rule \"" + ObjectRuleName + "\" removed");
                }
            }
            else
            {
                // The camera's analytics must raise alarms (a profile mode with IVA), and only EdgeRec's rule may.
                Dictionary<string, string> module = Onvif.GetAnalyticsModuleParameters(config);
                module.TryGetValue("Mode", out string? viproc);
                module.TryGetValue("AnalysisType", out string? analysis);
                if (viproc != "Profile 1" && viproc != "Profile 2" || analysis != Iva)
                {
                    string target = viproc == "Profile 2" ? viproc : "Profile 1";
                    Onvif.SetAnalyticsModuleParameters(config, "Viproc", "tt:Viproc", new Dictionary<string, string> { ["Mode"] = target, ["AnalysisType"] = Iva });
                    changes.Add("camera analytics set to " + target + " (" + Iva + ")");
                }

                IReadOnlyList<AnalyticsRule> rules = Onvif.GetRules(config);
                ours = rules.FirstOrDefault(r => r.Name == ObjectRuleName);
                foreach (AnalyticsRule other in rules.Where(r => r.Name != ObjectRuleName && r.Armed))
                {
                    Onvif.ModifyRule(config, OnvifClient.RuleXml(other, armed: false));
                    changes.Add("rule \"" + other.Name + "\" disarmed");
                }

                IReadOnlyList<string> offered = Onvif.GetRuleClasses(config, ObjectRuleType);
                IEnumerable<string> wanted = (mode == "people" ? PeopleClasses : mode == "vehicles" ? VehicleClasses : PeopleClasses.Concat(VehicleClasses))
                    .Where(c => offered.Count == 0 || offered.Contains(c));
                string classes = string.Join(" ", wanted);
                string xml = "<tan:Rule Name=\"" + ObjectRuleName + "\" Type=\"" + ObjectRuleType + "\"><tt:Parameters><tt:SimpleItem Name=\"Armed\" Value=\"true\"/>" +
                             "<tt:SimpleItem Name=\"ClassFilter\" Value=\"" + classes + "\"/><tt:ElementItem Name=\"Field\"><tt:Polygon>" +
                             "<tt:Point x=\"-0.98\" y=\"-0.98\"/><tt:Point x=\"-0.98\" y=\"0.98\"/><tt:Point x=\"0.98\" y=\"0.98\"/><tt:Point x=\"0.98\" y=\"-0.98\"/>" +
                             "</tt:Polygon></tt:ElementItem></tt:Parameters></tan:Rule>";
                if (ours == null)
                {
                    Onvif.CreateRule(config, xml);
                    changes.Add("rule \"" + ObjectRuleName + "\" added for " + classes);
                }
                else if (!ours.Armed || string.Join(" ", ours.Classes) != classes)
                {
                    Onvif.ModifyRule(config, xml);
                    changes.Add("rule \"" + ObjectRuleName + "\" now for " + classes);
                }
            }

            // The recording profiles (all ten, as the schedule may use any): alarm recording on the analytics alarm, or continuous.
            byte[]? profiles = RcpReadBytes(RecordProfiles, 1);
            if (profiles == null || profiles.Length < 560) throw new RcpException("the camera did not report its recording profiles");
            byte[] updated = (byte[])profiles.Clone();
            for (int i = 0; i < 10; i++)
            {
                int o = i * 56;
                updated[o] = continuous ? (byte)0 : PreAlarmAuto;
                Put16(updated, o + 40, continuous ? 0 : Math.Max(0, Math.Min(30, preSeconds)));
                Put16(updated, o + 42, continuous ? 0 : Math.Max(0, Math.Min(120, postSeconds)));
                Put32(updated, o + 44, continuous ? 0 : AnalyticsAlarm);
                if (continuous)
                {
                    Put32(updated, o + 48, 0);
                    Put32(updated, o + 52, 0);
                }
            }

            if (!updated.SequenceEqual(profiles))
            {
                RcpWrite(RecordProfiles, "P_OCTET", Hex(updated), 1);
                changes.Add(continuous ? "recording continuous" : "recording while " + Describe(mode) + " are in view, " + preSeconds + " s before and " + postSeconds + " s after");
            }

            if (Snapshot != null)
            {
                Snapshot.RecordingMode = mode;
                Snapshot.PreSeconds = preSeconds;
                Snapshot.PostSeconds = postSeconds;
            }

            return changes;
        }

        /// <summary>Bosch's bitrate optimization (0 off; 1 best quality ... 5 lowest bitrate) on the preset a stream runs.</summary>
        public List<string> ApplyOptimization(bool main, int level)
        {
            if (!(PresetNum(main) is int num)) return new List<string>();
            level = Math.Max(0, Math.Min(5, level));
            if (Optimization(main) == level) return new List<string>();
            RcpWrite(BitrateOptimization, "P_OCTET", "0x" + level.ToString("x2", CultureInfo.InvariantCulture) + "00000000000000", num);
            if (Snapshot != null)
            {
                if (main) Snapshot.MainOptimization = level;
                else Snapshot.SubOptimization = level;
            }

            return new List<string> { (main ? "recording" : "small live") + " stream bitrate optimization " + level };
        }

        /// <summary>
        /// Variable bitrate (averaging period 0: only the bitrate limit applies) or average bitrate (target bitrate
        /// over an averaging period), on the main stream's preset (CONF_ENC_PROFILE_PARAMS).
        /// </summary>
        public List<string> ApplyBitrateControl(int averagingSeconds, int targetKbps)
        {
            if (!(PresetNum(true) is int num)) return new List<string>();
            CameraSnapshot? s = Snapshot;
            if (s != null && s.AveragingSeconds == averagingSeconds && (averagingSeconds == 0 || s.TargetKbps == targetKbps)) return new List<string>();
            var payload = new List<byte>();
            if (averagingSeconds > 0) payload.AddRange(TagValue(TagTargetBitrate, (uint)targetKbps));
            payload.AddRange(TagValue(TagAveragingPeriod, (uint)averagingSeconds));
            RcpWrite(EncoderPresetParams, "P_OCTET", Hex(payload.ToArray()), num);
            if (s != null)
            {
                s.AveragingSeconds = averagingSeconds;
                if (averagingSeconds > 0) s.TargetKbps = targetKbps;
            }

            return new List<string> { averagingSeconds == 0 ? "recording stream variable bitrate" : "recording stream average bitrate " + targetKbps + " kbit/s" };
        }

        /// <summary>Brightness, ColorSaturation, Contrast on the camera's scale; only those given.</summary>
        public List<string> ApplyImaging(IDictionary<string, double> values)
        {
            CameraSnapshot? s = Snapshot;
            var changed = values.Where(v => s == null || !s.Imaging.TryGetValue(v.Key, out double now) || Math.Abs(now - v.Value) > 0.5)
                .ToDictionary(v => v.Key, v => v.Value);
            if (changed.Count == 0) return new List<string>();
            string source = Onvif.FirstVideoSource() ?? throw new InvalidOperationException("the camera has no video source");
            Onvif.SetImaging(source, changed);
            if (s != null) foreach (KeyValuePair<string, double> v in changed) s.Imaging[v.Key] = v.Value;
            return new List<string> { "image " + string.Join(", ", changed.Select(v => v.Key + " " + v.Value.ToString("0", CultureInfo.InvariantCulture))) };
        }

        private int? Optimization(bool main) =>
            PresetNum(main) is int num && RcpReadBytes(BitrateOptimization, num) is byte[] b && b.Length > 0 ? b[0] : (int?)null;

        /// <summary>The num of the encoder preset a stream runs, as per-coder presets are addressed: coder &lt;&lt; 8 | preset.</summary>
        private int? PresetNum(bool main)
        {
            EncoderConfig? e = main ? MainEncoder : SubEncoder;
            return e == null ? null : PresetNumFor(e.Token);
        }

        private IReadOnlyList<AnalyticsRule>? TryRules()
        {
            try
            {
                return Onvif.GetRules(Onvif.FirstAnalyticsConfiguration() ?? "1");
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string Describe(string mode) => mode == "people" ? "people" : mode == "vehicles" ? "vehicles" : "people or vehicles";

        private static uint U32(byte[] b, int o) => ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];

        private static void Put16(byte[] b, int o, int v)
        {
            b[o] = (byte)(v >> 8);
            b[o + 1] = (byte)v;
        }

        private static void Put32(byte[] b, int o, uint v)
        {
            b[o] = (byte)(v >> 24);
            b[o + 1] = (byte)(v >> 16);
            b[o + 2] = (byte)(v >> 8);
            b[o + 3] = (byte)v;
        }

        /// <summary>One RCP+ tagged value: 2 bytes length (including the 4 header bytes), 2 bytes tag, 4 bytes value.</summary>
        private static byte[] TagValue(int tag, uint value) =>
            new byte[] { 0x00, 0x08, (byte)(tag >> 8), (byte)tag, (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value };
    }
}
