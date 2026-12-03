using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading;
using EdgeRec.Shared;
using EdgeRecAxis.Client;
using VideoOS.Platform.DriverFramework.Data;
using VideoOS.Platform.DriverFramework.Exceptions;
using VideoOS.Platform.DriverFramework.Managers;
using VideoOS.Platform.DriverFramework.Utilities;
using XpMetadata.Reading;
using XpMetadata.Translation;

namespace EdgeRecAxisDriver
{
    public class EdgeRecAxisStreamManager : SessionEnabledStreamManager
    {
        public EdgeRecAxisStreamManager(EdgeRecAxisContainer container)
            : base(container)
        {
        }

        private new EdgeRecAxisContainer Container => (EdgeRecAxisContainer)base.Container;

        /// <summary>Each stream's resolution; XProtect's adaptive streaming picks the live stream that fits a view best.</summary>
        public override StreamInformation GetStreamInformation(string deviceId, Guid streamId)
        {
            EdgeStatus s = Container.ConnectionManager.Status;
            if (streamId == Ids.SubStream)
            {
                return new StreamInformation
                {
                    Resolution = new Size(s != null && s.SubWidth > 0 ? s.SubWidth : 1024, s != null && s.SubHeight > 0 ? s.SubHeight : 768),
                };
            }

            int w = s != null && s.Width > 0 ? s.Width : 1920;
            int h = s != null && s.Height > 0 ? s.Height : 1080;
            return new StreamInformation { Resolution = new Size(w, h) };
        }

        protected override BaseStreamSession CreateSession(string deviceId, Guid streamId, Guid sessionId)
        {
            var device = new Guid(deviceId);
            EdgeRecAxisClient client = Container.ConnectionManager.Client;
            if (device == Ids.Camera) return new VideoLiveSession(client, streamId == Ids.SubStream);
            if (device == Ids.Metadata) return new MetadataLiveSession(client, () => Container.ConnectionManager.RecordingMode);
            Toolbox.Log.LogError(nameof(EdgeRecAxisStreamManager), "Unknown device id {0}", deviceId);
            throw new MIPDriverException();
        }
    }

    /// <summary>
    /// Reads one EdgeRec Axis live stream on a background thread into a bounded queue that the recording server drains.
    /// If the queue fills (the server is not reading), the oldest records are dropped.
    /// The camera ends a live stream when the video format changes (codec, resolution or frame rate), because a
    /// stream's header describes every record in it; the session then reconnects on its own and labels each record
    /// with the header of the stream it came from, so the recording server sees no interruption.
    /// </summary>
    internal abstract class LiveSession : BaseStreamSession
    {
        private static readonly TimeSpan Silence = TimeSpan.FromSeconds(10);
        private readonly BlockingCollection<LiveRecord> _queue = new BlockingCollection<LiveRecord>(new ConcurrentQueue<LiveRecord>(), 300);
        private readonly EdgeRecAxisClient _client;
        private readonly EdgeTrack _track;
        private readonly bool _sub;
        private readonly object _streamLock = new object();
        private readonly string _name;
        private LiveStream _stream;
        private volatile bool _stopping;
        private volatile bool _ended;
        private volatile string _error;
        private long _lastDataTicks;

        protected LiveSession(EdgeRecAxisClient client, EdgeTrack track, bool sub = false)
        {
            _client = client;
            _track = track;
            _sub = sub;
            _name = EdgeTracks.Name(track) + (sub ? " (sub)" : string.Empty);
            try
            {
                _stream = client.OpenLive(track, sub);
            }
            catch (Exception ex)
            {
                Toolbox.Log.LogError(nameof(LiveSession), "cannot open EdgeRec Axis live {0}: {1}", _name, ex.Message);
                throw new ConnectionLostException("cannot open EdgeRec Axis live " + _name + ": " + ex.Message);
            }

            Toolbox.Log.LogError(nameof(LiveSession), "EdgeRec Axis live {0} opened (not an error)", _name);

            Interlocked.Exchange(ref _lastDataTicks, DateTime.UtcNow.Ticks);
            new Thread(ReadLoop) { IsBackground = true, Name = "EdgeRec Axis live " + _name }.Start();
        }

        protected int Sequence { get; set; }

        public sealed override bool GetLiveFrame(TimeSpan timeout, out BaseDataHeader header, out byte[] data)
        {
            header = null;
            data = null;
            if (_queue.TryTake(out LiveRecord item, timeout)) return Build(item.Header, item.Record, out header, out data);
            if (_ended || DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastDataTicks) > Silence.Ticks)
            {
                string reason = _error ?? (_ended ? "stream ended" : "no data for " + Silence.TotalSeconds + " s");
                Toolbox.Log.LogError(nameof(LiveSession), "EdgeRec Axis live {0} lost: {1}", _name, reason);
                throw new ConnectionLostException("EdgeRec Axis live " + _name + ": " + reason);
            }

