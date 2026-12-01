using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using EdgeRecAxis.Setup.Ui;

namespace EdgeRecAxis.Setup.Views
{
    /// <summary>A kind of report and the sections it has.</summary>
    internal sealed class ReportKind
    {
        public string Title { get; set; }

        public string Description { get; set; }

        public bool Summary { get; set; }

        public bool Storage { get; set; }

        public bool History { get; set; }

        public bool Health { get; set; }
    }

    internal static class ReportKinds
    {
        public static readonly ReportKind[] All =
        {
            new ReportKind { Title = "Complete Report", Description = "Summary, storage and retention, recording history, health and versions", Summary = true, Storage = true, History = true, Health = true },
            new ReportKind { Title = "Storage and Retention", Description = "Card sizes, use and how many days of video each card holds", Summary = true, Storage = true },
            new ReportKind { Title = "Recording History", Description = "Data written and video recorded per day", Summary = true, History = true },
            new ReportKind { Title = "Health and Versions", Description = "Camera status, firmware, app versions and card health", Health = true },
        };
    }

    /// <summary>
    /// Writes an EdgeRec report from cameras already read: an HTML page (charts as SVG; prints to PDF from the browser) or
    /// CSV files. Numbers in CSV are invariant (dot decimals) so spreadsheets read them the same everywhere.
    /// </summary>
    internal sealed class ReportWriter
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private readonly List<CameraStatus> _cams;
        private readonly ReportKind _kind;
        private readonly string _scope;
        private readonly int _days;
        private readonly string _site;
        private readonly List<DayTotal> _totals;

        public ReportWriter(FleetSnapshot cameras, ReportKind kind, string scope, int days, string site = null)
        {
            _cams = cameras.Cameras.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            _kind = kind;
            _scope = scope;
            _days = days;
            _site = site;
            _totals = Metrics.Days(_cams, days);
            ReadAt = cameras.ReadAt;
        }

        public DateTime ReadAt { get; }

        private DateTime FirstDay => DateTime.Today.AddDays(1 - _days);

        public string Html()
        {
            var h = new StringBuilder();
            h.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
            h.Append("<title>").Append(E("EdgeRec " + _kind.Title + " – " + _scope)).Append("</title><style>").Append(Css).Append("</style></head><body><main>");
            h.Append("<header><div><div class=\"brand\">EdgeRec</div><h1>").Append(E(_kind.Title)).Append("</h1><div class=\"sub\">")
                .Append(E(_scope)).Append(" · ").Append(E(FirstDay.ToString("MMMM d", CultureInfo.CurrentCulture) + " – " + DateTime.Today.ToString("MMMM d, yyyy", CultureInfo.CurrentCulture)))
                .Append("</div></div><div class=\"meta\">");
            if (!string.IsNullOrEmpty(_site)) h.Append("<span>Site: ").Append(E(_site)).Append("</span>");
            h.Append("<span>Created ").Append(E(DateTime.Now.ToString("MMMM d, yyyy, h:mm tt", CultureInfo.CurrentCulture))).Append("</span>");
            h.Append("<span>Cameras read ").Append(E(Fmt.When(ReadAt))).Append("</span></div></header>");
            if (_kind.Summary) Summary(h);
            if (_kind.Storage) Storage(h);
            if (_kind.History) History(h);
            if (_kind.Health) Health(h);
            h.Append("<footer><span>XProtect EdgeRec · Management Client plug-in ").Append(E(typeof(ReportWriter).Assembly.GetName().Version.ToString(3))).Append("</span>");
            h.Append("<span>Times are local to the computer that created the report.</span></footer></main></body></html>");
            return h.ToString();
        }

