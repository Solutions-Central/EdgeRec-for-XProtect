using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using EdgeRecAxis.Client;
using XpMetadata.Reading;
using XpMetadata.Translation;

namespace EdgeRecAxis.Probe
{
    internal static class Program
    {
        private static int _failures;

        private static int Main(string[] args)
        {
            if (args.Length < 1)
            {
                Console.Error.WriteLine("usage: EdgeRecAxis.Probe <camera-ip>   (login as user:password on stdin)");
                return 2;
            }

            string? login = Console.In.ReadLine()?.TrimStart('﻿'); // Windows PowerShell may prepend a byte-order mark
            if (string.IsNullOrEmpty(login) || !login.Contains(':'))
            {
                Console.Error.WriteLine("expected user:password on stdin");
                return 2;
            }

            int dumpArg = Array.IndexOf(args, "--dump");
            if (dumpArg >= 0 && dumpArg + 1 < args.Length) _dumpPath = args[dumpArg + 1];

            int colon = login.IndexOf(':');
            var credential = new NetworkCredential(login.Substring(0, colon), login.Substring(colon + 1));
            using var client = new EdgeRecAxisClient(new Uri("http://" + args[0] + "/"), credential);

            int latencyArg = Array.IndexOf(args, "--latency");
            if (latencyArg >= 0)
            {
                int seconds = latencyArg + 1 < args.Length && int.TryParse(args[latencyArg + 1], out int s) ? s : 60;
                Latency(client, seconds);
                return 0;
            }

            int playbackArg = Array.IndexOf(args, "--playback");
            if (playbackArg >= 0)
            {
                // --playback <seconds> [<local time, e.g. 2026-11-29T12:00:00>]
                int seconds = playbackArg + 1 < args.Length && int.TryParse(args[playbackArg + 1], out int s) ? s : 60;
                DateTime? at = playbackArg + 2 < args.Length && DateTime.TryParse(args[playbackArg + 2], out DateTime d) ? d.ToUniversalTime() : (DateTime?)null;
                Playback(client, seconds, at);
                return 0;
            }

            int compareArg = Array.IndexOf(args, "--onvif-compare");
            if (compareArg >= 0)
            {
                int seconds = compareArg + 1 < args.Length && int.TryParse(args[compareArg + 1], out int s) ? s : 60;
                OnvifCompare(client, args[0], credential, seconds);
                return 0;
            }

            Section("status");
            EdgeStatus status = client.GetStatus();
            EdgeDevice device = client.GetDevice();
            Console.WriteLine($"EdgeRec Axis {status.Version}, {status.Width}x{status.Height} @ {status.Fps} fps, storage open {status.StorageOpen}");
            Console.WriteLine($"{device.ProductName} ({device.ProductNumber}), serial {device.SerialNumber}, AXIS OS {device.FirmwareVersion}");
            Console.WriteLine($"camera clock - local clock: {(status.NowMicros - EdgeTime.ToMicros(DateTime.UtcNow)) / 1000} ms");

            Section("ranges");
            foreach (EdgeTrack track in new[] { EdgeTrack.Video, EdgeTrack.Scene, EdgeTrack.ObjTrack })
            {
                IReadOnlyList<TimeRange> ranges = client.GetRanges(track, 0, EdgeTime.MaxMicros, track == EdgeTrack.Video ? 1500 : 3000);
                Console.WriteLine($"{EdgeTracks.Name(track),-8} {ranges.Count} range(s)" + (ranges.Count > 0
                    ? $", {Fmt(ranges[0].StartMicros)} .. {Fmt(ranges[ranges.Count - 1].EndMicros)}" : string.Empty));
            }

            Section("navigation (video)");
            Navigation(client);

            Section("live video, 3 s");
            LiveVideo(client);

            Section("scene metadata -> ONVIF");
            Metadata(client);

            Console.WriteLine();
            Console.WriteLine(_failures == 0 ? "ALL CHECKS PASSED" : $"{_failures} CHECK(S) FAILED");
            return _failures == 0 ? 0 : 1;
        }

