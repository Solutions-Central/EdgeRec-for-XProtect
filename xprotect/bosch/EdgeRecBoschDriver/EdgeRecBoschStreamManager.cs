using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading;
using EdgeRec.Shared;
using EdgeRecBosch.Client;
using VideoOS.Platform.DriverFramework.Data;
using VideoOS.Platform.DriverFramework.Exceptions;
using VideoOS.Platform.DriverFramework.Managers;
using VideoOS.Platform.DriverFramework.Utilities;
using XpMetadata.Reading;
using XpMetadata.Translation;

namespace EdgeRecBoschDriver
{
    public class EdgeRecBoschStreamManager : SessionEnabledStreamManager
    {
        public EdgeRecBoschStreamManager(EdgeRecBoschContainer container)
            : base(container)
        {
        }

        private new EdgeRecBoschContainer Container => (EdgeRecBoschContainer)base.Container;

        /// <summary>Each stream's resolution; XProtect's adaptive streaming picks the live stream that fits a view best.</summary>
        public override StreamInformation GetStreamInformation(string deviceId, Guid streamId)
        {
            BoschCamera camera = Container.ConnectionManager.LastCamera;
            StreamProfile p = streamId == Ids.SubStream ? camera?.Sub : camera?.Main;
            return new StreamInformation { Resolution = new Size(p != null && p.Width > 0 ? p.Width : 1920, p != null && p.Height > 0 ? p.Height : 1080) };
        }

        protected override BaseStreamSession CreateSession(string deviceId, Guid streamId, Guid sessionId)
        {
            var device = new Guid(deviceId);
            BoschCamera camera = Container.ConnectionManager.Camera;
            if (device == Ids.Camera) return new VideoLiveSession(camera, streamId == Ids.SubStream);
            if (device == Ids.Metadata) return new MetadataLiveSession(camera);
            Toolbox.Log.LogError(nameof(EdgeRecBoschStreamManager), "Unknown device id {0}", deviceId);
            throw new MIPDriverException();
        }
    }

    /// <summary>
    /// Reads one live stream from the camera on a background thread into a bounded queue that the recording server
    /// drains; if the queue fills (the server is not reading), the oldest frames are dropped. When the camera ends a
    /// stream that delivered data, the session opens it again by itself.
    /// </summary>
    internal abstract class LiveSession : BaseStreamSession
    {
        private static readonly TimeSpan Silence = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(15);
        private readonly BlockingCollection<MediaFrame> _queue = new BlockingCollection<MediaFrame>(new ConcurrentQueue<MediaFrame>(), 300);
        private readonly BoschCamera _camera;
        private readonly bool _sub;
        private readonly bool _video;
        private readonly object _readerLock = new object();
        private readonly string _name;
        private MediaReader _reader;
        private volatile bool _stopping;
        private volatile bool _ended;
        private volatile string _error;
        private long _lastDataTicks;

        protected LiveSession(BoschCamera camera, bool video, bool sub, string name)
        {
            _camera = camera;
            _video = video;
            _sub = sub;
            _name = name;
            try
            {
                _reader = Open();
            }
            catch (Exception ex)
            {
                Toolbox.Log.LogError(nameof(LiveSession), "cannot open EdgeRec Bosch live {0}: {1}", _name, ex.Message);
                throw new ConnectionLostException("cannot open EdgeRec Bosch live " + _name + ": " + ex.Message);
            }

            Toolbox.Log.LogError(nameof(LiveSession), "EdgeRec Bosch live {0} opened, codec {1} (not an error)", _name, _reader.Codec);
            Interlocked.Exchange(ref _lastDataTicks, DateTime.UtcNow.Ticks);
            new Thread(ReadLoop) { IsBackground = true, Name = "EdgeRec Bosch live " + _name }.Start();
        }

        protected int Sequence { get; set; }

        public sealed override bool GetLiveFrame(TimeSpan timeout, out BaseDataHeader header, out byte[] data)
        {
            header = null;
            data = null;
            if (_queue.TryTake(out MediaFrame item, timeout)) return Build(item, out header, out data);
            if (_ended || DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastDataTicks) > Silence.Ticks)
            {
                string reason = _error ?? (_ended ? "stream ended" : "no data for " + Silence.TotalSeconds + " s");
                Toolbox.Log.LogError(nameof(LiveSession), "EdgeRec Bosch live {0} lost: {1}", _name, reason);
                throw new ConnectionLostException("EdgeRec Bosch live " + _name + ": " + reason);
            }

