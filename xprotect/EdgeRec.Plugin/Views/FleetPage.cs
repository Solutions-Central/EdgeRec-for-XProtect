using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using EdgeRec.Plugin.Ui;

namespace EdgeRec.Plugin.Views
{
    /// <summary>The EdgeRec node: every EdgeRec camera on the site (all products) with storage, recording history and health.</summary>
    internal sealed class FleetPage : PageBase
    {
        private readonly PageHeader _header = new PageHeader();
        private readonly Banner _banner = new Banner();
        private readonly RowPanel _tiles = new RowPanel(170, 6);
        private readonly StatTile _cameras = new StatTile();
        private readonly StatTile _shortest = new StatTile();
        private readonly StatTile _storage = new StatTile();
        private readonly StatTile _perDay = new StatTile();
        private readonly StatTile _today = new StatTile();
        private readonly StatTile _life = new StatTile();
        private readonly RowPanel _charts = new RowPanel(420, 2);
        private readonly ColumnChart _written = new ColumnChart { Title = "Data Written per Day", LabelStep = 7 };
        private readonly ColumnChart _video = new ColumnChart { Title = "Video Recorded per Day", LabelStep = 7 };
        private readonly RowPanel _bars = new RowPanel(420, 2);
        private readonly BarList _retention = new BarList { Title = "Recording Time on Card", Subtitle = "Days of video each card holds at its current rate, shortest first" };
        private readonly BarList _cards = new BarList { Title = "SD Card Storage", Subtitle = "Used of total. Cards run near full by design; 5% is kept free.", Meter = true };
        private readonly TableCard _table = new TableCard { Title = "Cameras" };
        private readonly UiButton _refresh;
        private readonly UiButton _report;
        private FleetSnapshot _snapshot;

        public FleetPage()
        {
            _header.Title = "EdgeRec";
            _header.Subtitle = "Every EdgeRec camera on this site. Video is recorded on each camera's SD card, and XProtect plays it back from there.";
            _refresh = _header.AddButton("Refresh");
            _report = _header.AddButton("Create Report…", true);
            _tiles.Controls.AddRange(new Control[] { _cameras, _shortest, _storage, _perDay, _today, _life });
            _charts.Controls.AddRange(new Control[] { _written, _video });
            _bars.Controls.AddRange(new Control[] { _retention, _cards });
            CameraTable.FleetColumns(_table);
            Content.Controls.AddRange(new Control[] { _header, _banner, _tiles, _charts, _bars, _table });
            _refresh.Click += (s, e) => Reload(true);
            _report.Click += (s, e) => ReportDialog.Open(this, _snapshot, ReportDialog.Scopes(_snapshot, null, null));
            Bind(new FleetSnapshot(new CameraStatus[0], DateTime.Now));
            _header.Meta = string.Empty;
        }

        /// <summary>Reads the cameras (again, if <paramref name="refresh"/>) and shows them.</summary>
        public void Reload(bool refresh)
        {
            int request = BeginLoad();
            SetBusy(true);
            if (!Loaded) ShowReading("Reading the EdgeRec cameras…");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Background(
                () => Fleet.Load(null, refresh, (done, total) => UI(() =>
                {
                    if (Loading) _header.Meta = "Reading cameras… " + done + " of " + total;
                })),
                snapshot =>
                {
                    if (!EndLoad(request)) return;
                    SetBusy(false);
                    Bind(snapshot);
                    Note(snapshot.Cameras.Count + " camera(s) read in " + watch.ElapsedMilliseconds + " ms");
                    CheckReleases();
                },
                ex =>
                {
                    if (!EndLoad(request)) return;
                    SetBusy(false);
                    _header.Meta = string.Empty;
                    _banner.Show(HealthLevel.Critical, "The EdgeRec cameras could not be read. " + Fmt.Sentence(ex.Message));
                    Relayout();
                });
        }

