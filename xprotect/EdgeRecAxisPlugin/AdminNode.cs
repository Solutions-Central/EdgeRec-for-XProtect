using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using VideoOS.Platform;
using VideoOS.Platform.Admin;
using VideoOS.Platform.ConfigurationItems;

namespace EdgeRecAxis.Setup
{
    /// <summary>The EdgeRec Axis cameras on the site (camera id, XProtect name, enabled).</summary>
    internal static class EdgeRecCameras
    {
        public static List<(string Id, string Name, bool Enabled)> List()
        {
            var site = new ManagementServer(EnvironmentManager.Instance.MasterSite.ServerId);
            var result = new List<(string, string, bool)>();
            foreach (Hardware hw in EdgeRecAxisProfile.EdgeRecAxisHardware(site))
            {
                foreach (Camera c in hw.CameraFolder.Cameras)
                    result.Add((c.Id, c.DisplayName, hw.Enabled && c.Enabled));
            }

            return result.OrderBy(c => c.Item2, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        public static CameraStatus Read((string Id, string Name, bool Enabled) camera)
        {
            if (!camera.Enabled) return new CameraStatus { CameraId = camera.Id, Name = camera.Name, Error = "disabled in XProtect" };
            try
            {
                return CameraStatus.From(camera.Id, camera.Name, true, DriverCommandClient.Status(camera.Id));
            }
            catch (Exception ex)
            {
                return new CameraStatus { CameraId = camera.Id, Name = camera.Name, Enabled = true, Error = ex.Message };
            }
        }

        /// <summary>A small SD card symbol for the tree.</summary>
        public static Image Icon()
        {
            var bmp = new Bitmap(16, 16);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                var card = new[] { new Point(4, 1), new Point(13, 1), new Point(13, 15), new Point(2, 15), new Point(2, 4) };
                using (var fill = new SolidBrush(Color.FromArgb(0, 122, 204))) g.FillPolygon(fill, card);
                using (var line = new Pen(Color.White, 1)) for (int x = 6; x <= 11; x += 2) g.DrawLine(line, x, 3, x, 6);
            }

            return bmp;
        }
    }

    /// <summary>The "EdgeRec" node under Devices: lists the EdgeRec Axis cameras; read-only (cameras are added as hardware).</summary>
    internal sealed class EdgeRecItemManager : ItemManager
    {
        public static readonly Guid Kind = new Guid("b6d1a1f0-7c55-4c2e-9d0b-3a8f6e2c1d47");

        private CameraDetailControl _detail;

        public override void Init()
        {
        }

        public override void Close()
        {
        }

        public override string GetItemName() => "EdgeRec camera";

        public override bool IsContextMenuValid(string command) => false;

        public override List<Item> GetItems()
        {
            ServerId server = EnvironmentManager.Instance.MasterSite.ServerId;
            return EdgeRecCameras.List()
                .Select(c => new Item(new FQID(server, Guid.Empty, new Guid(c.Id), FolderType.No, Kind), c.Name))
                .ToList();
        }

        public override List<Item> GetItems(Item parentItem) => GetItems();

        public override Item GetItem(FQID fqid) => GetItems().FirstOrDefault(i => i.FQID.ObjectId == fqid.ObjectId);

        public override ItemNodeUserControl GenerateOverviewUserControl() => new EdgeRecOverviewControl();

        public override UserControl GenerateDetailUserControl() => _detail = new CameraDetailControl();

        public override void FillUserControl(Item item) => _detail?.Show(item.FQID.ObjectId.ToString(), item.Name);

        public override void ClearUserControl() => _detail?.Clear();

        public override void ReleaseUserControl()
        {
            _detail?.Dispose();
            _detail = null;
        }

        public override bool ValidateAndSaveUserControl() => true;
    }

    /// <summary>Shared by the overview and the detail page: download the latest release once, install it on cameras.</summary>
    internal static class Updater
    {
        private static readonly object Lock = new object();
        private static Release _release;
        private static byte[] _package;

        public static Release Latest(bool refresh)
        {
            lock (Lock)
            {
                if (_release == null || refresh)
                {
                    _release = ReleaseFeed.Latest();
                    _package = null;
                }

                return _release;
            }
        }

        public static string Update(string cameraId, Action<string> progress)
        {
            Release release = Latest(false);
            byte[] package;
            lock (Lock)
            {
                if (_package == null)
                {
                    progress("downloading " + release.Version);
                    _package = ReleaseFeed.Download(release);
                }

                package = _package;
            }

            return DriverCommandClient.Install(cameraId, release.PackageName, package, progress);
        }

        public static bool Confirm(IWin32Window owner, int cameras, Release release) =>
            MessageBox.Show(owner,
                "Install EdgeRec Axis " + release.Version + " on " + cameras + " camera(s)?\n\nEach camera's live video and recording pause for about 30 seconds while its app restarts. Settings and recordings are kept.",
                "EdgeRec Axis update", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK;
    }

