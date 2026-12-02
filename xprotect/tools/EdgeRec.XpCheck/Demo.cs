using System;
using System.Collections.Generic;
using System.Linq;
using EdgeRec.Plugin;

namespace EdgeRec.XpCheck
{
    /// <summary>
    /// A made-up site of eight EdgeRec Axis cameras with 30 days of history, for screenshots in documents (ui --demo). The
    /// cameras go through the same parsing as real ones (driver status JSON, camera stats), so the pages show them exactly
    /// as they would show real cameras. Nothing here is real data.
    /// </summary>
    internal static class Demo
    {
        private const double Gb = 1024.0 * 1024 * 1024;

        private sealed class Spec
        {
            public string Name;
            public string Model;
            public string Firmware;
            public string App = "0.9.1";
            public string Mode;            // continuous | people | vehicles | people_vehicles
            public double CardGb;
            public double Days;            // days of recordings on the card
            public double FullPercent;     // card use when it is not yet full
            public int Wear = -1;
            public string Server;
            public int Width;
            public int Height;
            public string Codec = "h265";
            public double Peak;            // busiest-hour minutes of video (objects-only modes)
        }

        private static readonly Spec[] Cameras =
        {
            new Spec { Name = "Lobby Entrance", Model = "AXIS P3267-LVE Dome Camera", Firmware = "12.11.77", Mode = "people", CardGb = 256, Days = 26, Wear = 6, Server = "RS-HQ-01", Width = 2592, Height = 1944, Peak = 38 },
            new Spec { Name = "Parking Lot North", Model = "AXIS Q1656-DLE Radar-Video Fusion Camera", Firmware = "12.11.147", Mode = "people_vehicles", CardGb = 256, Days = 19, Wear = 11, Server = "RS-HQ-01", Width = 2688, Height = 1512, Peak = 44 },
            new Spec { Name = "Loading Dock", Model = "AXIS P3285-LVE Dome Camera", Firmware = "12.11.77", Mode = "continuous", CardGb = 256, Days = 23, Server = "RS-WH-01", Width = 1920, Height = 1080, Codec = "av1" },
            new Spec { Name = "Front Gate", Model = "AXIS Q1656-DLE Radar-Video Fusion Camera", Firmware = "12.11.147", App = "0.9.0", Mode = "vehicles", CardGb = 256, Days = 31, Wear = 4, Server = "RS-HQ-01", Width = 2688, Height = 1512, Peak = 30 },
            new Spec { Name = "Warehouse Aisle 3", Model = "AXIS M3088-V Dome Camera", Firmware = "12.11.77", Mode = "people", CardGb = 128, Days = 9, FullPercent = 0.42, Server = "RS-WH-01", Width = 3840, Height = 2160, Peak = 26 },
            new Spec { Name = "Driveway South", Model = "AXIS P3267-LVE Dome Camera", Firmware = "12.11.77", Mode = "people_vehicles", CardGb = 128, Days = 24, Server = "RS-HQ-01", Width = 2592, Height = 1944, Peak = 22 },
            new Spec { Name = "Shipping Office", Model = "AXIS M3086-V Dome Camera", Firmware = "12.11.77", Mode = "continuous", CardGb = 256, Days = 29, Wear = 17, Server = "RS-WH-01", Width = 2304, Height = 1728, Codec = "h264" },
            new Spec { Name = "Rear Exit", Model = "AXIS P3268-LVE Dome Camera", Firmware = "12.11.77", Mode = "people_vehicles", CardGb = 128, Days = 33, Wear = 92, Server = "RS-HQ-01", Width = 3840, Height = 2160, Peak = 12 },
        };

        /// <summary>The latest release as the sample site sees it: the camera app its cameras run.</summary>
        public static Release Release() => new Release
        {
            Tag = "v0.10.0",
            Version = new Version(0, 9, 1),
            PageUrl = "https://github.com/" + ReleaseFeed.Repository + "/releases/tag/v0.10.0",
            PackageName = "EdgeRec_for_XProtect_0_9_1_aarch64.eap",
            PackageUrl = string.Empty,
            Published = DateTime.Now.Date.AddDays(-2).AddHours(10),
        };

