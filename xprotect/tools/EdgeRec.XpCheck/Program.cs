using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using VideoOS.Platform;
using VideoOS.Platform.Data;
using VideoOS.Platform.Live;

namespace EdgeRec.XpCheck
{
    /// <summary>
    /// Usage (on the XProtect server, as a Windows user with rights to the camera):
    ///   list
    ///   playback &lt;camera name or id&gt; &lt;local start time&gt; &lt;seconds&gt;
    ///   live &lt;camera name or id&gt; &lt;seconds&gt;
    ///   metalive &lt;metadata name or id&gt; &lt;seconds&gt;
    ///   metaplay &lt;metadata name or id&gt; &lt;local start time&gt; &lt;seconds&gt; [--dump]
    ///     (what XProtect recorded: each object's class and the attributes search reads; --dump prints the first packet)
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args.Length == 0)
            {
                Console.Error.WriteLine("usage: list | playback <camera> <start> <seconds> | live <camera> <seconds> | metalive <metadata> <seconds> | metaplay <metadata> <start> <seconds> [--dump]");
                return 2;
            }

            var uri = new Uri("http://localhost/");
            VideoOS.Platform.SDK.Environment.Initialize();
            VideoOS.Platform.SDK.Media.Environment.Initialize();
            VideoOS.Platform.SDK.Export.Environment.Initialize();
            var cc = new CredentialCache { { uri, "Negotiate", CredentialCache.DefaultNetworkCredentials } };
            VideoOS.Platform.SDK.Environment.AddServer(false, uri, cc, false);
            VideoOS.Platform.SDK.Environment.Login(uri, new Guid("5d3c8e21-9b47-4f0a-8c6e-1a2b3c4d5e6f"), "EdgeRec.XpCheck", "1.0", "EdgeRec", false);
            if (!VideoOS.Platform.SDK.Environment.IsLoggedIn(uri))
            {
                Console.Error.WriteLine("login failed");
                return 1;
            }

            try
            {
                switch (args[0])
                {
                    case "list":
                        foreach (Item i in All(Kind.Camera).Concat(All(Kind.Metadata)))
                            Console.WriteLine($"{KindName(i.FQID.Kind),-9} {i.FQID.ObjectId}  {i.Name}");
                        return 0;
                    case "playback":
                        return Playback(Find(Kind.Camera, args[1]), DateTime.Parse(args[2]).ToUniversalTime(), int.Parse(args[3]));
                    case "live":
                        return Live(Find(Kind.Camera, args[1]), int.Parse(args[2]));
                    case "metalive":
                        return MetaLive(Find(Kind.Metadata, args[1]), int.Parse(args[2]));
                    case "edgerec":
                        return EdgeRecTable();
                    case "ui":
                    {
                        int w = Array.IndexOf(args, "--width");
                        string folder = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : @"C:\rsre\ui";
                        return RenderUi(folder, args.Contains("--dark"), w > 0 ? int.Parse(args[w + 1]) : 1400, args.Contains("--demo"));
                    }
                    case "update":
                        return UpdateCamera(args[1], args[2]);
                    case "drivercmd":
                        return DriverCommand(args[1], args[2], args.Length > 3 ? args[3] : string.Empty);
                    case "updatehw":
                        return UpdateHardware(args[1]);
                    case "streamtask":
                        return StreamTask(args[1]);
                    case "edgesetup":
                        return EdgeSetup(args.Length > 1 && args[1] == "--apply");
                    case "gapprobe":
                        return GapProbe(Find(Kind.Camera, args[1]), DateTime.Parse(args[2]).ToUniversalTime());
                    case "sequences":
                        return Sequences(Find(Kind.Camera, args[1]), DateTime.Parse(args[2]).ToUniversalTime(), DateTime.Parse(args[3]).ToUniversalTime());
                    case "metaplay":
                        return MetaPlay(Find(Kind.Metadata, args[1]), DateTime.Parse(args[2]).ToUniversalTime(), int.Parse(args[3]), args.Length > 4 && args[4] == "--dump");
                    default:
                        Console.Error.WriteLine("unknown command " + args[0]);
                        return 2;
                }
            }
            finally
            {
                VideoOS.Platform.SDK.Environment.Logout();
            }
        }

        private static string KindName(Guid kind) => kind == Kind.Camera ? "camera" : kind == Kind.Metadata ? "metadata" : kind.ToString();

        private static IEnumerable<Item> All(Guid kind)
        {
            var result = new List<Item>();
            void Walk(IEnumerable<Item> items)
            {
                foreach (Item i in items)
                {
                    if (i.FQID.Kind == kind && i.FQID.FolderType == FolderType.No) result.Add(i);
                    if (i.FQID.FolderType != FolderType.No) Walk(i.GetChildren());
                }
            }

            Walk(Configuration.Instance.GetItemsByKind(kind));
            return result.GroupBy(i => i.FQID.ObjectId).Select(g => g.First());
        }

        private static Item Find(Guid kind, string nameOrId)
        {
            Item item = All(kind).FirstOrDefault(i => i.FQID.ObjectId.ToString().StartsWith(nameOrId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(i.Name, nameOrId, StringComparison.OrdinalIgnoreCase));
            if (item == null) throw new ArgumentException("not found: " + nameOrId);
            Console.WriteLine($"{KindName(kind)} {item.Name} ({item.FQID.ObjectId})");
            return item;
        }

        /// <summary>One frame inside a GenericByteData block (big-endian 32/36-byte header, then the payload).</summary>
        private struct Frame
        {
            public DateTime Picture;
            public DateTime Sync;
            public int Codec;
            public int Flags;
            public int Size;
            public int Seq;
            public string Payload; // codec the payload looks like: "H.264", "H.265", "AV1" or "?"
        }

        /// <summary>Which codec the first Annex B NAL unit in a payload looks like. An H.265 NAL header is two bytes
        /// with the second one 0x01 for a single-layer stream; an H.264 one is a single byte.</summary>
        private static string SniffCodec(byte[] b, int from, int to)
        {
            // AV1: OBUs without start codes; the first is a temporal delimiter (type 2) or sequence header (type 1), with a
            // size field and the forbidden bit clear.
            if (from < to && (b[from] & 0x80) == 0 && (b[from] & 0x02) != 0 && ((b[from] >> 3) & 0x0F) is int obu && obu >= 1 && obu <= 6 &&
                !(from + 3 < to && b[from] == 0 && b[from + 1] == 0 && (b[from + 2] == 1 || (b[from + 2] == 0 && b[from + 3] == 1))))
                return "AV1";

            for (int i = from; i + 4 < to && i < from + 64; i++)
            {
                if (b[i] != 0 || b[i + 1] != 0 || b[i + 2] != 1) continue;
                int n0 = b[i + 3], n1 = b[i + 4];
                int h265Type = (n0 >> 1) & 0x3F;
                bool h265 = (n0 & 0x81) == 0 && n1 == 0x01 && (h265Type <= 21 || (h265Type >= 32 && h265Type <= 40));
                return h265 ? "H.265" : (n0 & 0x80) == 0 ? "H.264" : "?";
            }

            return "?";
        }

        private static List<Frame> Parse(byte[] content)
        {
            var frames = new List<Frame>();
            int off = 0;
            while (content != null && off + 32 <= content.Length)
            {
                int total = (content[off + 2] << 24) | (content[off + 3] << 16) | (content[off + 4] << 8) | content[off + 5];
                if (total < 32 || off + total > content.Length) break;
                frames.Add(new Frame
                {
                    Codec = (content[off + 6] << 8) | content[off + 7],
                    Seq = (content[off + 8] << 8) | content[off + 9],
                    Flags = (content[off + 10] << 8) | content[off + 11],
                    Sync = Ms(content, off + 12),
                    Picture = Ms(content, off + 20),
                    Size = total,
                    Payload = SniffCodec(content, off + 32, off + total),
                });
                off += total;
            }

            return frames;
        }

        private static DateTime Ms(byte[] b, int off)
        {
            long v = 0;
            for (int i = 0; i < 8; i++) v = (v << 8) | b[off + i];
            return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(v);
        }

        private static int _dumped;

        private static List<Frame> Frames(object o)
        {
            var list = new List<Frame>();
            if (o is RawVideoSourceDataList l)
            {
                foreach (RawVideoSourceData x in l.List ?? new List<RawVideoSourceData>()) list.AddRange(Parse(x.Content));
                l.Dispose();
                return list;
            }
            if (o is RawVideoSourceData d)
            {
                if (_dumped++ == 0 && d.Content != null)
                    Console.WriteLine($"content {d.Content.Length} bytes, starts {BitConverter.ToString(d.Content, 0, Math.Min(40, d.Content.Length))}");
                list.AddRange(Parse(d.Content));
            }
            else if (o is System.Collections.IEnumerable e)
            {
                foreach (object x in e)
                    if (x is RawVideoSourceData dx) list.AddRange(Parse(dx.Content));
            }

            return list;
        }

        /// <summary>What the Management Client's EdgeRec node shows, from the command line.</summary>
        private static int EdgeRecTable()
        {
            var sw = Stopwatch.StartNew();
            EdgeRec.Plugin.FleetSnapshot snapshot = EdgeRec.Plugin.Fleet.Load(null, true);
            Console.WriteLine($"{snapshot.Cameras.Count} EdgeRec camera(s) read in {sw.ElapsedMilliseconds} ms");
            foreach (EdgeRec.Plugin.CameraStatus c in snapshot.Cameras)
            {
                Console.WriteLine($"{c.Name} [{c.Product.Name}] {c.HealthText}{(string.IsNullOrEmpty(c.HealthDetail) ? "" : ": " + c.HealthDetail)}");
                if (c.Error != null || !c.Enabled) continue;
                Console.WriteLine($"  {c.Model}, {c.Product.FirmwareName} {c.Firmware}, {c.Address}, serial {c.Serial}, on {c.RecordingServer}");
                Console.WriteLine($"  app {c.AppText} ({c.AppState}), shipped with the driver {c.ShippedVersion}; recording {c.RecordingModeText}, now {c.RecordingNow}");
                Console.WriteLine($"  main {c.Main} at {c.Main.BitrateBps / 1e6:0.00} Mbit/s; low resolution {c.Sub} ({c.Sub.Clients} viewers)");
                Console.WriteLine($"  SD {c.SdUsedText} ({c.SdState}); card life {c.CardLifeText}; recording time {c.RetentionText}; oldest {c.OldestRecording}");
                if (c.History == null)
                {
                    Console.WriteLine($"  history: none ({c.HistoryError})");
                    continue;
                }

                Console.WriteLine($"  history: {c.History.Bytes.Length} hours from {c.History.FromUtc.ToLocalTime()} local, {c.History.Bytes.Sum() / 1e9:0.00} GB, {c.History.VideoSeconds.Sum() / 3600:0.0} h of video");
                foreach (var d in EdgeRec.Plugin.Views.Metrics.Days(new[] { c }, 7))
                {
                    string gb = d.Bytes == null ? "-" : (d.Bytes.Value / 1e9).ToString("0.00") + " GB";
                    string h = d.Seconds == null ? "-" : (d.Seconds.Value / 3600).ToString("0.0") + " h";
                    Console.WriteLine($"    {d.Day:ddd MMM dd}: {gb}, {h}");
                }
            }

            try
            {
                var r = EdgeRec.Plugin.ReleaseFeed.Latest();
                Console.WriteLine($"latest release on GitHub: {r.Version} ({r.PackageName}, published {r.Published})");
            }
            catch (Exception ex)
            {
                Console.WriteLine("latest release on GitHub: unknown (" + ex.Message + ")");
            }

            return 0;
        }

        /// <summary>
        /// Renders the EdgeRec pages with the site's real cameras to PNG files (and writes a report), the way the Management
        /// Client shows them: ui [folder] [--dark] [--width N].
        /// </summary>
        private static int RenderUi(string folder, bool dark, int width, bool demo)
        {
            System.IO.Directory.CreateDirectory(folder);
            EdgeRec.Plugin.FleetSnapshot snapshot = demo ? Demo.Fleet() : EdgeRec.Plugin.Fleet.Load(null, true);
            if (demo) EdgeRec.Plugin.ReleaseFeed.Fixed = Demo.Release();
            try
            {
                EdgeRec.Plugin.Updater.Latest(EdgeRec.Plugin.EdgeRecProduct.Axis, false);
            }
            catch (Exception ex)
            {
                Console.WriteLine("release check failed: " + ex.Message);
            }

            string site = demo ? "HQ" : EdgeRec.Plugin.Fleet.SiteName();
            Exception failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    EdgeRec.Plugin.Ui.Palette.Current = dark ? EdgeRec.Plugin.Ui.Palette.Dark : EdgeRec.Plugin.Ui.Palette.Light;
                    string suffix = dark ? "-dark" : string.Empty;
                    var fleet = new EdgeRec.Plugin.Views.FleetPage();
                    RenderPage(fleet, () => fleet.Bind(snapshot), System.IO.Path.Combine(folder, "fleet" + suffix + ".png"), width);
                    var product = new EdgeRec.Plugin.Views.ProductPage();
                    RenderPage(product, () =>
                    {
                        product.ShowProduct(EdgeRec.Plugin.EdgeRecProduct.Axis, false);
                        product.Bind(snapshot.Where(c => c.Product == EdgeRec.Plugin.EdgeRecProduct.Axis));
                    }, System.IO.Path.Combine(folder, "product" + suffix + ".png"), width);
                    int i = 0;
                    foreach (EdgeRec.Plugin.CameraStatus c in snapshot.Cameras)
                    {
                        var page = new EdgeRec.Plugin.Views.CameraPage();
                        RenderPage(page, () => page.Bind(c), System.IO.Path.Combine(folder, "camera" + (++i) + suffix + ".png"), width);
                    }

                    var list = new EdgeRec.Plugin.Views.CameraPage();
                    RenderPage(list, () => list.ShowAll(snapshot), System.IO.Path.Combine(folder, "cameras" + suffix + ".png"), width);

                    using (System.Windows.Forms.Form dialog = EdgeRec.Plugin.Views.ReportDialog.Preview(snapshot, EdgeRec.Plugin.Views.ReportDialog.Scopes(snapshot, null, null)))
                    {
                        dialog.StartPosition = System.Windows.Forms.FormStartPosition.Manual;
                        dialog.Location = new System.Drawing.Point(-10000, -10000);
                        dialog.ShowInTaskbar = false;
                        dialog.Show();
                        System.Windows.Forms.Application.DoEvents();
                        CoverEditFields(dialog, dialog);
                        System.Windows.Forms.Application.DoEvents();
                        using (var bmp = new System.Drawing.Bitmap(dialog.Width, dialog.Height))
                        {
                            dialog.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, dialog.Width, dialog.Height));
                            bmp.Save(System.IO.Path.Combine(folder, "report-dialog" + suffix + ".png"), System.Drawing.Imaging.ImageFormat.Png);
                        }
                    }

                    var report = new EdgeRec.Plugin.Views.ReportWriter(snapshot, EdgeRec.Plugin.Views.ReportKinds.All[0], "All EdgeRec cameras", 30, site);
                    System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "report.html"), report.Html(), new System.Text.UTF8Encoding(false));
                    System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "report-cameras.csv"), report.CamerasCsv(), new System.Text.UTF8Encoding(true));
                    System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "report-daily.csv"), report.DailyCsv(), new System.Text.UTF8Encoding(true));
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (failure != null)
            {
                Console.Error.WriteLine(failure.ToString());
                return 1;
            }

            foreach (string f in System.IO.Directory.GetFiles(folder))
                Console.WriteLine($"  {System.IO.Path.GetFileName(f),-24} {new System.IO.FileInfo(f).Length,9}");
            return 0;
        }

        /// <summary>
        /// DrawToBitmap cannot draw native text boxes and combo boxes; lay a label with the same text over each, so a
        /// rendered dialog shows what the real one shows.
        /// </summary>
        private static void CoverEditFields(System.Windows.Forms.Form form, System.Windows.Forms.Control root)
        {
            foreach (System.Windows.Forms.Control c in root.Controls.Cast<System.Windows.Forms.Control>().ToList())
            {
                if (c is System.Windows.Forms.TextBox || c is System.Windows.Forms.ComboBox)
                {
                    var label = new System.Windows.Forms.Label
                    {
                        Text = " " + c.Text + (c is System.Windows.Forms.ComboBox ? string.Empty : string.Empty),
                        Bounds = new System.Drawing.Rectangle(form.PointToClient(c.Parent.PointToScreen(c.Location)), c.Size),
                        BorderStyle = System.Windows.Forms.BorderStyle.FixedSingle,
                        BackColor = System.Drawing.Color.White,
                        ForeColor = System.Drawing.Color.FromArgb(0x0b, 0x0b, 0x0b),
                        Font = c.Font,
                        TextAlign = System.Drawing.ContentAlignment.MiddleLeft,
                        AutoSize = false,
                    };
                    if (c is System.Windows.Forms.ComboBox)
                    {
                        label.Paint += (s, e) =>
                        {
                            var r = ((System.Windows.Forms.Control)s).ClientRectangle;
                            int cx = r.Right - 12, cy = r.Height / 2;
                            using (var b = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(0x52, 0x51, 0x4e)))
                                e.Graphics.FillPolygon(b, new[] { new System.Drawing.Point(cx - 4, cy - 2), new System.Drawing.Point(cx + 4, cy - 2), new System.Drawing.Point(cx, cy + 3) });
                        };
                    }

                    form.Controls.Add(label);
                    label.SendToBack(); // DrawToBitmap paints children in reverse z-order: last in z-order ends on top

                }
                else if (c.HasChildren)
                {
                    CoverEditFields(form, c);
                }
            }
        }

        private static void RenderPage(EdgeRec.Plugin.Ui.PageBase page, Action bind, string path, int width)
        {
            page.Dock = System.Windows.Forms.DockStyle.None;
            page.Size = new System.Drawing.Size(width, 1200);
            page.CreateControl();
            bind();
            for (int pass = 0; pass < 2; pass++)
            {
                page.Size = new System.Drawing.Size(width, page.ContentHeight);
                page.Relayout();
                System.Windows.Forms.Application.DoEvents();
            }

            using (var bmp = new System.Drawing.Bitmap(page.Width, page.Height))
            {
                page.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, page.Width, page.Height));
                bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            }

            page.Dispose();
        }

        /// <summary>What the node's update button does, with a package file instead of the GitHub download.</summary>
        private static int UpdateCamera(string cameraId, string packagePath)
        {
            var sw = Stopwatch.StartNew();
            string result = EdgeRec.Plugin.DriverCommandClient.Install(cameraId, System.IO.Path.GetFileName(packagePath), System.IO.File.ReadAllBytes(packagePath),
                p => Console.WriteLine($"  {sw.ElapsedMilliseconds,6} ms  {p}"));
            Console.WriteLine($"{sw.ElapsedMilliseconds} ms: {result}");
            return 0;
        }

        /// <summary>Sends a driver command to a camera through the configuration API (Camera.SendDriverCommand) and prints
        /// what comes back. A parameter starting with @ is a file whose name and base64 content are sent ("name:base64").</summary>
        private static int DriverCommand(string cameraId, string command, string parameter)
        {
            if (parameter.StartsWith("@", StringComparison.Ordinal))
            {
                string path = parameter.Substring(1);
                parameter = System.IO.Path.GetFileName(path) + ":" + Convert.ToBase64String(System.IO.File.ReadAllBytes(path));
            }

            var camera = new VideoOS.Platform.ConfigurationItems.Camera(EnvironmentManager.Instance.MasterSite.ServerId, "Camera[" + cameraId + "]");
            Console.WriteLine($"camera {camera.DisplayName}; {command} with {parameter.Length} characters");
            var sw = Stopwatch.StartNew();
            var task = camera.SendDriverCommand(command, parameter, 180000);
            while (task.State == VideoOS.Platform.ConfigurationItems.StateEnum.InProgress && sw.Elapsed < TimeSpan.FromMinutes(4))
            {
                Thread.Sleep(500);
                task.UpdateState();
            }

            Console.WriteLine($"after {sw.ElapsedMilliseconds} ms: state {task.State}, error {task.ErrorCode} '{task.ErrorText}'");
            foreach (string key in task.GetPropertyKeys())
            {
                string value = task.GetProperty(key) ?? string.Empty;
                Console.WriteLine($"  {key} = {(value.Length > 1500 ? value.Substring(0, 1500) + "..." : value)}");
            }

            return task.State == VideoOS.Platform.ConfigurationItems.StateEnum.Success ? 0 : 1;
        }

        /// <summary>Management Client's "Update hardware" through the configuration API: reloads the device definitions
        /// (streams, settings) from the driver. Follows the task until it ends.</summary>
        private static int UpdateHardware(string hardwareId)
        {
            var hw = new VideoOS.Platform.ConfigurationItems.Hardware(EnvironmentManager.Instance.MasterSite.ServerId, "Hardware[" + hardwareId + "]");
            Console.WriteLine($"hardware {hw.DisplayName}");
            var task = hw.UpdateHardware();
            Console.WriteLine($"task state {task.State}, path {task.Path}; keys: {string.Join(", ", task.GetPropertyKeys())}");
            var sw = Stopwatch.StartNew();
            while (task.State == VideoOS.Platform.ConfigurationItems.StateEnum.InProgress && sw.Elapsed < TimeSpan.FromMinutes(3))
            {
                Thread.Sleep(1000);
                task.UpdateState();
            }

            Console.WriteLine($"after {sw.Elapsed.TotalSeconds:F0} s: state {task.State}, progress {task.Progress}, error {task.ErrorCode} '{task.ErrorText}'");
            return task.State == VideoOS.Platform.ConfigurationItems.StateEnum.Success ? 0 : 1;
        }

        /// <summary>Shows the fields of the configuration API's AddStream task for a camera, without executing it.</summary>
        private static int StreamTask(string cameraId)
        {
            var site = new VideoOS.Platform.ConfigurationItems.ManagementServer(EnvironmentManager.Instance.MasterSite.ServerId);
            foreach (var hw in EdgeRec.Plugin.EdgeRecAxisProfile.EdgeRecAxisHardware(site))
            {
                foreach (var c in hw.CameraFolder.Cameras)
                {
                    if (!string.Equals(c.Id, cameraId, StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (var sd in c.StreamFolder.Streams)
                    {
                        Console.WriteLine("current stream usages:");
                        foreach (var u in sd.StreamUsageChildItems)
                            Console.WriteLine($"  {u.Name} ref={u.StreamReferenceId} live={u.LiveMode} default={u.LiveDefault} recordTo={u.RecordTo} refs=[{string.Join(", ", u.StreamReferenceIdValues.Select(kv => kv.Key + "=" + kv.Value))}]");
                        var task = sd.AddStream();
                        Console.WriteLine($"AddStream task: state {task.State}, error '{task.ErrorText}', path {task.Path}");
                        foreach (string key in task.GetPropertyKeys())
                        {
                            var infos = task.GetValueTypeInfoList(key);
                            string values = infos == null ? string.Empty : string.Join(", ", infos.Select(v => v.Name + "=" + v.Value));
                            Console.WriteLine($"  {key} = '{task.GetProperty(key)}'  [{values}]");
                        }

                        Console.WriteLine("methods: " + string.Join(", ", task.Methods ?? new System.Collections.ObjectModel.Collection<string>()));
                        Console.WriteLine("classes: " + (task.ClassCollection?.Count ?? 0) + ", child classes: " + (task.ChildItemClassCollection?.Count ?? 0));
                    }
                }
            }

            return 0;
        }

        /// <summary>Shows (or with --apply makes) the changes the EdgeRecAxis setup plug-in makes to EdgeRec Axis cameras.</summary>
        private static int EdgeSetup(bool apply)
        {
            var site = new VideoOS.Platform.ConfigurationItems.ManagementServer(EnvironmentManager.Instance.MasterSite.ServerId);
            int n = 0;
            foreach (var hw in EdgeRec.Plugin.EdgeRecAxisProfile.EdgeRecAxisHardware(site))
            {
                n++;
                Console.WriteLine($"hardware {hw.DisplayName} ({hw.Id}), enabled {hw.Enabled}, driver path {hw.HardwareDriverPath}");
                string mode = apply ? "" : " (dry run)";
                foreach (var c in hw.CameraFolder.Cameras)
                {
                    var changes = EdgeRec.Plugin.EdgeRecAxisProfile.ApplyCamera(c, !apply);
                    Console.WriteLine($"  camera   {c.DisplayName} ({c.Id}): {(changes.Count == 0 ? "already set up" : string.Join(", ", changes) + mode)}");
                }

                foreach (var m in hw.MetadataFolder.Metadatas)
                {
                    var changes = EdgeRec.Plugin.EdgeRecAxisProfile.ApplyMetadata(m, !apply);
                    Console.WriteLine($"  metadata {m.DisplayName} ({m.Id}): {(changes.Count == 0 ? "already set up" : string.Join(", ", changes) + mode)}");
                }
            }

            Console.WriteLine($"{n} EdgeRec Axis hardware");
            return 0;
        }

        /// <summary>Times the requests a client makes with its playhead at t (meant for a gap between recordings):
        /// picture lookups and timeline sequence queries at several zoom levels. Each call has 60 s to answer.</summary>
        private static int GapProbe(Item camera, DateTime t)
        {
            string Pic(object o)
            {
                List<Frame> list = o == null ? null : Frames(o);
                if (list == null) return "null";
                if (list.Count == 0) return "no frames (" + o.GetType().Name + ")";
                return $"{list.Count} frame(s) {list[0].Picture.ToLocalTime():HH:mm:ss.fff}..{list[list.Count - 1].Picture.ToLocalTime():HH:mm:ss.fff}";
            }

            void Time(string what, Func<string> call)
            {
                var sw = Stopwatch.StartNew();
                var task = System.Threading.Tasks.Task.Run(call);
                string result = task.Wait(TimeSpan.FromSeconds(60)) ? (task.IsFaulted ? "ERROR " + task.Exception.GetBaseException().Message : task.Result) : "NO ANSWER after 60 s";
                Console.WriteLine($"{sw.ElapsedMilliseconds,6} ms  {what,-44} {result}");
            }

            Console.WriteLine($"playhead {t.ToLocalTime():HH:mm:ss}");
            var src = new RawVideoSource(camera);
            src.Init();
            Time("GoToWithResult(t)", () => src.GoToWithResult(t, VideoOS.Platform.Messaging.PlaybackPlayModeData.Stop).ToString());
            Time("GetAtOrBefore(t)", () => Pic(src.GetAtOrBefore(t)));
            Time("GetNearest(t)", () => Pic(src.GetNearest(t)));
            Time("Get(t)", () => Pic(src.Get(t)));
            Time("GetNext()", () => Pic(src.GetNext()));
            Time("GetPrevious(t)", () => Pic(src.GetPrevious(t)));
            Time("GetNext(t)", () => Pic(src.GetNext(t)));
            Time("GetNextSequence()", () => Pic(src.GetNextSequence()));
            Time("GetPreviousSequence()", () => Pic(src.GetPreviousSequence()));
            src.Close();

            var seq = new SequenceDataSource(camera);
            foreach (TimeSpan half in new[] { TimeSpan.FromHours(1), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5), TimeSpan.Zero })
            {
                foreach (var type in new[] { ("recording", DataType.SequenceTypeGuids.RecordingSequence), ("motion", DataType.SequenceTypeGuids.MotionSequence) })
                {
                    Time($"sequences {type.Item1} +/-{half} (1 before/after)", () => seq.GetData(t, half, 1, half, 1, type.Item2).Count + " sequence(s)");
                    Time($"sequences {type.Item1} +/-{half} (1000 before/after)", () => seq.GetData(t, half, 1000, half, 1000, type.Item2).Count + " sequence(s)");
                }
            }

            return 0;
        }

        /// <summary>The recording and motion sequences the recording server reports for a camera, as the Smart Client
        /// timeline gets them.</summary>
        private static int Sequences(Item camera, DateTime from, DateTime to)
        {
            var src = new SequenceDataSource(camera);
            foreach (var type in new[] { ("recording", DataType.SequenceTypeGuids.RecordingSequence), ("motion", DataType.SequenceTypeGuids.MotionSequence) })
            {
                List<object> list = src.GetData(from, TimeSpan.Zero, 0, to - from, 10000, type.Item2);
                Console.WriteLine($"{type.Item1}: {list.Count} sequence(s)");
                foreach (object o in list)
                {
                    if (o is SequenceData d)
                        Console.WriteLine($"  {d.EventSequence.StartDateTime.ToLocalTime():HH:mm:ss.fff} - {d.EventSequence.EndDateTime.ToLocalTime():HH:mm:ss.fff}");
                    else
                        Console.WriteLine("  " + o);
                }
            }

            return 0;
        }

        private static int Playback(Item camera, DateTime start, int seconds)
        {
            var src = new RawVideoSource(camera);
            src.Init();
            var sw = Stopwatch.StartNew();
            bool moved = src.GoToWithResult(start, VideoOS.Platform.Messaging.PlaybackPlayModeData.Forward);
            Console.WriteLine($"GoTo {start.ToLocalTime():HH:mm:ss.fff}: {moved} in {sw.ElapsedMilliseconds} ms");
            sw.Restart();
            DateTime end = start.AddSeconds(seconds);
            DateTime? lastPicture = null;
            int calls = 0, frames = 0, gaps = 0, back = 0;
            long totalMs = 0;
            Console.WriteLine("call    ms  frames  first picture  last picture  gap before  codec  flags");
            object o = src.Get(start);
            while (o != null)
            {
                calls++;
                long ms = sw.ElapsedMilliseconds;
                totalMs += ms;
                if (calls == 1) Console.WriteLine("result type: " + o.GetType().FullName);
                List<Frame> list = Frames(o);
                if (list.Count == 0)
                {
                    Console.WriteLine($"{calls,4} {ms,5}  (no frames)");
                }
                else
                {
                    DateTime first = list[0].Picture, last = list[list.Count - 1].Picture;
                    double gap = lastPicture.HasValue ? (first - lastPicture.Value).TotalMilliseconds : 0;
                    if (lastPicture.HasValue && gap > 150) gaps++;
                    if (lastPicture.HasValue && gap <= 0) back++;
                    for (int i = 1; i < list.Count; i++)
                    {
                        double g = (list[i].Picture - list[i - 1].Picture).TotalMilliseconds;
                        if (g > 150)
                        {
                            gaps++;
                            Console.WriteLine($"      inner gap {g:F0} ms at {list[i].Picture.ToLocalTime():HH:mm:ss.fff}");
                        }

                        if (g <= 0) back++;
                    }

                    Console.WriteLine($"{calls,4} {ms,5}  {list.Count,6}  {first.ToLocalTime():HH:mm:ss.fff}   {last.ToLocalTime():HH:mm:ss.fff}  {gap,10:F0}  0x{list[0].Codec:X4} 0x{list[0].Flags:X4}");
                    frames += list.Count;
                    lastPicture = last;
                    if (last >= end) break;
                }

                if (calls > 500) break;
                sw.Restart();
                o = src.GetNext();
            }

            Console.WriteLine($"{calls} calls, {frames} frames, {totalMs} ms total; gaps over 150 ms: {gaps}; out of order: {back}");
            src.Close();
            return 0;
        }

        private static int Live(Item camera, int seconds)
        {
            var src = new RawLiveSource(camera);
            var samples = new List<(long Arrival, DateTime Picture, int Flags, int Size)>();
            var codecs = new SortedDictionary<string, int>();
            var sw = Stopwatch.StartNew();
            DateTime t0 = DateTime.UtcNow;
            long firstMs = -1;
            src.LiveContentEvent += (s, e) =>
            {
                if (!(e is LiveContentRawEventArgs a) || a.LiveContent == null) return;
                long now = sw.ElapsedMilliseconds;
                lock (samples)
                {
                    foreach (Frame f in Parse(a.LiveContent.Content))
                    {
                        samples.Add((now, f.Picture, f.Flags, f.Size));
                        string key = $"label 0x{f.Codec:X4}, payload {f.Payload}";
                        codecs[key] = codecs.TryGetValue(key, out int n) ? n + 1 : 1;
                    }
                }

                if (firstMs < 0) firstMs = now;
                a.LiveContent.Dispose();
            };
            src.Init();
            src.LiveModeStart = true;
            Thread.Sleep(seconds * 1000);
            src.LiveModeStart = false;
            src.Close();
            Console.WriteLine($"first frame after {firstMs} ms; {samples.Count} frames in {seconds} s");
            foreach (var kv in codecs) Console.WriteLine($"  {kv.Key}: {kv.Value} frames");
            if (samples.Count < 2) return 1;
            var lag = samples.Select(x => (t0.AddMilliseconds(x.Arrival) - x.Picture).TotalMilliseconds).OrderBy(x => x).ToArray();
            var gaps = samples.Zip(samples.Skip(1), (a, b) => (double)(b.Arrival - a.Arrival)).OrderBy(x => x).ToArray();
            var pgaps = samples.Zip(samples.Skip(1), (a, b) => (b.Picture - a.Picture).TotalMilliseconds).ToArray();
            Console.WriteLine($"arrival - picture time (server clock vs camera clock): median {lag[lag.Length / 2]:F0} ms, p95 {lag[(int)(lag.Length * 0.95)]:F0}, max {lag.Last():F0}");
            Console.WriteLine($"arrival gaps: median {gaps[gaps.Length / 2]:F0} ms, p99 {gaps[(int)(gaps.Length * 0.99)]:F0}, max {gaps.Last():F0}; over 250 ms: {gaps.Count(g => g > 250)}");
            Console.WriteLine($"picture time gaps over 150 ms: {pgaps.Count(g => g > 150)}; out of order: {pgaps.Count(g => g <= 0)}; keyframes: {samples.Count(x => (x.Flags & 1) != 0)}");
            return 0;
        }

        private static int MetaLive(Item metadata, int seconds)
        {
            var src = new MetadataLiveSource(metadata);
            var lags = new List<double>();
            var sw = Stopwatch.StartNew();
            long firstMs = -1;
            src.LiveContentEvent += (s, e) =>
            {
                dynamic a = e;
                if (a.Content == null) return;
                DateTime begin = a.BeginTime;
                lock (lags) lags.Add((DateTime.UtcNow - begin.ToUniversalTime()).TotalMilliseconds);
                if (firstMs < 0) firstMs = sw.ElapsedMilliseconds;
            };
            src.ErrorEvent += (s, e) => Console.WriteLine("error: " + e);
            src.Init();
            src.LiveModeStart = true;
            Thread.Sleep(seconds * 1000);
            src.LiveModeStart = false;
            src.Close();
            Console.WriteLine($"first metadata after {firstMs} ms; {lags.Count} packets in {seconds} s");
            if (lags.Count == 0) return 1;
            var l = lags.OrderBy(x => x).ToArray();
            Console.WriteLine($"arrival - metadata time: median {l[l.Length / 2]:F0} ms, p95 {l[(int)(l.Length * 0.95)]:F0}, max {l.Last():F0}");
            return 0;
        }

        /// <summary>Reads recorded metadata back from the Recording Server and lists, per object, what search can use.</summary>
        private static int MetaPlay(Item metadata, DateTime start, int seconds, bool dump)
        {
            var src = new MetadataPlaybackSource(metadata);
            src.Init();
            List<MetadataPlaybackData> list = src.Get(start, TimeSpan.FromSeconds(seconds), 100000) ?? new List<MetadataPlaybackData>();
            int packets = 0, objects = 0, withAttributes = 0;
            bool dumped = false;
            var seen = new Dictionary<string, int>();
            foreach (MetadataPlaybackData d in list)
            {
                string xml = d?.Content?.GetMetadataString();
                if (string.IsNullOrEmpty(xml)) continue;
                packets++;
                System.Xml.Linq.XDocument doc;
                try { doc = System.Xml.Linq.XDocument.Parse(xml); }
                catch (Exception ex) { Console.WriteLine("unreadable packet: " + ex.Message); continue; }

                foreach (var o in doc.Descendants().Where(e => e.Name.LocalName == "Object"))
                {
                    objects++;
                    if (dump && !dumped)
                    {
                        Console.WriteLine(xml.Length > 4000 ? xml.Substring(0, 4000) + " ..." : xml);
                        dumped = true;
                    }

                    var appearance = o.Elements().FirstOrDefault(e => e.Name.LocalName == "Appearance");
                    string cls = string.Join("/", o.Descendants().Where(e => e.Name.LocalName == "Type" && e.Parent?.Name.LocalName == "Class").Select(e => e.Value));
                    var facts = new List<string>();
                    string vtype = o.Descendants().FirstOrDefault(e => e.Name.LocalName == "Type" && e.Parent?.Name.LocalName == "VehicleInfo")?.Value;
                    if (vtype != null) facts.Add("type " + vtype);
                    string vcolor = Rgb(appearance?.Elements().FirstOrDefault(e => e.Name.LocalName == "Color"));
                    if (vcolor != null) facts.Add("color " + vcolor);
                    string top = Rgb(o.Descendants().FirstOrDefault(e => e.Name.LocalName == "Tops")?.Elements().FirstOrDefault(e => e.Name.LocalName == "Color"));
                    if (top != null) facts.Add("top " + top);
                    string bottom = Rgb(o.Descendants().FirstOrDefault(e => e.Name.LocalName == "Bottoms")?.Elements().FirstOrDefault(e => e.Name.LocalName == "Color"));
                    if (bottom != null) facts.Add("bottom " + bottom);
                    string label = appearance?.Elements().FirstOrDefault(e => e.Name.LocalName == "Extension")?
                        .Elements().FirstOrDefault(e => e.Name.LocalName == "Description")?.Value;
                    if (facts.Count > 0) withAttributes++;
                    if (label != null) facts.Add("label \"" + label + "\"");
                    string key = (cls.Length == 0 ? "(no class)" : cls) + (facts.Count > 0 ? ": " + string.Join(", ", facts) : ": no attributes");
                    seen[key] = seen.TryGetValue(key, out int n) ? n + 1 : 1;
                }
            }

            src.Close();
            Console.WriteLine($"{list.Count} packets returned, {packets} with content, {objects} objects, {withAttributes} with attributes");
            foreach (var kv in seen.OrderByDescending(kv => kv.Value)) Console.WriteLine($"{kv.Value,6}  {kv.Key}");
            return 0;
        }

        /// <summary>The first ColorCluster of an ONVIF ColorDescriptor as #rrggbb (with its colour space when not RGB).</summary>
        private static string Rgb(System.Xml.Linq.XElement descriptor)
        {
            var c = descriptor?.Descendants().FirstOrDefault(e => e.Name.LocalName == "Color" && e.Attribute("X") != null);
            if (c == null) return null;
            int Ch(string a) => (int)Math.Round(double.Parse(c.Attribute(a)?.Value ?? "0", System.Globalization.CultureInfo.InvariantCulture));
            string space = c.Attribute("Colorspace")?.Value;
            return $"#{Ch("X"):X2}{Ch("Y"):X2}{Ch("Z"):X2}" + (space == null || space == "RGB" ? string.Empty : " " + space);
        }
    }
}