    /// <summary>The EdgeRec node's page: every EdgeRec Axis camera with its app, SD card and recording time; updates.</summary>
    internal sealed class EdgeRecOverviewControl : ItemNodeUserControl
    {
        private readonly DataGridView _grid = new DataGridView();
        private readonly Label _release = new Label { AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
        private readonly Label _state = new Label { AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
        private readonly Button _refresh = new Button { Text = "Refresh", AutoSize = true };
        private readonly Button _check = new Button { Text = "Check for updates", AutoSize = true };
        private readonly Button _updateSelected = new Button { Text = "Update selected", AutoSize = true };
        private readonly Button _updateAll = new Button { Text = "Update all", AutoSize = true };
        private List<CameraStatus> _cameras = new List<CameraStatus>();
        private bool _busy;

        public EdgeRecOverviewControl()
        {
            Dock = DockStyle.Fill;
            var title = new Label { Text = "EdgeRec Axis cameras", AutoSize = true, Font = new Font(Font.FontFamily, Font.Size + 3, FontStyle.Bold) };
            var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
            buttons.Controls.AddRange(new Control[] { _refresh, _check, _updateSelected, _updateAll, _release });

            _grid.Dock = DockStyle.Fill;
            _grid.ReadOnly = true;
            _grid.AllowUserToAddRows = false;
            _grid.AllowUserToDeleteRows = false;
            _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _grid.MultiSelect = true;
            _grid.RowHeadersVisible = false;
            _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.AllCells;
            foreach (string column in new[] { "Camera", "Address", "App", "Live streams (main / small)", "SD card used", "SD card available", "Card life", "Oldest recording", "Recording time on card", "Update" })
                _grid.Columns.Add(column.Replace(" ", string.Empty), column);

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(8) };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(title, 0, 0);
            layout.Controls.Add(buttons, 0, 1);
            layout.Controls.Add(_grid, 0, 2);
            layout.Controls.Add(_state, 0, 3);
            Controls.Add(layout);

            _refresh.Click += (s, e) => RefreshAll();
            _check.Click += (s, e) => CheckForUpdates(true);
            _updateSelected.Click += (s, e) => Update(_grid.SelectedRows.Cast<DataGridViewRow>().Select(r => _cameras[r.Index]).ToList());
            _updateAll.Click += (s, e) => Update(_cameras.Where(c => c.Error == null).ToList());
        }

        public override void Init(Item item)
        {
            RefreshAll();
            CheckForUpdates(false);
        }

        public override void Close()
        {
        }

        private void RefreshAll()
        {
            if (_busy) return;
            SetBusy(true, "Reading the EdgeRec Axis cameras...");
            Task.Run(() =>
            {
                List<(string, string, bool)> list = EdgeRecCameras.List();
                return list.AsParallel().AsOrdered().WithDegreeOfParallelism(8).Select(EdgeRecCameras.Read).ToList();
            }).ContinueWith(t => UI(() =>
            {
                if (t.IsFaulted)
                {
                    SetBusy(false, "Could not read the cameras: " + t.Exception.GetBaseException().Message);
                    return;
                }

                _cameras = t.Result;
                _grid.Rows.Clear();
                foreach (CameraStatus c in _cameras) _grid.Rows.Add(Cells(c, string.Empty));
                SetBusy(false, _cameras.Count + " EdgeRec Axis camera(s), read " + DateTime.Now.ToString("T"));
            }));
        }

        private void CheckForUpdates(bool refresh)
        {
            _release.Text = "Checking GitHub for the latest release...";
            Task.Run(() => Updater.Latest(refresh)).ContinueWith(t => UI(() =>
            {
                if (t.IsFaulted)
                {
                    _release.Text = "Latest release unknown (" + t.Exception.GetBaseException().Message + ")";
                    return;
                }

                int older = _cameras.Count(c => c.AppVersion != null && c.AppVersion < t.Result.Version);
                _release.Text = "Latest release: " + t.Result.Version + (older > 0 ? ", " + older + " camera(s) can be updated" : ", all cameras up to date");
            }));
        }

        private void Update(List<CameraStatus> targets)
        {
            if (_busy || targets.Count == 0) return;
            Release release;
            try
            {
                release = Updater.Latest(false);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "The latest release could not be read from GitHub: " + ex.Message, "EdgeRec Axis update", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (!Updater.Confirm(this, targets.Count, release)) return;
            SetBusy(true, "Updating " + targets.Count + " camera(s) to " + release.Version + "...");
            Task.Run(() => Parallel.ForEach(targets, new ParallelOptions { MaxDegreeOfParallelism = 4 }, c =>
            {
                string result;
                try
                {
                    result = Updater.Update(c.CameraId, p => SetUpdateCell(c.CameraId, p));
                }
                catch (Exception ex)
                {
                    result = "failed: " + ex.Message;
                }

                SetUpdateCell(c.CameraId, result);
            })).ContinueWith(t => UI(() =>
            {
                SetBusy(false, "Update finished " + DateTime.Now.ToString("T"));
                RefreshAll();
            }));
        }

        private void SetUpdateCell(string cameraId, string text) => UI(() =>
        {
            int i = _cameras.FindIndex(c => c.CameraId == cameraId);
            if (i >= 0 && i < _grid.Rows.Count) _grid.Rows[i].Cells[_grid.Columns.Count - 1].Value = text;
        });

        private static object[] Cells(CameraStatus c, string update) => c.Error != null
            ? new object[] { c.Name, c.Address, c.Error, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, update }
            : new object[] { c.Name, c.Address, c.AppText, c.LiveStreams, c.SdUsedText, c.SdFreeText, c.CardLifeText, c.OldestText, c.RetentionText, update };

        private void SetBusy(bool busy, string text)
        {
            _busy = busy;
            _refresh.Enabled = _check.Enabled = _updateSelected.Enabled = _updateAll.Enabled = !busy;
            _state.Text = text;
        }

        private void UI(Action action)
        {
            if (IsDisposed) return;
            if (InvokeRequired) BeginInvoke(action);
            else action();
        }
    }

    /// <summary>One camera's page: its details and an update button.</summary>
    internal sealed class CameraDetailControl : UserControl
    {
        private readonly TableLayoutPanel _table = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Padding = new Padding(8) };
        private readonly Button _update = new Button { Text = "Update this camera", AutoSize = true, Enabled = false };
        private readonly Label _result = new Label { AutoSize = true, Padding = new Padding(8) };
        private string _cameraId;
        private string _name;

        public CameraDetailControl()
        {
            var bottom = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8, 0, 8, 0) };
            bottom.Controls.AddRange(new Control[] { _update, _result });
            Controls.Add(bottom);
            Controls.Add(_table);
            _update.Click += (s, e) => UpdateCamera();
        }

