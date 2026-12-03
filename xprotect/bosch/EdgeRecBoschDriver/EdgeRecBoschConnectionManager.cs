using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security;
using System.Threading.Tasks;
using EdgeRecBosch.Client;
using VideoOS.Platform.DriverFramework.Data;
using VideoOS.Platform.DriverFramework.Data.Settings;
using VideoOS.Platform.DriverFramework.Exceptions;
using VideoOS.Platform.DriverFramework.Managers;
using VideoOS.Platform.DriverFramework.Utilities;

namespace EdgeRecBoschDriver
{
    /// <summary>
    /// Holds one Bosch camera: its profiles, stream paths and SD card recording, read on connect. Checks every 15 s that
    /// the camera still answers, and re-reads its clock data and recording state every few minutes.
    /// </summary>
    public class EdgeRecBoschConnectionManager : ConnectionManager
    {
        private static readonly TimeSpan CheckPeriod = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan RefreshPeriod = TimeSpan.FromMinutes(5);
        private readonly object _lock = new object();
        private readonly object _applyLock = new object();
        private BoschCamera _camera;
        private bool _connected;
        private bool _watchingSettings;
        private DateTime _lastCheck = DateTime.MinValue;
        private DateTime _lastRefresh = DateTime.MinValue;

        public EdgeRecBoschConnectionManager(EdgeRecBoschContainer container)
            : base(container)
        {
        }

        /// <summary>The camera as read on the last connect (kept after Close, for the configuration manager).</summary>
        public BoschCamera LastCamera { get; private set; }

        /// <summary>The SD card recording's span and state, re-read every few minutes.</summary>
        public RecordingInfo Recording { get; private set; }

        public BoschCamera Camera
        {
            get
            {
                lock (_lock)
                {
                    return _camera ?? throw new ConnectionLostException("not connected to the Bosch camera");
                }
            }
        }

        public override void Connect(Uri uri, string userName, SecureString password, ICollection<HardwareSetting> hardwareSettings)
        {
            Close();

            // Everything goes over HTTPS: Bosch cameras are often set to HTTPS only. An https:// address keeps its port;
            // an http:// address (XProtect's default) means the same camera on 443.
            int port = string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) && !uri.IsDefaultPort ? uri.Port : 443;
            var login = new BoschLogin(uri.Host, userName, new NetworkCredential(string.Empty, password).Password, port);
            var camera = new BoschCamera(login);
            try
            {
                camera.Connect();
                Recording = camera.GetRecordingInfo();
            }
            catch (BoschAuthException ex)
            {
                camera.Dispose();
                Toolbox.Log.LogError(nameof(EdgeRecBoschConnectionManager), "{0}: {1}", uri, ex.Message);
                throw new AuthenticationException();
            }
            catch (Exception ex)
            {
                camera.Dispose();
                Toolbox.Log.LogError(nameof(EdgeRecBoschConnectionManager), "cannot use {0} as an EdgeRec Bosch camera: {1}", uri, ex.Message);
                throw new ConnectionLostException("cannot use " + uri + " as an EdgeRec Bosch camera: " + ex.Message);
            }

            SetUp(camera);

            lock (_lock)
            {
                _camera = camera;
                _connected = true;
                _lastCheck = DateTime.UtcNow;
                _lastRefresh = DateTime.UtcNow;
                LastCamera = camera;
            }

            // Stream settings go to the camera only when XProtect reports a change (as for EdgeRec Axis): right after a
            // recording server restart the settings manager can answer with field defaults instead of stored values.
            if (!_watchingSettings)
            {
                Container.SettingsManager.OnSettingsChanged += OnSettingsChanged;
                _watchingSettings = true;
            }