        private static void Navigation(EdgeRecAxisClient client)
        {
            var nav = new RecordingNavigator(client, EdgeTrack.Video);
            var sw = Stopwatch.StartNew();
            Gop? last = nav.Last();
            Check(last != null, "Last() finds the newest group");
            if (last == null) return;
            Console.WriteLine($"last group {Fmt(last.StartMicros)}: {last.Frames.Count} frames, {sw.ElapsedMilliseconds} ms");

            // Walk back 8 groups (crosses at least 3 segment boundaries), then forward again.
            var back = new List<Gop> { last };
            for (int i = 0; i < 8; i++)
            {
                Gop? prev = nav.Before(back[back.Count - 1].StartMicros);
                if (prev == null) break;
                back.Add(prev);
            }

            Check(back.Count == 9, $"Before() walked back 8 groups (got {back.Count - 1})");
            Check(back.Zip(back.Skip(1), (a, b) => a.StartMicros > b.StartMicros).All(x => x), "groups strictly older each step");
            Check(back.All(g => g.Frames[0].IsKey && g.Frames.Skip(1).All(f => !f.IsKey)), "each group = one keyframe + its frames");
            double avgGap = back.Zip(back.Skip(1), (a, b) => (a.StartMicros - b.StartMicros) / 1000.0).Average();
            Console.WriteLine($"keyframe spacing while walking back: {avgGap:F0} ms average");

            Gop cur = back[back.Count - 1];
            for (int i = 0; i < 8; i++)
            {
                Gop? next = nav.After(cur.StartMicros);
                if (next == null || next.StartMicros != back[back.Count - 2 - i].StartMicros)
                {
                    Check(false, $"After() retraces step {i}");
                    return;
                }

                cur = next;
            }

            Check(true, "After() retraces the same 8 groups forward");

            long mid = (back[4].StartMicros + back[4].EndMicros) / 2;
            Gop? atOrBefore = nav.AtOrBefore(mid);
            Gop? atOrAfter = nav.AtOrAfter(mid);
            Check(atOrBefore?.StartMicros == back[4].StartMicros && atOrAfter?.StartMicros == back[4].StartMicros,
                "AtOrBefore/AtOrAfter inside a group return that group");
            Gop? afterEnd = nav.After(last.StartMicros);
            Check(afterEnd == null || afterEnd.StartMicros > last.StartMicros, "After(last) is newer or none (camera keeps recording)");
            Gop? first = nav.First();
            Check(first != null && first.Frames[0].IsKey, $"First() = {(first == null ? "none" : Fmt(first.StartMicros))}");
        }

        /// <summary>Set by "--dump file": the live video records are also written there as an Annex-B elementary stream.</summary>
        private static string? _dumpPath;

        private static void LiveVideo(EdgeRecAxisClient client)
        {
            using LiveStream live = client.OpenLive(EdgeTrack.Video);
            using System.IO.FileStream? dump = _dumpPath == null ? null : System.IO.File.Create(_dumpPath);
            Check((live.Header.Codec == ErsHeader.CodecH264 || live.Header.Codec == ErsHeader.CodecH265) && live.Header.Width > 0,
                $"live header: codec {(live.Header.Codec == ErsHeader.CodecH265 ? "H.265" : "H.264")}, {live.Header.Width}x{live.Header.Height} @ {live.Header.Fps} fps");
            var sw = Stopwatch.StartNew();
            int frames = 0, keys = 0;
            long firstTs = 0, lastTs = 0;
            bool firstIsKey = false;
            while (sw.Elapsed < TimeSpan.FromSeconds(3))
            {
                ErsRecord? r = live.Next();
                if (r == null) break;
                if (r.IsHeartbeat) continue;
                if (frames == 0)
                {
                    firstIsKey = r.IsKey;
                    firstTs = r.Micros;
                    Console.WriteLine($"first frame after {sw.ElapsedMilliseconds} ms; it was captured {(EdgeTime.ToMicros(DateTime.UtcNow) - r.Micros) / 1000} ms ago");
                    Console.WriteLine($"first keyframe {r.Data.Length / 1024} KB, NAL units: {NalSummary(r.Data, live.Header.Codec == ErsHeader.CodecH265)}");
                }

                lastTs = r.Micros;
                frames++;
                if (r.IsKey) keys++;
                dump?.Write(r.Data, 0, r.Data.Length);
            }

            double span = (lastTs - firstTs) / 1e6;
            Console.WriteLine($"{frames} frames, {keys} keyframes over {span:F2} s of camera time; latency now-last = {(EdgeTime.ToMicros(DateTime.UtcNow) - lastTs) / 1000} ms");
            Check(firstIsKey, "live starts at a keyframe");
            Check(frames >= live.Header.Fps * 2, $"at least {live.Header.Fps * 2 / 3:F0} fps arrived");
        }

