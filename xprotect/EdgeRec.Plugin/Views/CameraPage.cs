using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows.Forms;
using EdgeRec.Plugin.Ui;

namespace EdgeRec.Plugin.Views
{
    /// <summary>One camera: recording time, card, history charts, details, and its app update.</summary>
    internal sealed class CameraPage : PageBase
    {
        private readonly PageHeader _header = new PageHeader();
        private readonly Banner _banner = new Banner();
        private readonly RowPanel _tiles = new RowPanel(170, 6);
        private readonly StatTile _retention = new StatTile();
        private readonly StatTile _card = new StatTile();
        private readonly StatTile _life = new StatTile();
        private readonly StatTile _today = new StatTile();
        private readonly StatTile _perDay = new StatTile();
        private readonly StatTile _bitrate = new StatTile();
        private readonly RowPanel _charts = new RowPanel(420, 2);
        private readonly ColumnChart _hours = new ColumnChart { Title = "Video Recorded per Hour", Subtitle = "Minutes of video recorded in each hour · last 24 hours", FixedMax = 60 };
        private readonly ColumnChart _days = new ColumnChart { Title = "Data Written per Day", LabelStep = 7 };
        private readonly RowPanel _details = new RowPanel(320, 2);
        private readonly KeyValueCard _camera = new KeyValueCard { Title = "Camera" };
        private readonly KeyValueCard _app = new KeyValueCard();
        private readonly KeyValueCard _recording = new KeyValueCard { Title = "Recording" };
        private readonly KeyValueCard _sd = new KeyValueCard { Title = "SD Card" };
        private readonly UiButton _refresh;
        private readonly UiButton _web;
        private readonly UiButton _update;
        private readonly UiButton _report;
        private CameraStatus _status;
        private string _cameraId;
        private string _name;
        private bool _busy;
        private bool _updating;

        public CameraPage()
        {
            _refresh = _header.AddButton("Refresh");
            _web = _header.AddButton("Open Camera Web Page");
            _update = _header.AddButton("Update App");
            _report = _header.AddButton("Create Report…");
            _tiles.Controls.AddRange(new Control[] { _retention, _card, _life, _today, _perDay, _bitrate });
            _charts.Controls.AddRange(new Control[] { _hours, _days });
            _details.Controls.AddRange(new Control[] { _camera, _app, _recording, _sd });
            Content.Controls.AddRange(new Control[] { _header, _banner, _tiles, _charts, _details });
            _refresh.Click += (s, e) => Reload(true);
            _web.Click += (s, e) => OpenWebPage();
            _update.Click += (s, e) => UpdateApp();
            _report.Click += (s, e) =>
            {
                if (_status == null) return;
                FleetSnapshot all = new FleetSnapshot((Fleet.ListIfRead() ?? new List<FleetCamera>()).Select(c => Fleet.Cached(c.Id)).Where(c => c != null), DateTime.Now);
                if (!all.Cameras.Any(c => c.CameraId == _status.CameraId)) all = new FleetSnapshot(all.Cameras.Concat(new[] { _status }), DateTime.Now);
                ReportDialog.Open(this, all, ReportDialog.Scopes(all, _status.Product, _status));
            };
            Clear();
        }

        /// <summary>Shows a camera (by its XProtect id) and reads it.</summary>
        public void ShowCamera(string cameraId, string name)
        {
            _cameraId = cameraId;
            _name = name;
            CameraStatus cached = Fleet.Cached(cameraId);
            if (cached != null) Bind(cached);
            else
            {
                Clear();
                _header.Title = name;
            }

            Reload(false);
        }

        public void Clear()
        {
            _status = null;
            _header.Title = _name ?? "Camera";
            _header.Subtitle = string.Empty;
            _header.SetPill(HealthLevel.Neutral, null);
            _header.Meta = string.Empty;
            _banner.Clear();
            foreach (StatTile t in new[] { _retention, _card, _life, _today, _perDay, _bitrate }) t.Set(string.Empty, string.Empty, string.Empty);
            _hours.SetPoints(null);
            _days.SetPoints(null);
            foreach (KeyValueCard k in new[] { _camera, _app, _recording, _sd }) k.SetItems();
            _web.Enabled = _update.Enabled = _report.Enabled = false;
            Relayout();
        }

