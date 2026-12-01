using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

namespace EdgeRecAxis.Setup.Ui
{
    /// <summary>
    /// The colors of the EdgeRec pages. One accent (blue) carries data; status colors (good, warning, critical) only ever
    /// appear with an icon and a word. Light is the default; dark is chosen when the Management Client's own background is dark.
    /// </summary>
    internal sealed class Palette
    {
        public static readonly Palette Light = new Palette
        {
            IsDark = false,
            Page = Hex(0xf3f3f1),
            Surface = Hex(0xfcfcfb),
            Raised = Hex(0xffffff),
            Border = Hex(0xdedcd5),
            Control = Hex(0xc9c8c2),
            Ink = Hex(0x0b0b0b),
            Ink2 = Hex(0x52514e),
            Muted = Hex(0x6b6a65),
            Grid = Hex(0xe1e0d9),
            Baseline = Hex(0xc3c2b7),
            Accent = Hex(0x2a78d6),
            AccentStrong = Hex(0x1c5cab),
            AccentTrack = Hex(0xcde2fb),
            AccentWash = Hex(0xeef5fd),
            Selection = Hex(0xe3eefc),
            Good = Hex(0x0ca30c),
            GoodText = Hex(0x006300),
            Warning = Hex(0xfab219),
            Critical = Hex(0xd03b3b),
            Neutral = Hex(0x898781),
        };

        public static readonly Palette Dark = new Palette
        {
            IsDark = true,
            Page = Hex(0x111110),
            Surface = Hex(0x1a1a19),
            Raised = Hex(0x262624),
            Border = Hex(0x33332f),
            Control = Hex(0x4a4a45),
            Ink = Hex(0xf0efec),
            Ink2 = Hex(0xc3c2b7),
            Muted = Hex(0x9d9b94),
            Grid = Hex(0x2c2c2a),
            Baseline = Hex(0x4a4a45),
            Accent = Hex(0x3987e5),
            AccentStrong = Hex(0x86b6ef),
            AccentTrack = Hex(0x184f95),
            AccentWash = Hex(0x14243a),
            Selection = Hex(0x1d3557),
            Good = Hex(0x0ca30c),
            GoodText = Hex(0x0ca30c),
            Warning = Hex(0xfab219),
            Critical = Hex(0xd03b3b),
            Neutral = Hex(0x898781),
        };

        public static Palette Current { get; set; } = Light;

        public bool IsDark { get; private set; }

        public Color Page { get; private set; }

        public Color Surface { get; private set; }

        public Color Raised { get; private set; }

        public Color Border { get; private set; }

        public Color Control { get; private set; }

        public Color Ink { get; private set; }

        public Color Ink2 { get; private set; }

        public Color Muted { get; private set; }

        public Color Grid { get; private set; }

        public Color Baseline { get; private set; }

        public Color Accent { get; private set; }

        public Color AccentStrong { get; private set; }

        public Color AccentTrack { get; private set; }

        public Color AccentWash { get; private set; }

        public Color Selection { get; private set; }

        public Color Good { get; private set; }

        public Color GoodText { get; private set; }

        public Color Warning { get; private set; }

        public Color Critical { get; private set; }

        public Color Neutral { get; private set; }

        /// <summary>Picks light or dark from the background the host gives the page.</summary>
        public static void Detect(Control host)
        {
            Color back = host?.Parent?.BackColor ?? SystemColors.Control;
            Current = back.GetBrightness() < 0.35f ? Dark : Light;
        }

        public Color Status(HealthLevel level)
        {
            switch (level)
            {
                case HealthLevel.Good: return Good;
                case HealthLevel.Warning: return Warning;
                case HealthLevel.Critical: return Critical;
                default: return Neutral;
            }
        }

        private static Color Hex(int rgb) => Color.FromArgb(255, (rgb >> 16) & 0xff, (rgb >> 8) & 0xff, rgb & 0xff);
    }

