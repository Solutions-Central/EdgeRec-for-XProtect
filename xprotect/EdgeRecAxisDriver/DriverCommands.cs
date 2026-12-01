using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Text;
using EdgeRecAxis.Client;
using VideoOS.Platform.DriverFramework.Managers;
using VideoOS.Platform.DriverFramework.Utilities;

namespace EdgeRecAxisDriver
{
    /// <summary>
    /// Driver commands for the Management Client's EdgeRec node (a "Control.DriverCommand" message to the camera, or the
    /// configuration API's Camera.SendDriverCommand, with one of these command names). They go through the recording
    /// server, so the client needs neither the camera's login nor a network route to it. Both answer with JSON.
    /// </summary>
    internal static class DriverCommands
    {
        public static void Register(EdgeRecAxisContainer container)
        {
            container.CommandManager.RegisterCommand(StatusCommand.Id, new StatusCommand(container));
            container.CommandManager.RegisterCommand(StatsCommand.Id, new StatsCommand(container));
            container.CommandManager.RegisterCommand(UploadCommand.Id, new UploadCommand());
            container.CommandManager.RegisterCommand(InstallCommand.Id, new InstallCommand(container));
        }

        internal static void Str(StringBuilder j, string name, string value)
        {
            j.Append('"').Append(name).Append("\":");
            if (value == null)
            {
                j.Append("null,");
                return;
            }

            j.Append('"');
            foreach (char c in value)
            {
                if (c == '"' || c == '\\') j.Append('\\').Append(c);
                else if (c < ' ') j.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                else j.Append(c);
            }

            j.Append("\",");
        }

        internal static string Error(string message)
        {
            var j = new StringBuilder("{\"ok\":false,");
            Str(j, "error", message);
            j.Length--;
            return j.Append('}').ToString();
        }
    }

    /// <summary>
    /// "EdgeRecAxisStatus": the camera, its EdgeRec Axis app and its SD card, as
    /// {"ok":true,"product","serial","firmware","address","app_version","app_status","shipped_version",
    ///  "sd":{"total_kb","free_kb","status","full","wear"},"edgerec":{...the app's status...}}.
    /// </summary>
    internal sealed class StatusCommand : BaseCommand
    {
        public const string Id = "EdgeRecAxisStatus";

        private readonly EdgeRecAxisContainer _container;

        public StatusCommand(EdgeRecAxisContainer container)
        {
            _container = container;
        }

        public override string Execute(string deviceId, string parameter)
        {
            try
            {
                EdgeRecAxisConnectionManager connection = _container.ConnectionManager;
                EdgeRecAxisClient client = connection.Client;
                string status = client.GetStatusJson();
                CameraApp app = null;
                SdCard card = null;
                try
                {
                    app = client.GetApps().FirstOrDefault(a => a.Name == CameraAppInstaller.AppName);
                    card = client.GetSdCard();
                }
                catch (Exception ex)
                {
                    Toolbox.Log.LogError(nameof(StatusCommand), "camera details unavailable: {0}", ex.Message);
                }

                EdgeDevice device = connection.Device;
                var j = new StringBuilder("{\"ok\":true,");
                DriverCommands.Str(j, "product", device?.ProductName);
                DriverCommands.Str(j, "serial", device?.SerialNumber);
                DriverCommands.Str(j, "firmware", device?.FirmwareVersion);
                DriverCommands.Str(j, "address", client.Camera.ToString());
                DriverCommands.Str(j, "app_version", app?.Version);
                DriverCommands.Str(j, "app_status", app?.Status);
                DriverCommands.Str(j, "shipped_version", CameraAppInstaller.ShippedVersion()?.ToString());
                if (card != null)
                {
                    j.AppendFormat(CultureInfo.InvariantCulture, "\"sd\":{{\"total_kb\":{0},\"free_kb\":{1},", card.TotalKb, card.FreeKb);
                    DriverCommands.Str(j, "status", card.Status);
                    j.AppendFormat(CultureInfo.InvariantCulture, "\"full\":{0},\"wear\":{1}}},", card.Full ? "true" : "false", card.Wear);
                }

                j.Append("\"edgerec\":").Append(string.IsNullOrWhiteSpace(status) ? "null" : status.Trim()).Append('}');
                return j.ToString();
            }
            catch (Exception ex)
            {
                return DriverCommands.Error(ex.Message);
            }
        }
    }

    /// <summary>
    /// "EdgeRecAxisStats": what the recordings on the camera's card take per time bucket, for the Management Client's charts.
    /// Parameter "&lt;from, UTC microseconds&gt;|&lt;bucket seconds&gt;|&lt;count&gt;"; answers
    /// {"ok":true,"stats":{"from_us","bucket_s","bytes":[...],"video_s":[...]}} (the camera app's "stats", app 0.8.0 or later).
    /// </summary>
    internal sealed class StatsCommand : BaseCommand
    {
        public const string Id = "EdgeRecAxisStats";

        private readonly EdgeRecAxisContainer _container;

        public StatsCommand(EdgeRecAxisContainer container)
        {
            _container = container;
        }

