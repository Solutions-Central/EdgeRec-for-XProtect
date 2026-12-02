using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace EdgeRec.Plugin
{
    /// <summary>A published EdgeRec for XProtect release and its EdgeRec Axis camera app package.</summary>
    public sealed class Release
    {
        public string Tag { get; set; }

        public Version Version { get; set; }

        public string PageUrl { get; set; }

        public string PackageName { get; set; }

        public string PackageUrl { get; set; }

        public DateTime? Published { get; set; }
    }

    /// <summary>
    /// Releases of EdgeRec for XProtect on GitHub (github.com/Solutions-Central/EdgeRec-for-XProtect). The Management Client downloads
    /// from here and hands the package to the recording servers, which may have no internet access.
    /// </summary>
    public static class ReleaseFeed
    {
        public const string Repository = "Solutions-Central/EdgeRec-for-XProtect";

        private static readonly Regex PackageFile = new Regex(@"^(?:EdgeRec_for_XProtect|XProtect_EdgeRec_Axis)_(\d+)_(\d+)_(\d+)_aarch64\.eap$", RegexOptions.IgnoreCase);

        /// <summary>
        /// A release that <see cref="Latest"/> returns instead of asking GitHub: for screenshots with sample data
        /// (EdgeRec.XpCheck ui --demo). Never set in the Management Client.
        /// </summary>
        public static Release Fixed { get; set; }

        /// <summary>The latest release that has a camera app package.</summary>
        public static Release Latest()
        {
            if (Fixed != null) return Fixed;
            using (HttpClient http = NewClient())
            {
                string text = http.GetStringAsync("https://api.github.com/repos/" + Repository + "/releases/latest").GetAwaiter().GetResult();
                var release = new JavaScriptSerializer().DeserializeObject(text) as Dictionary<string, object>
                    ?? throw new InvalidOperationException("Unexpected answer from GitHub.");
                foreach (Dictionary<string, object> asset in ((release.TryGetValue("assets", out object a) ? a as IEnumerable : null) ?? new object[0]).OfType<Dictionary<string, object>>())
                {
                    string name = asset.TryGetValue("name", out object n) ? n as string : null;
                    Match m = PackageFile.Match(name ?? string.Empty);
                    if (!m.Success) continue;
                    return new Release
                    {
                        Tag = release.TryGetValue("tag_name", out object t) ? t as string : null,
                        Version = new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)),
                        PageUrl = release.TryGetValue("html_url", out object h) ? h as string : null,
                        PackageName = name,
                        PackageUrl = asset.TryGetValue("browser_download_url", out object u) ? u as string : null,
                        Published = release.TryGetValue("published_at", out object pa) && DateTime.TryParse(pa as string, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out DateTime published) ? published.ToLocalTime() : (DateTime?)null,
                    };
                }

                throw new InvalidOperationException("The latest release on GitHub has no camera app package.");
            }
        }

        public static byte[] Download(Release release)
        {
            using (HttpClient http = NewClient())
            {
                return http.GetByteArrayAsync(release.PackageUrl).GetAwaiter().GetResult();
            }
        }

        private static HttpClient NewClient()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("EdgeRec-ManagementClient");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return http;
        }
    }
}
