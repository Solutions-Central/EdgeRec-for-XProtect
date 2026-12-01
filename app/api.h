/* HTTP API on localhost, reached through the camera's authenticated reverse proxy at /local/edgerec_axis/api/. */
#ifndef EDGEREC_AXIS_API_H
#define EDGEREC_AXIS_API_H

#include <glib.h>

gboolean api_start(void);
void api_stop(void);

#endif