        public string CamerasCsv()
        {
            var s = new StringBuilder();
            Row(s, "Camera", "Product", "Status", "Detail", "Model", "Serial Number", "Address", "Firmware", "App Version", "Recording Server", "Recording Mode", "Main Stream", "Low-Resolution Stream",
                "SD Card Size (GB)", "SD Card Used (GB)", "SD Card Free (GB)", "Recording Time on Card (days)", "Oldest Recording", "Card Life Left (%)", "Write Errors",
                "Data Written per Day (GB, 7-day average)", "Video Recorded per Day (h, 7-day average)");
            foreach (CameraStatus c in _cams)
            {
                double? perDay = Metrics.CameraPerDay(c, Metrics.Bytes), hours = Metrics.CameraPerDay(c, Metrics.Seconds);
                Row(s, c.Name, c.Product.Name, c.HealthText, c.HealthDetail, c.Model, c.Serial, c.Address, c.Firmware, c.AppVersion?.ToString(), c.RecordingServer,
                    c.AppAnswered ? c.RecordingModeText : null, c.Main.ToString(), c.Sub.ToString(),
                    c.HasCard ? Num(Fmt.Gigabytes(c.SdTotalBytes), 1) : null, c.HasCard ? Num(Fmt.Gigabytes(c.SdUsedBytes), 1) : null, c.HasCard ? Num(Fmt.Gigabytes(c.SdFreeBytes), 1) : null,
                    c.RetentionDays == null ? null : Num(c.RetentionDays.Value, 1), c.OldestRecording?.ToString("yyyy-MM-dd HH:mm", Inv), c.CardLifeLeft?.ToString(Inv),
                    c.AppAnswered ? (c.WriteErrors + c.WriteDropped).ToString(Inv) : null,
                    perDay == null ? null : Num(Fmt.Gigabytes(perDay.Value), 2), hours == null ? null : Num(hours.Value / 3600, 2));
            }

            return s.ToString();
        }

        public string DailyCsv()
        {
            var s = new StringBuilder();
            Row(s, "Date", "Camera", "Product", "Data Written (GB)", "Video Recorded (h)");
            foreach (CameraStatus c in _cams)
            {
                foreach (DayTotal d in Metrics.Days(new[] { c }, _days))
                {
                    Row(s, d.Day.ToString("yyyy-MM-dd", Inv), c.Name, c.Product.Name,
                        d.Bytes == null ? null : Num(Fmt.Gigabytes(d.Bytes.Value), 3), d.Seconds == null ? null : Num(d.Seconds.Value / 3600, 2));
                }
            }

            return s.ToString();
        }

        private void Summary(StringBuilder h)
        {
            int n = _cams.Count;
            int ok = _cams.Count(c => c.Health == HealthLevel.Good);
            CameraStatus shortest = _cams.Where(c => c.RetentionDays != null).OrderBy(c => c.RetentionDays).FirstOrDefault();
            List<CameraStatus> cards = _cams.Where(c => c.HasCard).ToList();
            long used = cards.Sum(c => c.SdUsedBytes), total = cards.Sum(c => c.SdTotalBytes);
            double? perDay = Metrics.PerDay(_cams, Metrics.Bytes);
            h.Append("<section class=\"stats\">");
            Stat(h, "Cameras", n.ToString(Inv), ok == n ? (n == 1 ? "OK" : "All OK") : ok + " OK, " + (n - ok) + " need attention");
            Stat(h, "Shortest Recording Time", shortest == null ? "–" : Fmt.Days(shortest.RetentionDays.Value), shortest?.Name ?? "Estimating");
            Stat(h, "Storage Used", cards.Count == 0 ? "–" : Fmt.Bytes(used), cards.Count == 0 ? "No SD cards read" : Fmt.Percent((double)used / total) + " of " + Fmt.Bytes(total));
            Stat(h, "Data Written per Day", perDay == null ? "–" : Fmt.Bytes(perDay.Value), "Average, last 7 days");
            h.Append("</section>");
        }

