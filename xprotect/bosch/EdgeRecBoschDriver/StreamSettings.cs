using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using EdgeRecBosch.Client;
using VideoOS.Platform.DriverFramework.Data.Settings;
using VideoOS.Platform.DriverFramework.Definitions;

namespace EdgeRecBoschDriver
{
    /// <summary>One stream setting: how XProtect shows it, and its choices (an enum) or range (a number).</summary>
    internal sealed class Setting
    {
        public string Key;
        public string Name;
        public string[] Values; // enum values as the driver uses them; null for a number
        public string[] Labels;
        public int Min;
        public int Max;
        public string Default;

        public bool IsEnum => Values != null;

        /// <summary>The value in the driver's form, or null when it is not valid for this setting.</summary>
        public string Normalize(string value)
        {
            if (value == null) return null;
            value = value.Trim();
            if (IsEnum) return Values.FirstOrDefault(v => string.Equals(v, value, StringComparison.OrdinalIgnoreCase));
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) return null;
            return Math.Max(Min, Math.Min(Max, (int)Math.Round(d))).ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// The stream settings XProtect shows for an EdgeRec Bosch camera, as for EdgeRec Axis: the "Edge Recording" stream
    /// (the camera's main stream, which its SD card records and full-size live views show) and the "Live (Low Resolution)"
    /// stream for small views. Choices come from what the camera offers; changes go to the camera's encoders (ONVIF).
    /// </summary>
    internal static class StreamSettings
    {
        public const string Codec = "StreamCodec";
        public const string Fps = "StreamFps";
        public const string Gop = "StreamGopLength";
        public const string Bitrate = "StreamBitrate";
        public const string Quality = "StreamQuality";
        public const string Optimization = "StreamOptimization";
        public const string BitrateControl = "StreamBitrateControl";
        public const string AverageBitrate = "StreamAverageBitrate";
        public const string Recording = "Recording";
        public const string PreBuffer = "RecordingPreBuffer";
        public const string PostBuffer = "RecordingPostBuffer";
        public const string SubCodec = "SubStreamCodec";
        public const string SubResolution = "SubStreamResolution";
        public const string SubFps = "SubStreamFps";
        public const string SubOptimization = "SubStreamOptimization";

        /// <summary>Bosch's bitrate optimization levels (CONF_MPEG4_AVC_BITRATE_OPTIMIZATION), described as Bosch's reference does.</summary>
        private static readonly string[] OptimizationValues = { "0", "1", "2", "3", "4", "5" };
        private static readonly string[] OptimizationLabels =
        {
            "Off", "Maximum Quality (No Visible Effects)", "High Quality (Very Few Artifacts)", "Balanced (Artifacts Rare)",
            "Low Bitrate (Some Artifacts)", "Lowest Bitrate (Artifacts in Many Scenes)",
        };

        private static readonly string[] DefaultRates = { "30", "15", "10", "7.5", "6", "5", "4.2", "3.75", "3", "2", "1" };

        /// <summary>The Edge Recording stream's settings.</summary>
        public static IReadOnlyList<Setting> For(BoschCamera camera)
        {
            List<string> codecs = (camera?.Codecs(true) ?? Array.Empty<string>()).Select(c => c.ToLowerInvariant()).ToList();
            if (codecs.Count == 0) codecs.AddRange(new[] { "h265", "h264" });
            string[] values = new[] { "best" }.Concat(codecs).ToArray();
            string[] labels = new[] { "Best Available (" + string.Join(", ", codecs.Select(Label)) + ")" }.Concat(codecs.Select(Label)).ToArray();
            string[] rates = Rates(camera?.MainOptions);
            return new[]
            {
                Enum(Codec, "Codec", "best", values, labels),
                Enum(Fps, "Frames per Second", Pick(rates, "15"), rates, rates),
                Number(Gop, "GOP Length in Frames", 30, 1, Max(camera?.MainOptions, o => o.GovMax, 255)),
                Enum(Optimization, "Bitrate Optimization", "3", OptimizationValues, OptimizationLabels),
                Enum(BitrateControl, "Bitrate Control", "vbr", new[] { "vbr", "abr" }, new[] { "Variable (VBR, Up to the Bitrate Limit)", "Average (ABR, Over an Hour)" }),
                Number(Bitrate, "Bitrate Limit (kbit/s)", 4700, 64, Max(camera?.MainOptions, o => o.BitrateMax, 80000)),
                Number(AverageBitrate, "Average Bitrate for ABR (kbit/s)", 2000, 64, Max(camera?.MainOptions, o => o.BitrateMax, 80000)),
                Number(Quality, "Quality", 50, 0, 100),
                Enum(Recording, "Recording", "people_vehicles",
                    new[] { "people_vehicles", "people", "vehicles", "continuous" },
                    new[] { "People and Vehicles", "People", "Vehicles", "Continuous" }),
                Number(PreBuffer, "Seconds Kept Before an Object Appears", 3, 0, 30),
                Number(PostBuffer, "Seconds Kept After the Last Object", 5, 0, 120),
            };
        }

