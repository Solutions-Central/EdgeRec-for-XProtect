using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

namespace EdgeRecBosch.Client
{
    /// <summary>Where a camera is and how to log in. Everything goes over HTTPS (Bosch cameras often have HTTP and RTSP off).</summary>
    public sealed class BoschLogin
    {
        public BoschLogin(string host, string user, string password, int port = 443)
        {
            Host = host;
            User = user;
            Password = password;
            Port = port;
        }

        public string Host { get; }

        public int Port { get; }

        public string User { get; }

        public string Password { get; }

        public string BaseUrl => Port == 443 ? "https://" + Host : "https://" + Host + ":" + Port;

        /// <summary>
        /// Cameras use self-signed certificates, so any certificate is accepted (as XProtect's own drivers do). The traffic
        /// is still encrypted; the camera's identity rests on the digest login, which never sends the password.
        /// </summary>
        internal static bool AcceptCameraCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors) => true;

        internal HttpClient CreateHttpClient(TimeSpan timeout)
        {
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (request, cert, chain, errors) => true,
                Credentials = new CredentialCache { { new Uri(BaseUrl), "Digest", new NetworkCredential(User, Password) } },
                PreAuthenticate = true,
                UseProxy = false,
            };
            var http = new HttpClient(handler) { Timeout = timeout };

            // .NET Framework otherwise sends "Expect: 100-continue" and waits for an answer the camera never gives.
            http.DefaultRequestHeaders.ExpectContinue = false;
            return http;
        }
    }

    /// <summary>HTTP and RTSP digest authentication (RFC 2617, MD5, with or without qop=auth).</summary>
    internal sealed class DigestChallenge
    {
        private static readonly Regex Param = new Regex("(\\w+)\\s*=\\s*(?:\"([^\"]*)\"|([^,\\s]*))", RegexOptions.Compiled);
        private readonly Dictionary<string, string> _p;
        private int _nc;

        private DigestChallenge(Dictionary<string, string> p)
        {
            _p = p;
        }

        /// <summary>Reads a WWW-Authenticate header; null if it is not a digest challenge.</summary>
        public static DigestChallenge? Parse(string? header)
        {
            if (header == null) return null;
            int i = header.IndexOf("Digest", StringComparison.OrdinalIgnoreCase);
            if (i < 0) return null;
            var p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in Param.Matches(header.Substring(i + 6)))
            {
                p[m.Groups[1].Value] = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            }

            return p.ContainsKey("nonce") ? new DigestChallenge(p) : null;
        }

        /// <summary>The Authorization header value for one request.</summary>
        public string Authorization(string method, string uri, string user, string password, bool allowQop)
        {
            string realm = Get("realm"), nonce = Get("nonce");
            string ha1 = Md5(user + ":" + realm + ":" + password);
            string ha2 = Md5(method + ":" + uri);
            var sb = new StringBuilder();
            sb.Append("Digest username=\"").Append(user)
              .Append("\", realm=\"").Append(realm)
              .Append("\", nonce=\"").Append(nonce)
              .Append("\", uri=\"").Append(uri).Append('"');
            bool qop = allowQop && Get("qop").Split(',').Any(q => q.Trim().Equals("auth", StringComparison.OrdinalIgnoreCase));
            if (qop)
            {
                string nc = (++_nc).ToString("x8");
                string cnonce = Guid.NewGuid().ToString("N").Substring(0, 16);
                sb.Append(", response=\"").Append(Md5(ha1 + ":" + nonce + ":" + nc + ":" + cnonce + ":auth:" + ha2))
                  .Append("\", qop=auth, nc=").Append(nc).Append(", cnonce=\"").Append(cnonce).Append('"');
            }
            else
            {
                sb.Append(", response=\"").Append(Md5(ha1 + ":" + nonce + ":" + ha2)).Append('"');
            }

            if (_p.TryGetValue("opaque", out string? opaque)) sb.Append(", opaque=\"").Append(opaque).Append('"');
            sb.Append(", algorithm=MD5");
            return sb.ToString();
        }

        private string Get(string key) => _p.TryGetValue(key, out string? v) ? v : string.Empty;

        private static string Md5(string s)
        {
            using (MD5 md5 = MD5.Create())
            {
                byte[] h = md5.ComputeHash(Encoding.UTF8.GetBytes(s));
                var sb = new StringBuilder(32);
                foreach (byte b in h) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
