using System;
using System.Collections.Generic;
using System.Linq;
using VideoOS.Platform.ConfigurationItems;

namespace EdgeRec.Plugin
{
    /// <summary>
    /// An EdgeRec product: one camera family with its own XProtect driver, camera app and releases. The EdgeRec node in the
    /// Management Client lists every product with its cameras. EdgeRec Axis is the first; another family (EdgeRec Hanwha)
    /// adds an entry here and a driver that answers the same driver commands under its own prefix.
    /// </summary>
    public sealed class EdgeRecProduct
    {
        public static readonly EdgeRecProduct Axis = new EdgeRecProduct
        {
            Id = new Guid("3b8a6e52-7d14-4c39-a0f2-6e9d1c4b7a28"),
            Name = "EdgeRec Axis",
            DriverId = EdgeRecProfile.AxisDriverId,
            CommandPrefix = "EdgeRecAxis",
            FirmwareName = "AXIS OS",
            AppName = "EdgeRec for XProtect",
            Description = "Axis cameras recording to their SD cards with the EdgeRec for XProtect camera app.",
            ReleasesUrl = "https://github.com/" + ReleaseFeed.Repository + "/releases",
        };

        public static IReadOnlyList<EdgeRecProduct> All { get; } = new[] { Axis };

        /// <summary>The product's item id in the Management Client tree.</summary>
        public Guid Id { get; private set; }

        public string Name { get; private set; }

        /// <summary>The XProtect driver's hardware id; it appears in Hardware.HardwareDriverPath.</summary>
        public Guid DriverId { get; private set; }

        /// <summary>The driver commands are this prefix + Status, Stats, Upload, Install.</summary>
        public string CommandPrefix { get; private set; }

        /// <summary>What the camera maker calls its firmware.</summary>
        public string FirmwareName { get; private set; }

        /// <summary>The camera app's name as the camera shows it.</summary>
        public string AppName { get; private set; }

        public string Description { get; private set; }

        public string ReleasesUrl { get; private set; }

        /// <summary>Whether camera app updates come from <see cref="ReleaseFeed"/>.</summary>
        public bool HasReleaseFeed => this == Axis;

        public static EdgeRecProduct ById(Guid id) => All.FirstOrDefault(p => p.Id == id);

        public bool Uses(Hardware hw) =>
            hw.HardwareDriverPath != null && hw.HardwareDriverPath.IndexOf(DriverId.ToString(), StringComparison.OrdinalIgnoreCase) >= 0;

        public override string ToString() => Name;
    }
}
