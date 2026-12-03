using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Xml.Linq;

namespace EdgeRecBosch.Client
{
    public sealed class BoschAuthException : Exception
    {
        public BoschAuthException(string message)
            : base(message)
        {
        }
    }

    /// <summary>
    /// One Bosch camera as EdgeRec uses it: what it is, its live streams (largest = main, smallest = sub), its SD card
    /// recording, and the recording's timeline. Connect once; the stream paths and the clock data are kept.
    /// </summary>
    public sealed partial class BoschCamera : IDisposable
    {
        private static readonly TimeSpan RangeCacheTime = TimeSpan.FromSeconds(20);
        private readonly object _rangeLock = new object();
        private readonly List<CachedRanges> _rangeCache = new List<CachedRanges>();
        private static readonly TimeSpan LatestCacheTime = TimeSpan.FromSeconds(2);
        private DateTime? _latest;
        private DateTime _latestFetched = DateTime.MinValue;
        private readonly HttpClient _rcp;

        public BoschCamera(BoschLogin login)
        {
            Login = login;
            Onvif = new OnvifClient(login);
            _rcp = login.CreateHttpClient(TimeSpan.FromSeconds(15));
        }

        public BoschLogin Login { get; }

        public OnvifClient Onvif { get; }

        public DeviceInfo Device { get; private set; } = new DeviceInfo();

        public string MacAddress { get; private set; } = string.Empty;

        public IReadOnlyList<StreamProfile> Profiles { get; private set; } = Array.Empty<StreamProfile>();

        public StreamProfile? Main { get; private set; }

        public StreamProfile? Sub { get; private set; }

        public string MainPath { get; private set; } = string.Empty;

        public string SubPath { get; private set; } = string.Empty;

        /// <summary>The SD card recording (ONVIF recording token) and its replay path; empty if the camera has none.</summary>
        public string RecordingToken { get; private set; } = string.Empty;

        public string ReplayPath { get; private set; } = string.Empty;

        public string VideoTrackToken { get; private set; } = "VIDEO001";

        /// <summary>
        /// How far before the end of the recording a replay must start for the camera to send anything (it cannot start
        /// in its newest minutes); learned upward by ReplayCursor, shared by all of this camera's playback sessions.
        /// </summary>
        public TimeSpan ReplayStartLag { get; set; } = TimeSpan.FromMinutes(4);

        /// <summary>The present on the camera's clock (UTC).</summary>
        public DateTime CameraUtcNow => DateTime.UtcNow + Onvif.ClockOffset;

        /// <summary>The camera's local time minus UTC (time zone plus daylight saving), from Bosch RCP+ CONF_TIMEZONE.</summary>
        public TimeSpan UtcOffset { get; private set; }

        /// <summary>Reads everything EdgeRec needs; throws BoschAuthException for a wrong login.</summary>
        public void Connect()
        {
            try
            {
                Device = Onvif.GetDeviceInformation();
            }
            catch (OnvifFaultException ex) when (ex.Message.IndexOf("NotAuthorized", StringComparison.OrdinalIgnoreCase) >= 0
                                                 || ex.Message.IndexOf("401", StringComparison.Ordinal) >= 0)
            {
                throw new BoschAuthException("the camera refused the login: " + ex.Message);
            }

            if (Device.Manufacturer.IndexOf("Bosch", StringComparison.OrdinalIgnoreCase) < 0)
                throw new NotSupportedException("not a Bosch camera (ONVIF says \"" + Device.Manufacturer + "\")");

            MacAddress = ReadMac();
            Profiles = Onvif.GetProfiles();
            Main = Profiles.Where(p => p.Width > 0).OrderByDescending(p => (long)p.Width * p.Height).ThenBy(p => p.Token, StringComparer.Ordinal).FirstOrDefault()
                   ?? throw new NotSupportedException("the camera has no video profile");
            Sub = Profiles.Where(p => p.Width > 0).OrderBy(p => (long)p.Width * p.Height).ThenBy(p => p.Token, StringComparer.Ordinal).First();
            MainPath = Onvif.GetStreamPath(Main.Token);
            SubPath = Sub.Token == Main.Token ? MainPath : Onvif.GetStreamPath(Sub.Token);

            // The first recording is the camera's primary SD card recording (Bosch: Cam1Rec0; Cam1Rec1 is the
            // secondary one and is not used).
            KeyValuePair<string, string> recording = Onvif.GetRecordingVideoTracks().FirstOrDefault();
            RecordingToken = recording.Key ?? string.Empty;
            VideoTrackToken = string.IsNullOrEmpty(recording.Value) ? "VIDEO001" : recording.Value;
            ReplayPath = RecordingToken.Length > 0 ? Onvif.GetReplayPath(RecordingToken) : string.Empty;
            RefreshClock();
        }

        /// <summary>Re-reads the camera's UTC offset (it changes with daylight saving or when someone fixes the time zone).</summary>
        public void RefreshClock()
        {
            int? seconds = RcpReadInt(0x024e, "T_INT"); // CONF_TIMEZONE: GMT offset + daylight saving, seconds
            if (seconds.HasValue) UtcOffset = TimeSpan.FromSeconds(seconds.Value);
        }