        public void Reload(bool refresh)
        {
            if (_busy || _cameraId == null) return;
            string cameraId = _cameraId;
            _busy = true;
            _refresh.Enabled = false;
            _header.Meta = "Reading the camera…";
            Background(
                () =>
                {
                    FleetCamera camera = Fleet.List(refresh).FirstOrDefault(c => string.Equals(c.Id, cameraId, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException("This camera is no longer on an EdgeRec driver.");
                    if (refresh && camera.Product.HasReleaseFeed)
                    {
                        try
                        {
                            Updater.Latest(camera.Product, false);
                        }
                        catch (Exception)
                        {
                            // the release check is optional here; the update button stays off
                        }
                    }

                    return Fleet.Read(camera, refresh);
                },
                status =>
                {
                    _busy = false;
                    _refresh.Enabled = true;
                    if (cameraId == _cameraId) Bind(status);
                    CheckRelease(status.Product);
                },
                ex =>
                {
                    _busy = false;
                    _refresh.Enabled = true;
                    _header.Meta = string.Empty;
                    _banner.Show(HealthLevel.Critical, "The camera could not be read. " + Fmt.Sentence(ex.Message));
                    Relayout();
                });
        }

        public void Bind(CameraStatus c)
        {
            _status = c;
            _cameraId = c.CameraId;
            _name = c.Name;
            EdgeRecProduct product = c.Product;
            _header.Title = c.Name;
            _header.Subtitle = string.Join(" · ", new[] { c.Model, c.Address, product.Name }.Where(s => !string.IsNullOrEmpty(s)));
            _header.SetPill(c.Health, c.Health == HealthLevel.Good ? (c.RecordingNow ? "OK · Recording now" : "OK") : c.HealthText);
            _header.Meta = "Updated " + Fmt.Clock(c.ReadAt);
            if (c.Health == HealthLevel.Warning || c.Health == HealthLevel.Critical) _banner.Show(c.Health, c.HealthDetail);
            else if (c.AppAnswered && c.History == null && c.HistoryError != null) _banner.Show(HealthLevel.Neutral, "No recording history: " + Fmt.Lower(c.HistoryError, string.Empty));
            else _banner.Clear();

            bool live = c.Error == null && c.Enabled;
            _retention.Set("Recording Time on Card", !live || !c.HasCard ? "–" : c.RetentionText,
                c.OldestRecording != null ? "Oldest recording " + Fmt.When(c.OldestRecording.Value) : live ? "No recordings yet" : string.Empty);
            _card.Set("SD Card", !live ? "–" : c.HasCard ? Fmt.Percent(c.SdUsedFraction) + " used" : "No card", live && c.HasCard ? c.SdUsedText : string.Empty);
            _life.Set("Card Life", !live ? "–" : c.CardLifeText, !live || !c.HasCard ? string.Empty : c.CardLifeLeft == null ? "This card doesn't report wear" : "Reported by the card",
                c.CardLifeLeft != null && c.CardLifeLeft <= 10 ? HealthLevel.Warning : (HealthLevel?)null);
            _today.Set("Video Recorded Today", c.History == null ? "–" : Fmt.Hours(Metrics.Today(new[] { c }, Metrics.Seconds)), c.History == null ? string.Empty : "Since midnight");
            double? perDay = Metrics.CameraPerDay(c, Metrics.Bytes);
            _perDay.Set("Data Written per Day", perDay == null ? "–" : Fmt.Bytes(perDay.Value), perDay == null ? (c.History == null ? string.Empty : "Needs a full day of recordings") : "Average, last 7 days");
            _bitrate.Set("Recording Bitrate", c.AppAnswered && c.Main.BitrateBps > 0 ? Fmt.Bitrate(c.Main.BitrateBps) : "–", c.AppAnswered ? (c.RecordingNow ? "Main stream, recording now" : "Main stream, now") : string.Empty);

            List<(DateTime Start, double? Seconds, double? Bytes)> hours = Metrics.Hours(c, 24);
            DateTime currentHour = hours.Count > 0 ? hours[hours.Count - 1].Start : DateTime.Now;
            _hours.Note = c.History == null ? null : Fmt.Hours(Metrics.Today(new[] { c }, Metrics.Seconds)) + " today";
            _hours.Footnote = Metrics.RecordingSentence(c);
            _hours.EmptyText = c.History == null ? "No recording history yet." : "Nothing recorded in the last 24 hours.";
            _hours.SetPoints(hours.Select(h => new ChartPoint
            {
                Axis = Fmt.Hour(h.Start),
                Tip = Fmt.Hour(h.Start) + " – " + Fmt.Hour(h.Start.AddHours(1)) + (h.Start == currentHour ? " (so far)" : string.Empty),
                Value = h.Seconds == null ? (double?)null : h.Seconds.Value / 60,
                ValueText = h.Seconds == null ? "No recordings left from this hour" : Math.Round(h.Seconds.Value / 60) + (Math.Round(h.Seconds.Value / 60) == 1 ? " minute recorded" : " minutes recorded"),
            }).ToList());

            List<DayTotal> days = Metrics.Days(new[] { c }, Fleet.HistoryDays);
            _days.Subtitle = "What each day takes on the card · last " + Fleet.HistoryDays + " days · GB";
            _days.Note = perDay == null ? null : "Average " + Fmt.Bytes(perDay.Value) + " per day";
            _days.Footnote = Metrics.MissingDaysNote(days, true);
            _days.EmptyText = _hours.EmptyText == "No recording history yet." ? _hours.EmptyText : "No recordings on the card yet.";
            _days.SetPoints(Metrics.BytesPerDay(days));

            Release release = Updater.Known(product);
            _camera.SetItems(
                ("Model", c.Model),
                ("Serial Number", c.Serial),
                ("Address", c.Address),
                (product.FirmwareName, c.Firmware),
                ("Recording Server", c.RecordingServer));
            _app.Title = product.Name + " App";
            _app.SetItems(
                ("Version", c.AppVersion?.ToString() ?? (live ? "Not installed" : null)),
                ("Status", live ? Fmt.Sentence(c.AppState) : null),
                ("Shipped with the Driver", c.ShippedVersion?.ToString()),
                ("Latest Release", release?.Version.ToString() ?? (product.HasReleaseFeed ? "Not checked yet" : "No update source yet")));
            _recording.SetItems(
                ("Mode", c.AppAnswered ? c.RecordingModeText : null),
                ("Main Stream", c.Main.ToString()),
                ("Compression", c.AppAnswered ? Metrics.Compression(c) : null),
                ("Low-Resolution Stream", c.Sub.ToString()),
                ("Low-Resolution Viewers", c.AppAnswered ? (c.Sub.Clients == 0 ? "None" : c.Sub.Clients.ToString()) : null));
            _sd.SetItems(
                ("Status", !live ? null : c.HasCard ? Fmt.Sentence(c.SdState) : "No card"),
                ("Size", c.HasCard ? Fmt.Bytes(c.SdTotalBytes) : null),
                ("Used", c.HasCard ? Fmt.Bytes(c.SdUsedBytes) + " (" + Fmt.Percent(c.SdUsedFraction) + ")" : null),
                ("Newest Recording", c.NewestRecording == null ? null : Fmt.When(c.NewestRecording.Value)),
                ("Write Errors", c.AppAnswered ? (c.WriteErrors + c.WriteDropped == 0 ? "None" : c.WriteErrors + " failed, " + c.WriteDropped + " frames dropped") : null));

            _web.Enabled = !string.IsNullOrEmpty(c.Address);
            _report.Enabled = true;
            BindUpdateButton();
            Relayout();
        }

        protected override void ApplyPalette()
        {
            base.ApplyPalette();
            _header?.ApplyPalette();
        }

        private void BindUpdateButton()
        {
            Release release = _status == null ? null : Updater.Known(_status.Product);
            if (_updating) return;
            if (_status == null || release == null)
            {
                _update.Text = "Update App";
                _update.Enabled = false;
            }
            else if (_status.UpdateAvailable(release.Version) && _status.Error == null && _status.Enabled)
            {
                _update.Text = "Update App to " + release.Version;
                _update.Enabled = true;
            }
            else
            {
                _update.Text = "App Up to Date";
                _update.Enabled = false;
            }
        }

        private void CheckRelease(EdgeRecProduct product)
        {
            if (!product.HasReleaseFeed || Updater.Known(product) != null) return;
            Background(() => Updater.Latest(product, false), r =>
            {
                if (_status != null) Bind(_status);
            }, ex => { });
        }

        private void OpenWebPage()
        {
            if (_status == null || string.IsNullOrEmpty(_status.Address)) return;
            try
            {
                Process.Start(new ProcessStartInfo("http://" + _status.Address + "/") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "The camera's web page could not be opened. " + Fmt.Sentence(ex.Message), "Open Camera Web Page", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void UpdateApp()
        {
            CameraStatus c = _status;
            Release release = c == null ? null : Updater.Known(c.Product);
            if (c == null || release == null || !Updater.Confirm(this, c.Product, 1, release)) return;
            _updating = true;
            _update.Enabled = false;
            Background(
                () => Updater.Update(c.Product, c.CameraId, p => UI(() =>
                {
                    _update.Text = p;
                    _header.Meta = p;
                })),
                result =>
                {
                    _updating = false;
                    _banner.Show(HealthLevel.Good, result);
                    Reload(true);
                },
                ex =>
                {
                    _updating = false;
                    _banner.Show(HealthLevel.Critical, "The update failed. " + Fmt.Sentence(ex.Message));
                    BindUpdateButton();
                    Relayout();
                });
        }
    }
}