        private static void Metadata(EdgeRecAxisClient client)
        {
            var nav = new RecordingNavigator(client, EdgeTrack.Scene);
            Gop? last = nav.Last();
            Check(last != null, "scene track has recordings");
            if (last == null) return;
            var translator = new CameraTranslator(new AxisSceneJsonReader());
            int docs = 0, objects = 0;
            string? sample = null;
            Gop? g = last;
            for (int i = 0; i < 20 && g != null; i++, g = nav.Before(g.StartMicros))
            {
                foreach (ErsRecord r in g.Frames)
                {
                    var packets = translator.Translate(Encoding.UTF8.GetString(r.Data));
                    docs++;
                    foreach (var p in packets)
                    {
                        objects += p.ObjectCount;
                        if (sample == null || p.ObjectCount > 0) sample = p.Xml;
                    }
                }
            }

            Console.WriteLine($"{docs} documents read, {translator.DocumentsRejected} rejected, {objects} objects");
            Check(docs > 0 && translator.DocumentsRejected == 0, "every Axis scene document translated");
            if (sample != null) Console.WriteLine(sample.Length > 900 ? sample.Substring(0, 900) + " ..." : sample);
        }

        /// <summary>
        /// Records the camera's own ONVIF metadata (RTSP, as XProtect's Axis driver gets it) and EdgeRec Axis's scene JSON
        /// side by side, then prints the same objects in both forms so the coordinate conventions can be compared.
        /// </summary>
        private static void OnvifCompare(EdgeRecAxisClient client, string ip, NetworkCredential credential, int seconds)
        {
            var onvif = new List<string>();
            var json = new List<(long Micros, string Doc)>();
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            var rtsp = new XpMetadata.Rtsp.RtspMetadataClient(
                new Uri($"rtsp://{ip}/axis-media/media.amp?camera=1&video=0&audio=0&analytics=polygon"), credential.UserName, credential.Password);
            var tRtsp = System.Threading.Tasks.Task.Run(() =>
            {
                try { rtsp.Run(doc => { lock (onvif) onvif.Add(doc); }, cts.Token); }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { if (!cts.IsCancellationRequested) Console.WriteLine("rtsp: " + ex.Message); }
            });
            var tLive = System.Threading.Tasks.Task.Run(() =>
            {
                using LiveStream live = client.OpenLive(EdgeTrack.Scene);
                using var stop = cts.Token.Register(live.Dispose);
                try
                {
                    for (ErsRecord? r; !cts.IsCancellationRequested && (r = live.Next()) != null;)
                        if (!r.IsHeartbeat) lock (json) json.Add((r.Micros, Encoding.UTF8.GetString(r.Data)));
                }
                catch (Exception) when (cts.IsCancellationRequested) { }
            });
            System.Threading.Tasks.Task.WaitAll(tRtsp, tLive);
            Console.WriteLine($"captured {onvif.Count} ONVIF documents and {json.Count} JSON scene frames in {seconds} s");
            Console.WriteLine("ONVIF documents with a Transformation element: " + onvif.Count(d => d.Contains("Transformation")));

            // ONVIF objects: (time, id) -> box text and raw element.
            var onvifBoxes = new List<(DateTime T, string Id, double L, double Tp, double R, double B)>();
            foreach (string doc in onvif)
            {
                var x = System.Xml.Linq.XDocument.Parse(doc);
                foreach (var frame in x.Descendants().Where(e => e.Name.LocalName == "Frame"))
                {
                    DateTime t = DateTime.Parse((string)frame.Attribute("UtcTime")!, null, System.Globalization.DateTimeStyles.AdjustToUniversal);
                    foreach (var obj in frame.Elements().Where(e => e.Name.LocalName == "Object"))
                    {
                        var bb = obj.Descendants().FirstOrDefault(e => e.Name.LocalName == "BoundingBox");
                        if (bb == null) continue;
                        double A(string n) => double.Parse((string)bb.Attribute(n)!, System.Globalization.CultureInfo.InvariantCulture);
                        onvifBoxes.Add((t, (string)obj.Attribute("ObjectId")!, A("left"), A("top"), A("right"), A("bottom")));
                    }
                }
            }

            string? sample = onvif.FirstOrDefault(d => d.Contains("BoundingBox"));
            if (sample != null) Console.WriteLine("first ONVIF document with an object:\n" + (sample.Length > 1500 ? sample.Substring(0, 1500) + " ..." : sample));

            int shown = 0;
            foreach ((long micros, string doc) in json)
            {
                var root = (Dictionary<string, object?>)MiniJson.Parse(doc)!;
                var frame = MiniJson.GetObject(root, "frame");
                if (frame == null) continue;
                DateTime t = EdgeTime.ToUtc(micros);
                foreach (object? o in MiniJson.GetArray(frame, "observations") ?? new List<object?>())
                {
                    if (!(o is Dictionary<string, object?> ob) || MiniJson.GetObject(ob, "bounding_box") is not Dictionary<string, object?> b) continue;
                    string id = MiniJson.GetString(ob, "track_id") ?? "?";
                    var match = onvifBoxes.Where(v => v.Id == id).OrderBy(v => Math.Abs((v.T - t).TotalMilliseconds)).FirstOrDefault();
                    if (match.Id == null || Math.Abs((match.T - t).TotalMilliseconds) > 150) continue;
                    Console.WriteLine($"object {id} at {t:HH:mm:ss.fff} (ONVIF frame {(match.T - t).TotalMilliseconds:+0;-0} ms)");
                    Console.WriteLine($"  JSON  (0..1, y down): left {MiniJson.GetNumber(b, "left"):0.000} top {MiniJson.GetNumber(b, "top"):0.000} right {MiniJson.GetNumber(b, "right"):0.000} bottom {MiniJson.GetNumber(b, "bottom"):0.000}");
                    Console.WriteLine($"  ONVIF from camera  : left {match.L:0.000} top {match.Tp:0.000} right {match.R:0.000} bottom {match.B:0.000}");
                    if (++shown >= 6) return;
                }
            }

            if (shown == 0) Console.WriteLine("no object seen in both streams at the same moment; run again while something moves in view");
        }

