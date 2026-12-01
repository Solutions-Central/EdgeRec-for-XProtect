using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using XpMetadata.Reading;

namespace EdgeRecAxis.Client
{
    public sealed class EdgeStatus
    {
        public string Version { get; set; } = string.Empty;

        public long NowMicros { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }

        public double Fps { get; set; }

        public bool StorageOpen { get; set; }

        /// <summary>True while the recording policy is writing video to the card.</summary>
        public bool Recording { get; set; }

        /// <summary>The live sub stream's size: of the running encoder, or what it opens with.</summary>
        public int SubWidth { get; set; }

        public int SubHeight { get; set; }
    }

    public sealed class EdgeDevice
    {
        public string ProductName { get; set; } = string.Empty;

        public string ProductNumber { get; set; } = string.Empty;

        public string SerialNumber { get; set; } = string.Empty;

        public string FirmwareVersion { get; set; } = string.Empty;
    }

    /// <summary>EdgeRec Axis's recording stream settings (API names, e.g. "codec" -> "h264") and what the camera offers.</summary>
    public sealed class EdgeConfig
    {
        public Dictionary<string, string> Values { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

        public List<string> Resolutions { get; } = new List<string>();

        public string Native { get; set; } = string.Empty;

        public bool Changed { get; set; }

        public bool SettingsRefused { get; set; }

        internal static EdgeConfig Parse(string json)
        {
            var root = MiniJson.Parse(json) as Dictionary<string, object?> ?? throw new FormatException("expected a JSON object");
            var cfg = new EdgeConfig();
            foreach (KeyValuePair<string, object?> kv in root)
            {
                switch (kv.Value)
                {
                    case string s when kv.Key == "native":
                        cfg.Native = s;
                        break;
                    case string s:
                        cfg.Values[kv.Key] = s;
                        break;
                    case double d:
                        cfg.Values[kv.Key] = d.ToString("0.###", CultureInfo.InvariantCulture);
                        break;
                    case bool b when kv.Key == "changed":
                        cfg.Changed = b;
                        break;
                    case bool b when kv.Key == "settings_refused":
                        cfg.SettingsRefused = b;
                        break;
                    case List<object?> list when kv.Key == "resolutions":
                        foreach (object? r in list)
                            if (r is string rs) cfg.Resolutions.Add(rs);
                        break;
                }
            }

            return cfg;
        }
    }

    /// <summary>The camera refused the login.</summary>
    public sealed class EdgeAuthException : Exception
    {
        public EdgeAuthException(string message) : base(message) { }
    }

    /// <summary>The camera answered with an unexpected HTTP status.</summary>
    public sealed class EdgeHttpException : Exception
    {
        public EdgeHttpException(HttpStatusCode status, string message) : base(message)
        {
            Status = status;
        }

        public HttpStatusCode Status { get; }
    }

    /// <summary>
    /// Client for the EdgeRec Axis ACAP's API, reached through the camera's web server (and its login) at /local/edgerec_axis/api/.
    /// Synchronous on purpose: the XProtect driver framework calls drivers synchronously. Thread-safe.
    /// </summary>
    public sealed partial class EdgeRecAxisClient : IDisposable
    {
        private readonly NetworkCredential _credential;
        private readonly HttpClient _http;
        private readonly HttpClient _liveHttp;
        private readonly Uri _root;
        private readonly Uri _api;

        public EdgeRecAxisClient(Uri camera, NetworkCredential credential, TimeSpan? timeout = null)
        {
            _credential = credential;
            _root = new Uri(camera.GetLeftPart(UriPartial.Authority) + "/");
            _api = new Uri(_root, "local/edgerec_axis/api/");
            try
            {
                // .NET Framework allows only 2 connections per host by default; live video, metadata and playback run in parallel.
                ServicePointManager.FindServicePoint(_root).ConnectionLimit = 32;
            }
            catch (PlatformNotSupportedException)
            {
            }

            _http = new HttpClient(NewHandler(credential)) { Timeout = timeout ?? TimeSpan.FromSeconds(15) };
            _liveHttp = new HttpClient(NewHandler(credential)) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

            // .NET Framework sends POSTs with "Expect: 100-continue", and the camera's web server never answers it:
            // every settings POST then hung until the timeout. Send the body straight away instead.
            _http.DefaultRequestHeaders.ExpectContinue = false;
            _liveHttp.DefaultRequestHeaders.ExpectContinue = false;
        }