        public void Bind(FleetSnapshot snapshot)
        {
            _snapshot = snapshot;
            List<CameraStatus> cams = snapshot.Cameras;
            int n = cams.Count;
            int disabled = cams.Count(c => !c.Enabled);
            var problems = Metrics.Problems(cams);

            if (n == 0) _cameras.Set("Cameras", "0", "No EdgeRec cameras yet");
            else if (problems == null) _cameras.Set("Cameras", n.ToString(), disabled > 0 ? (n - disabled) + " online, " + disabled + " disabled" : n == 1 ? "Online" : "All online", disabled == n ? HealthLevel.Neutral : HealthLevel.Good);
            else
            {
                int bad = cams.Count(c => c.Health == HealthLevel.Warning || c.Health == HealthLevel.Critical);
                _cameras.Set("Cameras", n.ToString(), bad + (bad == 1 ? " needs attention" : " need attention"), problems.Value.Level);
            }

            CameraStatus shortest = cams.Where(c => c.RetentionDays != null).OrderBy(c => c.RetentionDays).FirstOrDefault();
            if (shortest != null) _shortest.Set("Shortest Recording Time", Fmt.Days(shortest.RetentionDays.Value), shortest.Name);
            else _shortest.Set("Shortest Recording Time", n == 0 ? "–" : "Estimating", n == 0 ? "No cameras" : "Needs an hour of recordings");

            List<CameraStatus> cards = cams.Where(c => c.HasCard).ToList();
            long used = cards.Sum(c => c.SdUsedBytes), total = cards.Sum(c => c.SdTotalBytes);
            if (cards.Count == 0) _storage.Set("Storage Used", "–", "No SD cards read");
            else _storage.Set("Storage Used", Fmt.Bytes(used), Fmt.Percent((double)used / total) + " of " + Fmt.Bytes(total) + (cards.Count == 1 ? " on 1 card" : " on " + cards.Count + " cards"));

            double? perDay = Metrics.PerDay(cams, Metrics.Bytes);
            _perDay.Set("Data Written per Day", perDay == null ? "–" : Fmt.Bytes(perDay.Value), perDay == null ? "Needs a full day of recordings" : "Average, last 7 days");

            int withHistory = cams.Count(c => c.History != null);
            _today.Set("Video Recorded Today", withHistory == 0 ? "–" : Fmt.Hours(Metrics.Today(cams, Metrics.Seconds)),
                withHistory == 0 ? "No camera history yet" : withHistory == 1 ? "On 1 camera" : "Across " + withHistory + " cameras");

            List<CameraStatus> reported = cards.Where(c => c.CardLifeLeft != null).ToList();
            int silent = cards.Count - reported.Count;
            if (reported.Count > 0)
            {
                int min = reported.Min(c => c.CardLifeLeft.Value);
                string detail = "Lowest reported" + (silent == 0 ? string.Empty : silent == 1 ? " · 1 card doesn't report" : " · " + silent + " cards don't report");
                _life.Set("Card Life", min + "% left", detail, min <= 10 ? HealthLevel.Warning : (HealthLevel?)null);
            }
            else
            {
                _life.Set("Card Life", cards.Count == 0 ? "–" : "Not reported", cards.Count == 0 ? "No SD cards read" : cards.Count == 1 ? "The card doesn't report wear" : "No card reports wear");
            }

            List<DayTotal> days = Metrics.Days(cams, Fleet.HistoryDays);
            string missing = Metrics.MissingDaysNote(days, cards.Count == 1);
            string noHistory = Metrics.NoHistoryNote(cams);
            string foot = string.Join(" ", new[] { missing, noHistory }.Where(s => s != null));
            _written.Subtitle = "All EdgeRec cameras · last " + Fleet.HistoryDays + " days · GB";
            _written.Note = perDay == null ? null : "Average " + Fmt.Bytes(perDay.Value) + " per day";
            _written.Footnote = foot.Length == 0 ? null : foot;
            _written.EmptyText = n == 0 ? "No EdgeRec cameras yet." : "No recording history yet.";
            _written.SetPoints(Metrics.BytesPerDay(days));
            double? hoursPerDay = Metrics.PerDay(cams, Metrics.Seconds);
            _video.Subtitle = "Hours of video kept on the cards · last " + Fleet.HistoryDays + " days";
            _video.Note = hoursPerDay == null ? null : "Average " + Fmt.Hours(hoursPerDay.Value) + " per day";
            _video.Footnote = _written.Footnote;
            _video.EmptyText = _written.EmptyText;
            _video.SetPoints(Metrics.HoursPerDay(days));

            double maxDays = cams.Where(c => c.RetentionDays != null).Select(c => c.RetentionDays.Value).DefaultIfEmpty(0).Max();
            double scale = Nice.Max(maxDays, Nice.Step(maxDays));
            _retention.SetRows(cams
                .OrderBy(c => c.RetentionDays ?? double.MaxValue)
                .Select(c => new BarRow
                {
                    Name = c.Name,
                    Fraction = c.RetentionDays == null ? (double?)null : c.RetentionDays.Value / scale,
                    ValueText = c.RetentionDays != null ? Fmt.Days(c.RetentionDays.Value) : c.HasCard ? "Estimating" : CameraTable.MeterText(c),
                    TipText = c.OldestRecording == null ? "No recordings on the card yet" : "Oldest recording " + Fmt.When(c.OldestRecording.Value),
                })
                .ToList());
            _retention.EmptyText = "No EdgeRec cameras yet.";
            _cards.SetRows(cams
                .Select(c => new BarRow
                {
                    Name = c.Name,
                    Fraction = c.HasCard ? c.SdUsedFraction : (double?)null,
                    ValueText = c.HasCard ? Fmt.Bytes(c.SdUsedBytes) + " of " + Fmt.Bytes(c.SdTotalBytes) + " · " + Fmt.Percent(c.SdUsedFraction) : CameraTable.MeterText(c),
                    TipText = c.HasCard ? Fmt.Bytes(c.SdFreeBytes) + " free · card life " + Fmt.Lower(c.CardLifeText, string.Empty) : null,
                })
                .ToList());
            _cards.EmptyText = _retention.EmptyText;
            _cards.Footnote = reported.Count > 0 || cards.Count == 0 ? null : "Card life: " + (cards.Count == 1 ? "the card doesn't report wear." : "no card reports wear.");

            _table.Note = n == 0 ? null : (n == 1 ? "1 camera" : n + " cameras") + " · " + (cams.Select(c => c.Product).Distinct().Count() == 1 ? "1 product" : cams.Select(c => c.Product).Distinct().Count() + " products");
            _table.EmptyText = "No EdgeRec cameras yet. Add cameras with an EdgeRec driver (EdgeRec Axis) under Recording Servers.";
            CameraTable.FillFleet(_table, cams, c => Updater.KnownVersion(c.Product));

            if (problems != null) _banner.Show(problems.Value.Level, problems.Value.Message);
            else _banner.Clear();
            _header.Meta = "Updated " + Fmt.Clock(snapshot.ReadAt);
            Relayout();
        }

        protected override void ApplyPalette()
        {
            base.ApplyPalette();
            _header?.ApplyPalette();
            _table?.ApplyPalette();
        }

        /// <summary>Looks up the latest releases once, to mark cameras that can be updated.</summary>
        private void CheckReleases()
        {
            List<EdgeRecProduct> products = _snapshot.Cameras.Select(c => c.Product).Distinct().Where(p => p.HasReleaseFeed && Updater.Known(p) == null).ToList();
            foreach (EdgeRecProduct product in products)
            {
                Background(() => Updater.Latest(product, false), r => CameraTable.FillFleet(_table, _snapshot.Cameras, c => Updater.KnownVersion(c.Product)), ex => { });
            }
        }

        protected override void AutoLoad() => Reload(false);

        private void ShowReading(string text)
        {
            _banner.Show(HealthLevel.Neutral, text);
            Relayout();
        }

        private void SetBusy(bool busy)
        {
            _refresh.Enabled = _report.Enabled = !busy;
            if (busy) _header.Meta = "Reading cameras…";
        }
    }
}
