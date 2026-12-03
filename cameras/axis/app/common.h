/* Shared definitions for EdgeRec Axis. */
#ifndef EDGEREC_AXIS_COMMON_H
#define EDGEREC_AXIS_COMMON_H

#include <glib.h>

#define EDGEREC_AXIS_VERSION "0.9.2"

/* On-disk segment format, all integers little-endian. See docs/FORMAT.md.
 *
 * Header (32 bytes):
 *   0  char[4] magic "ERS1"
 *   4  u32     header size (32)
 *   8  u32     codec (1 = H.264, 2 = H.265, 3 = AV1)
 *   12 u16     width
 *   14 u16     height
 *   16 i64     start time, UTC microseconds (first frame); 0 in a live stream
 *   24 u32     nominal frame rate x 1000
 *   28 u32     reserved (0)
 *
 * Then one record per frame (16-byte header + payload):
 *   0  i64     capture time, UTC microseconds
 *   8  u32     payload size in bytes
 *   12 u32     flags (bit 0 = keyframe)
 *   16 ...     payload: H.26x: an Annex-B access unit (keyframes carry SPS/PPS); AV1: a temporal unit of OBUs as the
 *              encoder writes them (keyframes carry the sequence header)
 */
#define ERS_MAGIC       "ERS1"
#define ERS_HEADER_SIZE 32u
#define ERS_RECORD_SIZE 16u
#define ERS_FLAG_KEY    0x1u /* keyframe; every metadata record is a keyframe */
#define ERS_FLAG_HEARTBEAT 0x2u /* live streams only: empty record sent while idle */
#define ERS_MAX_FRAME   (16u * 1024u * 1024u)

/* Codec / payload ids. */
#define ERS_CODEC_H264            1u
#define ERS_CODEC_H265            2u
#define ERS_CODEC_AV1             3u /* ARTPEC-9 and later */
#define CODEC_BEST                0u /* a setting, not a stream: AV1, else H.265, else H.264 (what the camera can encode) */
#define ERS_CODEC_AXIS_SCENE_JSON 16u /* com.axis.analytics_scene_description.v0.beta */
#define ERS_CODEC_AXIS_TRACK_JSON 17u /* com.axis.consolidated_track.v1.beta */
#define ERS_CODEC_ACTIVITY_JSON   18u /* EdgeRec Axis activity periods: {"start":us,"end":us,"kinds":n} */

/* Tracks recorded side by side; each has its own directory and index. */
enum { TRACK_VIDEO = 0, TRACK_SCENE = 1, TRACK_OBJTRACK = 2, TRACK_ACTIVITY = 3, TRACK_COUNT = 4 };

/* "h264", "h265", "av1" or "best" (the API's names); "H.264", "H.265", "AV1" or "Best Available" for people. */
const gchar* codec_name(guint32 codec);
const gchar* codec_label(guint32 codec);

const gchar* track_name(guint track);
gint track_from_name(const gchar* name); /* -1 if unknown */

typedef struct {
    guint32 codec;
    guint16 width;
    guint16 height;
    gint64 start_us;
    guint32 fps_milli;
} ErsHeader;

void ers_encode_header(const ErsHeader* h, guint8* out);
gboolean ers_decode_header(const guint8* in, ErsHeader* h);
void ers_encode_record(gint64 ts_us, guint32 size, guint32 flags, guint8* out);
void ers_decode_record(const guint8* in, gint64* ts_us, guint32* size, guint32* flags);

#endif
