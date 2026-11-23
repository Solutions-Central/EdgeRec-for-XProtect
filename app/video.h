/* Video capture: one H.264 stream from VDO into the video track writer and live ring. */
#ifndef EDGEREC_VIDEO_H
#define EDGEREC_VIDEO_H

#include <glib.h>

typedef struct {
    guint width;  /* 0 = the camera's full resolution in its native aspect ratio */
    guint height;
    gdouble fps;
    guint gop; /* frames between keyframes */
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
