using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security;
using Edgerec.Client;
using VideoOS.Platform.DriverFramework.Data;
using VideoOS.Platform.DriverFramework.Data.Settings;
using VideoOS.Platform.DriverFramework.Exceptions;
using VideoOS.Platform.DriverFramework.Managers;
using VideoOS.Platform.DriverFramework.Utilities;

namespace EdgerecDriver
{
    /// <summary>Holds the HTTP client for one camera and checks every 15 s that edgerec still answers.</summary>
    public class EdgerecConnectionManager : ConnectionManager
    {
        private static readonly TimeSpan CheckPeriod = TimeSpan.FromSeconds(15);
        private readonly object _lock = new object();
        private EdgerecClient _client;
        private bool _connected;
        private DateTime _lastCheck = DateTime.MinValue;
        private bool _watchingSettings;

        public EdgerecConnectionManager(EdgerecContainer container)
            : base(container)
        {
        }

        public EdgeStatus Status { get; private set; }

        public EdgeDevice Device { get; private set; }

        /// <summary>The camera's ImageSource.I0 parameters as read on the last connect (kept after Close).</summary>
        public IDictionary<string, string> CameraImageParams { get; private set; }

        public EdgerecClient Client
        {
            get
            {
                lock (_lock)
                {
                    return _client ?? throw new ConnectionLostException("not connected to edgerec");
                }
            }
        }

        public override void Connect(Uri uri, string userName, SecureString password, ICollection<HardwareSetting> hardwareSettings)
        {
            Close();
            var client = new EdgerecClient(uri, new NetworkCredential(userName, password));
            try
            {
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
                Toolbox.Log.LogError(nameof(EdgerecConnectionManager), "edgerec not reachable on {0}: {1}", uri, ex.Message);
                throw new ConnectionLostException("edgerec not reachable on " + uri + ": " + ex.Message);
            }

            lock (_lock)
            {
                _client = client;
                _connected = true;
                _lastCheck = DateTime.UtcNow;
            }

            Toolbox.Log.Trace("edgerec {0} connected on {1}: {2} {3}", Status.Version, uri, Device.ProductName, Device.SerialNumber);

            // Snapshot the camera's image settings before anything is applied: a newly added camera starts with
            // these values in XProtect (BuildDevices), so adding it never changes the picture.
            try
            {
                CameraImageParams = client.GetParameters(ImageSettings.Group);
            }
            catch (Exception ex)
            {
                Toolbox.Log.LogError(nameof(EdgerecConnectionManager), "could not read the camera's image settings: {0}", ex.Message);
            }

            if (!_watchingSettings)
            {
                Container.SettingsManager.OnSettingsChanged += OnSettingsChanged;
                _watchingSettings = true;
            }

            ApplyStoredImageSettings();
        }

        /// <summary>After (re)connecting, makes the camera match the image settings XProtect holds.</summary>
        private void ApplyStoredImageSettings()
        {
            var desired = new List<KeyValuePair<string, string>>();
            foreach (ImageSetting s in ImageSettings.All)
            {
                try
                {
                    DeviceSetting stored = Container.SettingsManager.GetSetting(new DeviceSetting(s.Key, Ids.Camera.ToString(), string.Empty));
                    if (!string.IsNullOrEmpty(stored?.Value)) desired.Add(new KeyValuePair<string, string>(s.Key, stored.Value));
                }
                catch (Exception)
                {
                    // not stored yet (hardware being added): nothing to apply
                }
            }

            ApplyImageSettings(desired, "on connect");
        }

        private void OnSettingsChanged(object sender, SettingsChangedEventArgs e)
        {
            string camera = Ids.Camera.ToString();
            var desired = e.Settings
                .OfType<DeviceSetting>()
                .Where(s => string.Equals(s.DeviceId, camera, StringComparison.OrdinalIgnoreCase) && ImageSettings.Find(s.Key) != null)
                .Select(s => new KeyValuePair<string, string>(s.Key, s.Value))
                .ToList();
            if (desired.Count > 0) ApplyImageSettings(desired, "changed in XProtect");
        }

        private void ApplyImageSettings(ICollection<KeyValuePair<string, string>> desired, string why)
        {
            if (desired.Count == 0) return;
            try
            {
                EdgerecClient client = Client;
                Dictionary<string, string> changes = ImageSettings.Differences(desired, client.GetParameters(ImageSettings.Group));
                if (changes.Count == 0) return;
                client.SetParameters(changes);
                Toolbox.Log.LogError(nameof(EdgerecConnectionManager), "image settings written to the camera ({0}): {1} (not an error)",
                    why, string.Join(", ", changes.Select(c => c.Key + "=" + c.Value)));
            }
            catch (Exception ex)
            {
                Toolbox.Log.LogError(nameof(EdgerecConnectionManager), "could not write image settings ({0}): {1}", why, ex.Message);
            }
        }

        public override void Close()
        {
            EdgerecClient old;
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
                EdgerecClient client;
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
                    Toolbox.Log.Trace("edgerec connection check failed: {0}", ex.Message);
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