        /// <summary>The Live (Low Resolution) stream's settings; sizes up to 2 MP, "auto" = the largest in the camera's shape below 1 MP.</summary>
        public static IReadOnlyList<Setting> ForSub(BoschCamera camera)
        {
            List<string> codecs = (camera?.Codecs(false) ?? Array.Empty<string>()).Select(c => c.ToLowerInvariant()).OrderBy(c => c == "h264" ? 0 : 1).ToList();
            if (codecs.Count == 0) codecs.AddRange(new[] { "h264", "h265" });
            var sizes = new List<string> { "auto" };
            var sizeLabels = new List<string> { "Auto (Below 1 MP)" };
            EncoderOption opt = camera?.SubOptions.FirstOrDefault(o => string.Equals(o.Encoding, "H264", StringComparison.OrdinalIgnoreCase)) ?? camera?.SubOptions.FirstOrDefault();
            foreach (Resolution r in (opt?.Resolutions ?? Array.Empty<Resolution>()).Where(r => r.Pixels <= 2_100_000).OrderByDescending(r => r.Pixels))
            {
                sizes.Add(r.ToString());
                sizeLabels.Add(r.ToString());
            }

            string[] rates = Rates(camera?.SubOptions);
            return new[]
            {
                Enum(SubCodec, "Codec", "h264", codecs.ToArray(), codecs.Select(Label).ToArray()),
                Enum(SubResolution, "Resolution", "auto", sizes.ToArray(), sizeLabels.ToArray()),
                Enum(SubFps, "Frames per Second", Pick(rates, "10"), rates, rates),
                Enum(SubOptimization, "Bitrate Optimization", "3", OptimizationValues, OptimizationLabels),
            };
        }

        /// <summary>What the camera runs now, as XProtect setting values (a newly added camera starts from these).</summary>
        public static Dictionary<string, string> Current(BoschCamera camera, bool main)
        {
            IReadOnlyList<Setting> defs = main ? For(camera) : ForSub(camera);
            var values = defs.ToDictionary(d => d.Key, d => d.Default);
            EncoderConfig e = main ? camera?.MainEncoder : camera?.SubEncoder;
            if (e == null) return values;
            string codec = e.Encoding.ToLowerInvariant();
            if (main)
            {
                values[Codec] = string.Equals(camera.Codecs(true).FirstOrDefault(), e.Encoding, StringComparison.OrdinalIgnoreCase) ? "best" : Valid(defs, Codec, codec);
                values[Fps] = Valid(defs, Fps, Rate(e.FrameRate));
                values[Gop] = Valid(defs, Gop, e.GovLength.ToString(CultureInfo.InvariantCulture));
                values[Bitrate] = Valid(defs, Bitrate, e.BitrateKbps.ToString(CultureInfo.InvariantCulture));
                values[Quality] = Valid(defs, Quality, e.Quality.ToString("0", CultureInfo.InvariantCulture));
                CameraSnapshot s = camera.Snapshot;
                if (s != null)
                {
                    if (s.MainOptimization.HasValue) values[Optimization] = Valid(defs, Optimization, s.MainOptimization.Value.ToString(CultureInfo.InvariantCulture));
                    values[BitrateControl] = s.AveragingSeconds > 0 ? "abr" : "vbr";
                    if (s.TargetKbps > 0) values[AverageBitrate] = Valid(defs, AverageBitrate, s.TargetKbps.Value.ToString(CultureInfo.InvariantCulture));
                    values[Recording] = Valid(defs, Recording, s.RecordingMode);
                    if (s.RecordingMode != "continuous")
                    {
                        values[PreBuffer] = Valid(defs, PreBuffer, s.PreSeconds.ToString(CultureInfo.InvariantCulture));
                        values[PostBuffer] = Valid(defs, PostBuffer, s.PostSeconds.ToString(CultureInfo.InvariantCulture));
                    }
                }
            }
            else
            {
                values[SubCodec] = Valid(defs, SubCodec, codec);
                values[SubResolution] = Nullable.Equals(camera.AutoSubResolution(), e.Resolution) ? "auto" : Valid(defs, SubResolution, e.Resolution.ToString());
                values[SubFps] = Valid(defs, SubFps, Rate(e.FrameRate));
                if (camera.Snapshot?.SubOptimization is int so) values[SubOptimization] = Valid(defs, SubOptimization, so.ToString(CultureInfo.InvariantCulture));
            }

            return values;
        }

