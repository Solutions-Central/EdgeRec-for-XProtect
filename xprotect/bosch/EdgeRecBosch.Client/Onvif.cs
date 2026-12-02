using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Xml.Linq;

namespace EdgeRecBosch.Client
{
    public sealed class DeviceInfo
    {
        public string Manufacturer { get; set; } = string.Empty;

        public string Model { get; set; } = string.Empty;

        public string FirmwareVersion { get; set; } = string.Empty;

        public string SerialNumber { get; set; } = string.Empty;

        public string HardwareId { get; set; } = string.Empty;
    }

    /// <summary>One media profile: a video encoder (with its stream URL) plus the metadata configuration.</summary>
    public sealed class StreamProfile
    {
        public string Token { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public string EncoderToken { get; set; } = string.Empty;

        public string Encoding { get; set; } = string.Empty;

        public int Width { get; set; }

        public int Height { get; set; }

        public double FrameRate { get; set; }

        public int BitrateKbps { get; set; }

        public int GovLength { get; set; }

        public bool HasMetadata { get; set; }

        public override string ToString() =>
            string.Format(CultureInfo.InvariantCulture, "{0} {1}: {2} {3}x{4} {5:0.##} fps {6} kbit/s GOV {7}{8}",
                Token, Name, Encoding, Width, Height, FrameRate, BitrateKbps, GovLength, HasMetadata ? " +metadata" : string.Empty);
    }

    public sealed class RecordingInfo
    {
        public string Token { get; set; } = string.Empty;

        public DateTime? EarliestUtc { get; set; }

        public DateTime? LatestUtc { get; set; }

        public string Status { get; set; } = string.Empty;
    }

    /// <summary>A stretch of time, UTC.</summary>
    public sealed class TimeRange
    {
        public TimeRange(DateTime startUtc, DateTime endUtc)
        {
            StartUtc = startUtc;
            EndUtc = endUtc;
        }

        public DateTime StartUtc { get; }

        public DateTime EndUtc { get; }

        public override string ToString() => StartUtc.ToString("yyyy-MM-dd HH:mm:ss'Z'") + " .. " + EndUtc.ToString("HH:mm:ss'Z'");
    }

    public sealed class OnvifFaultException : Exception
    {
        public OnvifFaultException(string message)
            : base(message)
        {
        }
    }

    /// <summary>
    /// ONVIF over HTTPS with a WS-Security UsernameToken (password digest). The token's time comes from the camera's
    /// clock (read once without a login), so a camera whose clock is off still accepts it.
    /// </summary>
    public sealed partial class OnvifClient : IDisposable
    {
        public const string Device = "/onvif/device_service";
        public const string Media2 = "/onvif/media2_service";
        public const string Recording = "/onvif/recording_service";
        public const string Search = "/onvif/search_service";
        public const string Replay = "/onvif/replay_service";

        private const string Namespaces =
            "xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\" xmlns:tds=\"http://www.onvif.org/ver10/device/wsdl\" " +
            "xmlns:tr2=\"http://www.onvif.org/ver20/media/wsdl\" xmlns:trc=\"http://www.onvif.org/ver10/recording/wsdl\" " +
            "xmlns:tse=\"http://www.onvif.org/ver10/search/wsdl\" xmlns:trp=\"http://www.onvif.org/ver10/replay/wsdl\" " +
            "xmlns:tt=\"http://www.onvif.org/ver10/schema\"";

        private readonly BoschLogin _login;
        private readonly HttpClient _http;
        private TimeSpan? _clockOffset;

        public OnvifClient(BoschLogin login)
        {
            _login = login;
            _http = login.CreateHttpClient(TimeSpan.FromSeconds(20));
        }

        /// <summary>Camera clock minus this computer's clock (known after the first call).</summary>
        public TimeSpan ClockOffset => _clockOffset ?? TimeSpan.Zero;

        public void Dispose() => _http.Dispose();

        public DeviceInfo GetDeviceInformation()
        {
            XElement r = Call(Device, "<tds:GetDeviceInformation/>");
            return new DeviceInfo
            {
                Manufacturer = Text(r, "Manufacturer"),
                Model = Text(r, "Model"),
                FirmwareVersion = Text(r, "FirmwareVersion"),
                SerialNumber = Text(r, "SerialNumber"),
                HardwareId = Text(r, "HardwareId"),
            };
        }