        /// <summary>NAL unit types in an Annex-B access unit, e.g. "VPS SPS PPS IDR x3".</summary>
        /// <summary>
        /// Watches the live video and scene metadata together. For each second prints how far behind capture each one
        /// arrives (median and worst), the longest gap between video frames, and whether the camera was recording.
        /// </summary>
        private static void Latency(EdgeRecAxisClient client, int seconds)
        {
            EdgeStatus first = client.GetStatus();
            long offset = 0; // camera clock - local clock, from the smallest round trip of a few tries
            long best = long.MaxValue;
            for (int i = 0; i < 5; i++)
            {
                long t0 = EdgeTime.ToMicros(DateTime.UtcNow);
                EdgeStatus st = client.GetStatus();
                long t1 = EdgeTime.ToMicros(DateTime.UtcNow);
                if (t1 - t0 < best)
                {
                    best = t1 - t0;
                    offset = st.NowMicros - (t0 + t1) / 2;
                }
            }

            Console.WriteLine($"EdgeRec Axis {first.Version}; camera clock - local = {offset / 1000} ms (+/- {best / 2000} ms)");
            var samples = new System.Collections.Concurrent.ConcurrentQueue<(EdgeTrack Track, long Arrival, long Ts, int Size, bool Key)>();
            var stop = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(seconds + 2));
            void Reader(EdgeTrack track)
            {
                using LiveStream live = client.OpenLive(track);
                while (!stop.IsCancellationRequested)
                {
                    ErsRecord? r = live.Next();
                    if (r == null) break;
                    if (r.IsHeartbeat) continue;
                    samples.Enqueue((track, EdgeTime.ToMicros(DateTime.UtcNow) + offset, r.Micros, r.Data.Length, r.IsKey));
                }
            }

