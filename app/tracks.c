#include "tracks.h"

#include "common.h"

/* Video segments are short so playback can start close to any point; metadata is small, so longer. */
#define VIDEO_SEGMENT_US (2 * G_USEC_PER_SEC)
#define META_SEGMENT_US  (10 * G_USEC_PER_SEC)

static TrackWriter* writers[TRACK_COUNT];
static LiveRing* rings[TRACK_COUNT];

void tracks_init(void) {
    writers[TRACK_VIDEO]    = writer_new(TRACK_VIDEO, ERS_CODEC_H264, VIDEO_SEGMENT_US);
    writers[TRACK_SCENE]    = writer_new(TRACK_SCENE, ERS_CODEC_AXIS_SCENE_JSON, META_SEGMENT_US);
    writers[TRACK_OBJTRACK] = writer_new(TRACK_OBJTRACK, ERS_CODEC_AXIS_TRACK_JSON, META_SEGMENT_US);
    writers[TRACK_ACTIVITY] = writer_new(TRACK_ACTIVITY, ERS_CODEC_ACTIVITY_JSON, (gint64)3600 * G_USEC_PER_SEC);
    rings[TRACK_ACTIVITY]   = live_ring_new(8);
    rings[TRACK_VIDEO]      = live_ring_new(512); /* must hold a whole (dynamic) GOP so live can start at a keyframe */
    rings[TRACK_SCENE]      = live_ring_new(64);
    rings[TRACK_OBJTRACK]   = live_ring_new(64);
}

void tracks_free(void) {
    for (guint t = 0; t < TRACK_COUNT; t++) {
        writer_free(writers[t]);
        live_ring_free(rings[t]);
        writers[t] = NULL;
        rings[t]   = NULL;
    }
}

TrackWriter* track_writer(guint track) {
    return track < TRACK_COUNT ? writers[track] : NULL;
}

LiveRing* track_ring(guint track) {
    return track < TRACK_COUNT ? rings[track] : NULL;
}

void tracks_set_storage(gboolean on) {
    for (guint t = 0; t < TRACK_COUNT; t++)
        writer_set_storage(writers[t], on);
}