        public static FleetSnapshot Fleet()
        {
            var cams = new List<CameraStatus>();
            int n = 0;
            foreach (Spec spec in Cameras)
            {
                var rnd = new Random(1000 + n);
                n++;
                DateTime nowUtc = DateTime.UtcNow;
                DateTime oldest = nowUtc.AddDays(-spec.Days).AddMinutes(-rnd.Next(0, 600));
                DateTime from = CameraHistory.RequestStartUtc(DateTime.Now, EdgeRec.Plugin.Fleet.HistoryDays);
                int hours = CameraHistory.HoursUntilNow(from);
                var seconds = new double[hours];
                for (int h = 0; h < hours; h++)
                {
                    DateTime start = from.AddHours(h);
                    if (start.AddHours(1) <= oldest) continue;
                    double s = Seconds(spec, start.ToLocalTime(), rnd);
                    if (start < oldest) s *= (start.AddHours(1) - oldest).TotalHours;
                    if (start.AddHours(1) > nowUtc) s *= Math.Max(0, (nowUtc - start).TotalHours);
                    seconds[h] = Math.Round(s);
                }

                // What the card holds: full cards keep 5 % free; a new camera's card is only partly used.
                double total = spec.CardGb * 1e9;
                double used = spec.FullPercent > 0 ? spec.FullPercent * total : 0.95 * total;
                double perSecond = used / Math.Max(1, seconds.Sum());
                double[] bytes = seconds.Select(s => Math.Round(s * perSecond * (0.9 + 0.2 * rnd.NextDouble()))).ToArray();
                double stored = bytes.Sum();
                double bitrate = perSecond * 8 * (spec.Mode == "continuous" ? 1 : 1.05);

                var status = new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["product"] = spec.Model,
                    ["serial"] = "B8A44F" + rnd.Next(0x100000, 0xFFFFFF).ToString("X6"),
                    ["firmware"] = spec.Firmware,
                    ["address"] = "http://192.168.20." + (10 + n) + "/",
                    ["app_version"] = spec.App,
                    ["app_status"] = "Running",
                    ["shipped_version"] = "0.9.1",
                    ["sd"] = new Dictionary<string, object>
                    {
                        ["total_kb"] = total / 1024,
                        ["free_kb"] = (total - stored) / 1024,
                        ["status"] = "OK",
                        ["wear"] = spec.Wear,
                    },
                    ["edgerec"] = new Dictionary<string, object>
                    {
                        ["now_us"] = Us(nowUtc),
                        ["video"] = new Dictionary<string, object>
                        {
                            ["codec"] = spec.Codec,
                            ["width"] = spec.Width,
                            ["height"] = spec.Height,
                            ["fps"] = 15,
                            ["bitrate_bps"] = Math.Round(bitrate * (0.8 + 0.4 * rnd.NextDouble())),
                            ["recording"] = spec.Mode == "continuous" || rnd.NextDouble() < 0.4,
                            ["settings_refused"] = false,
                            ["write_dropped"] = 0,
                        },
                        ["sub"] = new Dictionary<string, object>
                        {
                            ["codec"] = "h264",
                            ["width"] = spec.Width * 768 / spec.Height > 1024 ? 1280 : 1024,
                            ["height"] = spec.Width * 768 / spec.Height > 1024 ? 720 : 768,
                            ["fps"] = 10,
                            ["active"] = n % 3 == 0,
                            ["clients"] = n % 3 == 0 ? 1 : 0,
                        },
                        ["settings"] = new Dictionary<string, object>
                        {
                            ["recording"] = spec.Mode,
                            ["zipstream"] = "high",
                            ["gop_mode"] = "dynamic",
                            ["max_gop"] = 150,
                            ["pre_buffer_s"] = 3,
                            ["post_buffer_s"] = 5,
                        },
                        ["storage"] = new Dictionary<string, object>
                        {
                            ["open"] = true,
                            ["disk_total"] = total,
                            ["disk_free"] = total - stored,
                        },
                        ["tracks"] = new Dictionary<string, object>
                        {
                            ["video"] = new Dictionary<string, object>
                            {
                                ["bytes"] = stored,
                                ["oldest_us"] = Us(oldest),
                                ["newest_us"] = Us(nowUtc.AddSeconds(-rnd.Next(5, 600))),
                                ["write_errors"] = 0,
                            },
                        },
                    },
                };

                CameraStatus c = CameraStatus.From("demo-" + n, spec.Name, true, status, EdgeRecProduct.Axis);
                c.RecordingServer = spec.Server;
                c.History = CameraHistory.From(new Dictionary<string, object>
                {
                    ["from_us"] = Us(from),
                    ["bucket_s"] = 3600,
                    ["bytes"] = bytes.Cast<object>().ToArray(),
                    ["video_s"] = seconds.Cast<object>().ToArray(),
                });
                cams.Add(c);
            }

            return new FleetSnapshot(cams.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase), DateTime.Now);
        }

        /// <summary>Seconds of video in an hour: all of it when continuous, else following when people and vehicles come by.</summary>
        private static double Seconds(Spec spec, DateTime local, Random rnd)
        {
            if (spec.Mode == "continuous") return 3600;
            double hour = local.Hour + 0.5;
            bool weekend = local.DayOfWeek == DayOfWeek.Saturday || local.DayOfWeek == DayOfWeek.Sunday;
            double people = Bump(hour, 8.5, 1.6) + 0.8 * Bump(hour, 12.5, 1.2) + Bump(hour, 17, 1.5) + 0.25 * Bump(hour, 14.5, 3.5);
            double vehicles = Bump(hour, 7.8, 1.2) + 0.6 * Bump(hour, 12, 2) + Bump(hour, 17.3, 1.4) + 0.15 * Bump(hour, 21, 2);
            double shape;
            switch (spec.Mode)
            {
                case "people": shape = people; break;
                case "vehicles": shape = vehicles; break;
                default: shape = 0.6 * people + 0.6 * vehicles; break;
            }

            double night = 0.03 + 0.04 * rnd.NextDouble();
            double minutes = spec.Peak * Math.Min(1, shape) * (weekend ? 0.35 : 1) * (0.75 + 0.5 * rnd.NextDouble());
            return Math.Min(3600, 60 * Math.Max(minutes, spec.Peak * night));
        }

        private static double Bump(double x, double center, double width) => Math.Exp(-Math.Pow((x - center) / width, 2));

        private static double Us(DateTime utc) => (utc.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).Ticks / 10.0;
    }
}