        /// <summary>
        /// Where the SD card recording ends (a running recording: the newest video that can be played, some seconds behind
        /// the present because the camera buffers before writing); null if the camera does not say. Kept for 2 s.
        /// </summary>
        public DateTime? LatestRecordedUtc()
        {
            lock (_rangeLock)
            {
                if (DateTime.UtcNow - _latestFetched < LatestCacheTime) return _latest;
            }

            DateTime? latest;
            try
            {
                latest = GetRecordingInfo().LatestUtc;
            }
            catch (Exception)
            {
                latest = null;
            }

            lock (_rangeLock)
            {
                _latest = latest;
                _latestFetched = DateTime.UtcNow;
            }

            return latest;
        }

        public RecordingInfo GetRecordingInfo() =>
            RecordingToken.Length == 0 ? new RecordingInfo { Status = "None" } : Onvif.GetRecordingInformation(RecordingToken);

        public MediaReader OpenLive(bool sub, bool video, bool metadata, TimeSpan timeout) =>
            MediaReader.OpenLive(Login, sub ? SubPath : MainPath, video, metadata, timeout);

        public MediaReader OpenReplay(DateTime fromUtc, bool video, bool metadata, TimeSpan timeout)
        {
            if (ReplayPath.Length == 0) throw new InvalidOperationException("the camera has no SD card recording");
            // True UTC, as ONVIF says. (Recordings made under an earlier time zone setting than the camera's current one
            // come out shifted by the difference - seen on clips from 2023-2025 - which the camera's firmware does.)
            return MediaReader.OpenReplay(Login, ReplayPath, fromUtc, video, metadata, timeout, TimeSpan.Zero);
        }

        /// <summary>
        /// When the SD card holds video between fromUtc and toUtc. Searches take the camera a second or two, so results
        /// are kept for a short while and reused for any window inside one already searched.
        /// </summary>
        public IReadOnlyList<TimeRange> GetRanges(DateTime fromUtc, DateTime toUtc)
        {
            if (RecordingToken.Length == 0 || toUtc <= fromUtc) return Array.Empty<TimeRange>();
            DateTime now = DateTime.UtcNow;
            lock (_rangeLock)
            {
                _rangeCache.RemoveAll(c => now - c.Fetched > RangeCacheTime);
                CachedRanges? hit = _rangeCache.FirstOrDefault(c => c.From <= fromUtc && toUtc <= c.To);
                if (hit != null) return Clip(hit.Ranges, fromUtc, toUtc);
            }

            // Search a little wider than asked, so the next request (usually a little later) is a cache hit.
            DateTime from = fromUtc.AddMinutes(-10), to = toUtc.AddMinutes(10);
            IReadOnlyList<TimeRange> ranges;
            try
            {
                ranges = Onvif.FindRecordedRanges(RecordingToken, VideoTrackToken, from, to);
            }
            catch (OnvifFaultException)
            {
                // Seen once right after a replay session timed out: "the search token is not valid" on the first results.
                ranges = Onvif.FindRecordedRanges(RecordingToken, VideoTrackToken, from, to);
            }
            lock (_rangeLock)
            {
                _rangeCache.Add(new CachedRanges(from, to, now, ranges));
                if (_rangeCache.Count > 16) _rangeCache.RemoveAt(0);
            }

            return Clip(ranges, fromUtc, toUtc);
        }

        public void Dispose()
        {
            DisposePool();
            Onvif.Dispose();
            _rcp.Dispose();
        }

        /// <summary>Reads one Bosch RCP+ value over CGI (rcp.xml); null if the camera does not answer it.</summary>
        public int? RcpReadInt(int command, string type)
        {
            try
            {
                string url = Login.BaseUrl + "/rcp.xml?command=0x" + command.ToString("x4", CultureInfo.InvariantCulture) + "&type=" + type + "&direction=READ";
                string text = _rcp.GetStringAsync(url).GetAwaiter().GetResult();
                XElement? result = XDocument.Parse(text).Root?.Element("result");
                string? dec = result?.Element("dec")?.Value.Trim();
                return int.TryParse(dec, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : (int?)null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static IReadOnlyList<TimeRange> Clip(IReadOnlyList<TimeRange> ranges, DateTime from, DateTime to) =>
            ranges.Where(r => r.EndUtc > from && r.StartUtc < to).ToList();

        private string ReadMac()
        {
            try
            {
                XElement r = Onvif.Call(OnvifClient.Device, "<tds:GetNetworkInterfaces/>");
                return r.Descendants().FirstOrDefault(e => e.Name.LocalName == "HwAddress")?.Value.Trim() ?? string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private sealed class CachedRanges
        {
            public CachedRanges(DateTime from, DateTime to, DateTime fetched, IReadOnlyList<TimeRange> ranges)
            {
                From = from;
                To = to;
                Fetched = fetched;
                Ranges = ranges;
            }

            public DateTime From { get; }

            public DateTime To { get; }

            public DateTime Fetched { get; }

            public IReadOnlyList<TimeRange> Ranges { get; }
        }
    }
}
