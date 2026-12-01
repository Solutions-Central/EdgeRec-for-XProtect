/* The per-track writers and live rings. */
#ifndef EDGEREC_AXIS_TRACKS_H
#define EDGEREC_AXIS_TRACKS_H

#include <glib.h>

#include "live.h"
#include "writer.h"

void tracks_init(void);
void tracks_free(void);
TrackWriter* track_writer(guint track);
LiveRing* track_ring(guint track);
void tracks_set_storage(gboolean on);

#endif
