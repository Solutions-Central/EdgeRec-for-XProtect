using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using EdgeRec.Plugin.Ui;

namespace EdgeRec.Plugin.Views
{
    /// <summary>A product's page (EdgeRec Axis): its cameras with versions and streams, and camera app updates from GitHub.</summary>
    internal sealed class ProductPage : PageBase
    {
        private readonly PageHeader _header = new PageHeader();
        private readonly Banner _banner = new Banner();
        private readonly RowPanel _tiles = new RowPanel(170, 4);
        private readonly StatTile _cameras = new StatTile();
        private readonly StatTile _online = new StatTile();
        private readonly StatTile _upToDate = new StatTile();
        private readonly StatTile _attention = new StatTile();
        private readonly UpdatesCard _updates = new UpdatesCard();
        private readonly TableCard _table = new TableCard();
        private readonly UiButton _refresh;
        private readonly UiButton _report;
        private readonly Dictionary<string, (string Text, double? Progress)> _progress = new Dictionary<string, (string, double?)>();
        private EdgeRecProduct _product = EdgeRecProduct.Axis;
        private FleetSnapshot _snapshot = new FleetSnapshot(new CameraStatus[0], DateTime.Now);
        private string _releaseError;
        private bool _checking;
        private bool _updating;

        public ProductPage()
        {
            _refresh = _header.AddButton("Refresh");
            _report = _header.AddButton("Create Report…");
            _tiles.Controls.AddRange(new Control[] { _cameras, _online, _upToDate, _attention });
            _table.Grid.MultiSelect = true;
            _table.AddColumn("Status", 90, 80, TableCard.StatusKind);
            _table.AddColumn("Camera", 130, 130, bold: true);
            _table.AddColumn("Model", 110, 100);
            _table.AddColumn("Address", 90, 80);
            _table.AddColumn("Firmware", 80, 70);
            _table.AddColumn("App Version", 110, 100, TableCard.BadgeKind);
            _table.AddColumn("Main Stream", 150, 130);
            _table.AddColumn("Low-Resolution Stream", 150, 130);
            _table.AddColumn("Recording", 120, 100);
            _table.AddColumn("Update", 110, 110, TableCard.ProgressKind);
            Content.Controls.AddRange(new Control[] { _header, _banner, _tiles, _updates, _table });
            _refresh.Click += (s, e) =>
            {
                Reload(true);
                CheckForUpdates(true);
            };
            _report.Click += (s, e) => ReportDialog.Open(this, _snapshot, ReportDialog.Scopes(_snapshot, _product, null));
            _updates.Check.Click += (s, e) => CheckForUpdates(true);
            _updates.UpdateSelected.Click += (s, e) => Update(SelectedCameras());
            _updates.UpdateAll.Click += (s, e) => Update(_snapshot.Cameras.Where(CanUpdate).ToList());
            _table.Grid.SelectionChanged += (s, e) => BindUpdates();
            ShowProduct(EdgeRecProduct.Axis, false);
        }

        /// <summary>Shows a product's cameras; reads them unless <paramref name="load"/> is false.</summary>
        public void ShowProduct(EdgeRecProduct product, bool load = true)
        {
            Trace("show " + (product?.Name ?? "(none)") + (load ? string.Empty : " (no load)"));
            EdgeRecProduct previous = _product;
            _product = product ?? EdgeRecProduct.Axis;
            if (_product != previous) Clear();
            _header.Title = _product.Name;
            _header.Subtitle = _product.Description;
            _table.Title = _product.Name + " Cameras";
            _table.Grid.Columns["Firmware"].HeaderText = _product.FirmwareName;
            if (!load) return;
            Reload(false);
            CheckForUpdates(false);
        }

        /// <summary>Empties the camera table (the Management Client clears a detail page before filling it again).</summary>
        public void Clear()
        {
            Trace("clear");
            _snapshot = new FleetSnapshot(new CameraStatus[0], DateTime.Now);
            _table.Grid.Rows.Clear();
        }

