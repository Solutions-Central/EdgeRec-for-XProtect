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
                int frames = 0, keys = 0, docs = 0, gaps = 0;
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
                    last = f.Utc;
                    output?.Write(f.Data, 0, f.Data.Length);
                }

                double media = first.HasValue && last.HasValue ? (last.Value - first.Value).TotalSeconds : 0;
                Console.WriteLine($"first frame after {firstFrameMs:0} ms; {frames} frames ({keys} keyframes), {bytes / 1e6:0.0} MB, {docs} metadata documents in {sw.Elapsed.TotalSeconds:0.0} s");
                Console.WriteLine($"frame times {first:yyyy-MM-dd HH:mm:ss.fff}Z .. {last:HH:mm:ss.fff}Z ({media:0.0} s of video; {(sw.Elapsed.TotalSeconds > 0 ? media / sw.Elapsed.TotalSeconds : 0):0.0}x real time), gaps {gaps}");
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

        private static string? Option(string[] args, string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        private static DateTime Utc(string s) =>
            DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
    }
}
