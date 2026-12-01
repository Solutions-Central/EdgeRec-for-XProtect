using System;
using System.Collections.Generic;
using VideoOS.Platform.ConfigurationItems;

namespace EdgeRecAxis.Setup
{
    /// <summary>
    /// The XProtect settings an EdgeRec Axis camera needs, which XProtect does not take from the driver: a newly added
    /// camera gets XProtect's defaults (recording on the recording server, server motion detection, no playback from
    /// the camera). Video stays on the camera's SD card and is played back from there; only the metadata is recorded
    /// by XProtect, for metadata search. Used by the Event Server plug-in and by XpCheck (edgesetup).
    /// </summary>
    public static class EdgeRecAxisProfile
    {
        /// <summary>The EdgeRec Axis driver's hardware id (EdgeRecAxisDriverDefinition.HardwareId); XProtect uses it as the
        /// hardware driver's id, so it appears in Hardware.HardwareDriverPath.</summary>
        public static readonly Guid DriverId = new Guid("7c3f0b9e-4a21-4d6b-9e57-2f8a1c6d0e41");

        private const string WhenNeeded = "WhenNeeded";

        /// <summary>All hardware on the EdgeRec Axis driver, on every recording server of the site.</summary>
        public static IEnumerable<Hardware> EdgeRecAxisHardware(ManagementServer site)
        {
            foreach (RecordingServer rs in site.RecordingServerFolder.RecordingServers)
            {
                foreach (Hardware hw in rs.HardwareFolder.Hardwares)
                {
                    if (UsesEdgeRecAxisDriver(hw)) yield return hw;
                }
            }
        }

        public static bool UsesEdgeRecAxisDriver(Hardware hw) =>
            hw.HardwareDriverPath != null && hw.HardwareDriverPath.IndexOf(DriverId.ToString(), StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>
        /// Video: not recorded by the recording server, not retrieved automatically (it can still be retrieved by
        /// hand), played back from the SD card; no server motion detection (the camera's analytics decide what is
        /// recorded); the live stream runs only while someone watches. Returns what was changed.
        /// </summary>
        public static List<string> ApplyCamera(Camera camera, bool dryRun)
        {
            var changes = new List<string>();
            if (camera.RecordingEnabled)
            {
                camera.RecordingEnabled = false;
                changes.Add("recording on the recording server off");
            }

            if (camera.EdgeStorageEnabled)
            {
                camera.EdgeStorageEnabled = false;
                changes.Add("automatic retrieval off");
            }

            if (!camera.EdgeStoragePlaybackEnabled)
            {
                camera.EdgeStoragePlaybackEnabled = true;
                changes.Add("playback from the SD card on");
            }

            if (changes.Count > 0 && !dryRun) camera.Save();

            foreach (MotionDetection md in camera.MotionDetectionFolder.MotionDetections)
            {
                if (!md.Enabled) continue;
                md.Enabled = false;
                changes.Add("server motion detection off");
                if (!dryRun) md.Save();
            }

            foreach (StreamDefinition stream in camera.StreamFolder.Streams)
            {
                bool changed = false;
                foreach (StreamUsageChildItem usage in stream.StreamUsageChildItems)
                {
                    if (!usage.LiveDefault || usage.LiveMode == WhenNeeded || !usage.LiveModeValues.ContainsValue(WhenNeeded)) continue;
                    usage.LiveMode = WhenNeeded;
                    changed = true;
                }

                if (!changed) continue;
                changes.Add("live stream only when needed");
                if (!dryRun) stream.Save();
            }

            return changes;
        }

        /// <summary>Metadata: recorded by the recording server (metadata search needs it there), gaps filled from the
        /// SD card automatically, playable from the card. Returns what was changed.</summary>
        public static List<string> ApplyMetadata(Metadata metadata, bool dryRun)
        {
            var changes = new List<string>();
            if (!metadata.RecordingEnabled)
            {
                metadata.RecordingEnabled = true;
                changes.Add("recording on the recording server on");
            }

            if (!metadata.EdgeStorageEnabled)
            {
                metadata.EdgeStorageEnabled = true;
                changes.Add("gaps filled from the SD card");
            }

            if (!metadata.EdgeStoragePlaybackEnabled)
            {
                metadata.EdgeStoragePlaybackEnabled = true;
                changes.Add("playback from the SD card on");
            }

            if (changes.Count > 0 && !dryRun) metadata.Save();
            return changes;
        }
    }
}
