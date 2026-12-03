using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace EdgeRecBosch.Client
{
    /// <summary>
    /// Warm SD card replay sessions. Opening one takes the camera seconds (TLS twice, then its replay setup); moving an
    /// open one takes about half a second. XProtect starts playback sessions often (each view, each return to
    /// playback), so a session is opened ahead when XProtect starts one, and a finished one is kept for the next for a
    /// minute: at most one for video and one for metadata, as each open session holds a replay on the camera.
    /// </summary>
    public sealed partial class BoschCamera
    {
        private static readonly TimeSpan PoolIdle = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan PoolOpenTimeout = TimeSpan.FromSeconds(15);
        private readonly object _poolLock = new object();
        private readonly List<PooledReplay> _pool = new List<PooledReplay>();
        private Timer? _poolTimer;

        /// <summary>Opens a replay session in the background if none is warm, so a playback session about to start finds one.</summary>
        public void PrewarmReplay(bool metadata)
        {
            if (ReplayPath.Length == 0) return;
            lock (_poolLock)
            {
                if (_pool.Any(p => p.Metadata == metadata)) return;
                _pool.Add(new PooledReplay(metadata, Task.Run(() => OpenWarm(metadata))));
                _poolTimer ??= new Timer(_ => Prune(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
            }
        }

        /// <summary>A replay session positioned at fromUtc: a warm one when there is one, else a new one.</summary>
        public MediaReader TakeReplay(DateTime fromUtc, bool video, bool metadata, TimeSpan timeout)
        {
            PooledReplay? warm;
            lock (_poolLock)
            {
                warm = _pool.FirstOrDefault(p => p.Metadata == metadata);
                if (warm != null) _pool.Remove(warm);
            }

            MediaReader? reader = null;
            try
            {
                if (warm != null && warm.Reader.Wait(timeout)) reader = warm.Reader.Result;
            }
            catch (Exception)
            {
                reader = null;
            }

            if (reader != null)
            {
                try
                {
                    reader.Seek(fromUtc);
                    return reader;
                }
                catch (Exception)
                {
                    reader.Dispose();
                }
            }

            return OpenReplay(fromUtc, video, metadata, timeout);
        }

        /// <summary>A replay session a playback session is done with (still working): kept warm for the next one.</summary>
        public void ReturnReplay(MediaReader reader, bool metadata)
        {
            lock (_poolLock)
            {
                if (!_pool.Any(p => p.Metadata == metadata))
                {
                    _pool.Add(new PooledReplay(metadata, Task.FromResult<MediaReader?>(reader)));
                    _poolTimer ??= new Timer(_ => Prune(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
                    return;
                }
            }

            reader.Dispose();
        }

        private MediaReader? OpenWarm(bool metadata)
        {
            try
            {
                // Somewhere the camera can start a replay: before its newest minutes (see ReplayStartLag).
                DateTime start = (LatestRecordedUtc() ?? CameraUtcNow) - ReplayStartLag - TimeSpan.FromMinutes(1);
                return OpenReplay(start, video: !metadata, metadata: metadata, PoolOpenTimeout);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private void Prune()
        {
            List<PooledReplay> old;
            lock (_poolLock)
            {
                old = _pool.Where(p => DateTime.UtcNow - p.Since > PoolIdle).ToList();
                foreach (PooledReplay p in old) _pool.Remove(p);
            }

            foreach (PooledReplay p in old) p.Reader.ContinueWith(t => t.Result?.Dispose(), TaskScheduler.Default);
        }

        private void DisposePool()
        {
            List<PooledReplay> all;
            lock (_poolLock)
            {
                all = _pool.ToList();
                _pool.Clear();
                _poolTimer?.Dispose();
                _poolTimer = null;
            }

            foreach (PooledReplay p in all) p.Reader.ContinueWith(t => t.Result?.Dispose(), TaskScheduler.Default);
        }

        private sealed class PooledReplay
        {
            public PooledReplay(bool metadata, Task<MediaReader?> reader)
            {
                Metadata = metadata;
                Reader = reader;
                Since = DateTime.UtcNow;
            }

            public bool Metadata { get; }

            public Task<MediaReader?> Reader { get; }

            public DateTime Since { get; }
        }
    }
}
