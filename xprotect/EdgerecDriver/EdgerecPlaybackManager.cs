using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Edgerec.Client;
using VideoOS.Platform.DriverFramework.Data;
using VideoOS.Platform.DriverFramework.Managers;
using VideoOS.Platform.DriverFramework.Utilities;
using XpMetadata.Reading;
using XpMetadata.Translation;

namespace EdgerecDriver
{
    /// <summary>
    /// Plays recordings straight off the camera's SD card. The cursor is a group of pictures (keyframe + its frames);
    /// each read returns the whole group. For metadata each message is its own group.
    /// </summary>
    public class EdgerecPlaybackManager : PlaybackManager
    {
        private readonly object _lock = new object();
        private readonly Dictionary<Guid, Session> _sessions = new Dictionary<Guid, Session>();
        private readonly HashSet<SequenceType> _sequenceTypesSeen = new HashSet<SequenceType>();

        public EdgerecPlaybackManager(EdgerecContainer container)
            : base(container)
        {
            MaxParallelDevices = 4;
        }

        private new EdgerecContainer Container => (EdgerecContainer)base.Container;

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
            Toolbox.Log.LogError(nameof(EdgerecPlaybackManager), "playback session {0} opened for {1} (not an error)", id, EdgeTracks.Name(track));
            return id;
        }

        public override void Destroy(Guid playbackId)
        {
            lock (_lock) _sessions.Remove(playbackId);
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
                    Toolbox.Log.LogError(nameof(EdgerecPlaybackManager), "XProtect asked for {0} sequences (first time; not an error)", sequenceType);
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
            return result;
        }

        public override bool MoveTo(Guid playbackId, DateTime dateTime, MoveCriteria moveCriteria)
        {
            Session s = Get(playbackId);
            long t = EdgeTime.ToMicros(dateTime);
            Gop g;
            switch (moveCriteria)
            {
                case MoveCriteria.After:
                    g = s.Navigator.After(t);
                    break;
                case MoveCriteria.AtOrAfter:
                    g = s.Navigator.AtOrAfter(t);
                    break;
                case MoveCriteria.Before:
                    g = s.Navigator.Before(t);
                    break;
                default:
                    g = s.Navigator.AtOrBefore(t);
                    break;
            }

            if (g == null) return false;
            s.Current = g;
            return true;
        }

        public override bool Navigate(Guid playbackId, NavigateCriteria navigateCriteria)
        {
            Session s = Get(playbackId);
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
                                CodecType = g.Codec == ErsHeader.CodecH265 ? VideoCodecType.H265 : VideoCodecType.H264,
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
                        byte[] xml = Encoding.UTF8.GetBytes(packet.Xml);
                        frames.Add(new PlaybackFrame
                        {
                            Data = xml,
                            AnyMotion = true,
                            Header = new MetadataHeader { Length = (ulong)xml.Length, SequenceNumber = n++, Timestamp = EdgeTime.ToUtc(r.Micros) },
                        });
                    }
                }

                if (frames.Count == 0) return null;
                Gop next = s.Navigator.After(g.StartMicros);
                Gop previous = s.Navigator.Before(g.StartMicros);
                return new PlaybackReadResponse
                {
                    SequenceNumber = s.SequenceNumber,
                    Next = EdgeTime.ToUtc(next?.StartMicros ?? g.EndMicros + 1000),
                    Previous = EdgeTime.ToUtc(previous?.StartMicros ?? g.StartMicros - 1000),
                    Frames = frames.ToArray(),
                };
            }
            catch (Exception ex)
            {
                Toolbox.Log.LogError(nameof(EdgerecPlaybackManager), "ReadData at {0}: {1}", EdgeTime.ToUtc(g.StartMicros).ToString("o"), ex.Message);
                throw;
            }
        }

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
