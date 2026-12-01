using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using EdgeRecAxis.Setup.Ui;

namespace EdgeRecAxis.Setup.Views
{
    /// <summary>Which cameras a report covers.</summary>
    internal sealed class ReportScope
    {
        public string Label { get; set; }

        /// <summary>Used in the report's subtitle and file name: "All EdgeRec cameras", "Driveway South".</summary>
        public string Name { get; set; }

        public Func<CameraStatus, bool> Filter { get; set; }

        public override string ToString() => Label;
    }

    /// <summary>"Create EdgeRec Report": report type, cameras, period, format and folder; writes the report and opens it.</summary>
    internal sealed class ReportDialog : Form
    {
        private readonly FleetSnapshot _snapshot;
        private readonly RadioButton[] _kinds;
        private readonly ComboBox _scope = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox _period = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly RadioButton _html = new RadioButton { Text = "Web page (HTML)", Checked = true, AutoSize = true };
        private readonly RadioButton _csv = new RadioButton { Text = "Spreadsheet (CSV)", AutoSize = true };
        private readonly TextBox _folder = new TextBox();

        private ReportDialog(FleetSnapshot snapshot, List<ReportScope> scopes)
        {
            _snapshot = snapshot;
            Palette p = Palette.Current;
            Text = "Create EdgeRec Report";
            Font = Fonts.Body;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = p.Surface;
            ForeColor = p.Ink;
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(Draw.Scale(this, 540), Draw.Scale(this, 610));

            _kinds = ReportKinds.All.Select((k, i) => new RadioButton { Text = k.Title, Tag = k, Checked = i == 0, AutoSize = true }).ToArray();
            foreach (ReportScope s in scopes) _scope.Items.Add(s);
            _scope.SelectedIndex = 0;
            foreach (int days in new[] { 7, 14, 30 }) _period.Items.Add(new PeriodItem(days));
            _period.SelectedIndex = 2;
            _folder.Text = DefaultFolder();

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(Draw.Scale(this, 20), Draw.Scale(this, 16), Draw.Scale(this, 20), Draw.Scale(this, 8)), AutoScroll = true };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            int row = 0;
            layout.Controls.Add(Heading("Report"), 0, row);
            layout.SetColumnSpan(layout.GetControlFromPosition(0, row), 2);
            row++;
            foreach (RadioButton r in _kinds)
            {
                var k = (ReportKind)r.Tag;
                var panel = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, Draw.Scale(this, 4)) };
                panel.Controls.Add(r);
                panel.Controls.Add(new Label { Text = k.Description, AutoSize = true, ForeColor = p.Muted, Font = Fonts.Small, Margin = new Padding(Draw.Scale(this, 18), 0, 0, 0) });
                layout.Controls.Add(panel, 0, row);
                layout.SetColumnSpan(panel, 2);
                row++;
            }

            layout.Controls.Add(Field("Cameras", _scope), 0, row);
            layout.Controls.Add(Field("Period", _period), 1, row);
            row++;
            layout.Controls.Add(Heading("Format"), 0, row);
            row++;
            var formats = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
            formats.Controls.Add(_html);
            formats.Controls.Add(new Label { Text = "Opens in your browser, with charts. Print it to save a PDF.", AutoSize = true, ForeColor = p.Muted, Font = Fonts.Small, Margin = new Padding(Draw.Scale(this, 18), 0, 0, Draw.Scale(this, 4)) });
            formats.Controls.Add(_csv);
            formats.Controls.Add(new Label { Text = "One file per camera summary and one per camera and day.", AutoSize = true, ForeColor = p.Muted, Font = Fonts.Small, Margin = new Padding(Draw.Scale(this, 18), 0, 0, 0) });
            layout.Controls.Add(formats, 0, row);
            layout.SetColumnSpan(formats, 2);
            row++;
            var browse = new UiButton("Browse…");
            browse.Click += (s, e) => Browse();
            var folderRow = new Panel { Height = browse.Height, Margin = new Padding(0) };
            folderRow.Controls.Add(_folder);
            folderRow.Controls.Add(browse);
            folderRow.Resize += (s, e) =>
            {
                browse.Location = new Point(folderRow.Width - browse.Width, 0);
                _folder.SetBounds(0, (browse.Height - _folder.Height) / 2, Math.Max(0, folderRow.Width - browse.Width - Draw.Scale(this, 8)), _folder.Height);
            };
            var folderField = Field("Save To", folderRow);
            layout.Controls.Add(folderField, 0, row);
            layout.SetColumnSpan(folderField, 2);

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = Draw.Scale(this, 54), Padding = new Padding(Draw.Scale(this, 16), Draw.Scale(this, 12), Draw.Scale(this, 16), 0), BackColor = p.Page };
            var create = new UiButton("Create Report", true);
            var cancel = new UiButton("Cancel");
            create.Margin = new Padding(Draw.Scale(this, 8), 0, 0, 0);
            buttons.Controls.Add(create);
            buttons.Controls.Add(cancel);
            create.Click += (s, e) => Create();
            cancel.Click += (s, e) => Close();
            AcceptButton = create;
            CancelButton = cancel;
            Controls.Add(layout);
            Controls.Add(buttons);
        }

        /// <summary>The camera choices: all EdgeRec cameras, a product's, one camera's (default the narrowest given).</summary>
        public static List<ReportScope> Scopes(FleetSnapshot snapshot, EdgeRecProduct product, CameraStatus camera)
        {
            var scopes = new List<ReportScope>();
            int all = snapshot?.Cameras.Count ?? 0;
            if (camera != null) scopes.Add(new ReportScope { Label = camera.Name, Name = camera.Name, Filter = c => c.CameraId == camera.CameraId });
            if (product != null)
            {
                int n = snapshot?.Cameras.Count(c => c.Product == product) ?? 0;
                scopes.Add(new ReportScope { Label = product.Name + " cameras (" + n + ")", Name = product.Name + " cameras", Filter = c => c.Product == product });
            }

            scopes.Add(new ReportScope { Label = "All EdgeRec cameras (" + all + ")", Name = "All EdgeRec cameras", Filter = c => true });
            return scopes;
        }

        /// <summary>The dialog without showing it (for XpCheck's rendering of the pages).</summary>
        internal static Form Preview(FleetSnapshot snapshot, List<ReportScope> scopes) => new ReportDialog(snapshot, scopes);

        public static void Open(IWin32Window owner, FleetSnapshot snapshot, List<ReportScope> scopes)
        {
            if (snapshot == null || snapshot.Cameras.Count == 0)
            {
                MessageBox.Show(owner, "There are no EdgeRec cameras to report on yet. Refresh the page once cameras are added.", "Create EdgeRec Report", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            using (var dialog = new ReportDialog(snapshot, scopes)) dialog.ShowDialog(owner);
        }

        private static string DefaultFolder() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "EdgeRec Reports");

        private Label Heading(string text) => new Label { Text = text, AutoSize = true, Font = Fonts.BodyBold, Margin = new Padding(0, Draw.Scale(this, 8), 0, Draw.Scale(this, 4)) };

        private Control Field(string label, Control input)
        {
            var panel = new TableLayoutPanel { ColumnCount = 1, RowCount = 2, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, Draw.Scale(this, 6), Draw.Scale(this, 10), Draw.Scale(this, 6)) };
            panel.Controls.Add(new Label { Text = label, AutoSize = true, Font = Fonts.BodyBold, Margin = new Padding(0, 0, 0, Draw.Scale(this, 4)) }, 0, 0);
            if (input is Panel) input.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
            else input.Dock = DockStyle.Fill;
            panel.Controls.Add(input, 0, 1);
            return panel;
        }

        private void Browse()
        {
            using (var dialog = new FolderBrowserDialog { Description = "Where to save EdgeRec reports", SelectedPath = Directory.Exists(_folder.Text) ? _folder.Text : DefaultFolder() })
            {
                if (dialog.ShowDialog(this) == DialogResult.OK) _folder.Text = dialog.SelectedPath;
            }
        }

        private void Create()
        {
            var kind = (ReportKind)_kinds.First(r => r.Checked).Tag;
            var scope = (ReportScope)_scope.SelectedItem;
            int days = ((PeriodItem)_period.SelectedItem).Days;
            FleetSnapshot cameras = _snapshot.Where(scope.Filter);
            try
            {
                Directory.CreateDirectory(_folder.Text);
                string stem = "EdgeRec " + kind.Title + " - " + Safe(scope.Name) + " - " + DateTime.Now.ToString("yyyy-MM-dd HHmm");
                var report = new ReportWriter(cameras, kind, scope.Name, days, SiteName());
                if (_html.Checked)
                {
                    string path = Path.Combine(_folder.Text, stem + ".html");
                    File.WriteAllText(path, report.Html(), new System.Text.UTF8Encoding(false));
                    Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                }
                else
                {
                    string summary = Path.Combine(_folder.Text, stem + " - Cameras.csv");
                    string daily = Path.Combine(_folder.Text, stem + " - Daily.csv");
                    File.WriteAllText(summary, report.CamerasCsv(), new System.Text.UTF8Encoding(true));
                    File.WriteAllText(daily, report.DailyCsv(), new System.Text.UTF8Encoding(true));
                    Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + summary + "\"") { UseShellExecute = true });
                }

                Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "The report could not be saved. " + Fmt.Sentence(ex.Message), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private static string SiteName()
        {
            try
            {
                return Fleet.SiteName();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string Safe(string name) => new string(name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '-' : ch).ToArray());

        private sealed class PeriodItem
        {
            public PeriodItem(int days)
            {
                Days = days;
            }

            public int Days { get; }

            public override string ToString() => "Last " + Days + " Days";
        }
    }
}
