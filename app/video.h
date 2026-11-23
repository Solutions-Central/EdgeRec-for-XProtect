/* Video capture: one H.264 stream from VDO into the video track writer and live ring. */
#ifndef EDGEREC_VIDEO_H
#define EDGEREC_VIDEO_H

#include <glib.h>

typedef struct {
    guint width;  /* 0 = the camera's full resolution in its native aspect ratio */
    guint height;
    gdouble fps;
    gboolean h265;
    guint gop;          /* frames between keyframes (base length when the GOP is dynamic) */
    guint zip_strength; /* Zipstream: 0 off, 10 low, 20 medium, 30 high, 40 higher, 50 extreme */
    gboolean dynamic_gop;
    guint max_gop; /* upper limit for a dynamic GOP, in frames */
} VideoConfig;

typedef struct {
    guint32 codec;
    guint width;
    guint height;
    gdouble fps;
    guint32 bitrate_bps;
    guint64 frames;
    guint64 keyframes;
} VideoStats;

/* Starts capture. If the capture thread later fails it quits loop (the app is then respawned). */
gboolean video_start(const VideoConfig* cfg, GMainLoop* loop);
void video_stop(void);
gboolean video_failed(void);
void video_stats(VideoStats* out);

#endif