            var threads = new[] { EdgeTrack.Video, EdgeTrack.Scene }
                .Select(t => new System.Threading.Thread(() => Reader(t)) { IsBackground = true }).ToArray();
            foreach (var t in threads) t.Start();
            var recording = new Dictionary<long, bool>();
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(seconds))
            {
                System.Threading.Thread.Sleep(500);
                try
                {
                    recording[(EdgeTime.ToMicros(DateTime.UtcNow) + offset) / 1_000_000] = client.GetStatus().Recording;
                }
                catch (Exception)
                {
                    // the status poll is only a hint
                }
            }

            stop.Cancel();
            var all = samples.ToArray();
            var video = all.Where(x => x.Track == EdgeTrack.Video).ToArray();
            var scene = all.Where(x => x.Track == EdgeTrack.Scene).ToArray();
            static long Pct(IEnumerable<long> v, double p)
            {
                long[] a = v.OrderBy(x => x).ToArray();
                return a.Length == 0 ? 0 : a[Math.Min(a.Length - 1, (int)(p * a.Length))];
            }

            Console.WriteLine("second   rec  video lag med/max ms  gap max ms  frames   scene lag med/max ms  docs");
            long startSec = video.Length > 0 ? video.Min(x => x.Arrival) / 1_000_000 : 0;
            for (long sec = startSec; sec < startSec + seconds; sec++)
            {
                var v = video.Where(x => x.Arrival / 1_000_000 == sec).ToArray();
                var m = scene.Where(x => x.Arrival / 1_000_000 == sec).ToArray();
                if (v.Length == 0 && m.Length == 0) continue;
                long gap = 0;
                var before = video.Where(x => x.Arrival < sec * 1_000_000).Select(x => x.Arrival).DefaultIfEmpty(0).Max();
                long prev = before;
                foreach (var x in v)
                {
                    if (prev > 0) gap = Math.Max(gap, x.Arrival - prev);
                    prev = x.Arrival;
                }

                string rec = recording.TryGetValue(sec, out bool on) ? (on ? "yes" : "no ") : " ? ";
                Console.WriteLine($"{EdgeTime.ToUtc(sec * 1_000_000):HH:mm:ss}  {rec}  {Pct(v.Select(x => x.Arrival - x.Ts), 0.5) / 1000,7}/{(v.Length == 0 ? 0 : v.Max(x => x.Arrival - x.Ts)) / 1000,-7}      {gap / 1000,7}  {v.Length,6}   {Pct(m.Select(x => x.Arrival - x.Ts), 0.5) / 1000,9}/{(m.Length == 0 ? 0 : m.Max(x => x.Arrival - x.Ts)) / 1000,-7}  {m.Length,5}");
            }

            void Summary(string name, (EdgeTrack Track, long Arrival, long Ts, int Size, bool Key)[] xs)
            {
                if (xs.Length == 0)
                {
                    Console.WriteLine($"{name}: nothing arrived");
                    return;
                }

                var lag = xs.Select(x => x.Arrival - x.Ts).ToArray();
                Console.WriteLine($"{name}: {xs.Length} records, lag median {Pct(lag, 0.5) / 1000} ms, p95 {Pct(lag, 0.95) / 1000} ms, max {lag.Max() / 1000} ms");
            }