        private void Storage(StringBuilder h)
        {
            h.Append("<section><h2>Storage and Retention</h2><table><thead><tr><th>Camera</th><th class=\"barcol\">Recording Time on Card</th><th class=\"num\">Card Size</th><th class=\"num\">Used</th><th class=\"num\">Free</th><th>Oldest Recording</th><th>Card Life</th></tr></thead><tbody>");
            double max = _cams.Where(c => c.RetentionDays != null).Select(c => c.RetentionDays.Value).DefaultIfEmpty(0).Max();
            double scale = Nice.Max(max, Nice.Step(max));
            foreach (CameraStatus c in _cams.OrderBy(c => c.RetentionDays ?? double.MaxValue))
            {
                h.Append("<tr><td class=\"name\">").Append(E(c.Name)).Append("</td><td class=\"barcol\">");
                if (c.RetentionDays != null)
                {
                    h.Append("<span class=\"bar\"><span style=\"width:").Append(Num(Math.Max(1, c.RetentionDays.Value / scale * 100), 1)).Append("%\"></span></span>");
                }

                h.Append("<span>").Append(E(c.RetentionDays != null ? Fmt.Days(c.RetentionDays.Value) : c.HasCard ? "Estimating" : "–")).Append("</span></td>");
                h.Append("<td class=\"num\">").Append(E(c.HasCard ? Fmt.Bytes(c.SdTotalBytes) : "–")).Append("</td>");
                h.Append("<td class=\"num\">").Append(E(c.HasCard ? Fmt.Bytes(c.SdUsedBytes) + " (" + Fmt.Percent(c.SdUsedFraction) + ")" : "–")).Append("</td>");
                h.Append("<td class=\"num\">").Append(E(c.HasCard ? Fmt.Bytes(c.SdFreeBytes) : "–")).Append("</td>");
                h.Append("<td>").Append(E(c.OldestRecording == null ? "–" : c.OldestRecording.Value.ToString("MMM d, h:mm tt", CultureInfo.CurrentCulture))).Append("</td>");
                h.Append("<td>").Append(E(CameraTable.CardLife(c))).Append("</td></tr>");
            }

            h.Append("</tbody></table><p class=\"note\">Recording time is estimated from how fast each card has filled. When a card is full, the oldest recordings make room for new ones; 5% of each card is kept free.</p></section>");
        }

        private void History(StringBuilder h)
        {
            h.Append("<section><h2>Recording History</h2>");
            Columns(h, "Data written per day · GB", _totals.Select(d => (d.Day, d.Bytes == null ? (double?)null : Fmt.Gigabytes(d.Bytes.Value), d.Bytes == null ? "No recordings left" : Fmt.Bytes(d.Bytes.Value))).ToList());
            Columns(h, "Video recorded per day · hours", _totals.Select(d => (d.Day, d.Seconds == null ? (double?)null : d.Seconds.Value / 3600, d.Seconds == null ? "No recordings left" : Fmt.Hours(d.Seconds.Value))).ToList());
            string missing = Metrics.MissingDaysNote(_totals, _cams.Count(c => c.HasCard) == 1);
            string none = Metrics.NoHistoryNote(_cams);
            if (missing != null || none != null) h.Append("<p class=\"note\">").Append(E(string.Join(" ", new[] { missing, none }.Where(x => x != null)))).Append("</p>");

            h.Append("<table><thead><tr><th>Camera</th><th>Recording</th><th class=\"num\">Video per Day</th><th class=\"num\">Data per Day</th><th class=\"num\">Written in Period</th></tr></thead><tbody>");
            foreach (CameraStatus c in _cams)
            {
                double? hours = Metrics.CameraPerDay(c, Metrics.Seconds), bytes = Metrics.CameraPerDay(c, Metrics.Bytes);
                List<DayTotal> days = Metrics.Days(new[] { c }, _days);
                int kept = days.Count(d => d.Bytes != null);
                double written = days.Sum(d => d.Bytes ?? 0);
                h.Append("<tr><td class=\"name\">").Append(E(c.Name)).Append("</td><td>").Append(E(c.AppAnswered ? c.RecordingModeText : "–")).Append("</td>");
                h.Append("<td class=\"num\">").Append(E(hours == null ? "–" : Fmt.Hours(hours.Value))).Append("</td>");
                h.Append("<td class=\"num\">").Append(E(bytes == null ? "–" : Fmt.Bytes(bytes.Value))).Append("</td>");
                h.Append("<td class=\"num\">").Append(E(kept == 0 ? "–" : Fmt.Bytes(written) + " (" + kept + (kept == 1 ? " day)" : " days)"))).Append("</td></tr>");
            }

            h.Append("</tbody></table><p class=\"note\">Per-day figures are averages over the last 7 whole days each card holds.</p>");
            h.Append("<h3>Daily Totals</h3><table class=\"compact\"><thead><tr><th>Day</th><th class=\"num\">Data Written</th><th class=\"num\">Video Recorded</th></tr></thead><tbody>");
            DayTotal firstKept = _totals.FirstOrDefault(d => d.Bytes != null);
            foreach (DayTotal d in Enumerable.Reverse(_totals).Where(d => firstKept != null && d.Day >= firstKept.Day))
            {
                h.Append("<tr><td>").Append(E(Metrics.DayTip(d.Day))).Append("</td><td class=\"num\">").Append(E(d.Bytes == null ? "–" : Fmt.Bytes(d.Bytes.Value)))
                    .Append("</td><td class=\"num\">").Append(E(d.Seconds == null ? "–" : Fmt.Hours(d.Seconds.Value))).Append("</td></tr>");
            }

            if (firstKept == null) h.Append("<tr><td colspan=\"3\" class=\"detail\">No recordings on the cards yet.</td></tr>");
            h.Append("</tbody></table></section>");
        }

