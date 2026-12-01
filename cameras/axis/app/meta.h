/* Analytics metadata: subscribes to Axis scene metadata over the message broker and records it raw. */
#ifndef EDGEREC_AXIS_META_H
#define EDGEREC_AXIS_META_H

#include <glib.h>

/* Failures are logged and are not fatal: video recording works without metadata. */
void meta_start(void);
void meta_stop(void);

#endif
