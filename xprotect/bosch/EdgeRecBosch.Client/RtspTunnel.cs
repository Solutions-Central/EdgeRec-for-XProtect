using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading.Tasks;

namespace EdgeRecBosch.Client
{
    public sealed class RtspResponse
    {
        public int Status { get; set; }

        /// <summary>The sequence number of the request this answers.</summary>
        public int CSeq { get; set; }

        public string StatusLine { get; set; } = string.Empty;

        public Dictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public string Body { get; set; } = string.Empty;

        public string? Header(string name) => Headers.TryGetValue(name, out string? v) ? v : null;
    }

    /// <summary>One interleaved RTP or RTCP packet ($ channel length data).</summary>
    public sealed class InterleavedPacket
    {
        public InterleavedPacket(int channel, byte[] data)
        {
            Channel = channel;
            Data = data;
        }

        public int Channel { get; }

        public byte[] Data { get; }
    }

    public sealed class RtspException : IOException
    {
        public RtspException(string message)
            : base(message)
        {
        }
    }

    /// <summary>
    /// An RTSP session tunnelled through the camera's HTTPS port (RTSP over HTTP, the QuickTime scheme that ONVIF
    /// "RtspOverHttp" names): a GET connection carries everything the camera sends (RTSP replies and interleaved RTP),
    /// a POST connection carries our RTSP requests, base64-encoded. Both are tied together by an x-sessioncookie.
    /// </summary>
    public sealed class RtspTunnel : IDisposable
    {
        private readonly BoschLogin _login;
        private readonly string _path;
        private readonly object _sendLock = new object();
        private readonly Queue<InterleavedPacket> _early = new Queue<InterleavedPacket>();
        private TcpClient? _getClient;
        private TcpClient? _postClient;
        private SslStream? _post;
        private ByteReader? _in;
        private DigestChallenge? _rtspAuth;
        private int _cseq;
        private bool _disposed;

        private RtspTunnel(BoschLogin login, string path)
        {
            _login = login;
            _path = path;
        }

        /// <summary>Optional diagnostics: called with a short note at each step of opening a tunnel and each RTSP reply.</summary>
        public static Action<string>? Trace { get; set; }

        /// <summary>The RTSP URL of the tunnelled stream (what RTSP requests name).</summary>
        public string Url => "rtsp://" + _login.Host + _path;

        public string? Session { get; set; }

        /// <summary>Opens both legs of the tunnel. path is the stream's path and query, e.g. /rtsp_tunnel?p=0&amp;inst=1.</summary>
        public static RtspTunnel Open(BoschLogin login, string path, TimeSpan timeout)
        {
            var t = new RtspTunnel(login, path);
            try
            {
                t.Connect(timeout);
                return t;
            }
            catch
            {
                t.Dispose();
                throw;
            }
        }

        /// <summary>Sends a request and waits for its reply. Interleaved packets that arrive first are kept for ReadPacket.</summary>
        public RtspResponse Request(string method, string? url = null, IDictionary<string, string>? headers = null)
        {
            url = url ?? Url;
            for (int attempt = 0; ; attempt++)
            {
                int cseq = Send(method, url, headers);
                RtspResponse r = WaitFor(cseq);
                Trace?.Invoke(method + " -> " + r.StatusLine + (r.Header("RTP-Info") is string info ? "  RTP-Info: " + info : string.Empty)
                    + (r.Header("Range") is string range ? "  Range: " + range : string.Empty) + "  (" + _early.Count + " packets before the reply)");
                if (r.Status == 401 && attempt == 0 && DigestChallenge.Parse(r.Header("WWW-Authenticate")) is DigestChallenge c)
                {
                    _rtspAuth = c;
                    continue;
                }

                if (r.Header("Session") is string s && s.Length > 0) Session = s.Split(';')[0].Trim();
                return r;
            }
        }

