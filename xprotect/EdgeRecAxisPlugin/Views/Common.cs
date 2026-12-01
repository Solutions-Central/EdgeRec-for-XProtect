using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using EdgeRecAxis.Setup.Ui;

namespace EdgeRecAxis.Setup.Views
{
    /// <summary>One local day of recordings (all cameras given); null when no camera has recordings left from that day.</summary>
    internal sealed class DayTotal
    {
        public DateTime Day { get; set; }

        public double? Bytes { get; set; }

        public double? Seconds { get; set; }
    }

    /// <summary>The numbers the pages and reports show, computed from camera statuses and their hourly history.</summary>
    internal static class Metrics
    {
        public static List<DayTotal> Days(IEnumerable<CameraStatus> cameras, int days)
        {
            DateTime today = DateTime.Today;
            List<CameraStatus> cams = cameras.Where(c => c.History != null && c.OldestRecording != null).ToList();
            var result = new List<DayTotal>();
            for (int i = days - 1; i >= 0; i--)
            {
                DateTime day = today.AddDays(-i), next = day.AddDays(1);
                double? bytes = null, seconds = null;
                foreach (CameraStatus c in cams)
                {
                    if (next <= c.OldestRecording.Value) continue;
                    (double b, double s) = c.History.Sum(day.ToUniversalTime(), next.ToUniversalTime());
                    bytes = (bytes ?? 0) + b;
                    seconds = (seconds ?? 0) + s;
                }

                result.Add(new DayTotal { Day = day, Bytes = bytes, Seconds = seconds });
            }

            return result;
        }

        /// <summary>The last <paramref name="hours"/> hours, the current one last: (local start, seconds of video, bytes).</summary>
        public static List<(DateTime Start, double? Seconds, double? Bytes)> Hours(CameraStatus c, int hours)
        {
            DateTime now = DateTime.UtcNow;
            var current = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);
            var result = new List<(DateTime, double?, double?)>();
            for (int i = hours - 1; i >= 0; i--)
            {
                DateTime start = current.AddHours(-i);
                if (c.History == null || c.OldestRecording == null || start.AddHours(1).ToLocalTime() <= c.OldestRecording.Value)
                {
                    result.Add((start.ToLocalTime(), null, null));
                    continue;
                }

                (double b, double s) = c.History.Sum(start, start.AddHours(1));
                result.Add((start.ToLocalTime(), s, b));
            }

            return result;
        }

        /// <summary>
        /// A camera's average per day over its last <paramref name="days"/> whole days (days the card holds completely);
        /// null without one.
        /// </summary>
        public static double? CameraPerDay(CameraStatus c, Func<(double Bytes, double Seconds), double> pick, int days = 7)
        {
            if (c.History == null || c.OldestRecording == null) return null;
            var values = new List<double>();
            for (int i = 1; i <= days; i++)
            {
                DateTime day = DateTime.Today.AddDays(-i);
                if (day <= c.OldestRecording.Value.Date) break;
                values.Add(pick(c.History.Sum(day.ToUniversalTime(), day.AddDays(1).ToUniversalTime())));
            }

            return values.Count == 0 ? (double?)null : values.Average();
        }

        /// <summary>The cameras' averages added up (a camera without whole days is left out); null when none has one.</summary>
        public static double? PerDay(IEnumerable<CameraStatus> cameras, Func<(double Bytes, double Seconds), double> pick)
        {
            List<double> each = cameras.Select(c => CameraPerDay(c, pick)).Where(v => v != null).Select(v => v.Value).ToList();
            return each.Count == 0 ? (double?)null : each.Sum();
        }

        public static double Today(IEnumerable<CameraStatus> cameras, Func<(double Bytes, double Seconds), double> pick) =>
            cameras.Where(c => c.History != null)
                .Sum(c => pick(c.History.Sum(DateTime.Today.ToUniversalTime(), DateTime.Today.AddDays(1).ToUniversalTime())));

