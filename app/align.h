/* Live alignment: holds live video back just long enough that the scene metadata for each frame reaches clients
 * before the frame does. XProtect Smart Client holds early metadata until its frame is shown, but draws late
 * metadata the moment it arrives, so without this the boxes trail the picture by the analytics' delay. */
#ifndef EDGEREC_AXIS_ALIGN_H
#define EDGEREC_AXIS_ALIGN_H

#include <glib.h>

/* A scene metadata message arrived lag_us after the frame it describes was captured. */
void align_note_meta(gint64 lag_us);

/* How long after capture live video frames should be sent, in microseconds (0 = at once).
 * Follows the recent metadata delay, changing gradually. */
gint64 align_live_delay_us(void);

/* For status: the recent metadata delay (90th percentile) and the live video delay in use, in microseconds. */
void align_stats(gint64* meta_lag_us, gint64* live_delay_us, guint* samples);

#endif
