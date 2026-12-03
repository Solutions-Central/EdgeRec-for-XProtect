using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using EdgeRec.Shared;
using EdgeRecAxis.Client;
using VideoOS.Platform.DriverFramework.Data;
using VideoOS.Platform.DriverFramework.Managers;
using VideoOS.Platform.DriverFramework.Utilities;
using XpMetadata.Reading;
using XpMetadata.Translation;

namespace EdgeRecAxisDriver
{
    /// <summary>
    /// Plays recordings straight off the camera's SD card. The cursor is a group of pictures (keyframe + its frames);
    /// each read returns the whole group. For metadata each message is its own group.
    /// </summary>
    public class EdgeRecAxisPlaybackManager : PlaybackManager
    {
        private readonly object _lock = new object();
        private readonly Dictionary<Guid, Session> _sessions = new Dictionary<Guid, Session>();
        private readonly HashSet<SequenceType> _sequenceTypesSeen = new HashSet<SequenceType>();

        /// <summary>Keeps the analytics boxes from showing before the video they belong to (see VideoProgress).</summary>
        private readonly VideoProgress _progress = new VideoProgress();

        /// <summary>A file named "trace.on" next to the driver logs every playback call XProtect makes.</summary>
        private static readonly bool TraceOn =
            File.Exists(Path.Combine(Path.GetDirectoryName(typeof(EdgeRecAxisPlaybackManager).Assembly.Location) ?? ".", "trace.on"));

        public EdgeRecAxisPlaybackManager(EdgeRecAxisContainer container)
            : base(container)
        {
            MaxParallelDevices = 4;
        }

        private new EdgeRecAxisContainer Container => (EdgeRecAxisContainer)base.Container;

        public override Guid Create(string deviceId)
        {
            var device = new Guid(deviceId);
            EdgeTrack track;
            if (device == Ids.Camera) track = EdgeTrack.Video;
            else if (device == Ids.Metadata) track = EdgeTrack.Scene;
            else throw new NotSupportedException("no playback for device " + deviceId);

            var session = new Session
            {
                Navigator = new RecordingNavigator(Container.ConnectionManager.Client, track),
                Translator = track == EdgeTrack.Scene ? new CameraTranslator(new AxisSceneJsonReader()) : null,
            };
            Guid id = Guid.NewGuid();
            lock (_lock) _sessions[id] = session;
            if (TraceOn) Trace(id, "Create " + EdgeTracks.Name(track));
            else Toolbox.Log.LogError(nameof(EdgeRecAxisPlaybackManager), "playback session {0} opened for {1} (not an error)", id, EdgeTracks.Name(track));
            return id;
        }

        public override void Destroy(Guid playbackId)
        {
            lock (_lock) _sessions.Remove(playbackId);
            Trace(playbackId, "Destroy");
        }

        public override ICollection<SequenceEntry> GetSequences(Guid playbackId, SequenceType sequenceType, DateTime dateTime,
            TimeSpan maxTimeBefore, int maxCountBefore, TimeSpan maxTimeAfter, int maxCountAfter)
        {
            Session s = Get(playbackId);
            long t = EdgeTime.ToMicros(dateTime);
            long from = EdgeTime.Minus(t, maxTimeBefore), to = EdgeTime.Plus(t, maxTimeAfter);
            lock (_lock)
            {
                if (_sequenceTypesSeen.Add(sequenceType))
                    Toolbox.Log.LogError(nameof(EdgeRecAxisPlaybackManager), "XProtect asked for {0} sequences (first time; not an error)", sequenceType);
            }

            // Motion = when the camera's analytics saw people or vehicles (the server's own motion detection is off).
            IReadOnlyList<TimeRange> ranges = sequenceType == SequenceType.Motion && s.Navigator.Track == EdgeTrack.Video
                ? Container.ConnectionManager.Client.GetActivity(from, to)
                : Container.ConnectionManager.Client.GetRanges(s.Navigator.Track, from, to, s.Navigator.Track == EdgeTrack.Video ? 1500 : 3000);

            var result = new List<SequenceEntry>();
            TimeRange containing = ranges.FirstOrDefault(r => r.StartMicros <= t && t <= r.EndMicros);
            if (containing != null) result.Add(Entry(containing));
            result.AddRange(ranges.Where(r => r.EndMicros < t).OrderByDescending(r => r.StartMicros).Take(Math.Max(0, maxCountBefore)).Select(Entry));
            result.AddRange(ranges.Where(r => r.StartMicros > t).OrderBy(r => r.StartMicros).Take(Math.Max(0, maxCountAfter)).Select(Entry));
            Trace(playbackId, $"GetSequences {sequenceType} at {T(dateTime)} -{maxTimeBefore}/{maxCountBefore} +{maxTimeAfter}/{maxCountAfter} -> {result.Count}");
            return result;
        }