        public void Reload(bool refresh)
        {
            int request = BeginLoad();
            EdgeRecProduct product = _product;
            SetBusy(true);
            if (_snapshot.Cameras.Count == 0)
            {
                _banner.Show(HealthLevel.Neutral, "Reading the " + product.Name + " cameras…");
                Relayout();
            }
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Background(
                () => Fleet.Load(c => c.Product == product, refresh, (done, total) => UI(() =>
                {
                    if (Loading) _header.Meta = "Reading cameras… " + done + " of " + total;
                })),
                snapshot =>
                {
                    if (!EndLoad(request)) return;
                    SetBusy(false);
                    Bind(snapshot);
                    Note(product.Name + ": " + snapshot.Cameras.Count + " camera(s) read in " + watch.ElapsedMilliseconds + " ms");
                },
                ex =>
                {
                    if (!EndLoad(request)) return;
                    SetBusy(false);
                    _header.Meta = string.Empty;
                    _banner.Show(HealthLevel.Critical, "The " + product.Name + " cameras could not be read. " + Fmt.Sentence(ex.Message));
                    Relayout();
                });
        }

        public void Bind(FleetSnapshot snapshot)
        {
            _snapshot = snapshot;
            List<CameraStatus> cams = snapshot.Cameras;
            int n = cams.Count;
            int servers = cams.Select(c => c.RecordingServer).Where(s => !string.IsNullOrEmpty(s)).Distinct().Count();
            _cameras.Set("Cameras", n.ToString(), n == 0 ? "None added yet" : servers == 1 ? "On 1 recording server" : "On " + servers + " recording servers");
            int online = cams.Count(c => c.Enabled && c.Error == null);
            int enabled = cams.Count(c => c.Enabled);
            _online.Set("Online", n == 0 ? "–" : online + " of " + n, n == 0 ? "No cameras" : online == enabled ? (enabled == n ? "All cameras answering" : (n - enabled) + " disabled in XProtect") : (enabled - online) + " not answering",
                n == 0 ? (HealthLevel?)null : online == enabled ? HealthLevel.Good : HealthLevel.Critical);
            int attention = cams.Count(c => c.Health == HealthLevel.Warning || c.Health == HealthLevel.Critical);
            _attention.Set("Needing Attention", attention.ToString(), attention == 0 ? "No card, app or recording problems" : Metrics.Names(cams.Where(c => c.Health == HealthLevel.Warning || c.Health == HealthLevel.Critical).Select(c => c.Name).ToList()),
                attention == 0 ? HealthLevel.Good : cams.Any(c => c.Health == HealthLevel.Critical) ? HealthLevel.Critical : HealthLevel.Warning);

            var problems = Metrics.Problems(cams);
            if (problems != null) _banner.Show(problems.Value.Level, problems.Value.Message);
            else _banner.Clear();
            _header.Meta = "Updated " + Fmt.Clock(snapshot.ReadAt);
            FillTable();
            BindUpdates();
            Relayout();
        }

        protected override void ApplyPalette()
        {
            base.ApplyPalette();
            _header?.ApplyPalette();
            _table?.ApplyPalette();
            _updates?.ApplyPalette();
        }

        private void FillTable()
        {
            HashSet<string> selected = new HashSet<string>(SelectedCameras().Select(c => c.CameraId));
            Version latest = Updater.KnownVersion(_product);
            _table.Grid.Rows.Clear();
            foreach (CameraStatus c in _snapshot.Cameras)
            {
                bool known = c.Error == null && c.Enabled;
                int i = _table.Grid.Rows.Add(c.HealthText, c.Name, CameraTable.Dash(c.Model), CameraTable.Dash(c.Address), CameraTable.Dash(c.Firmware),
                    known ? c.AppText : "–", known ? CameraTable.Dash(c.Main.ToString()) : "–", known ? CameraTable.Dash(c.Sub.ToString()) : "–",
                    known && c.AppAnswered ? c.RecordingModeText : "–", string.Empty);
                DataGridViewRow row = _table.Grid.Rows[i];
                row.Tag = c;
                row.Cells[0].Tag = c.Health;
                row.Cells[5].Tag = c.UpdateAvailable(latest) ? latest + " available" : null;
                SetProgressCell(row, c);
            }

            _table.Unselect();
            foreach (DataGridViewRow row in _table.Grid.Rows)
            {
                if (row.Tag is CameraStatus c && selected.Contains(c.CameraId)) row.Selected = true;
            }
        }

