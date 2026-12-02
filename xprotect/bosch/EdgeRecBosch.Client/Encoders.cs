using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace EdgeRecBosch.Client
{
    /// <summary>A width and height in pixels.</summary>
    public readonly struct Resolution : IEquatable<Resolution>
    {
        public Resolution(int width, int height)
        {
            Width = width;
            Height = height;
        }

        public int Width { get; }

        public int Height { get; }

        public long Pixels => (long)Width * Height;

        public bool Equals(Resolution other) => Width == other.Width && Height == other.Height;

        public override bool Equals(object? obj) => obj is Resolution r && Equals(r);

        public override int GetHashCode() => (Width * 397) ^ Height;

        public override string ToString() => Width.ToString(CultureInfo.InvariantCulture) + "x" + Height.ToString(CultureInfo.InvariantCulture);

        public static bool TryParse(string? text, out Resolution resolution)
        {
            resolution = default;
            string[] wh = (text ?? string.Empty).Split('x');
            if (wh.Length != 2 || !int.TryParse(wh[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) ||
                !int.TryParse(wh[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h)) return false;
            resolution = new Resolution(w, h);
            return true;
        }
    }

    /// <summary>One ONVIF video encoder configuration (Media2): what one of the camera's encoder streams sends.</summary>
    public sealed class EncoderConfig
    {
        public string Token { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        /// <summary>ONVIF encoding name: H264, H265 (or JPEG).</summary>
        public string Encoding { get; set; } = string.Empty;

        /// <summary>Codec profile (e.g. Main); kept as the camera reports it.</summary>
        public string Profile { get; set; } = string.Empty;

        public Resolution Resolution { get; set; }

        public double FrameRate { get; set; }

        public int BitrateKbps { get; set; }

        public int GovLength { get; set; }

        public double Quality { get; set; }

        public bool ConstantBitRate { get; set; }

        public EncoderConfig Clone() => (EncoderConfig)MemberwiseClone();

        public bool SameAs(EncoderConfig o) =>
            Name == o.Name && Encoding == o.Encoding && Profile == o.Profile && Resolution.Equals(o.Resolution) &&
            Math.Abs(FrameRate - o.FrameRate) < 0.01 && BitrateKbps == o.BitrateKbps && GovLength == o.GovLength &&
            Math.Abs(Quality - o.Quality) < 0.01 && ConstantBitRate == o.ConstantBitRate;

        public override string ToString() =>
            Encoding + " " + Resolution + " " + FrameRate.ToString("0.##", CultureInfo.InvariantCulture) + " fps, GOP " + GovLength +
            ", up to " + BitrateKbps + " kbit/s, quality " + Quality.ToString("0", CultureInfo.InvariantCulture);
    }

    /// <summary>What one encoder configuration accepts for one encoding.</summary>
    public sealed class EncoderOption
    {
        public string Encoding { get; set; } = string.Empty;

        public IReadOnlyList<Resolution> Resolutions { get; set; } = Array.Empty<Resolution>();

        public IReadOnlyList<double> FrameRates { get; set; } = Array.Empty<double>();

        public IReadOnlyList<string> Profiles { get; set; } = Array.Empty<string>();

        public int GovMin { get; set; } = 1;

        public int GovMax { get; set; } = 255;

        public int BitrateMin { get; set; } = 1;

        public int BitrateMax { get; set; } = 100000;

        public double QualityMin { get; set; }

        public double QualityMax { get; set; } = 100;
    }

    public sealed partial class OnvifClient
    {
        public IReadOnlyList<EncoderConfig> GetVideoEncoderConfigurations()
        {
            XElement r = Call(Media2, "<tr2:GetVideoEncoderConfigurations/>");
            return r.Elements().Where(e => e.Name.LocalName == "Configurations").Select(ParseEncoder).ToList();
        }

        public IReadOnlyList<EncoderOption> GetVideoEncoderConfigurationOptions(string configurationToken)
        {
            XElement r = Call(Media2, "<tr2:GetVideoEncoderConfigurationOptions><tr2:ConfigurationToken>" + Escape(configurationToken) +
                                      "</tr2:ConfigurationToken></tr2:GetVideoEncoderConfigurationOptions>");
            var list = new List<EncoderOption>();
            foreach (XElement o in r.Elements().Where(e => e.Name.LocalName == "Options"))
            {
                int[] gov = Numbers((string?)o.Attribute("GovLengthRange")).Select(d => (int)d).ToArray();
                XElement? quality = Child(o, "QualityRange");
                XElement? bitrate = Child(o, "BitrateRange");
                list.Add(new EncoderOption
                {
                    Encoding = Text(o, "Encoding", deep: false),
                    Resolutions = o.Elements().Where(e => e.Name.LocalName == "ResolutionsAvailable")
                        .Select(e => new Resolution(Int(Text(e, "Width")), Int(Text(e, "Height")))).Where(x => x.Width > 0).Distinct().ToList(),
                    FrameRates = Numbers((string?)o.Attribute("FrameRatesSupported")).ToList(),
                    Profiles = ((string?)o.Attribute("ProfilesSupported") ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries),
                    GovMin = gov.Length == 2 ? gov[0] : 1,
                    GovMax = gov.Length == 2 ? gov[1] : 255,
                    QualityMin = quality == null ? 0 : Double(Text(quality, "Min")),
                    QualityMax = quality == null ? 100 : Double(Text(quality, "Max")),
                    BitrateMin = bitrate == null ? 1 : Int(Text(bitrate, "Min")),
                    BitrateMax = bitrate == null ? 100000 : Int(Text(bitrate, "Max")),
                });
            }

            return list;
        }

        public void SetVideoEncoderConfiguration(EncoderConfig c)
        {
            string body =
                "<tr2:SetVideoEncoderConfiguration><tr2:Configuration token=\"" + Escape(c.Token) + "\" GovLength=\"" + c.GovLength.ToString(CultureInfo.InvariantCulture) + "\"" +
                (string.IsNullOrEmpty(c.Profile) ? string.Empty : " Profile=\"" + Escape(c.Profile) + "\"") + ">" +
                "<tt:Name>" + Escape(c.Name) + "</tt:Name><tt:UseCount>1</tt:UseCount><tt:Encoding>" + Escape(c.Encoding) + "</tt:Encoding>" +
                "<tt:Resolution><tt:Width>" + c.Resolution.Width.ToString(CultureInfo.InvariantCulture) + "</tt:Width><tt:Height>" +
                c.Resolution.Height.ToString(CultureInfo.InvariantCulture) + "</tt:Height></tt:Resolution>" +
                "<tt:RateControl ConstantBitRate=\"" + (c.ConstantBitRate ? "true" : "false") + "\"><tt:FrameRateLimit>" +
                c.FrameRate.ToString("0.##", CultureInfo.InvariantCulture) + "</tt:FrameRateLimit><tt:BitrateLimit>" +
                c.BitrateKbps.ToString(CultureInfo.InvariantCulture) + "</tt:BitrateLimit></tt:RateControl>" +
                "<tt:Quality>" + c.Quality.ToString("0.##", CultureInfo.InvariantCulture) + "</tt:Quality></tr2:Configuration></tr2:SetVideoEncoderConfiguration>";
            Call(Media2, body);
        }

        private static EncoderConfig ParseEncoder(XElement e)
        {
            XElement? res = Child(e, "Resolution");
            XElement? rate = Child(e, "RateControl");
            return new EncoderConfig
            {
                Token = (string?)e.Attribute("token") ?? string.Empty,
                Name = Text(e, "Name", deep: false),
                Encoding = Text(e, "Encoding", deep: false),
                Profile = (string?)e.Attribute("Profile") ?? string.Empty,
                Resolution = res == null ? default : new Resolution(Int(Text(res, "Width")), Int(Text(res, "Height"))),
                FrameRate = rate == null ? 0 : Double(Text(rate, "FrameRateLimit")),
                BitrateKbps = rate == null ? 0 : Int(Text(rate, "BitrateLimit")),
                ConstantBitRate = string.Equals((string?)rate?.Attribute("ConstantBitRate"), "true", StringComparison.OrdinalIgnoreCase),
                GovLength = Int((string?)e.Attribute("GovLength")),
                Quality = Double(Text(e, "Quality", deep: false)),
            };
        }

        private static IEnumerable<double> Numbers(string? text) =>
            (text ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : double.NaN)
                .Where(d => !double.IsNaN(d));
    }
}