        /// <summary>The camera's UTC clock (no login needed).</summary>
        public DateTime GetCameraUtc()
        {
            XElement r = Call(Device, "<tds:GetSystemDateAndTime/>", secure: false);
            XElement? utc = r.Descendants().FirstOrDefault(e => e.Name.LocalName == "UTCDateTime");
            if (utc == null) throw new OnvifFaultException("GetSystemDateAndTime: no UTCDateTime");
            int Part(string name) => int.Parse(Text(utc, name), CultureInfo.InvariantCulture);
            return new DateTime(Part("Year"), Part("Month"), Part("Day"), Part("Hour"), Part("Minute"), Part("Second"), DateTimeKind.Utc);
        }

        public IReadOnlyList<StreamProfile> GetProfiles()
        {
            XElement r = Call(Media2, "<tr2:GetProfiles><tr2:Type>All</tr2:Type></tr2:GetProfiles>");
            var list = new List<StreamProfile>();
            foreach (XElement p in r.Elements().Where(e => e.Name.LocalName == "Profiles"))
            {
                XElement? enc = Child(p, "Configurations") is XElement cfg ? Child(cfg, "VideoEncoder") : null;
                XElement? res = enc == null ? null : Child(enc, "Resolution");
                XElement? rate = enc == null ? null : Child(enc, "RateControl");
                list.Add(new StreamProfile
                {
                    Token = (string?)p.Attribute("token") ?? string.Empty,
                    Name = Text(p, "Name", deep: false),
                    EncoderToken = (string?)enc?.Attribute("token") ?? string.Empty,
                    Encoding = enc == null ? string.Empty : Text(enc, "Encoding", deep: false),
                    Width = res == null ? 0 : Int(Text(res, "Width")),
                    Height = res == null ? 0 : Int(Text(res, "Height")),
                    FrameRate = rate == null ? 0 : Double(Text(rate, "FrameRateLimit")),
                    BitrateKbps = rate == null ? 0 : Int(Text(rate, "BitrateLimit")),
                    GovLength = Int((string?)enc?.Attribute("GovLength")),
                    HasMetadata = Child(p, "Configurations") is XElement c2 && Child(c2, "Metadata") != null,
                });
            }

            return list;
        }

        /// <summary>The profile's live stream as a path on the camera's HTTPS port (RTSP tunnelled through HTTPS).</summary>
        public string GetStreamPath(string profileToken)
        {
            XElement r = Call(Media2, "<tr2:GetStreamUri><tr2:Protocol>RtspOverHttp</tr2:Protocol><tr2:ProfileToken>" + Escape(profileToken) + "</tr2:ProfileToken></tr2:GetStreamUri>");
            return PathOf(Text(r, "Uri"));
        }

        /// <summary>The SD card recording's replay stream as a path on the camera's HTTPS port.</summary>
        public string GetReplayPath(string recordingToken)
        {
            XElement r = Call(Replay,
                "<trp:GetReplayUri><trp:StreamSetup><tt:Stream>RTP-Unicast</tt:Stream><tt:Transport><tt:Protocol>RTSP</tt:Protocol></tt:Transport></trp:StreamSetup>" +
                "<trp:RecordingToken>" + Escape(recordingToken) + "</trp:RecordingToken></trp:GetReplayUri>");
            return PathOf(Text(r, "Uri"));
        }

        public IReadOnlyList<string> GetRecordingTokens() => GetRecordingVideoTracks().Select(kv => kv.Key).ToList();

        /// <summary>Each recording's token with the token of its video track (empty if it has none).</summary>
        public IReadOnlyList<KeyValuePair<string, string>> GetRecordingVideoTracks()
        {
            XElement r = Call(Recording, "<trc:GetRecordings/>");
            var list = new List<KeyValuePair<string, string>>();
            foreach (XElement item in r.Elements().Where(e => e.Name.LocalName == "RecordingItem"))
            {
                string video = item.Descendants().Where(e => e.Name.LocalName == "Track")
                    .Where(t => Text(t, "TrackType") == "Video")
                    .Select(t => Text(t, "TrackToken", deep: false))
                    .FirstOrDefault() ?? string.Empty;
                list.Add(new KeyValuePair<string, string>(Text(item, "RecordingToken", deep: false), video));
            }

            return list;
        }

