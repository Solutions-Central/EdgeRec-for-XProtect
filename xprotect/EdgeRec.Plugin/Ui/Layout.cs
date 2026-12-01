using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

namespace EdgeRec.Plugin.Ui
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

    /// <summary>
    /// A scrolling page: a stack of sections on the page background, with a margin. It fills its host and scrolls itself,
    /// whatever size the host would give it: hosts that size a control to its preferred size are told the host's own size,
    /// so the page never grows past what is visible.
    /// </summary>
    internal class PageBase : UserControl
    {
        private static readonly HashSet<string> Described = new HashSet<string>();
        private readonly SynchronizationContext _ui;
        private Control _host;
        private readonly Timer _watch = new Timer { Interval = 1000 };
        private int _request;
        private int _watchTicks;
        private DateTime _loadedAt = DateTime.MinValue;

        protected PageBase()
        {
            _ui = SynchronizationContext.Current;
            Content = new StackPanel();
            AutoScroll = true;
            DoubleBuffered = true;
            Font = Fonts.Body;
            Dock = DockStyle.Fill;
            Controls.Add(Content);
            ApplyPalette();
            _watch.Tick += (s, e) =>
            {
                if (++_watchTicks > 20 || _loadedAt != DateTime.MinValue) _watch.Stop();
                else EnsureLoaded("timer");
            };
            _watch.Start();
        }

        /// <summary>Notes every load step in the host's log (diagnosing hosts that do not show what loaded).</summary>
        public static bool Verbose { get; set; }

        /// <summary>The page has shown data at least once.</summary>
        protected bool Loaded => _loadedAt != DateTime.MinValue;

        /// <summary>Where pages note how they are hosted and what failed (the Management Client's MIP log); optional.</summary>
        public static Action<string> Diagnostics { get; set; }

        protected StackPanel Content { get; }

        /// <summary>A load has started and its result has not come back yet.</summary>
        protected bool Loading { get; private set; }

        /// <summary>Whether the page knows what to load (a camera page needs its camera).</summary>
        protected virtual bool CanLoad => true;

        /// <summary>The height the page needs at its current width (for rendering it whole).</summary>
        public int ContentHeight => Content.HeightFor(ContentWidth) + 2 * PageMargin;

        private int PageMargin => Draw.Scale(this, 20);

        private int ContentWidth => Math.Max(Draw.Scale(this, 680), ClientSize.Width - 2 * PageMargin);

        /// <summary>The host's size, never the content's: a page scrolls inside what is visible.</summary>
        public override Size GetPreferredSize(Size proposedSize) => Parent != null ? Parent.ClientSize : base.GetPreferredSize(proposedSize);

        /// <summary>Scrolls the page for a mouse wheel turned over a child that does not scroll (a table).</summary>
        public void Wheel(int delta)
        {
            int line = Draw.LineHeight(Fonts.Body) + Draw.Scale(this, 4);
            int y = -AutoScrollPosition.Y - delta * SystemInformation.MouseWheelScrollLines * line / 120;
            AutoScrollPosition = new Point(-AutoScrollPosition.X, Math.Max(0, y));
        }

        /// <summary>
        /// Starts a load and returns its number. Loads are never skipped: when another starts before one comes back, only
        /// the newest one's result is shown (<see cref="EndLoad"/>).
        /// </summary>
        protected int BeginLoad()
        {
            Loading = true;
            _request++;
            Trace("load " + _request + " started (handle " + IsHandleCreated + ", visible " + Visible + ")");
            return _request;
        }

        /// <summary>A load came back: true if it is the newest (show it), false if a newer one is on its way.</summary>
        protected bool EndLoad(int request)
        {
            if (request != _request)
            {
                Trace("load " + request + " came back after load " + _request + " started; not shown");
                return false;
            }

            Loading = false;
            _loadedAt = DateTime.Now;
            Trace("load " + request + " shown");
            return true;
        }

        /// <summary>Loads the page's data (without forcing a fresh read); called when the page is shown and has none.</summary>
        protected virtual void AutoLoad()
        {
        }

        /// <summary>The page now shows something else (another camera, or the list): its data is no longer fresh.</summary>
        protected void ForgetLoaded() => _loadedAt = DateTime.MinValue;

        /// <summary>Notes something in the host's log (the Management Client's MIP log).</summary>
        protected void Note(string text) => Diagnostics?.Invoke(GetType().Name + ": " + text);

        /// <summary>A load step, noted only while <see cref="Verbose"/>.</summary>
        protected void Trace(string text)
        {
            if (Verbose) Note(text);
        }

        /// <summary>Loads the page's data if it has none (or only old data) and nothing is on its way.</summary>
        protected void EnsureLoaded(string why)
        {
            if (IsDisposed || Loading || !CanLoad || Parent == null) return;
            if (DateTime.Now - _loadedAt < TimeSpan.FromSeconds(30)) return;
            Trace("loading by itself (" + why + ")");
            AutoLoad();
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
            if (_host != null) _host.ClientSizeChanged -= FitHost;
            _host = Parent;
            if (_host != null)
            {
                _host.ClientSizeChanged += FitHost;
                AutoSize = false;
                Dock = DockStyle.Fill;
                FitHost(this, EventArgs.Empty);
            }

            Palette.Detect(this);
            ApplyPalette();
        }

        /// <summary>
        /// The Management Client shows pages in its own order (an overview's Init may not come; a detail page is cleared and
        /// filled as the selection moves), so a page that becomes visible without fresh data loads it itself.
        /// </summary>
        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible) EnsureLoaded("shown");
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            BeginInvoke(new Action(() => EnsureLoaded("window created")));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _watch.Dispose();
            base.Dispose(disposing);
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (IsHandleCreated && Parent != null && Height > 0) Describe();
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

        /// <summary>
        /// Runs on the UI thread: now if already there, else posted to it. Work finishing before the page has its window
        /// (the Management Client fills pages before showing them) waits for the UI thread instead of running here.
        /// </summary>
        protected void UI(Action action)
        {
            if (IsDisposed || Disposing) return;
            Action guarded = () =>
            {
                if (!IsDisposed && !Disposing) action();
            };
            if (IsHandleCreated)
            {
                if (!InvokeRequired)
                {
                    action();
                    return;
                }

                try
                {
                    BeginInvoke(guarded);
                }
                catch (InvalidOperationException)
                {
                    // the page closed meanwhile
                }

                return;
            }

            if (_ui != null && SynchronizationContext.Current != _ui)
            {
                Trace("result posted to the UI thread (no window yet)");
                _ui.Post(_ => guarded(), null);
                return;
            }

            action(); // on the UI thread already (or rendering without one)
        }

        /// <summary>Runs work off the UI thread and hands the result (or the error) back on it.</summary>
        protected void Background<T>(Func<T> work, Action<T> done, Action<Exception> failed)
        {
            Task.Run(work).ContinueWith(t => UI(() =>
            {
                if (t.IsFaulted)
                {
                    Exception ex = t.Exception.GetBaseException();
                    Diagnostics?.Invoke(GetType().Name + ": " + ex.GetType().Name + ": " + ex.Message);
                    failed(ex);
                }
                else
                {
                    done(t.Result);
                }
            }));
        }

        private void FitHost(object sender, EventArgs e)
        {
            // A host that undid the docking still gets a page its own size.
            if (_host != null && Dock != DockStyle.Fill) Size = _host.ClientSize;
        }

        /// <summary>Notes once per page type how the host holds the page (to diagnose hosts that do not let it scroll).</summary>
        private void Describe()
        {
            if (Diagnostics == null) return;
            lock (Described)
            {
                if (!Described.Add(GetType().Name)) return;
            }

            var chain = new List<string>();
            for (Control c = this; c != null && chain.Count < 6; c = c.Parent)
            {
                string scroll = c is ScrollableControl sc ? (sc.AutoScroll ? " autoscroll" : string.Empty) : string.Empty;
                chain.Add(c.GetType().Name + "[" + c.Dock + (c.AutoSize ? " autosize" : string.Empty) + scroll + " " + c.Width + "x" + c.Height + "]");
            }

            Diagnostics(GetType().Name + " hosted in " + string.Join(" < ", chain) + "; content " + ContentHeight + " px tall, scrolls " + VerticalScroll.Visible);
        }
    }
}