        private void SetProgressCell(DataGridViewRow row, CameraStatus c)
        {
            DataGridViewCell cell = row.Cells[9];
            if (_progress.TryGetValue(c.CameraId, out var p))
            {
                cell.Value = p.Text;
                cell.Tag = p.Progress;
                return;
            }

            Version latest = Updater.KnownVersion(_product);
            cell.Tag = null;
            cell.Value = c.Error != null || !c.Enabled || c.AppVersion == null ? "–" : latest == null ? string.Empty : c.UpdateAvailable(latest) ? "Ready to Update" : "Up to Date";
        }

        private void BindUpdates()
        {
            Release release = Updater.Known(_product);
            List<CameraStatus> cams = _snapshot.Cameras.Where(c => c.AppVersion != null).ToList();
            int behind = release == null ? 0 : cams.Count(c => c.UpdateAvailable(release.Version));
            Version shipped = cams.Select(c => c.ShippedVersion).Where(v => v != null).DefaultIfEmpty(null).Max();
            if (!_product.HasReleaseFeed)
            {
                _upToDate.Set("App Up to Date", "–", "No update source for " + _product.Name + " yet");
            }
            else if (release == null)
            {
                _upToDate.Set("App Up to Date", "–", _checking ? "Checking GitHub…" : "Latest release unknown");
            }
            else
            {
                _upToDate.Set("App Up to Date", (cams.Count - behind) + " of " + cams.Count,
                    behind == 0 ? "All cameras run the latest app" : (behind == 1 ? "1 camera" : behind + " cameras") + " can be updated to " + release.Version,
                    behind == 0 ? HealthLevel.Good : (HealthLevel?)null, behind > 0);
            }

            string suite = release?.Tag == null ? null : "EdgeRec for XProtect " + release.Tag.TrimStart('v');
            string latestValue = release != null ? release.Version + (suite != null ? " · in " + suite : string.Empty) : _checking ? "Checking…" : "Unknown";
            string latestDetail = release != null
                ? (release.Published != null ? release.Published.Value.ToString("MMMM d, yyyy") + " · " : string.Empty) + "github.com/" + ReleaseFeed.Repository
                : _releaseError ?? (_product.HasReleaseFeed ? "Not checked yet" : "No update source yet");
            List<CameraStatus> behindCams = release == null ? new List<CameraStatus>() : cams.Where(c => c.UpdateAvailable(release.Version)).ToList();
            string upToDateDetail = release == null ? "Needs the latest release"
                : behindCams.Count == 0 ? "All cameras run the latest app"
                : behindCams.Count == 1 ? behindCams[0].Name + " is on " + behindCams[0].AppVersion
                : behindCams.Count + " cameras are on older versions";
            DateTime? checkedAt = Updater.CheckedAt;
            _updates.SetFacts(
                ("Latest Camera App", latestValue, latestDetail),
                ("Camera App Shipped with the Driver", shipped?.ToString() ?? "–", "Installed on new cameras automatically"),
                ("Cameras Up to Date", release == null ? "–" : (cams.Count - behind) + " of " + cams.Count, upToDateDetail),
                ("Last Checked", checkedAt == null ? "Not yet" : Fmt.When(checkedAt.Value), "Updates pause a camera's video for about 30 seconds"));
            bool idle = !_updating && !Loading;
            _updates.Check.Enabled = idle && !_checking && _product.HasReleaseFeed;
            _updates.UpdateSelected.Enabled = idle && release != null && SelectedCameras().Any(CanUpdate);
            _updates.UpdateAll.Enabled = idle && release != null && behind > 0;
            _table.Note = SelectedCameras().Count > 0 ? SelectedCameras().Count + " selected" : null;
            _table.Invalidate();
            Relayout();
        }

