using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using EdgeRecBosch.Client;

namespace EdgeRecBosch.Probe
{
    /// <summary>
    /// Usage: EdgeRecBosch.Probe &lt;camera&gt; &lt;command&gt; [args]   (login "user:password" on stdin, never on the command line)
    ///   info                                  device, clock, profiles, stream paths, recordings
    ///   ranges &lt;from&gt; &lt;to&gt;                   recorded ranges on the SD card (UTC times, e.g. 2025-07-18T00:00:00Z)
    ///   live &lt;profile&gt; &lt;seconds&gt; [--meta] [--out file]       live video (and metadata)
    ///   replay &lt;from&gt; &lt;seconds&gt; [--meta] [--out file] [--shift-min N] [--reverse]   SD card playback
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("usage: EdgeRecBosch.Probe <camera> info|ranges|live|replay ...  (login user:password on stdin)");
                return 2;
            }

            string? line = Console.In.ReadLine();
            if (string.IsNullOrEmpty(line) || !line.Contains(':'))
            {
                Console.Error.WriteLine("expected the login user:password on stdin");
                return 2;
            }

            int colon = line.IndexOf(':');
            var login = new BoschLogin(args[0], line.Substring(0, colon), line.Substring(colon + 1).TrimEnd('\r'));
            try
            {
                switch (args[1])
                {
                    case "info":
                        return Info(login);
                    case "ranges":
                        return Ranges(login, Utc(args[2]), Utc(args[3]));
                    case "live":
                        return Stream(login, args, replay: false);
                    case "replay":
                        return Stream(login, args, replay: true);
                    case "cursor":
                        return Cursor(login, Utc(args[2]), int.Parse(args[3], CultureInfo.InvariantCulture), args.Contains("--meta"));
                    case "encoders":
                        return Encoders(login);
                    case "setup":
                        return Setup(login);
                    case "snapshot":
                    case "recmode":
                    case "optimize":
                    case "average":
                    case "image":
                        return Settings(login, args);
                    default:
                        Console.Error.WriteLine("unknown command " + args[1]);
                        return 2;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message);
                return 1;
            }
        }

        /// <summary>The main (recording) and small live streams' encoder settings and what they accept.</summary>
        private static int Encoders(BoschLogin login)
        {
            using var camera = new BoschCamera(login);
            camera.Connect();
            camera.ReadEncoders();
            foreach (bool main in new[] { true, false })
            {
                EncoderConfig? e = main ? camera.MainEncoder : camera.SubEncoder;
                Console.WriteLine((main ? "main " : "small live ") + (e == null ? "none" : e.Token + " \"" + e.Name + "\": " + e));
                foreach (EncoderOption o in main ? camera.MainOptions : camera.SubOptions)
                {
                    Console.WriteLine($"  {o.Encoding}: fps {string.Join(" ", o.FrameRates.Select(r => r.ToString("0.##", CultureInfo.InvariantCulture)))}; GOP {o.GovMin}-{o.GovMax}; " +
                                      $"kbit/s {o.BitrateMin}-{o.BitrateMax}; sizes {string.Join(" ", o.Resolutions)}");
                }
            }

            Console.WriteLine("playable codecs: main " + string.Join(" ", camera.Codecs(true)) + "; small " + string.Join(" ", camera.Codecs(false)) +
                              "; automatic small size " + camera.AutoSubResolution());
            Console.WriteLine("recording on " + camera.RecordingOn() + ", running " + camera.IsRecordingToCard());
            return 0;
        }

        /// <summary>What the EdgeRec Bosch driver does on connect: EdgeRec's stream defaults (once), then SD card recording.</summary>
        private static int Setup(BoschLogin login)
        {
            using var camera = new BoschCamera(login);
            camera.Connect();
            var sw = Stopwatch.StartNew();
            List<string> streams = camera.ApplyEdgeRecDefaults();
            Console.WriteLine($"streams ({sw.ElapsedMilliseconds} ms): " + (streams.Count == 0 ? "already set up by EdgeRec" : string.Join("; ", streams)));
            sw.Restart();
            SdRecordingReport sd = camera.EnsureSdRecording();
            Console.WriteLine($"SD card ({sw.ElapsedMilliseconds} ms): {sd}");
            return 0;
        }

        /// <summary>
        /// snapshot | recmode &lt;continuous|people_vehicles|people|vehicles&gt; &lt;pre s&gt; &lt;post s&gt; | optimize &lt;main|sub&gt; &lt;0-5&gt; |
        /// average &lt;kbit/s, 0 = variable&gt; | image &lt;Brightness|Contrast|ColorSaturation&gt; &lt;0-255&gt;; then prints the snapshot.
        /// </summary>
        private static int Settings(BoschLogin login, string[] args)
        {
            using var camera = new BoschCamera(login);
            camera.Connect();
            camera.ReadEncoders();
            camera.ReadSnapshot();
            List<string> changes = new List<string>();
            int Arg(int i) => int.Parse(args[i], CultureInfo.InvariantCulture);
            switch (args[1])
            {
                case "recmode":
                    changes = camera.ApplyRecordingMode(args[2], Arg(3), Arg(4));
                    break;
                case "optimize":
                    changes = camera.ApplyStream(args[2] == "main", new StreamChoice { Optimization = Arg(3) });
                    break;
                case "average":
                    changes = camera.ApplyStream(true, new StreamChoice { AverageKbps = Arg(2) });
                    break;
                case "image":
                    changes = camera.ApplyImaging(new Dictionary<string, double> { [args[2]] = Arg(3) });
                    break;
            }

            if (args[1] != "snapshot") Console.WriteLine("changes: " + (changes.Count == 0 ? "none" : string.Join("; ", changes)));
            CameraSnapshot s = camera.ReadSnapshot();
            Console.WriteLine($"recording {s.RecordingMode}, {s.PreSeconds} s before, {s.PostSeconds} s after; optimization main {s.MainOptimization} sub {s.SubOptimization}; " +
                              $"target {s.TargetKbps} kbit/s, averaging {s.AveragingSeconds} s; image {string.Join(", ", s.Imaging.Select(kv => kv.Key + " " + kv.Value))}");
            return 0;
        }

        private static int Info(BoschLogin login)
        {
            using var onvif = new OnvifClient(login);
            DeviceInfo d = onvif.GetDeviceInformation();
            Console.WriteLine($"{d.Manufacturer} {d.Model} firmware {d.FirmwareVersion} serial {d.SerialNumber} ({d.HardwareId})");
            Console.WriteLine($"camera clock minus ours: {onvif.ClockOffset.TotalSeconds:0.0} s");
            foreach (StreamProfile p in onvif.GetProfiles())
            {
                Console.WriteLine("profile " + p + "  " + onvif.GetStreamPath(p.Token));
            }

            foreach (string token in onvif.GetRecordingTokens())
            {
                try
                {
                    RecordingInfo r = onvif.GetRecordingInformation(token);
                    Console.WriteLine($"recording {token}: {r.EarliestUtc:o} .. {r.LatestUtc:o} {r.Status}  replay {onvif.GetReplayPath(token)}");
                }
                catch (OnvifFaultException ex)
                {
                    Console.WriteLine($"recording {token}: {ex.Message}");
                }
            }

            return 0;
        }

        private static int Ranges(BoschLogin login, DateTime from, DateTime to)
        {
            using var onvif = new OnvifClient(login);
            var sw = Stopwatch.StartNew();
            IReadOnlyList<TimeRange> ranges = onvif.FindRecordedRanges("Cam1Rec0", "VIDEO001", from, to);
            Console.WriteLine($"{ranges.Count} ranges in {sw.ElapsedMilliseconds} ms");
            foreach (TimeRange r in ranges.Take(40)) Console.WriteLine("  " + r + $"  ({(r.EndUtc - r.StartUtc).TotalSeconds:0} s)");
            return 0;
        }

        private static int Stream(BoschLogin login, string[] args, bool replay)
        {
            double seconds = double.Parse(args[3], CultureInfo.InvariantCulture);
            bool meta = args.Contains("--meta");
            bool reverse = args.Contains("--reverse");
            string? outFile = Option(args, "--out");
            TimeSpan shift = TimeSpan.FromMinutes(double.Parse(Option(args, "--shift-min") ?? "0", CultureInfo.InvariantCulture));
            using var onvif = new OnvifClient(login);
            var sw = Stopwatch.StartNew();
            MediaReader reader;
            string path = replay ? onvif.GetReplayPath("Cam1Rec0") : onvif.GetStreamPath(args[2]);
            long onvifMs = sw.ElapsedMilliseconds;
            RtspTunnel.Trace = Environment.GetEnvironmentVariable("EDGEREC_TRACE") == "1" ? (Action<string>)(s => Console.WriteLine($"  {sw.ElapsedMilliseconds,6} ms  {s}")) : null;
            MediaReader.PacketTrace = Environment.GetEnvironmentVariable("EDGEREC_PACKETS") == "1" ? (Action<string>)(s => Console.WriteLine("    " + s)) : null;
            if (replay)
            {
                reader = MediaReader.OpenReplay(login, path, Utc(args[2]), video: true, metadata: meta, TimeSpan.FromSeconds(10), shift, reverse);
            }
            else
            {
                reader = MediaReader.OpenLive(login, path, video: true, metadata: meta, TimeSpan.FromSeconds(10));
            }

            Console.WriteLine($"opened in {sw.ElapsedMilliseconds} ms (ONVIF {onvifMs} ms), codec {reader.Codec}");
            using (reader)
            using (Stream? output = outFile == null ? null : File.Create(outFile))
            {
                int frames = 0, keys = 0, docs = 0, gaps = 0, back = 0;
                long bytes = 0;
                DateTime? first = null, last = null;
                double firstFrameMs = -1;
                string? firstDoc = null;
                var keyTimes = new List<DateTime>();
                sw.Restart();
                while (sw.Elapsed.TotalSeconds < seconds)
                {
                    MediaFrame? f = reader.Next();
                    if (f == null)
                    {
                        Console.WriteLine("stream ended");
                        break;
                    }

                    if (f.Kind == MediaKind.Metadata)
                    {
                        docs++;
                        firstDoc ??= f.Text;
                        continue;
                    }

                    if (firstFrameMs < 0) firstFrameMs = sw.Elapsed.TotalMilliseconds;
                    frames++;
                    bytes += f.Data.Length;
                    if (f.IsKey)
                    {
                        keys++;
                        if (keyTimes.Count < 6) keyTimes.Add(f.Utc);
                    }

                    if (f.AfterGap) gaps++;
                    first ??= f.Utc;
                    if (last.HasValue && f.Utc < last.Value) back++;
                    last = f.Utc;
                    output?.Write(f.Data, 0, f.Data.Length);
                }

                double media = first.HasValue && last.HasValue ? (last.Value - first.Value).TotalSeconds : 0;
                Console.WriteLine($"first frame after {firstFrameMs:0} ms; {frames} frames ({keys} keyframes), {bytes / 1e6:0.0} MB, {docs} metadata documents in {sw.Elapsed.TotalSeconds:0.0} s");
                Console.WriteLine($"frame times {first:yyyy-MM-dd HH:mm:ss.fff}Z .. {last:HH:mm:ss.fff}Z ({media:0.0} s of video; {(sw.Elapsed.TotalSeconds > 0 ? media / sw.Elapsed.TotalSeconds : 0):0.0}x real time), gaps {gaps}, out of order {back} (B-frames)");
                Console.WriteLine("keyframes at " + string.Join(", ", keyTimes.Select(t => t.ToString("HH:mm:ss.fff"))));
                if (!replay) Console.WriteLine($"frame time minus now: {(last.HasValue ? (last.Value - DateTime.UtcNow).TotalMilliseconds : 0):0} ms");
                if (firstDoc != null) Console.WriteLine("first metadata document:\n" + (firstDoc.Length > 3000 ? firstDoc.Substring(0, 3000) + "..." : firstDoc));

                // --seek t1,t2,...: move the same session, report how long until the first frame and where it is
                foreach (string s in (Option(args, "--seek") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    DateTime target = Utc(s);
                    sw.Restart();
                    reader.Seek(target);
                    long replyMs = sw.ElapsedMilliseconds;
                    MediaFrame? f;
                    do f = reader.Next(); while (f != null && f.Kind != MediaKind.Video);
                    if (f == null)
                    {
                        Console.WriteLine($"seek {target:HH:mm:ss}: stream ended");
                        break;
                    }

                    var times = new List<DateTime> { f.Utc };
                    for (int i = 0; i < 10; i++)
                    {
                        MediaFrame? g = reader.Next();
                        if (g == null) break;
                        if (g.Kind == MediaKind.Video) times.Add(g.Utc);
                    }

                    Console.WriteLine($"seek {target:HH:mm:ss.fff}: PLAY reply {replyMs} ms, first frame {(f.IsKey ? "key" : "NOT key")} {f.Utc:HH:mm:ss.fff} after {sw.ElapsedMilliseconds} ms; next {string.Join(" ", times.Skip(1).Select(t => t.ToString("ss.fff")))}");
                }
            }

            return 0;
        }

        /// <summary>Plays like the recording server does: AtOrBefore(t), then After(previous group) n times, then a few jumps.</summary>
        private static int Cursor(BoschLogin login, DateTime t, int groups, bool metadata)
        {
            using var camera = new BoschCamera(login);
            var sw = Stopwatch.StartNew();
            RtspTunnel.Trace = Environment.GetEnvironmentVariable("EDGEREC_TRACE") == "1" ? (Action<string>)(s => Console.WriteLine($"  {sw.ElapsedMilliseconds,6} ms  {s}")) : null;
            MediaReader.PacketTrace = Environment.GetEnvironmentVariable("EDGEREC_PACKETS") == "1" ? (Action<string>)(s => Console.WriteLine("    " + s)) : null;
            camera.Connect();
            Console.WriteLine($"connected in {sw.ElapsedMilliseconds} ms: {camera.Device.Model}, main {camera.Main}, sub {camera.Sub}, UTC offset {camera.UtcOffset}, MAC {camera.MacAddress}");
            using var cursor = new ReplayCursor(camera, metadata);
            void Step(string what, Func<FrameGroup?> move)
            {
                sw.Restart();
                FrameGroup? g = move();
                Console.WriteLine($"  {what,-34} -> {(g == null ? "none" : g.ToString()),-30} next {cursor.NextStartUtc:HH:mm:ss.fff}  {sw.ElapsedMilliseconds,5} ms  seeks {cursor.Seeks}{(g == null && cursor.LastError != null ? "  (" + cursor.LastError + ")" : string.Empty)}");
            }

            Step("AtOrBefore " + t.ToString("HH:mm:ss.fff"), () => cursor.AtOrBefore(t));
            for (int i = 0; i < groups && cursor.Current != null; i++)
            {
                DateTime from = cursor.Current.StartUtc;
                Step("After " + from.ToString("HH:mm:ss.fff"), () => cursor.After(from));
            }

            DateTime back = t.AddSeconds(-30), gap = t.AddMinutes(17), ahead = t.AddMinutes(3);
            Step("AtOrBefore " + back.ToString("HH:mm:ss.fff") + " (back)", () => cursor.AtOrBefore(back));
            Step("AtOrBefore " + gap.ToString("HH:mm:ss.fff") + " (later)", () => cursor.AtOrBefore(gap));
            Step("AtOrAfter " + ahead.ToString("HH:mm:ss.fff"), () => cursor.AtOrAfter(ahead));
            if (cursor.Current != null)
            {
                DateTime s = cursor.Current.StartUtc;
                Step("Before " + s.ToString("HH:mm:ss.fff"), () => cursor.Before(s));
            }

            sw.Restart();
            IReadOnlyList<TimeRange> r1 = camera.GetRanges(t.AddHours(-1), t.AddHours(1));
            long ms1 = sw.ElapsedMilliseconds;
            sw.Restart();
            IReadOnlyList<TimeRange> r2 = camera.GetRanges(t.AddMinutes(-30), t.AddMinutes(30));
            Console.WriteLine($"ranges +-1 h: {r1.Count} in {ms1} ms; +-30 min (cached): {r2.Count} in {sw.ElapsedMilliseconds} ms");
            return 0;
        }

        private static string? Option(string[] args, string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        private static DateTime Utc(string s) =>
            DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
    }
}
