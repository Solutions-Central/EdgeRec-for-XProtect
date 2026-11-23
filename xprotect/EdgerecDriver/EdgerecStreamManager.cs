using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading;
using Edgerec.Client;
using VideoOS.Platform.DriverFramework.Data;
using VideoOS.Platform.DriverFramework.Exceptions;
using VideoOS.Platform.DriverFramework.Managers;
using VideoOS.Platform.DriverFramework.Utilities;
using XpMetadata.Reading;
using XpMetadata.Translation;

namespace EdgerecDriver
{
    public class EdgerecStreamManager : SessionEnabledStreamManager
    {
        public EdgerecStreamManager(EdgerecContainer container)
            : base(container)
        {
        }

        private new EdgerecContainer Container => (EdgerecContainer)base.Container;

        public override StreamInformation GetStreamInformation(string deviceId, Guid streamId)
        {
            EdgeStatus s = Container.ConnectionManager.Status;
            int w = s != null && s.Width > 0 ? s.Width : 1920;
            int h = s != null && s.Height > 0 ? s.Height : 1080;
            return new StreamInformation { Resolution = new Size(w, h) };
        }

        protected override BaseStreamSession CreateSession(string deviceId, Guid streamId, Guid sessionId)
        {
            var device = new Guid(deviceId);
            EdgerecClient client = Container.ConnectionManager.Client;
            if (device == Ids.Camera) return new VideoLiveSession(client);
            if (device == Ids.Metadata) return new MetadataLiveSession(client);
            Toolbox.Log.LogError(nameof(EdgerecStreamManager), "Unknown device id {0}", deviceId);
            throw new MIPDriverException();
        }
    }

    /// <summary>
    /// Reads one edgerec live stream on a background thread into a bounded queue that the recording server drains.
    /// If the queue fills (the server is not reading), the oldest records are dropped.
    /// </summary>
    internal abstract class LiveSession : BaseStreamSession
    {
        private static readonly TimeSpan Silence = TimeSpan.FromSeconds(10);
        private readonly BlockingCollection<ErsRecord> _queue = new BlockingCollection<ErsRecord>(new ConcurrentQueue<ErsRecord>(), 300);
        private readonly LiveStream _stream;
        private readonly string _name;
        private volatile bool _stopping;
        private volatile bool _ended;
        private volatile string _error;
        private long _lastDataTicks;

        protected LiveSession(EdgerecClient client, EdgeTrack track)
        {
            _name = EdgeTracks.Name(track);
            try
            {
                _stream = client.OpenLive(track);
            }
            catch (Exception ex)
            {
                Toolbox.Log.LogError(nameof(LiveSession), "cannot open edgerec live {0}: {1}", _name, ex.Message);
                throw new ConnectionLostException("cannot open edgerec live " + _name + ": " + ex.Message);
            }

            Toolbox.Log.LogError(nameof(LiveSession), "edgerec live {0} opened (not an error)", _name);

            Interlocked.Exchange(ref _lastDataTicks, DateTime.UtcNow.Ticks);
            new Thread(ReadLoop) { IsBackground = true, Name = "edgerec live " + _name }.Start();
        }

        protected int Sequence { get; set; }

        protected ErsHeader Header => _stream.Header;

        public sealed override bool GetLiveFrame(TimeSpan timeout, out BaseDataHeader header, out byte[] data)
        {
            header = null;
            data = null;
            if (_queue.TryTake(out ErsRecord record, timeout)) return Build(record, out header, out data);
            if (_ended || DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastDataTicks) > Silence.Ticks)
            {
                string reason = _error ?? (_ended ? "stream ended" : "no data for " + Silence.TotalSeconds + " s");
                Toolbox.Log.LogError(nameof(LiveSession), "edgerec live {0} lost: {1}", _name, reason);
                throw new ConnectionLostException("edgerec live " + _name + ": " + reason);
            }

            return false;
        }

        public override void Close()
        {
            _stopping = true;
            try
            {
                _stream.Dispose();
            }
            catch (Exception)
            {
                // closing anyway
            }
        }

        protected abstract bool Build(ErsRecord record, out BaseDataHeader header, out byte[] data);

        private void ReadLoop()
        {
            try
            {
                while (!_stopping)
                {
                    ErsRecord r = _stream.Next();
                    if (r == null) break;
                    Interlocked.Exchange(ref _lastDataTicks, DateTime.UtcNow.Ticks);
                    if (r.IsHeartbeat || r.Data.Length == 0) continue;
                    while (!_queue.TryAdd(r)) _queue.TryTake(out _);
                }
            }
            catch (Exception ex)
            {
                if (!_stopping)
                {
                    _error = ex.Message;
                    Toolbox.Log.LogError(nameof(LiveSession), "edgerec live {0} read failed: {1}", _name, ex.Message);
                }
            }
            finally
            {
                _ended = true;
            }
        }
    }

    internal sealed class VideoLiveSession : LiveSession
    {
        private long _lastKey = -1;

        public VideoLiveSession(EdgerecClient client)
            : base(client, EdgeTrack.Video)
        {
        }

        protected override bool Build(ErsRecord record, out BaseDataHeader header, out byte[] data)
        {
            header = null;
            data = null;
            if (record.IsKey) _lastKey = record.Micros;
            if (_lastKey < 0) return false; // nothing is decodable before the first keyframe
            data = record.Data;
            header = new VideoHeader
            {
                CodecType = Header.Codec == ErsHeader.CodecH265 ? VideoCodecType.H265 : VideoCodecType.H264,
                Length = (ulong)data.Length,
                SequenceNumber = Sequence++,
                SyncFrame = record.IsKey,
                TimestampSync = EdgeTime.ToUtc(_lastKey),
                TimestampFrame = EdgeTime.ToUtc(record.Micros),
            };
            return true;
        }
    }

    internal sealed class MetadataLiveSession : LiveSession
    {
        private readonly CameraTranslator _translator = new CameraTranslator(new AxisSceneJsonReader());

        public MetadataLiveSession(EdgerecClient client)
            : base(client, EdgeTrack.Scene)
        {
        }

        protected override bool Build(ErsRecord record, out BaseDataHeader header, out byte[] data)
        {
            header = null;
            data = null;
            TranslatedPacket packet = _translator.Translate(Encoding.UTF8.GetString(record.Data)).FirstOrDefault();
            if (packet == null) return false;
            data = Encoding.UTF8.GetBytes(packet.Xml);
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
