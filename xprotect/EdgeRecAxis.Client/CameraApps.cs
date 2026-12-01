using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;
using XpMetadata.Reading;

namespace EdgeRecAxis.Client
{
    /// <summary>An app (ACAP) installed on the camera, as VAPIX applications/list.cgi reports it.</summary>
    public sealed class CameraApp
    {
        public string Name { get; set; } = string.Empty;

        public string NiceName { get; set; } = string.Empty;

        public string Vendor { get; set; } = string.Empty;

        public string Version { get; set; } = string.Empty;

        /// <summary>"Running", "Stopped" or "Idle".</summary>
        public string Status { get; set; } = string.Empty;

        public bool IsRunning => string.Equals(Status, "Running", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The camera's app platform, through the documented VAPIX Application API (needs an administrator login).</summary>
    public sealed partial class EdgeRecAxisClient
    {
        /// <summary>The apps installed on the camera.</summary>
        public IReadOnlyList<CameraApp> GetApps()
        {
            using HttpResponseMessage response = Send(() => _http.GetAsync(new Uri(_root, "axis-cgi/applications/list.cgi")));
            XElement reply = XElement.Parse(ReadText(response));
            return reply.Elements("application").Select(a => new CameraApp
            {
                Name = (string?)a.Attribute("Name") ?? string.Empty,
                NiceName = (string?)a.Attribute("NiceName") ?? string.Empty,
                Vendor = (string?)a.Attribute("Vendor") ?? string.Empty,
                Version = (string?)a.Attribute("Version") ?? string.Empty,
                Status = (string?)a.Attribute("Status") ?? string.Empty,
            }).ToList();
        }

        /// <summary>
        /// Installs an app from its .eap package, or upgrades it in place (its saved settings are kept). The camera checks
        /// the package (CPU architecture, AXIS OS version, signature) and refuses one it cannot run; the camera's reason is
        /// in the exception.
        /// </summary>
        public void InstallApp(byte[] package, string fileName)
        {
            // Encoded the way curl -F does it. The camera's upload parser found no file in .NET's default encoding
            // (quoted boundary, unquoted field names, an extra filename* parameter): "Upload failed: ''", Error: 3.
            string boundary = "EdgeRecAxis" + Guid.NewGuid().ToString("N");
            using var form = new MultipartFormDataContent(boundary);
            form.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=" + boundary);
            var file = new ByteArrayContent(package);
            file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            file.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
            {
                Name = "\"packfil\"",
                FileName = "\"" + fileName + "\"",
            };
            form.Add(file);

            // Installing takes a while on the camera; the reply comes when it is done.
            using var http = new HttpClient(NewHandler(_credential)) { Timeout = TimeSpan.FromMinutes(3) };
            http.DefaultRequestHeaders.ExpectContinue = false;
            using HttpResponseMessage response = Send(() => http.PostAsync(new Uri(_root, "axis-cgi/applications/upload.cgi"), form));
            string text = ReadText(response).Trim();
            if (!text.StartsWith("OK", StringComparison.Ordinal))
                throw new EdgeHttpException(HttpStatusCode.BadRequest, "the camera refused the app package (" + text + ")");
        }

        /// <summary>Starts, stops, restarts or removes an app.</summary>
        public void ControlApp(string action, string appName)
        {
            string query = "axis-cgi/applications/control.cgi?action=" + Uri.EscapeDataString(action) + "&package=" + Uri.EscapeDataString(appName);
            using HttpResponseMessage response = Send(() => _http.GetAsync(new Uri(_root, query)));
            string text = ReadText(response).Trim();
            if (!text.StartsWith("OK", StringComparison.Ordinal))
                throw new EdgeHttpException(HttpStatusCode.BadRequest, "the camera refused to " + action + " " + appName + " (" + text + ")");
        }

        /// <summary>A setting of the camera's app platform, e.g. "AllowUnsigned"; null if the camera does not say.</summary>
        public string? GetAppSetting(string name)
        {
            try
            {
                string query = "axis-cgi/applications/config.cgi?action=get&name=" + Uri.EscapeDataString(name);
                using HttpResponseMessage response = Send(() => _http.GetAsync(new Uri(_root, query)));
                XElement reply = XElement.Parse(ReadText(response));
                return reply.Descendants("param")
                    .Where(p => string.Equals((string?)p.Attribute("name"), name, StringComparison.OrdinalIgnoreCase))
                    .Select(p => (string?)p.Attribute("value"))
                    .FirstOrDefault();
            }
            catch (EdgeAuthException)
            {
                throw;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>The camera's CPU architecture, e.g. "aarch64" (VAPIX basic device info); null if not reported.</summary>
        public string? GetArchitecture()
        {
            const string body = "{\"apiVersion\":\"1.0\",\"method\":\"getAllProperties\"}";
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using HttpResponseMessage response = Send(() => _http.PostAsync(new Uri(_root, "axis-cgi/basicdeviceinfo.cgi"), content));
            var root = MiniJson.Parse(ReadText(response)) as Dictionary<string, object?>;
            Dictionary<string, object?>? props = root == null ? null : MiniJson.GetObject(MiniJson.GetObject(root, "data") ?? root, "propertyList");
            return props == null ? null : MiniJson.GetString(props, "Architecture");
        }

        private static string ReadText(HttpResponseMessage response) =>
            response.Content.ReadAsStringAsync().ConfigureAwait(false).GetAwaiter().GetResult();
    }
}