        private void Health(StringBuilder h)
        {
            Version latest = _cams.Select(c => Updater.KnownVersion(c.Product)).Where(v => v != null).DefaultIfEmpty(null).Max();
            h.Append("<section><h2>Health and Versions</h2><table><thead><tr><th>Camera</th><th>Status</th><th>Model</th><th>Firmware</th><th>App</th><th>SD Card</th><th>Card Life</th><th class=\"num\">Write Errors</th></tr></thead><tbody>");
            foreach (CameraStatus c in _cams)
            {
                string cls = c.Health == HealthLevel.Good ? "good" : c.Health == HealthLevel.Warning ? "warning" : c.Health == HealthLevel.Critical ? "critical" : "neutral";
                string glyph = c.Health == HealthLevel.Good ? "✓" : c.Health == HealthLevel.Neutral ? "–" : "!";
                h.Append("<tr><td class=\"name\">").Append(E(c.Name)).Append("</td><td><span class=\"status ").Append(cls).Append("\"><i aria-hidden=\"true\">").Append(glyph).Append("</i>").Append(E(c.HealthText)).Append("</span>");
                if (!string.IsNullOrEmpty(c.HealthDetail)) h.Append("<div class=\"detail\">").Append(E(c.HealthDetail)).Append("</div>");
                h.Append("</td><td>").Append(E(CameraTable.Dash(c.Model))).Append("</td><td>").Append(E(CameraTable.Dash(c.Firmware))).Append("</td><td>")
                    .Append(E(c.AppVersion == null ? "–" : c.AppText + (c.UpdateAvailable(latest) ? " (" + latest + " available)" : string.Empty))).Append("</td><td>")
                    .Append(E(c.Error != null || !c.Enabled ? "–" : c.HasCard ? Fmt.Sentence(c.SdState) : "No card")).Append("</td><td>").Append(E(CameraTable.CardLife(c))).Append("</td><td class=\"num\">")
                    .Append(E(c.AppAnswered ? (c.WriteErrors + c.WriteDropped).ToString(CultureInfo.CurrentCulture) : "–")).Append("</td></tr>");
            }

            h.Append("</tbody></table></section>");
        }

