using System;
using System.Collections.Generic;
using System.Globalization;

namespace EdgeRecAxis.Setup
{
    /// <summary>One EdgeRec Axis camera as the EdgeRec node shows it: XProtect's name and the driver's status, formatted.</summary>
    public sealed class CameraStatus
    {
        public string CameraId { get; set; }

        public string Name { get; set; }

        public string Address { get; set; } = string.Empty;

        public bool Enabled { get; set; }

        /// <summary>Set when the status could not be read (camera disabled, offline, ...).</summary>
        public string Error { get; set; }

        public string Product { get; set; } = string.Empty;

        public string Firmware { get; set; } = string.Empty;

        public Version AppVersion { get; set; }

        public string AppState { get; set; } = string.Empty;

        public Version ShippedVersion { get; set; }

        public long SdTotalBytes { get; set; }

        public long SdFreeBytes { get; set; }

        public string SdState { get; set; } = string.Empty;

        /// <summary>Percent of the card's expected life used (0 new, 100 expected end, up to 200); negative = not reported.</summary>
        public int SdWear { get; set; } = -1;

        public DateTime? OldestRecording { get; set; }

        /// <summary>Estimated recording time the card holds at the rate it has filled so far; null while unknown.</summary>
        public double? RetentionDays { get; set; }

        public bool RecordingNow { get; set; }

        public string LiveStreams { get; set; } = string.Empty;

        public static CameraStatus From(string cameraId, string name, bool enabled, Dictionary<string, object> s)
        {
            var c = new CameraStatus { CameraId = cameraId, Name = name, Enabled = enabled };
            c.Address = Str(s, "address");
            c.Product = Str(s, "product");
            c.Firmware = Str(s, "firmware");
            c.AppVersion = Ver(Str(s, "app_version"));
            c.AppState = Str(s, "app_status");
            c.ShippedVersion = Ver(Str(s, "shipped_version"));
            if (s.TryGetValue("sd", out object sdo) && sdo is Dictionary<string, object> sd)
            {
                c.SdTotalBytes = (long)(Num(sd, "total_kb") * 1024);
                c.SdFreeBytes = (long)(Num(sd, "free_kb") * 1024);
                c.SdState = Str(sd, "status");
                c.SdWear = (int)Num(sd, "wear", -1);
            }

            if (s.TryGetValue("edgerec", out object eo) && eo is Dictionary<string, object> e)
            {
                double now = Num(e, "now_us");
                var video = Obj(e, "video");
                var sub = Obj(e, "sub");
                c.RecordingNow = video != null && video.TryGetValue("recording", out object r) && r is bool b && b;
                c.LiveStreams = Res(video) + " " + Codec(video) + " / " + Res(sub) + " " + Codec(sub) + " @ " + Num(sub, "fps").ToString("0.#", CultureInfo.InvariantCulture) + " fps";

                // Recording time: what the app's recordings take since the oldest one, and the room it may use before
                // it deletes the oldest (it keeps 5 % of the card free).
                double oldest = double.MaxValue, bytes = 0;
                var tracks = Obj(e, "tracks");
                if (tracks != null)
                {
                    foreach (object t in tracks.Values)
                    {
                        if (!(t is Dictionary<string, object> track)) continue;
                        bytes += Num(track, "bytes");
                        double o = Num(track, "oldest_us");
                        if (o > 0 && o < oldest) oldest = o;
                    }
                }

                var storage = Obj(e, "storage");
                if (oldest < double.MaxValue && now > oldest)
                {
                    c.OldestRecording = DateTimeOffset.FromUnixTimeMilliseconds((long)(oldest / 1000)).LocalDateTime;
                    double span = now - oldest;
                    double total = Num(storage, "disk_total"), free = Num(storage, "disk_free");
                    if (span > 3600e6 && bytes > 0 && total > 0)
                    {
                        double usable = free - 0.05 * total + bytes;
                        c.RetentionDays = usable / (bytes / span) / 86400e6;
                    }
                }
            }

            return c;
        }

        public string AppText => AppVersion == null ? "not installed" : AppVersion + (string.Equals(AppState, "Running", StringComparison.OrdinalIgnoreCase) ? string.Empty : " (" + AppState + ")");

        public string SdUsedText => SdTotalBytes <= 0 ? "no card" : Size(SdTotalBytes - SdFreeBytes) + " of " + Size(SdTotalBytes) + " (" + (100.0 * (SdTotalBytes - SdFreeBytes) / SdTotalBytes).ToString("0", CultureInfo.InvariantCulture) + " %)";

        public string SdFreeText => SdTotalBytes <= 0 ? string.Empty : Size(SdFreeBytes) + (string.Equals(SdState, "OK", StringComparison.OrdinalIgnoreCase) ? string.Empty : " (" + SdState + ")");

        public string CardLifeText => SdTotalBytes <= 0 ? string.Empty : SdWear < 0 ? "not reported by this card" : Math.Max(0, 100 - SdWear) + " % left (wear " + SdWear + " %)";

        public string OldestText => OldestRecording == null ? "none yet" : OldestRecording.Value.ToString("g", CultureInfo.CurrentCulture) + " (" + Math.Floor((DateTime.Now - OldestRecording.Value).TotalDays) + " days)";

        public string RetentionText => RetentionDays == null ? "estimating..." : "about " + (RetentionDays.Value >= 10 ? Math.Round(RetentionDays.Value).ToString(CultureInfo.InvariantCulture) : RetentionDays.Value.ToString("0.0", CultureInfo.InvariantCulture)) + " days";

        private static string Size(long bytes) =>
            bytes >= 1L << 30 ? (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + " GB" : (bytes / (double)(1L << 20)).ToString("0", CultureInfo.InvariantCulture) + " MB";

        private static string Res(Dictionary<string, object> o) => o == null ? "?" : Num(o, "width") + "x" + Num(o, "height");

        private static string Codec(Dictionary<string, object> o) => o == null ? string.Empty : Str(o, "codec") == "h265" ? "H.265" : "H.264";

        private static Dictionary<string, object> Obj(Dictionary<string, object> o, string key) =>
            o != null && o.TryGetValue(key, out object v) ? v as Dictionary<string, object> : null;

        private static string Str(Dictionary<string, object> o, string key) => o != null && o.TryGetValue(key, out object v) && v != null ? v.ToString() : string.Empty;

        private static double Num(Dictionary<string, object> o, string key, double fallback = 0)
        {
            if (o == null || !o.TryGetValue(key, out object v) || v == null) return fallback;
            return v is IConvertible ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : fallback;
        }

        private static Version Ver(string text) => Version.TryParse(text, out Version v) ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : null;
    }
}
