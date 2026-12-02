using System;
using System.Collections.Generic;
using System.Globalization;

namespace EdgeRec.Plugin
{
    /// <summary>How a camera is doing, as the EdgeRec pages show it: an icon color and a word.</summary>
    public enum HealthLevel
    {
        Good,
        Warning,
        Critical,
        Neutral,
    }

    /// <summary>One EdgeRec camera: XProtect's name and the driver's status (the camera, its app and its SD card).</summary>
    public sealed class CameraStatus
    {
        public string CameraId { get; set; }

        public string Name { get; set; }

        public EdgeRecProduct Product { get; set; } = EdgeRecProduct.Axis;

        public string RecordingServer { get; set; } = string.Empty;

        public bool Enabled { get; set; }

        /// <summary>Set when the status could not be read (camera disabled, offline, ...).</summary>
        public string Error { get; set; }

        public DateTime ReadAt { get; set; } = DateTime.Now;

        public string Address { get; set; } = string.Empty;

        public string Model { get; set; } = string.Empty;

        public string Serial { get; set; } = string.Empty;

        public string Firmware { get; set; } = string.Empty;

        public Version AppVersion { get; set; }

        public string AppState { get; set; } = string.Empty;

        public Version ShippedVersion { get; set; }

        public bool HasCard { get; set; }

        public long SdTotalBytes { get; set; }

        public long SdFreeBytes { get; set; }

        public string SdState { get; set; } = string.Empty;

        /// <summary>Percent of the card's expected life used (0 new, 100 expected end, up to 200); negative = not reported.</summary>
        public int SdWear { get; set; } = -1;

        /// <summary>The app's status answered (it is installed and running).</summary>
        public bool AppAnswered { get; set; }

        public bool StorageOpen { get; set; }

        public DateTime? OldestRecording { get; set; }

        public DateTime? NewestRecording { get; set; }

        /// <summary>What the recordings on the card take (all tracks).</summary>
        public long StoredBytes { get; set; }

        /// <summary>Estimated recording time the card holds at the rate it has filled so far; null while unknown.</summary>
        public double? RetentionDays { get; set; }

        public bool RecordingNow { get; set; }

        public string RecordingMode { get; set; } = string.Empty;

        public StreamInfo Main { get; set; } = new StreamInfo();

        public StreamInfo Sub { get; set; } = new StreamInfo();

        public string Zipstream { get; set; } = string.Empty;

        public string GopMode { get; set; } = string.Empty;

        public int MaxGopFrames { get; set; }

        public int PreBufferSeconds { get; set; }

        public int PostBufferSeconds { get; set; }

        public bool SettingsRefused { get; set; }

        /// <summary>AV1 was set but the camera cannot encode it (before ARTPEC-9): it records H.265.</summary>
        public bool CodecFallback { get; set; }

        /// <summary>The codec set in XProtect: "best", "av1", "h265" or "h264".</summary>
        public string RequestedCodec { get; set; } = string.Empty;

        public string RequestedCodecText => RequestedCodec == "av1" ? "AV1" : RequestedCodec == "h265" ? "H.265" : RequestedCodec == "h264" ? "H.264" : "Best Available";

        public long WriteErrors { get; set; }

        public long WriteDropped { get; set; }

        public CameraHistory History { get; set; }

        /// <summary>Why <see cref="History"/> is missing, when it is.</summary>
        public string HistoryError { get; set; }

        public HealthLevel Health { get; private set; } = HealthLevel.Neutral;

        /// <summary>One or two words: "OK", "Offline", "App Stopped", ...</summary>
        public string HealthText { get; private set; } = string.Empty;

        /// <summary>A sentence about the problem; empty when there is none.</summary>
        public string HealthDetail { get; private set; } = string.Empty;

        public static CameraStatus From(string cameraId, string name, bool enabled, Dictionary<string, object> s) =>
            From(cameraId, name, enabled, s, EdgeRecProduct.Axis);

        public static CameraStatus From(string cameraId, string name, bool enabled, Dictionary<string, object> s, EdgeRecProduct product)
        {
            var c = new CameraStatus { CameraId = cameraId, Name = name, Enabled = enabled, Product = product };
            c.Address = Host(Str(s, "address"));
            c.Model = Str(s, "product");
            c.Serial = Str(s, "serial");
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
                c.HasCard = c.SdTotalBytes > 0;
            }

