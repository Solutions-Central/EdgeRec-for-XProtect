using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using VideoOS.Platform;
using VideoOS.Platform.ConfigurationItems;

namespace EdgeRecAxis.Setup
{
    /// <summary>An EdgeRec camera as XProtect has it configured.</summary>
    public sealed class FleetCamera
    {
        public string Id { get; set; }

        public string Name { get; set; }

        public bool Enabled { get; set; }

        public EdgeRecProduct Product { get; set; }

        public string RecordingServer { get; set; }
    }

    /// <summary>The EdgeRec cameras read at one time, with what the pages compute from them.</summary>
    public sealed class FleetSnapshot
    {
        public FleetSnapshot(IEnumerable<CameraStatus> cameras, DateTime readAt)
        {
            Cameras = cameras.ToList();
            ReadAt = readAt;
        }

        public List<CameraStatus> Cameras { get; }

        public DateTime ReadAt { get; }

        public FleetSnapshot Where(Func<CameraStatus, bool> filter) => new FleetSnapshot(Cameras.Where(filter), ReadAt);
    }

    /// <summary>
    /// Reads the EdgeRec cameras: which ones XProtect has (configuration API) and each one's status and recording history
    /// (driver commands through its recording server). Results are kept for a minute so moving around the tree is quick.
    /// </summary>
    public static class Fleet
    {
        /// <summary>History the pages show: the last 30 local days, by the hour.</summary>
        public const int HistoryDays = 30;

        private static readonly TimeSpan ListAge = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan StatusAge = TimeSpan.FromSeconds(60);
        private static readonly object ListLock = new object();
        private static readonly ConcurrentDictionary<string, CameraStatus> Statuses = new ConcurrentDictionary<string, CameraStatus>(StringComparer.OrdinalIgnoreCase);
        private static List<FleetCamera> _list;
        private static DateTime _listAt;

        /// <summary>Every camera on an EdgeRec driver, by product and name.</summary>
        public static List<FleetCamera> List(bool refresh = false)
        {
            lock (ListLock)
            {
                if (_list != null && !refresh && DateTime.UtcNow - _listAt < ListAge) return _list;
                var site = new ManagementServer(EnvironmentManager.Instance.MasterSite.ServerId);
                var result = new List<FleetCamera>();
                foreach (RecordingServer rs in site.RecordingServerFolder.RecordingServers)
                {
                    foreach (Hardware hw in rs.HardwareFolder.Hardwares)
                    {
                        EdgeRecProduct product = EdgeRecProduct.All.FirstOrDefault(p => p.Uses(hw));
                        if (product == null) continue;
                        foreach (Camera c in hw.CameraFolder.Cameras)
                        {
                            result.Add(new FleetCamera { Id = c.Id, Name = c.DisplayName, Enabled = hw.Enabled && c.Enabled, Product = product, RecordingServer = rs.DisplayName });
                        }
                    }
                }

                _list = result
                    .OrderBy(c => EdgeRecProduct.All.ToList().IndexOf(c.Product))
                    .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
                _listAt = DateTime.UtcNow;
                return _list;
            }
        }

        /// <summary>The site's name as the Management Client shows it (the management server's name); null if unknown.</summary>
        public static string SiteName()
        {
            try
            {
                var site = new ManagementServer(EnvironmentManager.Instance.MasterSite.ServerId);
                return string.IsNullOrEmpty(site.DisplayName) ? site.Name : site.DisplayName;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>The list as last read, without asking XProtect; null before the first read.</summary>
        public static List<FleetCamera> ListIfRead()
        {
            lock (ListLock) return _list;
        }

        /// <summary>The status last read for a camera, however old; null if never read.</summary>
        public static CameraStatus Cached(string cameraId) => cameraId != null && Statuses.TryGetValue(cameraId, out CameraStatus c) ? c : null;

        /// <summary>Reads the cameras that pass <paramref name="filter"/> (eight at a time); reuses reads under a minute old unless refreshing.</summary>
        public static FleetSnapshot Load(Func<FleetCamera, bool> filter, bool refresh, Action<int, int> progress = null)
        {
            List<FleetCamera> cameras = List(refresh).Where(filter ?? (_ => true)).ToList();
            int done = 0;
            List<CameraStatus> statuses = cameras
                .AsParallel().AsOrdered().WithDegreeOfParallelism(8)
                .Select(c =>
                {
                    CameraStatus s = Read(c, refresh);
                    progress?.Invoke(System.Threading.Interlocked.Increment(ref done), cameras.Count);
                    return s;
                })
                .ToList();
            return new FleetSnapshot(statuses, DateTime.Now);
        }

        /// <summary>One camera's status and history; never throws (a failure is in the status).</summary>
        public static CameraStatus Read(FleetCamera camera, bool refresh)
        {
            if (!refresh && Statuses.TryGetValue(camera.Id, out CameraStatus cached) && DateTime.Now - cached.ReadAt < StatusAge) return cached;
            CameraStatus status;
            if (!camera.Enabled)
            {
                status = CameraStatus.Failed(camera.Id, camera.Name, false, camera.Product, null);
            }
            else
            {
                try
                {
                    status = CameraStatus.From(camera.Id, camera.Name, true, DriverCommandClient.Status(camera.Product, camera.Id), camera.Product);
                }
                catch (Exception ex)
                {
                    status = CameraStatus.Failed(camera.Id, camera.Name, true, camera.Product, ex.Message);
                }

                if (status.Error == null && status.AppAnswered)
                {
                    try
                    {
                        DateTime from = CameraHistory.RequestStartUtc(DateTime.Now, HistoryDays);
                        status.History = CameraHistory.From(DriverCommandClient.Stats(camera.Product, camera.Id, from, CameraHistory.HourSeconds, CameraHistory.HoursUntilNow(from)));
                    }
                    catch (Exception ex)
                    {
                        status.HistoryError = Ui.Fmt.Sentence(ex.Message);
                    }
                }
            }

            status.RecordingServer = camera.RecordingServer ?? string.Empty;
            status.ReadAt = DateTime.Now;
            Statuses[camera.Id] = status;
            return status;
        }
    }
}
