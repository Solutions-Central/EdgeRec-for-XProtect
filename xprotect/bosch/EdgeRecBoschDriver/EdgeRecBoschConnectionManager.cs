using System;
using System.Collections.Generic;
using System.Net;
using System.Security;
using EdgeRecBosch.Client;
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
        private BoschCamera _camera;
        private bool _connected;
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

            lock (_lock)
            {
                _camera = camera;
                _connected = true;
                _lastCheck = DateTime.UtcNow;
                _lastRefresh = DateTime.UtcNow;
                LastCamera = camera;
            }

            Toolbox.Log.LogError(nameof(EdgeRecBoschConnectionManager),
                "connected to {0} {1} firmware {2} on {3}: main stream {4}, sub stream {5}, SD recording {6} {7}..{8}, camera UTC offset {9} (not an error)",
                camera.Device.Manufacturer, camera.Device.Model, camera.Device.FirmwareVersion, login.BaseUrl, camera.Main, camera.Sub,
                Recording.Status, Recording.EarliestUtc?.ToString("o") ?? "-", Recording.LatestUtc?.ToString("o") ?? "-", camera.UtcOffset);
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
