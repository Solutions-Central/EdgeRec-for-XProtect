using System;
using System.Collections.Generic;
using System.Linq;
using EdgeRecBosch.Client;
using VideoOS.Platform.DriverFramework.Data;
using VideoOS.Platform.DriverFramework.Data.Settings;
using VideoOS.Platform.DriverFramework.Definitions;
using VideoOS.Platform.DriverFramework.Exceptions;
using VideoOS.Platform.DriverFramework.Managers;

namespace EdgeRecBoschDriver
{
    /// <summary>
    /// One camera device with two streams (the camera's largest stream, which the SD card records, and its smallest for
    /// small live views) and one metadata device (the camera's ONVIF analytics, live and from the SD card).
    /// </summary>
    public class EdgeRecBoschConfigurationManager : ConfigurationManager
    {
        public EdgeRecBoschConfigurationManager(EdgeRecBoschContainer container)
            : base(container)
        {
        }

        private new EdgeRecBoschContainer Container => (EdgeRecBoschContainer)base.Container;

        protected override ProductInformation FetchProductInformation()
        {
            EdgeRecBoschConnectionManager connection = Container.ConnectionManager;
            BoschCamera camera = connection.LastCamera;
            if (!connection.IsConnected || camera == null) throw new ConnectionLostException("not connected to the Bosch camera");
            ProductDefinition product = Container.Definition.DriverInfo.SupportedProducts.First();
            return new ProductInformation
            {
                ProductId = product.Id,
                ProductName = product.Name,
                ProductVersion = EdgeRecBoschDriverDefinition.Version,
                MacAddress = camera.MacAddress.Replace('-', ':').ToUpperInvariant(),
                Firmware = "Bosch",
                FirmwareVersion = camera.Device.FirmwareVersion,
                HardwareName = camera.Device.Model,
                SerialNumber = camera.Device.SerialNumber,
            };
        }

        protected override IDictionary<string, string> BuildHardwareSettings() => new Dictionary<string, string>();

        protected override ICollection<ISetupField> BuildFields()
        {
            BoschCamera camera = Container.ConnectionManager.LastCamera;
            return StreamSettings.BuildFields(StreamSettings.ImageSettings().Concat(StreamSettings.For(camera)).Concat(StreamSettings.ForSub(camera)));
        }

        protected override ICollection<EventDefinition> BuildHardwareEvents() => new List<EventDefinition>();

        protected override ICollection<DeviceDefinitionBase> BuildDevices()
        {
            // The streams start from what the camera runs (EdgeRec's defaults are applied on connect, before this), so
            // adding the camera changes nothing on it.
            BoschCamera camera = Container.ConnectionManager.LastCamera;
            return new List<DeviceDefinitionBase>
            {
                new CameraDeviceDefinition
                {
                    DisplayName = "Camera",
                    DeviceId = Ids.Camera.ToString(),
                    DeviceEvents = new List<EventDefinition>(),
                    Settings = StreamSettings.CurrentImage(camera),
                    Streams = new List<StreamDefinition>
                    {
                        new StreamDefinition
                        {
                            DisplayName = "Edge Recording",
                            ReferenceId = Ids.VideoStream.ToString(),
                            Settings = StreamSettings.Current(camera, main: true),
                            RemotePlaybackSupport = true,
                        },
                        new StreamDefinition
                        {
                            DisplayName = "Live (Low Resolution)",
                            ReferenceId = Ids.SubStream.ToString(),
                            Settings = StreamSettings.Current(camera, main: false),
                            RemotePlaybackSupport = false,
                        },
                    },
                },
                new MetadataDeviceDefinition
                {
                    DisplayName = "Analytics Metadata",
                    DeviceId = Ids.Metadata.ToString(),
                    DeviceEvents = new List<EventDefinition>(),
                    Streams = new List<StreamDefinition>
                    {
                        new StreamDefinition
                        {
                            DisplayName = "Bosch Analytics (ONVIF)",
                            ReferenceId = Ids.MetadataStream.ToString(),
                            Settings = new Dictionary<string, string>(),
                            RemotePlaybackSupport = true,
                            MetadataTypes = new List<MetadataTypeDefinition>
                            {
                                new MetadataTypeDefinition
                                {
                                    DisplayName = "Objects",
                                    DisplayNameId = MetadataType.BoundingBoxDisplayId,
                                    MetadataType = MetadataType.BoundingBoxTypeId,
                                    ValidTime = TimeSpan.FromSeconds(1),
                                    Settings = new Dictionary<string, string>(),
                                },
                            },
                        },
                    },
                },
            };
        }
    }
}
