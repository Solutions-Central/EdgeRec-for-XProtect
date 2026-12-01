using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace EdgeRecAxis.Setup
{
    /// <summary>
    /// What a camera's card holds per hour (the camera app's "stats"): bytes of recordings (all tracks) and seconds of video.
    /// Only what is still on the card counts, so hours older than the oldest recording are empty.
    /// </summary>
    public sealed class CameraHistory
    {
        public const int HourSeconds = 3600;

        public DateTime FromUtc { get; private set; }

        public int BucketSeconds { get; private set; }

        public double[] Bytes { get; private set; }

        public double[] VideoSeconds { get; private set; }

        /// <summary>The first hour to ask for, so the history covers the last <paramref name="days"/> local days.</summary>
        public static DateTime RequestStartUtc(DateTime nowLocal, int days)
        {
            DateTime start = nowLocal.Date.AddDays(1 - days).ToUniversalTime();
            return new DateTime(start.Year, start.Month, start.Day, start.Hour, 0, 0, DateTimeKind.Utc);
        }

        /// <summary>Hours from <paramref name="fromUtc"/> up to and including the current one.</summary>
        public static int HoursUntilNow(DateTime fromUtc) => (int)Math.Floor((DateTime.UtcNow - fromUtc).TotalHours) + 1;

        public static CameraHistory From(Dictionary<string, object> stats)
        {
            var h = new CameraHistory
            {
                FromUtc = DateTimeOffset.FromUnixTimeMilliseconds((long)(Num(stats, "from_us") / 1000)).UtcDateTime,
                BucketSeconds = (int)Num(stats, "bucket_s"),
                Bytes = Array(stats, "bytes"),
                VideoSeconds = Array(stats, "video_s"),
            };
            if (h.BucketSeconds <= 0 || h.Bytes.Length == 0) throw new InvalidOperationException("The camera sent no statistics.");
            return h;
        }

        /// <summary>Totals of the buckets that start in [fromUtc, toUtc).</summary>
        public (double Bytes, double Seconds) Sum(DateTime fromUtc, DateTime toUtc)
        {
            double bytes = 0, seconds = 0;
            for (int i = 0; i < Bytes.Length; i++)
            {
                DateTime start = FromUtc.AddSeconds((double)i * BucketSeconds);
                if (start < fromUtc || start >= toUtc) continue;
                bytes += Bytes[i];
                if (i < VideoSeconds.Length) seconds += VideoSeconds[i];
            }

            return (bytes, seconds);
        }

        public DateTime EndUtc => FromUtc.AddSeconds((double)Bytes.Length * BucketSeconds);

        private static double[] Array(Dictionary<string, object> o, string key) =>
            o.TryGetValue(key, out object v) && v is IEnumerable e && !(v is string)
                ? e.Cast<object>().Select(x => x == null ? 0 : Convert.ToDouble(x, CultureInfo.InvariantCulture)).ToArray()
                : new double[0];

        private static double Num(Dictionary<string, object> o, string key) =>
            o.TryGetValue(key, out object v) && v != null ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : 0;
    }
}
