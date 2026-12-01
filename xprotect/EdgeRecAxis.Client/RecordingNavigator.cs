using System;
using System.Collections.Generic;
using System.Linq;

namespace EdgeRecAxis.Client
{
    /// <summary>
    /// Moves through one track's recordings on the camera a group of pictures at a time, fetching segments as needed
    /// and keeping the last few. Not thread-safe: one navigator per playback session.
    /// </summary>
    public sealed class RecordingNavigator
    {
        private const int CacheSize = 8;
        private readonly EdgeRecAxisClient _client;
        private readonly EdgeTrack _track;
        private readonly LinkedList<Segment> _cache = new LinkedList<Segment>();

        public RecordingNavigator(EdgeRecAxisClient client, EdgeTrack track)
        {
            _client = client;
            _track = track;
        }

        public EdgeTrack Track => _track;

        /// <summary>The group starting at or before t (the one containing t, if t is inside a recording).</summary>
        public Gop? AtOrBefore(long t)
        {
            Segment? s = SegmentAt(t);
            return s?.Gops.LastOrDefault(g => g.StartMicros <= t);
        }

        /// <summary>The group containing t, else the first one after t.</summary>
        public Gop? AtOrAfter(long t)
        {
            Gop? g = AtOrBefore(t);
            return g != null && t <= g.EndMicros ? g : After(t);
        }

        /// <summary>The first group starting after t.</summary>
        public Gop? After(long t)
        {
            Segment? s = SegmentAt(t);
            Gop? g = s?.Gops.FirstOrDefault(x => x.StartMicros > t);
            if (g != null) return g;
            Segment? next = SegmentAfter(s != null ? Math.Max(t, s.EndMicros) : t);
            return next?.Gops[0];
        }

        /// <summary>The last group starting before t.</summary>
        public Gop? Before(long t) => t <= 0 ? null : AtOrBefore(t - 1);

        public Gop? First()
        {
            Segment? s = SegmentAfter(-1);
            return s?.Gops[0];
        }

        public Gop? Last()
        {
            Segment? s = SegmentAt(EdgeTime.MaxMicros - 1);
            return s?.Gops[s.Gops.Count - 1];
        }

        /// <summary>The first recorded span starting after t.</summary>
        public TimeRange? NextRange(long t) =>
            _client.GetRanges(_track, t, EdgeTime.MaxMicros).FirstOrDefault(r => r.StartMicros > t);

        /// <summary>The last recorded span ending before the span that contains t (or before t).</summary>
        public TimeRange? PreviousRange(long t)
        {
            IReadOnlyList<TimeRange> ranges = _client.GetRanges(_track, 0, t);
            TimeRange? containing = ranges.LastOrDefault(r => r.StartMicros <= t && t <= r.EndMicros);
            long limit = containing?.StartMicros ?? t;
            return ranges.LastOrDefault(r => r.EndMicros < limit);
        }

        private Segment? SegmentAt(long t)
        {
            Segment? cached = _cache.FirstOrDefault(s => s.StartMicros <= t && t <= s.EndMicros);
            if (cached != null)
            {
                Touch(cached);
                return cached;
            }

            Segment? s2 = _client.GetSegmentAt(_track, t);
            if (s2 != null) Remember(s2);
            return s2;
        }

        private Segment? SegmentAfter(long t)
        {
            SegmentInfo? info = _client.GetRecordings(_track, t + 1, EdgeTime.MaxMicros, 2).FirstOrDefault(i => i.StartMicros > t);
            if (info == null) return null;
            Segment? cached = _cache.FirstOrDefault(s => s.Header.StartMicros == info.StartMicros);
            if (cached != null)
            {
                Touch(cached);
                return cached;
            }

            Segment? s2 = _client.GetSegment(_track, info.StartMicros);
            if (s2 != null) Remember(s2);
            return s2;
        }

        private void Touch(Segment s)
        {
            _cache.Remove(s);
            _cache.AddFirst(s);
        }

        private void Remember(Segment s)
        {
            Segment? same = _cache.FirstOrDefault(c => c.Header.StartMicros == s.Header.StartMicros);
            if (same != null) _cache.Remove(same);
            _cache.AddFirst(s);
            while (_cache.Count > CacheSize) _cache.RemoveLast();
        }
    }
}