        private void CheckForUpdates(bool refresh)
        {
            if (!_product.HasReleaseFeed || _checking) return;
            _checking = true;
            BindUpdates();
            EdgeRecProduct product = _product;
            Background(
                () => Updater.Latest(product, refresh),
                r =>
                {
                    _checking = false;
                    _releaseError = null;
                    FillTable();
                    BindUpdates();
                },
                ex =>
                {
                    _checking = false;
                    _releaseError = "GitHub could not be reached: " + Fmt.Lower(ex.Message, "unknown error").TrimEnd('.');
                    BindUpdates();
                });
        }

        private bool CanUpdate(CameraStatus c) => c.Error == null && c.Enabled && c.UpdateAvailable(Updater.KnownVersion(_product));

        private List<CameraStatus> SelectedCameras() =>
            _table.Grid.SelectedRows.Cast<DataGridViewRow>().Select(r => r.Tag as CameraStatus).Where(c => c != null).ToList();

        private void Update(List<CameraStatus> targets)
        {
            targets = targets.Where(CanUpdate).ToList();
            if (_updating || targets.Count == 0) return;
            Release release = Updater.Known(_product);
            if (release == null || !Updater.Confirm(this, _product, targets.Count, release)) return;
            _updating = true;
            foreach (CameraStatus c in targets) _progress[c.CameraId] = ("Waiting", 0);
            FillTable();
            BindUpdates();
            EdgeRecProduct product = _product;
            Task.Run(() => Parallel.ForEach(targets, new ParallelOptions { MaxDegreeOfParallelism = 4 }, c =>
            {
                string result;
                try
                {
                    result = Updater.Update(product, c.CameraId, p => Progress(c, p));
                }
                catch (Exception ex)
                {
                    result = "Failed: " + Fmt.Lower(ex.Message, "unknown error");
                }

                UI(() =>
                {
                    _progress[c.CameraId] = (result, null);
                    RefreshRow(c);
                });
            })).ContinueWith(t => UI(() =>
            {
                _updating = false;
                Reload(true);
                BindUpdates();
            }));
        }

        /// <summary>Progress texts from the updater ("Uploading 2 of 3", "Installing") as a text and a fraction.</summary>
        private void Progress(CameraStatus c, string text)
        {
            double fraction = 0.05;
            if (text.StartsWith("Uploading ", StringComparison.Ordinal))
            {
                string[] parts = text.Substring(10).Split(new[] { " of " }, StringSplitOptions.None);
                if (parts.Length == 2 && int.TryParse(parts[0], out int i) && int.TryParse(parts[1], out int n) && n > 0) fraction = 0.1 + 0.6 * i / n;
            }
            else if (text == "Installing") fraction = 0.8;

            UI(() =>
            {
                _progress[c.CameraId] = (text, fraction);
                RefreshRow(c);
            });
        }

        private void RefreshRow(CameraStatus c)
        {
            foreach (DataGridViewRow row in _table.Grid.Rows)
            {
                if (row.Tag is CameraStatus rc && rc.CameraId == c.CameraId)
                {
                    SetProgressCell(row, rc);
                    _table.Grid.InvalidateRow(row.Index);
                }
            }
        }

        protected override void AutoLoad()
        {
            Reload(false);
            CheckForUpdates(false);
        }

        private void SetBusy(bool busy)
        {
            _refresh.Enabled = !busy;
            if (busy) _header.Meta = "Reading cameras…";
            BindUpdates();
        }
    }

    /// <summary>The product page's update section: what is released and installed, and the update buttons.</summary>
    internal sealed class UpdatesCard : Card
    {
        private const string Heading = "Camera App Updates";
        private const string Text1 = "Updates come from the EdgeRec for XProtect releases on GitHub and go to the cameras through the recording servers.";
        private List<(string Label, string Value, string Detail)> _facts = new List<(string, string, string)>();

        public UpdatesCard()
        {
            Check = new UiButton("Check for Updates");
            UpdateSelected = new UiButton("Update Selected");
            UpdateAll = new UiButton("Update All", true);
            Controls.AddRange(new Control[] { Check, UpdateSelected, UpdateAll });
        }