        public void Show(string cameraId, string name)
        {
            _cameraId = cameraId;
            _name = name;
            Fill(new[] { ("Camera", name), ("Status", "reading...") });
            _update.Enabled = false;
            Task.Run(() => EdgeRecCameras.Read((cameraId, name, true))).ContinueWith(t => UI(() =>
            {
                if (_cameraId != cameraId) return;
                CameraStatus c = t.Result;
                if (c.Error != null)
                {
                    Fill(new[] { ("Camera", name), ("Status", c.Error) });
                    return;
                }

                Fill(new[]
                {
                    ("Camera", c.Name), ("Product", c.Product), ("Address", c.Address), ("AXIS OS", c.Firmware),
                    ("EdgeRec Axis app", c.AppText), ("Shipped with the driver", c.ShippedVersion?.ToString() ?? "-"),
                    ("Live streams (main / small)", c.LiveStreams), ("Recording now", c.RecordingNow ? "yes" : "no"),
                    ("SD card used", c.SdUsedText), ("SD card available", c.SdFreeText), ("Card life", c.CardLifeText),
                    ("Oldest recording", c.OldestText), ("Recording time on card", c.RetentionText),
                });
                _update.Enabled = true;
            }));
        }

        public void Clear()
        {
            _cameraId = null;
            Fill(new (string, string)[0]);
            _result.Text = string.Empty;
        }

        private void UpdateCamera()
        {
            Release release;
            try
            {
                release = Updater.Latest(true);
            }
            catch (Exception ex)
            {
                _result.Text = "The latest release could not be read from GitHub: " + ex.Message;
                return;
            }

            if (!Updater.Confirm(this, 1, release)) return;
            string cameraId = _cameraId, name = _name;
            _update.Enabled = false;
            Task.Run(() => Updater.Update(cameraId, p => UI(() => _result.Text = p))).ContinueWith(t => UI(() =>
            {
                _result.Text = t.IsFaulted ? "failed: " + t.Exception.GetBaseException().Message : t.Result;
                if (_cameraId == cameraId) Show(cameraId, name);
            }));
        }

        private void Fill(IEnumerable<(string Name, string Value)> rows)
        {
            _table.SuspendLayout();
            _table.Controls.Clear();
            _table.RowStyles.Clear();
            int r = 0;
            foreach ((string n, string v) in rows)
            {
                _table.Controls.Add(new Label { Text = n, AutoSize = true, Font = new Font(Font, FontStyle.Bold), Padding = new Padding(0, 3, 12, 3) }, 0, r);
                _table.Controls.Add(new Label { Text = v, AutoSize = true, Padding = new Padding(0, 3, 0, 3) }, 1, r);
                r++;
            }

            _table.ResumeLayout();
        }

        private void UI(Action action)
        {
            if (IsDisposed) return;
            if (InvokeRequired) BeginInvoke(action);
            else action();
        }
    }
}
