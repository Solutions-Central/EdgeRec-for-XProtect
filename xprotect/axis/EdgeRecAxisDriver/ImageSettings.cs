using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using VideoOS.Platform.DriverFramework.Data.Settings;
using VideoOS.Platform.DriverFramework.Definitions;

namespace EdgeRecAxisDriver
{
    /// <summary>One camera image setting: how XProtect shows it and which VAPIX parameter holds it.</summary>
    internal sealed class ImageSetting
    {
        public string Key;
        public string Param;
        public string Name;
        public string[] Values;  // enum values as the camera writes them; null for a number
        public string[] Labels;  // display names for Values
        public int Min;
        public int Max;
        public string Default;

        public bool IsEnum => Values != null;

        /// <summary>The value as the camera wants it, or null when it is not valid for this setting.</summary>
        public string Normalize(string value)
        {
            if (value == null) return null;
            value = value.Trim();
            if (IsEnum) return Values.FirstOrDefault(v => string.Equals(v, value, StringComparison.OrdinalIgnoreCase));
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) return null;
            int n = (int)Math.Round(d);
            return Math.Max(Min, Math.Min(Max, n)).ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// The camera image settings XProtect manages through this driver (AXIS OS ImageSource.I0 parameters).
    /// XProtect holds the desired values; the driver writes any that differ to the camera.
    /// </summary>
    internal static class ImageSettings
    {
        public const string Group = "ImageSource.I0";

        public static readonly ImageSetting[] All =
        {
            Enum("Rotation", "ImageSource.I0.Rotation", "Rotation", "0", new[] { "0", "90", "180", "270" }, new[] { "0°", "90°", "180°", "270°" }),
            Number("Brightness", "ImageSource.I0.Sensor.Brightness", "Brightness", 50),
            Number("Contrast", "ImageSource.I0.Sensor.Contrast", "Contrast", 50),
            Number("ColorLevel", "ImageSource.I0.Sensor.ColorLevel", "Color Level (Saturation)", 50),
            Number("Sharpness", "ImageSource.I0.Sensor.Sharpness", "Sharpness", 50),
            Number("LocalContrast", "ImageSource.I0.Sensor.LocalContrast", "Local Contrast", 50),
            Enum("WDR", "ImageSource.I0.Sensor.WDR", "Wide Dynamic Range", "on", new[] { "off", "on" }, new[] { "Off", "On" }),
            Number("ToneMapping", "ImageSource.I0.Sensor.ToneMapping", "Tone Mapping", 50),
            Enum("WhiteBalance", "ImageSource.I0.Sensor.WhiteBalance", "White Balance", "auto",
                new[] { "auto", "auto_outdoor", "hold", "manual", "fixed_outdoor1", "fixed_outdoor2", "fixed_indoor", "fixed_fluor1", "fixed_fluor2" },
                new[] { "Automatic", "Automatic Outdoor", "Hold Current", "Manual", "Fixed Outdoor 1", "Fixed Outdoor 2", "Fixed Indoor", "Fixed Fluorescent 1", "Fixed Fluorescent 2" }),
            Enum("ExposureMode", "ImageSource.I0.Sensor.Exposure", "Exposure Mode", "auto",
                new[] { "auto", "hold", "flickerfree50", "flickerfree60", "flickerreduced50", "flickerreduced60" },
                new[] { "Automatic", "Hold Current", "Flicker-Free 50 Hz", "Flicker-Free 60 Hz", "Flicker-Reduced 50 Hz", "Flicker-Reduced 60 Hz" }),
            Number("ExposurePriority", "ImageSource.I0.Sensor.ExposurePriorityNormal", "Exposure Priority (0 = Low Motion Blur, 100 = Low Noise)", 50),
            Enum("IrCutFilter", "ImageSource.I0.DayNight.IrCutFilter", "IR-Cut Filter (Day/Night)", "auto",
                new[] { "auto", "yes", "no" }, new[] { "Automatic", "On (Day Mode)", "Off (Night Mode)" }),
            Number("DayNightShiftLevel", "ImageSource.I0.DayNight.ShiftLevel", "Day/Night Shift Level", 100),
            Enum("Defog", "ImageSource.I0.Sensor.Defog", "Defog", "off", new[] { "off", "on" }, new[] { "Off", "On" }),
            Number("DefogEffect", "ImageSource.I0.Sensor.DefogEffect", "Defog Effect", 50),
            Number("SpatialNoiseReduction", "ImageSource.I0.Sensor.SNF", "Spatial Noise Reduction", 100),
            Number("TemporalNoiseReduction", "ImageSource.I0.Sensor.TNF", "Temporal Noise Reduction", 100),
            Enum("PowerLineFrequency", "ImageSource.I0.CaptureFrequency", "Power Line Frequency", "60Hz", new[] { "50Hz", "60Hz" }, new[] { "50 Hz", "60 Hz" }),
        };

        public static ImageSetting Find(string key) => All.FirstOrDefault(s => s.Key == key);

        public static ICollection<ISetupField> BuildFields() => BuildFields(All);

        /// <summary>XProtect setup fields for any list of settings (image or stream).</summary>
        public static ICollection<ISetupField> BuildFields(IEnumerable<ImageSetting> settings)
        {
            var fields = new List<ISetupField>();
            foreach (ImageSetting s in settings)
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

        /// <summary>Starting values for a newly added camera: what the camera has now, so adding it changes nothing.</summary>
        public static Dictionary<string, string> InitialValues(IDictionary<string, string> cameraParams) => InitialValues(All, cameraParams);

        /// <summary>Starting values: the current value from source (keyed by Param) where valid, else the default.</summary>
        public static Dictionary<string, string> InitialValues(IEnumerable<ImageSetting> settings, IDictionary<string, string> source)
        {
            var values = new Dictionary<string, string>();
            foreach (ImageSetting s in settings)
            {
                string current = null;
                if (source != null && source.TryGetValue(s.Param, out string v)) current = s.Normalize(v);
                values[s.Key] = current ?? s.Default;
            }

            return values;
        }

        /// <summary>VAPIX parameters that must change for the camera to match the desired settings.</summary>
        public static Dictionary<string, string> Differences(IEnumerable<KeyValuePair<string, string>> desired, IDictionary<string, string> cameraParams)
        {
            var changes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> kv in desired)
            {
                ImageSetting s = Find(kv.Key);
                string value = s?.Normalize(kv.Value);
                if (value == null) continue;
                if (!cameraParams.TryGetValue(s.Param, out string current) || !string.Equals(current, value, StringComparison.Ordinal))
                    changes[s.Param] = value;
            }

            return changes;
        }

        internal static ImageSetting Enum(string key, string param, string name, string def, string[] values, string[] labels) =>
            new ImageSetting { Key = key, Param = param, Name = name, Default = def, Values = values, Labels = labels };

        internal static ImageSetting Number(string key, string param, string name, int def) => Number(key, param, name, def, 0, 100);

        internal static ImageSetting Number(string key, string param, string name, int def, int min, int max) =>
            new ImageSetting { Key = key, Param = param, Name = name, Default = def.ToString(CultureInfo.InvariantCulture), Min = min, Max = max };

        /// <summary>Stable reference id per setting (and per enum value), derived from its name.</summary>
        private static Guid RefId(string name)
        {
            using (MD5 md5 = MD5.Create())
                return new Guid(md5.ComputeHash(Encoding.UTF8.GetBytes("edgerec.image." + name)));
        }
    }
}
