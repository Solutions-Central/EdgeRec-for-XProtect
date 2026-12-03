using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security;
using EdgeRecAxis.Client;
using VideoOS.Platform.DriverFramework.Data;
using VideoOS.Platform.DriverFramework.Data.Settings;
using VideoOS.Platform.DriverFramework.Exceptions;
using VideoOS.Platform.DriverFramework.Managers;
using VideoOS.Platform.DriverFramework.Utilities;

namespace EdgeRecAxisDriver
{
    /// <summary>Holds the HTTP client for one camera and checks every 15 s that EdgeRec Axis still answers.</summary>
    public class EdgeRecAxisConnectionManager : ConnectionManager
    {
        private static readonly TimeSpan CheckPeriod = TimeSpan.FromSeconds(15);
        private readonly object _lock = new object();
        private EdgeRecAxisClient _client;
        private bool _connected;
        private DateTime _lastCheck = DateTime.MinValue;
        private bool _watchingSettings;

        public EdgeRecAxisConnectionManager(EdgeRecAxisContainer container)
            : base(container)
        {
        }

        public EdgeStatus Status { get; private set; }

        public EdgeDevice Device { get; private set; }

        /// <summary>The camera's ImageSource.I0 parameters as read on the last connect (kept after Close).</summary>
        public IDictionary<string, string> CameraImageParams { get; private set; }

        /// <summary>EdgeRec Axis's recording stream settings as read on the last connect (kept after Close).</summary>
        public EdgeConfig StreamConfig { get; private set; }

        /// <summary>What the camera app records (people_vehicles, people, vehicles, continuous); null until read.</summary>
        public string RecordingMode => StreamConfig != null && StreamConfig.Values.TryGetValue("recording", out string mode) ? mode : null;

        public EdgeRecAxisClient Client
        {
            get
            {
                lock (_lock)
                {
                    return _client ?? throw new ConnectionLostException("not connected to EdgeRec Axis");
                }
            }
        }

        public override void Connect(Uri uri, string userName, SecureString password, ICollection<HardwareSetting> hardwareSettings)
        {
            Close();
            var client = new EdgeRecAxisClient(uri, new NetworkCredential(userName, password));
            try
            {
                // Installs, upgrades or starts EdgeRec Axis on the camera when needed (the driver ships the app).
                CameraAppInstaller.Ensure(client);
                Status = client.GetStatus();
                Device = client.GetDevice();
            }
            catch (EdgeAuthException)
            {
                client.Dispose();
                throw new AuthenticationException();
            }
            catch (Exception ex)
            {
                client.Dispose();
                Toolbox.Log.LogError(nameof(EdgeRecAxisConnectionManager), "EdgeRec Axis is not available on {0}: {1}", uri, ex.Message);
                throw new ConnectionLostException("EdgeRec Axis is not available on " + uri + ": " + ex.Message);
            }

            lock (_lock)
            {
                _client = client;
                _connected = true;
                _lastCheck = DateTime.UtcNow;
            }

            Toolbox.Log.Trace("EdgeRec Axis {0} connected on {1}: {2} {3}", Status.Version, uri, Device.ProductName, Device.SerialNumber);

            // Snapshot the camera's image settings before anything is applied: a newly added camera starts with
            // these values in XProtect (BuildDevices), so adding it never changes the picture.
            try
            {
                CameraImageParams = client.GetParameters(ImageSettings.Group);
            }
            catch (Exception ex)
            {
                Toolbox.Log.LogError(nameof(EdgeRecAxisConnectionManager), "could not read the camera's image settings: {0}", ex.Message);
            }

            try
            {
                StreamConfig = client.GetConfig();
            }
            catch (Exception ex)
            {
                Toolbox.Log.LogError(nameof(EdgeRecAxisConnectionManager), "could not read EdgeRec Axis's stream settings: {0}", ex.Message);
            }

            // Image settings are written to the camera only when XProtect reports a change (OnSettingsChanged).
            // Nothing is pushed on connect: right after a recording server restart the settings manager can answer
            // with field defaults instead of the stored values, which once rotated the camera to 0°.
            if (!_watchingSettings)
            {
                Container.SettingsManager.OnSettingsChanged += OnSettingsChanged;
                _watchingSettings = true;
            }
        }