        /// <summary>XProtect's values for one stream as what to apply to the camera.</summary>
        /// <summary>
        /// XProtect's values for one stream as what to apply to the camera: only the settings XProtect sent (it also
        /// sends keys of its own, and a camera added before these settings existed has none of them); everything else
        /// keeps the camera's value. Null when XProtect sent none of these settings.
        /// </summary>
        public static StreamChoice Choice(BoschCamera camera, bool main, IDictionary<string, string> values)
        {
            IReadOnlyList<Setting> defs = main ? For(camera) : ForSub(camera);
            int found = 0;
            string Get(string key)
            {
                Setting d = defs.First(s => s.Key == key);
                string v = values.TryGetValue(key, out string raw) ? d.Normalize(raw) : null;
                if (v != null) found++;
                return v;
            }

            double? Num(string key) => Get(key) is string v ? double.Parse(v, NumberStyles.Float, CultureInfo.InvariantCulture) : (double?)null;
            StreamChoice choice;
            if (main)
            {
                // Bitrate control and the average bitrate travel together: either one sent means both (the other from the camera).
                string control = Get(BitrateControl);
                int? average = (int?)Num(AverageBitrate);
                int? averageKbps = null;
                if (control != null || average != null)
                {
                    bool abr = (control ?? (camera.Snapshot?.AveragingSeconds > 0 ? "abr" : "vbr")) == "abr";
                    averageKbps = abr ? average ?? camera.Snapshot?.TargetKbps ?? 2000 : 0;
                }

                choice = new StreamChoice
                {
                    Codec = Get(Codec),
                    FrameRate = Num(Fps),
                    GovLength = (int?)Num(Gop),
                    BitrateKbps = (int?)Num(Bitrate),
                    Quality = Num(Quality),
                    Optimization = (int?)Num(Optimization),
                    AverageKbps = averageKbps,
                };
            }
            else
            {
                string size = Get(SubResolution);
                choice = new StreamChoice
                {
                    Codec = Get(SubCodec),
                    Resolution = size == null ? null : size == "auto" ? camera.AutoSubResolution() : Resolution.TryParse(size, out Resolution r) ? r : (Resolution?)null,
                    FrameRate = Num(SubFps), // the GOP follows: 2 seconds' worth
                    Optimization = (int?)Num(SubOptimization),
                };
            }

            return found > 0 ? choice : null;
        }

        /// <summary>
        /// XProtect's Recording settings (mode, seconds before and after) as one change, the ones not sent taken from
        /// the camera; null when XProtect sent none of them.
        /// </summary>
        public static (string Mode, int Pre, int Post)? RecordingChoice(BoschCamera camera, IDictionary<string, string> values)
        {
            IReadOnlyList<Setting> defs = For(camera);
            string Get(string key) => values.TryGetValue(key, out string raw) ? defs.First(s => s.Key == key).Normalize(raw) : null;
            string mode = Get(Recording), pre = Get(PreBuffer), post = Get(PostBuffer);
            if (mode == null && pre == null && post == null) return null;
            CameraSnapshot s = camera.Snapshot;
            int Seconds(string v, int? now, int fallback) => v != null ? int.Parse(v, CultureInfo.InvariantCulture) : now > 0 ? now.Value : fallback;
            return (mode ?? s?.RecordingMode ?? "continuous", Seconds(pre, s?.PreSeconds, 3), Seconds(post, s?.PostSeconds, 5));
        }

        /// <summary>The camera image settings XProtect shows (the ones the camera offers through ONVIF), 0-100 as for EdgeRec Axis.</summary>
        public static readonly (string Key, string Name, string Onvif)[] Image =
        {
            ("Brightness", "Brightness", "Brightness"),
            ("Contrast", "Contrast", "Contrast"),
            ("ColorLevel", "Color Level (Saturation)", "ColorSaturation"),
        };