        public UiButton Check { get; }

        public UiButton UpdateSelected { get; }

        public UiButton UpdateAll { get; }

        private IEnumerable<UiButton> Buttons => new[] { Check, UpdateSelected, UpdateAll };

        private int ButtonsWidth => Buttons.Sum(b => b.Width) + S(8) * 2;

        private int FactHeight => Draw.LineHeight(Fonts.Small) + S(2) + Draw.LineHeight(Fonts.BodyBold) + S(2) + Draw.LineHeight(Fonts.Small);

        public void SetFacts(params (string Label, string Value, string Detail)[] facts)
        {
            _facts = facts.ToList();
            Invalidate();
        }

        public void ApplyPalette()
        {
            foreach (UiButton b in Buttons) b.ApplyPalette();
            Invalidate();
        }

        protected override int BodyHeight(int width)
        {
            bool wrapped = Wrapped(width);
            int h = Math.Max(TextHeight(wrapped ? width : width - ButtonsWidth - S(24)), S(30));
            if (wrapped) h += S(10) + S(30);
            int cols = Columns(width);
            int rows = (_facts.Count + cols - 1) / cols;
            return h + S(16) + rows * FactHeight + Math.Max(0, rows - 1) * S(12);
        }

        protected override void OnLayout(LayoutEventArgs levent)
        {
            base.OnLayout(levent);
            if (UpdateAll == null) return;
            Rectangle body = BodyRect;
            bool wrapped = Wrapped(body.Width);
            int y = wrapped ? body.Top + TextHeight(body.Width) + S(10) : body.Top;
            int x = body.Right;
            foreach (UiButton b in Buttons.Reverse())
            {
                x -= b.Width;
                b.Location = new Point(x, y);
                x -= S(8);
            }
        }

        protected override void PaintBody(Graphics g, Rectangle body)
        {
            Palette p = Palette.Current;
            bool wrapped = Wrapped(body.Width);
            int textW = wrapped ? body.Width : body.Width - ButtonsWidth - S(24);
            int th = Draw.LineHeight(Fonts.Section);
            Draw.Text(g, Heading, Fonts.Section, p.Ink, new Rectangle(body.Left, body.Top, textW, th), Draw.Left);
            Draw.Text(g, Text1, Fonts.Small, p.Muted, new Rectangle(body.Left, body.Top + th + S(2), textW, Draw.WrappedHeight(Text1, Fonts.Small, textW) + 2), Draw.Wrap);
            int y = body.Top + Math.Max(TextHeight(textW), S(30)) + (wrapped ? S(10) + S(30) : 0) + S(16);
            int cols = Columns(body.Width), gap = S(24);
            int colW = (body.Width - gap * (cols - 1)) / cols;
            int lh = Draw.LineHeight(Fonts.Small), vh = Draw.LineHeight(Fonts.BodyBold);
            for (int i = 0; i < _facts.Count; i++)
            {
                int cx = body.Left + (i % cols) * (colW + gap);
                int cy = y + (i / cols) * (FactHeight + S(12));
                Draw.Text(g, _facts[i].Label, Fonts.Small, p.Ink2, new Rectangle(cx, cy, colW, lh), Draw.Left);
                Draw.Text(g, _facts[i].Value, Fonts.BodyBold, p.Ink, new Rectangle(cx, cy + lh + S(2), colW, vh), Draw.Left);
                Draw.Text(g, _facts[i].Detail, Fonts.Small, p.Muted, new Rectangle(cx, cy + lh + S(2) + vh + S(2), colW, lh), Draw.Left);
            }
        }

        private int Columns(int width) => Math.Max(1, Math.Min(Math.Max(1, _facts.Count), (width + S(24)) / (S(210) + S(24))));

        private bool Wrapped(int width) => width - ButtonsWidth - S(24) < S(320);

        private int TextHeight(int width) => Draw.LineHeight(Fonts.Section) + S(2) + Draw.WrappedHeight(Text1, Fonts.Small, Math.Max(1, width));
    }
}
