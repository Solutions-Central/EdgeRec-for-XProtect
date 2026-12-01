using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Web.Script.Serialization;
using VideoOS.Platform;
using VideoOS.Platform.ConfigurationItems;

namespace EdgeRecAxis.Setup
{
    /// <summary>
    /// Talks to an EdgeRec Axis camera's driver through XProtect (configuration API Camera.SendDriverCommand, routed by the
    /// recording server): status, and installing an app package. Needs no camera login and no network route to the camera.
    /// </summary>
    public static class DriverCommandClient
    {
        /// <summary>A driver command parameter is limited to about 60 KB; packages go in pieces this size (base64 characters).</summary>
        private const int PieceChars = 48000;

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        /// <summary>The driver's status JSON, parsed; throws if the recording server or the driver cannot answer.</summary>
        public static Dictionary<string, object> Status(string cameraId, int timeoutMs = 15000) =>
            Parse(Send(cameraId, "EdgeRecAxisStatus", string.Empty, timeoutMs));

        /// <summary>
        /// Installs (upgrades to) an app package on the camera: sends it in pieces, then asks the driver to install it.
        /// Returns the driver's result, e.g. "updated 0.7.0 -> 0.7.1". progress gets short texts ("uploading 2/3", ...).
        /// </summary>
        public static string Install(string cameraId, string fileName, byte[] package, Action<string> progress = null)
        {
            string data = Convert.ToBase64String(package);
            int count = (data.Length + PieceChars - 1) / PieceChars;
            string uploadId = Guid.NewGuid().ToString("N");
            for (int i = 0; i < count; i++)
            {
                progress?.Invoke("uploading " + (i + 1) + "/" + count);
                string piece = data.Substring(i * PieceChars, Math.Min(PieceChars, data.Length - i * PieceChars));
                Parse(Send(cameraId, "EdgeRecAxisUpload", uploadId + "|" + i + "|" + count + "|" + fileName + "|" + piece, 30000));
            }

            progress?.Invoke("installing");
            Dictionary<string, object> result = Parse(Send(cameraId, "EdgeRecAxisInstall", uploadId, 240000));
            return result.TryGetValue("result", out object r) ? r as string : "done";
        }

        private static Dictionary<string, object> Parse(string response)
        {
            var o = Json.DeserializeObject(response ?? string.Empty) as Dictionary<string, object>;
            if (o == null) throw new InvalidOperationException("unexpected answer from the driver: " + response);
            if (o.TryGetValue("ok", out object ok) && ok is bool b && !b)
                throw new InvalidOperationException(o.TryGetValue("error", out object e) ? e as string : "the driver reported an error");
            return o;
        }

        private static string Send(string cameraId, string command, string parameter, int timeoutMs)
        {
            var camera = new Camera(EnvironmentManager.Instance.MasterSite.ServerId, "Camera[" + cameraId + "]");
            ServerTask task = camera.SendDriverCommand(command, parameter, timeoutMs);
            var sw = Stopwatch.StartNew();
            while (task.State == StateEnum.InProgress && sw.ElapsedMilliseconds < timeoutMs + 10000)
            {
                Thread.Sleep(300);
                task.UpdateState();
            }

            if (task.State != StateEnum.Success)
                throw new InvalidOperationException(string.IsNullOrEmpty(task.ErrorText) ? "the command did not finish (" + task.State + ")" : task.ErrorText);
            return task.GetProperty("Response");
        }
    }
}