            Toolbox.Log.LogError(nameof(EdgeRecBoschConnectionManager),
                "connected to {0} {1} firmware {2} on {3}: main stream {4}, sub stream {5}, SD recording {6} {7}..{8}, camera UTC offset {9} (not an error)",
                camera.Device.Manufacturer, camera.Device.Model, camera.Device.FirmwareVersion, login.BaseUrl, camera.Main, camera.Sub,
                Recording.Status, Recording.EarliestUtc?.ToString("o") ?? "-", Recording.LatestUtc?.ToString("o") ?? "-", camera.UtcOffset);
        }

        /// <summary>
        /// What EdgeRec Axis gets from its camera app: EdgeRec's stream defaults on streams EdgeRec has not set up yet
        /// (done before XProtect reads the stream values, so it shows what the camera runs), then SD card recording.
        /// Failures are logged; the camera is still usable for live video and whatever its card holds.
        /// </summary>
        private static void SetUp(BoschCamera camera)
        {
            try
            {
                List<string> streams = camera.ApplyEdgeRecDefaults();
                if (streams.Count > 0)
                    Toolbox.Log.LogError(nameof(EdgeRecBoschConnectionManager), "EdgeRec stream defaults applied: {0} (not an error)", string.Join("; ", streams));
            }
            catch (Exception ex)
            {
                Toolbox.Log.LogError(nameof(EdgeRecBoschConnectionManager), "could not set up the camera's streams: {0}", ex.Message);
            }

            try
            {
                SdRecordingReport sd = camera.EnsureSdRecording();
                if (sd.Problem != null) Toolbox.Log.LogError(nameof(EdgeRecBoschConnectionManager), "SD card recording: {0}", sd);
                else Toolbox.Log.LogError(nameof(EdgeRecBoschConnectionManager), "SD card recording: {0} (not an error)", sd);
            }
            catch (Exception ex)
            {
                Toolbox.Log.LogError(nameof(EdgeRecBoschConnectionManager), "could not set up SD card recording: {0}", ex.Message);
            }

            // What XProtect's settings start from (recording mode, bitrate settings, image), read once here.
            try
            {
                CameraSnapshot s = camera.ReadSnapshot();
                Toolbox.Log.LogError(nameof(EdgeRecBoschConnectionManager), "camera settings: recording {0} ({1} s before, {2} s after), bitrate optimization {3}, average bitrate {4} (not an error)",
                    s.RecordingMode, s.PreSeconds, s.PostSeconds, s.MainOptimization, s.AveragingSeconds > 0 ? s.TargetKbps + " kbit/s" : "off");
            }
            catch (Exception ex)
            {
                Toolbox.Log.LogError(nameof(EdgeRecBoschConnectionManager), "could not read the camera's settings: {0}", ex.Message);
            }
        }

        private void OnSettingsChanged(object sender, SettingsChangedEventArgs e)
        {
            string device = Ids.Camera.ToString();
            var main = new Dictionary<string, string>(StringComparer.Ordinal);
            var sub = new Dictionary<string, string>(StringComparer.Ordinal);
            var image = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (StreamSetting s in e.Settings.OfType<StreamSetting>())
            {
                if (!string.Equals(s.DeviceId, device, StringComparison.OrdinalIgnoreCase)) continue;
                if (s.StreamId == Ids.VideoStream) main[s.Key] = s.Value;
                else if (s.StreamId == Ids.SubStream) sub[s.Key] = s.Value;
            }

            foreach (DeviceSetting s in e.Settings.OfType<DeviceSetting>())
            {
                if (string.Equals(s.DeviceId, device, StringComparison.OrdinalIgnoreCase) && StreamSettings.Image.Any(i => i.Key == s.Key)) image[s.Key] = s.Value;
            }

            if (main.Count == 0 && sub.Count == 0 && image.Count == 0) return;
            BoschCamera camera;
            lock (_lock) camera = _camera;
            if (camera == null) return;

            // A codec change takes the camera several seconds (and pauses its recording): not on XProtect's thread.
            Task.Run(() =>
            {
                lock (_applyLock)
                {
                    if (main.Count > 0)
                    {
                        ApplyStream(camera, true, main);
                        ApplyRecording(camera, main);
                    }

                    if (sub.Count > 0) ApplyStream(camera, false, sub);
                    if (image.Count > 0) ApplyImage(camera, image);
                }
            });
        }

