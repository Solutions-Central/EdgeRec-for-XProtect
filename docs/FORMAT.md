# edgerec storage format and API

## Tracks

| Track      | Codec id | Payload                                                        | Segment length |
|------------|----------|----------------------------------------------------------------|----------------|
| `video`    | 1        | H.264 Annex-B access units; keyframes carry SPS/PPS            | ~2 s (cut at a keyframe) |
| `scene`    | 16       | Axis `com.axis.analytics_scene_description.v0.beta` JSON, one message per record | ~10 s |
| `objtrack` | 17       | Axis `com.axis.consolidated_track.v1.beta` JSON, one message per record | ~10 s |

Metadata is stored exactly as the camera produced it. Translation to ONVIF for XProtect
metadata search happens on the XProtect side.

## Segment file

On the SD card: `<app storage>/rec/<track>/<YYYYMMDDHH UTC>/<start_us>_<end_us>.ers`
(`<start_us>.part` while being written). All integers are little-endian; all times are
UTC microseconds since 1970.

Header, 32 bytes:

| Offset | Type    | Field                                   |
|--------|---------|-----------------------------------------|
| 0      | char[4] | `ERS1`                                  |
| 4      | u32     | header size (32)                        |
| 8      | u32     | codec id (table above)                  |
| 12     | u16     | width (video only)                      |
| 14     | u16     | height (video only)                     |
| 16     | i64     | start time (first record); 0 in a live stream |
| 24     | u32     | nominal frame rate x 1000 (video only)  |
| 28     | u32     | reserved                                |

Then records, each a 16-byte header followed by the payload:

| Offset | Type | Field                                             |
|--------|------|---------------------------------------------------|
| 0      | i64  | capture time                                      |
| 8      | u32  | payload size                                      |
| 12     | u32  | flags: bit 0 keyframe, bit 1 heartbeat (live only, size 0) |

Every video segment starts with a keyframe. Every metadata record has the keyframe bit set.

## HTTP API

Served through the camera's web server with the camera's own authentication (admin):
`http(s)://<camera>/local/edgerec/api/<endpoint>`. All endpoints take `track=video|scene|objtrack`
(default `video`).

| Endpoint | Parameters | Returns |
|----------|------------|---------|
| `status` | | JSON: version, camera clock, video format and bitrate, disk usage, per-track counts |
| `recordings` | `from`, `to` (µs, optional) | JSON `segments: [[start_us, end_us, bytes], ...]`, max 50 000 |
| `ranges` | `from`, `to`, `gap_ms` (default 1500) | JSON `ranges: [[start_us, end_us], ...]`: continuous recorded spans |
| `segment` | `start` (exact segment start) or `at` (any time) | the segment file |
| `live` | | chunked stream: header (start 0), then records as they arrive; video starts at the newest keyframe; a heartbeat record every 2 s while idle |

## Retention

When free space on the card drops below 5 %, the oldest segments of all tracks are deleted,
oldest first, until 6 % is free (at most 400 per 15-second pass).