        public RecordingInfo GetRecordingInformation(string recordingToken)
        {
            XElement r = Call(Search, "<tse:GetRecordingInformation><tse:RecordingToken>" + Escape(recordingToken) + "</tse:RecordingToken></tse:GetRecordingInformation>");
            return new RecordingInfo
            {
                Token = recordingToken,
                EarliestUtc = Time(Text(r, "EarliestRecording")),
                LatestUtc = Time(Text(r, "LatestRecording")),
                Status = Text(r, "RecordingStatus"),
            };
        }

        /// <summary>
        /// When a recording track holds data between fromUtc and toUtc, from the camera's recording history
        /// (tns1:RecordingHistory/Track/State: IsDataPresent true = data starts, false = data stops).
        /// </summary>
        public IReadOnlyList<TimeRange> FindRecordedRanges(string recordingToken, string trackToken, DateTime fromUtc, DateTime toUtc, int maxMatches = 2000)
        {
            XElement start = Call(Search,
                "<tse:FindEvents><tse:StartPoint>" + Iso(fromUtc) + "</tse:StartPoint><tse:EndPoint>" + Iso(toUtc) + "</tse:EndPoint>" +
                "<tse:Scope><tt:IncludedRecordings>" + Escape(recordingToken) + "</tt:IncludedRecordings></tse:Scope>" +
                "<tse:SearchFilter><tt:TopicExpression Dialect=\"http://www.onvif.org/ver10/tev/topicExpression/ConcreteSet\">tns1:RecordingHistory/Track/State</tt:TopicExpression></tse:SearchFilter>" +
                "<tse:IncludeStartState>true</tse:IncludeStartState><tse:MaxMatches>" + maxMatches + "</tse:MaxMatches><tse:KeepAliveTime>PT30S</tse:KeepAliveTime></tse:FindEvents>");
            string token = Text(start, "SearchToken");
            var changes = new List<KeyValuePair<DateTime, bool>>();
            try
            {
                for (int round = 0; round < 200; round++)
                {
                    XElement r = Call(Search,
                        "<tse:GetEventSearchResults><tse:SearchToken>" + Escape(token) + "</tse:SearchToken><tse:MinResults>1</tse:MinResults>" +
                        "<tse:MaxResults>200</tse:MaxResults><tse:WaitTime>PT5S</tse:WaitTime></tse:GetEventSearchResults>");
                    foreach (XElement result in r.Descendants().Where(e => e.Name.LocalName == "Result"))
                    {
                        if (Text(result, "TrackToken") != trackToken) continue;
                        DateTime? t = Time(Text(result, "Time"));
                        XElement? item = result.Descendants().FirstOrDefault(e => e.Name.LocalName == "SimpleItem" && (string?)e.Attribute("Name") == "IsDataPresent");
                        if (t == null || item == null) continue;
                        changes.Add(new KeyValuePair<DateTime, bool>(t.Value, string.Equals((string?)item.Attribute("Value"), "true", StringComparison.OrdinalIgnoreCase)));
                    }

                    if (Text(r, "SearchState") == "Completed") break;
                }
            }
            finally
            {
                try
                {
                    Call(Search, "<tse:EndSearch><tse:SearchToken>" + Escape(token) + "</tse:SearchToken></tse:EndSearch>");
                }
                catch (Exception)
                {
                    // the camera ends searches on its own after KeepAliveTime
                }
            }

            var ranges = new List<TimeRange>();
            DateTime? open = null;
            foreach (KeyValuePair<DateTime, bool> c in changes.OrderBy(c => c.Key))
            {
                if (c.Value && open == null) open = c.Key;
                else if (!c.Value && open != null)
                {
                    if (c.Key > open.Value) ranges.Add(new TimeRange(open.Value, c.Key));
                    open = null;
                }
            }

            // A recording still running has no end yet: it reaches the camera's present, not the end of the search.
            DateTime openEnd = DateTime.UtcNow + ClockOffset;
            if (openEnd > toUtc) openEnd = toUtc;
            if (open != null && openEnd > open.Value) ranges.Add(new TimeRange(open.Value, openEnd));
            return ranges;
        }

