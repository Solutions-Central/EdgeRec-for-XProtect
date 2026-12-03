using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace EdgeRecBosch.Client
{
    /// <summary>A group XProtect plays as one piece: a keyframe and the frames up to the next one, or one metadata document.</summary>
    public sealed class FrameGroup
    {
        public FrameGroup(List<MediaFrame> frames)
        {
            Frames = frames;
        }

        public List<MediaFrame> Frames { get; }

        public DateTime StartUtc => Frames[0].Utc;

        public DateTime EndUtc => Frames[Frames.Count - 1].Utc;

        public override string ToString() => StartUtc.ToString("HH:mm:ss.fff") + ".." + EndUtc.ToString("HH:mm:ss.fff") + "/" + Frames.Count;
    }

    /// <summary>
    /// SD card playback by groups over the camera's replay stream. Reading on from the current group just keeps reading
    /// the stream (fast); any other move seeks the open session (about half a second), and the session itself is opened
    /// on first use (several seconds on Bosch cameras). One cursor per XProtect playback session; not thread safe.
    /// <para>
    /// The end of the recording needs care (Bosch firmware 9.80 seen): asked to play from a time after it, the camera
    /// sends nothing at all, and playing on past it, the camera goes on from its OLDEST recording. So the cursor never
    /// seeks to where the camera's search shows nothing ahead, and treats time going backwards as the end.
    /// </para>
    /// </summary>
    public sealed class ReplayCursor : IDisposable
    {
        /// <summary>Reading on is cheaper than seeking for targets this far ahead of the current group.</summary>
        private static readonly TimeSpan ReadAheadLimit = TimeSpan.FromSeconds(40);
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

        /// <summary>The camera's search gives whole seconds; this close to the end of a recording, nothing is sure to follow.</summary>
        private static readonly TimeSpan EndMargin = TimeSpan.FromSeconds(1);

        private const string StoppedSending = "the camera stopped sending: ";

        /// <summary>At the live end, how much newer video there must be before reading on catches up with it.</summary>
        private static readonly TimeSpan LiveEndStep = TimeSpan.FromSeconds(10);

        /// <summary>The furthest back a replay toward the newest minutes starts.</summary>
        private static readonly TimeSpan MaxReplayStartLag = TimeSpan.FromMinutes(16);

        /// <summary>Frames this close to the recording's latest time are at its end (the camera gives whole seconds).</summary>
        private static readonly TimeSpan LiveEndMargin = TimeSpan.FromSeconds(1);

        /// <summary>A group that ends this little before t still counts as playing at t.</summary>
        private static readonly TimeSpan PlayingTolerance = TimeSpan.FromSeconds(2);

        /// <summary>A frame this much older than the one before it is the camera starting over from its oldest recording.</summary>
        private static readonly TimeSpan WrapTolerance = TimeSpan.FromSeconds(1);
        private readonly BoschCamera _camera;
        private readonly bool _metadata;
        private MediaReader? _reader;
        private MediaFrame? _pending;
        private DateTime? _lastUtc;
        private bool _ended;

        /// <summary>The stream ran into the end of the recording: nothing follows Current.</summary>
        private bool _atEnd;

        /// <summary>Current was cut at the end of what is recorded so far; the stream sends nothing more.</summary>
        private bool _atLiveEnd;

        public ReplayCursor(BoschCamera camera, bool metadata)
        {
            _camera = camera;
            _metadata = metadata;
        }

        public FrameGroup? Current { get; private set; }

        /// <summary>Where the group after Current starts, when the stream has shown it already.</summary>
        public DateTime? NextStartUtc => _pending?.Utc;

        /// <summary>Seeks done and sessions opened (diagnostics).</summary>
        public int Seeks { get; private set; }

        /// <summary>Why the last read gave up early, if it did (diagnostics).</summary>
        public string? LastError { get; private set; }

        /// <summary>Hands a working replay session back to the camera's warm pool (a broken one was closed already).</summary>
        public void Dispose()
        {
            MediaReader? reader = _reader;
            _reader = null;
            if (reader != null) _camera.ReturnReplay(reader, _metadata);
        }

        /// <summary>The group playing at t, or the last one before t when t is in a gap.</summary>
        public FrameGroup? AtOrBefore(DateTime t)
        {
            LastError = null;

            // Nothing can be played after the end of the recording; reading toward a later t would wait in real time.
            DateTime end = Latest() ?? _camera.CameraUtcNow;
            if (t > end) t = end;
            if (_atEnd && Current != null && Current.StartUtc <= t) return Current;
            if (Current != null && Current.StartUtc <= t && (t - Current.StartUtc < ReadAheadLimit || ReadOnBeatsSeek(t)))
            {
                while (_pending != null && _pending.Utc <= t && !_ended) ReadOn();
                return Current;
            }

            if (HasDataFrom(t))
            {
                SeekTo(t);
                if (Current != null && Current.StartUtc <= t)
                {
                    while (_pending != null && _pending.Utc <= t && !_ended) ReadOn();
                    return Current;
                }
            }

            // t is in a gap (the camera went on to the next recording) or after the last one: go to the end of the
            // recording before t.
            TimeRange? before = LastRangeEndingBy(t);
            if (before == null) return null;
            SeekTo(before.EndUtc - EndMargin);
            if (Current == null || Current.StartUtc > t) return null;
            while (_pending != null && _pending.Utc <= t && !_ended) ReadOn();
            return Current;
        }

        /// <summary>The first group that starts after t.</summary>
        public FrameGroup? After(DateTime t)
        {
            LastError = null;
            if (_atEnd && Current != null && Current.StartUtc <= t) return null;

            // At the live end: nothing follows until more is recorded than Current holds. Catching up takes a new replay
            // started minutes back (the camera cannot start one in its newest minutes), so it waits for 10 s of news.
            if (_atLiveEnd && Current != null && Current.StartUtc <= t)
            {
                DateTime? latest = Latest();
                if (latest == null || latest.Value <= Current.EndUtc + LiveEndStep) return null;
            }

            // A stream that reached the live end has stopped (the camera does not send what it records later): seek.
            if (Current == null || Current.StartUtc > t || _atLiveEnd || (t - Current.StartUtc >= ReadAheadLimit && !ReadOnBeatsSeek(t)))
            {
                if (!HasDataFrom(t)) return null;
                SeekTo(t);
                if (Current != null && Current.StartUtc > t) return Current;
            }

            while (Current != null && Current.StartUtc <= t)
            {
                if (_atLiveEnd || !ReadOn()) return null;
            }

            return Current;
        }

        /// <summary>The group playing at t, else the first one after t.</summary>
        public FrameGroup? AtOrAfter(DateTime t)
        {
            // Well after the end of the recording (playing forward from "now", say) the search alone says there is
            // nothing: no need to open the stream (seconds) to find that out.
            LastError = null;
            bool nearCurrent = Current != null && Current.StartUtc <= t && t - Current.StartUtc < ReadAheadLimit;
            if (!nearCurrent && !_atEnd && !HasDataFrom(t))
            {
                TimeRange? last = LastRangeEndingBy(t);
                if (last == null || last.EndUtc + EndMargin < t - PlayingTolerance) return null;
            }

            FrameGroup? g = AtOrBefore(t);
            if (g != null && (_pending == null || _pending.Utc > t) && g.EndUtc >= t - PlayingTolerance) return g;
            return After(t);
        }

        /// <summary>The last group that starts before t.</summary>
        public FrameGroup? Before(DateTime t) => AtOrBefore(t.AddTicks(-TimeSpan.TicksPerMillisecond));

        /// <summary>
        /// Whether the camera has recorded anything after t (by more than the search's rounding). Seeking to where it
        /// has not makes the camera send nothing at all.
        /// </summary>
        private bool HasDataFrom(DateTime t)
        {
            // The recording's end says it directly (anything before it, even after a gap, the camera skips to by itself).
            DateTime? latest = Latest();
            if (latest.HasValue) return latest.Value > t + EndMargin;
            return Ranges(t, t + TimeSpan.FromDays(1))?.Any(r => r.EndUtc > t + EndMargin) ?? true;
        }

        /// <summary>
        /// The last recording that ends by t. The search gives whole seconds (a recording starting at 12.814 is listed
        /// from 12), so it is the last one that ENDS by t, not the last one that starts before it.
        /// </summary>
        private TimeRange? LastRangeEndingBy(DateTime t)
        {
            TimeRange? r = Ranges(t - TimeSpan.FromDays(1), t)?.LastOrDefault(x => x.EndUtc <= t);
            if (r != null) return r;

            // Nothing within a day before t: either everything ended long before t (then the recording's latest time
            // says where), or there is a long gap in the middle of it.
            DateTime? latest = Latest();
            if (latest == null) return null;
            if (latest.Value <= t) return Ranges(latest.Value - TimeSpan.FromDays(1), latest.Value + TimeSpan.FromMinutes(1))?.LastOrDefault(x => x.EndUtc <= t);
            return Ranges(t - TimeSpan.FromDays(30), t)?.LastOrDefault(x => x.EndUtc <= t);
        }

        /// <summary>The end of the camera's recording; null if the camera does not say.</summary>
        private DateTime? Latest() => _camera.LatestRecordedUtc();

        /// <summary>
        /// Near the end of the recording a seek would start from ReplayStartLag before the end anyway; when the stream is
        /// already past that point (and still running), reading on gets to t sooner.
        /// </summary>
        private bool ReadOnBeatsSeek(DateTime t)
        {
            if (Current == null || _ended || _atLiveEnd) return false;
            DateTime? end = Latest();
            return end.HasValue && end.Value - t < _camera.ReplayStartLag && end.Value - _camera.ReplayStartLag <= Current.StartUtc;
        }

        /// <summary>
        /// Positions the stream at t, or before it: the camera cannot start a replay in the newest minutes of its
        /// recording (it sends nothing; seen up to 2-3 min at about 1 Mbit/s, so it depends on how fast its card blocks
        /// fill), but a replay started earlier plays through them. So a recent t is approached from ReplayStartLag
        /// before the end and read forward (60-70x real time); if even that start gets nothing, the lag doubles once.
        /// The callers read on from wherever this lands.
        /// </summary>
        private void SeekTo(DateTime t)
        {
            DateTime? end = Latest();
            DateTime start = end.HasValue && end.Value - t < _camera.ReplayStartLag ? end.Value - _camera.ReplayStartLag : t;
            StartAt(start);
            if (Current != null || end == null || LastError == null || !LastError.StartsWith(StoppedSending, StringComparison.Ordinal)) return;
            if (end.Value - start >= MaxReplayStartLag) return;

            TimeSpan gap = end.Value - start;
            TimeSpan lag = gap + gap;
            _camera.ReplayStartLag = lag < MaxReplayStartLag ? lag : MaxReplayStartLag;
            StartAt(end.Value - _camera.ReplayStartLag);
        }

        private void StartAt(DateTime t)
        {
            Seeks++;
            _pending = null;
            _lastUtc = null;
            _ended = false;
            _atEnd = false;
            _atLiveEnd = false;
            Current = null;
            try
            {
                if (_reader == null) _reader = _camera.TakeReplay(t, video: !_metadata, metadata: _metadata, Timeout);
                else _reader.Seek(t);
            }
            catch (Exception)
            {
                // A broken session: open a new one next time.
                _reader?.Dispose();
                _reader = null;
                throw;
            }

            ReadOn();
        }

        /// <summary>Makes the next group in the stream Current; false at the end of the recordings.</summary>
        private bool ReadOn()
        {
            FrameGroup? g = ReadGroup();
            if (g == null)
            {
                _ended = true;
                return false;
            }

            Current = g;
            return true;
        }

        private FrameGroup? ReadGroup()
        {
            MediaFrame? first = _pending;
            _pending = null;
            if (_metadata)
            {
                first ??= NextFrame();
                if (first == null) return null;
                _pending = NextFrame();
                return new FrameGroup(new List<MediaFrame> { first });
            }

            // Video: start at a keyframe (frames before the first one cannot be decoded).
            DateTime? end = Latest();
            first ??= NextFrame();
            while (first != null && (first.Kind != MediaKind.Video || !first.IsKey)) first = NextFrame();
            if (first == null) return null;
            var frames = new List<MediaFrame> { first };
            while (true)
            {
                MediaFrame? f = NextFrame();
                if (f == null) break;
                if (f.Kind != MediaKind.Video) continue;
                if (f.IsKey || f.AfterGap)
                {
                    _pending = f;
                    break;
                }

                frames.Add(f);

                // At the end of the recording (a running one: the rest of this group is not written yet) end the group
                // here rather than wait for the next keyframe in real time (up to the camera's keyframe interval).
                if (end.HasValue && f.Utc >= end.Value - LiveEndMargin)
                {
                    _atLiveEnd = true;
                    break;
                }
            }

            return new FrameGroup(frames);
        }

        /// <summary>
        /// The next frame of the stream; null when the camera ends the stream, starts over from its oldest recording, or
        /// stops sending. Then the session is closed and the next move opens a new one: a session that went past the end
        /// does not seek properly any more (seen: 30 s of nothing, then frames with wrong times).
        /// </summary>
        private MediaFrame? NextFrame()
        {
            if (_ended || _reader == null) return null;
            MediaFrame? f;
            try
            {
                f = _reader.Next();
            }
            catch (IOException ex)
            {
                return EndOfStream(StoppedSending + ex.Message);
            }

            if (f == null) return EndOfStream("the camera ended the stream");
            if (_lastUtc.HasValue && f.Utc < _lastUtc.Value - WrapTolerance)
            {
                _atEnd = true;
                return EndOfStream("end of the recording (the camera went on from " + f.Utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + ")");
            }

            _lastUtc = f.Utc;
            return f;
        }

        private MediaFrame? EndOfStream(string why)
        {
            LastError = why;
            _ended = true;
            _reader?.Dispose();
            _reader = null;
            return null;
        }

        /// <summary>The camera's recorded ranges; null if its search fails (the caller then decides without them).</summary>
        private IReadOnlyList<TimeRange>? Ranges(DateTime fromUtc, DateTime toUtc)
        {
            try
            {
                return _camera.GetRanges(fromUtc, toUtc);
            }
            catch (Exception ex)
            {
                LastError = "the camera's search failed: " + ex.Message;
                return null;
            }
        }
    }
}
