using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using VideoOS.Platform;
using VideoOS.Platform.Admin;
using VideoOS.Platform.Background;
using VideoOS.Platform.ConfigurationItems;
using VideoOS.Platform.Messaging;

namespace EdgeRec.Plugin
{
    /// <summary>
    /// The EdgeRec plug-in, for every EdgeRec camera family. In the Event Server it gives every camera and metadata device on
    /// an EdgeRec driver its XProtect settings (EdgeRec Axis: <see cref="EdgeRecAxisProfile"/>) once, when it first appears,
    /// and turns on adaptive streaming in the Smart Client profiles once. In the Management Client it adds the "EdgeRec" node under Devices:
    /// every EdgeRec camera with storage, recording history and health, each product with its camera app updates
    /// (from the GitHub releases), each camera's page, and reports (see <see cref="EdgeRecTree"/>).
    /// </summary>
    public class EdgeRecPluginDefinition : PluginDefinition
    {
        private static readonly Guid PluginId = new Guid("059e9ce8-01d2-4703-a073-87408568345a");
        private readonly List<BackgroundPlugin> _background = new List<BackgroundPlugin> { new EdgeRecSetupBackgroundPlugin() };
        private List<ItemNode> _nodes = new List<ItemNode>();
        private Image _icon;

        public override Guid Id => PluginId;

        public override string Name => "EdgeRec";

        public override string Manufacturer => "Solutions Central";

        public override string VersionString => typeof(EdgeRecPluginDefinition).Assembly.GetName().Version.ToString();

        public override Image Icon => _icon ?? (_icon = EdgeRecTree.BrandIcon);

        public override List<BackgroundPlugin> BackgroundPlugins => _background;

        public override List<ItemNode> ItemNodes => _nodes;

        public override void Init()
        {
            if (EnvironmentManager.Instance.EnvironmentType != EnvironmentType.Administration) return;
            Ui.PageBase.Diagnostics = text => EnvironmentManager.Instance.Log(false, "EdgeRec", text);
            Ui.PageBase.Verbose = false; // true writes every load step to the log (to check a host's call order)
            _nodes = EdgeRecTree.Nodes();
        }

        public override void Close()
        {
        }
    }

    public class EdgeRecSetupBackgroundPlugin : BackgroundPlugin
    {
        private const string Where = "EdgeRecSetup";

        /// <summary>Marker in the list of applied items: the Smart Client profile defaults were set.</summary>
        private const string SmartClientDefaults = "smartclient-profiles:adaptive-streaming";

        /// <summary>A device is set up this long after it first appears, so the Add Hardware wizard has finished with it.</summary>
        private static readonly TimeSpan Settle = TimeSpan.FromSeconds(30);

        /// <summary>Scans this often even without a configuration-change message.</summary>
        private static readonly TimeSpan Fallback = TimeSpan.FromMinutes(5);

        private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(20);

        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly Dictionary<string, DateTime> _firstSeen = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private AppliedDevices _applied;
        private object _receiver;
        private Thread _thread;
        private volatile bool _stopping;

        public override Guid Id { get; } = new Guid("161d8e15-5294-43cb-8f7c-41367b2ac275");

        public override string Name => "EdgeRec setup";

        public override List<EnvironmentType> TargetEnvironments => new List<EnvironmentType> { EnvironmentType.Service };

        public override void Init()
        {
            string data = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            string file = Path.Combine(data, "EdgeRec", "setup-applied.txt");
            CarryOver(Path.Combine(data, "EdgeRecAxis", "setup-applied.txt"), file);
            _applied = new AppliedDevices(file);
            _receiver = EnvironmentManager.Instance.RegisterReceiver(
                OnConfigurationChanged,
                new MessageIdFilter(MessageId.System.SystemConfigurationChangedIndication));
            _thread = new Thread(Run) { IsBackground = true, Name = "EdgeRec setup" };
            _thread.Start();
            Log(false, "started; {0} device(s) already set up", _applied.Count);
        }

        public override void Close()
        {
            _stopping = true;
            _wake.Set();
            if (_receiver != null) EnvironmentManager.Instance.UnRegisterReceiver(_receiver);
            _receiver = null;
            _thread?.Join(TimeSpan.FromSeconds(10));
        }