        public Uri Camera => _root;

        private static HttpClientHandler NewHandler(NetworkCredential credential) =>
            new HttpClientHandler { Credentials = credential, PreAuthenticate = true, UseCookies = false };

        public EdgeStatus GetStatus()
        {
            Dictionary<string, object?> root = GetJson("status");
            Dictionary<string, object?> video = MiniJson.GetObject(root, "video") ?? new Dictionary<string, object?>();
            Dictionary<string, object?> storage = MiniJson.GetObject(root, "storage") ?? new Dictionary<string, object?>();
            Dictionary<string, object?> sub = MiniJson.GetObject(root, "sub") ?? new Dictionary<string, object?>();
            return new EdgeStatus
            {
                Version = MiniJson.GetString(root, "version") ?? string.Empty,
                NowMicros = (long)(MiniJson.GetNumber(root, "now_us") ?? 0),
                Width = (int)(MiniJson.GetNumber(video, "width") ?? 0),
                Height = (int)(MiniJson.GetNumber(video, "height") ?? 0),
                Fps = MiniJson.GetNumber(video, "fps") ?? 0,
                StorageOpen = MiniJson.GetBool(storage, "open") ?? false,
                Recording = MiniJson.GetBool(video, "recording") ?? false,
                SubWidth = (int)(MiniJson.GetNumber(sub, "width") ?? 0),
                SubHeight = (int)(MiniJson.GetNumber(sub, "height") ?? 0),
            };
        }

        /// <summary>Product facts from the camera's VAPIX basic device info (no login needed for these).</summary>
        public EdgeDevice GetDevice()
        {
            const string body = "{\"apiVersion\":\"1.0\",\"method\":\"getAllUnrestrictedProperties\"}";
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using HttpResponseMessage response = Send(() => _http.PostAsync(new Uri(_root, "axis-cgi/basicdeviceinfo.cgi"), content));
            string text = response.Content.ReadAsStringAsync().ConfigureAwait(false).GetAwaiter().GetResult();
            var root = MiniJson.Parse(text) as Dictionary<string, object?>;
            Dictionary<string, object?>? props = root == null ? null : MiniJson.GetObject(MiniJson.GetObject(root, "data") ?? root, "propertyList");
            if (props == null) throw new FormatException("unexpected basicdeviceinfo reply");
            return new EdgeDevice
            {
                ProductName = MiniJson.GetString(props, "ProdFullName") ?? string.Empty,
                ProductNumber = MiniJson.GetString(props, "ProdNbr") ?? string.Empty,
                SerialNumber = MiniJson.GetString(props, "SerialNumber") ?? string.Empty,
                FirmwareVersion = MiniJson.GetString(props, "Version") ?? string.Empty,
            };
        }

        /// <summary>The recording stream settings EdgeRec Axis runs with.</summary>
        public EdgeConfig GetConfig()
        {
            using HttpResponseMessage response = Send(() => _http.GetAsync(new Uri(_api, "config")));
            return EdgeConfig.Parse(response.Content.ReadAsStringAsync().ConfigureAwait(false).GetAwaiter().GetResult());
        }

        /// <summary>
        /// Changes recording stream settings (API names and values). EdgeRec Axis applies them all or none, saves them on
        /// the camera and reopens the stream only if something changed. Throws with EdgeRec Axis's reason when refused.
        /// </summary>
        public EdgeConfig SetConfig(IDictionary<string, string> values)
        {
            using var content = new FormUrlEncodedContent(values);
            using HttpResponseMessage response = _http.PostAsync(new Uri(_api, "config"), content).ConfigureAwait(false).GetAwaiter().GetResult();
            string text = response.Content.ReadAsStringAsync().ConfigureAwait(false).GetAwaiter().GetResult();
            if (response.StatusCode == HttpStatusCode.BadRequest)
                throw new EdgeHttpException(response.StatusCode, "EdgeRec Axis refused the settings: " + text.Trim());
            Check(response);
            return EdgeConfig.Parse(text);
        }

