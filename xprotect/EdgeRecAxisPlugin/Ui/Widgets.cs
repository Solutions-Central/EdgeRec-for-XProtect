using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace EdgeRecAxis.Setup.Ui
{
    /// <summary>A rounded panel on the page with an optional title, subtitle, note (top right) and footnote.</summary>
    internal abstract class Card : Control, IFlow
    {
        protected Card()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            Font = Fonts.Body;
        }

        public string Title { get; set; }

        public string Subtitle { get; set; }

        public string Note { get; set; }

        public string Footnote { get; set; }

        protected int Pad => S(16);

        protected int HeaderHeight
        {
            get
            {
                if (string.IsNullOrEmpty(Title)) return 0;
                int h = Draw.LineHeight(Fonts.Section);
                if (!string.IsNullOrEmpty(Subtitle)) h += S(2) + Draw.LineHeight(Fonts.Small);
                return h + S(12);
            }
        }

        protected Rectangle BodyRect
        {
            get
            {
                int inner = Width - 2 * Pad;
                int top = Pad + HeaderHeight;
                return new Rectangle(Pad, top, inner, Math.Max(0, Height - top - Pad - FootHeight(inner)));
            }
        }

        public virtual int HeightFor(int width) => 2 * Pad + HeaderHeight + BodyHeight(width - 2 * Pad) + FootHeight(width - 2 * Pad);

        protected int S(double px) => Draw.Scale(this, px);

        protected int FootHeight(int width) => string.IsNullOrEmpty(Footnote) ? 0 : S(10) + Draw.WrappedHeight(Footnote, Fonts.Small, width);

        protected abstract int BodyHeight(int width);

        protected abstract void PaintBody(Graphics g, Rectangle body);

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette p = Palette.Current;
            Graphics g = e.Graphics;
            g.Clear(Parent?.BackColor ?? p.Page);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath path = Draw.Round(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), S(8)))
            {
                Draw.Fill(g, path, p.Surface);
                using (var pen = new Pen(p.Border)) g.DrawPath(pen, path);
            }

            g.SmoothingMode = SmoothingMode.None;
            int inner = Width - 2 * Pad;
            if (!string.IsNullOrEmpty(Title))
            {
                int th = Draw.LineHeight(Fonts.Section);
                int noteW = string.IsNullOrEmpty(Note) ? 0 : Math.Min(inner / 2, Draw.Measure(Note, Fonts.Small).Width + 2);
                Draw.Text(g, Title, Fonts.Section, p.Ink, new Rectangle(Pad, Pad, inner - noteW - S(8), th), Draw.Left);
                if (noteW > 0) Draw.Text(g, Note, Fonts.Small, p.Ink2, new Rectangle(Width - Pad - noteW, Pad, noteW, th), Draw.Right);
                if (!string.IsNullOrEmpty(Subtitle))
                    Draw.Text(g, Subtitle, Fonts.Small, p.Muted, new Rectangle(Pad, Pad + th + S(2), inner, Draw.LineHeight(Fonts.Small)), Draw.Left);
            }

            Rectangle body = BodyRect;
            PaintBody(g, body);
            if (!string.IsNullOrEmpty(Footnote))
                Draw.Text(g, Footnote, Fonts.Small, p.Muted, new Rectangle(Pad, body.Bottom + S(10), inner, FootHeight(inner)), Draw.Wrap);
        }
    }

    /// <summary>A headline number: label, value and a detail line, with an optional status icon.</summary>
    internal sealed class StatTile : Card
    {
        public string Label { get; set; }

        public string Value { get; set; }

        public string Detail { get; set; }

        public HealthLevel? Icon { get; set; }

        public bool ShowUpdateIcon { get; set; }

        public void Set(string label, string value, string detail, HealthLevel? icon = null, bool update = false)
        {
            Label = label;
            Value = value;
            Detail = detail;
            Icon = icon;
            ShowUpdateIcon = update;
            Invalidate();
        }

        public override int HeightFor(int width) =>
            2 * Pad + Draw.LineHeight(Fonts.SmallBold) + S(4) + Draw.LineHeight(Fonts.Value) + S(4) + Draw.LineHeight(Fonts.Small);

        protected override int BodyHeight(int width) => 0;

        protected override void PaintBody(Graphics g, Rectangle body)
        {
            Palette p = Palette.Current;
            int w = Width - 2 * Pad, y = Pad;
            int h1 = Draw.LineHeight(Fonts.SmallBold), h2 = Draw.LineHeight(Fonts.Value), h3 = Draw.LineHeight(Fonts.Small);
            Draw.Text(g, Label, Fonts.SmallBold, p.Ink2, new Rectangle(Pad, y, w, h1), Draw.Left);
            y += h1 + S(4);
            Draw.Text(g, Value, Fonts.Value, p.Ink, new Rectangle(Pad - S(1), y, w, h2), Draw.Left);
            y += h2 + S(4);
            int x = Pad;
            if (Icon != null || ShowUpdateIcon)
            {
                int s = S(14);
                var r = new RectangleF(x, y + (h3 - s) / 2f, s, s);
                if (ShowUpdateIcon) Draw.UpdateIcon(g, r);
                else Draw.StatusIcon(g, Icon.Value, r);
                x += s + S(6);
            }

            Draw.Text(g, Detail, Fonts.Small, p.Muted, new Rectangle(x, y, Width - Pad - x, h3), Draw.Left);
        }
    }

    /// <summary>One column of a column chart.</summary>
    internal sealed class ChartPoint
    {
        /// <summary>The axis label (shown for every few columns, newest first).</summary>
        public string Axis { get; set; }

        public string Tip { get; set; }

        /// <summary>Null: no data for this column (nothing is drawn; the tooltip says why).</summary>
        public double? Value { get; set; }

        public string ValueText { get; set; }
    }

    /// <summary>A column chart over time: one accent, hairline grid, rounded column ends, a tooltip on hover.</summary>
    internal sealed class ColumnChart : Card
    {
        private int _hover = -1;
        private Rectangle _plot;
        private float _slot;
        private double _max;

        public List<ChartPoint> Points { get; private set; } = new List<ChartPoint>();

        /// <summary>A fixed axis maximum (60 for minutes in an hour); otherwise a round number above the largest value.</summary>
        public double? FixedMax { get; set; }

        /// <summary>Axis labels at least this many columns apart (7 for days: one a week).</summary>
        public int LabelStep { get; set; } = 1;

        public string EmptyText { get; set; } = "No data yet.";

        public void SetPoints(List<ChartPoint> points)
        {
            Points = points ?? new List<ChartPoint>();
            _hover = -1;
            Invalidate();
        }

        protected override int BodyHeight(int width) => S(180) + Draw.LineHeight(Fonts.Small) + S(8);

        protected override void PaintBody(Graphics g, Rectangle body)
        {
            Palette p = Palette.Current;
            _plot = Rectangle.Empty;
            if (Points.Count == 0 || Points.All(x => x.Value == null))
            {
                Draw.Text(g, EmptyText, Fonts.Body, p.Muted, body, Draw.Center);
                return;
            }

            double top = Points.Where(x => x.Value != null).Max(x => x.Value.Value);
            double step;
            if (FixedMax != null)
            {
                _max = FixedMax.Value;
                step = Nice.Step(_max, 3);
            }
            else
            {
                step = Nice.Step(top);
                _max = Nice.Max(top, step);
            }

            var ticks = new List<double>();
            for (double v = 0; v <= _max + step / 1000; v += step) ticks.Add(v);
            int lh = Draw.LineHeight(Fonts.Small);
            int tickW = ticks.Max(t => Draw.Measure(Nice.Number(t, step), Fonts.Small).Width) + S(8);
            int labelH = lh + S(8);
            _plot = new Rectangle(body.Left + tickW, body.Top + lh / 2, body.Width - tickW, body.Height - labelH - lh / 2);
            using (var grid = new Pen(p.Grid))
            using (var baseline = new Pen(p.Baseline))
            {
                foreach (double t in ticks)
                {
                    int y = _plot.Bottom - (int)Math.Round(t / _max * _plot.Height);
                    g.DrawLine(t == 0 ? baseline : grid, _plot.Left, y, _plot.Right, y);
                    Draw.Text(g, Nice.Number(t, step), Fonts.Small, p.Muted, new Rectangle(body.Left, y - lh / 2, tickW - S(8), lh), Draw.Right);
                }
            }

            int n = Points.Count;
            _slot = _plot.Width / (float)n;
            float barW = Math.Max(S(2), Math.Min(S(24), _slot * 0.62f));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            for (int i = 0; i < n; i++)
            {
                double? v = Points[i].Value;
                if (v == null || v.Value <= 0) continue;
                float h = Math.Max(1f, (float)(Math.Min(v.Value, _max) / _max * _plot.Height));
                float x = _plot.Left + i * _slot + (_slot - barW) / 2;
                using (GraphicsPath path = Draw.RoundTop(new RectangleF(x, _plot.Bottom - h, barW, h), S(4)))
                    Draw.Fill(g, path, i == _hover ? p.AccentStrong : p.Accent);
            }

            g.SmoothingMode = SmoothingMode.None;
            int labelW = Points.Max(pt => Draw.Measure(pt.Axis, Fonts.Small).Width) + S(12);
            int every = Math.Max(1, (int)Math.Ceiling(labelW / _slot));
            every = (every + LabelStep - 1) / LabelStep * LabelStep;
            for (int i = n - 1; i >= 0; i -= every)
            {
                int cx = (int)(_plot.Left + i * _slot + _slot / 2);
                int x = Math.Max(body.Left, Math.Min(body.Right - labelW, cx - labelW / 2));
                Draw.Text(g, Points[i].Axis, Fonts.Small, p.Muted, new Rectangle(x, _plot.Bottom + S(6), labelW, lh), Draw.Center);
            }

            if (_hover >= 0 && _hover < n)
            {
                ChartPoint pt = Points[_hover];
                float h = pt.Value == null ? 0 : (float)(Math.Min(pt.Value.Value, _max) / _max * _plot.Height);
                var anchor = new Point((int)(_plot.Left + _hover * _slot + _slot / 2), (int)(_plot.Bottom - h));
                Rectangle bounds = ClientRectangle;
                bounds.Inflate(-S(4), -S(4));
                Draw.Tooltip(this, g, bounds, anchor, pt.Tip, pt.ValueText);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int i = -1;
            Rectangle body = BodyRect;
            if (!_plot.IsEmpty && e.X >= _plot.Left && e.X < _plot.Right && e.Y >= body.Top && e.Y <= body.Bottom)
                i = Math.Min(Points.Count - 1, (int)((e.X - _plot.Left) / _slot));
            if (i == _hover) return;
            _hover = i;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hover < 0) return;
            _hover = -1;
            Invalidate();
        }
    }

    /// <summary>One row of a bar list.</summary>
    internal sealed class BarRow
    {
        public string Name { get; set; }

        /// <summary>Bar length, 0..1; null: no bar, only the value text (muted).</summary>
        public double? Fraction { get; set; }

        public string ValueText { get; set; }

        public string TipTitle { get; set; }

        public string TipText { get; set; }
    }

    /// <summary>
    /// A row per camera: a horizontal bar from a common baseline with its value at the tip, or (Meter) a filled track
    /// with the value at the right.
    /// </summary>
    internal sealed class BarList : Card
    {
        private int _hover = -1;

        public List<BarRow> Rows { get; private set; } = new List<BarRow>();

        public bool Meter { get; set; }

        public int MaxRows { get; set; } = 12;

        public string EmptyText { get; set; } = "No cameras.";

        private int RowH => S(30);

        private int ShownRows => Math.Min(Rows.Count, MaxRows);

        public void SetRows(List<BarRow> rows)
        {
            Rows = rows ?? new List<BarRow>();
            _hover = -1;
            Invalidate();
        }

        protected override int BodyHeight(int width) =>
            Rows.Count == 0 ? S(36) : ShownRows * RowH + (Rows.Count > MaxRows ? Draw.LineHeight(Fonts.Small) + S(6) : 0);

        protected override void PaintBody(Graphics g, Rectangle body)
        {
            Palette p = Palette.Current;
            if (Rows.Count == 0)
            {
                Draw.Text(g, EmptyText, Fonts.Body, p.Muted, body, Draw.Center);
                return;
            }

            List<BarRow> rows = Rows.Take(ShownRows).ToList();
            int nameW = Math.Min((int)(body.Width * 0.36), rows.Max(r => Draw.Measure(r.Name, Fonts.Body).Width) + S(14));
            int valueW = rows.Max(r => Draw.Measure(r.ValueText, Fonts.Body).Width) + S(10);
            int trackL = body.Left + nameW;
            int trackW = Math.Max(S(20), body.Right - valueW - trackL - S(8));
            if (!Meter)
            {
                using (var pen = new Pen(p.Baseline)) g.DrawLine(pen, trackL, body.Top + S(4), trackL, body.Top + rows.Count * RowH - S(4));
            }

            for (int i = 0; i < rows.Count; i++)
            {
                BarRow r = rows[i];
                int y = body.Top + i * RowH, mid = y + RowH / 2;
                Draw.Text(g, r.Name, Fonts.Body, p.Ink, new Rectangle(body.Left, y, nameW - S(14), RowH), Draw.Left);
                Color fill = i == _hover ? p.AccentStrong : p.Accent;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                if (Meter)
                {
                    float th = S(8);
                    using (GraphicsPath track = Draw.Round(new RectangleF(trackL, mid - th / 2, trackW, th), th / 2)) Draw.Fill(g, track, p.AccentTrack);
                    if (r.Fraction != null && r.Fraction.Value > 0)
                    {
                        float w = Math.Max(th, (float)(Math.Min(1, r.Fraction.Value) * trackW));
                        using (GraphicsPath bar = Draw.Round(new RectangleF(trackL, mid - th / 2, w, th), th / 2)) Draw.Fill(g, bar, fill);
                    }

                    g.SmoothingMode = SmoothingMode.None;
                    Draw.Text(g, r.ValueText, Fonts.Body, r.Fraction == null ? p.Muted : p.Ink2, new Rectangle(body.Right - valueW, y, valueW, RowH), Draw.Right);
                }
                else
                {
                    int textX = trackL + S(8);
                    if (r.Fraction != null)
                    {
                        float w = Math.Max(S(2), (float)(Math.Min(1, r.Fraction.Value) * trackW));
                        float bh = S(14);
                        using (GraphicsPath bar = Draw.RoundRight(new RectangleF(trackL + 1, mid - bh / 2, w, bh), S(4))) Draw.Fill(g, bar, fill);
                        textX = trackL + 1 + (int)w + S(8);
                    }

                    g.SmoothingMode = SmoothingMode.None;
                    Draw.Text(g, r.ValueText, Fonts.Body, r.Fraction == null ? p.Muted : p.Ink2, new Rectangle(textX, y, body.Right - textX, RowH), Draw.Left);
                }
            }

            if (Rows.Count > MaxRows)
                Draw.Text(g, "And " + (Rows.Count - MaxRows) + " more", Fonts.Small, p.Muted, new Rectangle(body.Left, body.Top + rows.Count * RowH + S(4), body.Width, Draw.LineHeight(Fonts.Small)), Draw.Left);

            if (_hover >= 0 && _hover < rows.Count && !string.IsNullOrEmpty(rows[_hover].TipText))
            {
                Rectangle bounds = ClientRectangle;
                bounds.Inflate(-S(4), -S(4));
                var anchor = new Point(trackL + trackW / 3, body.Top + _hover * RowH + S(4));
                Draw.Tooltip(this, g, bounds, anchor, rows[_hover].TipTitle ?? rows[_hover].Name, rows[_hover].TipText);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Rectangle body = BodyRect;
            int i = -1;
            if (e.X >= body.Left && e.X <= body.Right && e.Y >= body.Top) i = (e.Y - body.Top) / RowH;
            if (i >= ShownRows) i = -1;
            if (i == _hover) return;
            _hover = i;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hover < 0) return;
            _hover = -1;
            Invalidate();
        }
    }

    /// <summary>Name / value rows with hairlines between them.</summary>
    internal sealed class KeyValueCard : Card
    {
        public List<KeyValuePair<string, string>> Items { get; private set; } = new List<KeyValuePair<string, string>>();

        private int RowH => S(27);

        public void SetItems(params (string Key, string Value)[] items)
        {
            Items = items.Select(i => new KeyValuePair<string, string>(i.Key, string.IsNullOrEmpty(i.Value) ? "–" : i.Value)).ToList();
            Invalidate();
        }

        protected override int BodyHeight(int width) => Math.Max(1, Items.Count) * RowH;

        protected override void PaintBody(Graphics g, Rectangle body)
        {
            Palette p = Palette.Current;
            if (Items.Count == 0) return;
            int keyW = Math.Min(body.Width / 2, Items.Max(i => Draw.Measure(i.Key, Fonts.Body).Width) + S(16));
            using (var pen = new Pen(p.Grid))
            {
                for (int i = 0; i < Items.Count; i++)
                {
                    int y = body.Top + i * RowH;
                    if (i > 0) g.DrawLine(pen, body.Left, y, body.Right, y);
                    Draw.Text(g, Items[i].Key, Fonts.Body, p.Ink2, new Rectangle(body.Left, y, keyW, RowH), Draw.Left);
                    Draw.Text(g, Items[i].Value, Fonts.Body, p.Ink, new Rectangle(body.Left + keyW, y, body.Width - keyW, RowH), Draw.Right);
                }
            }
        }
    }

    /// <summary>A message across the page (a problem, or what is happening); hidden when empty.</summary>
    internal sealed class Banner : Control, IFlow, IOptional
    {
        public Banner()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        }

        public HealthLevel Level { get; private set; }

        public string Message { get; private set; }

        public bool Shown => !string.IsNullOrEmpty(Message);

        public void Show(HealthLevel level, string message)
        {
            Level = level;
            Message = message;
            Invalidate();
        }

        public void Clear()
        {
            Message = null;
            Invalidate();
        }

        public int HeightFor(int width) => !Shown ? 0 : Math.Max(Draw.Scale(this, 40), Draw.WrappedHeight(Message, Fonts.Body, width - Draw.Scale(this, 56)) + Draw.Scale(this, 22));

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette p = Palette.Current;
            Graphics g = e.Graphics;
            g.Clear(Parent?.BackColor ?? p.Page);
            if (!Shown) return;
            Color status = p.Status(Level);
            Color back = Blend(p.Surface, status, p.IsDark ? 0.18 : 0.10);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath path = Draw.Round(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), Draw.Scale(this, 8)))
            {
                Draw.Fill(g, path, back);
                using (var pen = new Pen(Blend(p.Surface, status, 0.45))) g.DrawPath(pen, path);
            }

            int s = Draw.Scale(this, 16);
            Draw.StatusIcon(g, Level, new RectangleF(Draw.Scale(this, 14), (Height - s) / 2f, s, s));
            int x = Draw.Scale(this, 42);
            int th = Draw.WrappedHeight(Message, Fonts.Body, Width - x - Draw.Scale(this, 14));
            Draw.Text(g, Message, Fonts.Body, p.Ink, new Rectangle(x, (Height - th) / 2, Width - x - Draw.Scale(this, 14), th + 2), Draw.Wrap);
        }

        internal static Color Blend(Color a, Color b, double t) =>
            Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    }

    /// <summary>A flat button drawn in the page's colors (hover, pressed, disabled, focus); the primary one is filled with the accent.</summary>
    internal sealed class UiButton : Button
    {
        private bool _hover;
        private bool _pressed;

        public UiButton(string text, bool primary = false)
        {
            Primary = primary;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            UseVisualStyleBackColor = false;
            Font = Fonts.Body;
            Cursor = Cursors.Hand;
            Text = text;
        }

        public bool Primary { get; }

        public void ApplyPalette() => Invalidate();

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Size = new Size(Draw.Measure(Text, Font).Width + Draw.Scale(this, 28), Draw.Scale(this, 30));
            Parent?.PerformLayout();
            Invalidate();
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hover = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = _pressed = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs mevent)
        {
            base.OnMouseDown(mevent);
            _pressed = true;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs mevent)
        {
            base.OnMouseUp(mevent);
            _pressed = false;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs pevent)
        {
            Palette p = Palette.Current;
            Graphics g = pevent.Graphics;
            g.Clear(Parent?.BackColor ?? p.Page);
            Color back, border, ink;
            if (!Enabled)
            {
                back = p.IsDark ? p.Surface : p.Page;
                border = p.Border;
                ink = p.Muted;
            }
            else if (Primary)
            {
                back = _pressed ? (p.IsDark ? Color.FromArgb(0x25, 0x6a, 0xbf) : Color.FromArgb(0x18, 0x4f, 0x95)) : _hover ? (p.IsDark ? Color.FromArgb(0x2a, 0x78, 0xd6) : p.AccentStrong) : p.Accent;
                border = back;
                ink = Color.White;
            }
            else
            {
                back = _pressed ? p.Selection : _hover ? p.AccentWash : p.Surface;
                border = p.Control;
                ink = p.Ink;
            }

            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath path = Draw.Round(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), Draw.Scale(this, 4)))
            {
                Draw.Fill(g, path, back);
                using (var pen = new Pen(border)) g.DrawPath(pen, path);
            }

            g.SmoothingMode = SmoothingMode.None;
            Draw.Text(g, Text, Font, ink, ClientRectangle, Draw.Center);
            if (Focused && ShowFocusCues)
            {
                Rectangle r = ClientRectangle;
                r.Inflate(-Draw.Scale(this, 3), -Draw.Scale(this, 3));
                ControlPaint.DrawFocusRectangle(g, r, ink, back);
            }
        }
    }

    /// <summary>The page's title, an optional status pill, a subtitle, a "last read" line and the page's buttons.</summary>
    internal sealed class PageHeader : Control, IFlow
    {
        private readonly List<UiButton> _buttons = new List<UiButton>();
        private string _title, _subtitle, _meta, _pill;
        private HealthLevel _pillLevel;

        public PageHeader()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        }

        public string Title
        {
            get => _title;
            set
            {
                _title = value;
                Invalidate();
            }
        }

        public string Subtitle
        {
            get => _subtitle;
            set
            {
                _subtitle = value;
                Invalidate();
            }
        }

        public string Meta
        {
            get => _meta;
            set
            {
                _meta = value;
                PerformLayout();
                Invalidate();
            }
        }

        public void SetPill(HealthLevel level, string text)
        {
            _pillLevel = level;
            _pill = text;
            Invalidate();
        }

        public UiButton AddButton(string text, bool primary = false)
        {
            var b = new UiButton(text, primary);
            _buttons.Add(b);
            Controls.Add(b);
            return b;
        }

        public void ApplyPalette()
        {
            foreach (UiButton b in _buttons) b.ApplyPalette();
            Invalidate();
        }

        public int HeightFor(int width)
        {
            if (Wrapped(width)) return TextHeight(width) + S(12) + S(30);
            return Math.Max(TextHeight(TextWidth(width)), S(32)) + S(4);
        }

        protected override void OnLayout(LayoutEventArgs levent)
        {
            bool wrapped = Wrapped(Width);
            int y = wrapped ? TextHeight(Width) + S(12) : 0;
            int x = Width;
            for (int i = _buttons.Count - 1; i >= 0; i--)
            {
                x -= _buttons[i].Width;
                _buttons[i].Location = new Point(x, y);
                x -= S(8);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette p = Palette.Current;
            Graphics g = e.Graphics;
            g.Clear(Parent?.BackColor ?? p.Page);
            bool wrapped = Wrapped(Width);
            int textW = wrapped ? Width : TextWidth(Width);
            int th = Draw.LineHeight(Fonts.Title);
            Size titleSize = Draw.Measure(Title, Fonts.Title);
            int titleW = Math.Min(titleSize.Width, textW);
            Draw.Text(g, Title, Fonts.Title, p.Ink, new Rectangle(0, 0, titleW + 2, th), Draw.Left);
            if (!string.IsNullOrEmpty(_pill))
            {
                int icon = S(14), padL = S(6), padR = S(10), gap = S(6);
                int pw = padL + icon + gap + Draw.Measure(_pill, Fonts.SmallBold).Width + padR, ph = S(22);
                int px = titleW + S(12), py = (th - ph) / 2;
                Color status = p.Status(_pillLevel);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (GraphicsPath path = Draw.Round(new RectangleF(px, py, pw, ph), ph / 2f)) Draw.Fill(g, path, Banner.Blend(p.Page, status, p.IsDark ? 0.22 : 0.14));
                Draw.StatusIcon(g, _pillLevel, new RectangleF(px + padL, py + (ph - icon) / 2f, icon, icon));
                g.SmoothingMode = SmoothingMode.None;
                Color ink = _pillLevel == HealthLevel.Good ? p.GoodText : _pillLevel == HealthLevel.Critical ? (p.IsDark ? p.Ink : Color.FromArgb(0x9e, 0x24, 0x24)) : p.Ink;
                Draw.Text(g, _pill, Fonts.SmallBold, ink, new Rectangle(px + padL + icon + gap, py, pw - padL - icon - gap, ph), Draw.Left);
            }

            if (!string.IsNullOrEmpty(Subtitle))
            {
                int sh = Draw.WrappedHeight(Subtitle, Fonts.Body, textW);
                Draw.Text(g, Subtitle, Fonts.Body, p.Ink2, new Rectangle(0, th + S(4), textW, sh + 2), Draw.Wrap);
            }

            if (!string.IsNullOrEmpty(Meta) && _buttons.Count > 0)
            {
                int left = _buttons.Min(b => b.Left);
                int mw = Draw.Measure(Meta, Fonts.Small).Width + 2;
                Draw.Text(g, Meta, Fonts.Small, p.Muted, new Rectangle(left - S(12) - mw, _buttons[0].Top, mw, _buttons[0].Height), Draw.Right);
            }
        }

        private int S(double px) => Draw.Scale(this, px);

        private int ButtonsWidth => _buttons.Sum(b => b.Width) + S(8) * Math.Max(0, _buttons.Count - 1);

        private int MetaWidth => string.IsNullOrEmpty(Meta) ? 0 : Draw.Measure(Meta, Fonts.Small).Width + S(12);

        private int TextWidth(int width) => width - ButtonsWidth - MetaWidth - S(24);

        private bool Wrapped(int width) => TextWidth(width) < S(360);

        private int TextHeight(int width) =>
            Draw.LineHeight(Fonts.Title) + (string.IsNullOrEmpty(Subtitle) ? 0 : S(4) + Draw.WrappedHeight(Subtitle, Fonts.Body, Math.Max(1, width)));
    }

    /// <summary>A card holding a table (DataGridView) styled like the rest: hairline rows, custom cells for status and meters.</summary>
    internal sealed class TableCard : Card
    {
        public const string StatusKind = "status";
        public const string MeterKind = "meter";
        public const string BadgeKind = "badge";
        public const string ProgressKind = "progress";

        public TableCard()
        {
            Grid = new DataGridView();
            Controls.Add(Grid);
            Grid.BorderStyle = BorderStyle.None;
            Grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
            Grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
            Grid.EnableHeadersVisualStyles = false;
            Grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            Grid.ColumnHeadersHeight = S(34);
            Grid.RowHeadersVisible = false;
            Grid.AllowUserToAddRows = false;
            Grid.AllowUserToDeleteRows = false;
            Grid.AllowUserToResizeRows = false;
            Grid.ReadOnly = true;
            Grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            Grid.MultiSelect = false;
            Grid.RowTemplate.Height = S(34);
            Grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            Grid.ScrollBars = ScrollBars.Horizontal;
            Grid.StandardTab = true;
            Grid.CellPainting += PaintCell;
            Grid.Paint += PaintEmpty;
            Grid.MouseWheel += (s, e) =>
            {
                if (e is HandledMouseEventArgs h) h.Handled = true;
                for (Control c = Parent; c != null; c = c.Parent)
                {
                    if (c is PageBase page)
                    {
                        page.Wheel(e.Delta);
                        break;
                    }
                }
            };
            ApplyPalette();
        }

        public DataGridView Grid { get; }

        public string EmptyText { get; set; } = "No cameras.";

        public DataGridViewColumn AddColumn(string header, int minWidthPx, float weight, string kind = null, bool right = false, bool bold = false)
        {
            var col = new DataGridViewTextBoxColumn
            {
                HeaderText = header,
                Name = header,
                MinimumWidth = S(minWidthPx),
                FillWeight = weight,
                SortMode = DataGridViewColumnSortMode.Automatic,
                Tag = kind,
            };
            if (right)
            {
                col.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
                col.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleRight;
            }

            if (bold) col.DefaultCellStyle.Font = Fonts.BodyBold;
            Grid.Columns.Add(col);
            return col;
        }

        public void ApplyPalette()
        {
            Palette p = Palette.Current;
            Grid.BackgroundColor = p.Surface;
            Grid.GridColor = p.Grid;
            Grid.DefaultCellStyle.BackColor = p.Surface;
            Grid.DefaultCellStyle.ForeColor = p.Ink;
            Grid.DefaultCellStyle.SelectionBackColor = p.Selection;
            Grid.DefaultCellStyle.SelectionForeColor = p.Ink;
            Grid.DefaultCellStyle.Font = Fonts.Body;
            Grid.DefaultCellStyle.Padding = new Padding(S(8), 0, S(8), 0);
            Grid.DefaultCellStyle.WrapMode = DataGridViewTriState.False;
            Grid.ColumnHeadersDefaultCellStyle.BackColor = p.Surface;
            Grid.ColumnHeadersDefaultCellStyle.ForeColor = p.Ink2;
            Grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = p.Surface;
            Grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = p.Ink2;
            Grid.ColumnHeadersDefaultCellStyle.Font = Fonts.SmallBold;
            Grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(S(8), 0, S(8), 0);
            Invalidate(true);
        }

        /// <summary>Clears the selection (a new table selects its first row by itself).</summary>
        public void Unselect()
        {
            Grid.ClearSelection();
            Grid.CurrentCell = null;
        }

        protected override int BodyHeight(int width)
        {
            int h = Grid.ColumnHeadersHeight + Math.Max(1, Grid.Rows.Count) * Grid.RowTemplate.Height + S(2);
            if (Grid.Columns.Cast<DataGridViewColumn>().Sum(c => c.MinimumWidth) > width) h += SystemInformation.HorizontalScrollBarHeight;
            return h;
        }

        protected override void OnLayout(LayoutEventArgs levent)
        {
            base.OnLayout(levent);
            if (Grid != null) Grid.Bounds = BodyRect;
        }

        protected override void PaintBody(Graphics g, Rectangle body)
        {
        }

        private void PaintEmpty(object sender, PaintEventArgs e)
        {
            if (Grid.Rows.Count > 0) return;
            var r = new Rectangle(0, Grid.ColumnHeadersHeight, Grid.Width, Grid.RowTemplate.Height);
            Draw.Text(e.Graphics, EmptyText, Fonts.Body, Palette.Current.Muted, r, Draw.Center);
        }

        private void PaintCell(object sender, DataGridViewCellPaintingEventArgs e)
        {
            Palette p = Palette.Current;
            Graphics g = e.Graphics;
            if (e.RowIndex < 0)
            {
                if (e.ColumnIndex < 0) return;
                e.Paint(e.ClipBounds, DataGridViewPaintParts.All);
                using (var pen = new Pen(p.Baseline)) g.DrawLine(pen, e.CellBounds.Left, e.CellBounds.Bottom - 1, e.CellBounds.Right, e.CellBounds.Bottom - 1);
                e.Handled = true;
                return;
            }

            if (e.ColumnIndex < 0) return;
            string kind = Grid.Columns[e.ColumnIndex].Tag as string;
            if (kind == null) return;
            DataGridViewCell cell = Grid[e.ColumnIndex, e.RowIndex];
            e.Paint(e.ClipBounds, DataGridViewPaintParts.Background | DataGridViewPaintParts.Border | DataGridViewPaintParts.SelectionBackground);
            Rectangle r = e.CellBounds;
            int x = r.Left + S(8), right = r.Right - S(8);
            int mid = r.Top + r.Height / 2;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            switch (kind)
            {
                case StatusKind:
                {
                    int s = S(14);
                    if (cell.Tag is HealthLevel level) Draw.StatusIcon(g, level, new RectangleF(x, mid - s / 2f, s, s));
                    g.SmoothingMode = SmoothingMode.None;
                    Draw.Text(g, cell.Value as string, Fonts.Body, p.Ink, new Rectangle(x + s + S(6), r.Top, right - x - s - S(6), r.Height), Draw.Left);
                    break;
                }

                case MeterKind:
                {
                    int tw = S(64), th = S(6);
                    if (cell.Value is double f)
                    {
                        using (GraphicsPath track = Draw.Round(new RectangleF(x, mid - th / 2f, tw, th), th / 2f)) Draw.Fill(g, track, p.AccentTrack);
                        if (f > 0)
                            using (GraphicsPath bar = Draw.Round(new RectangleF(x, mid - th / 2f, Math.Max(th, (float)(Math.Min(1, f) * tw)), th), th / 2f)) Draw.Fill(g, bar, p.Accent);
                        x += tw + S(8);
                    }

                    g.SmoothingMode = SmoothingMode.None;
                    Draw.Text(g, cell.Tag as string, Fonts.Body, cell.Value is double ? p.Ink : p.Muted, new Rectangle(x, r.Top, Math.Max(0, right - x), r.Height), Draw.Left);
                    break;
                }

                case BadgeKind:
                {
                    g.SmoothingMode = SmoothingMode.None;
                    string text = cell.Value as string;
                    int tw = Draw.Measure(text, Fonts.Body).Width;
                    Draw.Text(g, text, Fonts.Body, p.Ink, new Rectangle(x, r.Top, right - x, r.Height), Draw.Left);
                    if (cell.Tag is string badge && !string.IsNullOrEmpty(badge))
                    {
                        int bx = x + tw + S(8), bw = Draw.Measure(badge, Fonts.Small).Width + S(16), bh = S(20);
                        if (bx + bw <= right)
                        {
                            g.SmoothingMode = SmoothingMode.AntiAlias;
                            using (GraphicsPath pill = Draw.Round(new RectangleF(bx, mid - bh / 2f, bw, bh), bh / 2f))
                            {
                                Draw.Fill(g, pill, p.AccentWash);
                                using (var pen = new Pen(p.IsDark ? p.AccentTrack : Color.FromArgb(0x86, 0xb6, 0xef))) g.DrawPath(pen, pill);
                            }

                            g.SmoothingMode = SmoothingMode.None;
                            Draw.Text(g, badge, Fonts.Small, p.IsDark ? p.AccentStrong : Color.FromArgb(0x1c, 0x5c, 0xab), new Rectangle(bx, mid - bh / 2, bw, bh), Draw.Center);
                        }
                    }

                    break;
                }

                case ProgressKind:
                {
                    g.SmoothingMode = SmoothingMode.None;
                    string text = cell.Value as string;
                    bool bar = cell.Tag is double;
                    int lh = Draw.LineHeight(Fonts.Body);
                    int ty = bar ? mid - (lh + S(7)) / 2 : r.Top;
                    Draw.Text(g, text, Fonts.Body, bar ? p.Ink : p.Muted, new Rectangle(x, ty, right - x, bar ? lh : r.Height), Draw.Left);
                    if (bar)
                    {
                        double f = (double)cell.Tag;
                        int bw = Math.Min(S(140), right - x), bh = S(4), by = ty + lh + S(3);
                        using (var b = new SolidBrush(p.AccentTrack)) g.FillRectangle(b, x, by, bw, bh);
                        using (var b = new SolidBrush(p.Accent)) g.FillRectangle(b, x, by, (float)(Math.Max(0, Math.Min(1, f)) * bw), bh);
                    }

                    break;
                }
            }

            g.SmoothingMode = SmoothingMode.None;
            e.Handled = true;
        }
    }
}
