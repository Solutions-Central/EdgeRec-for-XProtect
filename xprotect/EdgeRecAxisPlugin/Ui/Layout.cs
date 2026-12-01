using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace EdgeRecAxis.Setup.Ui
{
    /// <summary>A piece of a page that knows how tall it is at a given width.</summary>
    internal interface IFlow
    {
        int HeightFor(int width);
    }

    /// <summary>A piece that may have nothing to show (then it takes no room).</summary>
    internal interface IOptional
    {
        bool Shown { get; }
    }

    internal static class Flow
    {
        public static int HeightOf(Control c, int width) => c is IFlow f ? f.HeightFor(width) : c.Height;

        public static bool Counts(Control c) => !(c is IOptional o) || o.Shown;
    }

    /// <summary>Its children one under another, each the full width.</summary>
    internal class StackPanel : Panel, IFlow
    {
        public StackPanel()
        {
            DoubleBuffered = true;
        }

        public int GapPx { get; set; } = 16;

        private int Gap => Draw.Scale(this, GapPx);

        public int HeightFor(int width)
        {
            int y = 0, n = 0;
            foreach (Control c in Controls.Cast<Control>().Where(Flow.Counts))
            {
                y += (n++ > 0 ? Gap : 0) + Flow.HeightOf(c, width);
            }

            return y;
        }

        protected override void OnLayout(LayoutEventArgs levent)
        {
            int y = 0;
            foreach (Control c in Controls)
            {
                if (!Flow.Counts(c))
                {
                    c.SetBounds(0, y, Width, 0);
                    continue;
                }

                int h = Flow.HeightOf(c, Width);
                c.SetBounds(0, y, Width, h);
                if (c is IFlow) c.PerformLayout();
                y += h + Gap;
            }
        }
    }

    /// <summary>Its children side by side in equal columns (as many as fit, up to a maximum), wrapping into rows of equal height.</summary>
    internal class RowPanel : Panel, IFlow
    {
        public RowPanel(int minColumnPx, int maxColumns)
        {
            DoubleBuffered = true;
            MinColumnPx = minColumnPx;
            MaxColumns = maxColumns;
        }

        public int MinColumnPx { get; set; }

        public int MaxColumns { get; set; }

        public int GapPx { get; set; } = 16;

        private int Gap => Draw.Scale(this, GapPx);

        public int HeightFor(int width) => Arrange(width, false);

        protected override void OnLayout(LayoutEventArgs levent) => Arrange(Width, true);

        private int Arrange(int width, bool place)
        {
            List<Control> items = Controls.Cast<Control>().Where(Flow.Counts).ToList();
            if (items.Count == 0) return 0;
            int min = Draw.Scale(this, MinColumnPx);
            int cols = Math.Max(1, Math.Min(Math.Min(MaxColumns, items.Count), (width + Gap) / (min + Gap)));
            int colWidth = (width - Gap * (cols - 1)) / cols;
            int y = 0;
            for (int i = 0; i < items.Count; i += cols)
            {
                List<Control> row = items.Skip(i).Take(cols).ToList();
                int h = row.Max(c => Flow.HeightOf(c, colWidth));
                if (place)
                {
                    for (int k = 0; k < row.Count; k++)
                    {
                        row[k].SetBounds(k * (colWidth + Gap), y, colWidth, h);
                        if (row[k] is IFlow) row[k].PerformLayout();
                    }
                }

                y += h + (i + cols < items.Count ? Gap : 0);
            }

            return y;
        }
    }

    /// <summary>A scrolling page: a stack of sections on the page background, with a margin.</summary>
    internal class PageBase : UserControl
    {
        protected PageBase()
        {
            Content = new StackPanel();
            AutoScroll = true;
            DoubleBuffered = true;
            Font = Fonts.Body;
            Dock = DockStyle.Fill;
            Controls.Add(Content);
            ApplyPalette();
        }

        protected StackPanel Content { get; }

        /// <summary>The height the page needs at its current width (for rendering it whole).</summary>
        public int ContentHeight => Content.HeightFor(ContentWidth) + 2 * PageMargin;

        private int PageMargin => Draw.Scale(this, 20);

        private int ContentWidth => Math.Max(Draw.Scale(this, 680), ClientSize.Width - 2 * PageMargin);

        /// <summary>Scrolls the page for a mouse wheel turned over a child that does not scroll (a table).</summary>
        public void Wheel(int delta)
        {
            int line = Draw.LineHeight(Fonts.Body) + Draw.Scale(this, 4);
            int y = -AutoScrollPosition.Y - delta * SystemInformation.MouseWheelScrollLines * line / 120;
            AutoScrollPosition = new Point(-AutoScrollPosition.X, Math.Max(0, y));
        }

        /// <summary>Recomputes the layout after the content changed.</summary>
        public void Relayout()
        {
            if (IsDisposed) return;
            PerformLayout();
            Invalidate(true);
        }

        protected override void OnParentChanged(EventArgs e)
        {
            base.OnParentChanged(e);
            Palette.Detect(this);
            ApplyPalette();
        }

        protected virtual void ApplyPalette()
        {
            BackColor = Palette.Current.Page;
            Content.BackColor = Palette.Current.Page;
            foreach (Control c in Content.Controls)
            {
                c.BackColor = Palette.Current.Page;
                foreach (Control child in c.Controls) if (child is Panel) child.BackColor = Palette.Current.Page;
            }

            Invalidate(true);
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (Content == null) return;
            int w = ContentWidth;
            int h = Content.HeightFor(w);
            Content.SetBounds(PageMargin + AutoScrollPosition.X, PageMargin + AutoScrollPosition.Y, w, h);
            Content.PerformLayout();
            Size min = new Size(w + 2 * PageMargin, h + 2 * PageMargin);
            if (AutoScrollMinSize != min) AutoScrollMinSize = min;
        }

        /// <summary>Runs on the UI thread (now or later); nothing once the page is gone.</summary>
        protected void UI(Action action)
        {
            if (IsDisposed || Disposing) return;
            if (!IsHandleCreated)
            {
                action();
                return;
            }

            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(action);
                }
                catch (InvalidOperationException)
                {
                    // the page closed meanwhile
                }
            }
            else
            {
                action();
            }
        }

        /// <summary>Runs work off the UI thread and hands the result (or the error) back on it.</summary>
        protected void Background<T>(Func<T> work, Action<T> done, Action<Exception> failed)
        {
            Task.Run(work).ContinueWith(t => UI(() =>
            {
                if (t.IsFaulted) failed(t.Exception.GetBaseException());
                else done(t.Result);
            }));
        }
    }
}