            Summary("video", video);
            Summary("scene", scene);
            var gaps = video.Zip(video.Skip(1), (a, b) => b.Arrival - a.Arrival).ToArray();
            if (gaps.Length > 0)
                Console.WriteLine($"video arrival gaps: median {Pct(gaps, 0.5) / 1000} ms, p99 {Pct(gaps, 0.99) / 1000} ms, max {gaps.Max() / 1000} ms; gaps over 250 ms: {gaps.Count(g => g > 250_000)}");
        }

        /// <summary>
        /// Plays recorded video the way the driver's playback manager does (move, then read a group and look up the
        /// next and previous ones) and reports how long each group takes to fetch against how long it plays.
        /// </summary>
        private static void Playback(EdgeRecAxisClient client, int seconds, DateTime? at)
        {
            var nav = new RecordingNavigator(client, EdgeTrack.Video);
            long start;
            if (at.HasValue)
            {
                start = EdgeTime.ToMicros(at.Value);
            }
            else
            {
                long now = client.GetStatus().NowMicros;
                IReadOnlyList<TimeRange> ranges = client.GetRanges(EdgeTrack.Video, now - 3_600_000_000L * 6, now, 1500);
                TimeRange? last = ranges.LastOrDefault();
                if (last == null)
                {
                    Console.WriteLine("no video in the last 6 h");
                    return;
                }

                start = last.StartMicros;
            }

            var sw = Stopwatch.StartNew();
            Gop? g = nav.AtOrAfter(start);
            Console.WriteLine($"first group found in {sw.ElapsedMilliseconds} ms");
            long played = 0, fetchTotal = 0, bytes = 0;
            int groups = 0, slow = 0;
            Console.WriteLine("group start (local)      frames  KB      plays ms  fetch ms");
            while (g != null && played < seconds * 1_000_000L)
            {
                sw.Restart();
                Gop? next = nav.After(g.StartMicros);
                nav.Before(g.StartMicros);
                long fetch = sw.ElapsedMilliseconds;
                long dur = (next != null && next.StartMicros - g.EndMicros < 1_000_000 ? next.StartMicros : g.EndMicros + 66_000) - g.StartMicros;
                int size = g.Frames.Sum(f => f.Data.Length);
                Console.WriteLine($"{EdgeTime.ToUtc(g.StartMicros).ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}  {g.Frames.Count,6}  {size / 1024,6}  {dur / 1000,8}  {fetch,8}");
                played += dur;
                fetchTotal += fetch;
                bytes += size;
                groups++;
                if (fetch * 1000 > dur) slow++;
                g = next;
            }

            Console.WriteLine($"{groups} groups, {played / 1e6:F1} s of video, {bytes / 1048576.0:F1} MB, fetched in {fetchTotal / 1000.0:F1} s " +
                $"({(fetchTotal == 0 ? 0 : played / 1000.0 / fetchTotal):F1}x real time); groups slower than real time: {slow}");
        }

        private static string NalSummary(byte[] au, bool h265)
        {
            var names = new List<string>();
            for (int i = 0; i + 3 < au.Length; i++)
            {
                if (au[i] != 0 || au[i + 1] != 0 || au[i + 2] != 1) continue;
                int t = h265 ? (au[i + 3] >> 1) & 0x3f : au[i + 3] & 0x1f;
                names.Add(h265
                    ? t switch { 32 => "VPS", 33 => "SPS", 34 => "PPS", 39 => "SEI", 40 => "SEI", 19 => "IDR", 20 => "IDR", 21 => "CRA", 1 => "slice", 0 => "slice", _ => "t" + t }
                    : t switch { 7 => "SPS", 8 => "PPS", 6 => "SEI", 5 => "IDR", 1 => "slice", _ => "t" + t });
                i += 3;
            }

            return string.Join(" ", names.GroupBy(n => n).Select(g => g.Count() > 1 ? $"{g.Key} x{g.Count()}" : g.Key));
        }

        private static string Fmt(long micros) => EdgeTime.ToUtc(micros).ToString("yyyy-MM-dd HH:mm:ss.fff") + "Z";

        private static void Section(string name)
        {
            Console.WriteLine();
            Console.WriteLine("== " + name);
        }

        private static void Check(bool ok, string what)
        {
            Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what);
            if (!ok) _failures++;
        }
    }
}
