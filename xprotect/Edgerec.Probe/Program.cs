using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text;
using Edgerec.Client;
using XpMetadata.Reading;
using XpMetadata.Translation;

namespace Edgerec.Probe
{
    internal static class Program
    {
        private static int _failures;

        private static int Main(string[] args)
        {
            if (args.Length < 1)
            {
                Console.Error.WriteLine("usage: Edgerec.Probe <camera-ip>   (login as user:password on stdin)");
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
            using var client = new EdgerecClient(new Uri("http://" + args[0] + "/"), credential);

            Section("status");
            EdgeStatus status = client.GetStatus();
            EdgeDevice device = client.GetDevice();
            Console.WriteLine($"edgerec {status.Version}, {status.Width}x{status.Height} @ {status.Fps} fps, storage open {status.StorageOpen}");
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

        private static void Navigation(EdgerecClient client)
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

        private static void LiveVideo(EdgerecClient client)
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

        private static void Metadata(EdgerecClient client)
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

        /// <summary>NAL unit types in an Annex-B access unit, e.g. "VPS SPS PPS IDR x3".</summary>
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
