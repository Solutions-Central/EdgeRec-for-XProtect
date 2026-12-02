using EdgeRecAxis.Client;
using VideoOS.Platform.DriverFramework.Data;

namespace EdgeRecAxisDriver
{
    /// <summary>The camera's codec ids (ERS header) as XProtect's video codec types.</summary>
    internal static class Codecs
    {
        /// <summary>
        /// AV1 in XProtect's GenericByteData video packets (VideoOS.Platform.Primitives.GenericByteData
        /// VideoStreamDataPacketCodecType.AV1 = 15, XProtect 2026 R1). The driver framework's VideoCodecType lists the same
        /// values for the other codecs (H264 = 10, H265 = 14) but has no AV1 constant yet.
        /// </summary>
        public const uint AV1 = 15;

        public static uint ToXProtect(uint ersCodec) =>
            ersCodec == ErsHeader.CodecAV1 ? AV1 : ersCodec == ErsHeader.CodecH265 ? VideoCodecType.H265 : VideoCodecType.H264;

        public static string Label(uint ersCodec) =>
            ersCodec == ErsHeader.CodecAV1 ? "AV1" : ersCodec == ErsHeader.CodecH265 ? "H.265" : ersCodec == ErsHeader.CodecH264 ? "H.264" : "codec " + ersCodec;
    }
}