        /// <summary>VAPIX parameters of a group, e.g. "ImageSource.I0", keyed without the "root." prefix.</summary>
        public IDictionary<string, string> GetParameters(string group)
        {
            using HttpResponseMessage response = Send(() =>
                _http.GetAsync(new Uri(_root, "axis-cgi/param.cgi?action=list&group=" + Uri.EscapeDataString(group))));
            string text = response.Content.ReadAsStringAsync().ConfigureAwait(false).GetAwaiter().GetResult();
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq);
                if (key.StartsWith("root.", StringComparison.Ordinal)) key = key.Substring(5);
                result[key] = line.Substring(eq + 1);
            }

            return result;
        }

        /// <summary>Updates VAPIX parameters (keys without "root."). Throws if the camera refuses any of them.</summary>
        public void SetParameters(IDictionary<string, string> values)
        {
            if (values.Count == 0) return;
            var sb = new StringBuilder("axis-cgi/param.cgi?action=update");
            foreach (KeyValuePair<string, string> kv in values)
                sb.Append('&').Append(Uri.EscapeDataString(kv.Key)).Append('=').Append(Uri.EscapeDataString(kv.Value));
            using HttpResponseMessage response = Send(() => _http.GetAsync(new Uri(_root, sb.ToString())));
            string text = response.Content.ReadAsStringAsync().ConfigureAwait(false).GetAwaiter().GetResult().Trim();
            if (!text.StartsWith("OK", StringComparison.Ordinal))
                throw new EdgeHttpException(HttpStatusCode.BadRequest, "the camera refused the parameter update: " + text);
        }

        /// <summary>Continuous recorded spans overlapping [from, to].</summary>
        public IReadOnlyList<TimeRange> GetRanges(EdgeTrack track, long fromMicros, long toMicros, int gapMs = 1500)
        {
            Dictionary<string, object?> root = GetJson(Query("ranges", track, ("from", fromMicros), ("to", toMicros), ("gap_ms", gapMs)));
            var list = new List<TimeRange>();
            foreach (object? item in MiniJson.GetArray(root, "ranges") ?? new List<object?>())
            {
                if (item is List<object?> pair && pair.Count >= 2 && pair[0] is double s && pair[1] is double e)
                    list.Add(new TimeRange((long)s, (long)e));
            }

            return list;
        }

        /// <summary>Periods when the camera's analytics saw people and/or vehicles, overlapping [from, to].</summary>
        public IReadOnlyList<TimeRange> GetActivity(long fromMicros, long toMicros, string kinds = "both", int gapMs = 2000)
        {
            var q = new StringBuilder("activity?kinds=").Append(Uri.EscapeDataString(kinds))
                .Append("&from=").Append(fromMicros.ToString(CultureInfo.InvariantCulture))
                .Append("&to=").Append(toMicros.ToString(CultureInfo.InvariantCulture))
                .Append("&gap_ms=").Append(gapMs.ToString(CultureInfo.InvariantCulture));
            Dictionary<string, object?> root = GetJson(q.ToString());
            var list = new List<TimeRange>();
            foreach (object? item in MiniJson.GetArray(root, "ranges") ?? new List<object?>())
            {
                if (item is List<object?> r && r.Count >= 2 && r[0] is double s && r[1] is double e)
                    list.Add(new TimeRange((long)s, (long)e));
            }

            return list;
        }

        /// <summary>Segments overlapping [from, to], oldest first.</summary>
        public IReadOnlyList<SegmentInfo> GetRecordings(EdgeTrack track, long fromMicros, long toMicros, int limit)
        {
            Dictionary<string, object?> root = GetJson(Query("recordings", track, ("from", fromMicros), ("to", toMicros), ("limit", limit)));
            var list = new List<SegmentInfo>();
            foreach (object? item in MiniJson.GetArray(root, "segments") ?? new List<object?>())
            {
                if (item is List<object?> t && t.Count >= 3 && t[0] is double s && t[1] is double e && t[2] is double b)
                    list.Add(new SegmentInfo((long)s, (long)e, (long)b));
            }

            return list;
        }

        /// <summary>The segment starting exactly at <paramref name="startMicros"/>, or null.</summary>
        public Segment? GetSegment(EdgeTrack track, long startMicros) =>
            GetSegmentFile(Query("segment", track, ("start", startMicros)));

