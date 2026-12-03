using System;
using System.Diagnostics;

namespace EdgeRec.Shared
{
    /// <summary>
    /// Keeps a camera's analytics boxes in step with its video during playback from the SD card. The boxes are small and
    /// come quickly; the video for a new position (after dragging the timeline, say) takes the camera a while. So while
    /// a video move is on its way, a request for the boxes at that position waits until the picture is there (at most
    /// MaxWait), and both appear together. When no video is being played, or the video went elsewhere, nothing waits.
    /// One per driver instance (one camera); compiled into each EdgeRec driver.
    /// </summary>
    internal sealed class VideoProgress
    {
        /// <summary>Boxes never wait longer than this (XProtect gives a driver call 30 s).</summary>
        public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(10);

        /// <summary>No video call for this long: nobody is watching video, so boxes do not wait.</summary>
        private static readonly TimeSpan Idle = TimeSpan.FromSeconds(5);

        /// <summary>Boxes this close before / after the video shown belong to it.</summary>
        private static readonly TimeSpan Before = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan After = TimeSpan.FromSeconds(3);

        /// <summary>Boxes wait only for video heading to within this of them.</summary>
        private static readonly TimeSpan Near = TimeSpan.FromSeconds(10);

        private readonly object _lock = new object();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private TimeSpan _lastVideo = TimeSpan.MinValue;
        private DateTime? _pending;
        private DateTime _shownStart = DateTime.MinValue;
        private DateTime _shownEnd = DateTime.MinValue;

        /// <summary>A video move to t has started (the picture is on its way).</summary>
        public void Seeking(DateTime t)
        {
            lock (_lock)
            {
                _pending = t.ToUniversalTime();
                _lastVideo = _clock.Elapsed;
            }
        }

        /// <summary>The video from start to end has been handed to XProtect.</summary>
        public void Shown(DateTime start, DateTime end)
        {
            lock (_lock)
            {
                _pending = null;
                _shownStart = start.ToUniversalTime();
                _shownEnd = end.ToUniversalTime();
                _lastVideo = _clock.Elapsed;
                System.Threading.Monitor.PulseAll(_lock);
            }
        }

        /// <summary>A video move found nothing or failed: nothing is on its way.</summary>
        public void Settled()
        {
            lock (_lock)
            {
                _pending = null;
                _lastVideo = _clock.Elapsed;
                System.Threading.Monitor.PulseAll(_lock);
            }
        }

        /// <summary>Before answering a request for the boxes at t: waits while the video for t is on its way. Returns how long it waited.</summary>
        public TimeSpan WaitForVideo(DateTime t)
        {
            t = t.ToUniversalTime();
            TimeSpan start = _clock.Elapsed;
            lock (_lock)
            {
                while (true)
                {
                    TimeSpan now = _clock.Elapsed;
                    if (now - _lastVideo > Idle) break;                       // nobody is watching video
                    if (_pending == null) break;                              // nothing on its way: shown, or went elsewhere
                    if ((t - _pending.Value).Duration() > Near) break;        // the video is heading somewhere else
                    if (t >= _shownStart - Before && t <= _shownEnd + After) break; // that picture is already there
                    TimeSpan left = MaxWait - (now - start);
                    if (left <= TimeSpan.Zero) break;
                    System.Threading.Monitor.Wait(_lock, left);
                }
            }

            return _clock.Elapsed - start;
        }
    }
}
