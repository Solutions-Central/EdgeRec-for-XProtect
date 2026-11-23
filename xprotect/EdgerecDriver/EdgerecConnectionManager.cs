using System;
using System.Collections.Generic;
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

        public EdgerecConnectionManager(EdgerecContainer container)
            : base(container)
        {
        }

        public EdgeStatus Status { get; private set; }

        public EdgeDevice Device { get; private set; }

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