        /// <summary>Sends a request without waiting (keep-alives while streaming); its reply is skipped by ReadPacket.</summary>
        public int Send(string method, string? url = null, IDictionary<string, string>? headers = null)
        {
            url = url ?? Url;
            lock (_sendLock)
            {
                if (_post == null) throw new ObjectDisposedException(nameof(RtspTunnel));
                int cseq = ++_cseq;
                var sb = new StringBuilder();
                sb.Append(method).Append(' ').Append(url).Append(" RTSP/1.0\r\n");
                sb.Append("CSeq: ").Append(cseq.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                sb.Append("User-Agent: EdgeRec for XProtect\r\n");
                if (Session != null) sb.Append("Session: ").Append(Session).Append("\r\n");
                if (_rtspAuth != null) sb.Append("Authorization: ").Append(_rtspAuth.Authorization(method, url, _login.User, _login.Password, allowQop: false)).Append("\r\n");
                if (headers != null)
                {
                    foreach (KeyValuePair<string, string> h in headers) sb.Append(h.Key).Append(": ").Append(h.Value).Append("\r\n");
                }

                // The camera decodes the POST body as one continuous base64 stream, so no message may end in "=" padding:
                // pad the message itself to a multiple of 3 bytes with a harmless header.
                int pad = (3 - ((Encoding.ASCII.GetByteCount(sb.ToString()) + 2) % 3)) % 3;
                if (pad > 0) sb.Append("X-Pad: ").Append(new string('x', pad)).Append("\r\n");
                sb.Append("\r\n");
                byte[] plain = Encoding.ASCII.GetBytes(sb.ToString());
                byte[] encoded = Encoding.ASCII.GetBytes(Convert.ToBase64String(plain));
                _post.Write(encoded, 0, encoded.Length);
                _post.Flush();
                return cseq;
            }
        }

        /// <summary>Forgets packets that arrived before the last reply (after a seek they belong to the old position).</summary>
        public void DropEarlyPackets() => _early.Clear();

        /// <summary>The next interleaved packet (RTSP replies to keep-alives are skipped); null when the camera closes.</summary>
        public InterleavedPacket? ReadPacket()
        {
            if (_early.Count > 0) return _early.Dequeue();
            while (true)
            {
                object? item = ReadItem();
                if (item == null) return null;
                if (item is InterleavedPacket p) return p;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (Session != null && _post != null) Send("TEARDOWN");
            }
            catch (Exception)
            {
                // closing anyway
            }

            lock (_sendLock)
            {
                _post?.Dispose();
                _post = null;
            }

            _in?.Dispose();
            _postClient?.Dispose();
            _getClient?.Dispose();
        }

        private void Connect(TimeSpan timeout)
        {
            string cookie = Guid.NewGuid().ToString("N").Substring(0, 22);
            DigestChallenge? httpAuth = null;
            for (int attempt = 0; ; attempt++)
            {
                _getClient = new TcpClient { NoDelay = true };
                ConnectWithTimeout(_getClient, timeout);
                Trace?.Invoke("GET leg connected");
                SslStream get = Tls(_getClient, timeout);
                Trace?.Invoke("GET leg TLS done");
                var head = new StringBuilder();
                head.Append("GET ").Append(_path).Append(" HTTP/1.1\r\nHost: ").Append(_login.Host)
                    .Append("\r\nx-sessioncookie: ").Append(cookie)
                    .Append("\r\nAccept: application/x-rtsp-tunnelled\r\nPragma: no-cache\r\nCache-Control: no-cache\r\n");
                if (httpAuth != null) head.Append("Authorization: ").Append(httpAuth.Authorization("GET", _path, _login.User, _login.Password, allowQop: true)).Append("\r\n");
                head.Append("\r\n");
                byte[] bytes = Encoding.ASCII.GetBytes(head.ToString());
                get.Write(bytes, 0, bytes.Length);
                get.Flush();
                _in = new ByteReader(get);
                string status = _in.ReadLine() ?? throw new RtspException("the camera closed the tunnel");
                var headers = ReadHeaders(_in);
                int code = ParseStatus(status);
                Trace?.Invoke("GET leg answered " + status);
                if (code == 401 && attempt == 0 && headers.TryGetValue("WWW-Authenticate", out string? www) && DigestChallenge.Parse(www) is DigestChallenge c)
                {
                    httpAuth = c;
                    _in.Dispose();
                    _getClient.Dispose();
                    continue;
                }

                if (code != 200) throw new RtspException("the camera refused the stream tunnel: " + status + (code == 401 ? " (check the login)" : string.Empty));
                break;
            }

            _postClient = new TcpClient { NoDelay = true };
            ConnectWithTimeout(_postClient, timeout);
            _post = Tls(_postClient, timeout);
            var post = new StringBuilder();
            post.Append("POST ").Append(_path).Append(" HTTP/1.1\r\nHost: ").Append(_login.Host)
                .Append("\r\nx-sessioncookie: ").Append(cookie)
                .Append("\r\nContent-Type: application/x-rtsp-tunnelled\r\nPragma: no-cache\r\nCache-Control: no-cache\r\n")
                .Append("Content-Length: 32767\r\nExpires: Sun, 9 Jan 1972 00:00:00 GMT\r\n");
            if (httpAuth != null) post.Append("Authorization: ").Append(httpAuth.Authorization("POST", _path, _login.User, _login.Password, allowQop: true)).Append("\r\n");
            post.Append("\r\n");
            byte[] p = Encoding.ASCII.GetBytes(post.ToString());
            _post.Write(p, 0, p.Length);
            _post.Flush();
            Trace?.Invoke("POST leg open");
        }

        private void ConnectWithTimeout(TcpClient client, TimeSpan timeout)
        {
            client.ReceiveTimeout = (int)timeout.TotalMilliseconds;
            client.SendTimeout = (int)timeout.TotalMilliseconds;
            Task task = client.ConnectAsync(_login.Host, _login.Port);
            try
            {
                if (!task.Wait(timeout)) throw new RtspException("no answer from " + _login.Host + ":" + _login.Port);
            }
            catch (AggregateException ex) when (ex.InnerException != null)
            {
                throw new RtspException("cannot connect to " + _login.Host + ":" + _login.Port + ": " + ex.InnerException.Message);
            }
        }

        private SslStream Tls(TcpClient client, TimeSpan timeout)
        {
            var ssl = new SslStream(client.GetStream(), false, BoschLogin.AcceptCameraCertificate);
            ssl.ReadTimeout = (int)timeout.TotalMilliseconds;
            ssl.WriteTimeout = (int)timeout.TotalMilliseconds;
            ssl.AuthenticateAsClient(_login.Host, null, SslProtocols.Tls12, checkCertificateRevocation: false);
            return ssl;
        }

        private RtspResponse WaitFor(int cseq)
        {
            while (true)
            {
                object? item = ReadItem();
                if (item == null) throw new RtspException("the camera closed the stream tunnel");
                if (item is InterleavedPacket p)
                {
                    _early.Enqueue(p);
                    continue;
                }

                var r = (RtspResponse)item;
                if (int.TryParse(r.Header("CSeq"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int got) && got != cseq) continue;
                r.CSeq = cseq;
                return r;
            }
        }

        /// <summary>Reads one RTSP reply or one interleaved packet from the GET leg; null at end of stream.</summary>
        private object? ReadItem()
        {
            ByteReader input = _in ?? throw new ObjectDisposedException(nameof(RtspTunnel));
            while (true)
            {
                int b = input.ReadByte();
                if (b < 0) return null;
                if (b == '$')
                {
                    int channel = input.ReadByte();
                    int hi = input.ReadByte(), lo = input.ReadByte();
                    if (channel < 0 || hi < 0 || lo < 0) return null;
                    byte[] data = new byte[(hi << 8) | lo];
                    if (!input.ReadExactly(data, 0, data.Length)) return null;
                    return new InterleavedPacket(channel, data);
                }

                if (b == 'R')
                {
                    string rest = input.ReadLine() ?? string.Empty;
                    string statusLine = "R" + rest;
                    var r = new RtspResponse { StatusLine = statusLine, Status = ParseStatus(statusLine) };
                    foreach (KeyValuePair<string, string> h in ReadHeaders(input)) r.Headers[h.Key] = h.Value;
                    if (int.TryParse(r.Header("Content-Length"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n > 0)
                    {
                        byte[] body = new byte[n];
                        if (!input.ReadExactly(body, 0, n)) return null;
                        r.Body = Encoding.UTF8.GetString(body);
                    }

                    return r;
                }

                // Anything else is out of step (should not happen); skip to the next '$' or 'R'.
            }
        }

        private static Dictionary<string, string> ReadHeaders(ByteReader input)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                string? line = input.ReadLine();
                if (string.IsNullOrEmpty(line)) return headers;
                int colon = line!.IndexOf(':');
                if (colon <= 0) continue;
                string key = line.Substring(0, colon).Trim();
                string value = line.Substring(colon + 1).Trim();
                headers[key] = headers.TryGetValue(key, out string? existing) ? existing + ", " + value : value;
            }
        }

        private static int ParseStatus(string statusLine)
        {
            string[] parts = statusLine.Split(' ');
            return parts.Length > 1 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int code) ? code : 0;
        }

        /// <summary>A small buffered reader for a stream that mixes text lines and binary data.</summary>
        private sealed class ByteReader : IDisposable
        {
            private readonly Stream _stream;
            private readonly byte[] _buffer = new byte[65536];
            private int _pos;
            private int _len;

            public ByteReader(Stream stream)
            {
                _stream = stream;
            }

            public int ReadByte()
            {
                if (_pos == _len && !Fill()) return -1;
                return _buffer[_pos++];
            }

            public bool ReadExactly(byte[] target, int offset, int count)
            {
                while (count > 0)
                {
                    if (_pos == _len && !Fill()) return false;
                    int n = Math.Min(count, _len - _pos);
                    Buffer.BlockCopy(_buffer, _pos, target, offset, n);
                    _pos += n;
                    offset += n;
                    count -= n;
                }

                return true;
            }

            /// <summary>A line without its CR LF; null at end of stream.</summary>
            public string? ReadLine()
            {
                var sb = new StringBuilder();
                while (true)
                {
                    int b = ReadByte();
                    if (b < 0) return sb.Length > 0 ? sb.ToString() : null;
                    if (b == '\n') return sb.ToString().TrimEnd('\r');
                    sb.Append((char)b);
                    if (sb.Length > 8192) throw new RtspException("line too long in the camera's reply");
                }
            }

            public void Dispose() => _stream.Dispose();

            private bool Fill()
            {
                _pos = 0;
                _len = _stream.Read(_buffer, 0, _buffer.Length);
                return _len > 0;
            }
        }
    }
}