        public override string Execute(string deviceId, string parameter)
        {
            try
            {
                string[] parts = (parameter ?? string.Empty).Split('|');
                if (parts.Length != 3 || !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long from) ||
                    !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int bucket) ||
                    !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int count))
                    return DriverCommands.Error("expected \"<from us>|<bucket seconds>|<count>\"");
                string stats;
                try
                {
                    stats = _container.ConnectionManager.Client.GetStatsJson(from, bucket, count);
                }
                catch (EdgeHttpException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound)
                {
                    return DriverCommands.Error("the camera's EdgeRec Axis app is older than 0.8.0 and keeps no statistics; update it");
                }

                return "{\"ok\":true,\"stats\":" + stats.Trim() + "}";
            }
            catch (Exception ex)
            {
                return DriverCommands.Error(ex.Message);
            }
        }
    }

    /// <summary>
    /// "EdgeRecAxisUpload": one piece of an app package, "&lt;upload id&gt;|&lt;index&gt;|&lt;count&gt;|&lt;file name&gt;|&lt;base64&gt;".
    /// A driver command parameter is limited to about 60 KB, so the Management Client sends a package in pieces and
    /// then "EdgeRecAxisInstall" with the upload id. Pieces are kept in memory for 15 minutes.
    /// </summary>
    internal sealed class UploadCommand : BaseCommand
    {
        public const string Id = "EdgeRecAxisUpload";

        private static readonly TimeSpan Keep = TimeSpan.FromMinutes(15);
        private static readonly ConcurrentDictionary<string, Upload> Uploads = new ConcurrentDictionary<string, Upload>();

        public override string Execute(string deviceId, string parameter)
        {
            try
            {
                string[] parts = (parameter ?? string.Empty).Split(new[] { '|' }, 5);
                if (parts.Length != 5 || !int.TryParse(parts[1], out int index) || !int.TryParse(parts[2], out int count) || count < 1 || count > 1000 || index < 0 || index >= count)
                    return DriverCommands.Error("expected \"<upload id>|<index>|<count>|<file name>|<base64>\"");
                foreach (var old in Uploads.Where(u => DateTime.UtcNow - u.Value.Started > Keep).ToList())
                    Uploads.TryRemove(old.Key, out _);
                Upload upload = Uploads.GetOrAdd(parts[0], _ => new Upload { FileName = parts[3], Pieces = new byte[count][], Started = DateTime.UtcNow });
                if (upload.Pieces.Length != count || upload.FileName != parts[3]) return DriverCommands.Error("upload " + parts[0] + " does not match its first piece");
                upload.Pieces[index] = Convert.FromBase64String(parts[4]);
                int received = upload.Pieces.Count(p => p != null);
                return "{\"ok\":true,\"received\":" + received + ",\"of\":" + count + "}";
            }
            catch (Exception ex)
            {
                return DriverCommands.Error(ex.Message);
            }
        }

        /// <summary>The whole package of a finished upload (removed from memory); throws if pieces are missing.</summary>
        public static byte[] Take(string uploadId, out string fileName)
        {
            if (!Uploads.TryGetValue(uploadId ?? string.Empty, out Upload upload)) throw new InvalidOperationException("no upload " + uploadId);
            int missing = upload.Pieces.Count(p => p == null);
            if (missing > 0) throw new InvalidOperationException("upload " + uploadId + " is missing " + missing + " piece(s)");
            Uploads.TryRemove(uploadId, out _);
            fileName = upload.FileName;
            return upload.Pieces.SelectMany(p => p).ToArray();
        }

        private sealed class Upload
        {
            public string FileName { get; set; }

            public byte[][] Pieces { get; set; }

            public DateTime Started { get; set; }
        }
    }

    /// <summary>
    /// "EdgeRecAxisInstall": installs an uploaded app package (parameter: the upload id; see UploadCommand) on the
    /// camera. The Management Client downloads releases, since the recording server may have no internet access.
    /// Only upgrades; answers {"ok":true,"result":"..."} or {"ok":false,"error":"..."}.
    /// </summary>
    internal sealed class InstallCommand : BaseCommand
    {
        public const string Id = "EdgeRecAxisInstall";

        private readonly EdgeRecAxisContainer _container;

        public InstallCommand(EdgeRecAxisContainer container)
        {
            _container = container;
        }

        public override string Execute(string deviceId, string parameter)
        {
            try
            {
                byte[] package = UploadCommand.Take(parameter, out string fileName);
                string result = CameraAppInstaller.InstallFrom(_container.ConnectionManager.Client, package, fileName);
                Toolbox.Log.LogError(nameof(InstallCommand), "Management Client update of {0}: {1} (not an error)", _container.ConnectionManager.Client.Camera, result);
                var j = new StringBuilder("{\"ok\":true,");
                DriverCommands.Str(j, "result", result);
                j.Length--;
                return j.Append('}').ToString();
            }
            catch (Exception ex)
            {
                Toolbox.Log.LogError(nameof(InstallCommand), "install from the Management Client failed: {0}", ex.Message);
                return DriverCommands.Error(ex.Message);
            }
        }
    }
}