        /// <summary>A column chart as inline SVG: hairline grid, one accent, a title on every column for hover.</summary>
        private static void Columns(StringBuilder h, string caption, List<(DateTime Day, double? Value, string Text)> points)
        {
            const double W = 720, H = 170, Left = 34, Bottom = 22, Top = 8;
            double top = points.Where(p => p.Value != null).Select(p => p.Value.Value).DefaultIfEmpty(0).Max();
            double step = Nice.Step(top), max = Nice.Max(top, step);
            double plotW = W - Left, plotH = H - Bottom - Top, slot = plotW / Math.Max(1, points.Count), bar = Math.Min(24, slot * 0.62);
            h.Append("<figure><figcaption>").Append(E(caption)).Append("</figcaption><svg viewBox=\"0 0 ").Append(Num(W, 0)).Append(' ').Append(Num(H, 0))
                .Append("\" role=\"img\" aria-label=\"").Append(E(caption)).Append("\">");
            for (double t = 0; t <= max + step / 1000; t += step)
            {
                double y = Top + plotH - t / max * plotH;
                h.Append("<line class=\"").Append(t == 0 ? "base" : "grid").Append("\" x1=\"").Append(Num(Left, 1)).Append("\" x2=\"").Append(Num(W, 1)).Append("\" y1=\"").Append(Num(y, 1)).Append("\" y2=\"").Append(Num(y, 1)).Append("\"/>");
                h.Append("<text class=\"tick\" x=\"").Append(Num(Left - 6, 1)).Append("\" y=\"").Append(Num(y + 3.5, 1)).Append("\" text-anchor=\"end\">").Append(E(Nice.Number(t, step))).Append("</text>");
            }

            int every = Math.Max(1, (int)Math.Ceiling(48 / slot));
            every = (every + 6) / 7 * 7;
            for (int i = 0; i < points.Count; i++)
            {
                double x = Left + i * slot + (slot - bar) / 2;
                (DateTime day, double? v, string text) = points[i];
                if (v != null && v.Value > 0)
                {
                    double bh = Math.Max(1, v.Value / max * plotH), y = Top + plotH - bh, r = Math.Min(4, Math.Min(bar / 2, bh));
                    h.Append("<path class=\"col\" d=\"M").Append(Num(x, 2)).Append(',').Append(Num(Top + plotH, 2))
                        .Append("V").Append(Num(y + r, 2)).Append("Q").Append(Num(x, 2)).Append(',').Append(Num(y, 2)).Append(' ').Append(Num(x + r, 2)).Append(',').Append(Num(y, 2))
                        .Append("H").Append(Num(x + bar - r, 2)).Append("Q").Append(Num(x + bar, 2)).Append(',').Append(Num(y, 2)).Append(' ').Append(Num(x + bar, 2)).Append(',').Append(Num(y + r, 2))
                        .Append("V").Append(Num(Top + plotH, 2)).Append("Z\"><title>").Append(E(Metrics.DayTip(day) + ": " + text)).Append("</title></path>");
                }
                else
                {
                    h.Append("<rect class=\"hit\" x=\"").Append(Num(Left + i * slot, 2)).Append("\" y=\"").Append(Num(Top, 1)).Append("\" width=\"").Append(Num(slot, 2)).Append("\" height=\"").Append(Num(plotH, 1))
                        .Append("\"><title>").Append(E(Metrics.DayTip(day) + ": " + text)).Append("</title></rect>");
                }

                if ((points.Count - 1 - i) % every == 0)
                {
                    h.Append("<text class=\"tick\" x=\"").Append(Num(Left + i * slot + slot / 2, 1)).Append("\" y=\"").Append(Num(H - 6, 1)).Append("\" text-anchor=\"middle\">")
                        .Append(E(Fmt.ShortDate(day))).Append("</text>");
                }
            }

            h.Append("</svg></figure>");
        }

        private static void Stat(StringBuilder h, string label, string value, string detail) =>
            h.Append("<div class=\"stat\"><span class=\"label\">").Append(E(label)).Append("</span><span class=\"value\">").Append(E(value)).Append("</span><span class=\"detail\">").Append(E(detail)).Append("</span></div>");

        private static void Row(StringBuilder s, params string[] fields)
        {
            s.Append(string.Join(",", fields.Select(f =>
            {
                f = f ?? string.Empty;
                return f.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + f.Replace("\"", "\"\"") + "\"" : f;
            })));
            s.Append("\r\n");
        }

        private static string Num(double v, int decimals) => v.ToString("F" + decimals, Inv);

        private static string E(string s) => WebUtility.HtmlEncode(s ?? string.Empty);

