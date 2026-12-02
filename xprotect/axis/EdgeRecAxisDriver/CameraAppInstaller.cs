using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using EdgeRecAxis.Client;
using VideoOS.Platform.DriverFramework.Utilities;

namespace EdgeRecAxisDriver
{
    /// <summary>
    /// Puts EdgeRec Axis on the camera. The driver ships the app package (EdgeRec_for_XProtect_&lt;version&gt;_&lt;arch&gt;.eap; before 0.10, XProtect_EdgeRec_Axis_...
    /// next to EdgeRecAxisDriver.dll). On every connect: if the camera does not have the app, or has an older version,
    /// the package is installed (an upgrade keeps the app's saved settings and recordings); if the app is stopped, it is
    /// started. Uses the camera's VAPIX Application API with the hardware's login, which must be an administrator.
    /// It never changes camera security settings: a camera that does not allow unsigned apps refuses a development
    /// build, and the error says so.
    /// </summary>
    internal static class CameraAppInstaller
    {
        public const string AppName = "edgerec_axis";

        private static readonly TimeSpan ApiWait = TimeSpan.FromSeconds(60);

        private static readonly Regex PackageFile =
            new Regex(@"^(?:EdgeRec_for_XProtect|XProtect_EdgeRec_Axis)_(\d+)_(\d+)_(\d+)_([A-Za-z0-9]+)\.eap$", RegexOptions.IgnoreCase);