        public static IReadOnlyList<Setting> ImageSettings() => Image.Select(i => Number(i.Key, i.Name, 50, 0, 100)).ToList();

        /// <summary>The camera's image values as XProtect setting values (camera scale 0-255 shown as 0-100).</summary>
        public static Dictionary<string, string> CurrentImage(BoschCamera camera)
        {
            var values = new Dictionary<string, string>();
            foreach ((string key, string _, string onvif) in Image)
            {
                double v = camera?.Snapshot?.Imaging.TryGetValue(onvif, out double raw) == true ? raw : 128;
                values[key] = ((int)Math.Round(v * 100 / 255)).ToString(CultureInfo.InvariantCulture);
            }

            return values;
        }

        /// <summary>XProtect's image values (0-100) on the camera's scale (0-255); only the ones sent.</summary>
        public static Dictionary<string, double> ImageChoice(IDictionary<string, string> values)
        {
            var result = new Dictionary<string, double>();
            foreach ((string key, string _, string onvif) in Image)
            {
                if (values.TryGetValue(key, out string raw) && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                    result[onvif] = Math.Round(Math.Max(0, Math.Min(100, v)) * 255 / 100);
            }

            return result;
        }

        public static ICollection<ISetupField> BuildFields(IEnumerable<Setting> settings)
        {
            var fields = new List<ISetupField>();
            foreach (Setting s in settings)
            {
                if (s.IsEnum)
                {
                    fields.Add(new EnumSetupField
                    {
                        Key = s.Key,
                        DisplayName = s.Name,
                        DisplayNameReferenceId = Guid.Empty,
                        IsReadOnly = false,
                        ReferenceId = RefId(s.Key),
                        DefaultValue = s.Default,
                        EnumList = s.Values.Select((v, i) => new StringSetupField
                        {
                            Key = v,
                            DefaultValue = v,
                            DisplayName = s.Labels[i],
                            DisplayNameReferenceId = Guid.Empty,
                            ReferenceId = RefId(s.Key + "=" + v),
                        }).ToArray(),
                    });
                }
                else
                {
                    fields.Add(new NumberSetupField
                    {
                        Key = s.Key,
                        DisplayName = s.Name,
                        DisplayNameReferenceId = Guid.Empty,
                        IsReadOnly = false,
                        ReferenceId = RefId(s.Key),
                        MinValue = s.Min,
                        MaxValue = s.Max,
                        Resolution = 1,
                        DefaultValue = int.Parse(s.Default, CultureInfo.InvariantCulture),
                    });
                }
            }

            return fields;
        }

        private static string Label(string codec) => codec == "h265" ? "H.265" : codec == "h264" ? "H.264" : codec.ToUpperInvariant();

        private static string Rate(double fps) => fps.ToString("0.##", CultureInfo.InvariantCulture);

        private static string[] Rates(IReadOnlyList<EncoderOption> options)
        {
            string[] rates = (options ?? Array.Empty<EncoderOption>())
                .Where(o => !string.Equals(o.Encoding, "JPEG", StringComparison.OrdinalIgnoreCase))
                .SelectMany(o => o.FrameRates).Distinct().OrderByDescending(r => r).Select(Rate).ToArray();
            return rates.Length > 0 ? rates : DefaultRates;
        }

        private static string Pick(string[] values, string wish) => values.Contains(wish) ? wish : values[0];

        private static int Max(IReadOnlyList<EncoderOption> options, Func<EncoderOption, int> get, int fallback) =>
            options != null && options.Count > 0 ? options.Max(get) : fallback;

        private static string Valid(IReadOnlyList<Setting> defs, string key, string value)
        {
            Setting d = defs.First(s => s.Key == key);
            return d.Normalize(value) ?? d.Default;
        }

        private static Setting Enum(string key, string name, string def, string[] values, string[] labels) =>
            new Setting { Key = key, Name = name, Default = def, Values = values, Labels = labels };

        private static Setting Number(string key, string name, int def, int min, int max) =>
            new Setting { Key = key, Name = name, Default = def.ToString(CultureInfo.InvariantCulture), Min = min, Max = max };

        /// <summary>Stable reference id per setting (and per enum value), derived from its name.</summary>
        private static Guid RefId(string name)
        {
            using (MD5 md5 = MD5.Create())
                return new Guid(md5.ComputeHash(Encoding.UTF8.GetBytes("edgerec.bosch.stream." + name)));
        }
    }
}