            if (s.TryGetValue("edgerec", out object eo) && eo is Dictionary<string, object> e)
            {
                c.AppAnswered = true;
                double now = Num(e, "now_us");
                var video = Obj(e, "video");
                var sub = Obj(e, "sub");
                var settings = Obj(e, "settings");
                c.RecordingNow = Bool(video, "recording");
                c.SettingsRefused = Bool(video, "settings_refused");
                c.CodecFallback = Bool(video, "codec_fallback");
                c.RequestedCodec = Str(video, "codec_requested");
                c.WriteDropped = (long)Num(video, "write_dropped");
                c.Main = StreamInfo.From(video);
                c.Main.BitrateBps = Num(video, "bitrate_bps");
                c.Sub = StreamInfo.From(sub);
                c.Sub.Active = Bool(sub, "active");
                c.Sub.Clients = (int)Num(sub, "clients");
                c.RecordingMode = Str(settings, "recording");
                c.Zipstream = Str(settings, "zipstream");
                c.GopMode = Str(settings, "gop_mode");
                c.MaxGopFrames = (int)Num(settings, "max_gop");
                c.PreBufferSeconds = (int)Num(settings, "pre_buffer_s");
                c.PostBufferSeconds = (int)Num(settings, "post_buffer_s");

                // Recording time: what the app's recordings take since the oldest one, and the room it may use before
                // it deletes the oldest (it keeps 5 % of the card free).
                double oldest = double.MaxValue, newest = 0, bytes = 0;
                var tracks = Obj(e, "tracks");
                if (tracks != null)
                {
                    foreach (object t in tracks.Values)
                    {
                        if (!(t is Dictionary<string, object> track)) continue;
                        bytes += Num(track, "bytes");
                        c.WriteErrors += (long)Num(track, "write_errors");
                        double o = Num(track, "oldest_us");
                        if (o > 0 && o < oldest) oldest = o;
                        newest = Math.Max(newest, Num(track, "newest_us"));
                    }
                }

                c.StoredBytes = (long)bytes;
                var storage = Obj(e, "storage");
                c.StorageOpen = Bool(storage, "open");
                if (newest > 0) c.NewestRecording = Local(newest);
                if (oldest < double.MaxValue && now > oldest)
                {
                    c.OldestRecording = Local(oldest);
                    double span = now - oldest;
                    double total = Num(storage, "disk_total"), free = Num(storage, "disk_free");
                    if (span > 3600e6 && bytes > 0 && total > 0)
                    {
                        double usable = free - 0.05 * total + bytes;
                        c.RetentionDays = usable / (bytes / span) / 86400e6;
                    }
                }
            }

            c.Evaluate();
            return c;
        }

        /// <summary>A camera whose status could not be read.</summary>
        public static CameraStatus Failed(string cameraId, string name, bool enabled, EdgeRecProduct product, string error)
        {
            var c = new CameraStatus { CameraId = cameraId, Name = name, Enabled = enabled, Product = product, Error = error };
            c.Evaluate();
            return c;
        }

        /// <summary>Life left on the card in percent; null when the card does not report wear.</summary>
        public int? CardLifeLeft => HasCard && SdWear >= 0 ? Math.Max(0, 100 - SdWear) : (int?)null;

        public long SdUsedBytes => Math.Max(0, SdTotalBytes - SdFreeBytes);

        public double SdUsedFraction => SdTotalBytes > 0 ? (double)SdUsedBytes / SdTotalBytes : 0;

        public bool UpdateAvailable(Version latest) => latest != null && AppVersion != null && AppVersion < latest;

        public string AppText => AppVersion == null ? "Not installed" : AppVersion.ToString();

        public string RecordingModeText
        {
            get
            {
                switch (RecordingMode)
                {
                    case "continuous": return "Continuous";
                    case "people": return "People";
                    case "vehicles": return "Vehicles";
                    case "people_vehicles": return "People and Vehicles";
                    default: return string.IsNullOrEmpty(RecordingMode) ? "Unknown" : Ui.Fmt.Sentence(RecordingMode.Replace('_', ' '));
                }
            }
        }

        public string RetentionText => RetentionDays == null ? "Estimating" : Ui.Fmt.Days(RetentionDays.Value);

        public string CardLifeText => !HasCard ? "No card" : CardLifeLeft == null ? "Not reported" : CardLifeLeft + "% left";

        public string SdUsedText => !HasCard ? "No card" : Ui.Fmt.Bytes(SdUsedBytes) + " of " + Ui.Fmt.Bytes(SdTotalBytes);