        /// <summary>Makes sure the camera runs EdgeRec Axis, at least the version shipped with the driver.</summary>
        public static void Ensure(EdgeRecAxisClient client)
        {
            CameraApp app = client.GetApps().FirstOrDefault(a => a.Name == AppName);
            List<Package> packages = Packages();
            Version installed = app == null ? null : ParseVersion(app.Version);
            Version shipped = packages.Count == 0 ? null : packages.Max(p => p.Version);
            bool changed = false;

            if (shipped != null && (installed == null || installed < shipped))
            {
                string arch = client.GetArchitecture();
                Package package = packages
                    .Where(p => arch == null || string.Equals(p.Arch, arch, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(p => p.Version)
                    .FirstOrDefault();
                if (package == null)
                {
                    throw new InvalidOperationException(
                        $"the camera's CPU is {arch}; this driver ships EdgeRec Axis for {string.Join(", ", packages.Select(p => p.Arch).Distinct())} only");
                }

                if (installed == null || installed < package.Version)
                {
                    try
                    {
                        Install(client, package, app);
                        changed = true;
                    }
                    catch (Exception ex) when (app != null && !(ex is EdgeAuthException))
                    {
                        // A failed upgrade must not take a working camera offline: keep running the installed version.
                        Toolbox.Log.LogError(nameof(CameraAppInstaller), "{0}; keeping EdgeRec Axis {1} on {2}", ex.Message, app.Version, client.Camera);
                    }

                    app = client.GetApps().FirstOrDefault(a => a.Name == AppName)
                        ?? throw new InvalidOperationException("the camera accepted EdgeRec Axis " + package.Version + " but does not list it");
                }
            }

            if (app == null)
                throw new InvalidOperationException("EdgeRec Axis is not installed on the camera, and no package for it ships with this driver");

            if (!app.IsRunning)
            {
                Toolbox.Log.LogError(nameof(CameraAppInstaller), "starting EdgeRec Axis {0} on {1} (was {2}) (not an error)", app.Version, client.Camera, app.Status);
                client.ControlApp("start", AppName);
                changed = true;
            }

            if (changed) WaitForApi(client);
        }

        /// <summary>The newest app version shipped with the driver; null if none.</summary>
        public static Version ShippedVersion()
        {
            List<Package> packages = Packages();
            return packages.Count == 0 ? null : packages.Max(p => p.Version);
        }

        /// <summary>
        /// Installs a package handed to the driver (the Management Client's update, from a release download). Only
        /// upgrades. Returns what happened, e.g. "updated 0.7.0 -> 0.7.1" or "up to date (0.7.1)".
        /// </summary>
        public static string InstallFrom(EdgeRecAxisClient client, byte[] bytes, string fileName)
        {
            Match m = PackageFile.Match(Path.GetFileName(fileName ?? string.Empty));
            if (!m.Success) throw new InvalidOperationException("not an EdgeRec Axis package: " + fileName);
            var package = new Package
            {
                Path = fileName,
                Version = new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)),
                Arch = m.Groups[4].Value,
            };
            string arch = client.GetArchitecture();
            if (arch != null && !string.Equals(arch, package.Arch, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("the camera's CPU is " + arch + "; this package is for " + package.Arch);

            CameraApp app = client.GetApps().FirstOrDefault(a => a.Name == AppName);
            Version installed = app == null ? null : ParseVersion(app.Version);
            if (installed != null && installed >= package.Version) return "up to date (" + app.Version + ")";

            Install(client, package, app, bytes);
            app = client.GetApps().FirstOrDefault(a => a.Name == AppName);
            if (app != null && !app.IsRunning) client.ControlApp("start", AppName);
            WaitForApi(client);
            return (installed == null ? "installed " : "updated " + installed + " -> ") + package.Version;
        }

        private static void Install(EdgeRecAxisClient client, Package package, CameraApp existing, byte[] bytes = null)
        {
            string what = existing == null ? "installing" : "upgrading " + existing.Version + " to";
            Toolbox.Log.LogError(nameof(CameraAppInstaller), "{0} EdgeRec Axis {1} on {2} ({3}) (not an error)",
                what, package.Version, client.Camera, Path.GetFileName(package.Path));
            try
            {
                client.InstallApp(bytes ?? File.ReadAllBytes(package.Path), Path.GetFileName(package.Path));
            }
            catch (EdgeAuthException)
            {
                throw;
            }
            catch (Exception ex)
            {
                string hint = string.Equals(client.GetAppSetting("AllowUnsigned"), "false", StringComparison.OrdinalIgnoreCase)
                    ? " The camera does not allow unsigned apps, and this EdgeRec Axis build is not signed: turn on \"Allow unsigned apps\" "
                      + "on the camera's Apps page, or use a signed release."
                    : string.Empty;
                throw new InvalidOperationException("could not install EdgeRec Axis " + package.Version + ": " + ex.Message + "." + hint, ex);
            }

            Toolbox.Log.LogError(nameof(CameraAppInstaller), "EdgeRec Axis {0} installed on {1} (not an error)", package.Version, client.Camera);
        }

        /// <summary>Waits until the app's API answers (it starts within seconds; opening a large SD card store takes a few more).</summary>
        private static void WaitForApi(EdgeRecAxisClient client)
        {
            DateTime deadline = DateTime.UtcNow + ApiWait;
            while (true)
            {
                try
                {
                    client.GetStatus();
                    return;
                }
                catch (EdgeAuthException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (DateTime.UtcNow > deadline)
                        throw new InvalidOperationException("EdgeRec Axis did not start on the camera within " + ApiWait.TotalSeconds + " s: " + ex.Message, ex);
                    Thread.Sleep(1000);
                }
            }
        }

        /// <summary>The app packages next to the driver.</summary>
        private static List<Package> Packages()
        {
            string dir = Path.GetDirectoryName(typeof(CameraAppInstaller).Assembly.Location) ?? ".";
            var result = new List<Package>();
            foreach (string path in Directory.GetFiles(dir, "*.eap"))
            {
                Match m = PackageFile.Match(Path.GetFileName(path));
                if (!m.Success) continue;
                var version = new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));
                result.Add(new Package { Path = path, Version = version, Arch = m.Groups[4].Value });
            }

            return result;
        }

        private static Version ParseVersion(string text)
        {
            if (Version.TryParse(text, out Version v)) return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
            return new Version(0, 0, 0);
        }

        private sealed class Package
        {
            public string Path { get; set; }

            public Version Version { get; set; }

            public string Arch { get; set; }
        }
    }
}