    /// <summary>The pages' type: Segoe UI throughout, semibold for titles and values.</summary>
    internal static class Fonts
    {
        public static readonly Font Title = new Font("Segoe UI Semibold", 15f);
        public static readonly Font Section = new Font("Segoe UI Semibold", 10f);
        public static readonly Font Body = new Font("Segoe UI", 9f);
        public static readonly Font BodyBold = new Font("Segoe UI Semibold", 9f);
        public static readonly Font Small = new Font("Segoe UI", 8.25f);
        public static readonly Font SmallBold = new Font("Segoe UI Semibold", 8.25f);
        public static readonly Font Value = new Font("Segoe UI Semibold", 17f);
    }

    /// <summary>Drawing helpers shared by the widgets.</summary>
    internal static class Draw
    {
        public const TextFormatFlags Left = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        public const TextFormatFlags Right = TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        public const TextFormatFlags Center = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        public const TextFormatFlags Wrap = TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;

        public static int Scale(Control c, double px) => (int)Math.Round(px * (c?.DeviceDpi ?? 96) / 96.0);

        public static Size Measure(string text, Font font) =>
            TextRenderer.MeasureText(string.IsNullOrEmpty(text) ? " " : text, font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

        public static int LineHeight(Font font) => Measure("Ag", font).Height;

        public static int WrappedHeight(string text, Font font, int width) =>
            TextRenderer.MeasureText(string.IsNullOrEmpty(text) ? " " : text, font, new Size(Math.Max(1, width), int.MaxValue), Wrap).Height;

        public static void Text(Graphics g, string text, Font font, Color color, Rectangle r, TextFormatFlags flags) =>
            TextRenderer.DrawText(g, text ?? string.Empty, font, r, color, flags);

        public static GraphicsPath Round(RectangleF r, float radius) => Corners(r, radius, radius, radius, radius);

        /// <summary>A column: rounded data end at the top, square at the baseline.</summary>
        public static GraphicsPath RoundTop(RectangleF r, float radius) => Corners(r, radius, radius, 0, 0);

        /// <summary>A horizontal bar: rounded data end at the right, square at the baseline.</summary>
        public static GraphicsPath RoundRight(RectangleF r, float radius) => Corners(r, 0, radius, radius, 0);

        public static void Fill(Graphics g, GraphicsPath path, Color color)
        {
            using (var b = new SolidBrush(color)) g.FillPath(b, path);
        }

        /// <summary>A filled circle in the status color with a white glyph: check (good), ! (warning, critical), – (neutral).</summary>
        public static void StatusIcon(Graphics g, HealthLevel level, RectangleF r)
        {
            Palette p = Palette.Current;
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(p.Status(level))) g.FillEllipse(b, r);
            Color ink = level == HealthLevel.Warning ? Color.FromArgb(0x0b, 0x0b, 0x0b) : Color.White;
            using (var pen = new Pen(ink, Math.Max(1.4f, r.Width / 8f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                float x = r.X, y = r.Y, w = r.Width, h = r.Height;
                switch (level)
                {
                    case HealthLevel.Good:
                        g.DrawLines(pen, new[] { new PointF(x + w * 0.28f, y + h * 0.52f), new PointF(x + w * 0.43f, y + h * 0.66f), new PointF(x + w * 0.72f, y + h * 0.36f) });
                        break;
                    case HealthLevel.Warning:
                    case HealthLevel.Critical:
                        g.DrawLine(pen, x + w / 2, y + h * 0.26f, x + w / 2, y + h * 0.56f);
                        g.DrawLine(pen, x + w / 2, y + h * 0.74f, x + w / 2, y + h * 0.75f);
                        break;
                    default:
                        g.DrawLine(pen, x + w * 0.3f, y + h / 2, x + w * 0.7f, y + h / 2);
                        break;
                }
            }

            g.SmoothingMode = old;
        }

        /// <summary>A blue circle with an up arrow: an update is available.</summary>
        public static void UpdateIcon(Graphics g, RectangleF r)
        {
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(Palette.Current.Accent)) g.FillEllipse(b, r);
            using (var pen = new Pen(Color.White, Math.Max(1.4f, r.Width / 8f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                float x = r.X, y = r.Y, w = r.Width, h = r.Height;
                g.DrawLine(pen, x + w / 2, y + h * 0.72f, x + w / 2, y + h * 0.3f);
                g.DrawLines(pen, new[] { new PointF(x + w * 0.32f, y + h * 0.46f), new PointF(x + w / 2, y + h * 0.28f), new PointF(x + w * 0.68f, y + h * 0.46f) });
            }

            g.SmoothingMode = old;
        }

        /// <summary>A hover box with a bold first line, kept inside <paramref name="bounds"/>; above the anchor when it fits.</summary>
        public static void Tooltip(Control owner, Graphics g, Rectangle bounds, Point anchor, string title, string value)
        {
            Palette p = Palette.Current;
            int pad = Scale(owner, 8), gap = Scale(owner, 2);
            Size t = Measure(title, Fonts.BodyBold), v = Measure(value, Fonts.Body);
            int w = Math.Max(t.Width, v.Width) + 2 * pad, h = t.Height + gap + v.Height + 2 * pad;
            int x = Math.Max(bounds.Left, Math.Min(bounds.Right - w, anchor.X - w / 2));
            int y = anchor.Y - h - Scale(owner, 8);
            if (y < bounds.Top) y = Math.Min(bounds.Bottom - h, anchor.Y + Scale(owner, 8));
            var box = new RectangleF(x, y, w, h);
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath shadow = Round(new RectangleF(x + 1, y + 2, w, h), Scale(owner, 6)))
                Fill(g, shadow, Color.FromArgb(p.IsDark ? 90 : 28, 0, 0, 0));
            using (GraphicsPath path = Round(box, Scale(owner, 6)))
            {
                Fill(g, path, p.Raised);
                using (var pen = new Pen(p.Border)) g.DrawPath(pen, path);
            }

            g.SmoothingMode = old;
            Text(g, title, Fonts.BodyBold, p.Ink, new Rectangle(x + pad, y + pad, w - 2 * pad, t.Height), Left);
            Text(g, value, Fonts.Body, p.Ink2, new Rectangle(x + pad, y + pad + t.Height + gap, w - 2 * pad, v.Height), Left);
        }

        private static GraphicsPath Corners(RectangleF r, float tl, float tr, float br, float bl)
        {
            float max = Math.Min(r.Width, r.Height) / 2;
            tl = Math.Min(tl, max);
            tr = Math.Min(tr, max);
            br = Math.Min(br, max);
            bl = Math.Min(bl, max);
            var path = new GraphicsPath();
            if (tl > 0) path.AddArc(r.Left, r.Top, tl * 2, tl * 2, 180, 90);
            else path.AddLine(r.Left, r.Top, r.Left, r.Top);
            if (tr > 0) path.AddArc(r.Right - tr * 2, r.Top, tr * 2, tr * 2, 270, 90);
            else path.AddLine(r.Right, r.Top, r.Right, r.Top);
            if (br > 0) path.AddArc(r.Right - br * 2, r.Bottom - br * 2, br * 2, br * 2, 0, 90);
            else path.AddLine(r.Right, r.Bottom, r.Right, r.Bottom);
            if (bl > 0) path.AddArc(r.Left, r.Bottom - bl * 2, bl * 2, bl * 2, 90, 90);
            else path.AddLine(r.Left, r.Bottom, r.Left, r.Bottom);
            path.CloseFigure();
            return path;
        }
    }

    /// <summary>How numbers, sizes and times read on the pages (and in reports).</summary>
    internal static class Fmt
    {
        private static readonly CultureInfo C = CultureInfo.CurrentCulture;

        /// <summary>Starts a message with a capital letter (driver and camera messages often start lowercase).</summary>
        public static string Sentence(string text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
            text = text.Trim();
            return text.Length == 0 ? text : char.ToUpper(text[0], C) + text.Substring(1);
        }

        /// <summary>Lowercase for use inside a sentence ("Stopped" -> "stopped"); the fallback when empty.</summary>
        public static string Lower(string text, string fallback) => string.IsNullOrEmpty(text) ? fallback : text.ToLower(C);

        public static string Bytes(double bytes)
        {
            const double Gb = 1024.0 * 1024 * 1024;
            if (bytes >= 1024 * Gb) return (bytes / (1024 * Gb)).ToString("0.0#", C) + " TB";
            if (bytes >= 100 * Gb) return (bytes / Gb).ToString("0", C) + " GB";
            if (bytes >= Gb) return (bytes / Gb).ToString("0.0", C) + " GB";
            if (bytes >= 1024 * 1024) return (bytes / (1024 * 1024)).ToString("0", C) + " MB";
            return bytes <= 0 ? "0 MB" : "<1 MB";
        }

        public static double Gigabytes(double bytes) => bytes / (1024.0 * 1024 * 1024);

        public static string Days(double days)
        {
            if (days < 1) return Math.Max(1, Math.Round(days * 24)).ToString(C) + (Math.Round(days * 24) <= 1 ? " hour" : " hours");
            if (days < 10) return days.ToString("0.0", C) + " days";
            return Math.Round(days).ToString(C) + " days";
        }

        public static string Hours(double seconds)
        {
            double h = seconds / 3600;
            if (h < 1) return Math.Round(seconds / 60).ToString(C) + " min";
            return h.ToString(h < 10 ? "0.0" : "0", C) + " h";
        }

        public static string Percent(double fraction) => Math.Round(fraction * 100).ToString(C) + "%";

        public static string Bitrate(double bps) => bps >= 1e6 ? (bps / 1e6).ToString("0.0", C) + " Mbit/s" : Math.Round(bps / 1e3).ToString(C) + " kbit/s";

        public static string Clock(DateTime t) => t.ToString("t", C);

        /// <summary>"Today, 4:41 PM", "Yesterday, 9:12 AM" or "Nov 15, 4:05 PM".</summary>
        public static string When(DateTime t)
        {
            if (t.Date == DateTime.Today) return "Today, " + Clock(t);
            if (t.Date == DateTime.Today.AddDays(-1)) return "Yesterday, " + Clock(t);
            return t.ToString("MMM d", C) + ", " + Clock(t);
        }

        public static string ShortDate(DateTime t) => t.ToString("MMM d", C);

        public static string Hour(DateTime t) => t.ToString("h tt", C);
    }

    /// <summary>Round axis maxima and steps (1, 2, 2.5, 5 x 10^n).</summary>
    internal static class Nice
    {
        public static double Step(double max, int intervals = 4)
        {
            if (max <= 0) return 1;
            double raw = max / intervals;
            double mag = Math.Pow(10, Math.Floor(Math.Log10(raw)));
            double n = raw / mag;
            double step = n <= 1 ? 1 : n <= 2 ? 2 : n <= 2.5 ? 2.5 : n <= 5 ? 5 : 10;
            return step * mag;
        }

        public static double Max(double max, double step) => max <= 0 ? step * 4 : Math.Ceiling(max / step - 1e-9) * step;

        public static string Number(double v) => v.ToString(Math.Abs(v % 1) < 1e-9 ? "0" : "0.#", CultureInfo.CurrentCulture);

        /// <summary>An axis tick with as many decimals as the step needs (0.025 steps: "0.025", "0.05", ...).</summary>
        public static string Number(double v, double step)
        {
            int decimals = 0;
            while (decimals < 4 && Math.Abs(step * Math.Pow(10, decimals) - Math.Round(step * Math.Pow(10, decimals))) > 1e-6) decimals++;
            return v.ToString("0." + new string('#', Math.Max(1, decimals)), CultureInfo.CurrentCulture).TrimEnd('.');
        }
    }
}
