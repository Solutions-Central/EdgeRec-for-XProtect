using System;
using System.Collections.Generic;
using System.Linq;
using VideoOS.Platform.DriverFramework.Data;
using VideoOS.Platform.DriverFramework.Data.Settings;
using VideoOS.Platform.DriverFramework.Definitions;
using VideoOS.Platform.DriverFramework.Exceptions;
using VideoOS.Platform.DriverFramework.Managers;
using VideoOS.Platform.DriverFramework.Utilities;

namespace EdgeRecAxisDriver
{
    /// <summary>One camera device (the edge-recorded H.264 stream) and one metadata device (Axis analytics as ONVIF).</summary>
    public class EdgeRecAxisConfigurationManager : ConfigurationManager
    {
        public EdgeRecAxisConfigurationManager(EdgeRecAxisContainer container)
            : base(container)
        {
        }

        private new EdgeRecAxisContainer Container => (EdgeRecAxisContainer)base.Container;

        protected override ProductInformation FetchProductInformation()
        {
            EdgeRecAxisConnectionManager connection = Container.ConnectionManager;
            if (!connection.IsConnected || connection.Device == null) throw new ConnectionLostException("not connected to EdgeRec Axis");
            ProductDefinition product = Container.Definition.DriverInfo.SupportedProducts.First();
            return new ProductInformation
            {
                ProductId = product.Id,
                ProductName = product.Name,
                ProductVersion = connection.Status?.Version ?? string.Empty,
                MacAddress = MacFromSerial(connection.Device.SerialNumber),
                Firmware = "AXIS OS",
                FirmwareVersion = connection.Device.FirmwareVersion,
                HardwareName = connection.Device.ProductName,
                SerialNumber = connection.Device.SerialNumber,
            };
        }

        /// <summary>An Axis serial number is the camera's MAC address.</summary>
        private static string MacFromSerial(string serial) =>
            serial != null && serial.Length == 12
                ? string.Join(":", Enumerable.Range(0, 6).Select(i => serial.Substring(i * 2, 2)))
                : serial ?? string.Empty;

        protected override IDictionary<string, string> BuildHardwareSettings() => new Dictionary<string, string>();

        protected override ICollection<ISetupField> BuildFields() =>
            ImageSettings.BuildFields(ImageSettings.All
                .Concat(StreamSettings.For(Container.ConnectionManager.StreamConfig))
                .Concat(StreamSettings.ForSub(Container.ConnectionManager.StreamConfig)));

        protected override ICollection<EventDefinition> BuildHardwareEvents() => new List<EventDefinition>();

        protected override ICollection<DeviceDefinitionBase> BuildDevices()
        {
            // The camera's own values, read on connect; this may run after the setup connection is closed.
            IDictionary<string, string> cameraParams = Container.ConnectionManager.CameraImageParams;
            if (cameraParams == null)
            {
                try
                {
                    cameraParams = Container.ConnectionManager.Client.GetParameters(ImageSettings.Group);
                }
                catch (Exception ex)
                {
                    Toolbox.Log.LogError(nameof(EdgeRecAxisConfigurationManager),
                        "camera image settings unknown, XProtect starts from Axis defaults: {0}", ex.Message);
                }
            }

            return new List<DeviceDefinitionBase>
            {
                new CameraDeviceDefinition
                {
                    DisplayName = "Camera",
                    DeviceId = Ids.Camera.ToString(),
                    DeviceEvents = new List<EventDefinition>(),
                    Settings = ImageSettings.InitialValues(cameraParams),
                    Streams = new List<StreamDefinition>
                    {
                        new StreamDefinition
                        {
                            DisplayName = "Edge Recording",
                            ReferenceId = Ids.VideoStream.ToString(),
                            // Starts from what EdgeRec Axis runs with, so adding the camera changes nothing on it.
                            Settings = ImageSettings.InitialValues(
                                StreamSettings.For(Container.ConnectionManager.StreamConfig), Container.ConnectionManager.StreamConfig?.Values),
                            RemotePlaybackSupport = true,
                        },
                        new StreamDefinition
                        {
                            // Smaller, live only: XProtect's adaptive streaming uses it for small views.
                            DisplayName = "Live (Low Resolution)",
                            ReferenceId = Ids.SubStream.ToString(),
                            Settings = ImageSettings.InitialValues(
                                StreamSettings.ForSub(Container.ConnectionManager.StreamConfig), Container.ConnectionManager.StreamConfig?.Values),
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
                            DisplayName = "Axis Scene Metadata (ONVIF)",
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