        public override bool MoveTo(Guid playbackId, DateTime dateTime, MoveCriteria moveCriteria)
        {
            Session s = Get(playbackId);
            var sw = Stopwatch.StartNew();
            bool video = s.Translator == null;
            TimeSpan waited = TimeSpan.Zero;
            if (video) _progress.Seeking(dateTime);
            else waited = _progress.WaitForVideo(dateTime);

            // XProtect keeps times in whole milliseconds; the camera's frame times have microseconds. A request for
            // time T means the millisecond T, so a group starting at T.123456 is "at" T. Without this, "after the
            // group I just read" (sent as its keyframe time, cut to the millisecond) found the same group again,
            // and forward playback stalled at every group boundary.
            long t = EdgeTime.ToMicros(dateTime);
            long msStart = t - (((t % 1000) + 1000) % 1000);
            long msEnd = msStart + 999;
            Gop g;
            switch (moveCriteria)
            {
                case MoveCriteria.After:
                    g = s.Navigator.After(msEnd);
                    break;
                case MoveCriteria.AtOrAfter:
                    g = s.Navigator.AtOrBefore(msEnd);
                    if (g == null || g.EndMicros < msStart) g = s.Navigator.After(msEnd);
                    break;
                case MoveCriteria.Before:
                    g = s.Navigator.Before(msStart);
                    break;
                default:
                    g = s.Navigator.AtOrBefore(msEnd);
                    break;
            }

            Trace(playbackId, $"MoveTo {moveCriteria} {T(dateTime)} -> {G(g)} ({sw.ElapsedMilliseconds} ms{(waited > TimeSpan.Zero ? ", boxes waited " + (int)waited.TotalMilliseconds + " ms for the video" : string.Empty)})");
            if (g == null)
            {
                if (video) _progress.Settled();
                return false;
            }

            s.Current = g;
            return true;
        }

        public override bool Navigate(Guid playbackId, NavigateCriteria navigateCriteria)
        {
            Session s = Get(playbackId);
            var sw = Stopwatch.StartNew();
            Gop current = s.Current;
            Gop g = null;
            int sequenceDelta = 0;
            switch (navigateCriteria)
            {
                case NavigateCriteria.First:
                    g = s.Navigator.First();
                    break;
                case NavigateCriteria.Last:
                    g = s.Navigator.Last();
                    break;
                case NavigateCriteria.Next:
                    if (current != null) g = s.Navigator.After(current.StartMicros);
                    break;
                case NavigateCriteria.Previous:
                    if (current != null) g = s.Navigator.Before(current.StartMicros);
                    break;
                case NavigateCriteria.NextSequence:
                    if (current != null)
                    {
                        TimeRange r = s.Navigator.NextRange(current.EndMicros);
                        if (r != null) g = s.Navigator.AtOrAfter(r.StartMicros);
                        sequenceDelta = 1;
                    }

                    break;
                case NavigateCriteria.PreviousSequence:
                    if (current != null)
                    {
                        TimeRange r = s.Navigator.PreviousRange(current.StartMicros);
                        if (r != null) g = s.Navigator.AtOrAfter(r.StartMicros);
                        sequenceDelta = -1;
                    }

                    break;
            }

            Trace(playbackId, $"Navigate {navigateCriteria} from {G(current)} -> {G(g)} ({sw.ElapsedMilliseconds} ms)");
            if (g == null) return false;
            s.Current = g;
            s.SequenceNumber += sequenceDelta;
            return true;
        }