        /// <summary>Sends one SOAP request and returns the response body's first element; throws on a SOAP fault.</summary>
        public XElement Call(string service, string body, bool secure = true)
        {
            if (secure && _clockOffset == null) SyncClock();
            string envelope = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><s:Envelope " + Namespaces + ">" +
                (secure ? SecurityHeader() : string.Empty) + "<s:Body>" + body + "</s:Body></s:Envelope>";
            using (var content = new StringContent(envelope, Encoding.UTF8, "application/soap+xml"))
            using (HttpResponseMessage response = _http.PostAsync(_login.BaseUrl + service, content).GetAwaiter().GetResult())
            {
                string text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                XDocument doc;
                try
                {
                    doc = XDocument.Parse(text);
                }
                catch (Exception)
                {
                    throw new OnvifFaultException(service + ": HTTP " + (int)response.StatusCode + " " + response.ReasonPhrase);
                }

                XElement? bodyElement = doc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Body");
                XElement? first = bodyElement?.Elements().FirstOrDefault();
                if (first == null) throw new OnvifFaultException(service + ": empty response, HTTP " + (int)response.StatusCode);
                if (first.Name.LocalName == "Fault")
                {
                    string reason = Text(first, "Text");
                    string sub = string.Join(" ", first.Descendants().Where(e => e.Name.LocalName == "Value").Select(e => e.Value));
                    throw new OnvifFaultException(service + ": " + (reason.Length > 0 ? reason : "fault") + " (" + sub + ")");
                }

                return first;
            }
        }

        private void SyncClock()
        {
            try
            {
                DateTime before = DateTime.UtcNow;
                DateTime camera = GetCameraUtc();
                DateTime after = DateTime.UtcNow;
                _clockOffset = camera - (before + TimeSpan.FromTicks((after - before).Ticks / 2));
            }
            catch (Exception)
            {
                _clockOffset = TimeSpan.Zero;
            }
        }

        private string SecurityHeader()
        {
            byte[] nonce = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(nonce);
            string created = (DateTime.UtcNow + ClockOffset).ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            byte[] createdBytes = Encoding.UTF8.GetBytes(created);
            byte[] passwordBytes = Encoding.UTF8.GetBytes(_login.Password);
            byte[] all = new byte[nonce.Length + createdBytes.Length + passwordBytes.Length];
            Buffer.BlockCopy(nonce, 0, all, 0, nonce.Length);
            Buffer.BlockCopy(createdBytes, 0, all, nonce.Length, createdBytes.Length);
            Buffer.BlockCopy(passwordBytes, 0, all, nonce.Length + createdBytes.Length, passwordBytes.Length);
            string digest;
            using (SHA1 sha1 = SHA1.Create()) digest = Convert.ToBase64String(sha1.ComputeHash(all));
            return "<s:Header><Security s:mustUnderstand=\"1\" xmlns=\"http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd\">" +
                "<UsernameToken><Username>" + Escape(_login.User) + "</Username>" +
                "<Password Type=\"http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-username-token-profile-1.0#PasswordDigest\">" + digest + "</Password>" +
                "<Nonce EncodingType=\"http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-soap-message-security-1.0#Base64Binary\">" + Convert.ToBase64String(nonce) + "</Nonce>" +
                "<Created xmlns=\"http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd\">" + created + "</Created>" +
                "</UsernameToken></Security></s:Header>";
        }

        internal static string Iso(DateTime utc) => utc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        private static DateTime? Time(string text) =>
            DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime t)
                ? DateTime.SpecifyKind(t, DateTimeKind.Utc)
                : (DateTime?)null;

        /// <summary>"https://host/rtsp_tunnel?a=1&amp;b=2" -> "/rtsp_tunnel?a=1&amp;b=2" (the camera may report port 0 or its own address).</summary>
        private static string PathOf(string uri)
        {
            if (string.IsNullOrEmpty(uri)) throw new OnvifFaultException("the camera returned no stream URI");
            int scheme = uri.IndexOf("://", StringComparison.Ordinal);
            int slash = scheme < 0 ? 0 : uri.IndexOf('/', scheme + 3);
            return slash < 0 ? "/" : uri.Substring(slash);
        }

        private static XElement? Child(XElement e, string localName) => e.Elements().FirstOrDefault(c => c.Name.LocalName == localName);

        private static string Text(XElement e, string localName, bool deep = true)
        {
            XElement? found = deep
                ? e.Descendants().FirstOrDefault(d => d.Name.LocalName == localName)
                : e.Elements().FirstOrDefault(d => d.Name.LocalName == localName);
            return found?.Value.Trim() ?? string.Empty;
        }

        private static int Int(string? s) =>
            int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v
            : double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? (int)Math.Round(d) : 0;

        private static double Double(string? s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;

        private static string Escape(string s) => System.Security.SecurityElement.Escape(s) ?? string.Empty;
    }
}
