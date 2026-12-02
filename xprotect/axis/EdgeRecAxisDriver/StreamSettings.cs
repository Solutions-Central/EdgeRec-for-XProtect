using System.Collections.Generic;
using EdgeRecAxis.Client;

namespace EdgeRecAxisDriver
{
    /// <summary>
    /// The recording stream and recording-mode settings XProtect shows on the camera's "Edge recording" stream.
    /// ImageSetting.Param holds the EdgeRec Axis config name. Changes are sent to EdgeRec Axis, which applies and saves them.
    /// </summary>
    internal static class StreamSettings
    {
        /// <summary>The definitions; the resolution choices come from what the camera offers.</summary>
        public static IReadOnlyList<ImageSetting> For(EdgeConfig cfg)
        {
            var values = new List<string> { "native" };
            var labels = new List<string> { string.IsNullOrEmpty(cfg?.Native) ? "Full (native)" : "Full (" + cfg.Native + ")" };
            if (cfg != null)
            {
                foreach (string r in cfg.Resolutions)
                {
                    values.Add(r);
                    labels.Add(r);
                }
            }

            return new[]
            {
                ImageSettings.Enum("StreamCodec", "codec", "Codec", "best", new[] { "best", "av1", "h265", "h264" }, new[] { "Best Available (AV1, H.265, H.264)", "AV1", "H.265", "H.264" }),
                ImageSettings.Enum("StreamResolution", "resolution", "Resolution", "native", values.ToArray(), labels.ToArray()),
                ImageSettings.Number("StreamFps", "fps", "Frames per Second", 15, 1, 30),
                ImageSettings.Enum("StreamZipstream", "zipstream", "Zipstream Strength", "high",
                    new[] { "off", "low", "medium", "high", "higher", "extreme" },
                    new[] { "Off", "Low", "Medium", "High", "Higher", "Extreme" }),
                ImageSettings.Enum("StreamGopMode", "gop_mode", "GOP Mode", "dynamic", new[] { "fixed", "dynamic" }, new[] { "Fixed", "Dynamic" }),
                ImageSettings.Number("StreamGopLength", "gop_length", "GOP Length in Frames (Lower Limit When Dynamic)", 30, 1, 1023),
                ImageSettings.Number("StreamMaxGop", "max_gop", "Dynamic GOP Upper Limit in Frames", 150, 1, 1023),
                ImageSettings.Enum("StreamBitrateControl", "bitrate_control", "Bitrate Control", "vbr",
                    new[] { "vbr", "mbr", "abr" }, new[] { "Variable (VBR)", "Maximum (MBR)", "Average (ABR)" }),
                ImageSettings.Number("StreamBitrate", "bitrate_kbps", "Bitrate for MBR/ABR (kbit/s)", 0, 0, 100000),
                ImageSettings.Number("StreamCompression", "compression", "Compression", 30, 0, 100),
                ImageSettings.Enum("StreamH264Profile", "h264_profile", "H.264 Profile", "main",
                    new[] { "baseline", "main", "high" }, new[] { "Baseline", "Main", "High" }),
                ImageSettings.Enum("Recording", "recording", "Recording", "people_vehicles",
                    new[] { "people_vehicles", "people", "vehicles", "continuous" },
                    new[] { "People and Vehicles", "People", "Vehicles", "Continuous" }),
                ImageSettings.Number("RecordingPreBuffer", "pre_buffer_s", "Seconds Kept Before an Object Appears", 3, 0, 30),
                ImageSettings.Number("RecordingPostBuffer", "post_buffer_s", "Seconds Kept After the Last Object", 5, 0, 120),
                ImageSettings.Enum("LiveAlign", "live_align", "Line Up Live Boxes (Holds Live Video Until the Analytics Catch Up)", "auto",
                    new[] { "auto", "off" }, new[] { "Auto", "Off" }),
            };
        }

        /// <summary>
        /// The live sub stream's settings ("Live (low resolution)" stream): never recorded, encoded only while someone
        /// watches it. The resolution choices are the camera's sizes up to 2 MP; "auto" is the largest one in the
        /// camera's native aspect ratio below 1 MP.
        /// </summary>
        public static IReadOnlyList<ImageSetting> ForSub(EdgeConfig cfg)
        {
            var values = new List<string> { "auto" };
            var labels = new List<string> { "Auto (below 1 MP)" };
            if (cfg != null)
            {
                foreach (string r in cfg.Resolutions)
                {
                    string[] wh = r.Split('x');
                    if (wh.Length == 2 && int.TryParse(wh[0], out int w) && int.TryParse(wh[1], out int h) && (long)w * h <= 2_100_000)
                    {
                        values.Add(r);
                        labels.Add(r);
                    }
                }
            }

            return new[]
            {
                ImageSettings.Enum("SubStreamCodec", "sub_codec", "Codec", "h264", new[] { "h264", "h265" }, new[] { "H.264", "H.265" }),
                ImageSettings.Enum("SubStreamResolution", "sub_resolution", "Resolution", "auto", values.ToArray(), labels.ToArray()),
                ImageSettings.Number("SubStreamFps", "sub_fps", "Frames per Second", 10, 1, 30),
            };
        }
    }
}
