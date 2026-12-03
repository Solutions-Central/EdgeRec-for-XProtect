using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using EdgeRec.Shared;
using EdgeRecBosch.Client;
using VideoOS.Platform.DriverFramework.Data;
using VideoOS.Platform.DriverFramework.Managers;
using VideoOS.Platform.DriverFramework.Utilities;
using XpMetadata.Reading;
using XpMetadata.Translation;

namespace EdgeRecBoschDriver
{
    /// <summary>
    /// Plays the camera's SD card recording. Each XProtect playback session gets its own replay stream on the camera
    /// (ReplayCursor): reading on is just reading the stream, other moves seek it. A read returns one group of pictures
    /// (keyframe and its frames), or one metadata document.
    /// </summary>
    public class EdgeRecBoschPlaybackManager : PlaybackManager
    {
        /// <summary>XProtect can ask for sequences over months; the camera's search is asked for at most this much each side.</summary>
        private static readonly TimeSpan MaxSearchSpan = TimeSpan.FromDays(2);

        /// <summary>A file named "trace.on" next to the driver logs every playback call XProtect makes.</summary>
        private static readonly bool TraceOn =
            File.Exists(Path.Combine(Path.GetDirectoryName(typeof(EdgeRecBoschPlaybackManager).Assembly.Location) ?? ".", "trace.on"));

        private readonly object _lock = new object();
        private readonly Dictionary<Guid, Session> _sessions = new Dictionary<Guid, Session>();

        /// <summary>Keeps the analytics boxes from showing before the video they belong to (see VideoProgress).</summary>
        private readonly VideoProgress _progress = new VideoProgress();

        public EdgeRecBoschPlaybackManager(EdgeRecBoschContainer container)
            : base(container)
        {
            MaxParallelDevices = 4;
        }

        private new EdgeRecBoschContainer Container => (EdgeRecBoschContainer)base.Container;

        public override Guid Create(string deviceId)
        {
            var device = new Guid(deviceId);
            bool metadata;
            if (device == Ids.Camera) metadata = false;
            else if (device == Ids.Metadata) metadata = true;
            else throw new NotSupportedException("no playback for device " + deviceId);

            // XProtect starts playback sessions often; one ready on the camera saves seconds on the first picture.
            BoschCamera camera = Container.ConnectionManager.Camera;
            camera.PrewarmReplay(metadata);
            var session = new Session
            {
                Cursor = new ReplayCursor(camera, metadata),
                Translator = metadata ? new CameraTranslator(new OnvifSceneReader()) : null,
            };
            Guid id = Guid.NewGuid();
            lock (_lock) _sessions[id] = session;
            Toolbox.Log.LogError(nameof(EdgeRecBoschPlaybackManager), "playback session {0} opened for {1} (not an error)", id, metadata ? "metadata" : "video");
            return id;
        }

        public override void Destroy(Guid playbackId)
        {
            Session s;
            lock (_lock)
            {
                if (!_sessions.TryGetValue(playbackId, out s)) return;
                _sessions.Remove(playbackId);
            }

            s.Cursor.Dispose();
            Trace(playbackId, "Destroy after " + s.Cursor.Seeks + " seeks");
        }

