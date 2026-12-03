using System;
using System.Collections.Generic;
using System.Linq;
using VideoOS.Platform.ConfigurationItems;

namespace EdgeRec.Plugin
{
    /// <summary>
    /// The XProtect settings an EdgeRec camera (any family) needs, which XProtect does not take from the driver: a newly added
    /// camera gets XProtect's defaults (recording on the recording server, server motion detection, no playback from
    /// the camera). Video stays on the camera's SD card and is played back from there; only the metadata is recorded
    /// by XProtect, for metadata search. Used by the Event Server plug-in and by XpCheck (edgesetup).
    /// </summary>
    public static class EdgeRecProfile
    {
        /// <summary>The EdgeRec Axis driver's hardware id (EdgeRecAxisDriverDefinition.HardwareId); XProtect uses it as the
        /// hardware driver's id, so it appears in Hardware.HardwareDriverPath.</summary>
        public static readonly Guid AxisDriverId = new Guid("7c3f0b9e-4a21-4d6b-9e57-2f8a1c6d0e41");

        /// <summary>The EdgeRec Bosch driver's hardware id (EdgeRecBoschDriver Ids.HardwareId).</summary>
        public static readonly Guid BoschDriverId = new Guid("3e8b5f27-9c41-4a6d-b02e-7f1d6c9a4e58");

        private static readonly Guid[] DriverIds = { AxisDriverId, BoschDriverId };

        /// <summary>Each driver's "Live (Low Resolution)" stream (Ids.SubStream): live only, for small views.</summary>
        private static readonly string[] SubStreamIds = { "8c41d7e2-5b39-4f6a-9e08-3d2c7a1b6f95", "8e3f1a6c-5d27-4b9e-8c40-2a7f9e1d6b35" };

        private const string WhenNeeded = "WhenNeeded";

        /// <summary>All hardware on an EdgeRec driver, on every recording server of the site.</summary>
        public static IEnumerable<Hardware> EdgeRecHardware(ManagementServer site)
        {
            foreach (RecordingServer rs in site.RecordingServerFolder.RecordingServers)
            {
                foreach (Hardware hw in rs.HardwareFolder.Hardwares)
                {
                    if (UsesEdgeRecDriver(hw)) yield return hw;
                }
            }
        }

        public static bool UsesEdgeRecDriver(Hardware hw) =>
            hw.HardwareDriverPath != null && DriverIds.Any(id => hw.HardwareDriverPath.IndexOf(id.ToString(), StringComparison.OrdinalIgnoreCase) >= 0);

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

            // A camera moved onto an EdgeRec driver with Replace Hardware keeps the old driver's single stream: XProtect
            // adds a driver's streams by itself only on Add Hardware and Update Hardware. Without the small live stream,
            // adaptive streaming has nothing to switch to. Each EdgeRec driver has two streams, so the one AddStream
            // offers is the small one; AddStream adds it at once (seen on XProtect 2026 R1).
            bool hasSub = camera.StreamFolder.Streams.SelectMany(s => s.StreamUsageChildItems)
                .Any(u => SubStreamIds.Any(id => string.Equals(u.StreamReferenceId, id, StringComparison.OrdinalIgnoreCase)));
            StreamDefinition first = camera.StreamFolder.Streams.FirstOrDefault();
            if (!hasSub && first != null)
            {
                if (dryRun)
                {
                    changes.Add("small live stream would be added (adaptive streaming)");
                }
                else
                {
                    ServerTask task = first.AddStream();
                    string added = task.GetProperty("StreamReferenceId");
                    if (task.State == StateEnum.Success && SubStreamIds.Any(id => string.Equals(added, id, StringComparison.OrdinalIgnoreCase)))
                        changes.Add("small live stream added (adaptive streaming)");
                    camera.StreamFolder.ClearChildrenCache();
                }
            }

            foreach (StreamDefinition stream in camera.StreamFolder.Streams)
            {
                bool changed = false;
                foreach (StreamUsageChildItem usage in stream.StreamUsageChildItems)
                {
                    // The default live stream and the small one: both are live streams for adaptive streaming.
                    bool live = usage.LiveDefault || SubStreamIds.Any(id => string.Equals(usage.StreamReferenceId, id, StringComparison.OrdinalIgnoreCase));
                    if (!live || usage.LiveMode == WhenNeeded || !usage.LiveModeValues.ContainsValue(WhenNeeded)) continue;
                    usage.LiveMode = WhenNeeded;
                    changed = true;
                }

                if (!changed) continue;
                changes.Add("live stream only when needed");
                if (!dryRun) stream.Save();
            }

            return changes;
        }

        /// <summary>
        /// Adaptive streaming on, and left unlocked, in every Smart Client profile: the Smart Client then shows each camera's
        /// small stream in small views and the full one in large views. Returns what was changed.
        /// </summary>
        public static List<string> EnableAdaptiveStreaming(ManagementServer site, bool dryRun)
        {
            var changes = new List<string>();
            foreach (ClientProfile profile in site.ClientProfileFolder.ClientProfiles)
            {
                bool changed = false;
                foreach (ClientProfileAdvancedChildItem advanced in profile.ClientProfileAdvancedChildItems)
                {
                    string enabled = advanced.AdvancedAdaptiveStreamingValues?.Values.FirstOrDefault(v => string.Equals(v, "Enabled", StringComparison.OrdinalIgnoreCase)) ?? "Enabled";
                    if (!string.Equals(advanced.AdvancedAdaptiveStreaming, enabled, StringComparison.OrdinalIgnoreCase))
                    {
                        advanced.AdvancedAdaptiveStreaming = enabled;
                        changed = true;
                    }

                    if (advanced.AdvancedAdaptiveStreamingLocked)
                    {
                        advanced.AdvancedAdaptiveStreamingLocked = false;
                        changed = true;
                    }
                }

                if (!changed) continue;
                changes.Add("adaptive streaming on and unlocked in \"" + profile.DisplayName + "\"");
                if (!dryRun) profile.Save();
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
