using System;
using System.Collections.Generic;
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
    /// </summary>
    public sealed class ReplayCursor : IDisposable
    {
        /// <summary>Reading on is cheaper than seeking for targets this far ahead of the current group.</summary>
        private static readonly TimeSpan ReadAheadLimit = TimeSpan.FromSeconds(40);
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
        private readonly BoschCamera _camera;
        private readonly bool _metadata;
        private MediaReader? _reader;
        private MediaFrame? _pending;
        private bool _ended;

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

        public void Dispose()
        {
            _reader?.Dispose();
            _reader = null;
        }

        /// <summary>The group playing at t, or the last one before t when t is in a gap.</summary>
        public FrameGroup? AtOrBefore(DateTime t)
        {
            if (Current != null && Current.StartUtc <= t && t - Current.StartUtc < ReadAheadLimit)
            {
                while (_pending != null && _pending.Utc <= t && !_ended) ReadOn();
                return Current;
            }

            SeekTo(t);
            if (Current != null && Current.StartUtc <= t)
            {
                while (_pending != null && _pending.Utc <= t && !_ended) ReadOn();
                return Current;
            }

            // t is in a gap (the camera went on to the next recording): go to the end of the previous one. The search
            // gives whole seconds (a recording starting at 12.814 is listed from 12), so the previous recording is the
            // last one that ENDS by t, not the last one that starts before it.
            TimeRange? before = _camera.GetRanges(t - TimeSpan.FromDays(1), t).LastOrDefault(r => r.EndUtc <= t);
            if (before == null) return null;
            SeekTo(before.EndUtc - TimeSpan.FromSeconds(1));
            if (Current == null || Current.StartUtc > t) return null;
            while (_pending != null && _pending.Utc <= t && !_ended) ReadOn();
            return Current;
        }

        /// <summary>The first group that starts after t.</summary>
        public FrameGroup? After(DateTime t)
        {
            if (Current == null || Current.StartUtc > t || t - Current.StartUtc >= ReadAheadLimit)
            {
                SeekTo(t);
                if (Current != null && Current.StartUtc > t) return Current;
            }

            while (Current != null && Current.StartUtc <= t)
            {
                if (!ReadOn()) return null;
            }

            return Current;
        }

        /// <summary>The group playing at t, else the first one after t.</summary>
        public FrameGroup? AtOrAfter(DateTime t)
        {
            FrameGroup? g = AtOrBefore(t);
            if (g != null && (_pending == null || _pending.Utc > t) && g.EndUtc >= t.AddSeconds(-2)) return g;
            return After(t);
        }

        /// <summary>The last group that starts before t.</summary>
        public FrameGroup? Before(DateTime t) => AtOrBefore(t.AddTicks(-TimeSpan.TicksPerMillisecond));

        private void SeekTo(DateTime t)
        {
            Seeks++;
            _pending = null;
            _ended = false;
            Current = null;
            try
            {
                if (_reader == null) _reader = _camera.OpenReplay(t, video: !_metadata, metadata: _metadata, Timeout);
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
            MediaReader reader = _reader ?? throw new InvalidOperationException("no playback session");
            MediaFrame? first = _pending;
            _pending = null;
            if (_metadata)
            {
                first ??= reader.Next();
                if (first == null) return null;
                _pending = reader.Next();
                return new FrameGroup(new List<MediaFrame> { first });
            }

            // Video: start at a keyframe (frames before the first one cannot be decoded).
            first ??= reader.Next();
            while (first != null && (first.Kind != MediaKind.Video || !first.IsKey)) first = reader.Next();
            if (first == null) return null;
            var frames = new List<MediaFrame> { first };
            while (true)
            {
                MediaFrame? f = reader.Next();
                if (f == null) break;
                if (f.Kind != MediaKind.Video) continue;
                if (f.IsKey || f.AfterGap)
                {
                    _pending = f;
                    break;
                }

                frames.Add(f);
            }

            return new FrameGroup(frames);
        }
    }
}
