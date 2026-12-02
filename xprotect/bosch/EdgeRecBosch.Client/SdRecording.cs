using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Xml.Linq;

namespace EdgeRecBosch.Client
{
    /// <summary>What EnsureSdRecording found and did.</summary>
    public sealed class SdRecordingReport
    {
        public List<string> Changes { get; } = new List<string>();

        /// <summary>Why the camera does not record to its card (and EdgeRec could not fix it); null when it does or will.</summary>
        public string? Problem { get; set; }

        /// <summary>The camera reports its primary recording running.</summary>
        public bool Recording { get; set; }

        public override string ToString() =>
            (Problem ?? (Recording ? "recording to the SD card" : "SD card recording set up, not running yet")) +
            (Changes.Count > 0 ? " (" + string.Join(", ", Changes) + ")" : string.Empty);
    }

    /// <summary>
    /// SD card recording on the camera itself, set up the way the camera's own web page does it (Recording 1 on the
    /// SD card), using documented RCP+ commands only. Formatting a card is left to the camera's web page.
    /// </summary>
    public sealed partial class BoschCamera
    {
        private const int RecMgmt = 0x0a89;            // CONF_REC_MGNT: 0 = local, 1/2/4 = VRM, 5 = ONVIF
        private const int SdCardStatus = 0x0b89;       // CONF_SD_CARD_STATUS (num = slot): bit 0 = card detected
        private const int SystemLoad = 0x0cb5;         // CONF_SYSTEM_LOAD: tag 2 (per slot) tag 9 = media status
        private const int RecSpanManagers = 0x0a36;    // CONF_REC_SPAN_MGR (num = recording): where recording 1 records
        private const int RecManagerStart = 0x0913;    // CONF_HD_MGR_START (num = line): recording on/off
        private const int PartitionRecording = 0x0a03; // CONF_HD_PARTITION_RECORDING (num = line): 1 = running

        /// <summary>
        /// Makes the camera record continuously to its SD card when it manages its recording itself: assigns the card
        /// to recording 1 if nothing is assigned, and turns recording on. Changes nothing when a VRM or ONVIF client
        /// manages the recording, and reports a card that is missing or unusable.
        /// </summary>
        public SdRecordingReport EnsureSdRecording()
        {
            var report = new SdRecordingReport();
            int? mode = RcpReadInt(RecMgmt, "T_OCTET");
            if (mode != 0)
            {
                report.Problem = mode == null
                    ? "the camera does not say how its recording is managed"
                    : "the camera's recording is managed by " + (mode == 5 ? "an ONVIF client" : "a Bosch VRM") + "; EdgeRec leaves it alone";
                return report;
            }

            int? card = RcpReadInt(SdCardStatus, "T_WORD", 1);
            if (card.HasValue && (card.Value & 1) == 0)
            {
                report.Problem = "no SD card in the camera";
                return report;
            }

            int? media = MediaStatus();
            if (media.HasValue && media.Value != 2)
            {
                report.Problem = MediaProblem(media.Value);
                return report;
            }

            byte[]? managers = RcpReadBytes(RecSpanManagers, 1);
            if (managers != null && managers.Length == 0)
            {
                // The camera itself manages the card (its own address as span manager and target), target 0, LUN 1,
                // priority 0, flags 1: exactly what the camera's web page writes when "Recording 1" is ticked.
                byte[] ip = OwnIPv4() ?? throw new InvalidOperationException("the camera's IPv4 address is unknown");
                byte[] entry = ip.Concat(ip).Concat(new byte[] { 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01 }).ToArray();
                RcpWrite(RecSpanManagers, "P_OCTET", Hex(entry), 1);
                report.Changes.Add("SD card assigned to recording 1");
            }

            if (RcpReadInt(RecManagerStart, "F_FLAG", 1) == 0)
            {
                RcpWrite(RecManagerStart, "F_FLAG", "1", 1);
                report.Changes.Add("SD card recording turned on");
            }

            report.Recording = IsRecordingToCard() == true;
            return report;
        }

        /// <summary>The camera's primary recording is running (null: the camera does not say).</summary>
        public bool? IsRecordingToCard()
        {
            int? v = RcpReadInt(PartitionRecording, "T_DWORD", 1);
            return v.HasValue ? v.Value == 1 : (bool?)null;
        }

        /// <summary>Turns the camera's recording on or off (codec changes need it off).</summary>
        public void SetRecordingOn(bool on) => RcpWrite(RecManagerStart, "F_FLAG", on ? "1" : "0", 1);

        public bool? RecordingOn()
        {
            int? v = RcpReadInt(RecManagerStart, "F_FLAG", 1);
            return v.HasValue ? v.Value == 1 : (bool?)null;
        }

        /// <summary>The first media slot's status from CONF_SYSTEM_LOAD (2 = detected and usable).</summary>
        private int? MediaStatus()
        {
            byte[]? load = RcpReadBytes(SystemLoad);
            if (load == null) return null;
            foreach (KeyValuePair<int, byte[]> slot in Tags(load).Where(t => t.Key == 2))
            {
                foreach (KeyValuePair<int, byte[]> tag in Tags(slot.Value))
                {
                    if (tag.Key == 9 && tag.Value.Length == 4) return (tag.Value[0] << 24) | (tag.Value[1] << 16) | (tag.Value[2] << 8) | tag.Value[3];
                }
            }

            return null;
        }

        private static string MediaProblem(int status)
        {
            switch (status)
            {
                case 1: return "no SD card in the camera";
                case 8: return "the SD card is read-only (write-protected or worn out)";
                case 9: return "the SD card is not suitable for recording";
                case 10: return "the SD card is too small";
                case 7: return "the SD card is slow (the camera warns of slow IO)";
                default: return "the camera reports an SD card error (media status " + status + ")";
            }
        }

        /// <summary>RCP+ tagged values: 2 bytes length (including the 4 header bytes), 2 bytes tag, value.</summary>
        private static IEnumerable<KeyValuePair<int, byte[]>> Tags(byte[] b)
        {
            int i = 0;
            while (i + 4 <= b.Length)
            {
                int length = (b[i] << 8) | b[i + 1];
                int tag = (b[i + 2] << 8) | b[i + 3];
                if (length < 4 || i + length > b.Length) yield break;
                yield return new KeyValuePair<int, byte[]>(tag, b.Skip(i + 4).Take(length - 4).ToArray());
                i += length;
            }
        }

        /// <summary>The camera's own IPv4 address (ONVIF network interface), else the address EdgeRec connects to.</summary>
        private byte[]? OwnIPv4()
        {
            try
            {
                XElement r = Onvif.Call(OnvifClient.Device, "<tds:GetNetworkInterfaces/>");
                foreach (XElement ipv4 in r.Descendants().Where(e => e.Name.LocalName == "IPv4"))
                {
                    if (!string.Equals(ipv4.Elements().FirstOrDefault(e => e.Name.LocalName == "Enabled")?.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (XElement address in ipv4.Descendants().Where(e => e.Name.LocalName == "Address"))
                    {
                        if (IPAddress.TryParse(address.Value.Trim(), out IPAddress? ip) && ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                            return ip.GetAddressBytes();
                    }
                }
            }
            catch (Exception)
            {
                // fall back to the address used to reach the camera
            }

            return IPAddress.TryParse(Login.Host, out IPAddress? host) && host.AddressFamily == AddressFamily.InterNetwork ? host.GetAddressBytes() : null;
        }
    }
}
