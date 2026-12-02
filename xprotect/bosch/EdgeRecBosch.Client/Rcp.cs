using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace EdgeRecBosch.Client
{
    /// <summary>A Bosch RCP+ command the camera refused (its error code, e.g. 0x90 = not supported).</summary>
    public sealed class RcpException : Exception
    {
        public RcpException(string message)
            : base(message)
        {
        }
    }

    /// <summary>Bosch RCP+ over CGI (rcp.xml on the HTTPS port), as documented in Bosch's "RCP Plus Reference".</summary>
    public sealed partial class BoschCamera
    {
        /// <summary>Reads one number for a video line, camera or slot (num); null if the camera does not answer it.</summary>
        public int? RcpReadInt(int command, string type, int num)
        {
            try
            {
                XElement result = Rcp(command, type, "READ", num, null);
                string? dec = result.Element("dec")?.Value.Trim();
                return int.TryParse(dec, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : (int?)null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Reads a P_OCTET value (optionally for a num and with a request payload); null if the camera does not answer it.</summary>
        public byte[]? RcpReadBytes(int command, int? num = null, byte[]? payload = null)
        {
            try
            {
                XElement result = Rcp(command, "P_OCTET", "READ", num, payload == null ? null : Hex(payload));
                string text = result.Element("str")?.Value ?? string.Empty;
                string hex = new string(text.Where(Uri.IsHexDigit).ToArray());
                var bytes = new byte[hex.Length / 2];
                for (int i = 0; i < bytes.Length; i++) bytes[i] = byte.Parse(hex.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                return bytes;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Writes a value (decimal or 0x-hex for numbers, 0x-hex octets for P_OCTET); throws RcpException if refused.</summary>
        public void RcpWrite(int command, string type, string payload, int? num = null) => Rcp(command, type, "WRITE", num, payload);

        public static string Hex(byte[] bytes)
        {
            var sb = new StringBuilder("0x", 2 + bytes.Length * 2);
            foreach (byte b in bytes) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        /// <summary>One rcp.xml request; returns its result element, throws RcpException for an error result.</summary>
        private XElement Rcp(int command, string type, string direction, int? num, string? payload)
        {
            string url = Login.BaseUrl + "/rcp.xml?command=0x" + command.ToString("x4", CultureInfo.InvariantCulture) + "&type=" + type + "&direction=" + direction;
            if (num.HasValue) url += "&num=" + num.Value.ToString(CultureInfo.InvariantCulture);
            if (payload != null) url += "&payload=" + Uri.EscapeDataString(payload);
            string text = _rcp.GetStringAsync(url).GetAwaiter().GetResult();
            XElement result = XDocument.Parse(text).Root?.Element("result")
                              ?? throw new RcpException("RCP+ 0x" + command.ToString("x4", CultureInfo.InvariantCulture) + ": no result");
            string? err = result.Element("err")?.Value.Trim();
            if (!string.IsNullOrEmpty(err)) throw new RcpException("RCP+ 0x" + command.ToString("x4", CultureInfo.InvariantCulture) + " " + direction + ": error " + err);
            return result;
        }
    }
}
