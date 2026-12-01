/* Live ring: the most recent records of a track, shared with live-stream clients. Thread-safe. */
#ifndef EDGEREC_AXIS_LIVE_H
#define EDGEREC_AXIS_LIVE_H

#include <glib.h>

typedef struct {
    gint refs;
    guint64 seq;
    gint64 ts_us;
    guint32 flags;
    guint32 size;
    guint32 gen; /* video: format generation of the stream that produced it (see video_live_header); else 0 */
    guint8 data[];
} LiveFrame;

typedef struct LiveRing LiveRing;

LiveRing* live_ring_new(guint capacity);
void live_ring_free(LiveRing* r);

/* New frame with one reference; the caller fills data[0..size). */
LiveFrame* live_frame_new(gint64 ts_us, guint32 flags, guint32 size);
LiveFrame* live_frame_ref(LiveFrame* f);
void live_frame_unref(LiveFrame* f);

/* Takes over the caller's reference. */
void live_ring_push(LiveRing* r, LiveFrame* f);
/* Where a new client should start: the newest keyframe still held, else the next frame. */
guint64 live_ring_start_seq(LiveRing* r);
/* The seq the next pushed frame will get. */
guint64 live_ring_next_seq(LiveRing* r);
/* The newest keyframe held at or before ts_us (else the oldest keyframe held, else the next seq). */
guint64 live_ring_key_at_or_before(LiveRing* r, gint64 ts_us);
/* Frame seq (new reference), waiting up to timeout_ms for it. NULL on timeout or when it was
 * already overwritten (then *evicted is TRUE and the client should restart from live_ring_start_seq). */
LiveFrame* live_ring_get(LiveRing* r, guint64 seq, gint timeout_ms, gboolean* evicted);

#endif