        /// <summary>Sets <see cref="Health"/>, <see cref="HealthText"/> and <see cref="HealthDetail"/>; worst problem first.</summary>
        private void Evaluate()
        {
            if (!Enabled) Set(HealthLevel.Neutral, "Disabled", "The camera is disabled in XProtect.");
            else if (Error != null) Set(HealthLevel.Critical, "Offline", Ui.Fmt.Sentence(Error));
            else if (AppVersion == null) Set(HealthLevel.Critical, "No App", "The " + Product.AppName + " app is not installed on the camera.");
            else if (!AppAnswered) Set(HealthLevel.Critical, "App Stopped", "The camera app is " + Ui.Fmt.Lower(AppState, "not running") + ".");
            else if (!HasCard || !StorageOpen) Set(HealthLevel.Critical, "No SD Card", "The camera has no SD card the app can record to.");
            else if (SdWear >= 100) Set(HealthLevel.Critical, "Replace Card", "The SD card has reached the end of its expected life.");
            else if (!string.IsNullOrEmpty(SdState) && !string.Equals(SdState, "OK", StringComparison.OrdinalIgnoreCase))
                Set(HealthLevel.Warning, "Card " + Ui.Fmt.Sentence(SdState), "The camera reports the SD card as " + SdState + ".");
            else if (WriteErrors > 0 || WriteDropped > 0)
                Set(HealthLevel.Warning, "Write Errors", "The card could not keep up or failed writes (" + WriteErrors + " failed, " + WriteDropped + " frames dropped since the app started).");
            else if (SdWear >= 90) Set(HealthLevel.Warning, "Card Worn", "The SD card has " + CardLifeLeft + "% of its expected life left.");
            else if (SettingsRefused) Set(HealthLevel.Warning, "Settings Refused", "The camera refused the stream settings and records with its defaults.");
            else Set(HealthLevel.Good, "OK", string.Empty);
        }

        private void Set(HealthLevel level, string text, string detail)
        {
            Health = level;
            HealthText = text;
            HealthDetail = detail;
        }

        private static DateTime Local(double us) => DateTimeOffset.FromUnixTimeMilliseconds((long)(us / 1000)).LocalDateTime;

        private static string Host(string address)
        {
            if (Uri.TryCreate(address, UriKind.Absolute, out Uri u)) return u.IsDefaultPort ? u.Host : u.Host + ":" + u.Port;
            return address ?? string.Empty;
        }

        internal static Dictionary<string, object> Obj(Dictionary<string, object> o, string key) =>
            o != null && o.TryGetValue(key, out object v) ? v as Dictionary<string, object> : null;

        internal static string Str(Dictionary<string, object> o, string key) => o != null && o.TryGetValue(key, out object v) && v != null ? v.ToString() : string.Empty;

        internal static bool Bool(Dictionary<string, object> o, string key) => o != null && o.TryGetValue(key, out object v) && v is bool b && b;

        internal static double Num(Dictionary<string, object> o, string key, double fallback = 0)
        {
            if (o == null || !o.TryGetValue(key, out object v) || v == null) return fallback;
            return v is IConvertible ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : fallback;
        }

        private static Version Ver(string text) => Version.TryParse(text, out Version v) ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : null;
    }

    /// <summary>A video stream as the camera reports it.</summary>
    public sealed class StreamInfo
    {
        public string Codec { get; set; } = string.Empty;

        public int Width { get; set; }

        public int Height { get; set; }

        public double Fps { get; set; }

        public double BitrateBps { get; set; }

        public bool Active { get; set; }

        public int Clients { get; set; }

        public static StreamInfo From(Dictionary<string, object> o) => o == null
            ? new StreamInfo()
            : new StreamInfo
            {
                Codec = CameraStatus.Str(o, "codec") == "h265" ? "H.265" : CameraStatus.Str(o, "codec") == "h264" ? "H.264" : CameraStatus.Str(o, "codec") == "av1" ? "AV1" : CameraStatus.Str(o, "codec").ToUpperInvariant(),
                Width = (int)CameraStatus.Num(o, "width"),
                Height = (int)CameraStatus.Num(o, "height"),
                Fps = CameraStatus.Num(o, "fps"),
            };

        /// <summary>"H.265 · 2592×1944 · 15 fps"; empty when unknown.</summary>
        public override string ToString() => Width <= 0
            ? string.Empty
            : Codec + " · " + Width + "×" + Height + " · " + Fps.ToString("0.#", CultureInfo.CurrentCulture) + " fps";
    }
}
