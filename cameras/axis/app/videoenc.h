/* Encoder helpers shared by the recording stream (video.c) and the live sub stream (substream.c). */
#ifndef EDGEREC_AXIS_VIDEOENC_H
#define EDGEREC_AXIS_VIDEOENC_H

#include <glib.h>

#include "live.h"
#include "vdo-stream.h"
#include "video.h"

/* A VDO stream on channel 1 with these settings (width/height 0 = the camera's full native resolution). Without
 * rate settings only codec and size are set, for when the camera refuses the full set. */
VdoStream* video_create_stream(const VideoConfig* cfg, gboolean with_rate_settings, GError** error);

/* Copies a whole encoded frame into a new live frame of format generation gen; NULL if it cannot be read. */
LiveFrame* video_copy_frame(VdoBuffer* buffer, guint32 gen);

/* The largest resolution in the camera's native aspect ratio with fewer than max_pixels pixels. */
gboolean video_resolution_below(guint64 max_pixels, guint* width, guint* height);

#endif