        public override ICollection<SequenceEntry> GetSequences(Guid playbackId, SequenceType sequenceType, DateTime dateTime,
            TimeSpan maxTimeBefore, int maxCountBefore, TimeSpan maxTimeAfter, int maxCountAfter)
        {
            Get(playbackId);
            var result = new List<SequenceEntry>();

            // Recording sequences come from the camera's recording history. Motion (people and vehicles) comes later.
            if (sequenceType == SequenceType.Recording)
            {
                DateTime t = dateTime.ToUniversalTime();
                DateTime from = t - (maxTimeBefore < MaxSearchSpan ? maxTimeBefore : MaxSearchSpan);
                DateTime to = t + (maxTimeAfter < MaxSearchSpan ? maxTimeAfter : MaxSearchSpan);
                IReadOnlyList<TimeRange> ranges = Container.ConnectionManager.Camera.GetRanges(from, to);
                TimeRange containing = ranges.FirstOrDefault(r => r.StartUtc <= t && t <= r.EndUtc);
                if (containing != null) result.Add(Entry(containing));
                result.AddRange(ranges.Where(r => r.EndUtc < t).OrderByDescending(r => r.StartUtc).Take(Math.Max(0, maxCountBefore)).Select(Entry));
                result.AddRange(ranges.Where(r => r.StartUtc > t).OrderBy(r => r.StartUtc).Take(Math.Max(0, maxCountAfter)).Select(Entry));
            }

            Trace(playbackId, $"GetSequences {sequenceType} at {T(dateTime)} -{maxTimeBefore}/{maxCountBefore} +{maxTimeAfter}/{maxCountAfter} -> {result.Count}");
            return result;
        }

        public override bool MoveTo(Guid playbackId, DateTime dateTime, MoveCriteria moveCriteria)
        {
            Session s = Get(playbackId);
            DateTime t = dateTime.ToUniversalTime();
            var sw = Stopwatch.StartNew();
            bool video = s.Translator == null;
            TimeSpan waited = TimeSpan.Zero;
            if (video) _progress.Seeking(t);
            else waited = _progress.WaitForVideo(t);
            FrameGroup g;
            try
            {
                g = Move(s, t, moveCriteria);
            }
            catch (Exception)
            {
                if (video) _progress.Settled();
                throw;
            }

            if (g == null && video) _progress.Settled();
            Trace(playbackId, $"MoveTo {moveCriteria} {T(dateTime)} -> {g?.ToString() ?? "none"} ({sw.ElapsedMilliseconds} ms, seeks {s.Cursor.Seeks}" +
                              (waited > TimeSpan.Zero ? ", boxes waited " + (int)waited.TotalMilliseconds + " ms for the video" : string.Empty) +
                              (s.Cursor.LastError == null ? string.Empty : "; " + s.Cursor.LastError) + ")");
            s.Current = g;
            return g != null;
        }

        private static FrameGroup Move(Session s, DateTime t, MoveCriteria moveCriteria)
        {
            FrameGroup g;
            switch (moveCriteria)
            {
                case MoveCriteria.After:
                    g = s.Cursor.After(t);
                    break;
                case MoveCriteria.AtOrAfter:
                    g = s.Cursor.AtOrAfter(t);
                    break;
                case MoveCriteria.Before:
                    g = s.Cursor.Before(t);
                    break;
                default:
                    g = s.Cursor.AtOrBefore(t);
                    break;
            }

            return g;
        }

        public override bool Navigate(Guid playbackId, NavigateCriteria navigateCriteria)
        {
            Session s = Get(playbackId);
            var sw = Stopwatch.StartNew();
            FrameGroup current = s.Current;
            FrameGroup g = null;
            int sequenceDelta = 0;
            BoschCamera camera = Container.ConnectionManager.Camera;
            RecordingInfo rec = Container.ConnectionManager.Recording;
            switch (navigateCriteria)
            {
                case NavigateCriteria.First:
                    if (rec?.EarliestUtc != null) g = s.Cursor.AtOrAfter(rec.EarliestUtc.Value);
                    break;
                case NavigateCriteria.Last:
                    g = s.Cursor.AtOrBefore(camera.LatestRecordedUtc() ?? rec?.LatestUtc ?? DateTime.UtcNow);
                    break;
                case NavigateCriteria.Next:
                    if (current != null) g = s.Cursor.After(current.StartUtc);
                    break;
                case NavigateCriteria.Previous:
                    if (current != null) g = s.Cursor.Before(current.StartUtc);
                    break;
                case NavigateCriteria.NextSequence:
                    if (current != null)
                    {
                        TimeRange r = camera.GetRanges(current.EndUtc, current.EndUtc + MaxSearchSpan).FirstOrDefault(x => x.StartUtc > current.EndUtc);
                        if (r != null) g = s.Cursor.AtOrAfter(r.StartUtc);
                        sequenceDelta = 1;
                    }

                    break;
                case NavigateCriteria.PreviousSequence:
                    if (current != null)
                    {
                        TimeRange r = camera.GetRanges(current.StartUtc - MaxSearchSpan, current.StartUtc).LastOrDefault(x => x.EndUtc < current.StartUtc);
                        if (r != null) g = s.Cursor.AtOrAfter(r.StartUtc);
                        sequenceDelta = -1;
                    }

                    break;
            }

            Trace(playbackId, $"Navigate {navigateCriteria} from {current?.ToString() ?? "none"} -> {g?.ToString() ?? "none"} ({sw.ElapsedMilliseconds} ms)");
            if (g == null) return false;
            s.Current = g;
            s.SequenceNumber += sequenceDelta;
            return true;
        }