        public static double Bytes((double Bytes, double Seconds) v) => v.Bytes;

        public static double Seconds((double Bytes, double Seconds) v) => v.Seconds;

        /// <summary>Columns for "Data Written per Day" (GB).</summary>
        public static List<ChartPoint> BytesPerDay(List<DayTotal> days) => days.Select(d => new ChartPoint
        {
            Axis = Fmt.ShortDate(d.Day),
            Tip = DayTip(d.Day),
            Value = d.Bytes == null ? (double?)null : Fmt.Gigabytes(d.Bytes.Value),
            ValueText = d.Bytes == null ? "No recordings left from this day" : Fmt.Bytes(d.Bytes.Value) + " written",
        }).ToList();

        /// <summary>Columns for "Video Recorded per Day" (hours).</summary>
        public static List<ChartPoint> HoursPerDay(List<DayTotal> days) => days.Select(d => new ChartPoint
        {
            Axis = Fmt.ShortDate(d.Day),
            Tip = DayTip(d.Day),
            Value = d.Seconds == null ? (double?)null : d.Seconds.Value / 3600,
            ValueText = d.Seconds == null ? "No recordings left from this day" : Fmt.Hours(d.Seconds.Value) + " of video",
        }).ToList();

        /// <summary>"Days before Nov 8 have no recordings left on the card(s)."; null when every day has some.</summary>
        public static string MissingDaysNote(List<DayTotal> days, bool oneCard)
        {
            DayTotal first = days.FirstOrDefault(d => d.Bytes != null);
            if (first == null || first == days[0]) return null;
            return "Days before " + Fmt.ShortDate(first.Day) + " have no recordings left on " + (oneCard ? "the card." : "the cards.");
        }

        /// <summary>"Driveway South and Q1656 Lab keep no history: ..." for cameras whose app keeps no statistics.</summary>
        public static string NoHistoryNote(IEnumerable<CameraStatus> cameras)
        {
            List<CameraStatus> without = cameras.Where(c => c.AppAnswered && c.History == null).ToList();
            if (without.Count == 0) return null;
            string names = Names(without.Select(c => c.Name).ToList());
            return names + (without.Count == 1 ? " has" : " have") + " no history here yet: " + Fmt.Lower(without[0].HistoryError, "its camera app keeps no statistics").TrimEnd('.') + ".";
        }

        public static string Names(IList<string> names)
        {
            if (names.Count == 0) return string.Empty;
            if (names.Count == 1) return names[0];
            if (names.Count <= 3) return string.Join(", ", names.Take(names.Count - 1)) + " and " + names.Last();
            return names[0] + ", " + names[1] + " and " + (names.Count - 2) + " more";
        }

        public static string DayTip(DateTime day) =>
            day.ToString("ddd, MMM d", CultureInfo.CurrentCulture) + (day == DateTime.Today ? " (so far)" : string.Empty);

        /// <summary>"High · dynamic GOP up to 10 s" from the camera's settings.</summary>
        public static string Compression(CameraStatus c)
        {
            string zip = string.IsNullOrEmpty(c.Zipstream) ? null : "Zipstream " + Fmt.Lower(c.Zipstream, string.Empty);
            string gop = null;
            if (c.GopMode == "dynamic" && c.MaxGopFrames > 0 && c.Main.Fps > 0) gop = "dynamic GOP up to " + Math.Round(c.MaxGopFrames / c.Main.Fps) + " s";
            else if (!string.IsNullOrEmpty(c.GopMode)) gop = Fmt.Lower(c.GopMode, string.Empty) + " GOP";
            return Fmt.Sentence(string.Join(" · ", new[] { zip, gop }.Where(x => !string.IsNullOrEmpty(x))));
        }