        public override PlaybackReadResponse ReadData(Guid playbackId)
        {
            Session s = Get(playbackId);
            Gop g = s.Current;
            if (g == null) return null;
            var sw = Stopwatch.StartNew();
            bool video = s.Translator == null;
            try
            {
                var frames = new List<PlaybackFrame>(g.Frames.Count);
                int n = 0;
                foreach (ErsRecord r in g.Frames)
                {
                    if (s.Translator == null)
                    {
                        frames.Add(new PlaybackFrame
                        {
                            Data = r.Data,
                            AnyMotion = true,
                            Header = new VideoHeader
                            {
                                CodecType = Codecs.ToXProtect(g.Codec),
                                Length = (ulong)r.Data.Length,
                                SequenceNumber = n++,
                                SyncFrame = r.IsKey,
                                TimestampFrame = EdgeTime.ToUtc(r.Micros),
                                TimestampSync = EdgeTime.ToUtc(g.StartMicros),
                            },
                        });
                    }
                    else
                    {
                        TranslatedPacket packet = s.Translator.Translate(Encoding.UTF8.GetString(r.Data)).FirstOrDefault();
                        if (packet == null) continue;
                        byte[] xml = Encoding.UTF8.GetBytes(ObjectFilter.Filter(packet.Xml, Container.ConnectionManager.RecordingMode));
                        frames.Add(new PlaybackFrame
                        {
                            Data = xml,
                            AnyMotion = true,
                            Header = new MetadataHeader { Length = (ulong)xml.Length, SequenceNumber = n++, Timestamp = EdgeTime.ToUtc(r.Micros) },
                        });
                    }
                }

                if (frames.Count == 0)
                {
                    if (video) _progress.Settled();
                    Trace(playbackId, $"ReadData {G(g)} -> no frames");
                    return null;
                }

                if (video) _progress.Shown(EdgeTime.ToUtc(g.StartMicros), EdgeTime.ToUtc(g.EndMicros));

                Gop next = s.Navigator.After(g.StartMicros);
                Gop previous = s.Navigator.Before(g.StartMicros);
                var response = new PlaybackReadResponse
                {
                    SequenceNumber = s.SequenceNumber,
                    Next = EdgeTime.ToUtc(next?.StartMicros ?? g.EndMicros + 1000),
                    Previous = EdgeTime.ToUtc(previous?.StartMicros ?? g.StartMicros - 1000),
                    Frames = frames.ToArray(),
                };
                Trace(playbackId, $"ReadData {G(g)} -> {frames.Count} frames, next {T(response.Next)}, previous {T(response.Previous)} ({sw.ElapsedMilliseconds} ms)");
                return response;
            }
            catch (Exception ex)
            {
                if (video) _progress.Settled();
                Toolbox.Log.LogError(nameof(EdgeRecAxisPlaybackManager), "ReadData at {0}: {1}", EdgeTime.ToUtc(g.StartMicros).ToString("o"), ex.Message);
                throw;
            }
        }

        private static void Trace(Guid playbackId, string what)
        {
            if (TraceOn) Toolbox.Log.LogError(nameof(EdgeRecAxisPlaybackManager), "trace " + playbackId.ToString().Substring(0, 8) + " " + what.Replace("{", "(").Replace("}", ")"));
        }

        private static string T(long micros) => EdgeTime.ToUtc(micros).ToLocalTime().ToString("HH:mm:ss.fff");

        private static string T(DateTime d) => d.ToLocalTime().ToString("HH:mm:ss.fff") + (d.Kind == DateTimeKind.Utc ? string.Empty : "(" + d.Kind + ")");

        private static string G(Gop g) => g == null ? "none" : T(g.StartMicros) + ".." + T(g.EndMicros) + "/" + g.Frames.Count;

        private static SequenceEntry Entry(TimeRange r) => new SequenceEntry(EdgeTime.ToUtc(r.StartMicros), EdgeTime.ToUtc(r.EndMicros));

        private Session Get(Guid playbackId)
        {
            lock (_lock)
            {
                if (_sessions.TryGetValue(playbackId, out Session s)) return s;
            }

            throw new KeyNotFoundException("unknown playback session " + playbackId);
        }

        private sealed class Session
        {
            public RecordingNavigator Navigator { get; set; }

            public CameraTranslator Translator { get; set; }

            public Gop Current { get; set; }

            public int SequenceNumber { get; set; }
        }
    }
}
