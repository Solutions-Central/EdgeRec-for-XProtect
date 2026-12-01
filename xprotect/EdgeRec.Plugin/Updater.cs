using System;
using System.Windows.Forms;

namespace EdgeRec.Plugin
{
    /// <summary>Camera app updates: the latest release (checked once and kept), its package (downloaded once), installs.</summary>
    internal static class Updater
    {
        private static readonly object Lock = new object();
        private static Release _release;
        private static DateTime? _checkedAt;
        private static byte[] _package;

        /// <summary>When the latest release was last read; null if never.</summary>
        public static DateTime? CheckedAt
        {
            get
            {
                lock (Lock) return _checkedAt;
            }
        }

        /// <summary>The latest release if it has been read; never asks GitHub.</summary>
        public static Release Known(EdgeRecProduct product)
        {
            if (product == null || !product.HasReleaseFeed) return null;
            lock (Lock) return _release;
        }

        public static Version KnownVersion(EdgeRecProduct product) => Known(product)?.Version;

        public static Release Latest(EdgeRecProduct product, bool refresh)
        {
            if (!product.HasReleaseFeed) throw new NotSupportedException(product.Name + " has no update source yet.");
            lock (Lock)
            {
                if (_release == null || refresh)
                {
                    Release release = ReleaseFeed.Latest();
                    if (_release == null || release.Version != _release.Version) _package = null;
                    _release = release;
                    _checkedAt = DateTime.Now;
                }

                return _release;
            }
        }

        public static string Update(EdgeRecProduct product, string cameraId, Action<string> progress)
        {
            Release release = Latest(product, false);
            byte[] package;
            lock (Lock)
            {
                if (_package == null)
                {
                    progress("Downloading " + release.Version);
                    _package = ReleaseFeed.Download(release);
                }

                package = _package;
            }

            return DriverCommandClient.Install(product, cameraId, release.PackageName, package, progress);
        }

        public static bool Confirm(IWin32Window owner, EdgeRecProduct product, int cameras, Release release) =>
            MessageBox.Show(owner,
                "Install the " + product.Name + " camera app " + release.Version + " on " + (cameras == 1 ? "1 camera" : cameras + " cameras") + "?\n\n" +
                "Each camera's live video and recording pause for about 30 seconds while its app restarts. Settings and recordings are kept.",
                "Update Camera App", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK;
    }
}
