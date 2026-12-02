/* Video capture: one stream from VDO into the video track writer and live ring. */
#ifndef EDGEREC_AXIS_VIDEO_H
#define EDGEREC_AXIS_VIDEO_H

#include <glib.h>

#define TRIGGER_PEOPLE   0x1u
#define TRIGGER_VEHICLES 0x2u

/* What gets recorded. Changing it does not restart the encoder. */
typedef struct {
    gboolean objects_only; /* FALSE: continuous; TRUE: only while the trigger objects are in view */
    guint trigger_mask;    /* TRIGGER_PEOPLE | TRIGGER_VEHICLES */
    guint pre_s;           /* seconds kept before the first detection */
    guint post_s;          /* seconds kept after the last detection */
} RecordPolicy;

/* The recording stream settings. See config.c for defaults and the API names. */
typedef struct {
    RecordPolicy rec;
    guint width;  /* 0 = the camera's full resolution in its native aspect ratio */
    guint height;
    gdouble fps;
    guint32 codec;      /* CODEC_BEST (AV1, else H.265, else H.264), ERS_CODEC_AV1, _H265 or _H264 */
    guint gop;          /* frames between keyframes (base length when the GOP is dynamic) */
    guint zip_strength; /* Zipstream: 0 off, 10 low, 20 medium, 30 high, 40 higher, 50 extreme */
    gboolean dynamic_gop;
    guint max_gop;      /* upper limit for a dynamic GOP, in frames */
    guint rc_mode;      /* VdoRateControlMode: 1 VBR, 2 MBR, 3 ABR */
    guint bitrate_kbps; /* MBR: maximum, ABR: target; 0 = none */
    guint compression;  /* Axis compression 0..100 */
    guint h264_profile; /* VdoH264Profile: 0 baseline, 1 main, 2 high */
    gboolean live_align; /* hold live video so scene metadata reaches clients first (see align.h) */
    /* Live sub stream (substream.h): smaller, never recorded. */
    gboolean sub_h265;
    guint sub_width;  /* 0 = auto: the largest size in the native aspect ratio below 1 MP */
    guint sub_height;
    gdouble sub_fps;
} VideoConfig;

typedef struct {
    guint32 codec;
    guint width;
    guint height;
    gdouble fps;
    guint32 bitrate_bps;
    guint64 frames;
    guint64 keyframes;
    gboolean settings_refused; /* the camera refused the configured settings; running on its defaults */
    guint32 codec_requested;   /* the configured codec (stats.codec is what the encoder runs) */
    gboolean codec_fallback;   /* a codec was set that the camera cannot encode: recording the next one it can */
    gboolean recording;        /* video is being written now (always, in continuous mode) */
    guint64 write_dropped;     /* frames not written because the card fell more than 30 s behind */
} VideoStats;

/* Starts capture. Stream problems are retried; the app keeps running. */
gboolean video_start(const VideoConfig* cfg, GMainLoop* loop);
void video_stop(void);
gboolean video_failed(void);
void video_stats(VideoStats* out);

void video_get_config(VideoConfig* out);
/* Applies new settings (the stream is reopened). Returns TRUE if anything changed. */
gboolean video_set_config(const VideoConfig* cfg);
/* Writes the live-stream header for the video being captured now and returns its format generation. A new
 * generation starts whenever the codec, size or frame rate changes; every frame carries its generation
 * (LiveFrame.gen), so a live client can tell when its header no longer fits. */
guint32 video_live_header(guint8* out);
/* Asks the encoder for a keyframe as soon as possible. */
void video_force_keyframe(void);
/* The scene analytics saw objects of these kinds (TRIGGER_*) at this time. Drives objects-only recording. */
void video_note_detection(gint64 utc_us, guint kinds);

gboolean video_native_resolution(guint* width, guint* height);
/* Appends a JSON array of the resolutions the camera offers, e.g. ["2592x1944",...]. */
void video_append_resolutions(GString* json);

#endif
