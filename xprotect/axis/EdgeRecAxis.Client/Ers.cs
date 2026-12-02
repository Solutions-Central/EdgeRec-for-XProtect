using System;
using System.Collections.Generic;

namespace EdgeRecAxis.Client
{
    public enum EdgeTrack
    {
        Video,
        Scene,
        ObjTrack,
    }

    public static class EdgeTracks
    {
        public static string Name(EdgeTrack track) => track switch
        {
            EdgeTrack.Video => "video",
            EdgeTrack.Scene => "scene",
            _ => "objtrack",
        };
    }

    /// <summary>Times on the wire are UTC microseconds since 1970.</summary>
    public static class EdgeTime
    {
        private const long EpochTicks = 621355968000000000L;

        public static readonly long MaxMicros = (DateTime.MaxValue.Ticks - EpochTicks) / 10;

        public static DateTime ToUtc(long micros)
        {
            if (micros < 0) micros = 0;
            if (micros > MaxMicros) micros = MaxMicros;
            return new DateTime(EpochTicks + (micros * 10), DateTimeKind.Utc);
        }

        public static long ToMicros(DateTime time)
        {
            if (time.Kind == DateTimeKind.Local) time = time.ToUniversalTime();
            return (time.Ticks - EpochTicks) / 10;
        }

        /// <summary>t - span, never below 0 and without overflow.</summary>
        public static long Minus(long micros, TimeSpan span)
        {
            long d = span.Ticks / 10;
            return d >= micros ? 0 : micros - d;
        }

        /// <summary>t + span, never above <see cref="MaxMicros"/> and without overflow.</summary>
        public static long Plus(long micros, TimeSpan span)
        {
            long d = span.Ticks / 10;
            return d >= MaxMicros - micros ? MaxMicros : micros + d;
        }
    }

    /// <summary>The 32-byte header of a segment file or live stream (see the ACAP's docs/FORMAT.md).</summary>
    public sealed class ErsHeader
    {
        public const int Size = 32;
        public const uint CodecH264 = 1;
        public const uint CodecH265 = 2;
        public const uint CodecAV1 = 3;
        public const uint CodecAxisSceneJson = 16;
        public const uint CodecAxisTrackJson = 17;

        public uint Codec { get; private set; }

        public int Width { get; private set; }

        public int Height { get; private set; }

        public long StartMicros { get; private set; }

        public double Fps { get; private set; }

        public static ErsHeader Parse(byte[] b, int offset)
        {
            if (b.Length - offset < Size || b[offset] != 'E' || b[offset + 1] != 'R' || b[offset + 2] != 'S' || b[offset + 3] != '1'
                || BitConverter.ToUInt32(b, offset + 4) != Size)
                throw new FormatException("not an EdgeRec Axis segment header");
            return new ErsHeader
            {
                Codec = BitConverter.ToUInt32(b, offset + 8),
                Width = BitConverter.ToUInt16(b, offset + 12),
                Height = BitConverter.ToUInt16(b, offset + 14),
                StartMicros = BitConverter.ToInt64(b, offset + 16),
                Fps = BitConverter.ToUInt32(b, offset + 24) / 1000.0,
            };
        }
    }

    /// <summary>One frame (video) or one message (metadata).</summary>
    public sealed class ErsRecord
    {
        public const int HeaderSize = 16;
        public const uint FlagKey = 0x1;
        public const uint FlagHeartbeat = 0x2;
        public const int MaxSize = 16 * 1024 * 1024;

        public ErsRecord(long micros, uint flags, byte[] data)
        {
            Micros = micros;
            Flags = flags;
            Data = data;
        }

        public long Micros { get; }

        public uint Flags { get; }

        public byte[] Data { get; }

        public bool IsKey => (Flags & FlagKey) != 0;

        public bool IsHeartbeat => (Flags & FlagHeartbeat) != 0;
    }

    /// <summary>A keyframe and the frames that depend on it. For metadata every message is its own group.</summary>
    public sealed class Gop
    {
        public Gop(IReadOnlyList<ErsRecord> frames, uint codec)
        {
            if (frames.Count == 0) throw new ArgumentException("empty group", nameof(frames));
            Frames = frames;
            Codec = codec;
        }

        public IReadOnlyList<ErsRecord> Frames { get; }

        /// <summary>Codec id of the segment the group came from (<see cref="ErsHeader.CodecH264"/> etc.).</summary>
        public uint Codec { get; }

        public long StartMicros => Frames[0].Micros;

        public long EndMicros => Frames[Frames.Count - 1].Micros;
    }

    /// <summary>A downloaded segment, split into groups of pictures.</summary>
    public sealed class Segment
    {
        private Segment(ErsHeader header, IReadOnlyList<Gop> gops)
        {
            Header = header;
            Gops = gops;
        }

        public ErsHeader Header { get; }

        public IReadOnlyList<Gop> Gops { get; }

        public long StartMicros => Gops[0].StartMicros;

        public long EndMicros => Gops[Gops.Count - 1].EndMicros;

        /// <summary>Parses a segment file. Returns null when it holds no complete group.</summary>
        public static Segment? Parse(byte[] bytes)
        {
            ErsHeader header = ErsHeader.Parse(bytes, 0);
            var gops = new List<Gop>();
            List<ErsRecord>? current = null;
            int off = ErsHeader.Size;
            while (off + ErsRecord.HeaderSize <= bytes.Length)
            {
                long micros = BitConverter.ToInt64(bytes, off);
                uint size = BitConverter.ToUInt32(bytes, off + 8);
                uint flags = BitConverter.ToUInt32(bytes, off + 12);
                if (size > ErsRecord.MaxSize || off + ErsRecord.HeaderSize + (long)size > bytes.Length) break;
                var data = new byte[size];
                Buffer.BlockCopy(bytes, off + ErsRecord.HeaderSize, data, 0, (int)size);
                off += ErsRecord.HeaderSize + (int)size;
                var record = new ErsRecord(micros, flags, data);
                if (record.IsHeartbeat || size == 0) continue;
                if (record.IsKey)
                {
                    if (current != null) gops.Add(new Gop(current, header.Codec));
                    current = new List<ErsRecord>();
                }

                current?.Add(record); // frames before the first keyframe cannot be decoded and are dropped
            }

            if (current != null) gops.Add(new Gop(current, header.Codec));
            return gops.Count == 0 ? null : new Segment(header, gops);
        }
    }

    public sealed class SegmentInfo
    {
        public SegmentInfo(long start, long end, long bytes)
        {
            StartMicros = start;
            EndMicros = end;
            Bytes = bytes;
        }

        public long StartMicros { get; }

        public long EndMicros { get; }

        public long Bytes { get; }
    }

    public sealed class TimeRange
    {
        public TimeRange(long start, long end)
        {
            StartMicros = start;
            EndMicros = end;
        }

        public long StartMicros { get; }

        public long EndMicros { get; }
    }
}
