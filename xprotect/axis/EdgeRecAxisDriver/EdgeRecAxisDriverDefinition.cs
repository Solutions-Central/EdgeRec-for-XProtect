using System;
using System.Collections.Generic;
using System.Security;
using VideoOS.Platform.DriverFramework;
using VideoOS.Platform.DriverFramework.Data;
using VideoOS.Platform.DriverFramework.Data.Settings;
using VideoOS.Platform.DriverFramework.Definitions;

namespace EdgeRecAxisDriver
{
    internal static class Ids
    {
        public static readonly Guid HardwareId = new Guid("7c3f0b9e-4a21-4d6b-9e57-2f8a1c6d0e41");

        public static readonly ProductDefinition Product = new ProductDefinition
        {
            Id = new Guid("b2e94d17-8f35-4c0a-a6d1-5e7b3f9c2a68"),
            Name = "EdgeRec Axis",
        };

        public static readonly Guid Camera = new Guid("4f8d2a6c-1b93-4e57-8c0f-d6a3e9b17254");
        public static readonly Guid Metadata = new Guid("9a1c5e3f-6d28-47b0-b4e9-3c7f2a8d15e6");
        public static readonly Guid VideoStream = new Guid("e5b7c912-3a4f-4d86-9f21-8b0c6e4a7d39");

        /// <summary>The smaller live-only stream, for small views (adaptive streaming).</summary>
        public static readonly Guid SubStream = new Guid("8c41d7e2-5b39-4f6a-9e08-3d2c7a1b6f95");
        public static readonly Guid MetadataStream = new Guid("2d6f8b4a-c913-4e75-a0b8-f1e2d3c4b5a6");
    }

    /// <summary>Entry point the recording server's driver framework looks for.</summary>
    public class EdgeRecAxisDriverDefinition : DriverDefinition
    {
        public const string Version = "0.1.0";

        protected override Container CreateContainer(Uri uri, string userName, SecureString password, ICollection<HardwareSetting> hardwareSettings)
        {
            return new EdgeRecAxisContainer(this);
        }

        protected override DriverInfo CreateDriverInfo()
        {
            var info = new DriverInfo(Ids.HardwareId, "EdgeRec Axis", "EdgeRec", Version, new[] { Ids.Product });
            info.MaxHardwarePerProcess = 32;
            return info;
        }
    }

    public class EdgeRecAxisContainer : Container
    {
        public EdgeRecAxisContainer(DriverDefinition definition)
            : base(definition)
        {
            base.ConnectionManager = new EdgeRecAxisConnectionManager(this);
            base.ConfigurationManager = new EdgeRecAxisConfigurationManager(this);
            base.StreamManager = new EdgeRecAxisStreamManager(this);
            base.PlaybackManager = new EdgeRecAxisPlaybackManager(this);
            DriverCommands.Register(this);
        }

        public new EdgeRecAxisConnectionManager ConnectionManager => (EdgeRecAxisConnectionManager)base.ConnectionManager;
    }
}