            return false;
        }

        public override void Close()
        {
            _stopping = true;
            MediaReader reader;
            lock (_readerLock) reader = _reader;
            DisposeQuietly(reader);
        }

        /// <summary>Turns one frame or metadata document into what the recording server gets.</summary>
        protected abstract bool Build(MediaFrame frame, out BaseDataHeader header, out byte[] data);

        private MediaReader Open() => _camera.OpenLive(_sub, video: _video, metadata: !_video, OpenTimeout);

        private static void DisposeQuietly(MediaReader reader)
        {
            try
            {
                reader?.Dispose();
            }
            catch (Exception)
            {
                // closing anyway
            }
        }

        private void ReadLoop()
        {
            MediaReader reader;
            lock (_readerLock) reader = _reader;
            try
            {
                while (!_stopping)
                {
                    bool delivered = Pump(reader);
                    if (_stopping) break;
                    if (!delivered)
                    {
                        _error = "stream ended";
                        break;
                    }

                    DisposeQuietly(reader);
                    reader = Open();
                    lock (_readerLock) _reader = reader;
                    if (_stopping) break;
                    Toolbox.Log.LogError(nameof(LiveSession), "EdgeRec Bosch live {0} reconnected after the camera ended the stream (not an error)", _name);
                }
            }
            catch (Exception ex)
            {
                if (!_stopping)
                {
                    _error = ex.Message;
                    Toolbox.Log.LogError(nameof(LiveSession), "EdgeRec Bosch live {0} read failed: {1}", _name, ex.Message);
                }
            }
            finally
            {
                if (_stopping) DisposeQuietly(reader);
                _ended = true;
            }
        }

        private bool Pump(MediaReader reader)
        {
            bool delivered = false;
            while (!_stopping)
            {
                MediaFrame f = reader.Next();
                if (f == null) break;
                Interlocked.Exchange(ref _lastDataTicks, DateTime.UtcNow.Ticks);
                if (f.Data.Length == 0 || (f.Kind == MediaKind.Video) != _video) continue;
                delivered = true;
                while (!_queue.TryAdd(f)) _queue.TryTake(out _);
            }

            return delivered;
        }
    }

    internal sealed class VideoLiveSession : LiveSession
    {
        private DateTime? _lastKey;

        public VideoLiveSession(BoschCamera camera, bool sub)
            : base(camera, video: true, sub: sub, name: sub ? "video (sub)" : "video")
        {
        }

        protected override bool Build(MediaFrame frame, out BaseDataHeader header, out byte[] data)
        {
            header = null;
            data = null;
            if (frame.IsKey) _lastKey = frame.Utc;
            if (_lastKey == null) return false; // nothing is decodable before the first keyframe
            data = frame.Data;
            header = new VideoHeader
            {
                CodecType = Codecs.ToXProtect(frame.Codec),
                Length = (ulong)data.Length,
                SequenceNumber = Sequence++,
                SyncFrame = frame.IsKey,
                TimestampSync = _lastKey.Value,
                TimestampFrame = frame.Utc,
            };
            return true;
        }
    }

    internal sealed class MetadataLiveSession : LiveSession
    {
        private readonly CameraTranslator _translator = new CameraTranslator(new OnvifSceneReader());
        private readonly BoschCamera _camera;

        public MetadataLiveSession(BoschCamera camera)
            : base(camera, video: false, sub: false, name: "metadata")
        {
            _camera = camera;
        }

        protected override bool Build(MediaFrame frame, out BaseDataHeader header, out byte[] data)
        {
            header = null;
            data = null;
            TranslatedPacket packet = _translator.Translate(frame.Text).FirstOrDefault();
            if (packet == null) return false;
            data = Encoding.UTF8.GetBytes(ObjectFilter.Filter(packet.Xml, _camera.Snapshot?.RecordingMode));
            header = new MetadataHeader
            {
                Length = (ulong)data.Length,
                SequenceNumber = Sequence++,
                Timestamp = packet.UtcTime,
            };
            return true;
        }
    }
}