        public override PlaybackReadResponse ReadData(Guid playbackId)
        {
            Session s = Get(playbackId);
            FrameGroup g = s.Current;
            if (g == null) return null;
            var frames = new List<PlaybackFrame>(g.Frames.Count);
            int n = 0;
            foreach (MediaFrame f in g.Frames)
            {
                if (s.Translator == null)
                {
                    frames.Add(new PlaybackFrame
                    {
                        Data = f.Data,
                        AnyMotion = true,
                        Header = new VideoHeader
                        {
                            CodecType = Codecs.ToXProtect(f.Codec),
                            Length = (ulong)f.Data.Length,
                            SequenceNumber = n++,
                            SyncFrame = f.IsKey,
                            TimestampFrame = f.Utc,
                            TimestampSync = g.StartUtc,
                        },
                    });
                }
                else
                {
                    TranslatedPacket packet = s.Translator.Translate(f.Text).FirstOrDefault();
                    if (packet == null) continue;
                    byte[] xml = Encoding.UTF8.GetBytes(ObjectFilter.Filter(packet.Xml, Container.ConnectionManager.LastCamera?.Snapshot?.RecordingMode));
                    frames.Add(new PlaybackFrame
                    {
                        Data = xml,
                        AnyMotion = true,
                        Header = new MetadataHeader { Length = (ulong)xml.Length, SequenceNumber = n++, Timestamp = f.Utc },
                    });
                }
            }

            if (frames.Count == 0)
            {
                if (s.Translator == null) _progress.Settled();
                Trace(playbackId, $"ReadData {g} -> no frames");
                return null;
            }

            if (s.Translator == null) _progress.Shown(g.StartUtc, g.EndUtc);

            var response = new PlaybackReadResponse
            {
                SequenceNumber = s.SequenceNumber,
                Next = s.Cursor.NextStartUtc ?? g.EndUtc.AddMilliseconds(1),
                Previous = g.StartUtc.AddMilliseconds(-1),
                Frames = frames.ToArray(),
            };
            Trace(playbackId, $"ReadData {g} -> {frames.Count} frames, next {T(response.Next)}");
            return response;
        }

        private static void Trace(Guid playbackId, string what)
        {
            if (TraceOn) Toolbox.Log.LogError(nameof(EdgeRecBoschPlaybackManager), "trace " + playbackId.ToString().Substring(0, 8) + " " + what.Replace("{", "(").Replace("}", ")"));
        }

        private static string T(DateTime d) => d.ToLocalTime().ToString("HH:mm:ss.fff") + (d.Kind == DateTimeKind.Utc ? string.Empty : "(" + d.Kind + ")");

        private static SequenceEntry Entry(TimeRange r) => new SequenceEntry(r.StartUtc, r.EndUtc);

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
            public ReplayCursor Cursor { get; set; }

            public CameraTranslator Translator { get; set; }

            public FrameGroup Current { get; set; }

            public int SequenceNumber { get; set; }
        }
    }
}