            return false;
        }

        public override void Close()
        {
            _stopping = true;
            LiveStream stream;
            lock (_streamLock) stream = _stream;
            DisposeQuietly(stream);
        }

        /// <summary>Turns one record into what the recording server gets. streamHeader is the header of the live
        /// stream the record arrived on.</summary>
        protected abstract bool Build(ErsHeader streamHeader, ErsRecord record, out BaseDataHeader header, out byte[] data);

        private static void DisposeQuietly(LiveStream stream)
        {
            try
            {
                stream?.Dispose();
            }
            catch (Exception)
            {
                // closing anyway
            }
        }

        private void ReadLoop()
        {
            LiveStream stream;
            lock (_streamLock) stream = _stream;
            try
            {
                while (!_stopping)
                {
                    bool delivered = Pump(stream);
                    if (_stopping) break;

                    // Reconnect only after a stream that delivered something, so a camera that keeps ending streams
                    // at once does not make this spin; the recording server then restarts the session itself.
                    if (!delivered)
                    {
                        _error = "stream ended";
                        break;
                    }

                    DisposeQuietly(stream);
                    stream = _client.OpenLive(_track, _sub);
                    lock (_streamLock) _stream = stream;
                    if (_stopping) break; // Close() may have run before the swap; finally disposes the new stream
                    Toolbox.Log.LogError(
                        nameof(LiveSession),
                        "EdgeRec Axis live {0} reconnected after the camera ended the stream; now {1} (not an error)",
                        _name,
                        Describe(stream.Header));
                }
            }
            catch (Exception ex)
            {
                if (!_stopping)
                {
                    _error = ex.Message;
                    Toolbox.Log.LogError(nameof(LiveSession), "EdgeRec Axis live {0} read failed: {1}", _name, ex.Message);
                }
            }
            finally
            {
                if (_stopping) DisposeQuietly(stream);
                _ended = true;
            }
        }

        /// <summary>Queues the stream's records until it ends. True if it delivered any data record.</summary>
        private bool Pump(LiveStream stream)
        {
            bool delivered = false;
            while (!_stopping)
            {
                ErsRecord r = stream.Next();
                if (r == null) break;
                Interlocked.Exchange(ref _lastDataTicks, DateTime.UtcNow.Ticks);
                if (r.IsHeartbeat || r.Data.Length == 0) continue;
                delivered = true;
                var item = new LiveRecord(stream.Header, r);
                while (!_queue.TryAdd(item)) _queue.TryTake(out _);
            }

            return delivered;
        }

        private static string Describe(ErsHeader h)
        {
            string codec = Codecs.Label(h.Codec);
            return h.Width > 0 ? codec + " " + h.Width + "x" + h.Height : codec;
        }

        private sealed class LiveRecord
        {
            public LiveRecord(ErsHeader header, ErsRecord record)
            {
                Header = header;
                Record = record;
            }

            public ErsHeader Header { get; }

            public ErsRecord Record { get; }
        }
    }

    internal sealed class VideoLiveSession : LiveSession
    {
        private long _lastKey = -1;

        public VideoLiveSession(EdgeRecAxisClient client, bool sub)
            : base(client, EdgeTrack.Video, sub)
        {
        }

        protected override bool Build(ErsHeader streamHeader, ErsRecord record, out BaseDataHeader header, out byte[] data)
        {
            header = null;
            data = null;
            if (record.IsKey) _lastKey = record.Micros;
            if (_lastKey < 0) return false; // nothing is decodable before the first keyframe
            data = record.Data;
            header = new VideoHeader
            {
                CodecType = Codecs.ToXProtect(streamHeader.Codec),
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
        private readonly Func<string> _recordingMode;

        public MetadataLiveSession(EdgeRecAxisClient client, Func<string> recordingMode)
            : base(client, EdgeTrack.Scene)
        {
            _recordingMode = recordingMode;
        }

        protected override bool Build(ErsHeader streamHeader, ErsRecord record, out BaseDataHeader header, out byte[] data)
        {
            header = null;
            data = null;
            TranslatedPacket packet = _translator.Translate(Encoding.UTF8.GetString(record.Data)).FirstOrDefault();
            if (packet == null) return false;
            data = Encoding.UTF8.GetBytes(ObjectFilter.Filter(packet.Xml, _recordingMode()));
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