        /// <summary>The latest segment starting at or before <paramref name="atMicros"/>, or null.</summary>
        public Segment? GetSegmentAt(EdgeTrack track, long atMicros) =>
            GetSegmentFile(Query("segment", track, ("at", atMicros)));

        /// <summary>Opens the live stream of a track. Blocking reads; dispose to stop.</summary>
        /// <summary>A live stream of the track; sub = the smaller live-only video stream.</summary>
        public LiveStream OpenLive(EdgeTrack track, bool sub = false)
        {
            string query = Query("live", track) + (sub ? "&stream=sub" : string.Empty);
            var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_api, query));
            HttpResponseMessage response = Send(() => _liveHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead));
            try
            {
                Stream stream = response.Content.ReadAsStreamAsync().ConfigureAwait(false).GetAwaiter().GetResult();
                return new LiveStream(response, stream);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            _http.Dispose();
            _liveHttp.Dispose();
        }

        private Segment? GetSegmentFile(string relative)
        {
            using HttpResponseMessage response = _http.GetAsync(new Uri(_api, relative)).ConfigureAwait(false).GetAwaiter().GetResult();
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            Check(response);
            byte[] bytes = response.Content.ReadAsByteArrayAsync().ConfigureAwait(false).GetAwaiter().GetResult();
            return Segment.Parse(bytes);
        }

        private Dictionary<string, object?> GetJson(string relative)
        {
            using HttpResponseMessage response = Send(() => _http.GetAsync(new Uri(_api, relative)));
            string text = response.Content.ReadAsStringAsync().ConfigureAwait(false).GetAwaiter().GetResult();
            return MiniJson.Parse(text) as Dictionary<string, object?> ?? throw new FormatException("expected a JSON object from " + relative);
        }

        private static HttpResponseMessage Send(Func<System.Threading.Tasks.Task<HttpResponseMessage>> call)
        {
            HttpResponseMessage response = call().ConfigureAwait(false).GetAwaiter().GetResult();
            try
            {
                Check(response);
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        private static void Check(HttpResponseMessage response)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                throw new EdgeAuthException("the camera refused the login (" + (int)response.StatusCode + ")");
            if (!response.IsSuccessStatusCode)
                throw new EdgeHttpException(response.StatusCode, response.RequestMessage?.RequestUri + " answered " + (int)response.StatusCode);
        }

        private static string Query(string endpoint, EdgeTrack track, params (string Name, long Value)[] args)
        {
            var sb = new StringBuilder(endpoint).Append("?track=").Append(EdgeTracks.Name(track));
            foreach ((string name, long value) in args)
                sb.Append('&').Append(name).Append('=').Append(value.ToString(CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }

    /// <summary>A live stream: the header, then records as the camera produces them (heartbeats included).</summary>
    public sealed class LiveStream : IDisposable
    {
        private readonly HttpResponseMessage _response;
        private readonly Stream _stream;
        private readonly byte[] _recordHeader = new byte[ErsRecord.HeaderSize];

        internal LiveStream(HttpResponseMessage response, Stream stream)
        {
            _response = response;
            _stream = stream;
            var header = new byte[ErsHeader.Size];
            if (!ReadExactly(header)) throw new IOException("live stream ended before its header");
            Header = ErsHeader.Parse(header, 0);
        }

        public ErsHeader Header { get; }

        /// <summary>The next record, or null when the stream has ended.</summary>
        public ErsRecord? Next()
        {
            if (!ReadExactly(_recordHeader)) return null;
            long micros = BitConverter.ToInt64(_recordHeader, 0);
            uint size = BitConverter.ToUInt32(_recordHeader, 8);
            uint flags = BitConverter.ToUInt32(_recordHeader, 12);
            if (size > ErsRecord.MaxSize) throw new IOException("live record too large: " + size);
            var data = new byte[size];
            if (size > 0 && !ReadExactly(data)) return null;
            return new ErsRecord(micros, flags, data);
        }

        public void Dispose()
        {
            _stream.Dispose();
            _response.Dispose();
        }

        private bool ReadExactly(byte[] buffer)
        {
            int off = 0;
            while (off < buffer.Length)
            {
                int n = _stream.Read(buffer, off, buffer.Length - off);
                if (n <= 0) return false;
                off += n;
            }

            return true;
        }
    }
}