        private const string Css = @"
:root{color-scheme:light;--page:#ffffff;--surface:#ffffff;--ink:#0b0b0b;--ink2:#52514e;--muted:#6b6a65;--grid:#e1e0d9;--base:#c3c2b7;--accent:#2a78d6;--track:#cde2fb;--good:#0ca30c;--warning:#fab219;--critical:#d03b3b;--neutral:#898781}
@media screen and (prefers-color-scheme:dark){:root{color-scheme:dark;--page:#111110;--surface:#1a1a19;--ink:#f0efec;--ink2:#c3c2b7;--muted:#9d9b94;--grid:#2c2c2a;--base:#4a4a45;--accent:#3987e5;--track:#184f95}}
*{box-sizing:border-box}
body{margin:0;background:var(--page);color:var(--ink);font:13px/1.45 'Segoe UI',system-ui,sans-serif}
main{max-width:960px;margin:0 auto;padding:40px 32px 32px}
header{display:flex;justify-content:space-between;align-items:flex-end;gap:16px;flex-wrap:wrap;padding-bottom:14px;border-bottom:2px solid var(--ink);margin-bottom:20px}
.brand{font-size:12px;font-weight:600;color:var(--accent)}
h1{margin:2px 0;font-size:26px;font-weight:600}
h2{margin:0 0 10px;font-size:16px;font-weight:600}
h3{margin:18px 0 8px;font-size:13px;font-weight:600}
.sub{color:var(--ink2)}
.meta{display:flex;flex-direction:column;align-items:flex-end;color:var(--ink2);font-size:12px}
section{margin:0 0 26px;break-inside:avoid-page}
.stats{display:grid;grid-template-columns:repeat(auto-fit,minmax(180px,1fr));gap:10px}
.stat{border:1px solid var(--grid);border-radius:8px;padding:10px 14px;display:flex;flex-direction:column;gap:2px}
.stat .label{font-size:12px;font-weight:600;color:var(--ink2)}
.stat .value{font-size:22px;font-weight:600}
.stat .detail{font-size:12px;color:var(--muted)}
table{width:100%;border-collapse:collapse;font-variant-numeric:tabular-nums}
th{text-align:left;font-size:12px;font-weight:600;color:var(--ink2);padding:6px 8px;border-bottom:1px solid var(--base)}
td{padding:7px 8px;border-bottom:1px solid var(--grid);vertical-align:top}
td.name{font-weight:600}
.num{text-align:right}
table.compact td{padding:4px 8px}
.barcol{min-width:220px}
.bar{display:inline-block;vertical-align:middle;width:120px;height:10px;margin-right:8px}
.bar span{display:block;height:100%;background:var(--accent);border-radius:0 3px 3px 0}
.status{display:inline-flex;align-items:center;gap:6px;font-weight:600}
.status i{display:inline-flex;align-items:center;justify-content:center;width:15px;height:15px;border-radius:50%;color:#fff;font-style:normal;font-size:10px;font-weight:700}
.status.good i{background:var(--good)}.status.warning i{background:var(--warning);color:#0b0b0b}.status.critical i{background:var(--critical)}.status.neutral i{background:var(--neutral)}
.detail{color:var(--muted);font-size:12px}
.note{color:var(--muted);font-size:12px;margin:8px 0 0}
figure{margin:0 0 12px}
figcaption{font-size:12px;color:var(--ink2);margin-bottom:4px}
svg{width:100%;height:auto;display:block}
svg .grid{stroke:var(--grid);stroke-width:1}
svg .base{stroke:var(--base);stroke-width:1}
svg .col{fill:var(--accent)}
svg .col:hover{opacity:.8}
svg .hit{fill:transparent}
svg .tick{fill:var(--muted);font-size:10px}
footer{display:flex;justify-content:space-between;gap:12px;flex-wrap:wrap;color:var(--muted);font-size:11px;border-top:1px solid var(--grid);padding-top:10px}
@media print{main{max-width:none;padding:0}body{font-size:11px}section{margin-bottom:18px}}
@page{margin:16mm 14mm}
";
    }
}
