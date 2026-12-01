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
                ImageSettings.Enum("StreamCodec", "codec", "Codec", "h264", new[] { "h264", "h265" }, new[] { "H.264", "H.265" }),
                ImageSettings.Enum("StreamResolution", "resolution", "Resolution", "native", values.ToArray(), labels.ToArray()),
                ImageSettings.Number("StreamFps", "fps", "Frames per second", 15, 1, 30),
                ImageSettings.Enum("StreamZipstream", "zipstream", "Zipstream strength", "high",
                    new[] { "off", "low", "medium", "high", "higher", "extreme" },
                    new[] { "Off", "Low", "Medium", "High", "Higher", "Extreme" }),
                ImageSettings.Enum("StreamGopMode", "gop_mode", "GOP mode", "dynamic", new[] { "fixed", "dynamic" }, new[] { "Fixed", "Dynamic" }),
                ImageSettings.Number("StreamGopLength", "gop_length", "GOP length in frames (lower limit when dynamic)", 30, 1, 1023),
                ImageSettings.Number("StreamMaxGop", "max_gop", "Dynamic GOP upper limit in frames", 150, 1, 1023),
                ImageSettings.Enum("StreamBitrateControl", "bitrate_control", "Bitrate control", "vbr",
                    new[] { "vbr", "mbr", "abr" }, new[] { "Variable (VBR)", "Maximum (MBR)", "Average (ABR)" }),
                ImageSettings.Number("StreamBitrate", "bitrate_kbps", "Bitrate for MBR/ABR, kbit/s", 0, 0, 100000),
                ImageSettings.Number("StreamCompression", "compression", "Compression", 30, 0, 100),
                ImageSettings.Enum("StreamH264Profile", "h264_profile", "H.264 profile", "main",
                    new[] { "baseline", "main", "high" }, new[] { "Baseline", "Main", "High" }),
                ImageSettings.Enum("Recording", "recording", "Recording", "people_vehicles",
                    new[] { "people_vehicles", "people", "vehicles", "continuous" },
                    new[] { "People and Vehicles", "People", "Vehicles", "Continuous" }),
                ImageSettings.Number("RecordingPreBuffer", "pre_buffer_s", "Seconds kept before an object appears", 3, 0, 30),
                ImageSettings.Number("RecordingPostBuffer", "post_buffer_s", "Seconds kept after the last object", 5, 0, 120),
                ImageSettings.Enum("LiveAlign", "live_align", "Line up live boxes (holds live video until the analytics catch up)", "auto",
                    new[] { "auto", "off" }, new[] { "Auto", "Off" }),
            };
        }
    }
}
