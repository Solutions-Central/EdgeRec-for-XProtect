# EdgeRec camera API and storage format

What an EdgeRec camera app records and serves. The EdgeRec Axis app (`cameras/axis`) implements it; other camera families
implement the same API, so the XProtect side (drivers' playback and live code, the plug-in's pages) stays shared. Where a
detail is specific to one family it says so.

## Tracks

| Track      | Codec id | Payload                                                        | Segment length |
|------------|----------|----------------------------------------------------------------|----------------|
| `video`    | 1, 2, 3  | H.264 (1) or H.265 (2) Annex-B access units, keyframes carry SPS/PPS; AV1 (3) temporal units of OBUs, keyframes carry the sequence header | ~2 s (cut at a keyframe) |
| `scene`    | 16       | Axis `com.axis.analytics_scene_description.v0.beta` JSON, one message per record | ~10 s |
| `objtrack` | 17       | Axis `com.axis.consolidated_track.v1.beta` JSON, one message per record | ~10 s |
| `activity` | 18       | JSON `{"start":us,"end":us,"kinds":k}`: a period when the analytics saw people (k bit 0) and/or vehicles (bit 1); ends after a 3 s gap, split at 10 min | ~1 h |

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

Served through the camera's web server with the camera's own authentication (admin). EdgeRec Axis:
`http(s)://<camera>/local/edgerec_axis/api/<endpoint>`. All endpoints take `track=video|scene|objtrack`
(default `video`).

| Endpoint | Parameters | Returns |
|----------|------------|---------|
| `status` | | JSON: version, camera clock, video format and bitrate, `sub` (the live sub stream: codec, size, fps, `active`, `clients`; while idle, the size it opens with), `recording` (writing now), `write_dropped` (frames lost because the card fell 30 s behind), `live` (`metadata_delay_ms`: 90th percentile of how long after capture scene metadata arrives; `video_delay_ms`: how long after capture live video is sent), disk usage, per-track counts, `settings` (the recording stream settings below) |
| `recordings` | `from`, `to` (µs, optional) | JSON `segments: [[start_us, end_us, bytes], ...]`, max 50 000 |
| `ranges` | `from`, `to`, `gap_ms` (default 1500) | JSON `ranges: [[start_us, end_us], ...]`: continuous recorded spans |
| `segment` | `start` (exact segment start) or `at` (any time) | the segment file |
| `live` | `stream=sub` (video only) | chunked stream: header (start 0), then records as they arrive; video asks the encoder for a keyframe and starts on it (falls back to the newest keyframe held after 1.5 s); with `live_align` on, every frame after the first is sent `video_delay_ms` after capture; a heartbeat record every 2 s while idle. The header holds for the whole connection: when the encoder reopens with another codec, size or frame rate, the camera ends live video streams and clients reconnect to get the new header. `stream=sub` is the live sub stream: smaller, never recorded, encoded only while a client watches it (and 10 s after the last one leaves) |
| `activity` | `from`, `to` (µs), `kinds` (`people`, `vehicles`, `both`), `gap_ms` | JSON `ranges: [[start_us, end_us, kinds], ...]`, including periods in the segment still being written and the period in progress |
| `stats` | `from` (µs), `bucket` (seconds, 60..604800, default 3600), `count` (1..2000, default 24) | JSON `bytes: [...]` (what the recordings on the card take in each bucket, all tracks; a segment's bytes are shared out by time) and `video_s: [...]` (seconds of video recorded; gaps under 1 s between segments count as recorded). Only what is still on the card counts |
| `config` | GET | JSON: the recording stream settings below, plus `native`, `resolutions` (what the camera offers), `settings_refused` |
| `config` | POST form fields | changes any of the settings below; all or none are applied, saved on the camera; the stream reopens only for encoder changes; 400 with the reason when refused |
| `keyframe` | POST | asks the encoder for a keyframe now |

### Recording stream settings (`config`)

| Name | Values | Default |
|------|--------|---------|
| `codec` | `best`: AV1 where the camera can encode it (ARTPEC-9), else H.265, else H.264; `av1`, `h265`, `h264` (a codec the camera cannot encode falls back the same way; status `video.codec_fallback`) | `best` |
| `resolution` | `native` or one of `resolutions`, e.g. `1920x1440` | `native` |
| `fps` | 1–60 | 15 |
| `zipstream` | `off`, `low`, `medium`, `high`, `higher`, `extreme` | `high` |
| `gop_mode` | `fixed`, `dynamic` | `dynamic` |
| `gop_length` | 1–1023 frames (lower limit when dynamic) | 30 |
| `max_gop` | 1–1023 frames, ≥ `gop_length` | 150 |
| `bitrate_control` | `vbr`, `mbr`, `abr` | `vbr` |
| `bitrate_kbps` | 0–100000 (required for `mbr`/`abr`) | 0 |
| `compression` | 0–100 | 30 |
| `h264_profile` | `baseline`, `main`, `high` | `main` |
| `recording` | `people_vehicles`, `people`, `vehicles`, `continuous` | `people_vehicles` |
| `pre_buffer_s` | 0–30 | 3 |
| `post_buffer_s` | 0–120 | 5 |
| `live_align` | `auto`, `off` | `auto` |
| `sub_codec` | `h264`, `h265` | `h264` |
| `sub_resolution` | `auto` or `WxH` from `resolutions` | `auto`: the largest size in the native aspect ratio below 1 MP |
| `sub_fps` | 1-60 | 10 |

Except in `continuous` mode the camera's scene analytics drive recording: video is written from `pre_buffer_s`
before the first detection (taken from the live buffer, starting at a keyframe) until `post_buffer_s` after the
last one. Metadata tracks are always recorded. Video is written to the card on its own thread behind a 30 s queue,
so a slow card never holds up live video.

`live_align` lines up live bounding boxes. The scene analytics publish each frame's metadata some time after the
frame is captured (about 0.6–0.8 s on the P3267-LVE). XProtect Smart Client holds metadata that arrives before its
frame until the frame is shown, but draws late metadata as soon as it arrives, so boxes would trail the picture.
With `auto`, live video is held until capture time + the 90th percentile of recent metadata delays + 0.1 s
(reconsidered every 5 s, moving at most 0.1 s at a time; at most 2 s). Recordings are not affected.

## Retention

When free space on the card drops below 5 %, the oldest segments of all tracks are deleted,
oldest first, until 6 % is free (at most 400 per 15-second pass).