        private static void ApplyRecording(BoschCamera camera, Dictionary<string, string> values)
        {
            (string Mode, int Pre, int Post)? r = StreamSettings.RecordingChoice(camera, values);
            if (r == null) return;
            try
            {
                List<string> changes = camera.ApplyRecordingMode(r.Value.Mode, r.Value.Pre, r.Value.Post);
                if (changes.Count > 0)
                    Toolbox.Log.LogError(nameof(EdgeRecBoschConnectionManager), "recording from XProtect: {0} (not an error)", string.Join("; ", changes));
            }
            catch (Exception ex)
            {
                Toolbox.Log.LogError(nameof(EdgeRecBoschConnectionManager), "could not set recording to {0}: {1}", r.Value.Mode, ex.Message);
            }
        }

        private static void ApplyImage(BoschCamera camera, Dictionary<string, string> values)
        {
            try
            {
                List<string> changes = camera.ApplyImaging(StreamSettings.ImageChoice(values));
                if (changes.Count > 0)
                    Toolbox.Log.LogError(nameof(EdgeRecBoschConnectionManager), "image settings from XProtect: {0} (not an error)", string.Join("; ", changes));
            }
            catch (Exception ex)
            {
                Toolbox.Log.LogError(nameof(EdgeRecBoschConnectionManager), "could not apply image settings: {0}", ex.Message);
            }
        }

        private static void ApplyStream(BoschCamera camera, bool main, Dictionary<string, string> values)
        {
            string text = string.Join(", ", values.Select(v => v.Key + "=" + v.Value));
            StreamChoice choice = StreamSettings.Choice(camera, main, values);
            if (choice == null) return; // only XProtect's own keys (resolution, edge storage): nothing for the camera
            try
            {
                List<string> changes = camera.ApplyStream(main, choice);
                Toolbox.Log.LogError(nameof(EdgeRecBoschConnectionManager), "stream settings from XProtect ({0}): {1} (not an error)",
                    text, changes.Count == 0 ? "already in effect" : string.Join("; ", changes));
            }
            catch (Exception ex)
            {
                Toolbox.Log.LogError(nameof(EdgeRecBoschConnectionManager), "could not apply stream settings {0}: {1}", text, ex.Message);
            }
        }

        public override void Close()
        {
            BoschCamera old;
            lock (_lock)
            {
                old = _camera;
                _camera = null;
                _connected = false;
            }

            // LastCamera keeps the data read on connect (device, profiles) for the configuration manager; only that data
            // is used from it after this, its connections are released here.
            old?.Dispose();
        }

        public override bool IsConnected
        {
            get
            {
                BoschCamera camera;
                bool refresh;
                lock (_lock)
                {
                    if (_camera == null || DateTime.UtcNow - _lastCheck < CheckPeriod) return _connected;
                    _lastCheck = DateTime.UtcNow;
                    refresh = DateTime.UtcNow - _lastRefresh > RefreshPeriod;
                    if (refresh) _lastRefresh = DateTime.UtcNow;
                    camera = _camera;
                }

                bool ok;
                try
                {
                    camera.Onvif.GetCameraUtc();
                    if (refresh)
                    {
                        camera.RefreshClock();
                        Recording = camera.GetRecordingInfo();
                    }

                    ok = true;
                }
                catch (Exception ex)
                {
                    Toolbox.Log.Trace("EdgeRec Bosch connection check failed: {0}", ex.Message);
                    ok = false;
                }

                lock (_lock)
                {
                    if (ReferenceEquals(camera, _camera)) _connected = ok;
                    return _connected;
                }
            }
        }
    }
}