        /// <summary>How the camera decides what to record, in a sentence.</summary>
        public static string RecordingSentence(CameraStatus c)
        {
            switch (c.RecordingMode)
            {
                case "continuous":
                    return "This camera records continuously.";
                case "people":
                case "vehicles":
                case "people_vehicles":
                    return "This camera records when " + Fmt.Lower(c.RecordingModeText, "objects") + " are in view, with " + c.PreBufferSeconds + " s before and " + c.PostBufferSeconds + " s after.";
                default:
                    return null;
            }
        }

        /// <summary>The worst problem across cameras as a banner message; null when all are fine.</summary>
        public static (HealthLevel Level, string Message)? Problems(IList<CameraStatus> cameras)
        {
            List<CameraStatus> bad = cameras.Where(c => c.Health == HealthLevel.Critical || c.Health == HealthLevel.Warning)
                .OrderBy(c => c.Health == HealthLevel.Critical ? 0 : 1).ToList();
            if (bad.Count == 0) return null;
            CameraStatus first = bad[0];
            string message = first.Name + ": " + first.HealthDetail;
            if (bad.Count > 1) message += " " + (bad.Count - 1) + (bad.Count == 2 ? " more camera needs" : " more cameras need") + " attention.";
            return (first.Health, message);
        }
    }

    /// <summary>The camera tables' columns and rows.</summary>
    internal static class CameraTable
    {
        public const string RecordingTime = "Recording Time";

        public static void FleetColumns(TableCard table)
        {
            table.AddColumn("Status", 90, 80, TableCard.StatusKind);
            table.AddColumn("Camera", 130, 140, bold: true);
            table.AddColumn("Product", 100, 90);
            table.AddColumn("Model", 110, 110);
            table.AddColumn("Address", 90, 80);
            table.AddColumn(RecordingTime, 100, 80, right: true);
            table.AddColumn("SD Card", 130, 110, TableCard.MeterKind);
            table.AddColumn("Card Life", 90, 80);
            table.AddColumn("App Version", 110, 100, TableCard.BadgeKind);
            table.Grid.CellFormatting += FormatDays;
        }

        public static void FillFleet(TableCard table, IEnumerable<CameraStatus> cameras, Func<CameraStatus, Version> latest)
        {
            table.Grid.Rows.Clear();
            foreach (CameraStatus c in cameras)
            {
                int i = table.Grid.Rows.Add(c.HealthText, c.Name, c.Product.Name, Dash(c.Model), Dash(c.Address), Days(c), Meter(c), CardLife(c), c.AppVersion == null ? "–" : c.AppText);
                DataGridViewRow row = table.Grid.Rows[i];
                row.Tag = c;
                row.Cells[0].Tag = c.Health;
                row.Cells[6].Tag = MeterText(c);
                Version v = latest(c);
                row.Cells[8].Tag = c.UpdateAvailable(v) ? v + " available" : null;
            }

            table.Unselect();
        }

        public static object Days(CameraStatus c) => c.RetentionDays ?? (object)null;

        public static object Meter(CameraStatus c) => c.HasCard ? c.SdUsedFraction : (object)null;

        public static string MeterText(CameraStatus c) => c.HasCard ? Fmt.Percent(c.SdUsedFraction) : c.Error != null || !c.Enabled ? "–" : "No card";

        public static string CardLife(CameraStatus c) => c.Error != null || !c.Enabled ? "–" : c.CardLifeText;

        public static string Dash(string s) => string.IsNullOrEmpty(s) ? "–" : s;

        /// <summary>Shows the "Recording Time" column's days (kept as numbers so the column sorts).</summary>
        public static void FormatDays(object sender, DataGridViewCellFormattingEventArgs e)
        {
            var grid = (DataGridView)sender;
            if (e.RowIndex < 0 || grid.Columns[e.ColumnIndex].Name != RecordingTime) return;
            var c = grid.Rows[e.RowIndex].Tag as CameraStatus;
            e.Value = e.Value is double d ? Fmt.Days(d) : c == null || c.Error != null || !c.Enabled || !c.HasCard ? "–" : "Estimating";
            e.FormattingApplied = true;
        }
    }
}