        /// <summary>
        /// Before 0.8 (plug-in "EdgeRec Axis") the list of set-up devices was in ProgramData\EdgeRecAxis; it is copied over
        /// once, so no device is set up a second time.
        /// </summary>
        private static void CarryOver(string old, string file)
        {
            try
            {
                if (File.Exists(file) || !File.Exists(old)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.Copy(old, file);
                Log(false, "carried over the list of set-up devices from {0}", old);
            }
            catch (Exception ex)
            {
                Log(true, "could not carry over {0}: {1}", old, ex.Message);
            }
        }

        private static void Log(bool error, string text, params object[] args) =>
            EnvironmentManager.Instance.Log(error, Where, args.Length == 0 ? text : string.Format(text, args));

        private object OnConfigurationChanged(Message message, FQID destination, FQID sender)
        {
            _wake.Set();
            return null;
        }

        private void Run()
        {
            if (_wake.WaitOne(StartDelay) && _stopping) return;
            bool startup = true;
            while (!_stopping)
            {
                bool pending = false;
                try
                {
                    pending = Scan(startup);
                    startup = false;
                }
                catch (Exception ex)
                {
                    Log(true, "scan failed: {0}", ex.Message);
                }

                _wake.WaitOne(pending ? Settle : Fallback);
            }
        }

        /// <summary>Sets up devices that have settled. True if some device is still waiting to settle.</summary>
        private bool Scan(bool startup)
        {
            var site = new ManagementServer(EnvironmentManager.Instance.MasterSite.ServerId);
            DateTime now = DateTime.UtcNow;
            bool pending = false;
            // Once per installation, so an administrator can still change it later.
            if (!_applied.Contains(SmartClientDefaults))
            {
                List<string> changes = EdgeRecAxisProfile.EnableAdaptiveStreaming(site, false);
                _applied.Add(SmartClientDefaults);
                Log(false, "Smart Client profiles: {0}", changes.Count == 0 ? "adaptive streaming already on and unlocked" : string.Join(", ", changes));
            }

            foreach (Hardware hw in EdgeRecAxisProfile.EdgeRecAxisHardware(site))
            {
                foreach (Camera camera in hw.CameraFolder.Cameras)
                    pending |= Handle(camera.Id, camera.DisplayName, "camera", startup, now, dry => EdgeRecAxisProfile.ApplyCamera(camera, dry));
                foreach (Metadata metadata in hw.MetadataFolder.Metadatas)
                    pending |= Handle(metadata.Id, metadata.DisplayName, "metadata", startup, now, dry => EdgeRecAxisProfile.ApplyMetadata(metadata, dry));
            }

            return pending;
        }

        private bool Handle(string id, string name, string kind, bool startup, DateTime now, Func<bool, List<string>> apply)
        {
            if (_applied.Contains(id)) return false;

            // Devices already there when the Event Server starts need no settling; new ones get the wizard's time.
            if (!_firstSeen.TryGetValue(id, out DateTime seen))
            {
                seen = startup ? now - Settle : now;
                _firstSeen[id] = seen;
            }

            if (now - seen < Settle) return true;

            try
            {
                List<string> changes = apply(false);
                _applied.Add(id);
                Log(false, "{0} '{1}' ({2}): {3}", kind, name, id, changes.Count == 0 ? "already set up" : string.Join(", ", changes));
            }
            catch (Exception ex)
            {
                Log(true, "{0} '{1}' ({2}): setup failed, will retry: {3}", kind, name, id, ex.Message);
            }

            return false;
        }

        /// <summary>Ids of devices already set up, kept in a file so a device is set up only once.</summary>
        private sealed class AppliedDevices
        {
            private readonly string _path;
            private readonly HashSet<string> _ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public AppliedDevices(string path)
            {
                _path = path;
                try
                {
                    if (File.Exists(path))
                    {
                        foreach (string line in File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0))
                            _ids.Add(line);
                    }
                }
                catch (Exception ex)
                {
                    Log(true, "cannot read {0}: {1}", path, ex.Message);
                }
            }

            public int Count => _ids.Count;

            public bool Contains(string id) => _ids.Contains(id);

            public void Add(string id)
            {
                if (!_ids.Add(id)) return;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_path));
                    File.AppendAllText(_path, id + Environment.NewLine);
                }
                catch (Exception ex)
                {
                    Log(true, "cannot write {0}: {1}", _path, ex.Message);
                }
            }
        }
    }
}