        private void OnSettingsChanged(object sender, SettingsChangedEventArgs e)
        {
            string camera = Ids.Camera.ToString();
            var desired = e.Settings
                .OfType<DeviceSetting>()
                .Where(s => string.Equals(s.DeviceId, camera, StringComparison.OrdinalIgnoreCase) && ImageSettings.Find(s.Key) != null)
                .Select(s => new KeyValuePair<string, string>(s.Key, s.Value))
                .ToList();
            if (desired.Count > 0)
            {
                Toolbox.Log.LogError(nameof(EdgeRecAxisConnectionManager), "XProtect sent {0} image setting(s): {1} (not an error)",
                    desired.Count, string.Join(", ", desired.Select(d => d.Key + "=" + d.Value)));
                ApplyImageSettings(desired, "changed in XProtect");
            }

            IReadOnlyList<ImageSetting> streamDefs = StreamSettings.For(StreamConfig);
            IReadOnlyList<ImageSetting> subDefs = StreamSettings.ForSub(StreamConfig);
            var stream = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (StreamSetting s in e.Settings.OfType<StreamSetting>())
            {
                if (!string.Equals(s.DeviceId, camera, StringComparison.OrdinalIgnoreCase)) continue;
                IReadOnlyList<ImageSetting> defs = s.StreamId == Ids.VideoStream ? streamDefs : s.StreamId == Ids.SubStream ? subDefs : null;
                if (defs == null) continue;
                ImageSetting def = defs.FirstOrDefault(d => d.Key == s.Key);
                string value = def?.Normalize(s.Value);
                if (value != null) stream[def.Param] = value;
            }

            if (stream.Count > 0) ApplyStreamSettings(stream);
        }

        /// <summary>Sends stream/recording settings to EdgeRec Axis, which applies them all or none and saves them on the camera.</summary>
        private void ApplyStreamSettings(Dictionary<string, string> values)
        {
            string text = string.Join(", ", values.Select(v => v.Key + "=" + v.Value));
            try
            {
                EdgeConfig result = Client.SetConfig(values);
                StreamConfig = result;
                Toolbox.Log.LogError(nameof(EdgeRecAxisConnectionManager), "stream settings sent to EdgeRec Axis ({0}): {1} (not an error)",
                    result.Changed ? "applied" : "already in effect", text);
            }
            catch (Exception ex)
            {
                Toolbox.Log.LogError(nameof(EdgeRecAxisConnectionManager), "could not apply stream settings {0}: {1}", text, ex.Message);
            }
        }

        private void ApplyImageSettings(ICollection<KeyValuePair<string, string>> desired, string why)
        {
            if (desired.Count == 0) return;
            try
            {
                EdgeRecAxisClient client = Client;
                Dictionary<string, string> changes = ImageSettings.Differences(desired, client.GetParameters(ImageSettings.Group));
                if (changes.Count == 0) return;
                client.SetParameters(changes);
                Toolbox.Log.LogError(nameof(EdgeRecAxisConnectionManager), "image settings written to the camera ({0}): {1} (not an error)",
                    why, string.Join(", ", changes.Select(c => c.Key + "=" + c.Value)));
            }
            catch (Exception ex)
            {
                Toolbox.Log.LogError(nameof(EdgeRecAxisConnectionManager), "could not write image settings ({0}): {1}", why, ex.Message);
            }
        }

        public override void Close()
        {
            EdgeRecAxisClient old;
            lock (_lock)
            {
                old = _client;
                _client = null;
                _connected = false;
            }

            old?.Dispose();
        }

        public override bool IsConnected
        {
            get
            {
                EdgeRecAxisClient client;
                lock (_lock)
                {
                    if (_client == null || DateTime.UtcNow - _lastCheck < CheckPeriod) return _connected;
                    _lastCheck = DateTime.UtcNow;
                    client = _client;
                }

                bool ok;
                try
                {
                    Status = client.GetStatus();
                    ok = true;
                }
                catch (Exception ex)
                {
                    Toolbox.Log.Trace("EdgeRec Axis connection check failed: {0}", ex.Message);
                    ok = false;
                }

                lock (_lock)
                {
                    if (ReferenceEquals(client, _client)) _connected = ok;
                    return _connected;
                }
            }
        }
    }
}
