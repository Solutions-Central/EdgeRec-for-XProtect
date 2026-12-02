using System;
using System.Collections.Generic;
using System.Security;
using EdgeRecBosch.Client;
using VideoOS.Platform.DriverFramework;
using VideoOS.Platform.DriverFramework.Data;
using VideoOS.Platform.DriverFramework.Data.Settings;
using VideoOS.Platform.DriverFramework.Definitions;

namespace EdgeRecBoschDriver
{
    internal static class Ids
    {
        public static readonly Guid HardwareId = new Guid("3e8b5f27-9c41-4a6d-b02e-7f1d6c9a4e58");

        public static readonly ProductDefinition Product = new ProductDefinition
        {
            Id = new Guid("d41c7a96-2e85-4b3f-9a70-5c8e1f3b6d24"),
            Name = "EdgeRec Bosch",
        };

        public static readonly Guid Camera = new Guid("6a9e2d15-4c7b-4f08-8e31-b5d27c4a9f63");
        public static readonly Guid Metadata = new Guid("f2b85c3e-71d9-4a64-9c0b-8e4a3d6f1b27");

        /// <summary>The camera's largest stream: what the SD card records and what full views show.</summary>
        public static readonly Guid VideoStream = new Guid("1c7d4e9a-b358-4f2c-a6e0-9d1b7f3c5e84");

        /// <summary>The camera's smallest stream, live only, for small views (adaptive streaming).</summary>
        public static readonly Guid SubStream = new Guid("8e3f1a6c-5d27-4b9e-8c40-2a7f9e1d6b35");
        public static readonly Guid MetadataStream = new Guid("4b6a9d2e-8f13-4c75-b0e9-6d3c1a7f2e58");
    }

    internal static class Codecs
    {
        public static uint ToXProtect(VideoCodec codec) => codec == VideoCodec.H265 ? VideoCodecType.H265 : VideoCodecType.H264;
    }

    /// <summary>Entry point the recording server's driver framework looks for.</summary>
    public class EdgeRecBoschDriverDefinition : DriverDefinition
    {
        public const string Version = "0.1.0";

        protected override Container CreateContainer(Uri uri, string userName, SecureString password, ICollection<HardwareSetting> hardwareSettings)
        {
            return new EdgeRecBoschContainer(this);
        }

        protected override DriverInfo CreateDriverInfo()
        {
            var info = new DriverInfo(Ids.HardwareId, "EdgeRec Bosch", "EdgeRec", Version, new[] { Ids.Product });
            info.MaxHardwarePerProcess = 32;
            return info;
        }
    }

    public class EdgeRecBoschContainer : Container
    {
        public EdgeRecBoschContainer(DriverDefinition definition)
            : base(definition)
        {
            base.ConnectionManager = new EdgeRecBoschConnectionManager(this);
            base.ConfigurationManager = new EdgeRecBoschConfigurationManager(this);
            base.StreamManager = new EdgeRecBoschStreamManager(this);
            base.PlaybackManager = new EdgeRecBoschPlaybackManager(this);
        }

        public new EdgeRecBoschConnectionManager ConnectionManager => (EdgeRecBoschConnectionManager)base.ConnectionManager;
    }
}
