/* Live sub stream: a second, smaller video stream for small views (XProtect adaptive streaming). It is never recorded.
 * Its encoder runs only while live clients watch it, and for a short while after the last one leaves, so a client
 * switching between streams does not restart it each time. Settings: sub_codec, sub_resolution, sub_fps (config.c). */
#ifndef EDGEREC_AXIS_SUBSTREAM_H
#define EDGEREC_AXIS_SUBSTREAM_H

#include <glib.h>

#include "live.h"

typedef struct {
    guint32 codec;   /* ERS_CODEC_H264 / ERS_CODEC_H265 */
    guint width;     /* of the running encoder; while idle, the size it would open with */
    guint height;
    gdouble fps;
    gboolean active; /* the encoder is running */
    gint clients;
    guint64 frames;
} SubStats;

void substream_start(void);
void substream_stop(void);
LiveRing* substream_ring(void);

/* A live client starts watching: starts the encoder if it is idle and waits up to timeout_ms for it to run, so the
 * header the client gets describes the frames that follow. */
void substream_client_add(gint timeout_ms);
void substream_client_remove(void);

/* Live-stream header of the sub stream and its format generation (see video_live_header). */
guint32 substream_live_header(guint8* out);
void substream_force_keyframe(void);

/* The sub stream settings changed: a running encoder reopens with them. */
void substream_settings_changed(void);
void substream_stats(SubStats* out);

#endif
